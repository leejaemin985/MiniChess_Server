using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Protocol.Requests;
using MiniChess.Server.Game;
using MiniChess.Server.Lobby;
using MiniChess.Server.Tests.Support;
using MiniChess.Server.Users;
using static MiniChess.Server.Tests.Support.MatchSteps;

namespace MiniChess.Server.Tests;

/// <summary>
/// 로비 연결(/ws): 참가 검사(버전, 설정 지문, 로그인), 연결 확인, 대기방(빠른 입장, 방 Id 로 입장), 준비와 경기 배정.
/// 대기방 규칙의 세부(준비 풀림, 방 복귀와 복귀 시간, 서버 자리 대기열, 퇴장, 방 목록, 서버 종료)는 MatchmakerTests 가 소켓 없이 본다.
/// </summary>
public class LobbyTests : IClassFixture<ServerFactory>
{
    private readonly ServerFactory _server;

    public LobbyTests(ServerFactory server)
    {
        _server = server;
    }

    #region Join check

    [Fact]
    public async Task WrongProtocolVersion_IsRejected()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server);

        await client.SendAsync(new JoinMatchMessage { ProtocolVersion = ProtocolInfo.Version + 1, ConfigHash = OnlineMatch.ConfigHash() });

        Assert.Equal(ConnectionErrors.UpdateRequired, await client.NextErrorAsync());
    }

    [Fact]
    public async Task DifferentConfigHash_IsRejected()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server);

        await client.SendAsync(new JoinMatchMessage { ProtocolVersion = ProtocolInfo.Version, ConfigHash = "other build" });

        Assert.Equal(ConnectionErrors.UpdateRequired, await client.NextErrorAsync());
    }

    [Fact]
    public async Task FirstMessage_MustBeJoinMatch()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server);

        await client.SendAsync(new PingMessage());

        Assert.Equal(ConnectionErrors.UpdateRequired, await client.NextErrorAsync());
    }

    [Fact]
    public async Task Ping_IsAnsweredWithPong()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server);
        await client.SendAsync(Join());

        await client.SendAsync(new PingMessage());

        await client.NextAsync("Pong");
    }

    // 대기방에서 보낸 명령은 연결 오류가 아니라 그 요청의 실패(NotReady)로 답한다.
    [Fact]
    public async Task Command_WhileWaiting_IsAnsweredAsARequestFailure()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server.With());
        await client.SendAsync(Join());

        await client.SendAsync(new EndTurnMessage { RequestId = 4 });

        JsonElement result = await client.NextAsync("CommandResult");
        Assert.Equal(4, result.GetProperty("RequestId").GetInt32());
        Assert.Equal(RequestFailures.NotReady, result.GetProperty("Reason").GetString());
    }

    #endregion

    #region Rooms

    // 빠른 입장은 들어갈 수 있는 방에 들어가고(없으면 만든다), 둘 다 준비하면 같은 세션의 서로 다른 좌석 토큰을 받고 로비 연결이 닫힌다.
    // 한 사람만 준비해서는 시작하지 않는다.
    [Fact]
    public async Task QuickEntry_FillsARoom_AndBothReady_AssignsOneSession()
    {
        var server = _server.With();
        await using TestClient a = await TestClient.ConnectAsync(server);
        await using TestClient b = await TestClient.ConnectAsync(server);
        JsonElement opened = await WaitInRoomAsync(a);
        JsonElement entered = await WaitInRoomAsync(b);
        Assert.Equal(opened.GetProperty("RoomId").GetString(), entered.GetProperty("RoomId").GetString());
        Assert.Equal(1, entered.GetProperty("YourIndex").GetInt32());

        await a.SendAsync(new ReadyMessage { Ready = true });
        await a.NextAsync("RoomState");
        JsonElement oneReady = await b.NextAsync("RoomState");
        Assert.Equal(new[] { true, false }, oneReady.GetProperty("Members").EnumerateArray().Select(member => member.GetProperty("Ready").GetBoolean()));
        await b.SendAsync(new ReadyMessage { Ready = true });

        AssertSameSession(await a.NextAsync("GameAssigned"), await b.NextAsync("GameAssigned"));
        Assert.Equal("game assigned", await a.WaitClosedAsync());
        Assert.Equal("game assigned", await b.WaitClosedAsync());
    }

    // 만든 방에는 그 Id 로(대소문자 무시) 들어온다. 자리가 차면 그 Id 로는 더 들어올 수 없다.
    [Fact]
    public async Task CreatedRoom_IsEnteredByItsId_UntilItIsFull()
    {
        var server = _server.With();
        await using TestClient host = await TestClient.ConnectAsync(server);
        await using TestClient guest = await TestClient.ConnectAsync(server);
        await using TestClient late = await TestClient.ConnectAsync(server);

        await host.SendAsync(Join(MatchMode.CreateRoom));
        string roomId = (await host.NextAsync("RoomState")).GetProperty("RoomId").GetString()!;
        Assert.True(RoomIds.IsValid(roomId));
        await guest.SendAsync(Join(MatchMode.JoinRoom, $" {roomId.ToLowerInvariant()} "));
        Assert.Equal(roomId, (await guest.NextAsync("RoomState")).GetProperty("RoomId").GetString());

        await late.SendAsync(Join(MatchMode.JoinRoom, roomId));
        Assert.Equal(ConnectionErrors.RoomFull, await late.NextErrorAsync());
    }

    // 접속 토큰이 없거나, 모르는 토큰이거나, 만료됐으면 LoginRequired 를 보내고 닫는다(방에 넣지 않는다).
    [Fact]
    public async Task Join_WithoutAValidAccessToken_IsRejectedWithLoginRequired()
    {
        string expired = FakeAccounts.Shared.NewToken();
        FakeAccounts.Shared.Expire(expired);
        JoinMatchMessage withoutToken = Join();
        withoutToken.AccessToken = null;

        foreach (JoinMatchMessage join in new[] { withoutToken, Join(accessToken: "unknown-token"), Join(accessToken: expired) })
        {
            await using TestClient client = await TestClient.ConnectAsync(_server);
            await client.SendAsync(join);

            Assert.Equal(ConnectionErrors.LoginRequired, await client.NextErrorAsync());
            await client.WaitClosedAsync();
        }
    }

    // 같은 계정이 다른 곳에서 로그인해 무효가 된 토큰이면 LoggedInElsewhere 를 보내고 닫는다(방에 넣지 않는다).
    [Fact]
    public async Task Join_WithATokenReplacedByALoginElsewhere_IsRejectedWithLoggedInElsewhere()
    {
        string replaced = FakeAccounts.Shared.NewToken();
        FakeAccounts.Shared.TokenOf((await FakeAccounts.Shared.CheckAccessTokenAsync(replaced)).Account!.PlayerId);
        await using TestClient client = await TestClient.ConnectAsync(_server);

        await client.SendAsync(Join(MatchMode.CreateRoom, accessToken: replaced));

        Assert.Equal(ConnectionErrors.LoggedInElsewhere, await client.NextErrorAsync());
        await client.WaitClosedAsync();
    }

    // 방에는 접속 토큰의 계정(닉네임, PlayerId)으로 들어간다.
    [Fact]
    public async Task Join_EntersTheRoomAsTheTokensAccount()
    {
        string token = FakeAccounts.Shared.NewToken("임꺽정");
        AccountInfo account = (await FakeAccounts.Shared.CheckAccessTokenAsync(token)).Account!;
        await using TestClient client = await TestClient.ConnectAsync(_server);

        await client.SendAsync(Join(MatchMode.CreateRoom, accessToken: token));

        JsonElement member = Assert.Single((await client.NextAsync("RoomState")).GetProperty("Members").EnumerateArray());
        Assert.Equal((account.Nickname, account.PlayerId), (member.GetProperty("Nickname").GetString(), member.GetProperty("PlayerId").GetString()));
    }

    [Fact]
    public async Task JoinRoom_WithAnUnknownId_IsRejected()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server.With());

        await client.SendAsync(Join(MatchMode.JoinRoom, "ZZZZZZ"));

        Assert.Equal(ConnectionErrors.RoomNotFound, await client.NextErrorAsync());
    }

    // 방에 있던 사람이 모두 나가면 방이 사라져 그 Id 로 들어올 수 없다.
    [Fact]
    public async Task RoomId_IsGoneAfterEveryoneLeaves()
    {
        var server = _server.With();
        TestClient host = await TestClient.ConnectAsync(server);
        await host.SendAsync(Join(MatchMode.CreateRoom));
        string roomId = (await host.NextAsync("RoomState")).GetProperty("RoomId").GetString()!;
        await host.DisposeAsync();
        await WaitUntilAsync(() => server.Services.GetRequiredService<Matchmaker>().RoomCount == 0);
        await using TestClient guest = await TestClient.ConnectAsync(server);

        await guest.SendAsync(Join(MatchMode.JoinRoom, roomId));

        Assert.Equal(ConnectionErrors.RoomNotFound, await guest.NextErrorAsync());
    }

    // 세션 수가 다 차면 준비를 마친 방은 서버 자리 대기열에 서서 순번(1)을 받고, 다른 경기가 끝나 자리가 나면 경기를 배정받는다.
    [Fact]
    public async Task FullServer_TheReadyRoomWaits_UntilAGameEnds()
    {
        var server = _server.With(game: options => options.ReconnectGrace = TimeSpan.Zero, host: options => options.MaxSessions = 1);
        var (a, b, _, _) = await StartMatchAsync(server);
        await using var _b = b;
        await using TestClient c = await TestClient.ConnectAsync(server);
        await using TestClient d = await TestClient.ConnectAsync(server);
        await EnterOneRoomAsync(c, d);

        await ReadyBothAsync(c, d);
        JsonElement state;
        do
            state = await c.NextAsync("RoomState");
        while (state.GetProperty("SessionQueuePosition").GetInt32() == 0);
        Assert.Equal(1, state.GetProperty("SessionQueuePosition").GetInt32());
        Assert.Equal(1, server.Services.GetRequiredService<GameHost>().Count);

        await a.DisposeAsync();
        AssertSameSession(await c.NextAsync("GameAssigned"), await d.NextAsync("GameAssigned"));
    }

    /// <summary>두 경기 배정이 같은 세션의 서로 다른 좌석 토큰인지.</summary>
    private static void AssertSameSession(JsonElement first, JsonElement second)
    {
        Assert.Equal(first.GetProperty("SessionId").GetString(), second.GetProperty("SessionId").GetString());
        Assert.NotEqual(first.GetProperty("SessionToken").GetString(), second.GetProperty("SessionToken").GetString());
    }

    #endregion
}
