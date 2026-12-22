namespace MiniChess.Server.Users.Tests.Support;

/// <summary>테스트의 비밀번호 해시. 테스트가 빨리 돌도록 반복 횟수를 줄이고, 정해 둔 페퍼(1번)를 쓴다.</summary>
internal static class TestPasswords
{
    public const int Iterations = 1_000;

    /// <summary>모든 바이트가 fill 인 페퍼(MinPepperBytes).</summary>
    public static byte[] Key(byte fill) => Enumerable.Repeat(fill, PasswordHasher.MinPepperBytes).ToArray();

    public static PasswordHasher Hasher(IReadOnlyDictionary<int, byte[]>? peppers = null, int iterations = Iterations) =>
        new(peppers ?? new Dictionary<int, byte[]> { [1] = Key(1) }, iterations);
}
