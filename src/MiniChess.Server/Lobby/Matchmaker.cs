using MiniChess.Core.Common;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Game;

namespace MiniChess.Server.Lobby;

/// <summary>
/// 대기방 규칙. 참가 방식(MatchMode)대로 방(RoomRegistry)에 넣고, 방이 바뀔 때마다 방에 있는 사람에게 방 상태(RoomStateMessage)를 보낸다.
///   - 참가하는 플레이어(닉네임, PlayerId)는 부르는 쪽(LobbyEntry)이 로그인한 계정으로 정해 넘긴다. 방 복귀는 그 자리의 계정만 할 수 있고, 돌아올 때 계정의 지금 닉네임으로 바꾼다.
///   - 빠른 입장: 들어갈 수 있는 방 중 가장 오래된 곳에 들어가고, 없으면 방을 만든다. 방 만들기: 새 방을 만든다. 방 입장: 그 Id 의 방에 들어간다.
///   - 새 사람이 들어오면 모두의 준비가 풀린다. 두 사람이 모두 방에 있고 준비하면 인게임 세션을 만들어(GameHost.TryCreate)
///     자리마다 좌석 토큰을 담은 경기 배정(GameAssignedMessage)을 보내고 로비 연결을 닫는다. 첫 자리가 Player1 이다. 자리와 방은 남는다.
///   - 세션 수가 다 차서 세션을 만들 수 없으면 준비를 마친 방은 서버 자리 대기열(RoomRegistry.SessionQueue)에 준비를 마친 순서대로 서고,
///     방 상태로 순번을 받는다. 다른 세션이 끝나면 맨 앞부터 시작한다. 준비를 풀거나 나가면 대기열에서 빠지고 뒤의 방들의 순번이 당겨진다.
///     기다리는 시간에 제한은 없고 아무도 거절하지 않는다.
///   - 경기가 끝나면(GameHost.SessionEnded, 취소 포함) 자리 주인이 방 토큰으로 돌아온다(ReturnToRoom). LobbyOptions.ReturnTimeout 안에 돌아오지 않은 자리는 비운다.
///   - 경기 다시 들어가기(Rejoin): 그 계정이 앉은 진행 중인 경기(GameHost.SeatOf)의 방 자리에 붙여 방 상태(방 토큰)를 보내고, 이어서 지금 좌석 토큰으로 경기 배정을 보낸다.
///   - 방에 있는 연결이 끊기면 그 자리를 비운다(대기방에는 재접속 유예가 없다). 자리가 모두 빠진 방은 사라진다.
///   - 한 계정은 한 곳에서만 로그인한다. 같은 계정이 다른 곳에서 로그인하면 방에 붙어 있던 그 계정의 연결을 LoggedInElsewhere 로 닫고 자리를 비운다(SignOut).
///     경기 중인 자리는 그대로 두고, 새 로그인이 경기 다시 들어가기로 이어받는다.
///   - 방 목록(ListRooms)은 방마다 Id, 인원, 상태만 내준다. 고른 방에는 방 입장으로 들어온다.
/// 모든 처리를 잠금 하나로 차례로 한다. 잠금 안에서는 세션 생성과 보내기 큐에 넣기만 하고 네트워크를 기다리지 않는다.
/// 경기 종료 알림은 끝나는 세션의 잠금 안에서 오므로, 잠금 순서는 세션 → 이 잠금 → GameHost 다(이 잠금 안에서 세션을 부르지 않는다).
/// 연결은 IGameClient 로만 다룬다(누가 연결을 받는지 모른다).
/// </summary>
public sealed class Matchmaker
{
    private readonly object _gate = new();
    private readonly RoomRegistry _rooms = new();
    private readonly GameHost _games;
    private readonly LobbyOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<Matchmaker> _logger;

    /// <summary>서버를 끄는 중이다(_gate 안에서만 쓴다). 더는 참가를 받지 않는다.</summary>
    private bool _stopping;

    public Matchmaker(GameHost games, LobbyOptions options, TimeProvider time, ILogger<Matchmaker> logger)
    {
        _games = games;
        _options = options;
        _time = time;
        _logger = logger;
        games.SessionEnded += OnSessionEnded;
    }

    /// <summary>지금 있는 대기방 수(경기 중인 방 포함).</summary>
    public int RoomCount
    {
        get
        {
            lock (_gate)
                return _rooms.Count;
        }
    }

    /// <summary>
    /// 방 목록(HTTP GET /rooms 의 답). 들어갈 수 있는 방(Room.CanEnter)이 먼저, 그 안에서는 오래된 방이 먼저이고 LobbyOptions.RoomListLimit 개까지 싣는다.
    /// 누구나 보는 목록이라 방마다 Id, 인원, 상태만 싣는다(닉네임은 싣지 않는다).
    /// </summary>
    public RoomListResponse ListRooms()
    {
        lock (_gate)
        {
            return new RoomListResponse
            {
                Rooms = _rooms.List()
                    .OrderByDescending(room => room.CanEnter)
                    .Take(_options.RoomListLimit)
                    .Select(room => new RoomSummary
                    {
                        RoomId = room.Id, MemberCount = room.Seats.Count, Capacity = Room.Capacity, Playing = room.IsPlaying, CanEnter = room.CanEnter,
                    })
                    .ToList(),
            };
        }
    }

    /// <summary>
    /// 참가 메시지의 방식대로 player 를 방에 넣는다(방 복귀면 그 자리에 다시 붙이고, 경기 다시 들어가기면 그 경기를 배정한다). 들어갈 수 없으면 거절 사유를 돌려준다(방에 넣지 않는다).
    /// player 는 로그인한 계정이다(접속 토큰 확인은 부르는 쪽이 잠금 밖에서 한다). 방 Id 는 대소문자를 무시한다.
    /// </summary>
    public Refusal? Join(IGameClient client, JoinMatchMessage join, PlayerProfile player)
    {
        // 진행 중인 경기의 좌석 찾기는 세션 잠금을 잡으므로 이 잠금 밖에서 한다(잠금 순서는 세션 → 이 잠금).
        SeatTicket? ongoing = join.Mode == MatchMode.Rejoin ? _games.SeatOf(player.PlayerId) : null;
        lock (_gate)
        {
            if (_stopping)
                return new Refusal(ConnectionErrors.Maintenance, "server stopping");

            switch (join.Mode)
            {
                case MatchMode.Quick:
                    Room? open = _rooms.FindEnterable();
                    if (open == null)
                        Open(client, player, "quick entry");
                    else
                        Enter(open, client, player);
                    return null;

                case MatchMode.CreateRoom:
                    Open(client, player, "create");
                    return null;

                case MatchMode.JoinRoom:
                    Room? room = _rooms.Find(RoomIds.Normalize(join.RoomId));
                    if (room == null)
                        return new Refusal(ConnectionErrors.RoomNotFound, "no room with the id");
                    if (!room.CanEnter)
                        return new Refusal(ConnectionErrors.RoomFull, room.IsPlaying ? $"room {room.Id} is in a game" : $"room {room.Id} is full");

                    Enter(room, client, player);
                    return null;

                case MatchMode.ReturnToRoom:
                    return Return(client, join, player);

                case MatchMode.Rejoin:
                    return Rejoin(client, ongoing, player);

                default:
                    return new Refusal(ConnectionErrors.UpdateRequired, $"unknown match mode {join.Mode}");
            }
        }
    }

    /// <summary>
    /// 방에서 준비하거나 준비를 푼다. 방에 없거나 경기 중이면 무시한다. 두 사람이 모두 준비했으면 경기를 배정하고, 서버 자리가 없으면 대기열에 세운다.
    /// 서버 자리를 기다리던 방이 준비를 풀면 대기열에서 빠진다(뒤의 방들은 한 칸씩 앞으로).
    /// </summary>
    public void SetReady(IGameClient client, bool ready)
    {
        lock (_gate)
        {
            Room? room = _rooms.RoomOf(client);
            RoomSeat? seat = room?.SeatOf(client);
            if (room == null || seat == null || room.IsPlaying || seat.Ready == ready)
                return;

            seat.Ready = ready;
            bool leftQueue = !ready && _rooms.Unqueue(room);
            SendState(room);
            if (leftQueue)
                SendQueueStates();
            TryStart(room);
        }
    }

    /// <summary>
    /// 로비 연결이 끊겼다. 그 자리를 비운다(방이 비면 방도 사라진다). 서버 자리를 기다리던 방이면 대기열에서 빠진다.
    /// 경기가 배정되어 이미 자리에서 떨어진 연결이면 할 일이 없다.
    /// </summary>
    public void Leave(IGameClient client)
    {
        lock (_gate)
        {
            Room? room = _rooms.RoomOf(client);
            RoomSeat? seat = room?.SeatOf(client);
            if (room == null || seat == null)
                return;

            bool leftQueue = _rooms.Unqueue(room);
            bool gone = _rooms.Vacate(room, seat);
            _logger.LogInformation("{Client} ({Player}) left room {Room}; {Count} rooms", client.Id, seat.Player, room.Id, _rooms.Count);
            if (!gone)
                SendState(room);
            if (leftQueue)
                SendQueueStates();
        }
    }

    /// <summary>
    /// 그 계정(PlayerId)이 다른 곳에서 로그인했다(한 계정은 한 곳에서만). 방에 붙어 있는 그 계정의 로비 연결에 LoggedInElsewhere 를 알리고 닫으며 자리를 비운다.
    /// 경기 중이라 로비 연결이 없는 자리는 그대로 둔다(경기 연결은 GameHost.SignOut 이 닫고, 새 로그인이 경기 다시 들어가기로 이 자리를 이어받는다.
    /// 이어받지 않으면 앞 기기는 무효가 된 접속 토큰으로 돌아오지 못하고, 경기 뒤 복귀 시간이 지나면 비워진다).
    /// </summary>
    public void SignOut(string playerId)
    {
        lock (_gate)
        {
            var signedIn = _rooms.List()
                .SelectMany(room => room.Seats.Where(seat => seat.Player.PlayerId == playerId && seat.InRoom).Select(seat => (Room: room, Seat: seat)))
                .ToList();
            bool leftQueue = false;
            foreach ((Room room, RoomSeat seat) in signedIn)
            {
                IGameClient client = seat.Client!;
                client.Send(new ErrorMessage { Code = ConnectionErrors.LoggedInElsewhere });
                client.Close("logged in elsewhere");
                leftQueue |= _rooms.Unqueue(room);
                bool gone = _rooms.Vacate(room, seat);
                _logger.LogInformation("{Client} ({Player}) signed out of room {Room}: logged in elsewhere; {Count} rooms", client.Id, seat.Player, room.Id, _rooms.Count);
                if (!gone)
                    SendState(room);
            }

            if (leftQueue)
                SendQueueStates();
        }
    }

    /// <summary>
    /// 서버를 끌 때 부른다(배정된 경기는 GameHost.Shutdown 이 끝낸다). 더는 참가를 받지 않고, 방을 모두 없애며
    /// 방에 있던 연결에는 이유를 알리고 닫는다.
    /// </summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            _stopping = true;
            IReadOnlyList<Room> rooms = _rooms.List();
            int closed = 0;
            foreach (Room room in rooms)
            {
                IGameClient[] clients = room.Seats.Select(seat => seat.Client).OfType<IGameClient>().ToArray();
                _rooms.Remove(room);
                foreach (IGameClient client in clients)
                {
                    client.Send(new ErrorMessage { Code = ConnectionErrors.Maintenance });
                    client.Close("server shutdown");
                    closed++;
                }
            }

            _logger.LogInformation("Rooms stopped: closed {Rooms} rooms, {Waiting} connections in them", rooms.Count, closed);
        }
    }

    /// <summary>client 가 첫 자리에 앉은 새 방을 만든다(_gate 안에서).</summary>
    private void Open(IGameClient client, PlayerProfile player, string how)
    {
        Room room = _rooms.Open(client, player, _time.GetUtcNow());
        _logger.LogInformation("{Client} ({Player}) opened room {Room} ({How}); {Count} rooms", client.Id, player, room.Id, how, _rooms.Count);
        SendState(room);
    }

    /// <summary>client 를 방의 새 자리에 앉힌다(_gate 안에서). 바뀐 상대를 보고 다시 준비하도록 모두의 준비를 푼다.</summary>
    private void Enter(Room room, IGameClient client, PlayerProfile player)
    {
        _rooms.Enter(room, client, player);
        foreach (RoomSeat seat in room.Seats)
            seat.Ready = false;
        _logger.LogInformation("{Client} ({Player}) entered room {Room}", client.Id, player, room.Id);
        SendState(room);
    }

    /// <summary>
    /// 방 토큰의 자리에 client 를 다시 붙인다(_gate 안에서). 그 자리에 들어갔던 계정(PlayerId)이어야 하고, 자리의 닉네임은 계정의 지금 닉네임으로 바꾼다.
    /// 그 자리에 앞 연결이 남아 있으면 넘겨받고 앞 연결을 닫는다.
    /// </summary>
    private Refusal? Return(IGameClient client, JoinMatchMessage join, PlayerProfile player)
    {
        Room? room = _rooms.Find(RoomIds.Normalize(join.RoomId));
        if (room == null)
            return new Refusal(ConnectionErrors.RoomNotFound, "no room to return to");

        RoomSeat? seat = room.Seats.FirstOrDefault(candidate => candidate.Token.Matches(join.RoomToken));
        if (seat == null)
            return new Refusal(ConnectionErrors.RoomNotFound, $"no seat in room {room.Id} for the token");
        if (seat.Player.PlayerId != player.PlayerId)
            return new Refusal(ConnectionErrors.RoomNotFound, $"seat in room {room.Id} belongs to {seat.Player}, not {player}");

        IGameClient? previous = _rooms.Attach(room, seat, client);
        seat.Player = player;
        seat.ReturnBy = null;
        previous?.Close("replaced by a new connection");
        _logger.LogInformation("{Client} ({Player}) returned to room {Room}", client.Id, seat.Player, room.Id);
        SendState(room);
        return null;
    }

    /// <summary>
    /// 경기 다시 들어가기(_gate 안에서): 그 계정이 앉은 진행 중인 경기(ongoing, 잠금 밖에서 찾음)의 방에서 그 계정의 자리에 client 를 붙여 방 상태(방 토큰)를 보내고,
    /// 이어서 지금 좌석 토큰으로 경기 배정을 보낸 뒤 로비 연결을 닫는다(자리는 남는다. Assign 과 같은 끝). 자리의 닉네임은 계정의 지금 닉네임으로 바꾼다.
    /// 진행 중인 경기가 없거나 그 경기의 방에 그 계정의 자리가 없으면(찾은 뒤 경기가 끝남) RoomNotFound.
    /// </summary>
    private Refusal? Rejoin(IGameClient client, SeatTicket? ongoing, PlayerProfile player)
    {
        if (ongoing == null)
            return new Refusal(ConnectionErrors.RoomNotFound, "no match in progress");

        Room? room = _rooms.RoomOfSession(ongoing.SessionId);
        RoomSeat? seat = room?.Seats.FirstOrDefault(candidate => candidate.Player.PlayerId == player.PlayerId);
        if (room == null || seat == null)
            return new Refusal(ConnectionErrors.RoomNotFound, $"no room seat for {ongoing}");

        IGameClient? previous = _rooms.Attach(room, seat, client);
        seat.Player = player;
        previous?.Close("replaced by a new connection");
        _logger.LogInformation("{Client} ({Player}) rejoined {Session} of room {Room}", client.Id, player, ongoing, room.Id);
        SendState(room);
        _rooms.Detach(seat);
        client.Send(new GameAssignedMessage { SessionId = ongoing.SessionId, SessionToken = ongoing.Token });
        client.Close("game assigned");
        return null;
    }

    /// <summary>
    /// 방의 두 사람이 모두 준비했으면 경기를 배정한다(_gate 안에서). 서버 자리 대기열에 먼저 선 방이 있거나 세션을 만들 수 없으면(세션 수가 다 참)
    /// 대기열 맨 뒤에 세우고 순번을 알린다. 다른 세션이 끝나면 대기열 맨 앞부터 시작한다(StartQueued).
    /// </summary>
    private void TryStart(Room room)
    {
        if (!room.IsReadyToStart || _rooms.QueuePositionOf(room) > 0)
            return;
        if (_rooms.SessionQueue.Count == 0 && Assign(room))
            return;

        _rooms.Enqueue(room);
        _logger.LogWarning("Room {Room} is ready but no session is free; queued at {Position}", room.Id, _rooms.QueuePositionOf(room));
        SendState(room);
    }

    /// <summary>서버 자리 대기열 맨 앞부터 세션이 만들어지는 만큼 경기를 배정하고(_gate 안에서), 남은 방들에 바뀐 순번을 알린다.</summary>
    private void StartQueued()
    {
        bool moved = false;
        while (_rooms.SessionQueue.Count > 0)
        {
            // 준비를 풀거나 나가면 대기열에서 빠지므로 맨 앞은 늘 준비를 마친 방이다. 아니면 배정하지 않고 뺀다.
            Room head = _rooms.SessionQueue[0];
            if (head.IsReadyToStart && !Assign(head))
                break;

            _rooms.Unqueue(head);
            moved = true;
        }

        if (moved)
            SendQueueStates();
    }

    /// <summary>
    /// 세션을 만들어 방에 경기를 배정한다(_gate 안에서, 두 사람이 모두 준비한 방): 준비를 풀고, 자리마다 좌석 토큰을 보내고 로비 연결을 닫는다(자리는 남는다).
    /// 세션을 만들 수 없으면(세션 수가 다 참, 서버 종료 중) 아무것도 바꾸지 않고 false.
    /// </summary>
    private bool Assign(Room room)
    {
        GameSessionTicket? ticket = _games.TryCreate(room.Seats[0].Player, room.Seats[1].Player);
        if (ticket == null)
            return false;

        _rooms.StartSession(room, ticket.SessionId);
        _logger.LogInformation("Room {Room} assigned to session {Session}", room.Id, ticket.SessionId);
        for (int i = 0; i < room.Seats.Count; i++)
        {
            RoomSeat seat = room.Seats[i];
            IGameClient client = seat.Client!;
            seat.Ready = false;
            _rooms.Detach(seat);
            client.Send(new GameAssignedMessage { SessionId = ticket.SessionId, SessionToken = ticket.TokenOf(i == 0 ? Team.Player1 : Team.Player2) });
            client.Close("game assigned");
        }

        return true;
    }

    /// <summary>
    /// 세션이 끝났다(끝나는 세션의 잠금 안에서 온다). 그 세션의 방은 자리 주인이 돌아오기를 기다리고, 시간이 지나면 돌아오지 않은 자리를 비운다.
    /// 세션 자리가 났으므로 서버 자리 대기열 맨 앞부터 시작한다.
    /// </summary>
    private void OnSessionEnded(string sessionId)
    {
        lock (_gate)
        {
            if (_stopping)
                return;

            Room? room = _rooms.RoomOfSession(sessionId);
            if (room != null)
            {
                _rooms.EndSession(room);
                DateTimeOffset returnBy = _time.GetUtcNow() + _options.ReturnTimeout;
                foreach (RoomSeat seat in room.Seats.Where(seat => !seat.InRoom))
                    seat.ReturnBy = returnBy;
                room.ReturnTimer?.Dispose();
                room.ReturnTimer = _time.CreateTimer(_ => VacateUnreturned(room), null, _options.ReturnTimeout, Timeout.InfiniteTimeSpan);
                _logger.LogInformation("Session {Session} ended; room {Room} waits for its players", sessionId, room.Id);
                SendState(room);
            }

            StartQueued();
        }
    }

    /// <summary>복귀 시간이 지났다(타이머 스레드). 아직 돌아오지 않은 자리를 비운다.</summary>
    private void VacateUnreturned(Room room)
    {
        lock (_gate)
        {
            if (_rooms.Find(room.Id) != room)
                return;

            DateTimeOffset now = _time.GetUtcNow();
            RoomSeat[] late = room.Seats.Where(seat => !seat.InRoom && seat.ReturnBy <= now).ToArray();
            if (late.Length == 0)
                return;

            bool gone = false;
            foreach (RoomSeat seat in late)
            {
                gone = _rooms.Vacate(room, seat);
                _logger.LogInformation("{Player} did not return to room {Room}; seat freed", seat.Player, room.Id);
            }

            if (!gone)
                SendState(room);
        }
    }

    /// <summary>서버 자리를 기다리는 방마다 방 상태(바뀐 순번)를 보낸다(_gate 안에서). 대기열에서 방이 빠지면 뒤의 방들의 순번이 당겨진다.</summary>
    private void SendQueueStates()
    {
        foreach (Room queued in _rooms.SessionQueue)
            SendState(queued);
    }

    /// <summary>방에 있는 사람마다 그 사람 시점의 방 상태(자기 자리와 방 토큰, 서버 자리 대기 순번)를 보낸다(_gate 안에서).</summary>
    private void SendState(Room room)
    {
        List<RoomMember> members = room.Seats
            .Select(seat => new RoomMember { Nickname = seat.Player.Nickname, PlayerId = seat.Player.PlayerId, Ready = seat.Ready, InRoom = seat.InRoom })
            .ToList();
        int queuePosition = _rooms.QueuePositionOf(room);
        for (int i = 0; i < room.Seats.Count; i++)
        {
            RoomSeat seat = room.Seats[i];
            seat.Client?.Send(new RoomStateMessage
            {
                RoomId = room.Id, RoomToken = seat.Token.Value, Members = members, YourIndex = i, SessionQueuePosition = queuePosition,
            });
        }
    }
}
