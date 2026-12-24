using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MiniChess.Protocol;
using MiniChess.Server.Users.Tests.Support;

namespace MiniChess.Server.Users.Tests;

[Collection(DatabaseCollection.Name)]
public class AccountServiceTests
{
    private readonly TestDatabase _database;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly UsersOptions _options = new();
    private readonly AccountService _accounts;

    public AccountServiceTests(TestDatabase database)
    {
        _database = database;
        _accounts = new AccountService(database.Factory, _options, _time, TestPasswords.Hasher());
    }

    // 아이디/비밀번호 계정을 만들면 로그인까지 된다(첫 닉네임은 아이디). 비밀번호는 저장하지 않고 해시, 솔트, 방식만 둔다.
    [Fact]
    public async Task CreateWithPassword_SavesTheAccount_AndLogsIn_KeepingOnlyTheHash()
    {
        AccessGrant? grant = await _accounts.CreateWithPasswordAsync("create01", "secret pass");

        Assert.NotNull(grant);
        Assert.Equal("create01", grant.Account.Nickname);
        Assert.Equal(grant.Account, await AccountOfAsync(grant.AccessToken));
        Assert.DoesNotContain(grant.AccessToken, grant.ToString());

        await using UsersDbContext db = _database.Factory.CreateDbContext();
        AuthIdentity identity = await db.AuthIdentities.Include(i => i.Password).SingleAsync(i => i.AccountId == grant.Account.Id);
        Assert.Equal((AccountService.PasswordProvider, "create01"), (identity.Provider, identity.Subject));
        PasswordCredential saved = identity.Password!;
        Assert.Equal((PasswordHasher.Algorithm, TestPasswords.Iterations, 1), (saved.Algorithm, saved.Iterations, saved.PepperId));
        Assert.Equal((PasswordHasher.SaltBytes, PasswordHasher.HashBytes), (saved.Salt.Length, saved.Hash.Length));
        Assert.Equal(_time.GetUtcNow().UtcDateTime, saved.UpdatedAt);
    }

    [Fact]
    public async Task CreateWithPassword_TakenLoginId_ReturnsNull()
    {
        await _accounts.CreateWithPasswordAsync("taken02", "password1");

        Assert.Null(await _accounts.CreateWithPasswordAsync("taken02", "password2"));
    }

    // 같은 아이디로 동시에 만들면 하나만 되고 나머지는 null 이다(유일 색인이 막은 것을 아이디가 쓰인 것으로 알아본다).
    [Fact]
    public async Task CreateWithPassword_SameLoginIdAtOnce_MakesOnlyOneAccount()
    {
        AccessGrant?[] grants = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _accounts.CreateWithPasswordAsync("race01", "password1")));

        Assert.Single(grants, grant => grant != null);
        await using UsersDbContext db = _database.Factory.CreateDbContext();
        Assert.Equal(1, await db.AuthIdentities.CountAsync(i => i.Provider == AccountService.PasswordProvider && i.Subject == "race01"));
    }

    [Theory]
    [InlineData("abc", "password1")]
    [InlineData("Upper01", "password1")]
    [InlineData(" space01", "password1")]
    [InlineData("rule01", "short")]
    public async Task CreateWithPassword_BreakingTheRule_Throws(string loginId, string password)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _accounts.CreateWithPasswordAsync(loginId, password));
    }

    // 맞는 아이디와 비밀번호로 로그인하면 같은 계정의 새 토큰이 온다. 틀린 비밀번호, 없는 아이디, 빈 값은 null 이다.
    [Fact]
    public async Task LogInWithPassword_OnlyTheRightPasswordLogsIn()
    {
        AccessGrant created = (await _accounts.CreateWithPasswordAsync("login01", "right pass"))!;
        _time.Advance(TimeSpan.FromHours(1));

        AccessGrant? grant = await _accounts.LogInWithPasswordAsync("login01", "right pass");

        Assert.NotNull(grant);
        Assert.Equal(created.Account, grant.Account);
        Assert.NotEqual(created.AccessToken, grant.AccessToken);
        Assert.Equal(created.Account, await AccountOfAsync(grant.AccessToken));
        Assert.Null(await _accounts.LogInWithPasswordAsync("login01", "wrong pass"));
        Assert.Null(await _accounts.LogInWithPasswordAsync("login01", "Right pass"));
        Assert.Null(await _accounts.LogInWithPasswordAsync("nobody02", "right pass"));
        Assert.Null(await _accounts.LogInWithPasswordAsync("LOGIN01", "right pass"));
        Assert.Null(await _accounts.LogInWithPasswordAsync(null, "right pass"));
        Assert.Null(await _accounts.LogInWithPasswordAsync("login01", null));

        await using UsersDbContext db = _database.Factory.CreateDbContext();
        Assert.Equal(_time.GetUtcNow().UtcDateTime, (await db.Accounts.SingleAsync(a => a.Id == created.Account.Id)).LastLoginAt);
    }

    // 페퍼가 다른 서버는 같은 비밀번호여도 로그인시키지 않는다(DB 만으로는 비밀번호를 확인할 수 없다).
    [Fact]
    public async Task LogInWithPassword_NeedsTheSamePepper()
    {
        await _accounts.CreateWithPasswordAsync("pepper01", "password1");
        var otherPepper = new AccountService(_database.Factory, _options, _time, TestPasswords.Hasher(new Dictionary<int, byte[]> { [1] = TestPasswords.Key(9) }));

        Assert.Null(await otherPepper.LogInWithPasswordAsync("pepper01", "password1"));
    }

    // 페퍼를 새 번호로 바꾸거나 반복 횟수를 바꾸면, 옛 방식으로 저장한 비밀번호도 로그인되고 그때 지금 방식으로 다시 저장한다.
    [Fact]
    public async Task LogInWithPassword_RehashesWithTheCurrentPepperAndIterations()
    {
        AccessGrant created = (await _accounts.CreateWithPasswordAsync("rotate01", "password1"))!;
        byte[] oldHash = await StoredHashAsync(created.Account.Id);
        var rotated = new AccountService(_database.Factory, _options, _time,
            TestPasswords.Hasher(new Dictionary<int, byte[]> { [1] = TestPasswords.Key(1), [2] = TestPasswords.Key(2) }, TestPasswords.Iterations + 1));
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.NotNull(await rotated.LogInWithPasswordAsync("rotate01", "password1"));

        await using UsersDbContext db = _database.Factory.CreateDbContext();
        PasswordCredential saved = await db.PasswordCredentials.SingleAsync(p => p.Identity.AccountId == created.Account.Id);
        Assert.Equal((2, TestPasswords.Iterations + 1, _time.GetUtcNow().UtcDateTime), (saved.PepperId, saved.Iterations, saved.UpdatedAt));
        Assert.NotEqual(oldHash, saved.Hash);
        Assert.NotNull(await rotated.LogInWithPasswordAsync("rotate01", "password1"));
        // 새 페퍼를 설정에서 다시 빼면 그 페퍼로 저장한 계정은 로그인하지 못한다(설정 실수라 예외로 드러낸다).
        await Assert.ThrowsAsync<InvalidOperationException>(() => _accounts.LogInWithPasswordAsync("rotate01", "password1"));
    }

    private async Task<byte[]> StoredHashAsync(long accountId)
    {
        await using UsersDbContext db = _database.Factory.CreateDbContext();
        return (await db.PasswordCredentials.SingleAsync(p => p.Identity.AccountId == accountId)).Hash;
    }

    /// <summary>접속 토큰이 쓸 수 있으면 그 계정, 아니면 null.</summary>
    private async Task<AccountInfo?> AccountOfAsync(string? accessToken) => (await _accounts.CheckAccessTokenAsync(accessToken)).Account;

    // 계정을 만들면 로그인까지 된다: 받은 접속 토큰으로 바로 계정을 찾는다. 게스트 키와 토큰은 해시로만 저장한다.
    [Fact]
    public async Task CreateGuest_SavesTheAccount_AndLogsIn_KeepingSecretsOnlyAsHashes()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("미니체스");

        Assert.Equal("미니체스", signUp.Account.Nickname);
        Assert.Equal(PlayerIds.Length, signUp.Account.PlayerId.Length);
        Assert.All(signUp.Account.PlayerId, c => Assert.Contains(c, RoomIds.Alphabet));
        Assert.True(Secrets.IsWellFormed(signUp.GuestKey));
        Assert.True(Secrets.IsWellFormed(signUp.Login.AccessToken));
        Assert.Equal(_options.AccessTokenMaxLifetime, signUp.Login.ExpiresIn);
        Assert.Equal(signUp.Account, await AccountOfAsync(signUp.Login.AccessToken));
        Assert.DoesNotContain(signUp.GuestKey, signUp.ToString());
        Assert.DoesNotContain(signUp.Login.AccessToken, signUp.ToString());

        await using UsersDbContext db = _database.Factory.CreateDbContext();
        Account saved = await db.Accounts.Include(a => a.Identities).SingleAsync(a => a.Id == signUp.Account.Id);
        Assert.Equal("미니체스", saved.Nickname);
        Assert.Equal(signUp.Account.PlayerId, saved.PlayerId);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, saved.LastLoginAt);
        AuthIdentity identity = Assert.Single(saved.Identities);
        Assert.Equal(AccountService.GuestProvider, identity.Provider);
        Assert.Equal(Secrets.Hash(signUp.GuestKey), identity.Subject);
        AccessToken token = await db.AccessTokens.SingleAsync(t => t.AccountId == signUp.Account.Id);
        Assert.Equal(Secrets.Hash(signUp.Login.AccessToken), token.TokenHash);
    }

    [Fact]
    public async Task CreateGuest_SameNicknameTwice_MakesTwoAccountsWithDifferentIdsAndKeys()
    {
        GuestSignUp first = await _accounts.CreateGuestAsync("같은이름");
        GuestSignUp second = await _accounts.CreateGuestAsync("같은이름");

        Assert.NotEqual(first.Account.Id, second.Account.Id);
        Assert.NotEqual(first.Account.PlayerId, second.Account.PlayerId);
        Assert.NotEqual(first.GuestKey, second.GuestKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData(" 앞공백")]
    [InlineData("ㄱㄴㄷ")]
    [InlineData("특수문자!")]
    [InlineData("열세글자가넘는아주긴닉네임")]
    public async Task CreateGuest_NicknameBreakingTheRule_Throws(string nickname)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _accounts.CreateGuestAsync(nickname));
    }

    [Fact]
    public async Task LogInGuest_WithTheKey_IssuesATokenThatFindsTheAccount()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("로그인");
        _time.Advance(TimeSpan.FromHours(1));

        AccessGrant? grant = await _accounts.LogInGuestAsync(signUp.GuestKey);

        Assert.NotNull(grant);
        Assert.Equal(signUp.Account, grant.Account);
        Assert.Equal(_options.AccessTokenMaxLifetime, grant.ExpiresIn);
        Assert.NotEqual(signUp.Login.AccessToken, grant.AccessToken);
        Assert.Equal(signUp.Account, await AccountOfAsync(grant.AccessToken));

        await using UsersDbContext db = _database.Factory.CreateDbContext();
        Account saved = await db.Accounts.SingleAsync(a => a.Id == signUp.Account.Id);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, saved.LastLoginAt);
        Assert.Contains(Secrets.Hash(grant.AccessToken), await db.AccessTokens.Where(t => t.AccountId == signUp.Account.Id).Select(t => t.TokenHash).ToListAsync());
    }

    [Fact]
    public async Task LogInGuest_WithAnUnknownOrMalformedKey_ReturnsNull()
    {
        await _accounts.CreateGuestAsync("모르는키");

        Assert.Null(await _accounts.LogInGuestAsync(Secrets.New()));
        Assert.Null(await _accounts.LogInGuestAsync("too-short"));
        Assert.Null(await _accounts.LogInGuestAsync(null));
    }

    [Fact]
    public async Task CheckAccessToken_WithAnUnknownOrMalformedToken_IsInvalid()
    {
        Assert.Equal(AccessTokenCheck.Invalid, await _accounts.CheckAccessTokenAsync(Secrets.New()));
        Assert.Equal(AccessTokenCheck.Invalid, await _accounts.CheckAccessTokenAsync("not a token"));
        Assert.Equal(AccessTokenCheck.Invalid, await _accounts.CheckAccessTokenAsync(null));
    }

    // 한 계정은 한 곳에서만: 어느 수단으로든 로그인하면 그 계정의 앞 토큰은 LoggedInElsewhere 가 되고, 다른 계정의 토큰은 그대로다.
    [Fact]
    public async Task LogIn_MakesTheAccountsEarlierTokensLoggedInElsewhere_OnlyForThatAccount()
    {
        GuestSignUp guest = await _accounts.CreateGuestAsync("한곳");
        GuestSignUp other = await _accounts.CreateGuestAsync("남의계정");
        AccessGrant guestAgain = (await _accounts.LogInGuestAsync(guest.GuestKey))!;
        AccessGrant created = (await _accounts.CreateWithPasswordAsync("oneplace", "secret pass"))!;
        AccessGrant loggedIn = (await _accounts.LogInWithPasswordAsync("oneplace", "secret pass"))!;

        Assert.Equal(AccessTokenCheck.LoggedInElsewhere, await _accounts.CheckAccessTokenAsync(guest.Login.AccessToken));
        Assert.Equal(AccessTokenCheck.Valid(guest.Account), await _accounts.CheckAccessTokenAsync(guestAgain.AccessToken));
        Assert.Equal(AccessTokenCheck.LoggedInElsewhere, await _accounts.CheckAccessTokenAsync(created.AccessToken));
        Assert.Equal(AccessTokenCheck.Valid(created.Account), await _accounts.CheckAccessTokenAsync(loggedIn.AccessToken));
        Assert.Equal(AccessTokenCheck.Valid(other.Account), await _accounts.CheckAccessTokenAsync(other.Login.AccessToken));
    }

    // 다른 곳의 로그인으로 무효가 된 토큰은 확인해도 만료가 미뤄지지 않고, 만료되면 그냥 만료(Invalid)다.
    [Fact]
    public async Task LoggedInElsewhereToken_IsNotExtended_AndOnceExpiredIsInvalid()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("무효만료");
        await _accounts.LogInGuestAsync(signUp.GuestKey);
        DateTime expiresAt = await ExpiresAtAsync(signUp.Login.AccessToken);

        _time.Advance(_options.AccessTokenIdleTimeout * 3 / 4);
        Assert.Equal(AccessTokenCheck.LoggedInElsewhere, await _accounts.CheckAccessTokenAsync(signUp.Login.AccessToken));
        Assert.Equal(expiresAt, await ExpiresAtAsync(signUp.Login.AccessToken));

        _time.Advance(_options.AccessTokenIdleTimeout / 4);
        Assert.Equal(AccessTokenCheck.Invalid, await _accounts.CheckAccessTokenAsync(signUp.Login.AccessToken));
    }

    // 같은 계정의 로그인이 동시에 여러 개 와도 쓸 수 있는 토큰은 하나만 남고, 나머지는 LoggedInElsewhere 다.
    [Fact]
    public async Task ConcurrentLogIns_OfOneAccount_LeaveExactlyOneUsableToken()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("동시");

        AccessGrant?[] grants = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => _accounts.LogInGuestAsync(signUp.GuestKey))));
        AccessTokenCheck[] checks = await Task.WhenAll(grants.Select(grant => _accounts.CheckAccessTokenAsync(grant!.AccessToken)));

        Assert.Single(checks, check => check.Status == AccessTokenStatus.Valid);
        Assert.Equal(grants.Length - 1, checks.Count(check => check.Status == AccessTokenStatus.LoggedInElsewhere));
    }

    // 쓰지 않은 토큰은 받은 때부터 AccessTokenIdleTimeout 이 지나면 만료된다. 남은 시간이 절반보다 많을 때 확인한 것은 만료를 미루지 않는다.
    [Fact]
    public async Task UnusedAccessToken_ExpiresAfterTheIdleTimeout()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("만료");
        AccessGrant grant = (await _accounts.LogInGuestAsync(signUp.GuestKey))!;
        DateTime loggedInAt = Now;
        Assert.Equal(loggedInAt + _options.AccessTokenIdleTimeout, await ExpiresAtAsync(grant.AccessToken));

        _time.Advance(_options.AccessTokenIdleTimeout / 2 - TimeSpan.FromSeconds(1));
        Assert.Equal(signUp.Account, await AccountOfAsync(grant.AccessToken));
        Assert.Equal(loggedInAt + _options.AccessTokenIdleTimeout, await ExpiresAtAsync(grant.AccessToken));

        _time.Advance(_options.AccessTokenIdleTimeout / 2 + TimeSpan.FromSeconds(1));
        Assert.Null(await AccountOfAsync(grant.AccessToken));
    }

    // 남은 시간이 절반 아래일 때 쓰면 만료가 그때부터 AccessTokenIdleTimeout 뒤로 미뤄진다.
    [Fact]
    public async Task UsedAccessToken_IsExtendedFromTheTimeItWasUsed()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("연장");
        DateTime loggedInAt = Now;

        _time.Advance(_options.AccessTokenIdleTimeout / 2 + TimeSpan.FromSeconds(1));
        DateTime usedAt = Now;
        Assert.Equal(signUp.Account, await AccountOfAsync(signUp.Login.AccessToken));
        Assert.Equal(usedAt + _options.AccessTokenIdleTimeout, await ExpiresAtAsync(signUp.Login.AccessToken));

        _time.Advance(loggedInAt + _options.AccessTokenIdleTimeout - Now);
        Assert.Equal(signUp.Account, await AccountOfAsync(signUp.Login.AccessToken));
    }

    // 계속 써도 로그인한 때부터 AccessTokenMaxLifetime 이 지나면 만료된다(그 너머로는 미루지 않는다).
    [Fact]
    public async Task AccessToken_IsNeverExtendedPastTheMaxLifetime()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("최대수명");
        DateTime lastMoment = Now + _options.AccessTokenMaxLifetime;
        TimeSpan step = _options.AccessTokenIdleTimeout * 3 / 4;

        while (Now + step < lastMoment)
        {
            _time.Advance(step);
            Assert.Equal(signUp.Account, await AccountOfAsync(signUp.Login.AccessToken));
        }

        Assert.Equal(lastMoment, await ExpiresAtAsync(signUp.Login.AccessToken));
        _time.Advance(lastMoment - Now);
        Assert.Null(await AccountOfAsync(signUp.Login.AccessToken));
    }

    // 정리는 만료된 줄(무효 표시가 있든 없든)만 지운다. 쓸 수 있는 토큰과, 만료 전의 무효 토큰("다른 곳에서 로그인"을 알리는 데 쓴다)은 남긴다.
    // 같은 DB 를 쓰는 다른 테스트의 만료된 줄도 함께 지우므로 지운 수는 이 테스트가 만든 것보다 많을 수 있다.
    [Fact]
    public async Task DeleteExpiredAccessTokens_RemovesOnlyExpiredRows()
    {
        GuestSignUp unused = await _accounts.CreateGuestAsync("안씀");
        GuestSignUp replaced = await _accounts.CreateGuestAsync("바뀜");
        await _accounts.LogInGuestAsync(replaced.GuestKey);
        _time.Advance(_options.AccessTokenIdleTimeout / 4);
        GuestSignUp kicked = await _accounts.CreateGuestAsync("밀려남");
        AccessGrant current = (await _accounts.LogInGuestAsync(kicked.GuestKey))!;
        _time.Advance(_options.AccessTokenIdleTimeout * 3 / 4);

        int deleted = await _accounts.DeleteExpiredAccessTokensAsync();

        Assert.True(deleted >= 3, $"지운 수 {deleted}");
        Assert.Empty(await TokenHashesOfAsync(unused.Account.Id));
        Assert.Empty(await TokenHashesOfAsync(replaced.Account.Id));
        Assert.Equal(new[] { Secrets.Hash(kicked.Login.AccessToken), Secrets.Hash(current.AccessToken) }.Order(), (await TokenHashesOfAsync(kicked.Account.Id)).Order());
        Assert.Equal(AccessTokenCheck.LoggedInElsewhere, await _accounts.CheckAccessTokenAsync(kicked.Login.AccessToken));
        Assert.Equal(AccessTokenCheck.Valid(kicked.Account), await _accounts.CheckAccessTokenAsync(current.AccessToken));
    }

    [Fact]
    public void TokenTimeSettings_ThatCannotWork_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => new AccountService(_database.Factory, new UsersOptions { AccessTokenIdleTimeout = TimeSpan.Zero }, _time, TestPasswords.Hasher()));
        Assert.Throws<ArgumentException>(() => new AccountService(_database.Factory,
            new UsersOptions { AccessTokenIdleTimeout = TimeSpan.FromDays(2), AccessTokenMaxLifetime = TimeSpan.FromDays(1) }, _time, TestPasswords.Hasher()));
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>DB 에 저장된 그 토큰의 만료 시각.</summary>
    private async Task<DateTime> ExpiresAtAsync(string accessToken)
    {
        await using UsersDbContext db = _database.Factory.CreateDbContext();
        string hash = Secrets.Hash(accessToken);
        return await db.AccessTokens.Where(t => t.TokenHash == hash).Select(t => t.ExpiresAt).SingleAsync();
    }

    /// <summary>DB 에 남아 있는 그 계정의 토큰 해시.</summary>
    private async Task<List<string>> TokenHashesOfAsync(long accountId)
    {
        await using UsersDbContext db = _database.Factory.CreateDbContext();
        return await db.AccessTokens.Where(t => t.AccountId == accountId).Select(t => t.TokenHash).ToListAsync();
    }

    [Fact]
    public async Task ChangeNickname_UpdatesTheAccount_AndKeepsThePlayerId()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("옛이름");
        AccessGrant grant = (await _accounts.LogInGuestAsync(signUp.GuestKey))!;

        AccountInfo? changed = await _accounts.ChangeNicknameAsync(signUp.Account.Id, "새이름");

        Assert.Equal(signUp.Account with { Nickname = "새이름" }, changed);
        Assert.Equal(changed, await AccountOfAsync(grant.AccessToken));
    }

    [Fact]
    public async Task ChangeNickname_OfAMissingAccount_ReturnsNull()
    {
        Assert.Null(await _accounts.ChangeNicknameAsync(long.MaxValue, "없는계정"));
    }

    [Fact]
    public async Task ChangeNickname_BreakingTheRule_Throws()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("규칙");

        await Assert.ThrowsAsync<ArgumentException>(() => _accounts.ChangeNicknameAsync(signUp.Account.Id, "!"));
    }

    /// <summary>CreateGuestAsync 가 PlayerId 가 겹쳤을 때 다시 하는 조건(IsDuplicateKey)이 실제 MySQL 오류와 맞는지.</summary>
    [Fact]
    public async Task DuplicatePlayerId_IsReportedAsADuplicateKey()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("겹침");

        await using UsersDbContext db = _database.Factory.CreateDbContext();
        db.Accounts.Add(new Account { PlayerId = signUp.Account.PlayerId, Nickname = "겹침", CreatedAt = _time.GetUtcNow().UtcDateTime });
        DbUpdateException e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.True(AccountService.IsDuplicateKey(e));
    }
}
