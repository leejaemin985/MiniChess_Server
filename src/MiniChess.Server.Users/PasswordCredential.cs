namespace MiniChess.Server.Users;

/// <summary>
/// 아이디/비밀번호 로그인 수단의 비밀번호 해시 한 줄(password_credentials 표). 로그인 수단(AuthIdentity, Provider "password") 하나에 하나다.
/// 비밀번호는 저장하지 않고 PasswordHasher 의 해시와 그 방식(알고리즘, 반복 횟수, 페퍼 번호)과 솔트만 둔다.
/// </summary>
internal sealed class PasswordCredential
{
    public long IdentityId { get; set; }

    public AuthIdentity Identity { get; set; } = null!;

    public string Algorithm { get; set; } = "";

    public int Iterations { get; set; }

    /// <summary>해시에 쓴 페퍼의 번호(서버 설정 PasswordPeppers 의 키). 페퍼 값은 DB 에 두지 않는다.</summary>
    public int PepperId { get; set; }

    public byte[] Salt { get; set; } = Array.Empty<byte>();

    public byte[] Hash { get; set; } = Array.Empty<byte>();

    /// <summary>이 해시를 저장한 때(가입, 또는 방식이 바뀌어 다시 해시한 로그인).</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>다른 줄의 해시와 그 방식, 솔트, 저장한 때를 이 줄에 옮겨 적는다(어느 수단의 것인지는 그대로).</summary>
    public void CopyHashFrom(PasswordCredential other)
    {
        Algorithm = other.Algorithm;
        Iterations = other.Iterations;
        PepperId = other.PepperId;
        Salt = other.Salt;
        Hash = other.Hash;
        UpdatedAt = other.UpdatedAt;
    }
}
