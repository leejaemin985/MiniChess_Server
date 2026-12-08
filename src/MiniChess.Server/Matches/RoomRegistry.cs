using System.Security.Cryptography;
using MiniChess.Protocol;
using MiniChess.Server.Game;

namespace MiniChess.Server.Matches;

/// <summary>
/// 서버의 방 목록: 짝을 기다리는 방들. 방 코드와 사람으로 방을 찾고, 종류별로 자리가 남은 방을 오래된 것부터 찾는다.
/// 경기가 배정되거나 사람이 모두 나간 방은 목록에서 빠진다.
/// 스레드 안전하지 않다. Matchmaker 의 잠금 안에서만 쓴다.
/// </summary>
public sealed class RoomRegistry
{
    /// <summary>방 Id 길이(16진수 글자).</summary>
    private const int IdLength = 8;

    /// <summary>만든 차례대로의 방들.</summary>
    private readonly List<Room> _rooms = new();

    private readonly Dictionary<string, Room> _byCode = new();
    private readonly Dictionary<IGameClient, Room> _byMember = new();

    public int Count => _rooms.Count;

    /// <summary>만든 차례대로의 방들(지금 목록의 복사본).</summary>
    public IReadOnlyList<Room> List() => _rooms.ToList();

    /// <summary>host(그 플레이어)가 들어 있는 새 방을 만든다. 친구 대련 방이면 쓰이지 않는 방 코드를 발급한다.</summary>
    public Room Open(RoomKind kind, IGameClient host, PlayerProfile player, DateTimeOffset now)
    {
        var room = new Room(Guid.NewGuid().ToString("N")[..IdLength], kind, kind == RoomKind.Friend ? NewCode() : null, now);
        _rooms.Add(room);
        if (room.Code != null)
            _byCode.Add(room.Code, room);
        Join(room, host, player);
        return room;
    }

    /// <summary>그 방 코드(Normalize 한 값)의 방. 없으면 null.</summary>
    public Room? FindByCode(string? code) => code != null && _byCode.TryGetValue(code, out Room? room) ? room : null;

    /// <summary>자리가 남은 그 종류의 방 중 가장 오래된 것. 없으면 null.</summary>
    public Room? FindOpen(RoomKind kind) => _rooms.FirstOrDefault(room => room.Kind == kind && !room.IsFull);

    /// <summary>member 가 들어 있는 방. 없으면 null.</summary>
    public Room? RoomOf(IGameClient member) => _byMember.GetValueOrDefault(member);

    public void Join(Room room, IGameClient member, PlayerProfile player)
    {
        room.Add(member, player);
        _byMember.Add(member, room);
    }

    /// <summary>member 를 그 방에서 뺀다. 방이 비면 방도 없앤다. 방에 없었으면 false.</summary>
    public bool Leave(IGameClient member)
    {
        if (!_byMember.Remove(member, out Room? room))
            return false;

        room.Remove(member);
        if (room.Members.Count == 0)
            Remove(room);
        return true;
    }

    /// <summary>방을 없앤다(경기 배정, 서버 종료). 들어 있던 사람들도 목록에서 빠진다.</summary>
    public void Remove(Room room)
    {
        foreach (IGameClient member in room.Members)
            _byMember.Remove(member);
        if (room.Code != null)
            _byCode.Remove(room.Code);
        _rooms.Remove(room);
    }

    /// <summary>아직 쓰이지 않는 새 방 코드. 짐작할 수 없게 암호학적 난수로 만든다.</summary>
    private string NewCode()
    {
        while (true)
        {
            string code = new(Enumerable.Range(0, RoomCodes.Length)
                .Select(_ => RoomCodes.Alphabet[RandomNumberGenerator.GetInt32(RoomCodes.Alphabet.Length)])
                .ToArray());
            if (!_byCode.ContainsKey(code))
                return code;
        }
    }
}
