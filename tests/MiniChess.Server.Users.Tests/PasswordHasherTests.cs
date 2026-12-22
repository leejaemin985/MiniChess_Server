using MiniChess.Server.Users.Tests.Support;

namespace MiniChess.Server.Users.Tests;

/// <summary>비밀번호 해시(PasswordHasher). DB 없이 돈다.</summary>
public class PasswordHasherTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // 같은 비밀번호도 해시할 때마다 솔트가 달라 해시가 다르고, 둘 다 그 비밀번호로만 확인된다.
    [Fact]
    public void Hash_UsesANewSaltEachTime_AndVerifiesOnlyThatPassword()
    {
        PasswordHasher hasher = TestPasswords.Hasher();

        PasswordCredential first = hasher.Hash("same password", Now);
        PasswordCredential second = hasher.Hash("same password", Now);

        Assert.NotEqual(first.Salt, second.Salt);
        Assert.NotEqual(first.Hash, second.Hash);
        Assert.True(hasher.Verify("same password", first));
        Assert.True(hasher.Verify("same password", second));
        Assert.False(hasher.Verify("same passworD", first));
        Assert.False(hasher.Verify("", first));
    }

    // 새 해시는 가장 큰 번호의 페퍼를 쓰고, 옛 번호로 저장한 해시도 그 번호의 페퍼로 확인한다.
    [Fact]
    public void Hash_UsesTheLatestPepper_AndVerifiesWithTheStoredOne()
    {
        PasswordCredential old = TestPasswords.Hasher().Hash("password1", Now);
        PasswordHasher rotated = TestPasswords.Hasher(new Dictionary<int, byte[]> { [1] = TestPasswords.Key(1), [2] = TestPasswords.Key(2) });

        Assert.Equal(2, rotated.Hash("password1", Now).PepperId);
        Assert.True(rotated.Verify("password1", old));
        Assert.True(rotated.NeedsRehash(old));
    }

    // 페퍼가 다르면 같은 비밀번호여도 맞지 않는다. 저장값의 페퍼 번호가 설정에 없으면 예외다(설정 실수).
    [Fact]
    public void Verify_NeedsTheSamePepper()
    {
        PasswordCredential stored = TestPasswords.Hasher().Hash("password1", Now);

        Assert.False(TestPasswords.Hasher(new Dictionary<int, byte[]> { [1] = TestPasswords.Key(9) }).Verify("password1", stored));
        Assert.Throws<InvalidOperationException>(() => TestPasswords.Hasher(new Dictionary<int, byte[]> { [3] = TestPasswords.Key(1) }).Verify("password1", stored));
    }

    // 확인은 저장값에 적힌 반복 횟수로 한다. 지금 횟수와 다르면 다시 해시할 대상이다. 모르는 방식은 맞지 않는다.
    [Fact]
    public void Verify_UsesTheStoredIterations()
    {
        PasswordCredential stored = TestPasswords.Hasher(iterations: 500).Hash("password1", Now);
        PasswordHasher current = TestPasswords.Hasher();

        Assert.True(current.Verify("password1", stored));
        Assert.True(current.NeedsRehash(stored));
        Assert.False(current.NeedsRehash(current.Hash("password1", Now)));

        stored.Algorithm = "unknown";
        Assert.False(current.Verify("password1", stored));
    }

    [Fact]
    public void DefaultIterations_IsTheOwaspRecommendation()
    {
        Assert.Equal(600_000, PasswordHasher.DefaultIterations);
    }

    [Fact]
    public void Constructor_RejectsMissingOrShortPeppers()
    {
        Assert.Throws<ArgumentException>(() => new PasswordHasher(new Dictionary<int, byte[]>()));
        Assert.Throws<ArgumentException>(() => new PasswordHasher(new Dictionary<int, byte[]> { [1] = new byte[PasswordHasher.MinPepperBytes - 1] }));
        Assert.Throws<ArgumentException>(() => new PasswordHasher(new Dictionary<int, byte[]> { [0] = TestPasswords.Key(1) }));
    }
}
