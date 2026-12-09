using MiniChess.Core.Controller;
using MiniChess.Protocol;

namespace MiniChess.Server.Game;

/// <summary>
/// 인게임 세션 설정. 운영 값(EnterTimeout, ReconnectGrace)은 서버의 appsettings.json "MiniChess:GameSession" 절에서 바꾼다.
/// 턴과 배치 제한 시간은 클라이언트와 같아야 하므로 Protocol 의 값(OnlineMatch)을 따르며, 테스트에서만 바꾼다.
/// </summary>
public sealed class GameSessionOptions
{
    /// <summary>한 턴의 제한 시간. 다 되면 서버가 그 팀의 턴을 끝낸다.</summary>
    public TimeSpan TurnTime { get; set; } = TimeSpan.FromSeconds(OnlineMatch.TurnTimeSeconds);

    /// <summary>배치 단계의 제한 시간. 다 되면 서버가 아직 배치하지 않은 팀을 무작위로 배치한다.</summary>
    public TimeSpan SetupTime { get; set; } = TimeSpan.FromSeconds(OnlineMatch.SetupTimeSeconds);

    /// <summary>세션을 만든 뒤 두 좌석이 모두 들어와야 하는 시간. 넘으면 경기를 시작하지 않고 세션을 취소한다.</summary>
    public TimeSpan EnterTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 경기 중 끊긴 좌석이 같은 토큰으로 다시 들어올 수 있는 시간. 지나도 돌아오지 않으면 끊김으로 끝낸다(전투 중이면 상대 승리).
    /// 0 이면 기다리지 않고 끊기는 즉시 끝낸다.
    /// </summary>
    public TimeSpan ReconnectGrace { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>경기를 만든다(시드). 클라이언트와 같은 설정이어야 한다(ConfigHash).</summary>
    public Func<long, GameController> CreateGame { get; set; } = OnlineMatch.Create;
}
