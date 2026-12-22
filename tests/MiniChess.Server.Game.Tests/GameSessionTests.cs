using MiniChess.Core.Characters.Pieces;
using MiniChess.Core.Common;
using MiniChess.Core.Controller;
using MiniChess.Core.Events;
using MiniChess.Core.Skills;
using MiniChess.Core.Skills.Areas;
using MiniChess.Core.Skills.Targeting;
using MiniChess.Core.Snapshots;
using MiniChess.Core.State;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Protocol.Requests;
using MiniChess.Server.Game.Tests.Support;

namespace MiniChess.Server.Game.Tests;

/// <summary>
/// 인게임 세션: 토큰 입장, 경기 시작, 시간 초과, 끊김과 재접속, 코어 예외.
/// 가짜 연결과 가짜 시계로 소켓과 실제 대기 없이 본다(WebSocket 흐름은 MiniChess.Server.Tests).
/// </summary>
public class GameSessionTests
{
    #region Enter

    // 두 좌석이 다 들어와야 경기가 시작되고, 각자 자기 팀 시점의 상태와 배치 남은 시간, 두 팀의 플레이어(닉네임, PlayerId)를 받는다.
    [Fact]
    public void BothSeatsEntered_StartsTheMatch_WithEachTeamsView()
    {
        var session = new TestSession();

        session.Enter(Team.Player1, session.P1);
        Assert.Empty(session.P1.Received);
        session.Enter(Team.Player2, session.P2);

        foreach (Team team in new[] { Team.Player1, Team.Player2 })
        {
            MatchStartedMessage started = session.ClientOf(team).Last<MatchStartedMessage>();
            Assert.Equal(team, started.YourTeam);
            Assert.Equal(team, started.Snapshot.Viewer);
            Assert.Equal((int)session.Options.SetupTime.TotalMilliseconds, started.TurnTimeLeftMs);
            Assert.Equal(
                new[] { (Team.Player1, TestSession.Player1.Nickname, TestSession.Player1.PlayerId), (Team.Player2, TestSession.Player2.Nickname, TestSession.Player2.PlayerId) },
                started.Players.Select(player => (player.Team, player.Nickname, player.PlayerId)));
        }
    }

    [Fact]
    public void Enter_IsRejected_WithoutTheRightToken()
    {
        var session = new TestSession();

        Assert.Equal("unknown session", Denied(session.Host.Enter("unknown", session.Ticket.Player1Token, session.P1)));
        Assert.Equal("wrong token", Denied(session.Host.Enter(session.Ticket.SessionId, "wrong", session.P1)));
        Assert.Equal("wrong token", Denied(session.Host.Enter(session.Ticket.SessionId, null, session.P1)));
        Assert.Equal("wrong token", Denied(session.Host.Enter(session.Ticket.SessionId, session.Ticket.Player1Token + "x", session.P1)));
    }

    /// <summary>입장 거절(EntryDenied)인지 확인하고 로그용 설명을 돌려준다.</summary>
    private static string Denied(EnterResult result)
    {
        Assert.Equal(ConnectionErrors.EntryDenied, result.Rejection?.Code);
        return result.Rejection!.Detail;
    }

    // 상대가 입장하기 전에 보낸 명령은 연결 오류가 아니라 그 요청의 실패(NotReady)로 답한다.
    [Fact]
    public async Task Command_BeforeTheOpponentEnters_IsRejected()
    {
        var session = new TestSession();
        GameSeat seat = session.Enter(Team.Player1, session.P1);

        await seat.HandleAsync(new EndTurnMessage { RequestId = 1 });

        CommandResultMessage result = Assert.IsType<CommandResultMessage>(Assert.Single(session.P1.Received));
        Assert.Equal((1, false, RequestFailures.NotReady), (result.RequestId, result.Success, result.Reason));
    }

    // 입장 시간 안에 두 좌석이 다 차지 않으면 경기를 시작하지 않고 취소한다. 남은 토큰으로는 더 들어올 수 없다.
    [Fact]
    public void EnterTimeout_CancelsTheSession()
    {
        var session = new TestSession();
        session.Enter(Team.Player1, session.P1);

        session.Time.Advance(session.Options.EnterTimeout);

        Assert.Equal(ConnectionErrors.MatchCancelled, session.P1.Last<ErrorMessage>().Code);
        Assert.NotNull(session.P1.ClosedWith);
        Assert.Equal(0, session.Host.Count);
        Assert.False(session.Host.Enter(session.Ticket.SessionId, session.Ticket.Player2Token, session.P2).IsEntered);
    }

    // 취소된 세션에 닫히기 전의 연결이 늦게 보낸 명령은 경기에 넣지 않는다(취소된 경기는 시작하지 않은 채 남아 있다).
    [Fact]
    public async Task Command_AfterTheSessionWasCancelled_IsNotApplied()
    {
        var session = new TestSession();
        GameSeat seat = session.Enter(Team.Player1, session.P1);
        session.Time.Advance(session.Options.EnterTimeout);

        await seat.HandleAsync(TestSession.Placement(OnlineMatch.Create(0).GetSnapshot(Team.Player1), Team.Player1, requestId: 1));

        Assert.Equal(RequestFailures.GameOver, session.P1.Last<CommandResultMessage>().Reason);
        Assert.Empty(session.P1.Received.OfType<StateUpdateMessage>());
    }

    // 경기 전에 나가면 좌석만 비고, 같은 토큰으로 다시 들어올 수 있다.
    [Fact]
    public async Task LeavingBeforeTheStart_FreesTheSeat_ForTheSameToken()
    {
        var session = new TestSession();
        await session.Enter(Team.Player1, session.P1).LeaveAsync();
        var back = new FakeClient("p1-back");

        session.Enter(Team.Player1, back);
        session.Enter(Team.Player2, session.P2);

        Assert.Equal(Team.Player1, back.Last<MatchStartedMessage>().YourTeam);
        Assert.Empty(session.P1.Received);
    }

    #endregion

    #region Timeouts

    // 배치 시간이 다 되면 배치하지 않은 팀을 무작위로 배치하고 전투가 시작된다(먼저 배치한 팀의 배치는 그대로).
    [Fact]
    public async Task SetupTimeout_PlacesTheRemainingTeamAtRandom_AndStartsTheBattle()
    {
        TestSession session = TestSession.Started();
        await session.SeatOf(Team.Player1).HandleAsync(session.Placement(Team.Player1, requestId: 1));

        session.Time.Advance(session.Options.SetupTime);

        Assert.Single(session.P2.Events<TurnStartedEvent>());
        IReadOnlyList<UnitSnapshot> units = session.P2.Snapshot.Units;
        Assert.Equal(8, units.Count(unit => unit.Position.HasValue));
        Assert.Contains(units, unit => unit.Team == Team.Player1 && unit.CharacterId == ChemistPiece.PieceId);
    }

    // 턴 시간이 다 되면 서버가 그 팀 대신 턴을 끝낸다. 그 전에는 끝내지 않는다.
    [Fact]
    public async Task TurnTimeout_EndsTheTurnOfTheTeamOnTurn()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();
        Team first = session.P1.Events<TurnStartedEvent>().Single().Team;

        session.Time.Advance(session.Options.TurnTime - TimeSpan.FromMilliseconds(1));
        Assert.Empty(session.P1.Events<TurnEndedEvent>());
        session.Time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.All(session.Clients, client => Assert.Equal(first, client.Events<TurnEndedEvent>().Single().Team));
    }

    // 시간 초과를 처리하다 코어가 예외를 던져도(시작 칸이 모자라 무작위 배치 불가) 배치 단계에 멈추지 않고 경기를 무효 처리해 양쪽에 알린다.
    [Fact]
    public void SetupTimeoutError_AbortsTheMatch()
    {
        TestSession session = TestSession.Started(options => options.CreateGame = GameWithTooFewSpawnCells);

        session.Time.Advance(session.Options.SetupTime);

        foreach (FakeClient client in session.Clients)
        {
            Assert.Equal(GameEndReason.Aborted, client.Events<GameEndedEvent>().Single().Reason);
            AssertAbortedByError(client);
            Assert.NotNull(client.ClosedWith);
        }

        Assert.Equal(0, session.Host.Count);
    }

    /// <summary>팀당 유닛 수가 시작 칸보다 많아 무작위 배치(OnlineMatch.RandomPlacement)가 예외를 던지는 경기.</summary>
    private static GameController GameWithTooFewSpawnCells(long seed)
    {
        GameConfig config = OnlineMatch.CreateConfig(seed);
        config.Rules.Match.UnitsPerTeam = 99;
        return GameController.Create(config);
    }

    #endregion

    #region Disconnect and reconnect

    // 끊기면 상대에게 끊김과 재접속을 기다리는 남은 시간을 알린다. 유예가 지나도 돌아오지 않으면 남은 쪽이 이기고,
    // 세션이 끝나 같은 토큰으로도 들어올 수 없다.
    [Fact]
    public async Task DisconnectInBattle_TellsTheOpponent_AndTheOpponentWinsWhenTheGraceRunsOut()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();
        TimeSpan grace = session.Options.ReconnectGrace;

        await session.SeatOf(Team.Player1).LeaveAsync();

        OpponentConnectionMessage away = Assert.IsType<OpponentConnectionMessage>(session.P2.Received[^1]);
        Assert.False(away.Connected);
        Assert.Equal((int)grace.TotalMilliseconds, away.ReconnectTimeLeftMs);
        session.Time.Advance(grace - TimeSpan.FromSeconds(1));
        Assert.Empty(session.P2.Events<GameEndedEvent>());

        session.Time.Advance(TimeSpan.FromSeconds(1));

        GameEndedEvent ended = session.P2.Events<GameEndedEvent>().Single();
        Assert.Equal(Team.Player2, ended.Winner);
        Assert.Equal(GameEndReason.Disconnect, ended.Reason);
        Assert.NotNull(session.P2.ClosedWith);
        Assert.Equal(0, session.Host.Count);
        Assert.False(session.Host.Enter(session.Ticket.SessionId, session.Ticket.Player1Token, new FakeClient("late")).IsEntered);
    }

    // 배치 단계(전투 전)에 끊겨 돌아오지 않으면 승자 없이 끝난다. 싸우지 않고 이기는 것을 막는다.
    [Fact]
    public async Task DisconnectDuringSetup_NotComingBack_EndsWithoutAWinner()
    {
        TestSession session = TestSession.Started();

        await session.SeatOf(Team.Player1).LeaveAsync();
        session.Time.Advance(session.Options.ReconnectGrace);

        GameEndedEvent ended = session.P2.Events<GameEndedEvent>().Single();
        Assert.Null(ended.Winner);
        Assert.Equal(GameEndReason.Disconnect, ended.Reason);
    }

    // 재접속 유예가 0 이면 기다리지 않고 끊기는 즉시 끝낸다(상대에게 끊김을 따로 알리지 않는다).
    [Fact]
    public async Task WithoutAReconnectGrace_DisconnectEndsTheMatchAtOnce()
    {
        TestSession session = TestSession.Started(options => options.ReconnectGrace = TimeSpan.Zero);
        await session.PlaceBothAsync();

        await session.SeatOf(Team.Player1).LeaveAsync();

        Assert.Equal(Team.Player2, session.P2.Events<GameEndedEvent>().Single().Winner);
        Assert.Empty(session.P2.Received.OfType<OpponentConnectionMessage>());
        Assert.Equal(0, session.Host.Count);
    }

    // 유예 안에 같은 토큰으로 돌아오면 그 좌석에 다시 앉고 지금 상태를 받는다. 상대는 돌아왔다는 알림을 받는다.
    // 새 연결의 요청 번호는 1부터 다시 센다.
    [Fact]
    public async Task Reconnect_WithinTheGrace_RejoinsTheSeat_AndTellsTheOpponent()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();
        await session.SeatOf(Team.Player1).HandleAsync(new EndTurnMessage { RequestId = 3, TurnNumber = session.P1.Snapshot.TurnNumber });
        await session.SeatOf(Team.Player1).LeaveAsync();
        session.Time.Advance(session.Options.ReconnectGrace - TimeSpan.FromSeconds(1));

        var back = new FakeClient("p1-back");
        GameSeat seat = session.Enter(Team.Player1, back);

        MatchStartedMessage resync = Assert.IsType<MatchStartedMessage>(Assert.Single(back.Received));
        Assert.Equal(Team.Player1, resync.YourTeam);
        Assert.Equal(session.P2.Snapshot.TurnNumber, resync.Snapshot.TurnNumber);
        Assert.Equal(TestSession.Player2.PlayerId, resync.Players.Single(player => player.Team == Team.Player2).PlayerId);
        Assert.True(Assert.IsType<OpponentConnectionMessage>(session.P2.Received[^1]).Connected);
        await seat.HandleAsync(new EndTurnMessage { RequestId = 1, TurnNumber = resync.Snapshot.TurnNumber });
        Assert.Equal(1, back.Last<CommandResultMessage>().RequestId);

        session.Time.Advance(TimeSpan.FromSeconds(5));
        Assert.Empty(session.P2.Events<GameEndedEvent>());
        Assert.Equal(session.P2.Snapshot.TurnNumber, back.Snapshot.TurnNumber);
    }

    // 끊긴 동안의 상태 갱신은 그 좌석에 가지 않는다. 돌아오면 다시 받은 경기 시작 메시지(전체)를 기준으로 차이를 받는다.
    [Fact]
    public async Task Changes_AfterAReconnect_StartFromTheReconnectView()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();
        if (session.P1.Snapshot.CurrentTeam == Team.Player1)
            await session.SeatOf(Team.Player1).HandleAsync(new EndTurnMessage { RequestId = 2, TurnNumber = session.P1.Snapshot.TurnNumber });
        await session.SeatOf(Team.Player1).LeaveAsync();
        await session.SeatOf(Team.Player2).HandleAsync(new EndTurnMessage { RequestId = 2, TurnNumber = session.P2.Snapshot.TurnNumber });

        var back = new FakeClient("p1-back");
        GameSeat seat = session.Enter(Team.Player1, back);
        await seat.HandleAsync(new EndTurnMessage { RequestId = 1, TurnNumber = back.Snapshot.TurnNumber });

        Assert.NotNull(back.Last<StateUpdateMessage>().Changes);
        Assert.Equal(session.P2.Snapshot.TurnNumber, back.Snapshot.TurnNumber);
        Assert.Equal(session.P2.Snapshot.CurrentTeam, back.Snapshot.CurrentTeam);
    }

    // 경기 시작은 전체 스냅샷으로, 그 뒤의 상태 갱신은 차이와 해시로 간다. 받은 쪽이 차이를 적용하면 서버의 상태가 된다(FakeClient 가 해시로 확인).
    [Fact]
    public async Task StateUpdates_AfterTheStart_CarryOnlyChanges()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();

        Assert.All(session.Clients, client =>
        {
            Assert.NotNull(client.Last<MatchStartedMessage>().Snapshot);
            StateUpdateMessage update = client.Last<StateUpdateMessage>();
            Assert.Null(update.Snapshot);
            Assert.NotNull(update.Changes);
            Assert.NotNull(update.SnapshotHash);
            Assert.Equal(GamePhase.Battle, client.Snapshot.Phase);
        });
    }

    // 재동기화 요청에는 그 좌석에만 이벤트 없이 전체 상태를 보내고, 이후 차이는 그 상태에서 잰다. 어긋남은 경고로 남긴다.
    [Fact]
    public async Task Resync_SendsTheFullStateToThatSeatOnly()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();
        int opponentReceived = session.P2.Received.Count;

        await session.SeatOf(Team.Player1).ResyncAsync();

        StateUpdateMessage full = session.P1.Last<StateUpdateMessage>();
        Assert.NotNull(full.Snapshot);
        Assert.Null(full.Changes);
        Assert.Empty(full.Events);
        Assert.Equal(opponentReceived, session.P2.Received.Count);
        Assert.Contains(session.Logs.Messages, message => message.Contains("asked for a resync"));

        Team current = session.P1.Snapshot.CurrentTeam;
        await session.SeatOf(current).HandleAsync(new EndTurnMessage { RequestId = 2, TurnNumber = session.P1.Snapshot.TurnNumber });
        Assert.NotNull(session.P1.Last<StateUpdateMessage>().Changes);
        Assert.Equal(session.P2.Snapshot.TurnNumber, session.P1.Snapshot.TurnNumber);
    }

    // 경기 전의 재동기화 요청에는 답하지 않는다(아직 보낸 상태가 없다).
    [Fact]
    public async Task Resync_BeforeTheStart_IsIgnored()
    {
        var session = new TestSession();
        GameSeat seat = session.Enter(Team.Player1, session.P1);

        await seat.ResyncAsync();

        Assert.Empty(session.P1.Received.OfType<StateUpdateMessage>());
    }

    // 끊긴 동안에도 턴 시간은 흐른다. 끊긴 쪽의 턴이면 시간이 다 되어 서버가 대신 턴을 끝낸다.
    [Fact]
    public async Task TheTurnTimeKeepsRunning_WhileDisconnected()
    {
        TestSession session = TestSession.Started(options =>
        {
            options.TurnTime = TimeSpan.FromSeconds(5);
            options.ReconnectGrace = TimeSpan.FromSeconds(20);
        });
        await session.PlaceBothAsync();
        Team current = session.P1.Snapshot.CurrentTeam;
        Team other = current == Team.Player1 ? Team.Player2 : Team.Player1;

        await session.SeatOf(current).LeaveAsync();
        session.Time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(current, session.ClientOf(other).Events<TurnEndedEvent>().Single().Team);
        Assert.Equal(other, session.ClientOf(other).Snapshot.CurrentTeam);
        Assert.Empty(session.ClientOf(other).Events<GameEndedEvent>());
    }

    // 좌석에 앞 연결이 남아 있어도(망이 바뀌어 서버가 아직 끊긴 것으로 보지 못함) 같은 토큰의 새 연결이 넘겨받는다.
    // 앞 연결은 닫히고 그 명령은 버린다. 끊긴 적이 없으므로 상대에게는 알리지 않는다.
    [Fact]
    public async Task NewConnection_WithTheSameToken_TakesOverTheSeat()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();
        int seenByOpponent = session.P2.Received.Count;

        var fresh = new FakeClient("p1-fresh");
        GameSeat seat = session.Enter(Team.Player1, fresh);

        Assert.NotNull(session.P1.ClosedWith);
        Assert.Equal(Team.Player1, Assert.IsType<MatchStartedMessage>(Assert.Single(fresh.Received)).YourTeam);
        Assert.Equal(seenByOpponent, session.P2.Received.Count);

        int seenByOld = session.P1.Received.Count;
        await session.SeatOf(Team.Player1).HandleAsync(new EndTurnMessage { RequestId = 2, TurnNumber = fresh.Snapshot.TurnNumber });
        Assert.Equal(seenByOld, session.P1.Received.Count);

        await session.SeatOf(Team.Player1).LeaveAsync();
        session.Time.Advance(session.Options.ReconnectGrace);
        Assert.Empty(session.P2.Events<GameEndedEvent>());
        Assert.Equal(1, session.Host.Count);
        await seat.HandleAsync(new EndTurnMessage { RequestId = 1, TurnNumber = fresh.Snapshot.TurnNumber });
        Assert.Equal(1, fresh.Last<CommandResultMessage>().RequestId);
    }

    // 상대도 끊겨 있을 때 돌아오면, 돌아온 쪽은 지금 상태에 이어 상대가 끊겼다는 것과 남은 시간을 받는다.
    [Fact]
    public async Task ReturningWhileTheOpponentIsAway_TellsTheReturner()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();
        await session.SeatOf(Team.Player2).LeaveAsync();
        session.Time.Advance(TimeSpan.FromSeconds(5));
        await session.SeatOf(Team.Player1).LeaveAsync();

        var back = new FakeClient("p1-back");
        session.Enter(Team.Player1, back);

        Assert.IsType<MatchStartedMessage>(back.Received[0]);
        OpponentConnectionMessage away = Assert.IsType<OpponentConnectionMessage>(back.Received[1]);
        Assert.False(away.Connected);
        Assert.Equal((int)(session.Options.ReconnectGrace - TimeSpan.FromSeconds(5)).TotalMilliseconds, away.ReconnectTimeLeftMs);
    }

    #endregion

    #region Logged in elsewhere

    // 좌석의 계정이 다른 곳에서 로그인하면 앞 연결은 LoggedInElsewhere 를 받고 닫히며, 상대에게는 끊김처럼 보인다(재접속 유예).
    // 앞 토큰으로는 다시 들어올 수 없고, 새 로그인이 받은 지금 토큰으로 들어오면 그때의 상태로 이어서 한다. 앞 연결이 늦게 나가도 아무 일 없다.
    [Fact]
    public async Task SignOut_InBattle_ClosesTheOldConnection_AndTheNewLoginTakesTheSeat()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();

        TimeSpan? left = session.Host.SignOut(TestSession.Player1.PlayerId);

        Assert.Equal(session.Options.ReconnectGrace, left);
        Assert.Equal(ConnectionErrors.LoggedInElsewhere, session.P1.Last<ErrorMessage>().Code);
        Assert.Equal("logged in elsewhere", session.P1.ClosedWith);
        Assert.False(Assert.IsType<OpponentConnectionMessage>(session.P2.Received[^1]).Connected);
        Assert.Equal("wrong token", Denied(session.Host.Enter(session.Ticket.SessionId, session.Ticket.Player1Token, new FakeClient("old-again"))));

        SeatTicket ticket = session.Host.SeatOf(TestSession.Player1.PlayerId)!;
        Assert.Equal(session.Ticket.SessionId, ticket.SessionId);
        var taken = new FakeClient("p1-new-device");
        Assert.True(session.Host.Enter(ticket.SessionId, ticket.Token, taken).IsEntered);
        Assert.Equal(Team.Player1, Assert.IsType<MatchStartedMessage>(Assert.Single(taken.Received)).YourTeam);
        Assert.True(Assert.IsType<OpponentConnectionMessage>(session.P2.Received[^1]).Connected);

        int seenByOpponent = session.P2.Received.Count;
        await session.SeatOf(Team.Player1).LeaveAsync();
        session.Time.Advance(session.Options.ReconnectGrace);
        Assert.Equal(seenByOpponent, session.P2.Received.Count);
        Assert.Null(taken.ClosedWith);
    }

    // 이미 끊겨 재접속을 기다리던 좌석이면 연결을 닫을 것은 없고 토큰만 바뀐다. 유예는 다시 재지 않고 남은 시간을 돌려준다.
    [Fact]
    public async Task SignOut_WhileAway_KeepsTheGraceRunning()
    {
        TestSession session = TestSession.Started();
        await session.PlaceBothAsync();
        await session.SeatOf(Team.Player1).LeaveAsync();
        session.Time.Advance(TimeSpan.FromSeconds(5));
        int seenByOpponent = session.P2.Received.Count;

        TimeSpan? left = session.Host.SignOut(TestSession.Player1.PlayerId);

        Assert.Equal(session.Options.ReconnectGrace - TimeSpan.FromSeconds(5), left);
        Assert.Empty(session.P1.Received.OfType<ErrorMessage>());
        Assert.Equal(seenByOpponent, session.P2.Received.Count);
        Assert.False(session.Host.Enter(session.Ticket.SessionId, session.Ticket.Player1Token, new FakeClient("old-again")).IsEntered);

        session.Time.Advance(left!.Value);
        Assert.Equal(Team.Player2, session.P2.Events<GameEndedEvent>().Single().Winner);
        Assert.Null(session.Host.SeatOf(TestSession.Player1.PlayerId));
    }

    // 상대가 들어오기 전이면 좌석만 비우고, 남은 시간은 입장 시간의 남은 시간이다. 새 로그인이 들어오면 경기가 시작된다.
    [Fact]
    public void SignOut_BeforeTheStart_LeavesTheEnterTime()
    {
        var session = new TestSession();
        session.Enter(Team.Player1, session.P1);
        session.Time.Advance(TimeSpan.FromSeconds(5));

        TimeSpan? left = session.Host.SignOut(TestSession.Player1.PlayerId);

        Assert.Equal(session.Options.EnterTimeout - TimeSpan.FromSeconds(5), left);
        Assert.Equal(ConnectionErrors.LoggedInElsewhere, session.P1.Last<ErrorMessage>().Code);
        var taken = new FakeClient("p1-new-device");
        Assert.True(session.Host.Enter(session.Ticket.SessionId, session.Host.SeatOf(TestSession.Player1.PlayerId)!.Token, taken).IsEntered);
        session.Enter(Team.Player2, session.P2);
        Assert.Equal(Team.Player1, taken.Last<MatchStartedMessage>().YourTeam);
    }

    // 경기가 없는 계정이면 아무것도 바꾸지 않는다.
    [Fact]
    public void SignOut_OfAnAccountWithoutAMatch_ChangesNothing()
    {
        TestSession session = TestSession.Started();

        Assert.Null(session.Host.SignOut("ZZZZZZZZ"));
        Assert.Null(session.Host.SeatOf("ZZZZZZZZ"));
        Assert.Null(session.P1.ClosedWith);
        Assert.Equal(session.Ticket.Player1Token, session.Host.SeatOf(TestSession.Player1.PlayerId)!.Token);
    }

    // 재접속 유예가 0 이면 끊기는 즉시 끝나므로 이어받을 경기가 없다(null).
    [Fact]
    public async Task SignOut_WithoutAReconnectGrace_EndsTheMatch()
    {
        TestSession session = TestSession.Started(options => options.ReconnectGrace = TimeSpan.Zero);
        await session.PlaceBothAsync();

        Assert.Null(session.Host.SignOut(TestSession.Player1.PlayerId));

        Assert.Equal(Team.Player2, session.P2.Events<GameEndedEvent>().Single().Winner);
        Assert.Equal(0, session.Host.Count);
    }

    #endregion

    #region Core errors

    // 코어가 명령 처리 중 예외를 던지면 경기를 무효 처리하고 양쪽에 알린다.
    // 로그에 남은 재현 기록으로 경기를 다시 진행하면 같은 예외가 난다.
    [Fact]
    public async Task CoreException_AbortsTheMatch_AndLogsAReplayThatReproducesIt()
    {
        TestSession session = TestSession.Started(options => options.CreateGame = GameWithExplodingTrap);
        await session.PlaceBothAsync();
        Team active = session.P1.Snapshot.CurrentTeam;
        FakeClient client = session.ClientOf(active);
        UnitSnapshot chemist = client.Snapshot.Units.Single(unit => unit.Team == active && unit.CharacterId == ChemistPiece.PieceId);

        await session.SeatOf(active).HandleAsync(new UseSkillMessage
        {
            RequestId = 2,
            TurnNumber = client.Snapshot.TurnNumber,
            UnitId = chemist.Id,
            SkillId = ChemistPiece.RootTrapId,
            Targets = new List<Position> { InFrontOfTheSpawnZone(chemist.Position!.Value, active) },
        });

        Assert.Equal(RequestFailures.GameOver, client.Last<CommandResultMessage>().Reason);
        foreach (FakeClient each in session.Clients)
        {
            GameEndedEvent ended = each.Events<GameEndedEvent>().Single();
            Assert.Equal(GameEndReason.Aborted, ended.Reason);
            Assert.Null(ended.Winner);
            AssertAbortedByError(each);
        }

        const string marker = "replay=";
        string replay = session.Logs.Messages.Where(message => message.Contains(marker)).Select(message => message[(message.IndexOf(marker) + marker.Length)..]).Single();
        var thrown = Assert.Throws<InvalidOperationException>(() => MatchRecord.Replay(replay, GameWithExplodingTrap));
        Assert.Equal("boom", thrown.Message);
    }

    /// <summary>무효 처리 종료 이벤트 뒤에 그 이유(서버 오류)가 마지막 메시지로 한 번 왔는지. Aborted 만으로는 서버 오류인지 점검인지 알 수 없다.</summary>
    private static void AssertAbortedByError(FakeClient client)
    {
        Assert.Equal(ConnectionErrors.MatchAborted, Assert.IsType<ErrorMessage>(client.Received[^1]).Code);
        Assert.Single(client.Received.OfType<ErrorMessage>());
    }

    private sealed class ExplodingEffect : SkillEffect
    {
        public override void Apply(SkillContext context) => throw new InvalidOperationException("boom");
    }

    /// <summary>화학자의 덫 스킬이 실행 도중 예외를 던지는 경기.</summary>
    private static GameController GameWithExplodingTrap(long seed)
    {
        GameConfig config = OnlineMatch.CreateConfig(seed);
        var skills = new SkillCatalog();
        foreach (SkillDefinition skill in config.Skills.All.Where(skill => skill.Id != ChemistPiece.RootTrapId))
            skills.Add(skill);
        skills.Add(new SkillDefinition(
            ChemistPiece.RootTrapId, "폭발", 1,
            new CellTargeting(2, CellRequirement.Empty), PatternArea.SingleCell, new SkillEffect[] { new ExplodingEffect() }));

        config.Skills = skills;
        return GameController.Create(config);
    }

    /// <summary>position 과 같은 열에서 시작 구역 바로 앞의 빈 칸(프리셋 7x7 맵: Player1 은 y=2, Player2 는 y=4).</summary>
    private static Position InFrontOfTheSpawnZone(Position position, Team team)
    {
        return new Position(position.X, team == Team.Player1 ? 2 : 4);
    }

    #endregion
}
