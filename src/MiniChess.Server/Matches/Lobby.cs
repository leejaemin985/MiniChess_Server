using System.Security.Cryptography;
using MiniChess.Core.Common;
using MiniChess.Protocol;
using MiniChess.Server.Connections;
using MiniChess.Server.Entry;
using MiniChess.Server.Game;

namespace MiniChess.Server.Matches;

/// <summary>
/// 접속한 클라이언트를 참가 방식(JoinMatchMessage.Mode)대로 둘씩 짝지어 인게임 세션(GameHost)을 연다. 방 목록은 없다.
///   - 빠른 대전: 먼저 기다리던 빠른 대전 대기자와 짝짓는다(대기 칸 하나).
///   - 친구 대련: 방을 만들면 방 코드를 발급하고(RoomCreatedMessage), 그 코드로 참가한 사람과 짝짓는다. 코드는 한 번 쓰면 사라진다.
/// 클라이언트가 아직 인게임 연결로 따로 입장하지 않으므로, 짝지으면 받은 좌석 토큰으로 로비 연결을 서버 안에서 바로 좌석에 앉히고
/// 그 연결의 명령을 세션에 넘긴다.
/// 세션 수가 다 차서 세션을 만들 수 없으면 새로 온 쪽만 거절하고, 기다리던 쪽(대기자, 방을 만든 사람)은 계속 기다린다.
/// 연결 하나의 수명: 참가 요청(버전/설정 확인, 짝짓기) → (대기) → 경기 → 끊김.
/// 연결 처리 중 어떤 예외가 나도 퇴장 처리(대기 칸과 방 코드 정리, 좌석에서 나감)는 반드시 한다.
/// </summary>
public sealed class Lobby
{
    private const string FullNotice = "서버가 가득 찼습니다. 잠시 후 다시 시도하세요.";
    private const string ShutdownNotice = "서버 점검 중입니다. 잠시 후 다시 접속하세요.";
    private const string WaitCancelledNotice = "서버 점검으로 대기가 취소되었습니다";

    private sealed class Session
    {
        public required PlayerConnection Connection { get; init; }

        /// <summary>짝지어 앉은 세션 좌석. 아직 짝을 기다리면 null.</summary>
        public volatile GameSeat? Seat;

        /// <summary>이 연결이 만들어 아직 아무도 참가하지 않은 방의 코드. 없으면 null(_gate 안에서만 읽고 쓴다).</summary>
        public string? HostedRoomCode;
    }

    private readonly object _gate = new();
    private readonly GameHost _games;
    private readonly ServerOptions _options;
    private readonly ILogger<Lobby> _logger;

    /// <summary>빠른 대전 대기자. 없으면 null.</summary>
    private Session? _waiting;

    /// <summary>방 코드 → 방을 만들고 기다리는 사람.</summary>
    private readonly Dictionary<string, Session> _hostedRooms = new();

    /// <summary>서버를 끄는 중이다(_gate 안에서만 쓴다). 더는 참가를 받지 않는다.</summary>
    private bool _stopping;

    public Lobby(GameHost games, ServerOptions options, ILogger<Lobby> logger)
    {
        _games = games;
        _options = options;
        _logger = logger;
    }

    public async Task RunAsync(PlayerConnection connection, CancellationToken cancellationToken)
    {
        string? first = await connection.ReceiveAsync(cancellationToken);
        if (first == null)
            return;

        ClientMessage? message = ProtocolJson.DecodeClient(first);
        string? rejection = message is JoinMatchMessage join
            ? EntryCheck.Check(join.ProtocolVersion, join.ConfigHash, _options)
            : $"첫 메시지는 JoinMatch(ProtocolVersion={ProtocolInfo.Version})여야 합니다. 클라이언트를 업데이트하세요.";
        if (rejection != null)
        {
            EntryCheck.Reject(connection, rejection, _logger);
            return;
        }

        var session = new Session { Connection = connection };
        try
        {
            rejection = Enter(session, (JoinMatchMessage)message!);
            if (rejection != null)
            {
                EntryCheck.Reject(connection, rejection, _logger);
                return;
            }

            while (await connection.ReceiveAsync(cancellationToken) is { } text)
                await SeatMessages.HandleAsync(connection, session.Seat, ProtocolJson.DecodeClient(text), _logger);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[{Connection}] unexpected error; treating as disconnect", connection.Id);
        }
        finally
        {
            await LeaveAsync(session);
        }
    }

    /// <summary>
    /// 참가 방식대로 짝을 찾는다. 짝이 있으면 경기를 시작하고, 없으면 기다린다. 참가할 수 없으면 거절 사유를 돌려준다.
    /// 짝짓기와 좌석 앉히기를 _gate 안에서 하므로, 대기자가 짝지어지는 순간 끊겨도 퇴장 처리는 좌석에 앉은 뒤에 일어난다(경기 시작이 종료 알림보다 먼저 나간다).
    /// </summary>
    private string? Enter(Session session, JoinMatchMessage join)
    {
        lock (_gate)
        {
            if (_stopping)
                return ShutdownNotice;

            switch (join.Mode)
            {
                case MatchMode.Quick:
                    if (_waiting == null)
                    {
                        _waiting = session;
                        _logger.LogInformation("{Connection} waiting for a quick match", session.Connection.Id);
                        return null;
                    }

                    if (!TryStartMatch(_waiting, session))
                        return FullNotice;

                    _waiting = null;
                    return null;

                case MatchMode.CreateRoom:
                    string code = NewRoomCode();
                    _hostedRooms.Add(code, session);
                    session.HostedRoomCode = code;
                    session.Connection.Send(new RoomCreatedMessage { RoomCode = code });
                    _logger.LogInformation("{Connection} created room {Code}", session.Connection.Id, code);
                    return null;

                case MatchMode.JoinRoom:
                    string? joinCode = RoomCodes.Normalize(join.RoomCode);
                    if (joinCode == null || !_hostedRooms.TryGetValue(joinCode, out Session? host))
                        return "방을 찾을 수 없습니다. 코드를 확인하세요.";

                    if (!TryStartMatch(host, session))
                        return FullNotice;

                    _hostedRooms.Remove(joinCode);
                    host.HostedRoomCode = null;
                    _logger.LogInformation("{Connection} joined room {Code}", session.Connection.Id, joinCode);
                    return null;

                default:
                    return "알 수 없는 참가 방식입니다. 클라이언트를 업데이트하세요.";
            }
        }
    }

    /// <summary>
    /// 인게임 세션을 만들고 두 연결을 좌석에 앉힌다(_gate 안에서). 먼저 기다리던 쪽이 Player1 이다.
    /// 두 번째 좌석이 차는 순간 세션이 양쪽에 경기 시작을 보낸다. 세션 수가 다 차서 만들 수 없으면 false.
    /// </summary>
    private bool TryStartMatch(Session first, Session second)
    {
        GameSessionTicket? ticket = _games.TryCreate();
        if (ticket == null)
        {
            _logger.LogWarning("{Connection} refused: no room for a new session", second.Connection.Id);
            return false;
        }

        first.Seat = Sit(ticket, Team.Player1, first);
        second.Seat = Sit(ticket, Team.Player2, second);
        return true;
    }

    private GameSeat Sit(GameSessionTicket ticket, Team team, Session session)
    {
        EnterResult result = _games.Enter(ticket.SessionId, ticket.TokenOf(team), session.Connection);
        return result.Seat ?? throw new InvalidOperationException($"새 세션 {ticket.SessionId} 의 {team} 좌석에 앉지 못함: {result.Rejection}");
    }

    /// <summary>아직 쓰이지 않는 새 방 코드(_gate 안에서). 짐작할 수 없게 암호학적 난수로 만든다.</summary>
    private string NewRoomCode()
    {
        while (true)
        {
            string code = new(Enumerable.Range(0, RoomCodes.Length)
                .Select(_ => RoomCodes.Alphabet[RandomNumberGenerator.GetInt32(RoomCodes.Alphabet.Length)])
                .ToArray());
            if (!_hostedRooms.ContainsKey(code))
                return code;
        }
    }

    /// <summary>
    /// 서버를 끌 때 부른다(진행 중인 경기는 GameHost.Shutdown 이 끝낸다). 더는 참가를 받지 않고,
    /// 짝을 기다리던 연결(빠른 대전 대기자, 방을 만든 사람)에 이유를 알리고 닫는다.
    /// </summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            _stopping = true;
            var waiting = _hostedRooms.Values.ToList();
            if (_waiting != null)
                waiting.Add(_waiting);

            _waiting = null;
            _hostedRooms.Clear();
            foreach (Session session in waiting)
            {
                session.HostedRoomCode = null;
                session.Connection.Send(new ErrorMessage { Message = WaitCancelledNotice });
                session.Connection.Close("server shutdown");
            }

            _logger.LogInformation("Lobby shutting down: closed {Count} waiting connections", waiting.Count);
        }
    }

    private async Task LeaveAsync(Session session)
    {
        lock (_gate)
        {
            if (_waiting == session)
                _waiting = null;
            if (session.HostedRoomCode != null)
            {
                _hostedRooms.Remove(session.HostedRoomCode);
                session.HostedRoomCode = null;
            }
        }

        try
        {
            if (session.Seat != null)
                await session.Seat.LeaveAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[{Connection}] error while leaving the match", session.Connection.Id);
        }

        _logger.LogInformation("{Connection} left", session.Connection.Id);
    }
}
