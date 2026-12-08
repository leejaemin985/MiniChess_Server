using System.Net;
using MiniChess.Protocol;
using MiniChess.Server.Game;

namespace MiniChess.Server.Entry;

/// <summary>
/// 지금 열린 클라이언트 연결 목록(로비와 인게임 연결 모두). 전체 연결 수와 주소(IP)별 연결 수를 제한하고(ServerOptions),
/// 서버를 끌 때 남은 연결(첫 메시지를 아직 보내지 않은 연결 등)에 알리고 닫는다. 여러 스레드에서 같이 불러도 된다.
/// 주소를 모르는 연결(테스트 서버 등)은 전체 수만 센다.
/// </summary>
public sealed class ConnectionRegistry
{
    private const string FullNotice = "서버가 가득 찼습니다. 잠시 후 다시 시도하세요.";
    private const string AddressFullNotice = "같은 곳에서 연결이 너무 많습니다. 잠시 후 다시 시도하세요.";
    private const string ShutdownNotice = "서버 점검 중입니다. 잠시 후 다시 접속하세요.";

    private readonly object _gate = new();

    /// <summary>연결 → 주소(모르면 null).</summary>
    private readonly Dictionary<IGameClient, IPAddress?> _connections = new();

    private readonly Dictionary<IPAddress, int> _perAddress = new();
    private readonly ServerOptions _options;
    private readonly ILogger<ConnectionRegistry> _logger;

    /// <summary>서버를 끄는 중이다(_gate 안에서만 쓴다). 더는 연결을 받지 않는다.</summary>
    private bool _stopping;

    public ConnectionRegistry(ServerOptions options, ILogger<ConnectionRegistry> logger)
    {
        _options = options;
        _logger = logger;
    }

    /// <summary>지금 열린 연결 수.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _connections.Count;
        }
    }

    /// <summary>
    /// 연결을 목록에 넣는다. 전체나 그 주소의 연결 수가 다 찼거나 서버를 끄는 중이면 넣지 않고 거절 사유를 돌려준다.
    /// 넣은 연결은 끝날 때 Remove 로 뺀다.
    /// </summary>
    public string? TryAdd(IGameClient connection, IPAddress? address)
    {
        address = Normalize(address);
        lock (_gate)
        {
            if (_stopping)
                return ShutdownNotice;
            if (_connections.Count >= _options.MaxConnections)
            {
                _logger.LogWarning("[{Connection}] refused: {Count} connections open", connection.Id, _connections.Count);
                return FullNotice;
            }

            int fromAddress = address != null ? _perAddress.GetValueOrDefault(address) : 0;
            if (address != null && fromAddress >= _options.MaxConnectionsPerAddress)
            {
                _logger.LogWarning("[{Connection}] refused: {Count} connections open from {Address}", connection.Id, fromAddress, address);
                return AddressFullNotice;
            }

            _connections.Add(connection, address);
            if (address != null)
                _perAddress[address] = fromAddress + 1;
            return null;
        }
    }

    /// <summary>끝난 연결을 목록에서 뺀다. 목록에 없으면 아무것도 하지 않는다.</summary>
    public void Remove(IGameClient connection)
    {
        lock (_gate)
        {
            if (!_connections.Remove(connection, out IPAddress? address) || address == null)
                return;

            if (--_perAddress[address] == 0)
                _perAddress.Remove(address);
        }
    }

    /// <summary>
    /// 서버를 끌 때 부른다(경기와 대기자는 그 전에 GameHost, Matchmaker 가 알리고 닫는다). 더는 연결을 받지 않고,
    /// 남은 연결에 서버 점검을 알리고 닫는다. 이미 닫는 중인 연결은 이 알림을 버린다.
    /// </summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            _stopping = true;
            foreach (IGameClient connection in _connections.Keys)
            {
                connection.Send(new ErrorMessage { Message = ShutdownNotice });
                connection.Close("server shutdown");
            }

            _logger.LogInformation("Connections closing: {Count} open", _connections.Count);
        }
    }

    /// <summary>IPv6 로 감싼 IPv4 주소(::ffff:1.2.3.4)는 IPv4 로 본다(같은 PC 가 두 주소로 세어지지 않게).</summary>
    private static IPAddress? Normalize(IPAddress? address) => address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
}
