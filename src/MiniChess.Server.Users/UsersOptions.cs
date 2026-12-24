namespace MiniChess.Server.Users;

/// <summary>
/// 사용자 계층 운영 설정. 서버에서는 appsettings.json 의 "MiniChess:Users" 절에서 바꾼다.
/// DB 접속 정보는 비밀이라 여기 두지 않는다(UsersDb 절, UsersDatabase.ConnectionString, README "사용자 DB").
/// </summary>
public sealed class UsersOptions
{
    /// <summary>
    /// 접속 토큰을 이만큼 쓰지 않으면 만료된다. 쓰는 동안은 만료를 지금부터 이만큼 뒤로 미룬다(남은 시간이 절반 아래로 줄었을 때만, AccountService.CheckAccessTokenAsync).
    /// 만료되면 클라이언트가 다시 로그인한다.
    /// </summary>
    public TimeSpan AccessTokenIdleTimeout { get; set; } = TimeSpan.FromDays(1);

    /// <summary>접속 토큰을 계속 써도 로그인한 때부터 이만큼 지나면 만료된다(만료를 미루어도 넘기지 않는다). AccessTokenIdleTimeout 보다 짧으면 안 된다.</summary>
    public TimeSpan AccessTokenMaxLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>만료된 접속 토큰을 DB 에서 지우는 주기. 서버가 시작할 때 한 번, 그 뒤 이 주기마다 IAccounts.DeleteExpiredAccessTokensAsync 를 부른다.</summary>
    public TimeSpan AccessTokenCleanupInterval { get; set; } = TimeSpan.FromHours(1);
}
