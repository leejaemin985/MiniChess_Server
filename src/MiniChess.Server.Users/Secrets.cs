using System.Security.Cryptography;
using System.Text;

namespace MiniChess.Server.Users;

/// <summary>
/// 게스트 키와 접속 토큰의 형식: 짐작할 수 없는 난수(256비트)를 URL 에 그대로 쓸 수 있는 base64 로 쓴 값.
/// DB 에는 값 대신 SHA-256 해시(소문자 16진수)를 둔다. 값이 충분히 길고 무작위라 솔트 없이 해시해도 되돌릴 수 없다.
/// </summary>
internal static class Secrets
{
    private const int RandomBytes = 32;

    /// <summary>값의 길이(base64, 끝의 '=' 를 뺀 글자 수).</summary>
    public const int Length = 43;

    /// <summary>해시의 길이(16진수 글자 수).</summary>
    public const int HashLength = 64;

    public static string New()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(RandomBytes))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>이 형식으로 만든 값일 수 있는지. 아니면 DB 를 찾아볼 것도 없이 맞지 않는 값이다.</summary>
    public static bool IsWellFormed(string? value)
    {
        return value != null && value.Length == Length
            && value.All(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_');
    }

    public static string Hash(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(value))).ToLowerInvariant();
    }
}
