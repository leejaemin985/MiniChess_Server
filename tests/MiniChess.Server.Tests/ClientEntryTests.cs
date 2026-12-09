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
/// 연결의 입구(진입 계층): 연결 수 제한(전체, 주소별), 첫 메시지 제한 시간, 프록시가 보낸 클라이언트 주소(X-Forwarded-For), 운영 확인 주소(/status), 방 목록(/rooms).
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
        await WaitInRoomAsync(waiter);
        await host.SendAsync(Join(MatchMode.CreateRoom));
        await host.NextAsync("RoomState");

        await using TestClient late = await TestClient.ConnectAsync(server);
        Assert.Equal(ConnectionErrors.ServerFull, await late.NextErrorAsync());
        await late.WaitClosedAsync();

        await waiter.DisposeAsync();
        await WaitUntilAsync(() => ConnectionsOf(server).Count == 1);
        await using TestClient next = await TestClient.ConnectAsync(server);
        await WaitInRoomAsync(next);
    }

    // 한 주소의 연결 수가 다 차면 그 주소의 새 연결을 거절한다.
    [Fact]
    public async Task TooManyConnectionsFromOneAddress_AreRefused()
    {
        var server = _server.With(server: options => options.MaxConnectionsPerAddress = 1, remoteAddress: Home);
        await using TestClient first = await TestClient.ConnectAsync(server);
        await WaitInRoomAsync(first);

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
        await WaitInRoomAsync(joined);

        await silent.WaitClosedAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        await joined.SendAsync(new PingMessage());
        await joined.NextAsync("Pong");
    }

    // /status 는 서버가 도는 PC 에서만 연결 수, 대기방 수, 경기 수를 보여 준다.
    [Fact]
    public async Task Status_ShowsTheCounts_OnlyToTheServerPc()
    {
        var local = _server.With(remoteAddress: IPAddress.Loopback);
        await using TestClient waiter = await TestClient.ConnectAsync(local);
        await WaitInRoomAsync(waiter);

        JsonElement status = JsonDocument.Parse(await local.CreateClient().GetStringAsync("/status")).RootElement;

        Assert.Equal((1, 1, 0), (status.GetProperty("connections").GetInt32(), status.GetProperty("rooms").GetInt32(), status.GetProperty("sessions").GetInt32()));
        var remote = _server.With(remoteAddress: Home);
        Assert.Equal(HttpStatusCode.NotFound, (await remote.CreateClient().GetAsync("/status")).StatusCode);
    }

    // 같은 PC 의 프록시 뒤에서는 X-Forwarded-For 의 주소로 연결 수를 세고, 프록시를 거쳐 온 /status 요청에는 답하지 않는다.
    [Fact]
    public async Task BehindALocalProxy_TheForwardedAddressCounts_AndStatusIsHidden()
    {
        var server = _server.With(server: options => options.MaxConnectionsPerAddress = 1, remoteAddress: IPAddress.Loopback);
        await using TestClient a = await TestClient.ConnectAsync(server, forwardedFor: "203.0.113.5");
        await WaitInRoomAsync(a);
        await using TestClient b = await TestClient.ConnectAsync(server, forwardedFor: "203.0.113.6");
        await WaitInRoomAsync(b);

        await using TestClient again = await TestClient.ConnectAsync(server, forwardedFor: "203.0.113.5");
        Assert.Equal(ConnectionErrors.TooManyConnections, await again.NextErrorAsync());

        using var proxied = new HttpRequestMessage(HttpMethod.Get, "/status");
        proxied.Headers.Add("X-Forwarded-For", "203.0.113.5");
        Assert.Equal(HttpStatusCode.NotFound, (await server.CreateClient().SendAsync(proxied)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await server.CreateClient().GetAsync("/status")).StatusCode);
    }

    // 믿지 않는 곳에서 온 X-Forwarded-For 는 무시한다(주소를 속여 연결 제한을 피하지 못한다). TrustedProxies 에 넣은 대역의 프록시는 믿는다.
    [Fact]
    public async Task ForwardedAddress_IsIgnoredFromAnUntrustedSender_AndTrustedFromAListedNetwork()
    {
        var untrusted = _server.With(server: options => options.MaxConnectionsPerAddress = 1, remoteAddress: Home);
        await using TestClient first = await TestClient.ConnectAsync(untrusted, forwardedFor: "203.0.113.5");
        await WaitInRoomAsync(first);
        await using TestClient spoofed = await TestClient.ConnectAsync(untrusted, forwardedFor: "203.0.113.6");
        Assert.Equal(ConnectionErrors.TooManyConnections, await spoofed.NextErrorAsync());

        var trusted = _server.With(
            server: options => { options.MaxConnectionsPerAddress = 1; options.TrustedProxies.Add("192.168.0.0/24"); }, remoteAddress: Home);
        await using TestClient one = await TestClient.ConnectAsync(trusted, forwardedFor: "203.0.113.5");
        await WaitInRoomAsync(one);
        await using TestClient other = await TestClient.ConnectAsync(trusted, forwardedFor: "203.0.113.6");
        await WaitInRoomAsync(other);
    }

    // 믿을 프록시 설정의 형식이 틀리면 서버가 시작하지 않는다.
    [Fact]
    public void MalformedTrustedProxy_StopsTheServerFromStarting()
    {
        var server = _server.With(server: options => options.TrustedProxies.Add("not-an-address"));

        Exception error = Assert.ThrowsAny<Exception>(() => server.CreateClient());

        Assert.Contains("TrustedProxies", error.ToString());
    }

    // 방 목록(/rooms)은 누구에게나 방마다 Id, 인원, 상태를 JSON 으로 보여 주고, 웹 빌드가 다른 주소에서 부를 수 있게 CORS 를 연다.
    [Fact]
    public async Task RoomList_ShowsTheRooms_ToAnyone_FromAnyOrigin()
    {
        var server = _server.With(remoteAddress: Home);
        await using TestClient waiter = await TestClient.ConnectAsync(server);
        string roomId = (await WaitInRoomAsync(waiter)).GetProperty("RoomId").GetString()!;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/" + ProtocolInfo.RoomsPath);
        request.Headers.Add("Origin", "https://example.github.io");
        using HttpResponseMessage response = await server.CreateClient().SendAsync(request);

        RoomSummary room = Assert.Single(ProtocolJson.DecodeRoomList(await response.Content.ReadAsStringAsync())!.Rooms);
        Assert.Equal((roomId, 1, false, true), (room.RoomId, room.MemberCount, room.Playing, room.CanEnter));
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("*", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private static ConnectionRegistry ConnectionsOf(WebApplicationFactory<Program> server) => server.Services.GetRequiredService<ConnectionRegistry>();
}
