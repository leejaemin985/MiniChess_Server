namespace MiniChess.Server.Game;

/// <summary>
/// 좌석에 앉을 플레이어(닉네임, PlayerId). 세션을 만든 쪽이 정해 넘기고, 세션은 경기 시작 메시지로 양쪽에 알린다.
/// 둘 다 공개해도 되는 값이라 로그에 남긴다(닉네임#PlayerId). 닉네임은 겹칠 수 있고 PlayerId 로 구분한다.
/// </summary>
public sealed record PlayerProfile(string Nickname, string PlayerId)
{
    public override string ToString() => $"{Nickname}#{PlayerId}";
}
