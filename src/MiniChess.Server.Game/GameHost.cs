using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MiniChess.Core.Common;

namespace MiniChess.Server.Game;

/// <summary>
/// 서버에서 도는 인게임 세션 목록. 세션을 만들어 좌석 토큰을 내주고(Create), 토큰을 가지고 들어오는 연결을 그 세션 좌석에 앉힌다(Enter).
/// 세션은 끝나면 스스로 목록에서 빠진다. 누가 세션을 만드는지(로비, 테스트)는 모른다. 여러 스레드에서 같이 불러도 된다.
/// </summary>
public sealed class GameHost
{
    /// <summary>세션 Id 길이(16진수 글자). 짐작해도 토큰 없이는 들어갈 수 없으므로 비밀일 필요는 없다.</summary>
    private const int IdLength = 12;

    private readonly ConcurrentDictionary<string, GameSession> _sessions = new();
    private readonly GameSessionOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ILogger _sessionLogger;

    public GameHost(GameSessionOptions options, TimeProvider time, ILoggerFactory loggers)
    {
        _options = options;
        _time = time;
        _logger = loggers.CreateLogger<GameHost>();
        _sessionLogger = loggers.CreateLogger(typeof(GameSession).FullName!);
    }

    /// <summary>지금 목록에 있는 세션 수(입장을 기다리는 것 포함).</summary>
    public int Count => _sessions.Count;

    /// <summary>새 세션을 만든다. 두 좌석이 GameSessionOptions.EnterTimeout 안에 들어와야 경기가 시작된다.</summary>
    public GameSessionTicket Create()
    {
        while (true)
        {
            var session = new GameSession(Guid.NewGuid().ToString("N")[..IdLength], _options, _time, _sessionLogger, Remove);
            if (!_sessions.TryAdd(session.Id, session))
                continue; // Id 가 겹쳤다. 이 세션은 아무도 들어오지 못하고 입장 시간 초과로 스스로 끝난다.

            _logger.LogInformation("Session {Session} opened; {Count} sessions", session.Id, _sessions.Count);
            return new GameSessionTicket(session.Id, session.TokenOf(Team.Player1), session.TokenOf(Team.Player2));
        }
    }

    /// <summary>토큰의 좌석에 연결을 앉힌다. 없는 세션, 맞지 않는 토큰, 이미 찬 좌석, 끝난 경기면 거절 사유를 돌려준다.</summary>
    public EnterResult Enter(string? sessionId, string? token, IGameClient client)
    {
        if (sessionId == null || !_sessions.TryGetValue(sessionId, out GameSession? session))
            return EnterResult.Rejected("경기를 찾을 수 없습니다");

        return session.Enter(token, client);
    }

    private void Remove(GameSession session)
    {
        if (_sessions.TryRemove(KeyValuePair.Create(session.Id, session)))
            _logger.LogInformation("Session {Session} closed; {Count} sessions", session.Id, _sessions.Count);
    }
}
