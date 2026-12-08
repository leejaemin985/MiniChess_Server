using MiniChess.Protocol;
using MiniChess.Server.Game;

namespace MiniChess.Server.Tests.Support;

/// <summary>소켓 없는 가짜 연결. 받은 메시지를 객체 그대로 모으고, 닫혔는지 기억한다.</summary>
internal sealed class FakeClient : IGameClient
{
    private readonly List<ServerMessage> _received = new();

    public FakeClient(string id)
    {
        Id = id;
    }

    public string Id { get; }

    /// <summary>닫힌 이유. 닫히지 않았으면 null.</summary>
    public string? ClosedWith { get; private set; }

    public IReadOnlyList<ServerMessage> Received => _received;

    public void Send(ServerMessage message) => _received.Add(message);

    public void Close(string reason) => ClosedWith ??= reason;

    public T Last<T>() where T : ServerMessage => _received.OfType<T>().Last();
}
