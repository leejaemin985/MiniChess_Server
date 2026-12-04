using MiniChess.Core.Common;
using MiniChess.Core.Controller;
using MiniChess.Core.Events;
using MiniChess.Core.State;
using MiniChess.Protocol;
using MiniChess.Server.Connections;

namespace MiniChess.Server.Matches;

/// <summary>
/// 경기 하나. 코어 GameController 를 소유하고, 두 연결의 명령과 턴 시간 초과, 끊김을 한 번에 하나씩 처리한다(경기 상태는 이 방만 바꾼다).
/// 연결의 팀은 방이 정하며, 각 연결에는 자기 팀 시점으로 거른 스냅샷/이벤트만 보낸다(상대 덫, 포격 조준 칸, 배치 단계의 상대 배치 등은 빠진다).
///   - 끊김: 남은 쪽 승리로 바로 끝낸다(재접속 없음). 배치 단계에 끊기면 승자 없이 끝낸다.
///   - 턴 시간 초과(MatchOptions.TurnTime): 서버가 그 팀 대신 턴 종료 명령을 낸다.
///   - 배치 시간 초과(MatchOptions.SetupTime): 서버가 아직 배치하지 않은 팀 대신 무작위 배치 명령을 낸다(OnlineMatch.RandomPlacement).
///   - 코어 예외: 상태가 처리 도중에 멈췄을 수 있으므로 경기를 무효 처리하고(승자 없음) 양쪽에 알린다.
///     경기를 바꾸는 코어 호출은 Guard 안에서, 시점(스냅샷, 이벤트) 만들기는 SendViews 안에서 하며, 둘 다 예외를 무효 처리로 바꾼다.
///     로그에 재현 기록(MatchRecord: 시드와 상태를 바꾼 일의 순서)을 남겨 MatchRecord.Replay 로 같은 오류를 다시 일으킬 수 있다.
/// 경기가 끝나면 두 연결을 닫는다. 보내기는 큐에 넣기만 하므로 잠금을 쥔 채 네트워크를 기다리지 않는다.
/// </summary>
public sealed class MatchRoom
{
    private sealed class Seat
    {
        public required PlayerConnection Connection { get; init; }
        public required Team Team { get; init; }

        /// <summary>처리한 마지막 요청 번호. 같은 번호가 다시 오면 저장해 둔 결과를 다시 보내고, 더 작은 번호는 무시한다.</summary>
        public int LastRequestId { get; set; }

        public CommandResultMessage? LastResult { get; set; }
    }

    private const string AbortedNotice = "서버 오류로 경기가 무효 처리되었습니다";

    private readonly GameController _game;
    private readonly Seat[] _seats;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly MatchOptions _options;
    private readonly ILogger _logger;

    /// <summary>
    /// 배치 시간 초과 때 무작위 배치에 쓰는 난수. 경기 시드와 따로 만든다(경기 시드에서 만들면 배치 결과로 시드를 좁혀 이후 토큰과 점령 보상을 짐작할 수 있다).
    /// 배치 결과는 재현 기록에 배치 명령으로 남으므로 재현에는 이 난수가 필요 없다.
    /// </summary>
    private readonly IRandomSource _placementRandom;

    /// <summary>시드와 경기 상태를 바꾼 일의 순서. 서버 오류로 무효 처리할 때 로그에 남긴다.</summary>
    private readonly MatchRecord _record;

    /// <summary>시간을 재고 있는 턴 번호(배치 단계는 0)와 마감 시각. 경기가 끝났으면 null.</summary>
    private int? _timedTurn;
    private DateTime _turnDeadline;
    private CancellationTokenSource? _turnTimer;

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];

    public MatchRoom(PlayerConnection player1, PlayerConnection player2, MatchOptions options, ILogger<MatchRoom> logger)
    {
        _options = options;
        _logger = logger;
        _seats = new[]
        {
            new Seat { Connection = player1, Team = Team.Player1 },
            new Seat { Connection = player2, Team = Team.Player2 },
        };

        // 시드와 명령 순서만 있으면 경기를 그대로 재현할 수 있다. 시드는 클라이언트에 보내지 않는다(무작위 결과를 미리 알 수 있다).
        long seed = GameRandom.NewSeed();
        _game = options.CreateGame(seed);
        _placementRandom = new SeededRandomSource(GameRandom.NewSeed());
        _record = new MatchRecord(seed);
        _logger.LogInformation("Match {Match} created: seed={Seed}, P1={P1}, P2={P2}", Id, seed, player1.Id, player2.Id);
    }

    /// <summary>
    /// 양쪽에 경기 시작을 보내고 배치 시간을 잰다. 로비가 짝지으면서 두 연결에 방을 알려 주기 전에 부른다.
    /// 그래야 짝짓기 직후 한쪽이 끊겨도 경기 시작이 종료 알림보다 먼저 나간다.
    /// </summary>
    public void Start()
    {
        _lock.Wait();
        try
        {
            RestartTurnTimerIfNeeded();
            SendViews("building match start", seat => new MatchStartedMessage
            {
                YourTeam = seat.Team, Snapshot = _game.GetSnapshot(seat.Team), TurnTimeLeftMs = TurnTimeLeftMs(),
            });
        }
        finally
        {
            _lock.Release();
        }

        CloseIfOver();
    }

    public async Task HandleAsync(PlayerConnection from, CommandMessage command)
    {
        await _lock.WaitAsync();
        try
        {
            Seat seat = SeatOf(from);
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

            _logger.LogInformation("Match {Match} {Team} {Command}#{Request}: {Result}",
                Id, seat.Team, name, command.RequestId, outcome.Success ? "ok" : outcome.Reason);

            // 바뀐 상태를 먼저 보내, 보낸 쪽이 결과를 받았을 때는 이미 새 상태로 그려져 있게 한다.
            // 상태를 보내지 못해(시점 만들기 실패) 경기가 무효 처리되었으면 결과도 서버 오류로 보낸다.
            if (outcome.Events.Count > 0 && !BroadcastUpdate(outcome.Events))
                outcome = CommandOutcome.Aborted(Array.Empty<GameEvent>());

            seat.LastResult = new CommandResultMessage { RequestId = command.RequestId, Success = outcome.Success, Reason = outcome.Reason };
            from.Send(seat.LastResult);
        }
        finally
        {
            _lock.Release();
        }

        CloseIfOver();
    }

    /// <summary>연결이 끊겼다. 진행 중이면 남은 쪽 승리로 끝낸다.</summary>
    public async Task DisconnectAsync(PlayerConnection from)
    {
        await _lock.WaitAsync();
        try
        {
            Team team = SeatOf(from).Team;
            CommandOutcome outcome = Guard($"handling disconnect of {team}", () => Apply(team, null));
            if (outcome.Events.Count > 0)
            {
                _logger.LogInformation("Match {Match}: {Connection} disconnected, game ended", Id, from.Id);
                BroadcastUpdate(outcome.Events);
            }
        }
        finally
        {
            _lock.Release();
        }

        CloseIfOver();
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
            if (_game.State.IsGameOver || _game.State.TurnNumber != turnNumber)
                return;

            CommandOutcome outcome = Guard($"handling timeout of turn {turnNumber}",
                () => _game.State.Phase == GamePhase.Setup ? PlaceRemainingTeams() : EndCurrentTurn(turnNumber));
            if (outcome.Events.Count > 0)
                BroadcastUpdate(outcome.Events);
        }
        finally
        {
            _lock.Release();
        }

        CloseIfOver();
    }

    private CommandOutcome EndCurrentTurn(int turnNumber)
    {
        Team team = _game.State.CurrentTeam;
        _logger.LogInformation("Match {Match}: turn {Turn} ({Team}) timed out, ending turn", Id, turnNumber, team);
        return ApplyOnBehalf(team, new EndTurnMessage { TurnNumber = turnNumber });
    }

    private CommandOutcome PlaceRemainingTeams()
    {
        var events = new List<GameEvent>();
        foreach (Seat seat in _seats.Where(seat => !_game.State.GetPlayer(seat.Team).HasPlaced))
        {
            _logger.LogInformation("Match {Match}: setup timed out, placing {Team} at random", Id, seat.Team);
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
            return CommandOutcome.Fail(CommandOutcome.GameOver);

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
    /// replay 값을 MatchRecord.Replay(json, MatchOptions.CreateGame) 에 넣으면 같은 경기를 같은 순서로 다시 진행해 같은 오류를 낸다.
    /// </summary>
    private IReadOnlyList<GameEvent> Abort(Exception exception, string doing)
    {
        _logger.LogError(exception, "Match {Match}: core error while {Doing}; match aborted. seed={Seed} replay={Replay}",
            Id, doing, _record.Seed, _record.ToJson());
        return _game.Abort();
    }

    /// <summary>
    /// 바뀐 상태를 양쪽에 각자의 시점으로 걸러 보낸다(잠금 안에서 호출). 턴이 바뀌었으면 턴 시간을 새로 잰다.
    /// 시점을 만들지 못해 경기를 무효 처리했으면 false.
    /// </summary>
    private bool BroadcastUpdate(IReadOnlyList<GameEvent> events)
    {
        RestartTurnTimerIfNeeded();
        return SendViews("building state updates", seat => new StateUpdateMessage
        {
            Events = _game.GetVisibleEvents(seat.Team, events).Select(ProtocolJson.Wrap).ToList(),
            Snapshot = _game.GetSnapshot(seat.Team),
            TurnTimeLeftMs = TurnTimeLeftMs(),
        });
    }

    /// <summary>
    /// 양쪽에 각자의 시점으로 만든 메시지를 보낸다(잠금 안에서 호출). 둘 다 만든 뒤에 보내므로 한쪽에만 가는 일은 없다.
    /// 만들다 예외가 나면(코어 상태 이상) 경기를 무효 처리하고 오류만 알린 뒤 false 를 돌려준다(종료 이벤트도 시점을 만들어야 보낼 수 있다).
    /// </summary>
    private bool SendViews(string doing, Func<Seat, ServerMessage> build)
    {
        List<(Seat Seat, ServerMessage Message)> messages;
        try
        {
            messages = _seats.Select(seat => (seat, build(seat))).ToList();
        }
        catch (Exception exception)
        {
            Abort(exception, doing);
            foreach (Seat seat in _seats)
                seat.Connection.Send(new ErrorMessage { Message = AbortedNotice });
            return false;
        }

        foreach ((Seat seat, ServerMessage message) in messages)
            seat.Connection.Send(message);
        return true;
    }

    private void RestartTurnTimerIfNeeded()
    {
        GameState state = _game.State;
        int? turn = state.IsGameOver ? null : state.TurnNumber;
        if (turn == _timedTurn)
            return;

        _turnTimer?.Cancel();
        _turnTimer = null;
        _timedTurn = turn;
        if (turn == null)
            return;

        var timer = new CancellationTokenSource();
        _turnTimer = timer;
        TimeSpan limit = state.Phase == GamePhase.Setup ? _options.SetupTime : _options.TurnTime;
        _turnDeadline = DateTime.UtcNow + limit;
        int turnNumber = turn.Value;
        _ = Task.Delay(limit, timer.Token).ContinueWith(
            delay => delay.IsCompletedSuccessfully ? OnTurnTimeoutAsync(turnNumber) : Task.CompletedTask,
            TaskScheduler.Default).Unwrap();
    }

    private int? TurnTimeLeftMs()
    {
        if (_timedTurn == null)
            return null;

        return Math.Max(0, (int)(_turnDeadline - DateTime.UtcNow).TotalMilliseconds);
    }

    private void CloseIfOver()
    {
        if (!_game.State.IsGameOver)
            return;

        _turnTimer?.Cancel();
        foreach (Seat seat in _seats)
            seat.Connection.Close("game over");
    }

    private Seat SeatOf(PlayerConnection connection) => _seats.First(seat => seat.Connection == connection);
}
