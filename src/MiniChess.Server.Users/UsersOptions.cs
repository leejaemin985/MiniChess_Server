namespace MiniChess.Server.Users;

/// <summary>
/// 사용자 계층 운영 설정. 서버에서는 appsettings.json 의 "MiniChess:Users" 절에서 바꾼다.
/// DB 접속 정보는 비밀이라 여기 두지 않는다(UsersDb 절, UsersDatabase.ConnectionString, README "사용자 DB").
/// </summary>
public sealed class UsersOptions
{
    /// <summary>접속 토큰을 쓸 수 있는 시간. 지나면 클라이언트가 게스트 키로 다시 로그인해 새 토큰을 받는다.</summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromDays(1);
}
