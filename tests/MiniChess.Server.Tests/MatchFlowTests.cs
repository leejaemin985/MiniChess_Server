using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MiniChess.Core.Controller;
using MiniChess.Core.Snapshots;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Protocol.Requests;
using MiniChess.Server.Entry;
using MiniChess.Server.Tests.Support;
using static MiniChess.Server.Tests.Support.MatchSteps;

namespace MiniChess.Server.Tests;

/// <summary>
/// 실제 WebSocket 으로 로비에서 짝지은 두 클라이언트의 경기 흐름: 명령과 결과, 요청 번호, 숨김 규칙, 잘못된 입력, 무응답 연결, 끊김, 서버 종료.
/// 세션의 시간 초과, 재접속, 코어 예외 처리는 MiniChess.Server.Game.Tests 가 소켓 없이 본다.
/// </summary>
public class MatchFlowTests : IClassFixture<ServerFactory>
{
    private readonly ServerFactory _server;

    public MatchFlowTests(ServerFactory server)
    {
        _server = server;
    }

    [Fact]
    public async Task TwoPlayers_Join_Place_EndTurn_ThenDisconnectEndsGame()
    {
        var (a, b, aStart, bStart) = await StartMatchAsync(_server);
        await using var _a = a;
        await using var _b = b;

        // 배치: 각자 자기 시작 칸 4곳에 놓는다(동시 제출).
        await a.SendAsync(Placement(aStart, requestId: 1));
        await b.SendAsync(Placement(bStart, requestId: 1));
        Assert.True((await a.NextAsync("CommandResult")).GetProperty("Success").GetBoolean());
        Assert.True((await b.NextAsync("CommandResult")).GetProperty("Success").GetBoolean());

        // 두 팀 배치가 끝나면 전투가 시작되고, 턴 남은 시간이 온다.
        JsonElement turnStarted = await a.NextEventAsync("TurnStartedEvent");
        await b.NextEventAsync("TurnStartedEvent");
        Assert.InRange(a.LatestUpdate!.Value.GetProperty("TurnTimeLeftMs").GetInt32(), 1, OnlineMatch.TurnTimeSeconds * 1000);
        int turnNumber = turnStarted.GetProperty("TurnNumber").GetInt32();
        bool aFirst = turnStarted.GetProperty("Team").GetString() == aStart.GetProperty("YourTeam").GetString();
        TestClient active = aFirst ? a : b;
        TestClient waiting = aFirst ? b : a;
        string activeTeam = turnStarted.GetProperty("Team").GetString()!;

        // 남의 턴에 턴 종료 → 거절, 자기 턴에 턴 종료 → 성공 + 양쪽에 이벤트.
        await waiting.SendAsync(new EndTurnMessage { RequestId = 2, TurnNumber = turnNumber });
        JsonElement rejected = await waiting.NextAsync("CommandResult");
        Assert.False(rejected.GetProperty("Success").GetBoolean());
        Assert.Equal("NotYourTurn", rejected.GetProperty("Reason").GetString());

        await active.SendAsync(new EndTurnMessage { RequestId = 2, TurnNumber = turnNumber });
        Assert.True((await active.NextAsync("CommandResult")).GetProperty("Success").GetBoolean());
        await active.NextEventAsync("TurnEndedEvent");
        await waiting.NextEventAsync("TurnEndedEvent");

        // 같은 요청 번호를 다시 보내면 실행하지 않고 저장해 둔 결과를 다시 보낸다. 다음 번호는 처리된다.
        await active.SendAsync(new EndTurnMessage { RequestId = 2, TurnNumber = turnNumber + 1 });
        JsonElement resent = await active.NextAsync("CommandResult");
        Assert.Equal(2, resent.GetProperty("RequestId").GetInt32());
        Assert.True(resent.GetProperty("Success").GetBoolean());
        await active.SendAsync(new EndTurnMessage { RequestId = 3, TurnNumber = turnNumber });
        JsonElement stale = await active.NextAsync("CommandResult");
        Assert.Equal(3, stale.GetProperty("RequestId").GetInt32());
        Assert.Equal(RequestFailures.StaleTurn, stale.GetProperty("Reason").GetString());

        // 받은 스냅샷으로 경기를 다시 만들 수 있고, 턴 번호가 서버를 따라간다.
        Assert.False(aStart.TryGetProperty("Seed", out _));
        GameSnapshot snapshot = ReadSnapshot(a.LatestUpdate!.Value);
        Assert.Equal(turnNumber + 1, snapshot.TurnNumber);
        var restored = OnlineMatch.Restore(OnlineMatch.CreateConfig(), snapshot);
        Assert.Equal(8, restored.State.AllUnits().Count(unit => unit.IsOnBoard));

        // 기다리던 쪽이 끊기면 턴을 가진 쪽 승리로 끝난다.
        await waiting.DisposeAsync();
        JsonElement ended = await active.NextEventAsync("GameEndedEvent");
        Assert.Equal(activeTeam, ended.GetProperty("Winner").GetString());
        Assert.Equal("Disconnect", ended.GetProperty("Reason").GetString());
    }

    // 숨김 규칙이 실제 전송에도 적용되는지: 상대 배치는 전투 전까지, 덫은 상대에게 위치 없이 스킬 사용만 간다.
    [Fact]
    public async Task OpponentPlacementAndTrap_AreNotSentToOpponent()
    {
        var (a, b, aStart, bStart) = await StartMatchAsync(_server);
        await using var _a = a;
        await using var _b = b;

        await a.SendAsync(Placement(aStart, requestId: 1));
        await a.NextAsync("CommandResult");
        JsonElement bView = (await NextUpdateWithAsync(b, "UnitsPlacedEvent")).GetProperty("Snapshot");
        Assert.Empty(bView.GetProperty("Units").EnumerateArray());

        await b.SendAsync(Placement(bStart, requestId: 1));
        await b.NextAsync("CommandResult");
        JsonElement turnStarted = await a.NextEventAsync("TurnStartedEvent");
        await b.NextEventAsync("TurnStartedEvent");
        Assert.Equal(8, b.LatestUpdate!.Value.GetProperty("Snapshot").GetProperty("Units").GetArrayLength());

        bool aFirst = turnStarted.GetProperty("Team").GetString() == aStart.GetProperty("YourTeam").GetString();
        TestClient active = aFirst ? a : b;
        TestClient waiting = aFirst ? b : a;
        JsonElement result = await UseTrapAsync(active, turnStarted, aFirst ? aStart : bStart);
        Assert.True(result.GetProperty("Success").GetBoolean(), result.GetProperty("Reason").GetString());

        JsonElement mine = await NextUpdateWithAsync(active, "SkillUsedEvent");
        JsonElement theirs = await NextUpdateWithAsync(waiting, "SkillUsedEvent");
        Assert.Contains("CellEffectPlacedEvent", EventTypesOf(mine));
        Assert.Equal(new[] { "SkillUsedEvent" }, EventTypesOf(theirs));
        Assert.Empty(theirs.GetProperty("Events")[0].GetProperty("Payload").GetProperty("Targets").EnumerateArray());
        Assert.Single(mine.GetProperty("Snapshot").GetProperty("CellEffects").EnumerateArray());
        Assert.Empty(theirs.GetProperty("Snapshot").GetProperty("CellEffects").EnumerateArray());
    }

    // 잘못된 메시지는 그 메시지만 거절하고, 세션과 연결은 계속 동작한다.
    [Theory]
    [InlineData("{\"Type\":\"Move\",\"Payload\":{\"Destination\":{}}}")]
    [InlineData("{\"Type\":\"UseSkill\",\"Payload\":{\"Rotation\":7}}")]
    [InlineData("{\"Type\":\"Move\",\"Payload\":{\"UnitId\":\"x\"}}")]
    [InlineData("not json")]
    public async Task MalformedMessage_IsRejected_AndTheMatchGoesOn(string malformed)
    {
        var (a, b, aStart, bStart) = await StartMatchAsync(_server);
        await using var _a = a;
        await using var _b = b;

        await a.SendRawAsync(malformed);
        Assert.Equal(ConnectionErrors.InvalidMessage, await a.NextErrorAsync());

        await a.SendAsync(Placement(aStart, requestId: 1));
        Assert.True((await a.NextAsync("CommandResult")).GetProperty("Success").GetBoolean());
        await b.SendAsync(Placement(bStart, requestId: 1));
        Assert.True((await b.NextAsync("CommandResult")).GetProperty("Success").GetBoolean());
    }

    // 아무것도 보내지 않는(반쯤 끊긴) 연결은 제한 시간 뒤 끊긴 것으로 보고, 전투 중이면 상대가 이긴다.
    [Fact]
    public async Task SilentConnection_TimesOut_AndOpponentWins()
    {
        var server = _server.With(server: options => options.ConnectionTimeout = TimeSpan.FromMilliseconds(600));
        var (a, b, aStart, bStart) = await StartMatchAsync(server);
        await using var _a = a;
        await using var _b = b;
        using var keepAlive = new CancellationTokenSource();
        Task pinging = b.PingUntilAsync(TimeSpan.FromMilliseconds(150), keepAlive.Token);
        await a.SendAsync(Placement(aStart, requestId: 1));
        await b.SendAsync(Placement(bStart, requestId: 1));
        await b.NextEventAsync("TurnStartedEvent");

        JsonElement ended = await b.NextEventAsync("GameEndedEvent");

        keepAlive.Cancel();
        await pinging;
        Assert.Equal(bStart.GetProperty("YourTeam").GetString(), ended.GetProperty("Winner").GetString());
        Assert.Equal("Disconnect", ended.GetProperty("Reason").GetString());
    }

    // 배치 단계(전투 전)에 끊기면 승자 없이 끝난다. 이미 끊긴 대기자와 짝지어져 싸우지 않고 이기는 것을 막는다.
    [Fact]
    public async Task DisconnectDuringSetup_EndsWithoutAWinner()
    {
        var (a, b, _, _) = await StartMatchAsync(_server);
        await using var _b = b;

        await a.DisposeAsync();
        JsonElement ended = await b.NextEventAsync("GameEndedEvent");

        Assert.Equal(JsonValueKind.Null, ended.GetProperty("Winner").ValueKind);
        Assert.Equal("Disconnect", ended.GetProperty("Reason").GetString());
    }

    // 서버를 끄면 연결을 끊기 전에 경기를 승자 없이 무효 처리하고 서버 점검을 알린다.
    // 짝을 기다리던 연결과 아직 첫 메시지를 보내지 않은 연결에도 알리고 닫는다.
    [Fact]
    public async Task ServerShutdown_AbortsTheMatch_AndTellsEveryoneElse()
    {
        var server = _server.With();
        var (a, b, _, _) = await StartMatchAsync(server);
        await using var _a = a;
        await using var _b = b;
        await using TestClient waiter = await TestClient.ConnectAsync(server);
        await WaitInQuickMatchAsync(waiter);
        await using TestClient silent = await TestClient.ConnectAsync(server);
        await WaitUntilAsync(() => server.Services.GetRequiredService<ConnectionRegistry>().Count == 4);

        server.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        foreach (TestClient player in new[] { a, b })
        {
            JsonElement ended = await player.NextEventAsync("GameEndedEvent");
            Assert.Equal(JsonValueKind.Null, ended.GetProperty("Winner").ValueKind);
            Assert.Equal("Aborted", ended.GetProperty("Reason").GetString());
            Assert.Equal(ConnectionErrors.Maintenance, await player.NextErrorAsync());
        }

        Assert.Equal(ConnectionErrors.Maintenance, await waiter.NextErrorAsync());
        Assert.Equal(ConnectionErrors.Maintenance, await silent.NextErrorAsync());
    }
}
