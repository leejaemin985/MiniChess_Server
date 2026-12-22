namespace MiniChess.Server.Users;

/// <summary>
/// 계정과 로그인(구현과 규칙은 AccountService). 서버는 이 인터페이스로만 부르고, 서버 테스트는 메모리 가짜로 바꿔 DB 없이 돈다.
/// 모두 DB 를 기다리므로 잠금 안에서 부르지 않는다.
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

    /// <summary>접속 토큰의 계정. 토큰이 없거나 맞지 않거나 만료됐으면 null.</summary>
    Task<AccountInfo?> FindByAccessTokenAsync(string? accessToken, CancellationToken cancellation = default);

    /// <summary>닉네임을 바꾼다. nickname 은 CreateGuestAsync 와 같은 조건이다. 계정이 없으면 null.</summary>
    Task<AccountInfo?> ChangeNicknameAsync(long accountId, string nickname, CancellationToken cancellation = default);
}
