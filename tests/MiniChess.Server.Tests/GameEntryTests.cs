using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniChess.Protocol;
using MiniChess.Server.Game;
using MiniChess.Server.Tests.Support;
using static MiniChess.Server.Tests.Support.MatchSteps;

namespace MiniChess.Server.Tests;

/// <summary>인게임 연결(/game): 세션 Id 와 좌석 토큰으로 입장(EnterGame)하고, 맞지 않으면 이유와 함께 거절된다.</summary>
public class GameEntryTests : IClassFixture<ServerFactory>
{
    private readonly ServerFactory _server;

    public GameEntryTests(ServerFactory server)
    {
        _server = server;
    }

    // 세션을 만든 쪽이 나눠 준 토큰으로 두 클라이언트가 들어오면 경기가 시작되고, 명령도 그 연결로 처리된다.
    [Fact]
    public async Task EnterGame_WithTheTickets_StartsTheMatch()
    {
        GameSessionTicket ticket = NewSession();
        await using TestClient a = await TestClient.ConnectAsync(_server, "game");
        await using TestClient b = await TestClient.ConnectAsync(_server, "game");

        await a.SendAsync(Enter(ticket.SessionId, ticket.Player1Token));
        await b.SendAsync(Enter(ticket.SessionId, ticket.Player2Token));

        JsonElement aStart = await a.NextAsync("MatchStarted");
        JsonElement bStart = await b.NextAsync("MatchStarted");
        Assert.Equal("Player1", aStart.GetProperty("YourTeam").GetString());
        Assert.Equal("Player2", bStart.GetProperty("YourTeam").GetString());
        await a.SendAsync(Placement(aStart, requestId: 1));
        Assert.True((await a.NextAsync("CommandResult")).GetProperty("Success").GetBoolean());
    }

    [Fact]
    public async Task EnterGame_WithAWrongToken_IsRejected()
    {
        GameSessionTicket ticket = NewSession();
        await using TestClient client = await TestClient.ConnectAsync(_server, "game");

        await client.SendAsync(Enter(ticket.SessionId, "not the token"));

        Assert.Contains("권한", (await client.NextAsync("Error")).GetProperty("Message").GetString());
    }

    [Fact]
    public async Task EnterGame_FromAnotherProtocolVersion_IsRejected()
    {
        GameSessionTicket ticket = NewSession();
        await using TestClient client = await TestClient.ConnectAsync(_server, "game");
        EnterGameMessage enter = Enter(ticket.SessionId, ticket.Player1Token);
        enter.ProtocolVersion = ProtocolInfo.Version - 1;

        await client.SendAsync(enter);

        Assert.Contains("버전", (await client.NextAsync("Error")).GetProperty("Message").GetString());
    }

    [Fact]
    public async Task FirstMessage_MustBeEnterGame()
    {
        await using TestClient client = await TestClient.ConnectAsync(_server, "game");

        await client.SendAsync(Join());

        Assert.Contains("EnterGame", (await client.NextAsync("Error")).GetProperty("Message").GetString());
    }

    private GameSessionTicket NewSession() => _server.Services.GetRequiredService<GameHost>().TryCreate()!;

    private static EnterGameMessage Enter(string sessionId, string token)
    {
        return new EnterGameMessage
        {
            ProtocolVersion = ProtocolInfo.Version, ConfigHash = OnlineMatch.ConfigHash(), SessionId = sessionId, SessionToken = token,
        };
    }
}
