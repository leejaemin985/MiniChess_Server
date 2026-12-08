using MiniChess.Protocol;

namespace MiniChess.Server;

/// <summary>
/// 연결과 참가 검사 설정. 운영 값(SendTimeout)은 appsettings.json 의 "MiniChess:Server" 절에서 바꾼다.
/// 프로토콜 값(ConnectionTimeout, ConfigHash)은 클라이언트와 맞아야 하므로 기본값(Protocol)을 따르며, 테스트에서만 바꾼다. 경기 운영 설정은 GameSessionOptions 에 있다.
/// </summary>
public sealed class ServerOptions
{
    /// <summary>이 시간 동안 클라이언트에게서 아무 메시지도 받지 못하면 끊긴 것으로 본다.</summary>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(ProtocolInfo.ConnectionTimeoutSeconds);

    /// <summary>보내기 하나가 이 시간 안에 끝나지 않으면(상대가 받지 않음) 연결을 끊는다.</summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>클라이언트가 참가하거나 입장할 때 보내야 하는 설정 지문.</summary>
    public string ConfigHash { get; set; } = OnlineMatch.ConfigHash();
}
