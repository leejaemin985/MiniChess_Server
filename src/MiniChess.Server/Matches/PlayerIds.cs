using System.Security.Cryptography;
using System.Text;
using MiniChess.Protocol;

namespace MiniChess.Server.Matches;

/// <summary>
/// PlayerId 계산. 클라이언트의 비밀 키(JoinMatchMessage.PlayerKey)를 서버 비밀값으로 HMAC 해 ID 를 만든다.
/// 같은 키면 같은 ID 가 나오므로 앱을 켜 둔 동안은 경기가 바뀌어도 같은 사람으로 보인다. 클라이언트는 ID 를 고를 수 없고, 서버는 아무것도 저장하지 않는다.
/// 서버 비밀값은 서버가 켜질 때 새로 만든다(서버를 다시 켜면 ID 가 바뀐다). 키가 없거나 형식이 틀리면 이번 참가에만 쓰는 무작위 ID 다.
/// </summary>
public sealed class PlayerIds
{
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);

    public string IdOf(string? playerKey)
    {
        byte[] bytes = PlayerKeys.IsValidKey(playerKey)
            ? HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(playerKey!))
            : RandomNumberGenerator.GetBytes(PlayerKeys.IdLength);

        // 글자 수(32)가 256 의 약수라 나머지로 골라도 치우치지 않는다.
        return new string(bytes.Take(PlayerKeys.IdLength).Select(b => RoomCodes.Alphabet[b % RoomCodes.Alphabet.Length]).ToArray());
    }
}
