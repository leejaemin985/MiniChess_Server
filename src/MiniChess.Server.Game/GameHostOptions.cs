namespace MiniChess.Server.Game;

/// <summary>세션 목록(GameHost) 운영 설정. 서버에서는 appsettings.json 의 "MiniChess:GameHost" 절에서 바꾼다.</summary>
public sealed class GameHostOptions
{
    /// <summary>동시에 둘 수 있는 세션 수(입장을 기다리는 것 포함). 다 차면 새 세션을 만들지 않는다.</summary>
    public int MaxSessions { get; set; } = 100;
}
