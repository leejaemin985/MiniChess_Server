namespace MiniChess.Server.Users;

/// <summary>
/// 계정의 로그인 수단 한 줄(auth_identities 표). (Provider, Subject) 는 계정 하나만 가리킨다.
/// 게스트는 Provider 가 "guest" 이고 Subject 가 게스트 키의 해시다(키 값은 저장하지 않는다).
/// 아이디/비밀번호는 Provider 가 "password" 이고 Subject 가 아이디(LoginIds.Normalize 한 값)다. 비밀번호 해시는 Password 에 따로 있다.
/// </summary>
internal sealed class AuthIdentity
{
    public long Id { get; set; }

    public long AccountId { get; set; }

    public Account Account { get; set; } = null!;

    public string Provider { get; set; } = "";

    public string Subject { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    /// <summary>아이디/비밀번호 수단의 비밀번호 해시. 다른 수단은 null.</summary>
    public PasswordCredential? Password { get; set; }
}
