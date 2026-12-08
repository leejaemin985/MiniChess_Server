using MiniChess.Protocol;
using MiniChess.Server.Connections;
using MiniChess.Server.Game;

namespace MiniChess.Server.Entry;

/// <summary>
/// 인게임 연결(/game) 하나의 수명(첫 메시지 EnterGame 검사를 마친 뒤): 세션 Id 와 좌석 토큰으로 입장(GameHost.Enter)
/// → 메시지 루프(Ping, 명령) → 끊기면 좌석에서 나간다. 처리 중 어떤 예외가 나도 좌석에서 나가는 처리는 반드시 한다.
/// </summary>
public sealed class GameEntry
{
    private readonly GameHost _games;
    private readonly ILogger<GameEntry> _logger;

    public GameEntry(GameHost games, ILogger<GameEntry> logger)
    {
        _games = games;
        _logger = logger;
    }

    public async Task RunAsync(PlayerConnection connection, EnterGameMessage enter, CancellationToken cancellationToken)
    {
        EnterResult result = _games.Enter(enter.SessionId, enter.SessionToken, connection);
        if (!result.IsEntered)
        {
            connection.Reject(result.Rejection);
            return;
        }

        try
        {
            while (await connection.ReceiveAsync(cancellationToken) is { } text)
                await SeatMessages.HandleAsync(connection, result.Seat, ProtocolJson.DecodeClient(text), _logger);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[{Connection}] unexpected error; treating as disconnect", connection.Id);
        }
        finally
        {
            await LeaveAsync(connection, result.Seat);
        }
    }

    private async Task LeaveAsync(PlayerConnection connection, GameSeat seat)
    {
        try
        {
            await seat.LeaveAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[{Connection}] error while leaving the session", connection.Id);
        }

        _logger.LogInformation("{Connection} left session {Session}", connection.Id, seat.SessionId);
    }
}
