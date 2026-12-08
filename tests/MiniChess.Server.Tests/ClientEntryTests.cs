using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Entry;
using MiniChess.Server.Tests.Support;
using static MiniChess.Server.Tests.Support.MatchSteps;

namespace MiniChess.Server.Tests;

/// <summary>
/// 연결의 입구(진입 계층): 연결 수 제한(전체, 주소별), 첫 메시지 제한 시간, 운영 확인 주소(/status).
/// 첫 메시지의 종류와 버전 검사는 LobbyTests, GameEntryTests 가 본다. 제한 규칙의 세부는 ConnectionRegistryTests 가 소켓 없이 본다.
/// </summary>
public class ClientEntryTests : IClassFixture<ServerFactory>
{
    private static readonly IPAddress Home = IPAddress.Parse("192.168.0.20");

    private readonly ServerFactory _server;

    public ClientEntryTests(ServerFactory server)
    {
        _server = server;
    }

    // 연결 수가 다 차면 새 연결에 이유를 알리고 닫는다. 연결 하나가 끝나면 다시 받는다.
    [Fact]
    public async Task TooManyConnections_TheNewOneIsTold_UntilOneLeaves()
    {
        var server = _server.With(server: options => options.MaxConnections = 2);
        TestClient waiter = await TestClient.ConnectAsync(server);
        await using TestClient host = await TestClient.ConnectAsync(server);
        await WaitInQuickMatchAsync(waiter);
        await host.SendAsync(Join(MatchMode.CreateRoom));
        await host.NextAsync("RoomCreated");

        await using TestClient late = await TestClient.ConnectAsync(server);
        Assert.Equal(ConnectionErrors.ServerFull, await late.NextErrorAsync());
        await late.WaitClosedAsync();

        await waiter.DisposeAsync();
        await WaitUntilAsync(() => ConnectionsOf(server).Count == 1);
        await using TestClient next = await TestClient.ConnectAsync(server);
        await WaitInQuickMatchAsync(next);
    }

    // 한 주소의 연결 수가 다 차면 그 주소의 새 연결을 거절한다.
    [Fact]
    public async Task TooManyConnectionsFromOneAddress_AreRefused()
    {
        var server = _server.With(server: options => options.MaxConnectionsPerAddress = 1, remoteAddress: Home);
        await using TestClient first = await TestClient.ConnectAsync(server);
        await WaitInQuickMatchAsync(first);

        await using TestClient second = await TestClient.ConnectAsync(server);

        Assert.Equal(ConnectionErrors.TooManyConnections, await second.NextErrorAsync());
    }

    // 첫 메시지를 제한 시간 안에 보내지 않는 연결은 닫는다. 참가를 마친 연결은 이 시간을 넘겨도 닫지 않는다.
    [Fact]
    public async Task SilentNewConnection_IsClosedAfterTheHandshakeTimeout_ButAJoinedOneStays()
    {
        var server = _server.With(server: options => options.HandshakeTimeout = TimeSpan.FromMilliseconds(300));
        await using TestClient silent = await TestClient.ConnectAsync(server);
        await using TestClient joined = await TestClient.ConnectAsync(server);
        await WaitInQuickMatchAsync(joined);

        await silent.WaitClosedAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        await joined.SendAsync(new PingMessage());
        await joined.NextAsync("Pong");
    }

    // /status 는 서버가 도는 PC 에서만 연결 수, 기다리는 방 수, 경기 수를 보여 준다.
    [Fact]
    public async Task Status_ShowsTheCounts_OnlyToTheServerPc()
    {
        var local = _server.With(remoteAddress: IPAddress.Loopback);
        await using TestClient waiter = await TestClient.ConnectAsync(local);
        await WaitInQuickMatchAsync(waiter);

        JsonElement status = JsonDocument.Parse(await local.CreateClient().GetStringAsync("/status")).RootElement;

        Assert.Equal((1, 1, 0), (status.GetProperty("connections").GetInt32(), status.GetProperty("rooms").GetInt32(), status.GetProperty("sessions").GetInt32()));
        var remote = _server.With(remoteAddress: Home);
        Assert.Equal(HttpStatusCode.NotFound, (await remote.CreateClient().GetAsync("/status")).StatusCode);
    }

    private static ConnectionRegistry ConnectionsOf(WebApplicationFactory<Program> server) => server.Services.GetRequiredService<ConnectionRegistry>();
}
