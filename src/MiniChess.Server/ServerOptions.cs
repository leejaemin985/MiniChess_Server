using MiniChess.Protocol;

namespace MiniChess.Server;

/// <summary>
/// 연결과 참가 검사 설정. 운영 값(SendTimeout, HandshakeTimeout, MaxConnections, MaxConnectionsPerAddress, TrustedProxies, SignUpsPerAddressPerHour, PasswordLoginsPerAddressPerMinute)은 appsettings.json 의 "MiniChess:Server" 절에서 바꾼다.
/// 프로토콜 값(ConnectionTimeout, ConfigHash)은 클라이언트와 맞아야 하므로 기본값(Protocol)을 따르며, 테스트에서만 바꾼다. 경기 운영 설정은 GameSessionOptions 에 있다.
/// </summary>
public sealed class ServerOptions
{
    /// <summary>이 시간 동안 클라이언트에게서 아무 메시지도 받지 못하면 끊긴 것으로 본다.</summary>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(ProtocolInfo.ConnectionTimeoutSeconds);

    /// <summary>보내기 하나가 이 시간 안에 끝나지 않으면(상대가 받지 않음) 연결을 끊는다.</summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>접속한 뒤 첫 메시지(참가, 입장)를 보내야 하는 시간. 넘으면 끊는다(아무것도 보내지 않는 연결이 자리를 오래 차지하지 않게).</summary>
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>동시에 열어 둘 수 있는 연결 수(로비와 인게임 연결 모두). 넘으면 새 연결을 거절한다.</summary>
    public int MaxConnections { get; set; } = 500;

    /// <summary>한 주소(IP)에서 동시에 열어 둘 수 있는 연결 수. 넘으면 그 주소의 새 연결을 거절한다(한 곳이 자리를 다 차지하지 않게).</summary>
    public int MaxConnectionsPerAddress { get; set; } = 10;

    /// <summary>
    /// 믿을 리버스 프록시(IP 주소, 또는 "주소/길이" 대역). 여기서 온 요청은 X-Forwarded-For 의 주소를 클라이언트 주소로 본다(주소별 연결 제한, /status).
    /// 같은 PC 의 프록시(루프백)는 넣지 않아도 믿는다. 다른 곳에서 온 X-Forwarded-For 는 무시한다.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = new();

    /// <summary>
    /// 한 주소(IP)에서 한 시간에 만들 수 있는 계정 수(아이디/비밀번호와 게스트를 합쳐 센다. 남용 방지). 넘으면 TooManyRequests(HTTP 429)로 거절한다.
    /// 같은 공유기 뒤의 여러 명도 같은 주소로 보이므로 넉넉히 둔다. 1 이상이어야 한다(아니면 서버가 시작하지 않는다).
    /// </summary>
    public int SignUpsPerAddressPerHour { get; set; } = 20;

    /// <summary>
    /// 한 주소(IP)에서 1분에 할 수 있는 아이디/비밀번호 로그인 수(성공 포함. 비밀번호 대입 방지). 넘으면 TooManyRequests(HTTP 429)로 거절한다.
    /// 1 이상이어야 한다(아니면 서버가 시작하지 않는다).
    /// </summary>
    public int PasswordLoginsPerAddressPerMinute { get; set; } = 10;

    /// <summary>클라이언트가 참가하거나 입장할 때 보내야 하는 설정 지문.</summary>
    public string ConfigHash { get; set; } = OnlineMatch.ConfigHash();
}
