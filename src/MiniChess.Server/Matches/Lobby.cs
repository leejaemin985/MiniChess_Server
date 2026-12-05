using System.Security.Cryptography;
using MiniChess.Protocol;
using MiniChess.Server.Connections;

namespace MiniChess.Server.Matches;

/// <summary>
/// 접속한 클라이언트를 참가 방식(JoinMatchMessage.Mode)대로 둘씩 짝지어 경기를 연다. 방 목록은 없다.
///   - 빠른 대전: 먼저 기다리던 빠른 대전 대기자와 짝짓는다(대기 칸 하나).
///   - 친구 대련: 방을 만들면 방 코드를 발급하고(RoomCreatedMessage), 그 코드로 참가한 사람과 짝짓는다. 코드는 한 번 쓰면 사라진다.
/// 연결 하나의 수명: 참가 요청(버전/설정 확인, 짝짓기) → (대기) → 경기 → 끊김.
/// 연결 처리 중 어떤 예외가 나도 퇴장 처리(대기 칸과 방 코드 정리, 진행 중인 경기는 상대 승리)는 반드시 한다.
/// </summary>
public sealed class Lobby
{
    private sealed class Session
    {
        public required PlayerConnection Connection { get; init; }
        public volatile MatchRoom? Room;

        /// <summary>이 연결이 만들어 아직 아무도 참가하지 않은 방의 코드. 없으면 null(_gate 안에서만 읽고 쓴다).</summary>
        public string? HostedRoomCode;
    }

    private readonly object _gate = new();
    private readonly ILogger<Lobby> _logger;
    private readonly ILogger<MatchRoom> _roomLogger;
    private readonly MatchOptions _options;

    /// <summary>빠른 대전 대기자. 없으면 null.</summary>
    private Session? _waiting;

    /// <summary>방 코드 → 방을 만들고 기다리는 사람.</summary>
    private readonly Dictionary<string, Session> _hostedRooms = new();

    public Lobby(ILogger<Lobby> logger, ILogger<MatchRoom> roomLogger, MatchOptions options)
    {
        _logger = logger;
        _roomLogger = roomLogger;
        _options = options;
    }

    public async Task RunAsync(PlayerConnection connection, CancellationToken cancellationToken)
    {
        string? first = await connection.ReceiveAsync(cancellationToken);
        if (first == null)
            return;

        ClientMessage? message = ProtocolJson.DecodeClient(first);
        string? rejection = CheckJoin(message);
        if (rejection != null)
        {
            Reject(connection, rejection);
            return;
        }

        var session = new Session { Connection = connection };
        try
        {
            rejection = Enter(session, (JoinMatchMessage)message!);
            if (rejection != null)
            {
                Reject(connection, rejection);
                return;
            }

            while (await connection.ReceiveAsync(cancellationToken) is { } text)
                await HandleAsync(session, ProtocolJson.DecodeClient(text));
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

    /// <summary>첫 메시지가 맞는 참가 요청인지. 맞으면 null, 아니면 거절 사유.</summary>
    private string? CheckJoin(ClientMessage? message)
    {
        if (message is not JoinMatchMessage join || join.ProtocolVersion != ProtocolInfo.Version)
            return $"첫 메시지는 JoinMatch(ProtocolVersion={ProtocolInfo.Version})여야 합니다. 클라이언트를 업데이트하세요.";
        if (join.ConfigHash != _options.ConfigHash)
            return "경기 설정(밸런스 수치)이 서버와 다릅니다. 클라이언트를 업데이트하세요.";

        return null;
    }

    /// <summary>참가를 거절한다: 이유를 보내고 연결을 닫는다.</summary>
    private void Reject(PlayerConnection connection, string reason)
    {
        _logger.LogWarning("[{Connection}] rejected: {Reason}", connection.Id, reason);
        connection.Send(new ErrorMessage { Message = reason });
        connection.Close("join rejected");
    }

    private async Task HandleAsync(Session session, ClientMessage? message)
    {
        PlayerConnection connection = session.Connection;
        MatchRoom? room = session.Room;

        switch (message)
        {
            case PingMessage:
                connection.Send(new PongMessage());
                break;
            case CommandMessage command when room != null:
                await room.HandleAsync(connection, command);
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

    /// <summary>
    /// 참가 방식대로 짝을 찾는다. 짝이 있으면 경기를 시작하고, 없으면 기다린다. 참가할 수 없으면 거절 사유를 돌려준다.
    /// 대기자가 짝지어지기 직전에 끊겨도 경기 시작이 종료 알림보다 먼저 나가도록, 방은 경기 시작을 보낸 뒤에 알려 준다(StartMatch).
    /// </summary>
    private string? Enter(Session session, JoinMatchMessage join)
    {
        lock (_gate)
        {
            switch (join.Mode)
            {
                case MatchMode.Quick:
                    if (_waiting == null)
                    {
                        _waiting = session;
                        _logger.LogInformation("{Connection} waiting for a quick match", session.Connection.Id);
                        return null;
                    }

                    Session opponent = _waiting;
                    _waiting = null;
                    StartMatch(opponent, session);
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
                    if (joinCode == null || !_hostedRooms.Remove(joinCode, out Session? host))
                        return "방을 찾을 수 없습니다. 코드를 확인하세요.";

                    host.HostedRoomCode = null;
                    _logger.LogInformation("{Connection} joined room {Code}", session.Connection.Id, joinCode);
                    StartMatch(host, session);
                    return null;

                default:
                    return "알 수 없는 참가 방식입니다. 클라이언트를 업데이트하세요.";
            }
        }
    }

    /// <summary>방을 만들어 경기를 시작한다(_gate 안에서). 먼저 기다리던 쪽이 Player1 이다.</summary>
    private void StartMatch(Session first, Session second)
    {
        var room = new MatchRoom(first.Connection, second.Connection, _options, _roomLogger);
        room.Start();
        first.Room = room;
        second.Room = room;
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
            if (session.Room != null)
                await session.Room.DisconnectAsync(session.Connection);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[{Connection}] error while leaving the match", session.Connection.Id);
        }

        _logger.LogInformation("{Connection} left", session.Connection.Id);
    }
}
