namespace MiniChess.Server.Users;

/// <summary>
/// 계정 한 줄(accounts 표). 로그인 수단(AuthIdentity)은 따로 두므로 계정 하나에 게스트 키와 나중의 소셜 로그인이 함께 붙을 수 있다.
/// 밖으로는 AccountInfo 로만 내보낸다.
/// </summary>
internal sealed class Account
{
    /// <summary>DB 안의 키. 서버 안에서만 쓰고 클라이언트에 보내지 않는다.</summary>
    public long Id { get; set; }

    /// <summary>공개 Id(PlayerKeys.IdLength 자, RoomIds.Alphabet). 같은 닉네임을 구분하는 값이고 계정이 있는 동안 바뀌지 않는다.</summary>
    public string PlayerId { get; set; } = "";

    /// <summary>닉네임(Nicknames 규칙). 다른 계정과 겹쳐도 된다.</summary>
    public string Nickname { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    /// <summary>마지막으로 로그인해 접속 토큰을 받은 때. 아직 없으면 null.</summary>
    public DateTime? LastLoginAt { get; set; }

    public List<AuthIdentity> Identities { get; set; } = new();
}
