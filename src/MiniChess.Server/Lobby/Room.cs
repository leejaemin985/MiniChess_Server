using MiniChess.Server.Game;

namespace MiniChess.Server.Lobby;

/// <summary>
/// 대기방 하나. 두 자리(Capacity)이고, 들어온 차례대로 자리가 이어진다(첫 자리가 경기의 Player1).
/// 두 사람이 모두 방에 있고 준비하면 Matchmaker 가 경기를 배정한다. 경기 동안(SessionId) 연결은 닫히고 자리만 남는다.
/// 경기가 끝나면 자리 주인이 방 토큰으로 돌아온다. 자리가 모두 빠지면 방이 사라진다.
/// 방은 모두 열려 있다(빠른 입장과 방 Id 로 누구든 들어온다). Matchmaker 의 잠금 안에서만 바꾼다.
/// 자리, 자리의 연결, 배정한 세션은 RoomRegistry 를 거쳐 바꾼다(찾기 목록을 같이 고친다). 준비, 복귀 시각, 복귀 타이머는 Matchmaker 가 직접 바꾼다.
/// </summary>
public sealed class Room
{
    /// <summary>방 하나의 자리 수(경기 하나의 좌석 수).</summary>
    public const int Capacity = 2;

    private readonly List<RoomSeat> _seats = new();

    internal Room(string id, DateTimeOffset createdAt)
    {
        Id = id;
        CreatedAt = createdAt;
    }

    /// <summary>방 Id(RoomIds 형식). 공개 값이다(친구에게 알려 주고, 로그에도 남긴다).</summary>
    public string Id { get; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>들어온 차례대로의 자리.</summary>
    public IReadOnlyList<RoomSeat> Seats => _seats;

    /// <summary>배정한 경기의 세션 Id. 경기 중이 아니면 null.</summary>
    public string? SessionId { get; internal set; }

    public bool IsPlaying => SessionId != null;

    /// <summary>새 사람이 들어올 수 있다: 경기 중이 아니고 자리가 남았다(돌아오기를 기다리는 자리도 찬 자리다).</summary>
    public bool CanEnter => !IsPlaying && _seats.Count < Capacity;

    /// <summary>경기를 배정할 수 있다: 경기 중이 아니고, 자리가 다 찼고, 모두 방에 있고 준비했다.</summary>
    public bool IsReadyToStart => !IsPlaying && _seats.Count == Capacity && _seats.All(seat => seat.InRoom && seat.Ready);

    /// <summary>경기가 끝난 뒤 돌아오지 않은 자리를 비울 타이머. 없으면 null.</summary>
    internal ITimer? ReturnTimer { get; set; }

    /// <summary>연결 client 가 앉은 자리. 없으면 null.</summary>
    public RoomSeat? SeatOf(IGameClient client) => _seats.FirstOrDefault(seat => seat.Client == client);

    internal RoomSeat Add(PlayerProfile player, IGameClient client)
    {
        var seat = new RoomSeat(player, client);
        _seats.Add(seat);
        return seat;
    }

    internal void Remove(RoomSeat seat) => _seats.Remove(seat);
}

/// <summary>
/// 대기방의 자리 하나: 처음 들어온 사람(플레이어, 방 토큰), 준비 여부, 지금 방에 있는 연결.
/// 경기가 배정되면 연결은 닫히고 자리만 남는다(Client 가 null). 경기가 끝나면 방 토큰으로 돌아와 연결이 다시 붙는다.
/// </summary>
public sealed class RoomSeat
{
    internal RoomSeat(PlayerProfile player, IGameClient client)
    {
        Player = player;
        Client = client;
    }

    /// <summary>이 자리의 계정(닉네임, PlayerId). 방 복귀 때 같은 계정의 지금 닉네임으로 바뀐다.</summary>
    public PlayerProfile Player { get; internal set; }

    /// <summary>경기가 끝난 뒤 이 자리로 돌아올 때 내는 토큰(좌석 토큰과 같은 형식). 값은 로그에 남기지 않는다.</summary>
    public SessionToken Token { get; } = SessionToken.New();

    /// <summary>지금 방에 있는 연결. 경기 중이거나 경기가 끝나고 아직 돌아오지 않았으면 null.</summary>
    public IGameClient? Client { get; internal set; }

    public bool InRoom => Client != null;

    public bool Ready { get; internal set; }

    /// <summary>이 시각까지 돌아오지 않으면 자리를 비운다. 돌아오기를 기다리는 자리가 아니면 null.</summary>
    public DateTimeOffset? ReturnBy { get; internal set; }
}
