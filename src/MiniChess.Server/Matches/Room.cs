using MiniChess.Server.Game;

namespace MiniChess.Server.Matches;

/// <summary>방 종류. 같은 종류의 방끼리만 섞이지 않게 나눈다.</summary>
public enum RoomKind
{
    /// <summary>빠른 대전: 열린 빠른 대전 방에 누구든 들어온다.</summary>
    Quick,

    /// <summary>친구 대련: 방 코드를 아는 사람만 들어온다.</summary>
    Friend,
}

/// <summary>
/// 짝을 기다리는 방 하나. 만든 사람이 먼저 들어 있고, 자리(Capacity)가 다 차면 Matchmaker 가 경기를 배정하고 방을 없앤다.
/// 먼저 들어온 사람부터 Player1, Player2 좌석을 받는다. RoomRegistry 를 거쳐 Matchmaker 의 잠금 안에서만 바꾼다.
/// </summary>
public sealed class Room
{
    /// <summary>방 하나의 자리 수(경기 하나의 좌석 수).</summary>
    public const int Capacity = 2;

    private readonly List<IGameClient> _members = new();
    private readonly Dictionary<IGameClient, PlayerProfile> _players = new();

    internal Room(string id, RoomKind kind, string? code, DateTimeOffset createdAt)
    {
        Id = id;
        Kind = kind;
        Code = code;
        CreatedAt = createdAt;
    }

    public string Id { get; }

    public RoomKind Kind { get; }

    /// <summary>친구 대련 방 코드(RoomCodes 형식). 빠른 대전 방은 null.</summary>
    public string? Code { get; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>들어온 차례대로의 사람들.</summary>
    public IReadOnlyList<IGameClient> Members => _members;

    public bool IsFull => _members.Count >= Capacity;

    /// <summary>들어온 사람의 플레이어(닉네임, PlayerId). 경기가 배정되면 그 좌석에 넘긴다.</summary>
    public PlayerProfile PlayerOf(IGameClient member) => _players[member];

    internal void Add(IGameClient member, PlayerProfile player)
    {
        _members.Add(member);
        _players.Add(member, player);
    }

    internal bool Remove(IGameClient member) => _players.Remove(member) && _members.Remove(member);
}
