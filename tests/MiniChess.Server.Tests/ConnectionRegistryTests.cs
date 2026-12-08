using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Entry;
using MiniChess.Server.Tests.Support;

namespace MiniChess.Server.Tests;

/// <summary>연결 목록: 전체와 주소별 연결 수 제한, 서버 종료 때 남은 연결 정리. 가짜 연결로 소켓 없이 본다.</summary>
public class ConnectionRegistryTests
{
    private static readonly IPAddress Home = IPAddress.Parse("192.168.0.20");
    private static readonly IPAddress Office = IPAddress.Parse("10.0.0.7");

    // 전체 연결 수가 다 차면 새 연결을 거절하고, 하나가 끝나면 다시 받는다.
    [Fact]
    public void TryAdd_RefusesPastTheTotalLimit_UntilOneIsRemoved()
    {
        ConnectionRegistry connections = Create(options => options.MaxConnections = 2);
        var first = new FakeClient("first");
        Assert.Null(connections.TryAdd(first, Home));
        Assert.Null(connections.TryAdd(new FakeClient("second"), Office));

        Assert.Equal(ConnectionErrors.ServerFull, connections.TryAdd(new FakeClient("third"), null)?.Code);

        connections.Remove(first);
        Assert.Null(connections.TryAdd(new FakeClient("fourth"), Home));
        Assert.Equal(2, connections.Count);
    }

    // 한 주소의 연결 수가 다 차면 그 주소만 거절한다. IPv6 로 감싼 같은 IPv4 주소도 같은 주소로 센다. 주소를 모르는 연결은 전체 수만 센다.
    [Fact]
    public void TryAdd_RefusesPastThePerAddressLimit_ForThatAddressOnly()
    {
        ConnectionRegistry connections = Create(options => options.MaxConnectionsPerAddress = 2);
        var first = new FakeClient("first");
        connections.TryAdd(first, Home);
        connections.TryAdd(new FakeClient("second"), Home);

        Assert.Equal(ConnectionErrors.TooManyConnections, connections.TryAdd(new FakeClient("third"), Home)?.Code);
        Assert.Equal(ConnectionErrors.TooManyConnections, connections.TryAdd(new FakeClient("mapped"), Home.MapToIPv6())?.Code);
        Assert.Null(connections.TryAdd(new FakeClient("office"), Office));
        Assert.All(Enumerable.Range(0, 3), i => Assert.Null(connections.TryAdd(new FakeClient($"unknown{i}"), null)));

        connections.Remove(first);
        Assert.Null(connections.TryAdd(new FakeClient("back"), Home));
    }

    // 서버를 끄면 남은 연결에 서버 점검을 알리고 닫는다. 그 뒤의 연결은 받지 않는다.
    [Fact]
    public void Shutdown_TellsEveryoneLeft_AndRefusesNewConnections()
    {
        ConnectionRegistry connections = Create();
        var clients = new[] { new FakeClient("a"), new FakeClient("b") };
        foreach (FakeClient client in clients)
            connections.TryAdd(client, Home);

        connections.Shutdown();

        Assert.All(clients, client =>
        {
            Assert.Equal(ConnectionErrors.Maintenance, client.Last<ErrorMessage>().Code);
            Assert.NotNull(client.ClosedWith);
        });
        Assert.Equal(ConnectionErrors.Maintenance, connections.TryAdd(new FakeClient("late"), Office)?.Code);
    }

    private static ConnectionRegistry Create(Action<ServerOptions>? configure = null)
    {
        var options = new ServerOptions();
        configure?.Invoke(options);
        return new ConnectionRegistry(options, NullLogger<ConnectionRegistry>.Instance);
    }
}
