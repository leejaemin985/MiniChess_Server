using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MiniChess.Core.Common;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Game;
using MiniChess.Server.Lobby;
using MiniChess.Server.Tests.Support;

namespace MiniChess.Server.Tests;

/// <summary>
/// 대기방 규칙: 방 만들기와 들어가기, 준비와 경기 배정, 새 사람이 오면 풀리는 준비, 경기 뒤 방 복귀(그 자리의 계정만)와 복귀 시간, 가득 찬 서버와 서버 자리 대기열, 퇴장, 방 목록, 서버 종료.
/// 가짜 연결과 가짜 시계로 소켓 없이 본다. 경기 종료는 아무도 들어가지 않아 입장 시간 초과로 취소되게 해서 만든다(취소도 방으로 돌아온다).
/// </summary>
public class MatchmakerTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly GameHost _games;
    private readonly Matchmaker _matchmaker;

    public MatchmakerTests()
    {
        (_games, _matchmaker) = Create(maxSessions: 100);
    }

    private (GameHost Games, Matchmaker Matchmaker) Create(int maxSessions, LobbyOptions? lobby = null)
    {
        var games = new GameHost(new GameHostOptions { MaxSessions = maxSessions }, new GameSessionOptions(), _time, NullLoggerFactory.Instance);
        return (games, new Matchmaker(games, lobby ?? new LobbyOptions(), _time, NullLogger<Matchmaker>.Instance));
    }

    // 빠른 입장은 들어갈 수 있는 방이 없으면 방을 만들고, 다음 사람은 그 방에 들어온다. 방 상태는 각자의 자리와 토큰으로 간다.
    [Fact]
    public void QuickEntry_OpensARoom_AndTheNextOneEntersIt()
    {
        var first = new FakeClient("first");
        var second = new FakeClient("second");

        Assert.Null(Join(first, MatchMode.Quick));
        Assert.Single(StateOf(first).Members);
        Assert.Null(Join(second, MatchMode.Quick));

        Assert.Equal(1, _matchmaker.RoomCount);
        Assert.Equal(StateOf(first).RoomId, StateOf(second).RoomId);
        Assert.Equal((0, 1), (StateOf(first).YourIndex, StateOf(second).YourIndex));
        Assert.NotEqual(StateOf(first).RoomToken, StateOf(second).RoomToken);
        Assert.All(StateOf(first).Members, member => Assert.True(member.InRoom));
        Assert.Empty(first.Received.OfType<GameAssignedMessage>());
    }

    // 만든 방에도 빠른 입장으로 들어온다(방은 모두 열려 있다). 방 Id 로도 들어오고(대소문자, 앞뒤 공백 무시),
    // 자리가 찬 방은 RoomFull, 없는 Id 는 RoomNotFound 다.
    [Fact]
    public void CreatedRoom_IsOpenToQuickEntry_AndToItsId()
    {
        var host = new FakeClient("host");
        Join(host, MatchMode.CreateRoom);
        string id = StateOf(host).RoomId;

        Join(new FakeClient("quick"), MatchMode.Quick);
        Assert.Equal(2, StateOf(host).Members.Count);
        Assert.Equal(ConnectionErrors.RoomFull, Join(new FakeClient("late"), MatchMode.JoinRoom, id)?.Code);
        Assert.Equal(ConnectionErrors.RoomNotFound, Join(new FakeClient("lost"), MatchMode.JoinRoom, "ZZZZZZ")?.Code);

        var other = new FakeClient("other");
        Join(other, MatchMode.CreateRoom);
        var friend = new FakeClient("friend");
        Assert.Null(Join(friend, MatchMode.JoinRoom, $" {StateOf(other).RoomId.ToLowerInvariant()} "));
        Assert.Equal(StateOf(other).RoomId, StateOf(friend).RoomId);
    }

    // 두 사람이 모두 준비해야 경기를 배정한다. 첫 자리가 Player1 좌석 토큰을 받고, 로비 연결은 닫히지만 방과 자리는 남는다.
    [Fact]
    public void BothReady_AssignsOneSession_FirstSeatAsPlayer1_AndTheRoomStays()
    {
        var (first, second) = FillARoom();

        _matchmaker.SetReady(first, true);
        Assert.True(StateOf(second).Members[0].Ready);
        Assert.Empty(first.Received.OfType<GameAssignedMessage>());
        _matchmaker.SetReady(second, true);

        Assert.Equal(Team.Player1, SeatOf(first));
        Assert.Equal(Team.Player2, SeatOf(second));
        Assert.All(new[] { first, second }, client => Assert.Equal("game assigned", client.ClosedWith));
        Assert.Equal(1, _matchmaker.RoomCount);
        Assert.Equal(1, _games.Count);
    }

    // 새 사람이 들어오면 먼저 있던 사람의 준비가 풀린다(바뀐 상대를 보고 다시 준비한다).
    [Fact]
    public void Newcomer_ClearsEveryonesReady()
    {
        var first = new FakeClient("first");
        Join(first, MatchMode.Quick);
        _matchmaker.SetReady(first, true);
        Assert.True(StateOf(first).Members[0].Ready);

        Join(new FakeClient("second"), MatchMode.Quick);

        Assert.All(StateOf(first).Members, member => Assert.False(member.Ready));
    }

    // 경기가 끝나면 두 사람이 방 토큰으로 같은 자리에 돌아온다. 돌아오기 전에는 방에 없는 것으로 보이고, 그동안 방은 찬 방이라
    // 빠른 입장으로 들어오지 않는다. 둘 다 돌아와 준비하면 다음 경기가 같은 자리 순서로 배정된다.
    [Fact]
    public void AfterTheGame_PlayersReturnWithTheirTokens_AndPlayAgain()
    {
        var (first, second) = StartAndEndAGame();
        RoomStateMessage firstRoom = StateOf(first);
        RoomStateMessage secondRoom = StateOf(second);

        var firstBack = new FakeClient("first-back");
        Assert.Null(Back(firstBack, firstRoom));
        Assert.Equal(new[] { true, false }, StateOf(firstBack).Members.Select(member => member.InRoom));
        var newcomer = new FakeClient("newcomer");
        Join(newcomer, MatchMode.Quick);
        Assert.NotEqual(firstRoom.RoomId, StateOf(newcomer).RoomId);

        var secondBack = new FakeClient("second-back");
        Assert.Null(Back(secondBack, secondRoom));
        _matchmaker.SetReady(firstBack, true);
        _matchmaker.SetReady(secondBack, true);

        Assert.Equal(Team.Player1, SeatOf(firstBack));
        Assert.Equal(Team.Player2, SeatOf(secondBack));
    }

    // 복귀 시간 안에 돌아오지 않은 자리는 비워지고, 그 방에는 다시 새 사람이 들어온다. 늦게 왔거나 맞지 않는 토큰이면 RoomNotFound 다.
    // 같은 토큰으로 다시 들어오면 새 연결이 자리를 넘겨받고 앞 연결은 닫힌다.
    [Fact]
    public void UnreturnedSeat_IsFreedAfterTheReturnTimeout()
    {
        var (first, second) = StartAndEndAGame();
        var firstBack = new FakeClient("first-back");
        Back(firstBack, StateOf(first));
        Assert.Equal(ConnectionErrors.RoomNotFound, Back(new FakeClient("guess"), StateOf(first), token: "wrong")?.Code);

        _time.Advance(new LobbyOptions().ReturnTimeout);

        RoomStateMessage alone = StateOf(firstBack);
        Assert.Equal(0, alone.YourIndex);
        Assert.Single(alone.Members);
        Assert.Equal(ConnectionErrors.RoomNotFound, Back(new FakeClient("second-late"), StateOf(second))?.Code);
        var newcomer = new FakeClient("newcomer");
        Join(newcomer, MatchMode.Quick);
        Assert.Equal(alone.RoomId, StateOf(newcomer).RoomId);

        var takeover = new FakeClient("takeover");
        Assert.Null(Back(takeover, StateOf(firstBack)));
        Assert.Equal("replaced by a new connection", firstBack.ClosedWith);
        Assert.Equal(2, StateOf(takeover).Members.Count);
    }

    // 세션 수가 다 차면 준비를 마친 방은 서버 자리 대기열에서 순번을 받아 기다리고(아무도 거절하거나 닫지 않는다), 다른 경기가 끝나 자리가 나면 경기를 배정받는다.
    [Fact]
    public void FullServer_TheReadyRoomWaits_UntilASessionEnds()
    {
        (GameHost games, Matchmaker full) = Create(maxSessions: 1);
        var (a, b) = FillARoom(full);
        full.SetReady(a, true);
        full.SetReady(b, true);
        var (c, d) = FillARoom(full);
        full.SetReady(c, true);
        full.SetReady(d, true);

        Assert.Equal(1, games.Count);
        Assert.Empty(c.Received.OfType<GameAssignedMessage>());
        Assert.Null(c.ClosedWith);
        Assert.Equal((1, 1), (StateOf(c).SessionQueuePosition, StateOf(d).SessionQueuePosition));
        Assert.Equal(0, StateOf(a).SessionQueuePosition);

        _time.Advance(new GameSessionOptions().EnterTimeout);   // a, b 가 들어가지 않아 그 경기가 취소된다

        Assert.Equal(c.Last<GameAssignedMessage>().SessionId, d.Last<GameAssignedMessage>().SessionId);
        Assert.Equal(1, games.Count);
    }

    // 서버 자리 대기열은 방을 만든 순서가 아니라 준비를 마친 순서다. 준비를 풀거나 나가면 빠지고 뒤의 방들이 당겨지며, 다시 준비하면 맨 뒤에 선다.
    // 자리가 나면 맨 앞 방부터 시작한다.
    [Fact]
    public void SessionQueue_FollowsTheReadyOrder_AndStepsOutOnUnreadyOrLeave()
    {
        (_, Matchmaker full) = Create(maxSessions: 1);
        var (a, b) = FillARoom(full);
        ReadyBoth(full, a, b);                      // 하나뿐인 세션을 쓴다
        var (older, olderMate) = FillARoom(full);
        var (newer, newerMate) = FillARoom(full);
        var (third, thirdMate) = FillARoom(full);

        ReadyBoth(full, newer, newerMate);
        ReadyBoth(full, older, olderMate);
        ReadyBoth(full, third, thirdMate);
        Assert.Equal((1, 2, 3), (StateOf(newer).SessionQueuePosition, StateOf(older).SessionQueuePosition, StateOf(third).SessionQueuePosition));

        full.SetReady(older, false);
        Assert.Equal((0, 2), (StateOf(olderMate).SessionQueuePosition, StateOf(thirdMate).SessionQueuePosition));
        full.SetReady(older, true);
        Assert.Equal(3, StateOf(older).SessionQueuePosition);

        full.Leave(newerMate);
        Assert.Equal(0, StateOf(newer).SessionQueuePosition);
        Assert.Equal((1, 2), (StateOf(third).SessionQueuePosition, StateOf(older).SessionQueuePosition));

        _time.Advance(new GameSessionOptions().EnterTimeout);   // a, b 의 경기가 취소되어 자리가 난다

        Assert.Equal(third.Last<GameAssignedMessage>().SessionId, thirdMate.Last<GameAssignedMessage>().SessionId);
        Assert.Empty(older.Received.OfType<GameAssignedMessage>());
        Assert.Equal(1, StateOf(older).SessionQueuePosition);
    }

    // 방에 있던 사람이 나가면 자리가 비고 남은 사람에게 알린다. 모두 나가면 방이 사라져 그 Id 로 들어올 수 없다.
    [Fact]
    public void Leaving_FreesTheSeat_AndAnEmptyRoomIsGone()
    {
        var (first, second) = FillARoom();

        _matchmaker.Leave(first);
        RoomStateMessage left = StateOf(second);
        Assert.Equal(0, left.YourIndex);
        Assert.Single(left.Members);

        _matchmaker.Leave(second);
        Assert.Equal(0, _matchmaker.RoomCount);
        Assert.Equal(ConnectionErrors.RoomNotFound, Join(new FakeClient("guest"), MatchMode.JoinRoom, left.RoomId)?.Code);
    }

    // 다른 곳에서 로그인한 계정은 방에 붙어 있던 연결이 LoggedInElsewhere 를 받고 닫히며 자리가 빈다. 같은 방의 상대는 남아 바뀐 방 상태를 받는다.
    [Fact]
    public void SignOut_ClosesThatAccountsLobbyConnection_AndFreesItsSeat()
    {
        var (first, second) = FillARoom();

        _matchmaker.SignOut(first.Id);

        Assert.Equal(ConnectionErrors.LoggedInElsewhere, first.Last<ErrorMessage>().Code);
        Assert.Equal("logged in elsewhere", first.ClosedWith);
        Assert.Null(second.ClosedWith);
        Assert.Equal(new[] { second.Id }, StateOf(second).Members.Select(member => member.PlayerId));
        Assert.Equal(1, _matchmaker.RoomCount);
    }

    // 경기 중이라 로비 연결이 없는 자리는 그대로 둔다(무효가 된 토큰으로 돌아오는 것은 LobbyEntry 가 거절한다).
    [Fact]
    public void SignOut_LeavesASeatWithoutALobbyConnection()
    {
        var (first, second) = StartAndEndAGame();
        int received = first.Received.Count();

        _matchmaker.SignOut(first.Id);

        Assert.Equal(received, first.Received.Count());
        Assert.Equal(new[] { first.Id, second.Id }, StateOf(second).Members.Select(member => member.PlayerId));
        Assert.Null(Back(new FakeClient("first-back"), StateOf(first)));
    }

    // 경기 다시 들어가기는 그 계정이 앉은 진행 중인 경기의 방 자리에 붙어 방 상태(같은 방, 같은 방 토큰)를 받고, 이어서 지금 좌석 토큰으로 경기 배정을 받은 뒤 닫힌다.
    // 다른 곳에서 로그인해 좌석 토큰이 바뀌었으면 바뀐 토큰이다. 자리의 닉네임은 계정의 지금 닉네임이 되고, 경기 뒤에는 받은 방 토큰으로 돌아온다.
    [Fact]
    public void Rejoin_SendsTheRoomAndTheCurrentSeatOfTheMatchInProgress()
    {
        var (first, second) = FillARoom();
        ReadyBoth(_matchmaker, first, second);
        GameAssignedMessage assigned = first.Last<GameAssignedMessage>();
        _games.SignOut(first.Id);

        var rejoined = new FakeClient("first-new-device");
        Assert.Null(_matchmaker.Join(rejoined, new JoinMatchMessage { Mode = MatchMode.Rejoin }, new PlayerProfile("새이름", first.Id)));

        RoomStateMessage room = Assert.IsType<RoomStateMessage>(rejoined.Received[0]);
        Assert.Equal((StateOf(first).RoomId, StateOf(first).RoomToken, 0, "새이름"), (room.RoomId, room.RoomToken, room.YourIndex, room.Members[0].Nickname));
        GameAssignedMessage again = Assert.IsType<GameAssignedMessage>(rejoined.Received[1]);
        Assert.Equal(assigned.SessionId, again.SessionId);
        Assert.NotEqual(assigned.SessionToken, again.SessionToken);
        Assert.Equal("game assigned", rejoined.ClosedWith);
        Assert.IsType<GameAssignedMessage>(second.Received[^1]);
        Assert.Equal(Team.Player1, SeatOf(rejoined));

        _matchmaker.Leave(rejoined);
        _time.Advance(new GameSessionOptions().EnterTimeout);
        Assert.Null(Back(new FakeClient("first-after"), room));
    }

    // 진행 중인 경기가 없으면(처음부터 없음, 이미 끝남) RoomNotFound 로 거절하고 아무 방에도 넣지 않는다.
    [Fact]
    public void Rejoin_WithoutAMatchInProgress_IsRefused()
    {
        var lone = new FakeClient("lone");
        Assert.Equal(ConnectionErrors.RoomNotFound, Join(lone, MatchMode.Rejoin)?.Code);
        Assert.Equal(0, _matchmaker.RoomCount);

        var (first, _) = StartAndEndAGame();
        var late = new FakeClient(first.Id);
        Assert.Equal(ConnectionErrors.RoomNotFound, Join(late, MatchMode.Rejoin)?.Code);
        Assert.Empty(late.Received);
        Assert.Null(Back(new FakeClient("first-back"), StateOf(first)));
    }

    // 방 목록은 들어갈 수 있는 방이 먼저, 그 안에서는 오래된 방이 먼저이고 방마다 Id, 인원, 상태만 싣는다. 상한을 넘는 방은 싣지 않는다.
    [Fact]
    public void RoomList_PutsEnterableRoomsFirst_OldestFirst_UpToTheLimit()
    {
        (_, Matchmaker limited) = Create(maxSessions: 100, new LobbyOptions { RoomListLimit = 2 });
        foreach (Matchmaker matchmaker in new[] { _matchmaker, limited })
        {
            var (a, b) = FillARoom(matchmaker);
            matchmaker.SetReady(a, true);
            matchmaker.SetReady(b, true);
            var (full, _) = FillARoom(matchmaker);
            var open = new FakeClient("open");
            Join(matchmaker, open, MatchMode.CreateRoom);
            var newer = new FakeClient("newer");
            Join(matchmaker, newer, MatchMode.CreateRoom);

            List<RoomSummary> rooms = matchmaker.ListRooms().Rooms;

            string[] expected = new[] { StateOf(open).RoomId, StateOf(newer).RoomId, StateOf(a).RoomId, StateOf(full).RoomId }
                .Take(matchmaker == limited ? 2 : 4).ToArray();
            Assert.Equal(expected, rooms.Select(room => room.RoomId));
        }

        List<RoomSummary> all = _matchmaker.ListRooms().Rooms;
        Assert.Equal(
            new[] { (1, 2, false, true), (1, 2, false, true), (2, 2, true, false), (2, 2, false, false) },
            all.Select(room => (room.MemberCount, room.Capacity, room.Playing, room.CanEnter)));
    }

    // 서버를 끄면 방에 있던 사람들에게 서버 점검을 알리고 닫는다. 그 뒤의 참가는 거절한다.
    [Fact]
    public void Shutdown_TellsEveryoneInARoom_AndRefusesNewJoins()
    {
        var (first, second) = FillARoom();
        var host = new FakeClient("host");
        Join(host, MatchMode.CreateRoom);

        _matchmaker.Shutdown();

        foreach (FakeClient client in new[] { first, second, host })
        {
            Assert.Equal(ConnectionErrors.Maintenance, client.Last<ErrorMessage>().Code);
            Assert.NotNull(client.ClosedWith);
        }

        Assert.Equal(0, _matchmaker.RoomCount);
        Assert.Equal(ConnectionErrors.Maintenance, Join(new FakeClient("late"), MatchMode.Quick)?.Code);
    }

    // 방에는 받은 계정(닉네임, PlayerId)으로 들어간다. 방 복귀는 그 자리에 들어갔던 계정만 할 수 있고(토큰이 맞아도 다른 계정이면 RoomNotFound),
    // 돌아올 때 계정의 지금 닉네임으로 바뀐다.
    [Fact]
    public void Return_NeedsTheSeatsAccount_AndTakesItsCurrentNickname()
    {
        var (first, _) = StartAndEndAGame();
        RoomStateMessage room = StateOf(first);
        Assert.Equal(("홍길동", "first"), (room.Members[0].Nickname, room.Members[0].PlayerId));

        var thief = new FakeClient("thief");
        Assert.Equal(ConnectionErrors.RoomNotFound, _matchmaker.Join(thief, Return(room), new PlayerProfile("홍길동", "thief"))?.Code);
        Assert.Empty(thief.Received);

        var back = new FakeClient("first-back");
        Assert.Null(_matchmaker.Join(back, Return(room), new PlayerProfile("새이름", "first")));
        Assert.Equal(("새이름", "first", true), (StateOf(back).Members[0].Nickname, StateOf(back).Members[0].PlayerId, StateOf(back).Members[0].InRoom));
    }

    private Refusal? Join(IGameClient client, MatchMode mode, string? roomId = null) => Join(_matchmaker, client, mode, roomId);

    /// <summary>그 방식으로 참가한다. 계정은 닉네임 홍길동, PlayerId 는 연결 Id 다(연결마다 다른 계정).</summary>
    private static Refusal? Join(Matchmaker matchmaker, IGameClient client, MatchMode mode, string? roomId = null) =>
        matchmaker.Join(client, new JoinMatchMessage { Mode = mode, RoomId = roomId }, new PlayerProfile("홍길동", client.Id));

    /// <summary>받은 방 상태의 방으로 그 자리의 계정(같은 PlayerId)으로 돌아간다. token 을 주면 그 방 토큰을 낸다.</summary>
    private Refusal? Back(IGameClient client, RoomStateMessage state, string? token = null) =>
        _matchmaker.Join(client, Return(state, token), new PlayerProfile("홍길동", state.Members[state.YourIndex].PlayerId));

    /// <summary>받은 방 상태의 방으로 돌아가는 참가 메시지. token 을 주면 그 토큰을 낸다.</summary>
    private static JoinMatchMessage Return(RoomStateMessage state, string? token = null) =>
        new() { Mode = MatchMode.ReturnToRoom, RoomId = state.RoomId, RoomToken = token ?? state.RoomToken };

    private static RoomStateMessage StateOf(FakeClient client) => client.Last<RoomStateMessage>();

    /// <summary>빠른 입장 두 사람으로 한 방을 채운다(먼저 온 쪽이 첫 자리).</summary>
    private (FakeClient First, FakeClient Second) FillARoom(Matchmaker? matchmaker = null)
    {
        matchmaker ??= _matchmaker;
        var first = new FakeClient("first");
        var second = new FakeClient("second");
        Join(matchmaker, first, MatchMode.Quick);
        Join(matchmaker, second, MatchMode.Quick);
        Assert.Equal(StateOf(first).RoomId, StateOf(second).RoomId);
        return (first, second);
    }

    private static void ReadyBoth(Matchmaker matchmaker, FakeClient first, FakeClient second)
    {
        matchmaker.SetReady(first, true);
        matchmaker.SetReady(second, true);
    }

    /// <summary>방을 채워 둘 다 준비해 경기를 배정받고, 아무도 경기에 들어가지 않아 입장 시간 초과로 취소되게 한다.</summary>
    private (FakeClient First, FakeClient Second) StartAndEndAGame()
    {
        var (first, second) = FillARoom();
        _matchmaker.SetReady(first, true);
        _matchmaker.SetReady(second, true);
        Assert.Equal(1, _games.Count);

        _time.Advance(new GameSessionOptions().EnterTimeout);

        Assert.Equal(0, _games.Count);
        return (first, second);
    }

    /// <summary>client 가 배정받은 토큰으로 들어간 좌석의 팀.</summary>
    private Team SeatOf(FakeClient client)
    {
        GameAssignedMessage assigned = client.Last<GameAssignedMessage>();
        EnterResult entered = _games.Enter(assigned.SessionId, assigned.SessionToken, new FakeClient($"{client.Id}-game"));
        Assert.True(entered.IsEntered, entered.Rejection?.Detail);
        return entered.Seat.Team;
    }
}
