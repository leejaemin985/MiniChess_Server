using Microsoft.Extensions.Time.Testing;
using MiniChess.Core.Characters.Pieces;
using MiniChess.Core.Common;
using MiniChess.Core.Snapshots;
using MiniChess.Protocol;

namespace MiniChess.Server.Game.Tests.Support;

/// <summary>
/// 가짜 시계로 도는 GameHost 와 그 세션 하나, 두 가짜 연결. 시간은 Time.Advance 로만 흐르고, 타이머 처리는 Advance 안에서 끝난다.
/// </summary>
internal sealed class TestSession
{
    private static readonly string[] Lineup = { ChemistPiece.PieceId, ArcherPiece.PieceId, GardenerPiece.PieceId, ScythePiece.PieceId };

    public TestSession(Action<GameSessionOptions>? configure = null)
    {
        configure?.Invoke(Options);
        Host = new GameHost(Options, Time, Logs);
        Ticket = Host.Create();
    }

    public FakeTimeProvider Time { get; } = new();

    public GameSessionOptions Options { get; } = new();

    public CapturedLogs Logs { get; } = new();

    public GameHost Host { get; }

    public GameSessionTicket Ticket { get; }

    public FakeClient P1 { get; } = new("p1");

    public FakeClient P2 { get; } = new("p2");

    public IReadOnlyList<FakeClient> Clients => new[] { P1, P2 };

    public GameSeat? Seat1 { get; private set; }

    public GameSeat? Seat2 { get; private set; }

    /// <summary>두 좌석이 모두 들어와 경기가 시작된(배치 단계) 세션.</summary>
    public static TestSession Started(Action<GameSessionOptions>? configure = null)
    {
        var session = new TestSession(configure);
        session.Seat1 = session.Enter(Team.Player1, session.P1);
        session.Seat2 = session.Enter(Team.Player2, session.P2);
        return session;
    }

    /// <summary>그 팀의 토큰으로 들어간다. 거절되면 테스트 실패.</summary>
    public GameSeat Enter(Team team, FakeClient client)
    {
        EnterResult result = Host.Enter(Ticket.SessionId, Ticket.TokenOf(team), client);
        Assert.True(result.IsEntered, result.Rejection);
        return result.Seat;
    }

    public FakeClient ClientOf(Team team) => team == Team.Player1 ? P1 : P2;

    public GameSeat SeatOf(Team team) => (team == Team.Player1 ? Seat1 : Seat2) ?? throw new InvalidOperationException("시작하지 않은 세션");

    /// <summary>두 팀 모두 배치한다(요청 번호 1). 배치가 끝나면 전투가 시작된다.</summary>
    public async Task PlaceBothAsync()
    {
        foreach (Team team in new[] { Team.Player1, Team.Player2 })
            await SeatOf(team).HandleAsync(Placement(team, requestId: 1));

        Assert.All(Clients, client => Assert.True(client.Last<CommandResultMessage>().Success));
    }

    /// <summary>그 팀이 받은 스냅샷의 시작 칸 앞쪽부터 정해진 네 캐릭터를 놓는다.</summary>
    public PlaceUnitsMessage Placement(Team team, int requestId)
    {
        GameSnapshot snapshot = ClientOf(team).Snapshot;
        PlayerSnapshot player = snapshot.Players.Single(p => p.Team == team);
        return new PlaceUnitsMessage
        {
            RequestId = requestId,
            TurnNumber = snapshot.TurnNumber,
            Placements = player.SpawnCells.Take(Lineup.Length)
                .Select((cell, i) => new PlacementEntry { CharacterId = Lineup[i], Position = cell })
                .ToList(),
        };
    }
}
