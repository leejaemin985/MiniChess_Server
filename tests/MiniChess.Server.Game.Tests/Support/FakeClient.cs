using MiniChess.Core.Common;
using MiniChess.Core.Events;
using MiniChess.Core.Snapshots;
using MiniChess.Protocol;

namespace MiniChess.Server.Game.Tests.Support;

/// <summary>세션에 앉는 가짜 연결. 받은 메시지를 객체 그대로 모으고, 경기 상태를 클라이언트처럼 맞추고, 닫혔는지 기억한다.</summary>
internal sealed class FakeClient : IGameClient
{
    private readonly List<ServerMessage> _received = new();
    private readonly SnapshotReceiver _snapshots = new();
    private GameSnapshot? _snapshot;
    private string? _syncError;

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

    /// <summary>
    /// 마지막으로 받은 경기 상태. 받은 메시지를 서버가 보낸 대로 JSON 을 거쳐 읽고, 상태 갱신의 차이는 클라이언트처럼 적용한다.
    /// 차이를 적용한 상태가 해시와 다르면 예외를 던진다.
    /// </summary>
    public GameSnapshot Snapshot
    {
        get
        {
            lock (_received)
                return _snapshot ?? throw new InvalidOperationException(_syncError ?? $"{Id}: 받은 경기 상태가 없다");
        }
    }

    public void Send(ServerMessage message)
    {
        lock (_received)
        {
            _received.Add(message);
            Track(message);
        }
    }

    private void Track(ServerMessage message)
    {
        switch (ProtocolJson.DecodeServer(ProtocolJson.Encode(message)))
        {
            case MatchStartedMessage started:
                _snapshots.Reset(started.Snapshot);
                _snapshot = started.Snapshot;
                break;
            case StateUpdateMessage update:
                _snapshot = _snapshots.Receive(update, out _);
                if (_snapshot == null)
                    _syncError ??= $"{Id}: 상태 갱신의 차이를 적용한 상태가 서버의 해시와 다르다";
                break;
        }
    }

    public void Close(string reason) => ClosedWith ??= reason;

    public T Last<T>() where T : ServerMessage => Received.OfType<T>().Last();

    /// <summary>받은 상태 변화의 이벤트 중 T 인 것(받은 순서).</summary>
    public IReadOnlyList<T> Events<T>() where T : GameEvent => Received.OfType<StateUpdateMessage>()
        .SelectMany(update => update.Events).Select(envelope => envelope.Payload).OfType<T>().ToList();
}
