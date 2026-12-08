using Microsoft.Extensions.Logging.Abstractions;
using MiniChess.Core.Common;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Game;
using MiniChess.Server.Matches;
using MiniChess.Server.Tests.Support;

namespace MiniChess.Server.Tests;

/// <summary>짝짓기 규칙: 방 찾기와 만들기, 경기 배정, 가득 찬 서버, 퇴장, 서버 종료. 가짜 연결로 소켓 없이 본다.</summary>
public class MatchmakerTests
{
    private readonly GameHost _games;
    private readonly Matchmaker _matchmaker;

    public MatchmakerTests()
    {
        (_games, _matchmaker) = Create(maxSessions: 100);
    }

    private static (GameHost Games, Matchmaker Matchmaker) Create(int maxSessions)
    {
        var games = new GameHost(new GameHostOptions { MaxSessions = maxSessions }, new GameSessionOptions(), TimeProvider.System, NullLoggerFactory.Instance);
        return (games, new Matchmaker(games, TimeProvider.System, NullLogger<Matchmaker>.Instance));
    }

    // 빠른 대전은 먼저 온 사람이 방을 만들어 기다리고, 다음 사람이 오면 같은 세션이 배정된다.
    // 먼저 온 쪽이 Player1 좌석 토큰을 받고, 배정 뒤 로비 연결은 닫히고 방은 사라진다.
    [Fact]
    public void QuickMatch_AssignsTheFirstTwo_ToOneSession_FirstComerAsPlayer1()
    {
        var first = new FakeClient("first");
        var second = new FakeClient("second");

        Assert.Null(Join(_matchmaker, first, MatchMode.Quick, null));
        Assert.Empty(first.Received);
        Assert.Equal(1, _matchmaker.RoomCount);
        Assert.Null(Join(_matchmaker, second, MatchMode.Quick, null));

        Assert.Equal(Team.Player1, SeatOf(first));
        Assert.Equal(Team.Player2, SeatOf(second));
        Assert.Equal(first.Last<GameAssignedMessage>().SessionId, second.Last<GameAssignedMessage>().SessionId);
        Assert.All(new[] { first, second }, client => Assert.Equal("game assigned", client.ClosedWith));
        Assert.Equal(0, _matchmaker.RoomCount);
        Assert.Equal(1, _games.Count);
    }

    // 친구 대련 방에는 코드로만 들어오고(대소문자 무시), 빠른 대전과 섞이지 않는다. 코드는 한 번 쓰면 사라진다.
    [Fact]
    public void FriendRoom_IsJoinedOnlyByItsCode_AndTheCodeIsUsedOnce()
    {
        var host = new FakeClient("host");
        var quick = new FakeClient("quick");
        var guest = new FakeClient("guest");

        Join(_matchmaker, host, MatchMode.CreateRoom, null);
        string code = host.Last<RoomCreatedMessage>().RoomCode;
        Join(_matchmaker, quick, MatchMode.Quick, null);
        Assert.Equal(2, _matchmaker.RoomCount);
        Assert.Null(Join(_matchmaker, guest, MatchMode.JoinRoom, $" {code.ToLowerInvariant()} "));

        Assert.Equal(host.Last<GameAssignedMessage>().SessionId, guest.Last<GameAssignedMessage>().SessionId);
        Assert.Empty(quick.Received);
        Assert.Equal(1, _matchmaker.RoomCount);
        Assert.Equal(ConnectionErrors.RoomNotFound, Join(_matchmaker, new FakeClient("late"), MatchMode.JoinRoom, code)?.Code);
    }

    // 세션 수가 다 차면 새로 온 쪽만 거절하고, 먼저 기다리던 사람은 닫지 않고 방에 그대로 둔다.
    [Fact]
    public void FullServer_RefusesTheNewcomer_AndKeepsTheWaiter()
    {
        (_, Matchmaker full) = Create(maxSessions: 0);
        var waiter = new FakeClient("waiter");
        Join(full, waiter, MatchMode.Quick, null);

        Assert.Equal(ConnectionErrors.ServerFull, Join(full, new FakeClient("newcomer"), MatchMode.Quick, null)?.Code);

        Assert.Null(waiter.ClosedWith);
        Assert.Empty(waiter.Received);
        Assert.Equal(1, full.RoomCount);
        full.Leave(waiter);
        Assert.Equal(0, full.RoomCount);   // 거절된 쪽은 방에 들어가지 않았다
    }

    // 기다리던 사람이 나가면 방이 사라진다. 다음 빠른 대전 참가자는 나간 사람과 짝지어지지 않고, 나간 방의 코드로는 들어갈 수 없다.
    [Fact]
    public void Leaving_RemovesTheRoom_AndItsCode()
    {
        var waiter = new FakeClient("waiter");
        var host = new FakeClient("host");
        Join(_matchmaker, waiter, MatchMode.Quick, null);
        Join(_matchmaker, host, MatchMode.CreateRoom, null);
        string code = host.Last<RoomCreatedMessage>().RoomCode;

        _matchmaker.Leave(waiter);
        _matchmaker.Leave(host);

        Assert.Equal(0, _matchmaker.RoomCount);
        var next = new FakeClient("next");
        Join(_matchmaker, next, MatchMode.Quick, null);
        Assert.Empty(next.Received);
        Assert.Equal(ConnectionErrors.RoomNotFound, Join(_matchmaker, new FakeClient("guest"), MatchMode.JoinRoom, code)?.Code);
    }

    // 서버를 끄면 기다리던 사람들에게 서버 점검을 알리고 닫는다. 그 뒤의 참가는 거절한다.
    [Fact]
    public void Shutdown_TellsEveryoneWaiting_AndRefusesNewJoins()
    {
        var waiter = new FakeClient("waiter");
        var host = new FakeClient("host");
        Join(_matchmaker, waiter, MatchMode.Quick, null);
        Join(_matchmaker, host, MatchMode.CreateRoom, null);

        _matchmaker.Shutdown();

        foreach (FakeClient client in new[] { waiter, host })
        {
            Assert.Equal(ConnectionErrors.Maintenance, client.Last<ErrorMessage>().Code);
            Assert.NotNull(client.ClosedWith);
        }

        Assert.Equal(0, _matchmaker.RoomCount);
        Assert.Equal(ConnectionErrors.Maintenance, Join(_matchmaker, new FakeClient("late"), MatchMode.Quick, null)?.Code);
    }

    // 닉네임이 규칙에 맞지 않으면 거절하고 방에 넣지 않는다.
    [Theory]
    [InlineData(null)]
    [InlineData("가")]
    [InlineData("홍 길동")]
    [InlineData("name_1")]
    public void InvalidNickname_IsRefused_AndNotPlacedInARoom(string? nickname)
    {
        Refusal? refusal = _matchmaker.Join(new FakeClient("bad"), new JoinMatchMessage { Mode = MatchMode.Quick, Nickname = nickname });

        Assert.Equal(ConnectionErrors.InvalidNickname, refusal?.Code);
        Assert.Equal(0, _matchmaker.RoomCount);
    }

    // 같은 키면 같은 PlayerId, 다른 키면 다른 ID 다. 키가 없거나 형식이 틀리면 참가마다 새 ID 다.
    // 서버 비밀값이 바뀌면(서버를 다시 켬) 같은 키도 다른 ID 가 된다. ID 는 방 코드 글자로 8자다.
    [Fact]
    public void PlayerId_FollowsTheKey()
    {
        var ids = new PlayerIds();
        string key = PlayerKeys.NewKey();
        string id = ids.IdOf(key);

        Assert.Equal(id, ids.IdOf(key));
        Assert.NotEqual(id, ids.IdOf(PlayerKeys.NewKey()));
        Assert.NotEqual(ids.IdOf(null), ids.IdOf(null));
        Assert.NotEqual(ids.IdOf("not-a-key"), ids.IdOf("not-a-key"));
        Assert.NotEqual(id, new PlayerIds().IdOf(key));
        Assert.All(new[] { id, ids.IdOf(null) }, value => Assert.True(value.Length == PlayerKeys.IdLength && value.All(c => RoomCodes.Alphabet.Contains(c)), value));
    }

    /// <summary>그 방식으로 참가한다(닉네임은 규칙에 맞는 값).</summary>
    private static Refusal? Join(Matchmaker matchmaker, IGameClient client, MatchMode mode, string? roomCode) =>
        matchmaker.Join(client, new JoinMatchMessage { Mode = mode, RoomCode = roomCode, Nickname = "홍길동" });

    /// <summary>client 가 배정받은 토큰으로 들어간 좌석의 팀.</summary>
    private Team SeatOf(FakeClient client)
    {
        GameAssignedMessage assigned = client.Last<GameAssignedMessage>();
        EnterResult entered = _games.Enter(assigned.SessionId, assigned.SessionToken, new FakeClient($"{client.Id}-game"));
        Assert.True(entered.IsEntered, entered.Rejection?.Detail);
        return entered.Seat.Team;
    }
}
