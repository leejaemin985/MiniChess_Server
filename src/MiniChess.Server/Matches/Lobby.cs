using MiniChess.Protocol;
using MiniChess.Server.Connections;

namespace MiniChess.Server.Matches;

/// <summary>
/// 로비 연결(/ws) 하나의 수명(첫 메시지 JoinMatch 검사를 마친 뒤): 짝짓기(Matchmaker.Join) → 짝을 기다리며 Ping 에 답함
/// → 경기가 배정되면 Matchmaker 가 GameAssignedMessage 를 보내고 연결을 닫는다. 경기는 클라이언트가 인게임 연결(/game)로 따로 들어가서 한다.
/// 연결 처리 중 어떤 예외가 나도 기다리던 방에서 나가는 처리는 반드시 한다.
/// </summary>
public sealed class Lobby
{
    private readonly Matchmaker _matchmaker;
    private readonly ILogger<Lobby> _logger;

    public Lobby(Matchmaker matchmaker, ILogger<Lobby> logger)
    {
        _matchmaker = matchmaker;
        _logger = logger;
    }

    public async Task RunAsync(PlayerConnection connection, JoinMatchMessage join, CancellationToken cancellationToken)
    {
        try
        {
            string? rejection = _matchmaker.Join(connection, join.Mode, join.RoomCode);
            if (rejection != null)
            {
                connection.Reject(rejection);
                return;
            }

            while (await connection.ReceiveAsync(cancellationToken) is { } text)
                HandleWhileWaiting(connection, ProtocolJson.DecodeClient(text));
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[{Connection}] unexpected error; treating as disconnect", connection.Id);
        }
        finally
        {
            _matchmaker.Leave(connection);
            _logger.LogInformation("{Connection} left the lobby", connection.Id);
        }
    }

    /// <summary>짝을 기다리는 동안 온 메시지: Ping 에만 답한다. 경기 명령은 인게임 연결로 보내야 한다.</summary>
    private void HandleWhileWaiting(PlayerConnection connection, ClientMessage? message)
    {
        switch (message)
        {
            case PingMessage:
                connection.Send(new PongMessage());
                break;
            case CommandMessage:
                connection.Send(new ErrorMessage { Message = "아직 상대를 기다리는 중입니다" });
                break;
            case null:
                _logger.LogWarning("[{Connection}] could not decode message", connection.Id);
                connection.Send(new ErrorMessage { Message = "해석할 수 없는 메시지입니다" });
                break;
            default:
                connection.Send(new ErrorMessage { Message = "지금 받을 수 없는 메시지입니다" });
                break;
        }
    }
}
