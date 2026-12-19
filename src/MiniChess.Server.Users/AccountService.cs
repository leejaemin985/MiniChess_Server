using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using MiniChess.Protocol;
using MySqlConnector;

namespace MiniChess.Server.Users;

/// <summary>
/// 계정과 로그인(IAccounts 의 DB 구현). 게스트 계정은 이렇게 쓴다:
///   - 처음: CreateGuestAsync 로 계정을 만들면 게스트 키와 접속 토큰을 받는다. 클라이언트가 키를 간직한다(잃으면 계정에 다시 들어갈 수 없다).
///   - 로그인: LogInGuestAsync 에 게스트 키를 내면 새 접속 토큰을 준다(UsersOptions.AccessTokenLifetime 동안 쓴다).
///   - 그 뒤: 서버는 접속 토큰으로 계정을 찾는다(FindByAccessTokenAsync).
/// 게스트 키와 접속 토큰은 해시로만 저장하고(Secrets), 값은 로그에 남기지 않는다.
/// 닉네임은 Nicknames 규칙을 따른다. 부르는 쪽이 먼저 검사하고(규칙에 맞지 않으면 ArgumentException), 다른 계정과 겹쳐도 된다.
/// 로그인 수단(AuthIdentity)은 계정과 따로 두므로, 다른 수단(아이디/비밀번호, 소셜)은 같은 계정에 수단을 더하는 메서드로 붙인다.
/// 호출마다 DB 컨텍스트를 새로 만들므로 여러 스레드에서 동시에 불러도 된다.
/// </summary>
public sealed class AccountService : IAccounts
{
    /// <summary>게스트 로그인 수단의 AuthIdentity.Provider.</summary>
    internal const string GuestProvider = "guest";

    /// <summary>무작위 PlayerId 가 이미 있는 값과 겹쳤을 때 다시 해 보는 횟수.</summary>
    private const int MaxIdAttempts = 3;

    private readonly IDbContextFactory<UsersDbContext> _db;
    private readonly UsersOptions _options;
    private readonly TimeProvider _time;

    public AccountService(IDbContextFactory<UsersDbContext> db, UsersOptions options, TimeProvider time)
    {
        _db = db;
        _options = options;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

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
                return new GuestSignUp(new AccessGrant(Info(account), accessToken, _options.AccessTokenLifetime), guestKey);
            }
            catch (DbUpdateException e) when (attempt < MaxIdAttempts && IsDuplicateKey(e))
            {
                // 무작위 PlayerId 가 다른 계정과 겹쳤다. 새 값으로 다시 한다.
            }
        }
    }

    /// <summary>
    /// 게스트 키로 로그인해 새 접속 토큰을 준다. 키가 맞지 않으면 null.
    /// 이 계정의 만료된 토큰은 이때 지운다(토큰 표가 끝없이 늘지 않게).
    /// </summary>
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

        DateTime now = Now;
        await db.AccessTokens.Where(t => t.AccountId == account.Id && t.ExpiresAt <= now).ExecuteDeleteAsync(cancellation);

        string accessToken = Secrets.New();
        db.AccessTokens.Add(NewToken(accessToken, account, now));
        account.LastLoginAt = now;
        await db.SaveChangesAsync(cancellation);
        return new AccessGrant(Info(account), accessToken, _options.AccessTokenLifetime);
    }

    /// <summary>접속 토큰의 계정. 토큰이 없거나 맞지 않거나 만료됐으면 null.</summary>
    public async Task<AccountInfo?> FindByAccessTokenAsync(string? accessToken, CancellationToken cancellation = default)
    {
        if (!Secrets.IsWellFormed(accessToken))
            return null;

        string hash = Secrets.Hash(accessToken!);
        DateTime now = Now;
        await using UsersDbContext db = await _db.CreateDbContextAsync(cancellation);
        return await db.AccessTokens
            .Where(t => t.TokenHash == hash && t.ExpiresAt > now)
            .Select(t => new AccountInfo(t.Account.Id, t.Account.PlayerId, t.Account.Nickname))
            .SingleOrDefaultAsync(cancellation);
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

    /// <summary>account 에 줄 새 접속 토큰 한 줄(값은 해시로만 둔다). 지금부터 UsersOptions.AccessTokenLifetime 동안 쓴다.</summary>
    private AccessToken NewToken(string accessToken, Account account, DateTime now) =>
        new() { TokenHash = Secrets.Hash(accessToken), Account = account, CreatedAt = now, ExpiresAt = now + _options.AccessTokenLifetime };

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
