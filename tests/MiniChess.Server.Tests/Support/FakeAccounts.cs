using System.Collections.Concurrent;
using MiniChess.Protocol;
using MiniChess.Protocol.Accounts;
using MiniChess.Server.Users;

namespace MiniChess.Server.Tests.Support;

/// <summary>
/// 메모리 계정 목록(IAccounts). 서버 테스트가 MySQL 없이 돈다. 테스트 서버(ServerFactory)는 모두 Shared 하나를 쓴다(테스트끼리는 각자 만든 계정만 본다).
/// 실제 규칙(해시 저장, 만료, DB)은 MiniChess.Server.Users.Tests 가 본다. 여기서는 토큰이 맞는지, 아이디와 비밀번호가 맞는지, 계정의 닉네임과 PlayerId,
/// 한 계정 한 곳(새 토큰을 주면 그 계정의 앞 토큰이 LoggedInElsewhere)만 흉내 낸다.
/// </summary>
internal sealed class FakeAccounts : IAccounts
{
    public static FakeAccounts Shared { get; } = new();

    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);

    private readonly ConcurrentDictionary<long, AccountInfo> _accounts = new();
    private readonly ConcurrentDictionary<string, (long Id, bool Revoked)> _tokens = new();
    private readonly ConcurrentDictionary<string, long> _guestKeys = new();
    private readonly ConcurrentDictionary<string, (string Password, long Id)> _logins = new();
    private long _lastId;
    private int _cleanups;

    /// <summary>새 계정을 만들고 그 계정의 새 접속 토큰을 준다(로비 참가에 쓴다).</summary>
    public string NewToken(string nickname = "홍길동") => Issue(Create(nickname));

    /// <summary>PlayerId 의 계정으로 다시 로그인한 새 접속 토큰(방 복귀처럼 같은 계정으로 다시 참가할 때). 그 계정의 앞 토큰은 무효가 된다.</summary>
    public string TokenOf(string playerId) => Issue(_accounts.Values.Single(account => account.PlayerId == playerId));

    /// <summary>토큰을 만료시킨다(다음 확인부터 Invalid).</summary>
    public void Expire(string accessToken) => _tokens.TryRemove(accessToken, out _);

    public Task<AccessGrant?> CreateWithPasswordAsync(string loginId, string password, CancellationToken cancellation = default)
    {
        if (!LoginIds.IsValid(loginId) || LoginIds.Normalize(loginId) != loginId || !Passwords.IsValid(password))
            throw new ArgumentException("아이디나 비밀번호가 규칙에 맞지 않는다", nameof(loginId));

        lock (_logins)
        {
            if (_logins.ContainsKey(loginId))
                return Task.FromResult<AccessGrant?>(null);

            AccountInfo account = Create(loginId);
            _logins[loginId] = (password, account.Id);
            return Task.FromResult<AccessGrant?>(new AccessGrant(account, Issue(account), Lifetime));
        }
    }

    public Task<AccessGrant?> LogInWithPasswordAsync(string? loginId, string? password, CancellationToken cancellation = default)
    {
        AccessGrant? grant = loginId != null && _logins.TryGetValue(loginId, out (string Password, long Id) login) && login.Password == password
            ? new AccessGrant(_accounts[login.Id], Issue(_accounts[login.Id]), Lifetime)
            : null;
        return Task.FromResult(grant);
    }

    public Task<GuestSignUp> CreateGuestAsync(string nickname, CancellationToken cancellation = default)
    {
        if (!Nicknames.IsValid(nickname) || Nicknames.Normalize(nickname) != nickname)
            throw new ArgumentException("닉네임이 규칙에 맞지 않는다", nameof(nickname));

        AccountInfo account = Create(nickname);
        string guestKey = "guest-" + Guid.NewGuid().ToString("N");
        _guestKeys[guestKey] = account.Id;
        return Task.FromResult(new GuestSignUp(new AccessGrant(account, Issue(account), Lifetime), guestKey));
    }

    public Task<AccessGrant?> LogInGuestAsync(string? guestKey, CancellationToken cancellation = default)
    {
        AccessGrant? grant = guestKey != null && _guestKeys.TryGetValue(guestKey, out long id)
            ? new AccessGrant(_accounts[id], Issue(_accounts[id]), Lifetime)
            : null;
        return Task.FromResult(grant);
    }

    public Task<AccessTokenCheck> CheckAccessTokenAsync(string? accessToken, CancellationToken cancellation = default)
    {
        AccessTokenCheck check = accessToken == null || !_tokens.TryGetValue(accessToken, out (long Id, bool Revoked) token) ? AccessTokenCheck.Invalid
            : token.Revoked ? AccessTokenCheck.LoggedInElsewhere
            : AccessTokenCheck.Valid(_accounts[token.Id]);
        return Task.FromResult(check);
    }

    /// <summary>DeleteExpiredAccessTokensAsync 를 부른 횟수(실패한 것 포함).</summary>
    public int Cleanups => Volatile.Read(ref _cleanups);

    /// <summary>있으면 DeleteExpiredAccessTokensAsync 가 이 예외를 던진다(DB 끊김 흉내).</summary>
    public Exception? CleanupError { get; set; }

    /// <summary>만료는 흉내 내지 않으므로 지우는 것이 없다(만료된 토큰은 Expire 로 바로 없앤다). 부른 횟수만 센다.</summary>
    public Task<int> DeleteExpiredAccessTokensAsync(CancellationToken cancellation = default)
    {
        Interlocked.Increment(ref _cleanups);
        return CleanupError != null ? Task.FromException<int>(CleanupError) : Task.FromResult(0);
    }

    public Task<AccountInfo?> ChangeNicknameAsync(long accountId, string nickname, CancellationToken cancellation = default)
    {
        if (!Nicknames.IsValid(nickname) || Nicknames.Normalize(nickname) != nickname)
            throw new ArgumentException("닉네임이 규칙에 맞지 않는다", nameof(nickname));
        if (!_accounts.TryGetValue(accountId, out AccountInfo? account))
            return Task.FromResult<AccountInfo?>(null);

        AccountInfo changed = account with { Nickname = nickname };
        _accounts[accountId] = changed;
        return Task.FromResult<AccountInfo?>(changed);
    }

    /// <summary>새 계정. PlayerId 는 Id 로 만든 PlayerIds 형식의 값이다.</summary>
    private AccountInfo Create(string nickname)
    {
        long id = Interlocked.Increment(ref _lastId);
        string playerId = new(Enumerable.Range(0, PlayerIds.Length).Select(i => RoomIds.Alphabet[(int)(id >> (5 * i)) & 31]).ToArray());
        var account = new AccountInfo(id, playerId, nickname);
        _accounts[id] = account;
        return account;
    }

    /// <summary>account 의 새 접속 토큰. 그 계정의 앞 토큰은 무효가 된다(한 계정 한 곳).</summary>
    private string Issue(AccountInfo account)
    {
        string token = "access-" + Guid.NewGuid().ToString("N");
        lock (_tokens)
        {
            foreach (KeyValuePair<string, (long Id, bool Revoked)> other in _tokens.Where(pair => pair.Value.Id == account.Id && !pair.Value.Revoked).ToList())
                _tokens[other.Key] = (account.Id, true);
            _tokens[token] = (account.Id, false);
        }

        return token;
    }
}
