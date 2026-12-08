using MiniChess.Protocol;
using MiniChess.Server.Connections;

namespace MiniChess.Server.Entry;

/// <summary>참가(로비)와 입장(인게임)에 공통인 검사와 거절.</summary>
public static class EntryCheck
{
    /// <summary>클라이언트의 프로토콜 버전과 경기 설정 지문이 서버와 같은지. 같으면 null, 아니면 거절 사유.</summary>
    public static string? Check(int protocolVersion, string? configHash, ServerOptions options)
    {
        if (protocolVersion != ProtocolInfo.Version)
            return $"프로토콜 버전({protocolVersion})이 서버({ProtocolInfo.Version})와 다릅니다. 클라이언트를 업데이트하세요.";
        if (configHash != options.ConfigHash)
            return "경기 설정(밸런스 수치)이 서버와 다릅니다. 클라이언트를 업데이트하세요.";

        return null;
    }

    /// <summary>이유를 보내고 연결을 닫는다.</summary>
    public static void Reject(PlayerConnection connection, string reason, ILogger logger)
    {
        logger.LogWarning("[{Connection}] rejected: {Reason}", connection.Id, reason);
        connection.Send(new ErrorMessage { Message = reason });
        connection.Close("rejected");
    }
}
