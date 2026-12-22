using Microsoft.Extensions.Logging;
using MiniChess.Core.Common;
using MiniChess.Core.Controller;
using MiniChess.Core.Events;
using MiniChess.Core.Snapshots;
using MiniChess.Core.State;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Protocol.Requests;

namespace MiniChess.Server.Game;

/// <summary>세션의 단계.</summary>
internal enum GameSessionState
{
    /// <summary>좌석이 다 차기를 기다린다. 경기 시간은 아직 재지 않는다.</summary>
    WaitingForPlayers,

    /// <summary>경기 중(배치와 전투).</summary>
    Running,

    /// <summary>끝났다(경기 종료, 입장 시간 초과로 취소, 또는 서버 종료). 연결을 닫았고 더는 들어올 수 없다.</summary>
    Ended,
}

/// <summary>
/// 인게임 세션: 경기 하나. 코어 GameController 를 소유하고, 좌석(팀)마다 토큰을 만들어 그 토큰으로 들어온 연결만 받는다.
/// 로비를 모른다. 누가 세션을 만들었든 토큰을 가진 연결이 그 좌석의 주인이다. 밖에서는 GameHost 와 GameSeat 으로만 다룬다.
///   - 입장: 두 좌석이 모두 들어오면 경기 시작을 보내고 배치 시간을 잰다. EnterTimeout 안에 다 들어오지 않으면 취소한다.
///   - 명령, 턴/배치 시간 초과, 끊김을 잠금으로 하나씩 처리한다(경기 상태는 이 세션만 바꾼다).
///   - 끊김: 재접속 유예(ReconnectGrace)가 0 이면 바로, 아니면 유예가 지나도 돌아오지 않을 때 끊김으로 끝낸다
///     (전투 중이면 남은 쪽 승리, 배치 단계면 승자 없음). 유예 안에 같은 토큰으로 들어오면 그 좌석에 다시 앉히고 지금 상태를 보낸다.
///     상대에게는 끊김(남은 유예)과 돌아옴을 알린다. 끊긴 동안에도 턴 시간은 흐른다(일부러 끊어 시간을 끌지 못하게).
///   - 같은 토큰의 새 연결은 좌석에 남은 앞 연결을 넘겨받는다(망이 바뀌면 서버가 앞 연결을 끊긴 것으로 보기까지 시간이 걸린다).
///   - 다른 곳에서 로그인(SignOut): 좌석의 계정이 다른 곳에서 로그인하면 그 좌석의 토큰을 새로 만들고(앞 기기의 토큰으로는 다시 들어올 수 없다)
///     앉아 있던 연결을 LoggedInElsewhere 로 닫는다. 그 뒤는 끊김과 같다(경기 중이면 재접속 유예). 새 로그인은 새 토큰(TokenOfPlayer)으로 들어와 이어서 한다.
///   - 턴 시간 초과: 그 팀 대신 턴 종료 명령을 낸다. 배치 시간 초과: 아직 배치하지 않은 팀 대신 무작위 배치 명령을 낸다(OnlineMatch.RandomPlacement).
///   - 코어 예외: 상태가 처리 도중에 멈췄을 수 있으므로 경기를 무효 처리하고(승자 없음) 양쪽에 종료 이벤트와 이유(ConnectionErrors.MatchAborted)를 알린다.
///     경기를 바꾸는 코어 호출은 Guard 안에서, 시점(스냅샷, 이벤트) 만들기는 SendViews 안에서 하며, 둘 다 예외를 무효 처리로 바꾼다.
///     로그에 재현 기록(MatchRecord: 시드와 상태를 바꾼 일의 순서)을 남겨 MatchRecord.Replay 로 같은 오류를 다시 일으킬 수 있다.
///   - 서버 종료(Shutdown): 경기 중이면 승자 없이 무효 처리하고, 입장 대기 중이면 취소한다(이유는 ConnectionErrors.Maintenance). 오류가 아니므로 재현 기록은 남기지 않는다.
/// 각 연결에는 자기 팀 시점으로 거른 스냅샷/이벤트만 보낸다(무엇을 숨기는지는 Core 의 GameVisibility, GameProjection 이 정한다).
/// 스냅샷 전체는 경기 시작(다시 입장 포함) 때 보내고, 상태 갱신은 그 연결에 마지막으로 보낸 것과의 차이로 보낸다. 재동기화 요청이 오면 전체를 보낸다.
/// 끝나면 연결을 닫고 GameHost 목록에서 빠진다. 보내기는 큐에 넣기만 하므로 잠금을 쥔 채 네트워크를 기다리지 않는다.
/// 시간은 TimeProvider 로 잰다(테스트는 시간을 직접 넘긴다).
/// </summary>
internal sealed class GameSession
{
    private sealed class Seat
    {
        public required Team Team { get; init; }

        /// <summary>이 좌석에 들어올 권한. 좌석의 계정이 다른 곳에서 로그인하면 새로 만든다(SignOut).</summary>
        public required SessionToken Token { get; set; }

        /// <summary>이 좌석에 앉을 플레이어. 세션을 만들 때 정해지고 바뀌지 않는다(재접속해도 같다).</summary>
        public required PlayerProfile Player { get; init; }

        /// <summary>지금 이 좌석에 앉은 연결. 아직 들어오지 않았거나 끊겼으면 null.</summary>
        public IGameClient? Client { get; set; }

        /// <summary>처리한 마지막 요청 번호. 같은 번호가 다시 오면 저장해 둔 결과를 다시 보내고, 더 작은 번호는 무시한다. 연결이 바뀌면 처음부터 센다.</summary>
        public int LastRequestId { get; set; }

        public CommandResultMessage? LastResult { get; set; }

        /// <summary>끊긴 뒤 재접속을 기다리는 타이머와 그 차례. 차례가 바뀌었으면(돌아왔다 다시 끊김) 앞의 타이머는 아무것도 하지 않는다.</summary>
        public ITimer? ReconnectTimer { get; set; }

        public int ReconnectRound { get; set; }

        /// <summary>재접속을 기다리는 마감 시각. ReconnectTimer 가 있을 때만 뜻이 있다.</summary>
        public DateTimeOffset ReconnectDeadline { get; set; }

        /// <summary>이 좌석에 마지막으로 보낸 스냅샷. 상태 갱신을 그것과의 차이로 보낸다. 연결이 바뀌면 경기 시작 메시지(전체)로 다시 잡는다.</summary>
        public SnapshotSender Snapshots { get; } = new();
    }

    private readonly GameController _game;
    private readonly Seat[] _seats;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly GameSessionOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Action<GameSession> _onEnded;

    /// <summary>
    /// 배치 시간 초과 때 무작위 배치에 쓰는 난수. 경기 시드와 따로 만든다(경기 시드에서 만들면 배치 결과로 시드를 좁혀 이후 토큰과 점령 보상을 짐작할 수 있다).
    /// 배치 결과는 재현 기록에 배치 명령으로 남으므로 재현에는 이 난수가 필요 없다.
    /// </summary>
    private readonly IRandomSource _placementRandom;

    /// <summary>시드와 경기 상태를 바꾼 일의 순서. 서버 오류로 무효 처리할 때 로그에 남긴다.</summary>
    private readonly MatchRecord _record;

    /// <summary>서버 오류로 경기를 무효 처리했다(잠금 안에서만 쓴다). 세션을 끝낼 때 종료 이벤트 뒤에 그 이유(MatchAborted)를 알린다.</summary>
    private bool _abortedByError;

    private volatile GameSessionState _state = GameSessionState.WaitingForPlayers;

    /// <summary>시간을 재고 있는 턴 번호(배치 단계는 0)와 마감 시각. 재지 않으면 null.</summary>
    private int? _timedTurn;
    private DateTimeOffset _turnDeadline;
    private ITimer? _turnTimer;
    private ITimer? _enterTimer;

    /// <summary>두 좌석이 모두 들어와야 하는 마감 시각(세션을 만들 때 정한다). 입장 대기 중에 비운 좌석의 남은 시간에 쓴다.</summary>
    private readonly DateTimeOffset _enterDeadline;

    public GameSession(
        string id, PlayerProfile player1, PlayerProfile player2, GameSessionOptions options, TimeProvider time, ILogger logger, Action<GameSession> onEnded)
    {
        Id = id;
        _options = options;
        _time = time;
        _logger = logger;
        _onEnded = onEnded;
        _seats = new[]
        {
            new Seat { Team = Team.Player1, Token = SessionToken.New(), Player = player1 },
            new Seat { Team = Team.Player2, Token = SessionToken.New(), Player = player2 },
        };

        // 시드와 명령 순서만 있으면 경기를 그대로 재현할 수 있다. 시드는 클라이언트에 보내지 않는다(무작위 결과를 미리 알 수 있다).
        long seed = GameRandom.NewSeed();
        _game = options.CreateGame(seed);
        _placementRandom = new SeededRandomSource(GameRandom.NewSeed());
        _record = new MatchRecord(seed);
        _enterDeadline = time.GetUtcNow() + options.EnterTimeout;
        _enterTimer = time.CreateTimer(_ => Fire(OnEnterTimeoutAsync, "enter timeout"), null, options.EnterTimeout, Timeout.InfiniteTimeSpan);
        _logger.LogInformation("Session {Session} created: seed={Seed}, {Player1} vs {Player2}", Id, seed, player1, player2);
    }

    public string Id { get; }

    public GameSessionState State => _state;

    public string TokenOf(Team team) => _seats.Single(seat => seat.Team == team).Token.Value;

    /// <summary>
    /// 그 계정(PlayerId)의 좌석에 들어갈 지금 토큰(경기 다시 들어가기). 그 계정의 좌석이 없거나 끝난 세션이면 null.
    /// 같은 계정이 두 좌석에 앉은 세션(정상 클라이언트로는 생기지 않는다)이면 첫 좌석의 것이다.
    /// </summary>
    public string? TokenOfPlayer(string playerId)
    {
        _lock.Wait();
        try
        {
            return _state == GameSessionState.Ended ? null : _seats.FirstOrDefault(seat => seat.Player.PlayerId == playerId)?.Token.Value;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 그 계정(PlayerId)이 다른 곳에서 로그인했다. 그 계정의 좌석마다 토큰을 새로 만들어 앞 기기의 토큰을 무효로 하고,
    /// 앉아 있던 연결에는 LoggedInElsewhere 를 알리고 닫는다. 그 뒤는 끊김과 같다(경기 중이면 재접속 유예, 유예가 0 이면 바로 끊김으로 끝남).
    /// 이미 끊겨 재접속을 기다리던 좌석은 유예를 다시 재지 않는다.
    /// 그 좌석에 들어와야 하는 남은 시간(경기 중이면 재접속 유예, 입장 대기 중이면 입장 시간. 좌석이 둘이면 짧은 쪽)을 돌려준다.
    /// 그 계정의 좌석이 없거나 세션이 끝났으면(끝나게 되었으면) null.
    /// </summary>
    public TimeSpan? SignOut(string playerId)
    {
        _lock.Wait();
        try
        {
            Seat[] seats = _seats.Where(seat => seat.Player.PlayerId == playerId).ToArray();
            if (seats.Length == 0 || _state == GameSessionState.Ended)
                return null;

            foreach (Seat seat in seats)
            {
                seat.Token = SessionToken.New();
                if (seat.Client is not { } previous)
                    continue;

                _logger.LogInformation("Session {Session}: {Client} signed out of {Team}: logged in elsewhere", Id, previous.Id, seat.Team);
                previous.Send(new ErrorMessage { Code = ConnectionErrors.LoggedInElsewhere });
                previous.Close("logged in elsewhere");
                Vacate(seat);
            }

            EndIfOver();
            return _state == GameSessionState.Ended ? null : seats.Min(TimeLeftOf);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 토큰의 좌석에 연결을 앉힌다. 두 좌석이 다 차면 경기를 시작한다. 경기 중이면(재접속) 그 연결에 지금 상태를 보낸다.
    /// 좌석에 앞 연결이 남아 있으면 새 연결이 넘겨받고 앞 연결은 닫는다(망이 바뀌면 앞 연결이 끊긴 것으로 보이기까지 시간이 걸린다).
    /// 들어갈 수 없으면 거절 사유를 돌려준다.
    /// </summary>
    public EnterResult Enter(string? token, IGameClient client)
    {
        _lock.Wait();
        try
        {
            if (_state == GameSessionState.Ended)
                return EnterResult.Denied("session ended");

            Seat? seat = _seats.FirstOrDefault(seat => seat.Token.Matches(token));
            if (seat == null)
                return EnterResult.Denied("wrong token");
            if (seat.Client != null)
            {
                _logger.LogInformation("Session {Session}: {Client} replaces {Previous} as {Team}", Id, client.Id, seat.Client.Id, seat.Team);
                seat.Client.Close("replaced by a new connection");
            }

            seat.Client = client;
            seat.LastRequestId = 0;
            seat.LastResult = null;
            _logger.LogInformation("Session {Session}: {Client} entered as {Team} ({Player})", Id, client.Id, seat.Team, seat.Player);

            if (_state == GameSessionState.WaitingForPlayers)
            {
                if (_seats.All(other => other.Client != null))
                    StartMatch();
            }
            else
            {
                Reconnect(seat);
            }

            EndIfOver();
            return EnterResult.Entered(new GameSeat(this, client, seat.Team));
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 명령 하나: 요청 번호 확인 → 실행(Guard, Apply) → 바뀐 상태를 양쪽에 보냄 → 보낸 쪽에 결과(CommandResult).
    /// 상대 입장 전이면 NotReady, 끝난 세션이면 GameOver 로 답하고 경기에 넣지 않는다.
    /// </summary>
    public async Task HandleAsync(IGameClient from, CommandMessage command)
    {
        await _lock.WaitAsync();
        try
        {
            // 이미 다른 연결이 그 좌석에 다시 앉았으면(재접속) 앞 연결의 명령은 버린다.
            Seat? seat = SeatOf(from);
            if (seat == null)
                return;
            if (_state == GameSessionState.WaitingForPlayers)
            {
                from.Send(new CommandResultMessage { RequestId = command.RequestId, Success = false, Reason = RequestFailures.NotReady });
                return;
            }

            // 끝난 세션(닫히는 중인 연결에서 늦게 온 명령)은 경기에 넣지 않는다. 취소된 세션의 경기는 끝나지 않은 채 남아 있다.
            if (_state == GameSessionState.Ended)
            {
                from.Send(new CommandResultMessage { RequestId = command.RequestId, Success = false, Reason = RequestFailures.GameOver });
                return;
            }

            if (command.RequestId < seat.LastRequestId)
                return;
            if (command.RequestId == seat.LastRequestId && seat.LastResult != null)
            {
                from.Send(seat.LastResult);
                return;
            }

            seat.LastRequestId = command.RequestId;
            string name = MessageTypes.NameOf(command.GetType());
            CommandOutcome outcome = Guard($"running {seat.Team} {name}", () => Apply(seat.Team, command));

            _logger.LogInformation("Session {Session} {Team} {Command}#{Request}: {Result}",
                Id, seat.Team, name, command.RequestId, outcome.Success ? "ok" : outcome.Reason);

            // 바뀐 상태를 먼저 보내, 보낸 쪽이 결과를 받았을 때는 이미 새 상태로 그려져 있게 한다.
            // 상태를 보내지 못해(시점 만들기 실패) 경기가 무효 처리되었으면 결과도 서버 오류로 보낸다.
            if (outcome.Events.Count > 0 && !BroadcastUpdate(outcome.Events))
                outcome = CommandOutcome.Aborted(Array.Empty<GameEvent>());

            seat.LastResult = new CommandResultMessage { RequestId = command.RequestId, Success = outcome.Success, Reason = outcome.Reason };
            from.Send(seat.LastResult);
            EndIfOver();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 재동기화 요청: 그 연결이 차이를 적용한 상태가 서버와 어긋났다. 그 좌석에만 이벤트 없이 전체 상태를 보내고, 이후 차이는 그 상태에서 잰다.
    /// 경기 중일 때만 답한다. 어긋남은 차이 계산이나 전송의 버그 신호라 경고로 남긴다.
    /// </summary>
    public async Task ResyncAsync(IGameClient from)
    {
        await _lock.WaitAsync();
        try
        {
            Seat? seat = SeatOf(from);
            if (seat == null || _state != GameSessionState.Running)
                return;

            _logger.LogWarning("Session {Session}: {Team} asked for a resync (its state did not match the changes)", Id, seat.Team);
            seat.Snapshots.Reset();
            SendViews("building a resync view", other => StateUpdate(other, Array.Empty<GameEvent>()), only: seat);
            EndIfOver();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>연결이 끊겼다. 경기 전이면 좌석만 비운다(다시 들어올 수 있다). 경기 중이면 재접속을 기다리거나(유예가 있을 때) 바로 끊김으로 끝낸다.</summary>
    public async Task LeaveAsync(IGameClient from)
    {
        await _lock.WaitAsync();
        try
        {
            Seat? seat = SeatOf(from);
            if (seat == null || _state == GameSessionState.Ended)
                return;

            if (_state == GameSessionState.WaitingForPlayers)
                _logger.LogInformation("Session {Session}: {Client} left before the start", Id, from.Id);
            Vacate(seat);
            EndIfOver();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 좌석의 연결이 떠났다(잠금 안에서. 끊김, 다른 곳에서 로그인). 경기 전이면 좌석만 비운다(다시 들어올 수 있다).
    /// 경기 중이면 재접속을 기다리거나(유예가 있을 때) 바로 끊김으로 끝낸다(부른 쪽이 EndIfOver 를 부른다).
    /// </summary>
    private void Vacate(Seat seat)
    {
        seat.Client = null;
        if (_state != GameSessionState.Running)
            return;

        if (_options.ReconnectGrace > TimeSpan.Zero)
            WaitForReconnect(seat);
        else
            EndByDisconnect(seat);
    }

    /// <summary>비어 있는 좌석에 들어와야 하는 남은 시간(잠금 안에서): 경기 중이면 재접속 유예의 남은 시간, 입장 대기 중이면 입장 시간의 남은 시간.</summary>
    private TimeSpan TimeLeftOf(Seat seat)
    {
        DateTimeOffset deadline = _state == GameSessionState.Running ? seat.ReconnectDeadline : _enterDeadline;
        TimeSpan left = deadline - _time.GetUtcNow();
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>
    /// 서버를 끄기 전에 세션을 끝낸다. 경기 중이면 승자 없이 무효 처리해(GameEndReason.Aborted) 양쪽에 보내고, 입장 대기 중이면 취소한다.
    /// 앉은 연결에 이유(서버 점검)를 알리고 닫는다. 서버 오류가 아니므로 재현 기록은 남기지 않는다.
    /// </summary>
    public void Shutdown()
    {
        _lock.Wait();
        try
        {
            if (_state == GameSessionState.Ended)
                return;

            bool running = _state == GameSessionState.Running;
            _logger.LogInformation("Session {Session}: server shutting down, {Result}", Id, running ? "match aborted" : "cancelled");
            try
            {
                if (running)
                {
                    IReadOnlyList<GameEvent> events = _game.Abort();
                    if (events.Count > 0)
                        BroadcastUpdate(events);
                }
            }
            finally
            {
                // 무효 처리 이벤트 뒤에 이유를 보낸다(Aborted 만으로는 서버 오류인지 점검인지 알 수 없다).
                SendError(ConnectionErrors.Maintenance);
                End("server shutdown");
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private void StartMatch()
    {
        _state = GameSessionState.Running;
        _enterTimer?.Dispose();
        _enterTimer = null;
        _logger.LogInformation("Session {Session} started", Id);
        RestartTurnTimerIfNeeded();
        SendViews("building match start", MatchStarted);
    }

    private MatchStartedMessage MatchStarted(Seat seat)
    {
        GameSnapshot snapshot = _game.GetSnapshot(seat.Team);
        seat.Snapshots.SentFull(snapshot);
        return new MatchStartedMessage
        {
            YourTeam = seat.Team,
            Snapshot = snapshot,
            TurnTimeLeftMs = TurnTimeLeftMs(),
            Players = _seats.Select(other => new MatchPlayer { Team = other.Team, Nickname = other.Player.Nickname, PlayerId = other.Player.PlayerId }).ToList(),
        };
    }

    private async Task OnEnterTimeoutAsync()
    {
        await _lock.WaitAsync();
        try
        {
            if (_state != GameSessionState.WaitingForPlayers)
                return;

            _logger.LogInformation("Session {Session}: not every seat entered within {Seconds}s, cancelled", Id, _options.EnterTimeout.TotalSeconds);
            SendError(ConnectionErrors.MatchCancelled);
            End("match cancelled");
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>끊긴 좌석의 재접속을 기다린다. 상대에게 끊겼다는 사실과 남은 시간을 알린다.</summary>
    private void WaitForReconnect(Seat seat)
    {
        int round = ++seat.ReconnectRound;
        seat.ReconnectTimer?.Dispose();
        seat.ReconnectDeadline = _time.GetUtcNow() + _options.ReconnectGrace;
        seat.ReconnectTimer = _time.CreateTimer(_ => Fire(() => OnReconnectTimeoutAsync(seat, round), "reconnect timeout"),
            null, _options.ReconnectGrace, Timeout.InfiniteTimeSpan);
        _logger.LogInformation("Session {Session}: {Team} disconnected, waiting {Seconds}s to reconnect", Id, seat.Team, _options.ReconnectGrace.TotalSeconds);
        OpponentOf(seat).Client?.Send(ConnectionOf(seat));
    }

    /// <summary>
    /// 경기 중인 좌석에 새 연결이 앉았다(끊겼다 돌아왔거나 앞 연결을 넘겨받음). 재접속 타이머를 멈추고 그 좌석에만 지금 상태를 보낸다.
    /// 끊겼다 돌아온 것이면 상대에게 알리고, 상대가 끊겨 있으면 돌아온 쪽에 알린다.
    /// </summary>
    private void Reconnect(Seat seat)
    {
        bool wasAway = seat.ReconnectTimer != null;
        seat.ReconnectRound++;
        seat.ReconnectTimer?.Dispose();
        seat.ReconnectTimer = null;
        if (!SendViews("building the reconnect view", MatchStarted, only: seat))
            return;

        Seat opponent = OpponentOf(seat);
        if (wasAway)
            opponent.Client?.Send(ConnectionOf(seat));
        if (opponent.ReconnectTimer != null)
            seat.Client?.Send(ConnectionOf(opponent));
    }

    /// <summary>그 좌석의 연결 상태를 상대에게 알리는 메시지(끊겨 있으면 재접속을 기다리는 남은 시간).</summary>
    private OpponentConnectionMessage ConnectionOf(Seat seat)
    {
        if (seat.ReconnectTimer == null)
            return new OpponentConnectionMessage { Connected = true };

        int left = Math.Max(0, (int)(seat.ReconnectDeadline - _time.GetUtcNow()).TotalMilliseconds);
        return new OpponentConnectionMessage { Connected = false, ReconnectTimeLeftMs = left };
    }

    private async Task OnReconnectTimeoutAsync(Seat seat, int round)
    {
        await _lock.WaitAsync();
        try
        {
            if (seat.ReconnectRound != round || seat.Client != null || _state != GameSessionState.Running)
                return;

            seat.ReconnectTimer?.Dispose();
            seat.ReconnectTimer = null;
            EndByDisconnect(seat);
            EndIfOver();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>끊긴 좌석의 팀이 끊김으로 진다(배치 단계면 승자 없이 끝난다).</summary>
    private void EndByDisconnect(Seat seat)
    {
        CommandOutcome outcome = Guard($"handling disconnect of {seat.Team}", () => Apply(seat.Team, null));
        if (outcome.Events.Count > 0)
        {
            _logger.LogInformation("Session {Session}: {Team} disconnected, game ended", Id, seat.Team);
            BroadcastUpdate(outcome.Events);
        }
    }

    /// <summary>
    /// 턴(배치 단계면 배치) 시간이 다 되었다. 그 턴이 아직 진행 중이면 현재 팀의 턴을 끝낸다.
    /// 배치 단계면 아직 배치하지 않은 팀을 무작위로 배치한다(두 팀 모두 배치되면 전투가 시작된다).
    /// </summary>
    private async Task OnTurnTimeoutAsync(int turnNumber)
    {
        await _lock.WaitAsync();
        try
        {
            if (_state != GameSessionState.Running || _game.State.IsGameOver || _game.State.TurnNumber != turnNumber)
                return;

            CommandOutcome outcome = Guard($"handling timeout of turn {turnNumber}",
                () => _game.State.Phase == GamePhase.Setup ? PlaceRemainingTeams() : EndCurrentTurn(turnNumber));
            if (outcome.Events.Count > 0)
                BroadcastUpdate(outcome.Events);
            EndIfOver();
        }
        finally
        {
            _lock.Release();
        }
    }

    private CommandOutcome EndCurrentTurn(int turnNumber)
    {
        Team team = _game.State.CurrentTeam;
        _logger.LogInformation("Session {Session}: turn {Turn} ({Team}) timed out, ending turn", Id, turnNumber, team);
        return ApplyOnBehalf(team, new EndTurnMessage { TurnNumber = turnNumber });
    }

    private CommandOutcome PlaceRemainingTeams()
    {
        var events = new List<GameEvent>();
        foreach (Seat seat in _seats.Where(seat => !_game.State.GetPlayer(seat.Team).HasPlaced))
        {
            _logger.LogInformation("Session {Session}: setup timed out, placing {Team} at random", Id, seat.Team);
            PlaceUnitsRequest placement = OnlineMatch.RandomPlacement(_game, seat.Team, _placementRandom);
            events.AddRange(ApplyOnBehalf(seat.Team, new PlaceUnitsMessage
            {
                TurnNumber = _game.State.TurnNumber,
                Placements = placement.Placements
                    .Select(unit => new PlacementEntry { CharacterId = unit.CharacterId, Position = unit.Position })
                    .ToList(),
            }).Events);
        }

        return CommandOutcome.Ok(events);
    }

    /// <summary>서버가 시간 초과로 그 팀 대신 내는 명령. 규칙에 맞게 만들므로 거절되면 코어 이상으로 보고 예외를 던진다(Guard 가 무효 처리).</summary>
    private CommandOutcome ApplyOnBehalf(Team team, CommandMessage command)
    {
        CommandOutcome outcome = Apply(team, command);
        if (!outcome.Success)
            throw new InvalidOperationException($"서버가 {team} 대신 낸 {MessageTypes.NameOf(command.GetType())} 명령이 거절됨: {outcome.Reason}");

        return outcome;
    }

    /// <summary>
    /// 경기를 바꾸는 일 하나를 실행한다: 명령(클라이언트가 보낸 것, 서버가 시간 초과로 대신 낸 것), 또는 command 가 null 이면 연결 끊김.
    /// 재현할 때와 같은 경로(MatchRecord.Run)로 실행하고, 상태를 바꾼 일만 재현 기록에 넣는다(거절된 명령은 상태를 바꾸지 않는다).
    /// 예외를 낸 일도 넣은 뒤 다시 던진다(그 오류를 재현할 수 있게. 무효 처리는 Guard 가 한다).
    /// </summary>
    private CommandOutcome Apply(Team team, CommandMessage? command)
    {
        if (_game.State.IsGameOver)
            return CommandOutcome.Fail(RequestFailures.GameOver);

        CommandOutcome outcome;
        try
        {
            outcome = MatchRecord.Run(_game, team, command);
        }
        catch
        {
            _record.Add(team, command);
            throw;
        }

        if (outcome.Success)
            _record.Add(team, command);
        return outcome;
    }

    /// <summary>
    /// 경기를 바꾸는 처리를 실행한다(잠금 안에서). 코어가 예외를 던지면 상태가 처리 도중에 멈췄을 수 있으므로
    /// 경기를 무효 처리하고 그 종료 이벤트를 결과로 돌려준다(이미 끝난 경기면 빈 목록).
    /// </summary>
    private CommandOutcome Guard(string doing, Func<CommandOutcome> change)
    {
        try
        {
            return change();
        }
        catch (Exception exception)
        {
            return CommandOutcome.Aborted(Abort(exception, doing));
        }
    }

    /// <summary>
    /// 서버 오류로 경기를 무효 처리한다(이미 끝났으면 빈 목록). 오류와 함께 재현 기록을 로그에 남긴다:
    /// replay 값을 MatchRecord.Replay(json, GameSessionOptions.CreateGame) 에 넣으면 같은 경기를 같은 순서로 다시 진행해 같은 오류를 낸다.
    /// </summary>
    private IReadOnlyList<GameEvent> Abort(Exception exception, string doing)
    {
        _logger.LogError(exception, "Session {Session}: core error while {Doing}; match aborted. seed={Seed} replay={Replay}",
            Id, doing, _record.Seed, _record.ToJson());
        _abortedByError = true;
        return _game.Abort();
    }

    /// <summary>
    /// 바뀐 상태를 양쪽에 각자의 시점으로 걸러 보낸다(잠금 안에서 호출). 턴이 바뀌었으면 턴 시간을 새로 잰다.
    /// 시점을 만들지 못해 경기를 무효 처리했으면 false.
    /// </summary>
    private bool BroadcastUpdate(IReadOnlyList<GameEvent> events)
    {
        RestartTurnTimerIfNeeded();
        return SendViews("building state updates", seat => StateUpdate(seat, events));
    }

    /// <summary>그 좌석 시점의 상태 갱신. 상태는 그 좌석에 마지막으로 보낸 스냅샷과의 차이로 담는다(앞에 보낸 것이 없으면 전체).</summary>
    private StateUpdateMessage StateUpdate(Seat seat, IReadOnlyList<GameEvent> events)
    {
        var update = new StateUpdateMessage
        {
            Events = _game.GetVisibleEvents(seat.Team, events).Select(ProtocolJson.Wrap).ToList(),
            TurnTimeLeftMs = TurnTimeLeftMs(),
        };
        seat.Snapshots.Fill(update, _game.GetSnapshot(seat.Team));
        return update;
    }

    /// <summary>
    /// 각 좌석의 시점으로 만든 메시지를 보낸다(잠금 안에서 호출. only 가 있으면 그 좌석에만). 다 만든 뒤에 보내므로 일부만 가는 일은 없다.
    /// 끊긴 좌석의 메시지도 만든다(시점 만들기 오류를 좌석 상태와 상관없이 잡는다).
    /// 만들다 예외가 나면(코어 상태 이상) 경기를 무효 처리하고 false 를 돌려준다. 종료 이벤트도 시점을 만들어야 보낼 수 있어 보내지 못하고,
    /// 이유(MatchAborted)는 세션을 끝낼 때(EndIfOver) 알린다.
    /// </summary>
    private bool SendViews(string doing, Func<Seat, ServerMessage> build, Seat? only = null)
    {
        List<(Seat Seat, ServerMessage Message)> messages;
        try
        {
            messages = _seats.Where(seat => only == null || seat == only).Select(seat => (seat, build(seat))).ToList();
        }
        catch (Exception exception)
        {
            Abort(exception, doing);
            return false;
        }

        foreach ((Seat seat, ServerMessage message) in messages)
            seat.Client?.Send(message);
        return true;
    }

    private void RestartTurnTimerIfNeeded()
    {
        GameState state = _game.State;
        int? turn = state.IsGameOver ? null : state.TurnNumber;
        if (turn == _timedTurn)
            return;

        _turnTimer?.Dispose();
        _turnTimer = null;
        _timedTurn = turn;
        if (turn == null)
            return;

        TimeSpan limit = state.Phase == GamePhase.Setup ? _options.SetupTime : _options.TurnTime;
        _turnDeadline = _time.GetUtcNow() + limit;
        int turnNumber = turn.Value;
        _turnTimer = _time.CreateTimer(_ => Fire(() => OnTurnTimeoutAsync(turnNumber), $"timeout of turn {turnNumber}"),
            null, limit, Timeout.InfiniteTimeSpan);
    }

    private int? TurnTimeLeftMs()
    {
        if (_timedTurn == null)
            return null;

        return Math.Max(0, (int)(_turnDeadline - _time.GetUtcNow()).TotalMilliseconds);
    }

    /// <summary>
    /// 경기가 끝났으면 세션을 끝낸다(잠금 안에서). 서버 오류로 무효 처리되었으면 종료 이벤트 뒤에 그 이유(MatchAborted)를 알린다
    /// (GameEndReason.Aborted 만으로는 서버 오류인지 점검인지 알 수 없다).
    /// </summary>
    private void EndIfOver()
    {
        if (_state == GameSessionState.Ended || !_game.State.IsGameOver)
            return;

        if (_abortedByError)
            SendError(ConnectionErrors.MatchAborted);
        End(_abortedByError ? "match aborted" : "game over");
    }

    /// <summary>앉아 있는 연결 모두에 연결 오류를 알린다(잠금 안에서).</summary>
    private void SendError(string code)
    {
        foreach (Seat seat in _seats)
            seat.Client?.Send(new ErrorMessage { Code = code });
    }

    /// <summary>세션을 끝낸다(잠금 안에서): 타이머를 멈추고, 앉아 있는 연결을 닫고, GameHost 목록에서 빠진다.</summary>
    private void End(string reason)
    {
        _state = GameSessionState.Ended;
        _turnTimer?.Dispose();
        _turnTimer = null;
        _timedTurn = null;
        _enterTimer?.Dispose();
        _enterTimer = null;
        foreach (Seat seat in _seats)
        {
            seat.ReconnectTimer?.Dispose();
            seat.ReconnectTimer = null;
            seat.Client?.Close(reason);
        }

        _onEnded(this);
    }

    /// <summary>타이머 콜백에서 비동기 처리를 시작한다. 그 처리의 예상 밖 예외(코어 예외는 Guard 가 받는다)는 로그에 남긴다.</summary>
    private void Fire(Func<Task> work, string doing)
    {
        _ = FireAsync(work, doing);
    }

    private async Task FireAsync(Func<Task> work, string doing)
    {
        try
        {
            await work();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Session {Session}: unexpected error while handling {Doing}", Id, doing);
        }
    }

    private Seat? SeatOf(IGameClient client) => _seats.FirstOrDefault(seat => seat.Client == client);

    private Seat OpponentOf(Seat seat) => _seats.Single(other => other != seat);
}
