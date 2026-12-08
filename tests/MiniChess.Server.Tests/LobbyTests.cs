using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniChess.Protocol;
using MiniChess.Server.Game;
using MiniChess.Server.Tests.Support;
using static MiniChess.Server.Tests.Support.MatchSteps;

namespace MiniChess.Server.Tests;

/// <summary>로비 연결(/ws): 참가 검사(버전, 설정 지문), 연결 확인, 짝짓기(빠른 대전, 친구 대련 방 코드).</summary>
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

        Assert.Contains("버전", (await client.NextAsync("Error")).GetProperty("Message").GetString());
    }

    [Fact]
    public async Task DifferentConfigHash_IsRejected()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server);

        await client.SendAsync(new JoinMatchMessage { ProtocolVersion = ProtocolInfo.Version, ConfigHash = "other build" });

        Assert.Contains("설정", (await client.NextAsync("Error")).GetProperty("Message").GetString());
    }

    [Fact]
    public async Task FirstMessage_MustBeJoinMatch()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server);

        await client.SendAsync(new PingMessage());

        Assert.Contains("JoinMatch", (await client.NextAsync("Error")).GetProperty("Message").GetString());
    }

    [Fact]
    public async Task Ping_IsAnsweredWithPong()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server);
        await client.SendAsync(Join());

        await client.SendAsync(new PingMessage());

        await client.NextAsync("Pong");
    }

    #endregion

    #region Matchmaking

    // 친구 대련: 방을 만든 쪽이 받은 코드로(대소문자 무시) 참가하면 둘이 짝지어진다. 코드는 한 번 쓰면 사라진다.
    [Fact]
    public async Task FriendRoom_JoinWithTheCode_StartsTheMatch_AndTheCodeIsUsedOnce()
    {
        var server = _server.With();
        await using TestClient host = await TestClient.ConnectAsync(server);
        await using TestClient guest = await TestClient.ConnectAsync(server);
        await using TestClient late = await TestClient.ConnectAsync(server);

        string code = await CreateRoomAsync(host);
        Assert.True(RoomCodes.IsValid(code));
        await guest.SendAsync(Join(MatchMode.JoinRoom, code.ToLowerInvariant()));

        JsonElement hostStart = await host.NextAsync("MatchStarted");
        JsonElement guestStart = await guest.NextAsync("MatchStarted");
        Assert.NotEqual(hostStart.GetProperty("YourTeam").GetString(), guestStart.GetProperty("YourTeam").GetString());

        await late.SendAsync(Join(MatchMode.JoinRoom, code));
        Assert.Contains("방을 찾을 수 없습니다", (await late.NextAsync("Error")).GetProperty("Message").GetString());
    }

    [Fact]
    public async Task JoinRoom_WithAnUnknownCode_IsRejected()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server.With());

        await client.SendAsync(Join(MatchMode.JoinRoom, "ZZZZZZ"));

        Assert.Contains("방을 찾을 수 없습니다", (await client.NextAsync("Error")).GetProperty("Message").GetString());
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

        await guest.NextAsync("Error");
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
        JsonElement quick1Start = await quick1.NextAsync("MatchStarted");
        JsonElement quick2Start = await quick2.NextAsync("MatchStarted");
        Assert.NotEqual(quick1Start.GetProperty("YourTeam").GetString(), quick2Start.GetProperty("YourTeam").GetString());

        await guest.SendAsync(Join(MatchMode.JoinRoom, code));
        await host.NextAsync("MatchStarted");
        await guest.NextAsync("MatchStarted");
    }

    // 세션 수가 다 차면 새로 짝지어지는 쪽만 거절한다. 기다리던 쪽은 계속 기다리다 경기 하나가 끝나 자리가 나면 짝지어진다.
    [Fact]
    public async Task FullServer_RefusesTheNewcomer_AndTheWaiterKeepsWaiting()
    {
        var server = _server.With(host: options => options.MaxSessions = 1);
        var (a, b, _, _) = await StartMatchAsync(server);
        await using var _b = b;
        await using TestClient waiter = await TestClient.ConnectAsync(server);
        await using TestClient late = await TestClient.ConnectAsync(server);
        await using TestClient next = await TestClient.ConnectAsync(server);
        await WaitInQuickMatchAsync(waiter);

        await late.SendAsync(Join());
        Assert.Contains("가득", (await late.NextAsync("Error")).GetProperty("Message").GetString());

        await a.DisposeAsync();
        await WaitUntilAsync(() => server.Services.GetRequiredService<GameHost>().Count == 0);
        await next.SendAsync(Join());
        await waiter.NextAsync("MatchStarted");
        await next.NextAsync("MatchStarted");
    }

    /// <summary>방을 만들고 발급받은 코드를 돌려준다.</summary>
    private static async Task<string> CreateRoomAsync(TestClient host)
    {
        await host.SendAsync(Join(MatchMode.CreateRoom));
        return (await host.NextAsync("RoomCreated")).GetProperty("RoomCode").GetString()!;
    }

    #endregion
}
