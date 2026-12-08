using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using MiniChess.Protocol;

namespace MiniChess.Server.Tests.Support;

/// <summary>
/// 테스트용 WebSocket 클라이언트. 공용 형식(ProtocolJson)으로 보내고, 받은 메시지는 JSON 그대로 쌓아 두고 원하는 종류를 순서대로 꺼낸다.
/// </summary>
public sealed class TestClient : IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly List<JsonElement> _messages = new();
    private readonly Queue<JsonElement> _events = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private bool _disposed;

    private TestClient(WebSocket socket)
    {
        _socket = socket;
    }

    /// <summary>마지막으로 받은 경기 상태(MatchStarted 또는 StateUpdate 의 본문).</summary>
    public JsonElement? LatestUpdate { get; private set; }

    /// <summary>서버의 path(로비 "ws", 인게임 "game")에 붙는다.</summary>
    public static async Task<TestClient> ConnectAsync(WebApplicationFactory<Program> server, string path = "ws")
    {
        WebSocket socket = await server.Server.CreateWebSocketClient()
            .ConnectAsync(new Uri(server.Server.BaseAddress, path), CancellationToken.None);
        return new TestClient(socket);
    }

    public Task SendAsync(ClientMessage message) => SendRawAsync(ProtocolJson.Encode(message));

    public async Task SendRawAsync(string json)
    {
        await _sendLock.WaitAsync();
        try
        {
            await _socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task PingUntilAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                await SendAsync(new PingMessage());
                await Task.Delay(interval, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
        }
    }

    /// <summary>type 메시지 중 가장 먼저 온 것의 본문. 이벤트는 NextEventAsync 로도 읽을 수 있다.</summary>
    public async Task<JsonElement> NextAsync(string type)
    {
        while (true)
        {
            int index = _messages.FindIndex(m => m.GetProperty("Type").GetString() == type);
            if (index >= 0)
            {
                JsonElement found = _messages[index];
                _messages.RemoveAt(index);
                return found.GetProperty("Payload");
            }

            await ReceiveAsync();
        }
    }

    /// <summary>type 이벤트가 나올 때까지 이벤트를 순서대로 넘기고, 그 이벤트 본문을 돌려준다.</summary>
    public async Task<JsonElement> NextEventAsync(string type)
    {
        while (true)
        {
            while (_events.Count > 0)
            {
                JsonElement envelope = _events.Dequeue();
                if (envelope.GetProperty("Type").GetString() == type)
                    return envelope.GetProperty("Payload");
            }

            await ReceiveAsync();
        }
    }

    private async Task ReceiveAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[64 * 1024];
        using var stream = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await _socket.ReceiveAsync(buffer, timeout.Token);
            stream.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        Assert.Equal(WebSocketMessageType.Text, result.MessageType);
        JsonElement message = JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
        string? type = message.GetProperty("Type").GetString();
        JsonElement payload = message.GetProperty("Payload");
        if (type == "StateUpdate")
        {
            foreach (JsonElement envelope in payload.GetProperty("Events").EnumerateArray())
                _events.Enqueue(envelope);
        }

        if (type is "StateUpdate" or "MatchStarted")
            LatestUpdate = payload;

        _messages.Add(message);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        try
        {
            if (_socket.State == WebSocketState.Open)
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or WebSocketException or ObjectDisposedException)
        {
            // 서버가 먼저 닫았다(경기 종료/거절).
        }

        _socket.Dispose();
    }
}
