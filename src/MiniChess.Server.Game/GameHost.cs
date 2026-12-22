using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MiniChess.Core.Common;

namespace MiniChess.Server.Game;

/// <summary>
/// 서버에서 도는 인게임 세션 목록. 세션을 만들어 좌석 토큰을 내주고(TryCreate), 토큰을 가지고 들어오는 연결을 그 세션 좌석에 앉힌다(Enter).
/// 계정이 다른 곳에서 로그인하면 그 계정의 좌석에서 앞 연결을 내보내고(SignOut), 새 로그인에 지금 좌석 토큰을 내준다(SeatOf).
/// 세션은 끝나면 스스로 목록에서 빠지고 SessionEnded 로 알린다. 동시에 둘 수 있는 세션 수는 GameHostOptions.MaxSessions 까지다.
/// 서버를 끌 때(Shutdown) 남은 세션을 모두 승자 없이 끝낸다. 누가 세션을 만드는지(로비, 테스트)는 모른다. 여러 스레드에서 같이 불러도 된다.
/// </summary>
public sealed class GameHost
{
    /// <summary>세션 Id 길이(16진수 글자). 짐작해도 토큰 없이는 들어갈 수 없으므로 비밀일 필요는 없다.</summary>
    private const int IdLength = 12;

    private readonly ConcurrentDictionary<string, GameSession> _sessions = new();

    /// <summary>세션 추가와 종료 시작을 차례로 처리한다(세션 수 제한을 넘지 않고, 종료를 시작한 뒤에는 세션이 생기지 않게).</summary>
    private readonly object _gate = new();

    private readonly GameHostOptions _hostOptions;
    private readonly GameSessionOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ILogger _sessionLogger;

    /// <summary>종료를 시작했다(_gate 안에서만 쓴다). 더는 세션을 만들지 않는다.</summary>
    private bool _stopping;

    public GameHost(GameHostOptions hostOptions, GameSessionOptions options, TimeProvider time, ILoggerFactory loggers)
    {
        _hostOptions = hostOptions;
        _options = options;
        _time = time;
        _logger = loggers.CreateLogger<GameHost>();
        _sessionLogger = loggers.CreateLogger(typeof(GameSession).FullName!);
    }

    /// <summary>지금 목록에 있는 세션 수(입장을 기다리는 것 포함).</summary>
    public int Count => _sessions.Count;

    /// <summary>
    /// 세션이 끝나(경기 종료, 입장 시간 초과로 취소, 서버 종료) 목록에서 빠졌다. 값은 세션 Id 다. 세션을 만든 쪽(로비)이 듣는다.
    /// 끝나는 세션의 잠금 안에서 부르므로 받는 쪽은 그 세션을 다시 부르지 않고 오래 붙잡지 않는다. 받는 쪽의 예외는 로그에만 남긴다.
    /// </summary>
    public event Action<string>? SessionEnded;

    /// <summary>
    /// 새 세션을 만든다(좌석마다 앉을 플레이어). 두 좌석이 GameSessionOptions.EnterTimeout 안에 들어와야 경기가 시작된다.
    /// 세션 수가 GameHostOptions.MaxSessions 에 찼거나 서버를 끄는 중이면 만들지 않고 null 을 돌려준다.
    /// </summary>
    public GameSessionTicket? TryCreate(PlayerProfile player1, PlayerProfile player2)
    {
        GameSession session;
        lock (_gate)
        {
            if (_stopping)
                return null;
            if (_sessions.Count >= _hostOptions.MaxSessions)
            {
                _logger.LogWarning("Session refused: {Count} of {Max} sessions open", _sessions.Count, _hostOptions.MaxSessions);
                return null;
            }

            session = new GameSession(NewId(), player1, player2, _options, _time, _sessionLogger, Remove);
            _sessions[session.Id] = session;
        }

        _logger.LogInformation("Session {Session} opened; {Count} sessions", session.Id, _sessions.Count);
        return new GameSessionTicket(session.Id, session.TokenOf(Team.Player1), session.TokenOf(Team.Player2));
    }

    /// <summary>토큰의 좌석에 연결을 앉힌다(앞 연결이 있으면 넘겨받는다). 없는 세션, 맞지 않는 토큰, 끝난 경기면 거절 사유를 돌려준다.</summary>
    public EnterResult Enter(string? sessionId, string? token, IGameClient client)
    {
        if (sessionId == null || !_sessions.TryGetValue(sessionId, out GameSession? session))
            return EnterResult.Denied("unknown session");

        return session.Enter(token, client);
    }

    /// <summary>
    /// 그 계정(PlayerId)이 다른 곳에서 로그인했다(한 계정은 한 곳에서만). 그 계정이 앉은 세션마다 좌석 토큰을 새로 만들고
    /// 앉아 있던 연결을 LoggedInElsewhere 로 닫는다(GameSession.SignOut). 진행 중인 경기가 남았으면 그 좌석에 들어와야 하는 남은 시간
    /// (여러 경기면 가장 짧은 것), 없으면 null. 세션의 잠금을 잡으므로 대기방 잠금 안에서 부르지 않는다.
    /// </summary>
    public TimeSpan? SignOut(string playerId)
    {
        TimeSpan? shortest = null;
        foreach (GameSession session in _sessions.Values)
        {
            if (session.SignOut(playerId) is { } left && (shortest == null || left < shortest))
                shortest = left;
        }

        return shortest;
    }

    /// <summary>
    /// 그 계정(PlayerId)이 앉은 진행 중인 경기의 세션 Id 와 지금 좌석 토큰(경기 다시 들어가기). 없으면 null.
    /// 한 계정이 여러 경기에 앉았으면(정상 클라이언트로는 생기지 않는다) 그중 하나다. 세션의 잠금을 잡으므로 대기방 잠금 안에서 부르지 않는다.
    /// </summary>
    public SeatTicket? SeatOf(string playerId)
    {
        foreach (GameSession session in _sessions.Values)
        {
            if (session.TokenOfPlayer(playerId) is { } token)
                return new SeatTicket(session.Id, token);
        }

        return null;
    }

    /// <summary>
    /// 서버를 끌 때 부른다. 더는 세션을 만들지 않고, 남은 세션을 모두 승자 없이 끝낸다(경기 중이면 무효 처리, 입장 대기 중이면 취소).
    /// 앉은 연결에는 이유를 알리고 닫는다. 연결이 끊기기 전에 불러야 끊긴 순서대로 승패가 갈리지 않는다.
    /// </summary>
    public void Shutdown()
    {
        GameSession[] sessions;
        lock (_gate)
        {
            _stopping = true;
            sessions = _sessions.Values.ToArray();
        }

        _logger.LogInformation("Shutting down: ending {Count} sessions", sessions.Length);
        foreach (GameSession session in sessions)
        {
            try
            {
                session.Shutdown();
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Session {Session}: error while shutting down", session.Id);
            }
        }
    }

    /// <summary>아직 쓰이지 않는 세션 Id(_gate 안에서).</summary>
    private string NewId()
    {
        while (true)
        {
            string id = Guid.NewGuid().ToString("N")[..IdLength];
            if (!_sessions.ContainsKey(id))
                return id;
        }
    }

    private void Remove(GameSession session)
    {
        if (!_sessions.TryRemove(KeyValuePair.Create(session.Id, session)))
            return;

        _logger.LogInformation("Session {Session} closed; {Count} sessions", session.Id, _sessions.Count);
        try
        {
            SessionEnded?.Invoke(session.Id);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Session {Session}: error while telling that it ended", session.Id);
        }
    }
}
