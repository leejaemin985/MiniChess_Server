using MiniChess.Core.Common;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Game;

namespace MiniChess.Server.Matches;

/// <summary>
/// 짝짓기 규칙. 참가 방식(MatchMode)대로 방(RoomRegistry)을 찾거나 만들고, 방이 차면 인게임 세션을 만들어(GameHost.TryCreate)
/// 방의 사람마다 자기 좌석 토큰을 담은 경기 배정(GameAssignedMessage)을 보낸 뒤 로비 연결을 닫는다. 배정된 방은 사라진다.
///   - 참가할 때 닉네임(Nicknames 규칙)을 검사하고 PlayerId 를 정한다(PlayerIds). 둘은 방에서 기다리다 세션의 좌석으로 넘어간다.
///   - 빠른 대전: 자리가 남은 빠른 대전 방에 들어가고, 없으면 새 방을 만들어 기다린다.
///   - 방 만들기: 친구 대련 방을 만들어 방 코드를 알려 주고(RoomCreatedMessage) 기다린다. 방 참가: 그 코드의 방에 들어간다.
///   - 세션 수가 다 차서 세션을 만들 수 없으면 새로 온 쪽만 거절한다. 방과 먼저 기다리던 사람은 그대로 남는다.
/// 모든 처리를 잠금 하나로 차례로 한다. 잠금 안에서는 세션 생성(0.05ms 수준)과 보내기 큐에 넣기만 하고 네트워크를 기다리지 않는다.
/// 연결은 IGameClient 로만 다룬다(누가 연결을 받는지 모른다).
/// </summary>
public sealed class Matchmaker
{
    private readonly object _gate = new();
    private readonly RoomRegistry _rooms = new();
    private readonly PlayerIds _playerIds = new();
    private readonly GameHost _games;
    private readonly TimeProvider _time;
    private readonly ILogger<Matchmaker> _logger;

    /// <summary>서버를 끄는 중이다(_gate 안에서만 쓴다). 더는 참가를 받지 않는다.</summary>
    private bool _stopping;

    public Matchmaker(GameHost games, TimeProvider time, ILogger<Matchmaker> logger)
    {
        _games = games;
        _time = time;
        _logger = logger;
    }

    /// <summary>지금 짝을 기다리는 방 수.</summary>
    public int RoomCount
    {
        get
        {
            lock (_gate)
                return _rooms.Count;
        }
    }

    /// <summary>
    /// 참가 메시지의 방식대로 방을 찾거나 만든다. 방이 차면 경기를 배정한다. 참가할 수 없으면 거절 사유를 돌려준다(방에 넣지 않는다).
    /// 방 코드는 방 참가(JoinRoom)일 때만 쓴다(대소문자 무시). 닉네임은 앞뒤 공백을 자른 값을 쓴다.
    /// </summary>
    public Refusal? Join(IGameClient client, JoinMatchMessage join)
    {
        lock (_gate)
        {
            if (_stopping)
                return new Refusal(ConnectionErrors.Maintenance, "server stopping");

            // 맞지 않는 닉네임은 로그에 그대로 남기지 않는다(줄바꿈 같은 글자가 섞일 수 있다).
            string? nickname = Nicknames.Normalize(join.Nickname);
            if (!Nicknames.IsValid(nickname))
                return new Refusal(ConnectionErrors.InvalidNickname, $"nickname of {nickname?.Length ?? 0} chars breaks the rule");

            var player = new PlayerProfile(nickname!, _playerIds.IdOf(join.PlayerKey));
            switch (join.Mode)
            {
                case MatchMode.Quick:
                    Room? open = _rooms.FindOpen(RoomKind.Quick);
                    if (open == null)
                    {
                        Room room = _rooms.Open(RoomKind.Quick, client, player, _time.GetUtcNow());
                        _logger.LogInformation("{Client} ({Player}) waiting in quick room {Room}; {Count} rooms", client.Id, player, room.Id, _rooms.Count);
                        return null;
                    }

                    return Enter(open, client, player);

                case MatchMode.CreateRoom:
                    Room hosted = _rooms.Open(RoomKind.Friend, client, player, _time.GetUtcNow());
                    client.Send(new RoomCreatedMessage { RoomCode = hosted.Code });
                    _logger.LogInformation("{Client} ({Player}) created friend room {Room} ({Code}); {Count} rooms",
                        client.Id, player, hosted.Id, hosted.Code, _rooms.Count);
                    return null;

                case MatchMode.JoinRoom:
                    Room? friend = _rooms.FindByCode(RoomCodes.Normalize(join.RoomCode));
                    if (friend == null || friend.IsFull)
                        return new Refusal(ConnectionErrors.RoomNotFound, "no open room for the code");

                    return Enter(friend, client, player);

                default:
                    return new Refusal(ConnectionErrors.UpdateRequired, $"unknown match mode {join.Mode}");
            }
        }
    }

    /// <summary>로비 연결이 끊겼다. 기다리던 방에서 뺀다(방이 비면 방과 방 코드도 사라진다). 이미 경기가 배정되었으면 할 일이 없다.</summary>
    public void Leave(IGameClient client)
    {
        lock (_gate)
        {
            Room? room = _rooms.RoomOf(client);
            if (room == null)
                return;

            _rooms.Leave(client);
            _logger.LogInformation("{Client} left room {Room}; {Count} rooms", client.Id, room.Id, _rooms.Count);
        }
    }

    /// <summary>
    /// 서버를 끌 때 부른다(배정된 경기는 GameHost.Shutdown 이 끝낸다). 더는 참가를 받지 않고,
    /// 짝을 기다리던 사람들(빠른 대전 대기자, 방을 만든 사람)에 이유를 알리고 로비 연결을 닫는다.
    /// </summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            _stopping = true;
            IReadOnlyList<Room> rooms = _rooms.List();
            int waiting = 0;
            foreach (Room room in rooms)
            {
                _rooms.Remove(room);
                foreach (IGameClient member in room.Members)
                {
                    member.Send(new ErrorMessage { Code = ConnectionErrors.Maintenance });
                    member.Close("server shutdown");
                    waiting++;
                }
            }

            _logger.LogInformation("Matchmaking stopped: closed {Rooms} rooms, {Waiting} waiting connections", rooms.Count, waiting);
        }
    }

    /// <summary>
    /// client 를 방에 넣고, 방이 차면 경기를 배정한다(_gate 안에서). 세션을 만들 수 없으면(세션 수가 다 참) client 를 넣지 않고 거절 사유를 돌려준다.
    /// </summary>
    private Refusal? Enter(Room room, IGameClient client, PlayerProfile player)
    {
        if (room.Members.Count + 1 < Room.Capacity)
        {
            _rooms.Join(room, client, player);
            _logger.LogInformation("{Client} ({Player}) joined room {Room}", client.Id, player, room.Id);
            return null;
        }

        // 먼저 들어온 사람이 Player1 이다(방은 두 자리라 지금 오는 사람이 마지막).
        GameSessionTicket? ticket = _games.TryCreate(room.PlayerOf(room.Members[0]), player);
        if (ticket == null)
        {
            return new Refusal(ConnectionErrors.ServerFull, "no room for a new session");
        }

        _rooms.Join(room, client, player);
        _rooms.Remove(room);
        _logger.LogInformation("Room {Room} assigned to session {Session}", room.Id, ticket.SessionId);
        for (int i = 0; i < room.Members.Count; i++)
        {
            IGameClient member = room.Members[i];
            member.Send(new GameAssignedMessage { SessionId = ticket.SessionId, SessionToken = ticket.TokenOf(i == 0 ? Team.Player1 : Team.Player2) });
            member.Close("game assigned");
        }

        return null;
    }
}
