using System.Diagnostics.CodeAnalysis;
using MiniChess.Core.Common;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;

namespace MiniChess.Server.Game;

/// <summary>세션 좌석에 앉은 연결 하나의 손잡이. 연결을 받은 쪽이 그 연결의 명령과 끊김을 이것으로 세션에 넘긴다.</summary>
public sealed class GameSeat
{
    private readonly GameSession _session;
    private readonly IGameClient _client;

    internal GameSeat(GameSession session, IGameClient client, Team team)
    {
        _session = session;
        _client = client;
        Team = team;
    }

    public string SessionId => _session.Id;

    public Team Team { get; }

    public Task HandleAsync(CommandMessage command) => _session.HandleAsync(_client, command);

    /// <summary>재동기화 요청(ResyncMessage): 경기 상태 전체를 다시 보낸다.</summary>
    public Task ResyncAsync() => _session.ResyncAsync(_client);

    /// <summary>연결이 끊겼다. 같은 연결로 여러 번 불러도 한 번만 처리된다.</summary>
    public Task LeaveAsync() => _session.LeaveAsync(_client);
}

/// <summary>입장 결과: 들어갔으면 좌석, 아니면 거절(ConnectionErrors.EntryDenied).</summary>
public sealed class EnterResult
{
    private EnterResult(GameSeat? seat, Refusal? rejection)
    {
        Seat = seat;
        Rejection = rejection;
    }

    public GameSeat? Seat { get; }

    public Refusal? Rejection { get; }

    [MemberNotNullWhen(true, nameof(Seat))]
    [MemberNotNullWhen(false, nameof(Rejection))]
    public bool IsEntered => Seat != null;

    internal static EnterResult Entered(GameSeat seat) => new(seat, null);

    internal static EnterResult Denied(string detail) => new(null, new Refusal(ConnectionErrors.EntryDenied, detail));
}

/// <summary>새 세션의 Id 와 좌석별 토큰. 세션을 만든 쪽이 각 플레이어에게 자기 좌석의 토큰만 건넨다. 값은 로그에 남기지 않는다.</summary>
public sealed class GameSessionTicket
{
    internal GameSessionTicket(string sessionId, string player1Token, string player2Token)
    {
        SessionId = sessionId;
        Player1Token = player1Token;
        Player2Token = player2Token;
    }

    public string SessionId { get; }

    public string Player1Token { get; }

    public string Player2Token { get; }

    public string TokenOf(Team team) => team == Team.Player1 ? Player1Token : Player2Token;

    public override string ToString() => $"session {SessionId}";
}

/// <summary>진행 중인 경기의 좌석 하나에 들어갈 세션 Id 와 지금 좌석 토큰(경기 다시 들어가기, GameHost.SeatOf). 토큰 값은 로그에 남기지 않는다.</summary>
public sealed class SeatTicket
{
    internal SeatTicket(string sessionId, string token)
    {
        SessionId = sessionId;
        Token = token;
    }

    public string SessionId { get; }

    public string Token { get; }

    public override string ToString() => $"session {SessionId}";
}
