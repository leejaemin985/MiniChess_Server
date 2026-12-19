using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Protocol.Requests;
using MiniChess.Server.Connections;
using MiniChess.Server.Game;
using MiniChess.Server.Lobby;
using MiniChess.Server.Users;

namespace MiniChess.Server.Entry;

/// <summary>
/// 로비 연결(/ws) 하나의 수명(첫 메시지 JoinMatch 검사를 마친 뒤): 접속 토큰으로 계정을 찾음 → 그 계정으로 대기방에 들어감(Matchmaker.Join, 방 복귀 포함)
/// → 방에서 준비와 Ping 을 받음 → 두 사람이 모두 준비하면 Matchmaker 가 GameAssignedMessage 를 보내고 연결을 닫는다.
/// 경기는 클라이언트가 인게임 연결(/game)로 따로 들어가서 하고, 끝나면 새 로비 연결로 방에 돌아온다.
/// 계정은 대기방 잠금에 들어가기 전에 찾는다(DB 를 기다리는 동안 다른 참가를 막지 않게). 토큰이 없거나 맞지 않거나 만료됐으면 LoginRequired 로 거절한다.
/// 연결 처리 중 어떤 예외가 나도 방에서 나가는 처리는 반드시 한다.
/// </summary>
public sealed class LobbyEntry
{
    private readonly Matchmaker _matchmaker;
    private readonly IAccounts _accounts;
    private readonly ILogger<LobbyEntry> _logger;

    public LobbyEntry(Matchmaker matchmaker, IAccounts accounts, ILogger<LobbyEntry> logger)
    {
        _matchmaker = matchmaker;
        _accounts = accounts;
        _logger = logger;
    }

    public async Task RunAsync(PlayerConnection connection, JoinMatchMessage join, CancellationToken cancellationToken)
    {
        try
        {
            AccountInfo? account = await _accounts.FindByAccessTokenAsync(join.AccessToken, cancellationToken);
            if (account == null)
            {
                connection.Reject(new Refusal(ConnectionErrors.LoginRequired, join.AccessToken == null ? "no access token" : "unknown or expired access token"));
                return;
            }

            Refusal? rejection = _matchmaker.Join(connection, join, new PlayerProfile(account.Nickname, account.PlayerId));
            if (rejection != null)
            {
                connection.Reject(rejection);
                return;
            }

            while (await connection.ReceiveAsync(cancellationToken) is { } text)
                HandleInRoom(connection, ProtocolJson.DecodeClient(text));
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

    /// <summary>방에 있는 동안 온 메시지: 준비와 Ping. 경기 명령은 인게임 연결로 보내야 하므로 요청 실패(NotReady)로 답한다.</summary>
    private void HandleInRoom(PlayerConnection connection, ClientMessage? message)
    {
        switch (message)
        {
            case ReadyMessage ready:
                _matchmaker.SetReady(connection, ready.Ready);
                break;
            case PingMessage:
                connection.Send(new PongMessage());
                break;
            case CommandMessage command:
                connection.Send(new CommandResultMessage { RequestId = command.RequestId, Success = false, Reason = RequestFailures.NotReady });
                break;
            case null:
                _logger.LogWarning("[{Connection}] could not decode message", connection.Id);
                connection.Send(new ErrorMessage { Code = ConnectionErrors.InvalidMessage });
                break;
            default:
                connection.Send(new ErrorMessage { Code = ConnectionErrors.InvalidMessage });
                break;
        }
    }
}
