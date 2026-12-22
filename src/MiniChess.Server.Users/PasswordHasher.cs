using System.Security.Cryptography;
using System.Text;

namespace MiniChess.Server.Users;

/// <summary>
/// 비밀번호 해시. 저장값 = PBKDF2-SHA256(HMAC-SHA256(페퍼, 비밀번호), 솔트, Iterations 회).
///   - 솔트: 비밀번호마다 새 난수(SaltBytes). DB 에 함께 둔다. 같은 비밀번호도 계정마다 해시가 다르다.
///   - 페퍼: 서버 비밀 키(MinPepperBytes 이상). DB 에 두지 않으므로(서버 설정의 비밀 값) DB 만 새어서는 비밀번호를 대입해 볼 수 없다.
///     번호를 붙여 여러 개를 둘 수 있고, 새 해시는 가장 큰 번호를 쓴다. 저장값에 쓴 번호가 남아 있어 키를 바꿔도 옛 해시를 확인할 수 있다.
///   - 느린 해시: 반복 횟수(DefaultIterations, OWASP 권장값)가 비밀번호 대입을 느리게 한다. 확인할 때는 저장값에 적힌 횟수를 쓴다.
/// 저장값의 방식(알고리즘, 횟수, 페퍼 번호)이 지금 설정과 다르면 NeedsRehash 가 참이다. 로그인에 성공했을 때 지금 방식으로 다시 저장한다.
/// 비밀번호와 페퍼는 로그에 남기지 않는다. 여러 스레드에서 동시에 불러도 된다.
/// </summary>
public sealed class PasswordHasher
{
    /// <summary>PasswordCredential.Algorithm 에 적는 방식 이름.</summary>
    public const string Algorithm = "pbkdf2-sha256";

    /// <summary>PBKDF2-HMAC-SHA256 의 반복 횟수(OWASP 비밀번호 저장 권장값).</summary>
    public const int DefaultIterations = 600_000;

    public const int SaltBytes = 16;
    public const int HashBytes = 32;
    public const int MinPepperBytes = 32;

    private readonly IReadOnlyDictionary<int, byte[]> _peppers;
    private readonly int _currentPepperId;
    private readonly int _iterations;

    /// <param name="peppers">페퍼 번호(1 이상) → 키(MinPepperBytes 이상). 하나 이상 있어야 한다. 새 해시는 가장 큰 번호를 쓴다.</param>
    /// <param name="iterations">새 해시의 반복 횟수. 테스트만 줄인다.</param>
    public PasswordHasher(IReadOnlyDictionary<int, byte[]> peppers, int iterations = DefaultIterations)
    {
        if (peppers == null || peppers.Count == 0)
            throw new ArgumentException("비밀번호 페퍼가 하나도 없다", nameof(peppers));
        foreach ((int id, byte[] key) in peppers)
        {
            if (id < 1)
                throw new ArgumentException($"비밀번호 페퍼 번호는 1 이상이어야 한다(지금 {id})", nameof(peppers));
            if (key == null || key.Length < MinPepperBytes)
                throw new ArgumentException($"비밀번호 페퍼 {id} 는 {MinPepperBytes}바이트 이상이어야 한다(지금 {key?.Length ?? 0}바이트)", nameof(peppers));
        }
        if (iterations < 1)
            throw new ArgumentOutOfRangeException(nameof(iterations), iterations, "반복 횟수는 1 이상이어야 한다");

        _peppers = peppers.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
        _currentPepperId = peppers.Keys.Max();
        _iterations = iterations;
    }

    /// <summary>새 해시(새 솔트, 지금의 페퍼와 반복 횟수).</summary>
    internal PasswordCredential Hash(string password, DateTime now)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        return new PasswordCredential
        {
            Algorithm = Algorithm,
            Iterations = _iterations,
            PepperId = _currentPepperId,
            Salt = salt,
            Hash = Derive(password, _peppers[_currentPepperId], salt, _iterations),
            UpdatedAt = now,
        };
    }

    /// <summary>
    /// 비밀번호가 저장값과 맞는지(고정 시간 비교). 모르는 방식이면 false.
    /// 저장값의 페퍼 번호가 설정에 없으면 예외다(설정에서 키를 지운 것이라 그 계정들이 모두 로그인하지 못한다).
    /// </summary>
    internal bool Verify(string password, PasswordCredential stored)
    {
        if (stored.Algorithm != Algorithm)
            return false;
        if (!_peppers.TryGetValue(stored.PepperId, out byte[]? pepper))
            throw new InvalidOperationException($"저장된 비밀번호가 쓴 페퍼 {stored.PepperId} 가 설정(PasswordPeppers)에 없다");

        return CryptographicOperations.FixedTimeEquals(Derive(password, pepper, stored.Salt, stored.Iterations), stored.Hash);
    }

    /// <summary>
    /// 없는 아이디로 로그인할 때 부른다. 비밀번호를 확인할 때와 같은 만큼 계산해, 걸린 시간으로 아이디가 있는지 알 수 없게 한다.
    /// </summary>
    internal void VerifyNothing(string password)
    {
        Derive(password, _peppers[_currentPepperId], new byte[SaltBytes], _iterations);
    }

    /// <summary>저장값이 지금 방식(알고리즘, 반복 횟수, 페퍼 번호)과 다른지. 다르면 로그인에 성공했을 때 다시 해시한다.</summary>
    internal bool NeedsRehash(PasswordCredential stored) =>
        stored.Algorithm != Algorithm || stored.Iterations != _iterations || stored.PepperId != _currentPepperId;

    private static byte[] Derive(string password, byte[] pepper, byte[] salt, int iterations)
    {
        byte[] peppered = HMACSHA256.HashData(pepper, Encoding.UTF8.GetBytes(password));
        return Rfc2898DeriveBytes.Pbkdf2(peppered, salt, iterations, HashAlgorithmName.SHA256, HashBytes);
    }
}
