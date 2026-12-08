using MiniChess.Protocol;

namespace MiniChess.Server.Game;

/// <summary>좌석에 앉은 클라이언트 연결. 세션은 이것으로만 클라이언트에게 보내고 닫는다(전송 방식은 모른다).</summary>
public interface IGameClient
{
    /// <summary>로그에 남길 연결 이름.</summary>
    string Id { get; }

    /// <summary>메시지를 보낼 큐에 넣는다. 네트워크를 기다리지 않는다(세션은 잠금을 쥔 채 부른다).</summary>
    void Send(ServerMessage message);

    /// <summary>앞서 넣은 메시지를 다 보낸 뒤 연결을 닫는다.</summary>
    void Close(string reason);
}
