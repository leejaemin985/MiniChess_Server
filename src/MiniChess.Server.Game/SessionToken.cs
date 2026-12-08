using System.Security.Cryptography;
using System.Text;

namespace MiniChess.Server.Game;

/// <summary>
/// 좌석 하나에 들어갈 권한. 세션을 만들 때 좌석마다 짐작할 수 없는 난수(256비트)로 만들고, 입장할 때 받은 값과 비교한다.
/// 비교 시간은 앞에서부터 몇 글자가 맞았는지에 따라 달라지지 않는다. 값은 로그에 남기지 않는다(ToString 은 값을 숨긴다).
/// </summary>
public sealed class SessionToken
{
    private const int RandomBytes = 32;

    private readonly byte[] _ascii;

    private SessionToken(string value)
    {
        Value = value;
        _ascii = Encoding.ASCII.GetBytes(value);
    }

    /// <summary>클라이언트에게 건넬 값. URL 에 그대로 쓸 수 있는 base64(43자)다.</summary>
    public string Value { get; }

    public static SessionToken New()
    {
        string value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(RandomBytes))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new SessionToken(value);
    }

    /// <summary>받은 값이 이 토큰인지. ASCII 가 아닌 글자는 '?' 로 바뀌어 맞지 않는다(토큰에 '?' 는 없다).</summary>
    public bool Matches(string? presented)
    {
        return presented != null && CryptographicOperations.FixedTimeEquals(_ascii, Encoding.ASCII.GetBytes(presented));
    }

    public override string ToString() => "(session token)";
}
