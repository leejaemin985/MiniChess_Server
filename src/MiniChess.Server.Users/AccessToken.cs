namespace MiniChess.Server.Users;

/// <summary>
/// 발급한 접속 토큰 한 줄(access_tokens 표). 토큰 값은 저장하지 않고 해시로 찾는다(DB 가 새어도 토큰을 쓸 수 없게).
/// ExpiresAt 이 지나면 쓸 수 없고, 그 계정이 다시 로그인할 때 지운다.
/// </summary>
internal sealed class AccessToken
{
    public string TokenHash { get; set; } = "";

    public long AccountId { get; set; }

    public Account Account { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }
}
