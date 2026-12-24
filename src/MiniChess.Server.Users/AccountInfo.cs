namespace MiniChess.Server.Users;

/// <summary>
/// 계정의 정보. Id 는 DB 안의 키라 서버 안에서만 쓰고, 클라이언트에는 PlayerId 와 닉네임만 보낸다.
/// 셋 다 비밀이 아니라 로그에 남겨도 된다.
/// </summary>
public sealed record AccountInfo(long Id, string PlayerId, string Nickname)
{
    public override string ToString() => $"{Nickname}#{PlayerId}";
}

/// <summary>
/// 로그인으로 받은 접속 토큰과 가장 길게 쓸 수 있는 남은 시간(UsersOptions.AccessTokenMaxLifetime). 그 전이라도 쓰지 않으면 만료된다.
/// ToString 은 토큰을 숨긴다.
/// </summary>
public sealed record AccessGrant(AccountInfo Account, string AccessToken, TimeSpan ExpiresIn)
{
    public override string ToString() => $"{Account} (access token for {ExpiresIn})";
}

/// <summary>접속 토큰을 확인한 결과의 종류(IAccounts.CheckAccessTokenAsync).</summary>
public enum AccessTokenStatus
{
    /// <summary>쓸 수 있다. AccessTokenCheck.Account 가 그 계정이다.</summary>
    Valid,

    /// <summary>없거나 맞지 않거나 만료됐다. 다시 로그인하면 된다(LoginRequired).</summary>
    Invalid,

    /// <summary>같은 계정이 다른 곳에서 로그인해 무효가 됐다(LoggedInElsewhere). 저절로 다시 로그인하지 않는다.</summary>
    LoggedInElsewhere,
}

/// <summary>접속 토큰을 확인한 결과. Valid 일 때만 Account 가 있다.</summary>
public sealed record AccessTokenCheck(AccessTokenStatus Status, AccountInfo? Account)
{
    public static readonly AccessTokenCheck Invalid = new(AccessTokenStatus.Invalid, null);

    public static readonly AccessTokenCheck LoggedInElsewhere = new(AccessTokenStatus.LoggedInElsewhere, null);

    public static AccessTokenCheck Valid(AccountInfo account) => new(AccessTokenStatus.Valid, account);
}

/// <summary>새 게스트 계정의 로그인 결과와 게스트 키. 키는 이때 한 번만 알 수 있다(서버는 해시만 둔다). ToString 은 키와 토큰을 숨긴다.</summary>
public sealed record GuestSignUp(AccessGrant Login, string GuestKey)
{
    public AccountInfo Account => Login.Account;

    public override string ToString() => $"{Account} (guest key, access token)";
}
