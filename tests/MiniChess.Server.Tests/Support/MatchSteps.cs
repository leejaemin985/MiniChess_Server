using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using MiniChess.Core.Characters.Pieces;
using MiniChess.Core.Common;
using MiniChess.Core.Snapshots;
using MiniChess.Protocol;

namespace MiniChess.Server.Tests.Support;

/// <summary>WebSocket 으로 경기를 진행하는 공용 단계: 빠른 대전으로 짝짓기와 인게임 입장, 배치, 덫 놓기, 받은 상태 읽기.</summary>
public static class MatchSteps
{
    private static readonly string[] Lineup = { ChemistPiece.PieceId, ArcherPiece.PieceId, GardenerPiece.PieceId, ScythePiece.PieceId };

    /// <summary>참가 메시지. 닉네임은 기본으로 규칙에 맞는 값, 플레이어 키는 주지 않으면 없음(참가마다 새 PlayerId).</summary>
    public static JoinMatchMessage Join(MatchMode mode = MatchMode.Quick, string? roomCode = null, string? nickname = "홍길동", string? playerKey = null)
    {
        return new JoinMatchMessage
        {
            ProtocolVersion = ProtocolInfo.Version, ConfigHash = OnlineMatch.ConfigHash(), Mode = mode, RoomCode = roomCode,
            Nickname = nickname, PlayerKey = playerKey,
        };
    }

    public static EnterGameMessage Enter(string sessionId, string token)
    {
        return new EnterGameMessage
        {
            ProtocolVersion = ProtocolInfo.Version, ConfigHash = OnlineMatch.ConfigHash(), SessionId = sessionId, SessionToken = token,
        };
    }

    /// <summary>
    /// 두 클라이언트를 로비에 붙여 빠른 대전으로 짝짓고, 배정받은 경기에 인게임 연결로 들어가 경기를 시작한다(팀은 서버가 정한다).
    /// 돌려주는 A, B 는 인게임 연결이다.
    /// </summary>
    public static async Task<(TestClient A, TestClient B, JsonElement AStart, JsonElement BStart)> StartMatchAsync(WebApplicationFactory<Program> server)
    {
        await using TestClient lobbyA = await TestClient.ConnectAsync(server);
        await using TestClient lobbyB = await TestClient.ConnectAsync(server);
        await lobbyA.SendAsync(Join());
        await lobbyB.SendAsync(Join());
        TestClient a = await EnterAssignedGameAsync(server, lobbyA);
        TestClient b = await EnterAssignedGameAsync(server, lobbyB);

        JsonElement aStart = await a.NextAsync("MatchStarted");
        JsonElement bStart = await b.NextAsync("MatchStarted");
        Assert.NotEqual(aStart.GetProperty("YourTeam").GetString(), bStart.GetProperty("YourTeam").GetString());
        return (a, b, aStart, bStart);
    }

    /// <summary>로비 연결로 받은 경기 배정의 세션에 인게임 연결로 들어간다. 돌려주는 인게임 연결은 부른 쪽이 닫는다.</summary>
    public static async Task<TestClient> EnterAssignedGameAsync(WebApplicationFactory<Program> server, TestClient lobby)
    {
        JsonElement assigned = await lobby.NextAsync("GameAssigned");
        TestClient game = await TestClient.ConnectAsync(server, ProtocolInfo.GamePath);
        await game.SendAsync(Enter(assigned.GetProperty("SessionId").GetString()!, assigned.GetProperty("SessionToken").GetString()!));
        return game;
    }

    /// <summary>빠른 대전에 참가하고 대기자가 될 때까지 기다린다(참가 뒤에 보낸 Ping 의 응답이 오면 참가가 처리된 것이다).</summary>
    public static async Task WaitInQuickMatchAsync(TestClient client)
    {
        await client.SendAsync(Join());
        await client.SendAsync(new PingMessage());
        await client.NextAsync("Pong");
    }

    /// <summary>condition 이 참이 될 때까지 기다린다. 5초 안에 참이 되지 않으면 실패.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    /// <summary>받은 경기 시작 상태의 자기 시작 칸에 정해진 네 캐릭터를 놓는다.</summary>
    public static PlaceUnitsMessage Placement(JsonElement matchStarted, int requestId)
    {
        JsonElement snapshot = matchStarted.GetProperty("Snapshot");
        string team = matchStarted.GetProperty("YourTeam").GetString()!;
        JsonElement player = snapshot.GetProperty("Players").EnumerateArray().Single(p => p.GetProperty("Team").GetString() == team);

        return new PlaceUnitsMessage
        {
            RequestId = requestId,
            TurnNumber = snapshot.GetProperty("TurnNumber").GetInt32(),
            Placements = player.GetProperty("SpawnCells").EnumerateArray().Take(Lineup.Length)
                .Select((cell, i) => new PlacementEntry
                {
                    CharacterId = Lineup[i],
                    Position = new Position(cell.GetProperty("X").GetInt32(), cell.GetProperty("Y").GetInt32()),
                })
                .ToList(),
        };
    }

    /// <summary>현재 턴 팀의 화학자로 시작 구역 바로 앞 칸에 덫을 놓고 결과를 기다린다.</summary>
    public static async Task<JsonElement> UseTrapAsync(TestClient active, JsonElement turnStarted, JsonElement activeStart)
    {
        JsonElement chemist = active.LatestUpdate!.Value.GetProperty("Snapshot").GetProperty("Units").EnumerateArray()
            .Single(unit => unit.GetProperty("CharacterId").GetString() == ChemistPiece.PieceId
                && unit.GetProperty("Team").GetString() == turnStarted.GetProperty("Team").GetString());

        await active.SendAsync(new UseSkillMessage
        {
            RequestId = 2,
            TurnNumber = turnStarted.GetProperty("TurnNumber").GetInt32(),
            UnitId = chemist.GetProperty("Id").GetInt32(),
            SkillId = ChemistPiece.RootTrapId,
            Targets = new List<Position> { InFrontOfTheSpawnZone(chemist.GetProperty("Position"), activeStart) },
        });
        return await active.NextAsync("CommandResult");
    }

    public static GameSnapshot ReadSnapshot(JsonElement stateUpdate)
    {
        var update = (StateUpdateMessage)ProtocolJson.DecodeServer(
            JsonSerializer.Serialize(new { Type = "StateUpdate", Payload = stateUpdate }))!;
        return update.Snapshot;
    }

    /// <summary>eventType 이벤트가 든 상태 변화가 나올 때까지 앞의 상태 변화를 넘긴다.</summary>
    public static async Task<JsonElement> NextUpdateWithAsync(TestClient client, string eventType)
    {
        while (true)
        {
            JsonElement update = await client.NextAsync("StateUpdate");
            if (EventTypesOf(update).Contains(eventType))
                return update;
        }
    }

    public static string[] EventTypesOf(JsonElement stateUpdate)
    {
        return stateUpdate.GetProperty("Events").EnumerateArray().Select(e => e.GetProperty("Type").GetString()!).ToArray();
    }

    /// <summary>position 과 같은 열에서 시작 구역 바로 앞의 빈 칸(프리셋 7x7 맵: Player1 은 y=2, Player2 는 y=4).</summary>
    private static Position InFrontOfTheSpawnZone(JsonElement position, JsonElement matchStarted)
    {
        bool bottom = matchStarted.GetProperty("YourTeam").GetString() == nameof(Team.Player1);
        return new Position(position.GetProperty("X").GetInt32(), bottom ? 2 : 4);
    }
}
