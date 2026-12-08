using MiniChess.Core.Common;
using MiniChess.Core.Events;
using MiniChess.Core.Snapshots;
using MiniChess.Protocol;

namespace MiniChess.Server.Game.Tests.Support;

/// <summary>세션에 앉는 가짜 연결. 받은 메시지를 객체 그대로 모으고, 닫혔는지 기억한다.</summary>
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

    public IReadOnlyList<ServerMessage> Received
    {
        get
        {
            lock (_received)
                return _received.ToList();
        }
    }

    /// <summary>마지막으로 받은 경기 상태(MatchStarted 또는 StateUpdate 의 스냅샷).</summary>
    public GameSnapshot Snapshot => Received
        .Select(message => message switch { MatchStartedMessage started => started.Snapshot, StateUpdateMessage update => update.Snapshot, _ => null })
        .Last(snapshot => snapshot != null)!;

    public void Send(ServerMessage message)
    {
        lock (_received)
            _received.Add(message);
    }

    public void Close(string reason) => ClosedWith ??= reason;

    public T Last<T>() where T : ServerMessage => Received.OfType<T>().Last();

    /// <summary>받은 상태 변화의 이벤트 중 T 인 것(받은 순서).</summary>
    public IReadOnlyList<T> Events<T>() where T : GameEvent => Received.OfType<StateUpdateMessage>()
        .SelectMany(update => update.Events).Select(envelope => envelope.Payload).OfType<T>().ToList();
}
