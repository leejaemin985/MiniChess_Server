namespace MiniChess.Server.Matches;

/// <summary>대기방 운영 설정. appsettings.json 의 "MiniChess:Lobby" 절에서 바꾼다.</summary>
public sealed class LobbyOptions
{
    /// <summary>경기가 끝난 뒤(취소 포함) 방으로 돌아와야 하는 시간. 넘으면 돌아오지 않은 자리를 비운다.</summary>
    public TimeSpan ReturnTimeout { get; set; } = TimeSpan.FromSeconds(30);
}
