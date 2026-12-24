namespace MiniChess.Server.Users;

/// <summary>
/// 계정과 로그인(구현과 규칙은 AccountService). 서버는 이 인터페이스로만 부르고, 서버 테스트는 메모리 가짜로 바꿔 DB 없이 돈다.
/// 모두 DB 를 기다리므로 잠금 안에서 부르지 않는다.
/// 한 계정은 한 곳에서만 로그인한다: 로그인 메서드가 새 접속 토큰을 주면 그 계정의 앞 토큰은 모두 무효가 된다(CheckAccessTokenAsync 가 LoggedInElsewhere).
/// 그 계정이 대기방에 붙어 있던 연결을 닫는 일은 부르는 쪽(서버)이 한다.
/// </summary>
public interface IAccounts
{
    /// <summary>
    /// 아이디/비밀번호 계정을 만들고 로그인까지 한다. 첫 닉네임은 아이디다. 다른 계정이 쓰는 아이디면 null.
    /// loginId 는 LoginIds.Normalize 한, 규칙에 맞는 값이고 password 는 Passwords 규칙에 맞아야 한다(아니면 ArgumentException).
    /// </summary>
    Task<AccessGrant?> CreateWithPasswordAsync(string loginId, string password, CancellationToken cancellation = default);

    /// <summary>아이디/비밀번호로 로그인해 새 접속 토큰을 준다. 없는 아이디거나 비밀번호가 틀리면 null(둘을 구분하지 않는다).</summary>
    Task<AccessGrant?> LogInWithPasswordAsync(string? loginId, string? password, CancellationToken cancellation = default);

    /// <summary>게스트 계정을 만들고 로그인까지 한다. nickname 은 Nicknames.Normalize 한, 규칙에 맞는 값이어야 한다(아니면 ArgumentException).</summary>
    Task<GuestSignUp> CreateGuestAsync(string nickname, CancellationToken cancellation = default);

    /// <summary>게스트 키로 로그인해 새 접속 토큰을 준다. 키에 맞는 계정이 없으면 null.</summary>
    Task<AccessGrant?> LogInGuestAsync(string? guestKey, CancellationToken cancellation = default);

    /// <summary>
    /// 접속 토큰을 확인한다: 쓸 수 있으면 그 계정, 아니면 없거나 맞지 않거나 만료됐는지(Invalid), 다른 곳의 로그인으로 무효가 됐는지(LoggedInElsewhere).
    /// 쓸 수 있는 토큰은 이때 만료가 미뤄진다(토큰을 쓰는 동안은 유휴 만료가 오지 않는다. 최대 수명은 넘기지 않는다).
    /// </summary>
    Task<AccessTokenCheck> CheckAccessTokenAsync(string? accessToken, CancellationToken cancellation = default);

    /// <summary>만료된 접속 토큰을 모두 지우고 지운 수를 준다. 서버가 주기적으로 부른다(UsersOptions.AccessTokenCleanupInterval).</summary>
    Task<int> DeleteExpiredAccessTokensAsync(CancellationToken cancellation = default);

    /// <summary>닉네임을 바꾼다. nickname 은 CreateGuestAsync 와 같은 조건이다. 계정이 없으면 null.</summary>
    Task<AccountInfo?> ChangeNicknameAsync(long accountId, string nickname, CancellationToken cancellation = default);
}
