using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MiniChess.Core.Controller;
using MiniChess.Core.Snapshots;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Protocol.Requests;
using MiniChess.Server.Entry;
using MiniChess.Server.Game;
using MiniChess.Server.Tests.Support;
using static MiniChess.Server.Tests.Support.MatchSteps;

namespace MiniChess.Server.Tests;

/// <summary>
/// 실제 WebSocket 으로 한 대기방에서 준비한 두 클라이언트의 경기 흐름: 명령과 결과, 요청 번호, 숨김 규칙, 잘못된 입력, 무응답 연결, 끊김,
/// 경기 뒤 방 복귀와 다음 경기, 서버 종료.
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
        var (a, b, aStart, bStart) = await StartMatchAsync(_server.With(game: ShortReconnectGrace));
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

        // 기다리던 쪽이 끊기면 상대에게 알리고, 재접속 유예 안에 돌아오지 않으면 턴을 가진 쪽 승리로 끝난다.
        await waiting.DisposeAsync();
        Assert.False((await active.NextAsync("OpponentConnection")).GetProperty("Connected").GetBoolean());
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

    // 상태 갱신은 차이로 온다(TestClient 가 적용한 상태를 서버의 해시로 확인한다). 재동기화를 요청하면 그 연결에만 이벤트 없이 전체 상태가 오고,
    // 그 뒤의 차이도 그 상태에 맞게 온다.
    [Fact]
    public async Task StateUpdates_AreChanges_AndResyncSendsTheFullState()
    {
        var (a, b, aStart, bStart) = await StartMatchAsync(_server);
        await using var _a = a;
        await using var _b = b;
        await a.SendAsync(Placement(aStart, requestId: 1));
        await b.SendAsync(Placement(bStart, requestId: 1));
        await a.NextAsync("CommandResult");
        await b.NextAsync("CommandResult");
        JsonElement turnStarted = await a.NextEventAsync("TurnStartedEvent");
        await b.NextEventAsync("TurnStartedEvent");
        Assert.True(a.ChangeUpdates > 0);
        Assert.Equal(0, a.FullUpdates);

        await a.SendAsync(new ResyncMessage());
        JsonElement full;
        do
            full = await a.NextAsync("StateUpdate");
        while (full.GetProperty("Changes").ValueKind != JsonValueKind.Null);
        Assert.Empty(full.GetProperty("Events").EnumerateArray());
        Assert.Equal(1, a.FullUpdates);

        bool aFirst = turnStarted.GetProperty("Team").GetString() == aStart.GetProperty("YourTeam").GetString();
        int turnNumber = turnStarted.GetProperty("TurnNumber").GetInt32();
        await (aFirst ? a : b).SendAsync(new EndTurnMessage { RequestId = 2, TurnNumber = turnNumber });
        await a.NextEventAsync("TurnEndedEvent");
        Assert.Equal(turnNumber + 1, ReadSnapshot(a.LatestUpdate!.Value).TurnNumber);
        Assert.Equal(0, b.FullUpdates);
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
        var server = _server.With(game: ShortReconnectGrace, server: options => options.ConnectionTimeout = TimeSpan.FromMilliseconds(600));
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

    // 배치 단계(전투 전)에 끊겨 돌아오지 않으면 승자 없이 끝난다(싸우지 않고 이기는 것을 막는다).
    [Fact]
    public async Task DisconnectDuringSetup_EndsWithoutAWinner()
    {
        var (a, b, _, _) = await StartMatchAsync(_server.With(game: ShortReconnectGrace));
        await using var _b = b;

        await a.DisposeAsync();
        JsonElement ended = await b.NextEventAsync("GameEndedEvent");

        Assert.Equal(JsonValueKind.Null, ended.GetProperty("Winner").ValueKind);
        Assert.Equal("Disconnect", ended.GetProperty("Reason").GetString());
    }

    // 같은 세션 Id 와 토큰으로 새 인게임 연결을 열면 경기로 돌아온다. 앞 연결이 아직 열려 있어도(서버가 끊긴 것으로 보지 못함)
    // 새 연결이 좌석을 넘겨받고 앞 연결은 닫힌다. 끊겼다 돌아오면 상대는 끊김(남은 유예)과 돌아옴을 알림으로 받는다.
    [Fact]
    public async Task SameToken_TakesOverTheSeat_AndReconnectsAfterADisconnect()
    {
        await using TestClient lobbyA = await TestClient.ConnectAsync(_server);
        await using TestClient lobbyB = await TestClient.ConnectAsync(_server);
        await EnterOneRoomAsync(lobbyA, lobbyB);
        await ReadyBothAsync(lobbyA, lobbyB);
        JsonElement assigned = await lobbyA.NextAsync("GameAssigned");
        EnterGameMessage enterA = Enter(assigned.GetProperty("SessionId").GetString()!, assigned.GetProperty("SessionToken").GetString()!);
        await using TestClient a = await TestClient.ConnectAsync(_server, ProtocolInfo.GamePath);
        await a.SendAsync(enterA);
        await using TestClient b = await EnterAssignedGameAsync(_server, lobbyB);
        string? team = (await a.NextAsync("MatchStarted")).GetProperty("YourTeam").GetString();
        await b.NextAsync("MatchStarted");

        await using TestClient takeover = await TestClient.ConnectAsync(_server, ProtocolInfo.GamePath);
        await takeover.SendAsync(enterA);
        Assert.Equal(team, (await takeover.NextAsync("MatchStarted")).GetProperty("YourTeam").GetString());
        await a.WaitClosedAsync();

        await takeover.DisposeAsync();
        JsonElement away = await b.NextAsync("OpponentConnection");
        Assert.False(away.GetProperty("Connected").GetBoolean());
        Assert.InRange(away.GetProperty("ReconnectTimeLeftMs").GetInt32(), 1, (int)new GameSessionOptions().ReconnectGrace.TotalMilliseconds);

        await using TestClient back = await TestClient.ConnectAsync(_server, ProtocolInfo.GamePath);
        await back.SendAsync(enterA);
        Assert.Equal(team, (await back.NextAsync("MatchStarted")).GetProperty("YourTeam").GetString());
        Assert.True((await b.NextAsync("OpponentConnection")).GetProperty("Connected").GetBoolean());
    }

    // 경기 시작은 두 팀의 계정(닉네임, PlayerId)을 양쪽에 똑같이 보낸다. 닉네임이 같아도 ID 로 구분되고,
    // 같은 계정으로 다음 경기에 들어오면(다시 로그인한 토큰이어도) 같은 ID 다.
    [Fact]
    public async Task MatchStarted_NamesBothPlayersByTheirAccounts_AndTheIdStaysWithTheAccount()
    {
        string token = FakeAccounts.Shared.NewToken("홍길동");
        (JsonElement first, JsonElement firstOther) = await StartWithAsync(token);
        (JsonElement second, _) = await StartWithAsync(FakeAccounts.Shared.TokenOf(PlayerIdOf(first)!));

        JsonElement[] players = first.GetProperty("Players").EnumerateArray().ToArray();
        Assert.Equal(new[] { "홍길동", "홍길동" }, players.Select(player => player.GetProperty("Nickname").GetString()));
        Assert.NotEqual(players[0].GetProperty("PlayerId").GetString(), players[1].GetProperty("PlayerId").GetString());
        Assert.Equal(first.GetProperty("Players").GetRawText(), firstOther.GetProperty("Players").GetRawText());
        Assert.Equal(PlayerIdOf(first), PlayerIdOf(second));

        // accessToken 의 계정으로 방을 만든 쪽(먼저 들어감)과 새 계정의 상대로 경기를 시작하고, 양쪽의 경기 시작을 돌려준다.
        async Task<(JsonElement Mine, JsonElement Other)> StartWithAsync(string accessToken)
        {
            await using TestClient lobbyA = await TestClient.ConnectAsync(_server);
            await using TestClient lobbyB = await TestClient.ConnectAsync(_server);
            await EnterOneRoomAsync(lobbyA, lobbyB, Join(accessToken: accessToken));
            await ReadyBothAsync(lobbyA, lobbyB);
            await using TestClient a = await EnterAssignedGameAsync(_server, lobbyA);
            await using TestClient b = await EnterAssignedGameAsync(_server, lobbyB);
            return (await a.NextAsync("MatchStarted"), await b.NextAsync("MatchStarted"));
        }

        static string? PlayerIdOf(JsonElement started) => started.GetProperty("Players").EnumerateArray()
            .Single(player => player.GetProperty("Team").GetString() == started.GetProperty("YourTeam").GetString()).GetProperty("PlayerId").GetString();
    }

    // 경기가 끝나면 두 사람이 받은 방 토큰으로 같은 방에 돌아온다(준비는 풀린 상태). 돌아온 뒤 둘 다 준비하면 다음 경기가 시작되고,
    // 방에 먼저 들어온 사람이 다시 Player1 이다. 먼저 돌아온 쪽은 상대가 아직 방에 없는 것을 본다.
    [Fact]
    public async Task AfterTheGame_BothReturnToTheRoom_AndPlayAgain()
    {
        var server = _server.With(game: options => options.ReconnectGrace = TimeSpan.Zero);
        await using TestClient lobbyA = await TestClient.ConnectAsync(server);
        await using TestClient lobbyB = await TestClient.ConnectAsync(server);
        (JsonElement roomA, JsonElement roomB) = await EnterOneRoomAsync(lobbyA, lobbyB);
        await ReadyBothAsync(lobbyA, lobbyB);
        await using TestClient a = await EnterAssignedGameAsync(server, lobbyA);
        TestClient b = await EnterAssignedGameAsync(server, lobbyB);
        Assert.Equal("Player1", (await a.NextAsync("MatchStarted")).GetProperty("YourTeam").GetString());

        await b.DisposeAsync();
        await a.NextEventAsync("GameEndedEvent");
        Assert.Equal("game over", await a.WaitClosedAsync());

        await using TestClient backA = await TestClient.ConnectAsync(server);
        await backA.SendAsync(Return(roomA));
        JsonElement aloneBack = await backA.NextAsync("RoomState");
        Assert.Equal(roomA.GetProperty("RoomId").GetString(), aloneBack.GetProperty("RoomId").GetString());
        Assert.Equal(new[] { (true, false), (false, false) }, MembersOf(aloneBack));
        await using TestClient backB = await TestClient.ConnectAsync(server);
        await backB.SendAsync(Return(roomB));
        Assert.Equal(new[] { (true, false), (true, false) }, MembersOf(await backB.NextAsync("RoomState")));

        await ReadyBothAsync(backA, backB);
        await using TestClient again = await EnterAssignedGameAsync(server, backA);
        await using TestClient againB = await EnterAssignedGameAsync(server, backB);
        Assert.Equal("Player1", (await again.NextAsync("MatchStarted")).GetProperty("YourTeam").GetString());

        // 자리마다 (방에 있음, 준비함).
        static (bool InRoom, bool Ready)[] MembersOf(JsonElement state) => state.GetProperty("Members").EnumerateArray()
            .Select(member => (member.GetProperty("InRoom").GetBoolean(), member.GetProperty("Ready").GetBoolean())).ToArray();
    }

    /// <summary>끊김으로 끝나는 것을 보는 테스트가 오래 기다리지 않게 재접속 유예를 줄인다.</summary>
    private static void ShortReconnectGrace(GameSessionOptions options) => options.ReconnectGrace = TimeSpan.FromMilliseconds(300);

    // 서버를 끄면 연결을 끊기 전에 경기를 승자 없이 무효 처리하고 서버 점검을 알린다.
    // 대기방에 있던 연결과 아직 첫 메시지를 보내지 않은 연결에도 알리고 닫는다.
    [Fact]
    public async Task ServerShutdown_AbortsTheMatch_AndTellsEveryoneElse()
    {
        var server = _server.With();
        var (a, b, _, _) = await StartMatchAsync(server);
        await using var _a = a;
        await using var _b = b;
        await using TestClient waiter = await TestClient.ConnectAsync(server);
        await WaitInRoomAsync(waiter);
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
