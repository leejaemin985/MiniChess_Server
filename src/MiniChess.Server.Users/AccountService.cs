using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MiniChess.Protocol;
using MiniChess.Protocol.Accounts;
using MySqlConnector;

namespace MiniChess.Server.Users;

/// <summary>
/// 계정과 로그인(IAccounts 의 DB 구현). 로그인 수단(AuthIdentity)마다 계정을 만들고 로그인하는 메서드가 있고, 로그인하면 접속 토큰을 준다.
/// 그 뒤 서버는 접속 토큰으로 계정을 찾는다(CheckAccessTokenAsync).
///   - 접속 토큰은 UsersOptions.AccessTokenIdleTimeout 동안 쓰지 않으면 만료된다. 쓰는 동안은 확인할 때 만료를 미루고,
///     로그인한 때부터 UsersOptions.AccessTokenMaxLifetime 이 지나면 미루지 않는다. 만료된 줄은 서버가 주기적으로 지운다(DeleteExpiredAccessTokensAsync).
///   - 한 계정은 한 곳에서만 로그인한다: 로그인하면 그 계정의 앞 토큰에 무효 표시(RevokedAt)를 한다(IssueTokenAsync).
///     같은 계정의 로그인이 동시에 와도 계정 줄을 잠가 차례로 처리하므로 쓸 수 있는 토큰은 언제나 마지막 하나다.
///   - 아이디/비밀번호: CreateWithPasswordAsync 로 계정을 만들면 바로 로그인된다(첫 닉네임은 아이디). 그 뒤에는 LogInWithPasswordAsync.
///     비밀번호는 PasswordHasher 의 해시로만 저장한다(PasswordCredential). 방식이 바뀌었으면 로그인에 성공할 때 다시 해시한다.
///   - 게스트: CreateGuestAsync 로 계정을 만들면 게스트 키와 접속 토큰을 받는다. 클라이언트가 키를 간직한다(잃으면 계정에 다시 들어갈 수 없다).
///     그 뒤에는 LogInGuestAsync 에 게스트 키를 내면 새 접속 토큰을 준다.
/// 게스트 키와 접속 토큰은 해시로만 저장하고(Secrets), 비밀번호, 게스트 키, 접속 토큰은 로그에 남기지 않는다.
/// 닉네임, 아이디, 비밀번호는 Protocol 의 규칙을 따른다. 부르는 쪽이 먼저 검사하고(규칙에 맞지 않으면 ArgumentException). 닉네임은 다른 계정과 겹쳐도 된다.
/// 로그인 수단은 계정과 따로 두므로, 다른 수단(소셜)은 같은 계정에 수단을 더하는 메서드로 붙인다.
/// 호출마다 DB 컨텍스트를 새로 만들므로 여러 스레드에서 동시에 불러도 된다.
/// </summary>
public sealed class AccountService : IAccounts
{
    /// <summary>게스트 로그인 수단의 AuthIdentity.Provider.</summary>
    internal const string GuestProvider = "guest";

    /// <summary>아이디/비밀번호 로그인 수단의 AuthIdentity.Provider. Subject 는 아이디다.</summary>
    internal const string PasswordProvider = "password";

    /// <summary>무작위 PlayerId 가 이미 있는 값과 겹쳤을 때 다시 해 보는 횟수.</summary>
    private const int MaxIdAttempts = 3;

    private readonly IDbContextFactory<UsersDbContext> _db;
    private readonly UsersOptions _options;
    private readonly TimeProvider _time;
    private readonly PasswordHasher _passwords;

    /// <exception cref="ArgumentException">접속 토큰 시간 설정이 맞지 않는다(0 이하, 최대 수명이 유휴 만료보다 짧음).</exception>
    public AccountService(IDbContextFactory<UsersDbContext> db, UsersOptions options, TimeProvider time, PasswordHasher passwords)
    {
        if (options.AccessTokenIdleTimeout <= TimeSpan.Zero)
            throw new ArgumentException("UsersOptions.AccessTokenIdleTimeout 은 0 보다 길어야 한다", nameof(options));
        if (options.AccessTokenMaxLifetime < options.AccessTokenIdleTimeout)
            throw new ArgumentException("UsersOptions.AccessTokenMaxLifetime 은 AccessTokenIdleTimeout 보다 짧으면 안 된다", nameof(options));

        _db = db;
        _options = options;
        _time = time;
        _passwords = passwords;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// 아이디/비밀번호 계정을 만들고 로그인까지 한다(계정, 아이디, 비밀번호 해시, 첫 접속 토큰을 한 번에 저장한다). 첫 닉네임은 아이디다.
    /// 다른 계정이 쓰는 아이디면 null. 동시에 같은 아이디로 만들면 하나만 된다(아이디는 auth_identities 의 유일 색인이 막는다).
    /// </summary>
    public async Task<AccessGrant?> CreateWithPasswordAsync(string loginId, string password, CancellationToken cancellation = default)
    {
        if (!LoginIds.IsValid(loginId) || LoginIds.Normalize(loginId) != loginId)
            throw new ArgumentException($"아이디가 규칙(LoginIds)에 맞지 않는다: {loginId?.Length ?? 0}자", nameof(loginId));
        if (!Passwords.IsValid(password))
            throw new ArgumentException("비밀번호가 규칙(Passwords)에 맞지 않는다", nameof(password));

        if (await IsLoginIdTakenAsync(loginId, cancellation))
            return null;

        // 해시는 일부러 느리므로(PasswordHasher) 다시 해 볼 때마다 새로 만들지 않는다. 다시 해 보는 것은 PlayerId 가 겹쳤을 때뿐이다.
        PasswordCredential hash = _passwords.Hash(password, Now);
        for (int attempt = 1; ; attempt++)
        {
            DateTime now = Now;
            string accessToken = Secrets.New();
            var account = new Account { PlayerId = NewPlayerId(), Nickname = loginId, CreatedAt = now, LastLoginAt = now };
            var credential = new PasswordCredential();
            credential.CopyHashFrom(hash);
            account.Identities.Add(new AuthIdentity { Provider = PasswordProvider, Subject = loginId, CreatedAt = now, Password = credential });

            await using UsersDbContext db = await _db.CreateDbContextAsync(cancellation);
            db.Accounts.Add(account);
            db.AccessTokens.Add(NewToken(accessToken, account, now));
            try
            {
                await db.SaveChangesAsync(cancellation);
                return new AccessGrant(Info(account), accessToken, _options.AccessTokenMaxLifetime);
            }
            catch (DbUpdateException e) when (attempt < MaxIdAttempts && IsDuplicateKey(e))
            {
                // 그사이 다른 요청이 같은 아이디로 만들었거나, 무작위 PlayerId 가 다른 계정과 겹쳤다. 아이디면 끝내고 아니면 새 PlayerId 로 다시 한다.
                if (await IsLoginIdTakenAsync(loginId, cancellation))
                    return null;
            }
        }
    }

    /// <summary>
    /// 아이디/비밀번호로 로그인해 새 접속 토큰을 준다. 없는 아이디거나 비밀번호가 틀리면 null이고, 둘의 걸리는 시간이 같다(PasswordHasher.VerifyNothing).
    /// 저장한 해시의 방식이 지금과 다르면 이때 지금 방식으로 다시 저장한다. 이 계정의 앞 토큰은 무효가 된다(IssueTokenAsync).
    /// </summary>
    public async Task<AccessGrant?> LogInWithPasswordAsync(string? loginId, string? password, CancellationToken cancellation = default)
    {
        if (password == null)
            return null;

        await using UsersDbContext db = await _db.CreateDbContextAsync(cancellation);
        AuthIdentity? identity = LoginIds.IsValid(loginId)
            ? await db.AuthIdentities
                .Include(i => i.Account)
                .Include(i => i.Password)
                .SingleOrDefaultAsync(i => i.Provider == PasswordProvider && i.Subject == loginId, cancellation)
            : null;
        if (identity?.Password == null)
        {
            _passwords.VerifyNothing(password);
            return null;
        }

        if (!_passwords.Verify(password, identity.Password))
            return null;

        if (_passwords.NeedsRehash(identity.Password))
            identity.Password.CopyHashFrom(_passwords.Hash(password, Now));

        return await IssueTokenAsync(db, identity.Account, cancellation);
    }

    /// <summary>게스트 계정을 만들고 로그인까지 한다(계정, 게스트 키, 첫 접속 토큰을 한 번에 저장한다). nickname 은 Nicknames.Normalize 한 값이어야 한다.</summary>
    public async Task<GuestSignUp> CreateGuestAsync(string nickname, CancellationToken cancellation = default)
    {
        RequireValidNickname(nickname);
        for (int attempt = 1; ; attempt++)
        {
            DateTime now = Now;
            string guestKey = Secrets.New();
            string accessToken = Secrets.New();
            var account = new Account { PlayerId = NewPlayerId(), Nickname = nickname, CreatedAt = now, LastLoginAt = now };
            account.Identities.Add(new AuthIdentity { Provider = GuestProvider, Subject = Secrets.Hash(guestKey), CreatedAt = now });

            await using UsersDbContext db = await _db.CreateDbContextAsync(cancellation);
            db.Accounts.Add(account);
            db.AccessTokens.Add(NewToken(accessToken, account, now));
            try
            {
                await db.SaveChangesAsync(cancellation);
                return new GuestSignUp(new AccessGrant(Info(account), accessToken, _options.AccessTokenMaxLifetime), guestKey);
            }
            catch (DbUpdateException e) when (attempt < MaxIdAttempts && IsDuplicateKey(e))
            {
                // 무작위 PlayerId 가 다른 계정과 겹쳤다. 새 값으로 다시 한다.
            }
        }
    }

    /// <summary>게스트 키로 로그인해 새 접속 토큰을 준다. 키가 맞지 않으면 null. 이 계정의 앞 토큰은 무효가 된다(IssueTokenAsync).</summary>
    public async Task<AccessGrant?> LogInGuestAsync(string? guestKey, CancellationToken cancellation = default)
    {
        if (!Secrets.IsWellFormed(guestKey))
            return null;

        string subject = Secrets.Hash(guestKey!);
        await using UsersDbContext db = await _db.CreateDbContextAsync(cancellation);
        Account? account = await db.AuthIdentities
            .Where(i => i.Provider == GuestProvider && i.Subject == subject)
            .Select(i => i.Account)
            .SingleOrDefaultAsync(cancellation);
        if (account == null)
            return null;

        return await IssueTokenAsync(db, account, cancellation);
    }

    /// <summary>
    /// 접속 토큰을 확인한다. 만료된 토큰은 무효 표시가 있어도 Invalid 다(다시 로그인하면 되므로).
    /// 쓸 수 있는 토큰이면 만료를 지금부터 AccessTokenIdleTimeout 뒤로 미룬다(로그인한 때부터 AccessTokenMaxLifetime 은 넘기지 않는다).
    /// DB 에 쓰는 일을 줄이려고 남은 시간이 AccessTokenIdleTimeout 의 절반 아래로 줄었을 때만 미룬다.
    /// </summary>
    public async Task<AccessTokenCheck> CheckAccessTokenAsync(string? accessToken, CancellationToken cancellation = default)
    {
        if (!Secrets.IsWellFormed(accessToken))
            return AccessTokenCheck.Invalid;

        string hash = Secrets.Hash(accessToken!);
        DateTime now = Now;
        await using UsersDbContext db = await _db.CreateDbContextAsync(cancellation);
        var token = await db.AccessTokens
            .Where(t => t.TokenHash == hash && t.ExpiresAt > now)
            .Select(t => new { t.CreatedAt, t.ExpiresAt, t.RevokedAt, Account = new AccountInfo(t.Account.Id, t.Account.PlayerId, t.Account.Nickname) })
            .SingleOrDefaultAsync(cancellation);
        if (token == null)
            return AccessTokenCheck.Invalid;
        if (token.RevokedAt != null)
            return AccessTokenCheck.LoggedInElsewhere;

        DateTime extended = Min(now + _options.AccessTokenIdleTimeout, token.CreatedAt + _options.AccessTokenMaxLifetime);
        if (token.ExpiresAt - now < _options.AccessTokenIdleTimeout / 2 && extended > token.ExpiresAt)
        {
            // 그사이 다른 곳의 로그인으로 무효가 된 토큰은 미루지 않고, 동시에 온 확인이 만료를 앞당기지 않게 더 뒤로만 옮긴다.
            await db.AccessTokens
                .Where(t => t.TokenHash == hash && t.RevokedAt == null && t.ExpiresAt < extended)
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.ExpiresAt, extended), cancellation);
        }

        return AccessTokenCheck.Valid(token.Account);
    }

    /// <summary>
    /// 만료된 접속 토큰을 모두 지우고 지운 줄 수를 준다(무효 표시가 있는 줄 포함). 만료 전의 무효 토큰은 "다른 곳에서 로그인"을 알리려고 남긴다.
    /// 서버가 주기적으로 부른다(UsersOptions.AccessTokenCleanupInterval). 만료 시각의 색인으로 찾는다.
    /// </summary>
    public async Task<int> DeleteExpiredAccessTokensAsync(CancellationToken cancellation = default)
    {
        DateTime now = Now;
        await using UsersDbContext db = await _db.CreateDbContextAsync(cancellation);
        return await db.AccessTokens.Where(t => t.ExpiresAt <= now).ExecuteDeleteAsync(cancellation);
    }

    /// <summary>닉네임을 바꾼다. nickname 은 Nicknames.Normalize 한 값이어야 한다. 계정이 없으면 null.</summary>
    public async Task<AccountInfo?> ChangeNicknameAsync(long accountId, string nickname, CancellationToken cancellation = default)
    {
        RequireValidNickname(nickname);
        await using UsersDbContext db = await _db.CreateDbContextAsync(cancellation);
        Account? account = await db.Accounts.SingleOrDefaultAsync(a => a.Id == accountId, cancellation);
        if (account == null)
            return null;

        account.Nickname = nickname;
        await db.SaveChangesAsync(cancellation);
        return Info(account);
    }

    private static AccountInfo Info(Account account) => new(account.Id, account.PlayerId, account.Nickname);

    private async Task<bool> IsLoginIdTakenAsync(string loginId, CancellationToken cancellation)
    {
        await using UsersDbContext db = await _db.CreateDbContextAsync(cancellation);
        return await db.AuthIdentities.AnyAsync(i => i.Provider == PasswordProvider && i.Subject == loginId, cancellation);
    }

    /// <summary>
    /// 로그인한 account 에 새 접속 토큰을 주고 그 계정의 앞 토큰을 모두 무효로 한다(한 계정은 한 곳에서만).
    /// 같은 계정의 로그인이 동시에 오면 계정 줄을 잠가(FOR UPDATE) 차례로 처리하므로, 뒤에 끝난 로그인의 토큰만 남는다.
    /// 만료된 토큰은 건드리지 않는다(DeleteExpiredAccessTokensAsync 가 지운다). db 에 기다리던 변경(다시 한 비밀번호 해시)도 같이 저장한다.
    /// </summary>
    private async Task<AccessGrant> IssueTokenAsync(UsersDbContext db, Account account, CancellationToken cancellation)
    {
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellation);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM accounts WHERE id = {account.Id} FOR UPDATE", cancellation);

        DateTime now = Now;
        await db.AccessTokens.Where(t => t.AccountId == account.Id && t.RevokedAt == null && t.ExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.RevokedAt, (DateTime?)now), cancellation);

        string accessToken = Secrets.New();
        db.AccessTokens.Add(NewToken(accessToken, account, now));
        account.LastLoginAt = now;
        await db.SaveChangesAsync(cancellation);
        await transaction.CommitAsync(cancellation);
        return new AccessGrant(Info(account), accessToken, _options.AccessTokenMaxLifetime);
    }

    /// <summary>account 에 줄 새 접속 토큰 한 줄(값은 해시로만 둔다). 쓰지 않으면 지금부터 UsersOptions.AccessTokenIdleTimeout 뒤에 만료된다.</summary>
    private AccessToken NewToken(string accessToken, Account account, DateTime now) =>
        new() { TokenHash = Secrets.Hash(accessToken), Account = account, CreatedAt = now, ExpiresAt = now + _options.AccessTokenIdleTimeout };

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private static void RequireValidNickname(string nickname)
    {
        if (!Nicknames.IsValid(nickname) || Nicknames.Normalize(nickname) != nickname)
            throw new ArgumentException($"닉네임이 규칙(Nicknames)에 맞지 않는다: {nickname?.Length ?? 0}자", nameof(nickname));
    }

    /// <summary>새 PlayerId. 글자 수(32)가 256 의 약수라 나머지로 골라도 치우치지 않는다.</summary>
    private static string NewPlayerId()
    {
        return new string(RandomNumberGenerator.GetBytes(PlayerIds.Length).Select(b => RoomIds.Alphabet[b % RoomIds.Alphabet.Length]).ToArray());
    }

    internal static bool IsDuplicateKey(DbUpdateException e) =>
        e.InnerException is MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyEntry };
}
