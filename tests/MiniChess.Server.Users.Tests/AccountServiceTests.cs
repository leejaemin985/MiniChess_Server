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
        _accounts = new AccountService(database.Factory, _options, _time);
    }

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
        Assert.Equal(_options.AccessTokenLifetime, signUp.Login.ExpiresIn);
        Assert.Equal(signUp.Account, await _accounts.FindByAccessTokenAsync(signUp.Login.AccessToken));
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
        Assert.Equal(_options.AccessTokenLifetime, grant.ExpiresIn);
        Assert.NotEqual(signUp.Login.AccessToken, grant.AccessToken);
        Assert.Equal(signUp.Account, await _accounts.FindByAccessTokenAsync(grant.AccessToken));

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
    public async Task FindByAccessToken_WithAnUnknownOrMalformedToken_ReturnsNull()
    {
        Assert.Null(await _accounts.FindByAccessTokenAsync(Secrets.New()));
        Assert.Null(await _accounts.FindByAccessTokenAsync("not a token"));
        Assert.Null(await _accounts.FindByAccessTokenAsync(null));
    }

    [Fact]
    public async Task AccessToken_StopsWorkingWhenItsLifetimeIsOver()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("만료");
        AccessGrant grant = (await _accounts.LogInGuestAsync(signUp.GuestKey))!;

        _time.Advance(_options.AccessTokenLifetime - TimeSpan.FromSeconds(1));
        Assert.Equal(signUp.Account, await _accounts.FindByAccessTokenAsync(grant.AccessToken));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await _accounts.FindByAccessTokenAsync(grant.AccessToken));
    }

    [Fact]
    public async Task LogInGuest_RemovesOnlyThisAccountsExpiredTokens()
    {
        GuestSignUp mine = await _accounts.CreateGuestAsync("내계정");
        GuestSignUp other = await _accounts.CreateGuestAsync("남의계정");
        AccessGrant myOld = (await _accounts.LogInGuestAsync(mine.GuestKey))!;
        _time.Advance(_options.AccessTokenLifetime);

        AccessGrant myNew = (await _accounts.LogInGuestAsync(mine.GuestKey))!;

        await using UsersDbContext db = _database.Factory.CreateDbContext();
        Assert.Equal(new[] { Secrets.Hash(myNew.AccessToken) }, await db.AccessTokens.Where(t => t.AccountId == mine.Account.Id).Select(t => t.TokenHash).ToListAsync());
        Assert.Equal(new[] { Secrets.Hash(other.Login.AccessToken) }, await db.AccessTokens.Where(t => t.AccountId == other.Account.Id).Select(t => t.TokenHash).ToListAsync());
        Assert.NotEqual(myOld.AccessToken, myNew.AccessToken);
    }

    [Fact]
    public async Task ChangeNickname_UpdatesTheAccount_AndKeepsThePlayerId()
    {
        GuestSignUp signUp = await _accounts.CreateGuestAsync("옛이름");
        AccessGrant grant = (await _accounts.LogInGuestAsync(signUp.GuestKey))!;

        AccountInfo? changed = await _accounts.ChangeNicknameAsync(signUp.Account.Id, "새이름");

        Assert.Equal(signUp.Account with { Nickname = "새이름" }, changed);
        Assert.Equal(changed, await _accounts.FindByAccessTokenAsync(grant.AccessToken));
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
