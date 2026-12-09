using System.Security.Cryptography;
using MiniChess.Protocol;
using MiniChess.Server.Game;

namespace MiniChess.Server.Matches;

/// <summary>
/// 서버의 대기방 목록. 방 Id, 방에 있는 연결, 배정한 세션 Id 로 방을 찾고, 들어갈 수 있는 방을 오래된 것부터 찾는다. 서버 자리 대기열도 둔다.
/// 자리가 모두 빠진 방은 목록에서 빠진다. 스레드 안전하지 않다. Matchmaker 의 잠금 안에서만 쓴다.
/// </summary>
public sealed class RoomRegistry
{
    /// <summary>만든 차례대로의 방들.</summary>
    private readonly List<Room> _rooms = new();

    private readonly Dictionary<string, Room> _byId = new();
    private readonly Dictionary<IGameClient, Room> _byClient = new();
    private readonly Dictionary<string, Room> _bySession = new();

    /// <summary>서버 자리 대기열: 둘 다 준비했지만 세션 수가 다 차 경기를 시작하지 못한 방, 기다리기 시작한 차례대로.</summary>
    private readonly List<Room> _sessionQueue = new();

    public int Count => _rooms.Count;

    /// <summary>서버 자리를 기다리는 방들(맨 앞이 다음 차례).</summary>
    public IReadOnlyList<Room> SessionQueue => _sessionQueue;

    /// <summary>방을 서버 자리 대기열 맨 뒤에 세운다. 이미 서 있으면 그대로다.</summary>
    public void Enqueue(Room room)
    {
        if (!_sessionQueue.Contains(room))
            _sessionQueue.Add(room);
    }

    /// <summary>방을 서버 자리 대기열에서 뺀다. 서 있었으면 true.</summary>
    public bool Unqueue(Room room) => _sessionQueue.Remove(room);

    /// <summary>서버 자리 대기 순번(1 이 다음 차례). 기다리지 않으면 0.</summary>
    public int QueuePositionOf(Room room) => _sessionQueue.IndexOf(room) + 1;

    /// <summary>만든 차례대로의 방들(지금 목록의 복사본).</summary>
    public IReadOnlyList<Room> List() => _rooms.ToList();

    /// <summary>client(그 플레이어)가 첫 자리에 앉은 새 방을 만든다. 쓰이지 않는 방 Id 를 발급한다.</summary>
    public Room Open(IGameClient client, PlayerProfile player, DateTimeOffset now)
    {
        var room = new Room(NewId(), now);
        _rooms.Add(room);
        _byId.Add(room.Id, room);
        Enter(room, client, player);
        return room;
    }

    /// <summary>그 Id(Normalize 한 값)의 방. 없으면 null.</summary>
    public Room? Find(string? id) => id != null && _byId.TryGetValue(id, out Room? room) ? room : null;

    /// <summary>들어갈 수 있는 방(Room.CanEnter) 중 가장 오래된 것. 없으면 null.</summary>
    public Room? FindEnterable() => _rooms.FirstOrDefault(room => room.CanEnter);

    /// <summary>client 가 지금 들어 있는 방. 없으면 null.</summary>
    public Room? RoomOf(IGameClient client) => _byClient.GetValueOrDefault(client);

    /// <summary>그 세션을 배정한 방. 없으면 null.</summary>
    public Room? RoomOfSession(string sessionId) => _bySession.GetValueOrDefault(sessionId);

    /// <summary>client 를 방의 새 자리에 앉힌다.</summary>
    public RoomSeat Enter(Room room, IGameClient client, PlayerProfile player)
    {
        RoomSeat seat = room.Add(player, client);
        _byClient.Add(client, room);
        return seat;
    }

    /// <summary>자리에 연결을 붙인다(방 복귀). 자리에 앞 연결이 남아 있으면 떼어 돌려준다(부른 쪽이 닫는다).</summary>
    public IGameClient? Attach(Room room, RoomSeat seat, IGameClient client)
    {
        IGameClient? previous = seat.Client;
        if (previous != null)
            _byClient.Remove(previous);
        seat.Client = client;
        _byClient.Add(client, room);
        return previous;
    }

    /// <summary>자리에서 연결만 뗀다(경기 배정). 자리는 남는다.</summary>
    public void Detach(RoomSeat seat)
    {
        if (seat.Client == null)
            return;

        _byClient.Remove(seat.Client);
        seat.Client = null;
    }

    /// <summary>방에 경기를 배정했다.</summary>
    public void StartSession(Room room, string sessionId)
    {
        room.SessionId = sessionId;
        _bySession.Add(sessionId, room);
    }

    /// <summary>방의 경기가 끝났다.</summary>
    public void EndSession(Room room)
    {
        if (room.SessionId == null)
            return;

        _bySession.Remove(room.SessionId);
        room.SessionId = null;
    }

    /// <summary>자리를 비운다. 방이 비면 방도 없앤다(그러면 true).</summary>
    public bool Vacate(Room room, RoomSeat seat)
    {
        Detach(seat);
        room.Remove(seat);
        if (room.Seats.Count > 0)
            return false;

        Remove(room);
        return true;
    }

    /// <summary>방을 없앤다(마지막 자리가 빠짐, 서버 종료). 방에 있던 연결과 배정한 세션도 목록에서 빠지고, 서버 자리 대기열에서도 빠지며, 복귀 타이머를 멈춘다.</summary>
    public void Remove(Room room)
    {
        _sessionQueue.Remove(room);
        foreach (RoomSeat seat in room.Seats)
        {
            if (seat.Client != null)
                _byClient.Remove(seat.Client);
        }

        if (room.SessionId != null)
            _bySession.Remove(room.SessionId);
        room.ReturnTimer?.Dispose();
        room.ReturnTimer = null;
        _byId.Remove(room.Id);
        _rooms.Remove(room);
    }

    /// <summary>아직 쓰이지 않는 새 방 Id. 짐작할 수 없게 암호학적 난수로 만든다.</summary>
    private string NewId()
    {
        while (true)
        {
            string id = new(Enumerable.Range(0, RoomIds.Length)
                .Select(_ => RoomIds.Alphabet[RandomNumberGenerator.GetInt32(RoomIds.Alphabet.Length)])
                .ToArray());
            if (!_byId.ContainsKey(id))
                return id;
        }
    }
}
