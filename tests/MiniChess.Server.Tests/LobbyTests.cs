using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Protocol.Requests;
using MiniChess.Server.Game;
using MiniChess.Server.Tests.Support;
using static MiniChess.Server.Tests.Support.MatchSteps;

namespace MiniChess.Server.Tests;

/// <summary>
/// 로비 연결(/ws): 참가 검사(버전, 설정 지문), 연결 확인, 짝짓기(빠른 대전, 친구 대련 방 코드)와 경기 배정.
/// 짝짓기 규칙의 세부(방 목록, 퇴장, 서버 종료)는 MatchmakerTests 가 소켓 없이 본다.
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

    // 짝을 기다리는 중에 보낸 명령은 연결 오류가 아니라 그 요청의 실패(NotReady)로 답한다.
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

    #region Matchmaking

    // 짝지어지면 두 사람이 같은 세션의 서로 다른 좌석 토큰을 받고, 로비 연결은 닫힌다(경기는 인게임 연결로 한다).
    [Fact]
    public async Task QuickMatch_AssignsBothToOneSession_AndClosesTheLobbyConnections()
    {
        var server = _server.With();
        await using TestClient a = await TestClient.ConnectAsync(server);
        await using TestClient b = await TestClient.ConnectAsync(server);

        await a.SendAsync(Join());
        await b.SendAsync(Join());

        AssertSameSession(await a.NextAsync("GameAssigned"), await b.NextAsync("GameAssigned"));
        Assert.Equal("game assigned", await a.WaitClosedAsync());
        Assert.Equal("game assigned", await b.WaitClosedAsync());
    }

    // 친구 대련: 방을 만든 쪽이 받은 코드로(대소문자 무시) 참가하면 둘이 짝지어진다. 코드는 한 번 쓰면 사라진다.
    [Fact]
    public async Task FriendRoom_JoinWithTheCode_AssignsAGame_AndTheCodeIsUsedOnce()
    {
        var server = _server.With();
        await using TestClient host = await TestClient.ConnectAsync(server);
        await using TestClient guest = await TestClient.ConnectAsync(server);
        await using TestClient late = await TestClient.ConnectAsync(server);

        string code = await CreateRoomAsync(host);
        Assert.True(RoomCodes.IsValid(code));
        await guest.SendAsync(Join(MatchMode.JoinRoom, code.ToLowerInvariant()));

        AssertSameSession(await host.NextAsync("GameAssigned"), await guest.NextAsync("GameAssigned"));

        await late.SendAsync(Join(MatchMode.JoinRoom, code));
        Assert.Equal(ConnectionErrors.RoomNotFound, await late.NextErrorAsync());
    }

    // 닉네임이 규칙에 맞지 않으면 이유를 보내고 닫는다.
    [Fact]
    public async Task InvalidNickname_IsRejected()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server);

        await client.SendAsync(Join(nickname: "홍길동!"));

        Assert.Equal(ConnectionErrors.InvalidNickname, await client.NextErrorAsync());
        await client.WaitClosedAsync();
    }

    [Fact]
    public async Task JoinRoom_WithAnUnknownCode_IsRejected()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server.With());

        await client.SendAsync(Join(MatchMode.JoinRoom, "ZZZZZZ"));

        Assert.Equal(ConnectionErrors.RoomNotFound, await client.NextErrorAsync());
    }

    // 방을 만든 사람이 나가면 그 코드로 참가할 수 없다(나간 사람과 짝지어지지 않는다).
    [Fact]
    public async Task RoomCode_IsGoneAfterTheHostLeaves()
    {
        var server = _server.With();
        TestClient host = await TestClient.ConnectAsync(server);
        string code = await CreateRoomAsync(host);
        await host.DisposeAsync();
        await using TestClient guest = await TestClient.ConnectAsync(server);

        await guest.SendAsync(Join(MatchMode.JoinRoom, code));

        Assert.Equal(ConnectionErrors.RoomNotFound, await guest.NextErrorAsync());
    }

    // 빠른 대전 대기자와 방을 만든 사람은 서로 짝지어지지 않는다.
    [Fact]
    public async Task QuickMatch_AndFriendRooms_DoNotMix()
    {
        var server = _server.With();
        await using TestClient host = await TestClient.ConnectAsync(server);
        await using TestClient quick1 = await TestClient.ConnectAsync(server);
        await using TestClient quick2 = await TestClient.ConnectAsync(server);
        await using TestClient guest = await TestClient.ConnectAsync(server);
        string code = await CreateRoomAsync(host);

        await quick1.SendAsync(Join(MatchMode.Quick));
        await quick2.SendAsync(Join(MatchMode.Quick));
        JsonElement quickGame = await quick1.NextAsync("GameAssigned");
        AssertSameSession(quickGame, await quick2.NextAsync("GameAssigned"));

        await guest.SendAsync(Join(MatchMode.JoinRoom, code));
        JsonElement friendGame = await host.NextAsync("GameAssigned");
        AssertSameSession(friendGame, await guest.NextAsync("GameAssigned"));
        Assert.NotEqual(quickGame.GetProperty("SessionId").GetString(), friendGame.GetProperty("SessionId").GetString());
    }

    // 세션 수가 다 차면 새로 짝지어지는 쪽만 거절한다. 기다리던 쪽은 계속 기다리다 경기 하나가 끝나 자리가 나면 짝지어진다.
    [Fact]
    public async Task FullServer_RefusesTheNewcomer_AndTheWaiterKeepsWaiting()
    {
        var server = _server.With(game: options => options.ReconnectGrace = TimeSpan.Zero, host: options => options.MaxSessions = 1);
        var (a, b, _, _) = await StartMatchAsync(server);
        await using var _b = b;
        await using TestClient waiter = await TestClient.ConnectAsync(server);
        await using TestClient late = await TestClient.ConnectAsync(server);
        await using TestClient next = await TestClient.ConnectAsync(server);
        await WaitInQuickMatchAsync(waiter);

        await late.SendAsync(Join());
        Assert.Equal(ConnectionErrors.ServerFull, await late.NextErrorAsync());

        await a.DisposeAsync();
        await WaitUntilAsync(() => server.Services.GetRequiredService<GameHost>().Count == 0);
        await next.SendAsync(Join());
        AssertSameSession(await waiter.NextAsync("GameAssigned"), await next.NextAsync("GameAssigned"));
    }

    /// <summary>방을 만들고 발급받은 코드를 돌려준다.</summary>
    private static async Task<string> CreateRoomAsync(TestClient host)
    {
        await host.SendAsync(Join(MatchMode.CreateRoom));
        return (await host.NextAsync("RoomCreated")).GetProperty("RoomCode").GetString()!;
    }

    /// <summary>두 경기 배정이 같은 세션의 서로 다른 좌석 토큰인지.</summary>
    private static void AssertSameSession(JsonElement first, JsonElement second)
    {
        Assert.Equal(first.GetProperty("SessionId").GetString(), second.GetProperty("SessionId").GetString());
        Assert.NotEqual(first.GetProperty("SessionToken").GetString(), second.GetProperty("SessionToken").GetString());
    }

    #endregion
}
