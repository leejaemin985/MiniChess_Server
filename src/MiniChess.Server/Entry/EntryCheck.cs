using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Connections;
using MiniChess.Server.Game;

namespace MiniChess.Server.Entry;

/// <summary>참가(로비)와 입장(인게임)에 공통인 첫 메시지 검사: 메시지 종류, 프로토콜 버전, 경기 설정 지문.</summary>
public static class EntryCheck
{
    /// <summary>
    /// 연결의 첫 메시지를 받아 검사한다. 맞으면 그 메시지를 돌려준다.
    /// 종류가 T 가 아니거나 버전/설정이 서버와 다르면 이유를 보내고 닫은 뒤 null.
    /// 연결이 끊겼거나 ServerOptions.HandshakeTimeout 안에 첫 메시지가 오지 않았으면 그냥 null.
    /// </summary>
    public static async Task<T?> ReceiveFirstAsync<T>(PlayerConnection connection, ServerOptions options, CancellationToken cancellationToken)
        where T : ClientMessage
    {
        string? text = await connection.ReceiveAsync(cancellationToken, options.HandshakeTimeout);
        if (text == null)
            return null;

        if (ProtocolJson.DecodeClient(text) is not T first)
        {
            connection.Reject(UpdateRequired($"first message was not {MessageTypes.NameOf(typeof(T))}"));
            return null;
        }

        (int version, string? configHash) = first switch
        {
            JoinMatchMessage join => (join.ProtocolVersion, join.ConfigHash),
            EnterGameMessage enter => (enter.ProtocolVersion, enter.ConfigHash),
            _ => throw new ArgumentException($"{typeof(T).Name} 은 연결의 첫 메시지가 아니다"),
        };

        Refusal? rejection = Check(version, configHash, options);
        if (rejection != null)
        {
            connection.Reject(rejection);
            return null;
        }

        return first;
    }

    /// <summary>클라이언트의 프로토콜 버전과 경기 설정 지문이 서버와 같은지. 같으면 null, 아니면 거절.</summary>
    private static Refusal? Check(int protocolVersion, string? configHash, ServerOptions options)
    {
        if (protocolVersion != ProtocolInfo.Version)
            return UpdateRequired($"protocol {protocolVersion}, server {ProtocolInfo.Version}");
        if (configHash != options.ConfigHash)
            return UpdateRequired($"config {configHash}, server {options.ConfigHash}");

        return null;
    }

    private static Refusal UpdateRequired(string detail) => new(ConnectionErrors.UpdateRequired, detail);
}
