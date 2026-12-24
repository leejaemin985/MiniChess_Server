namespace MiniChess.Server.Users;

/// <summary>
/// 발급한 접속 토큰 한 줄(access_tokens 표). 토큰 값은 저장하지 않고 해시로 찾는다(DB 가 새어도 토큰을 쓸 수 없게).
/// ExpiresAt 이 지나거나 RevokedAt 이 있으면 쓸 수 없다. ExpiresAt 은 토큰을 쓰는 동안 뒤로 미뤄지고(CreatedAt 에서 최대 수명까지),
/// 만료된 줄은 서버가 주기적으로 지운다(AccountService.CheckAccessTokenAsync, DeleteExpiredAccessTokensAsync).
/// </summary>
internal sealed class AccessToken
{
    public string TokenHash { get; set; } = "";

    public long AccountId { get; set; }

    public Account Account { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    /// <summary>
    /// 같은 계정이 다른 곳에서 로그인해 무효가 된 시각(무효가 아니면 null). 무효가 된 줄도 만료될 때까지 남겨 두어,
    /// 그 토큰이 다시 오면 "다른 곳에서 로그인"으로 알린다(AccessTokenStatus.LoggedInElsewhere).
    /// </summary>
    public DateTime? RevokedAt { get; set; }
}
