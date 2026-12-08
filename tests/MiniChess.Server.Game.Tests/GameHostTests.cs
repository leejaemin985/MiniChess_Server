using MiniChess.Core.Common;
using MiniChess.Core.Events;
using MiniChess.Core.Snapshots;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Game.Tests.Support;

namespace MiniChess.Server.Game.Tests;

/// <summary>세션 목록: 세션 수 제한, 서버 종료, 여러 세션이 동시에 도는 경우.</summary>
public class GameHostTests
{
    // 세션 수가 다 차면 새 세션을 만들지 않고, 하나가 끝나면 다시 만들 수 있다.
    [Fact]
    public async Task TryCreate_StopsAtMaxSessions_UntilOneEnds()
    {
        var first = new TestSession(options => options.ReconnectGrace = TimeSpan.Zero, host: options => options.MaxSessions = 2);
        first.Another();

        Assert.Null(first.Host.TryCreate());
        Assert.Equal(2, first.Host.Count);

        first.EnterBoth();
        await first.SeatOf(Team.Player1).LeaveAsync();

        Assert.Equal(1, first.Host.Count);
        Assert.NotNull(first.Host.TryCreate());
    }

    // 서버를 끄면 경기 중인 세션(배치 단계 포함)은 승자 없이 무효 처리되고, 입장을 기다리던 세션은 취소된다.
    // 서버 오류가 아니므로 재현 기록을 남기지 않고, 그 뒤로는 세션을 만들지 않는다.
    [Fact]
    public async Task Shutdown_EndsEverySession_WithoutAWinner()
    {
        TestSession battle = TestSession.Started();
        await battle.PlaceBothAsync();
        TestSession setup = battle.Another().EnterBoth();
        TestSession waiting = battle.Another();
        waiting.Enter(Team.Player1, waiting.P1);

        battle.Host.Shutdown();

        foreach (FakeClient client in battle.Clients.Concat(setup.Clients))
        {
            GameEndedEvent ended = client.Events<GameEndedEvent>().Single();
            Assert.Equal(GameEndReason.Aborted, ended.Reason);
            Assert.Null(ended.Winner);
            Assert.Equal(ConnectionErrors.Maintenance, Assert.IsType<ErrorMessage>(client.Received[^1]).Code);
            Assert.Single(client.Received.OfType<ErrorMessage>());
            Assert.NotNull(client.ClosedWith);
        }

        Assert.Equal(ConnectionErrors.Maintenance, waiting.P1.Last<ErrorMessage>().Code);
        Assert.NotNull(waiting.P1.ClosedWith);
        Assert.Equal(0, battle.Host.Count);
        Assert.Null(battle.Host.TryCreate());
        Assert.DoesNotContain(battle.Logs.Messages, message => message.Contains("replay="));
    }

    // 여러 스레드에서 세션을 동시에 만들고 진행해도 세션끼리 메시지가 섞이지 않고, 다 끝나면 목록이 빈다.
    // 세션마다 넘기는 턴 수를 달리해, 다른 세션의 상태 변화가 섞이면 받은 턴 종료 수가 어긋나게 한다.
    [Fact]
    public async Task ManySessions_RunAtOnce_WithoutMixingUp_AndAllCloseWhenDone()
    {
        const int count = 200;
        var host = new TestSession(host: options => options.MaxSessions = count);
        TestSession[] others = await Task.WhenAll(Enumerable.Range(1, count - 1).Select(_ => Task.Run(host.Another)));
        TestSession[] sessions = others.Prepend(host).ToArray();
        Assert.Equal(count, host.Host.Count);
        Assert.Equal(count, sessions.Select(session => session.Ticket.SessionId).Distinct().Count());
        Assert.Null(host.Host.TryCreate());

        await Task.WhenAll(sessions.Select(session => Task.Run(() => session.EnterBoth().PlaceBothAsync())));

        // 모든 세션의 턴 시간이 한꺼번에 다 되어, 세션마다 턴이 하나씩 넘어간다.
        host.Time.Advance(host.Options.TurnTime);

        await Task.WhenAll(sessions.Select((session, i) => Task.Run(async () =>
        {
            for (int turn = 0; turn < i % 3; turn++)
                await EndTurnAsync(session, requestId: 2 + turn);
            await session.SeatOf(Team.Player1).LeaveAsync();
        })));
        host.Time.Advance(host.Options.ReconnectGrace);

        Assert.Equal(0, host.Host.Count);
        for (int i = 0; i < count; i++)
        {
            foreach (Team team in new[] { Team.Player1, Team.Player2 })
            {
                FakeClient client = sessions[i].ClientOf(team);
                Assert.Equal(team, Assert.Single(client.Received.OfType<MatchStartedMessage>()).YourTeam);
                Assert.Equal(1 + i % 3, client.Events<TurnEndedEvent>().Count);
            }

            // 나간 Player1 의 연결에는 더 보내지 않는다. 남은 Player2 가 끊김 승리로 끝난다.
            FakeClient winner = sessions[i].P2;
            GameEndedEvent ended = winner.Events<GameEndedEvent>().Single();
            Assert.Equal((Team.Player2, GameEndReason.Disconnect), (ended.Winner, ended.Reason));
            Assert.NotNull(winner.ClosedWith);
        }
    }

    /// <summary>지금 턴 팀이 턴을 끝낸다. 성공해야 한다.</summary>
    private static async Task EndTurnAsync(TestSession session, int requestId)
    {
        GameSnapshot snapshot = session.P1.Snapshot;
        Team current = snapshot.CurrentTeam;
        await session.SeatOf(current).HandleAsync(new EndTurnMessage { RequestId = requestId, TurnNumber = snapshot.TurnNumber });
        Assert.True(session.ClientOf(current).Last<CommandResultMessage>().Success);
    }
}
