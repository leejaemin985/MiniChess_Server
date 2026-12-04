using MiniChess.Core.Common;
using MiniChess.Core.Controller;
using MiniChess.Core.Events;
using MiniChess.Protocol;
using MiniChess.Server.Matches;

namespace MiniChess.Server.Tests;

/// <summary>재현 기록(MatchRecord)을 다시 진행하면 기록한 경기와 같은 경기가 되는지 본다.</summary>
public class MatchRecordTests
{
    private const long Seed = 20261204;

    // 배치, 턴 종료, 연결 끊김을 기록대로 다시 진행하면 같은 상태가 된다(서버가 시간 초과로 대신 낸 배치와 턴 종료도 같은 명령으로 기록된다).
    // 턴을 여러 번 넘겨 토큰(시드로 위치가 정해진다)이 나오게 한다.
    [Fact]
    public void Replay_ReproducesTheRecordedMatch()
    {
        (GameController game, MatchRecord record) = PlayRecordedMatch();

        GameController replayed = MatchRecord.Replay(record.ToJson(), OnlineMatch.Create);

        Assert.True(game.State.IsGameOver);
        Assert.Equal(game.State.Events.Count, replayed.State.Events.Count);
        foreach (Team viewer in new[] { Team.Player1, Team.Player2 })
            Assert.Equal(View(game, viewer), View(replayed, viewer));
    }

    // 기록의 시드로 경기를 만든다. 다른 시드로 다시 진행하면 토큰 위치가 달라진다.
    [Fact]
    public void Replay_UsesTheRecordedSeed()
    {
        (GameController game, MatchRecord record) = PlayRecordedMatch();
        string otherSeed = record.ToJson().Replace($"\"Seed\":{Seed}", $"\"Seed\":{Seed + 1}");

        GameController replayed = MatchRecord.Replay(otherSeed, OnlineMatch.Create);

        Assert.NotEqual(View(game, Team.Player1), View(replayed, Team.Player1));
    }

    private static (GameController Game, MatchRecord Record) PlayRecordedMatch()
    {
        GameController game = OnlineMatch.Create(Seed);
        var record = new MatchRecord(Seed);
        var placementRandom = new SeededRandomSource(1);

        foreach (Team team in new[] { Team.Player1, Team.Player2 })
        {
            PlaceUnitsRequest placement = OnlineMatch.RandomPlacement(game, team, placementRandom);
            Run(game, record, team, new PlaceUnitsMessage
            {
                TurnNumber = game.State.TurnNumber,
                Placements = placement.Placements.Select(p => new PlacementEntry { CharacterId = p.CharacterId, Position = p.Position }).ToList(),
            });
        }

        for (int i = 0; i < 12; i++)
        {
            Team current = game.State.CurrentTeam;
            Team other = current == Team.Player1 ? Team.Player2 : Team.Player1;

            // 실패한 명령은 기록하지 않는다(상태를 바꾸지 않는다)
            Assert.False(CommandExecutor.Execute(game, other, new EndTurnMessage { TurnNumber = game.State.TurnNumber }).Success);

            Run(game, record, current, new EndTurnMessage { TurnNumber = game.State.TurnNumber });
        }

        Assert.Contains(game.State.Events.All, e => e is TokenSpawnedEvent);
        Run(game, record, Team.Player2, null);
        return (game, record);
    }

    /// <summary>기록 한 건(command 가 null 이면 연결 끊김)을 서버처럼 MatchRecord.Run 으로 실행하고 기록한다.</summary>
    private static void Run(GameController game, MatchRecord record, Team team, CommandMessage? command)
    {
        Assert.True(MatchRecord.Run(game, team, command).Success);
        record.Add(team, command);
    }

    private static string View(GameController game, Team viewer)
    {
        return ProtocolJson.Encode(new StateUpdateMessage { Snapshot = game.GetSnapshot(viewer) });
    }
}
