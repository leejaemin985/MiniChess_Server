using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using MiniChess.Core.Snapshots;
using MiniChess.Protocol;

namespace MiniChess.Server.Tests.Support;

/// <summary>
/// 테스트용 WebSocket 클라이언트. 공용 형식(ProtocolJson)으로 보내고, 받은 메시지는 JSON 으로 쌓아 두고(상태 갱신에는 맞춘 경기 상태를 채워) 원하는 종류를 순서대로 꺼낸다.
/// </summary>
public sealed class TestClient : IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly List<JsonElement> _messages = new();
    private readonly Queue<JsonElement> _events = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SnapshotReceiver _snapshots = new();
    private bool _disposed;

    /// <summary>서버가 연결을 닫으며 보낸 이유. 아직 닫히지 않았으면 null.</summary>
    private string? _closeReason;

    private TestClient(WebSocket socket)
    {
        _socket = socket;
    }

    /// <summary>마지막으로 받은 경기 상태(MatchStarted 또는 StateUpdate 의 본문). 차이로 온 상태 갱신에도 Snapshot 이 채워져 있다.</summary>
    public JsonElement? LatestUpdate { get; private set; }

    /// <summary>받은 상태 갱신 중 차이로 온 것과 전체로 온 것(재동기화 요청의 답)의 수.</summary>
    public int ChangeUpdates { get; private set; }

    public int FullUpdates { get; private set; }

    /// <summary>서버의 path(로비 "ws", 인게임 ProtocolInfo.GamePath)에 붙는다.</summary>
    /// <param name="forwardedFor">주면 프록시를 거친 것처럼 X-Forwarded-For 에 이 주소를 싣는다.</param>
    public static async Task<TestClient> ConnectAsync(WebApplicationFactory<Program> server, string path = "ws", string? forwardedFor = null)
    {
        WebSocketClient client = server.Server.CreateWebSocketClient();
        if (forwardedFor != null)
            client.ConfigureRequest = request => request.Headers["X-Forwarded-For"] = forwardedFor;

        WebSocket socket = await client.ConnectAsync(new Uri(server.Server.BaseAddress, path), CancellationToken.None);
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

            await ReceiveOrFailAsync(type);
        }
    }

    /// <summary>가장 먼저 온 연결 오류 메시지의 코드(ConnectionErrors).</summary>
    public async Task<string?> NextErrorAsync() => (await NextAsync("Error")).GetProperty("Code").GetString();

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

            await ReceiveOrFailAsync(type);
        }
    }

    /// <summary>서버가 연결을 닫을 때까지 남은 메시지를 받아 쌓고, 닫은 이유를 돌려준다.</summary>
    public async Task<string?> WaitClosedAsync()
    {
        while (await ReceiveAsync())
        {
        }

        return _closeReason;
    }

    private async Task ReceiveOrFailAsync(string waitingFor)
    {
        if (!await ReceiveAsync())
            Assert.Fail($"{waitingFor} 를 받기 전에 서버가 연결을 닫음: {_closeReason}");
    }

    /// <summary>메시지 하나를 받아 쌓는다. 서버가 연결을 닫았으면 false(5초 안에 아무것도 오지 않으면 실패).</summary>
    private async Task<bool> ReceiveAsync()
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

        if (result.MessageType == WebSocketMessageType.Close)
        {
            _closeReason = result.CloseStatusDescription;
            return false;
        }

        Assert.Equal(WebSocketMessageType.Text, result.MessageType);
        string json = Encoding.UTF8.GetString(stream.ToArray());
        JsonElement message = JsonDocument.Parse(json).RootElement.Clone();
        string? type = message.GetProperty("Type").GetString();
        if (type is "StateUpdate" or "MatchStarted")
        {
            message = WithSnapshot(message, json);
            LatestUpdate = message.GetProperty("Payload");
        }

        if (type == "StateUpdate")
        {
            foreach (JsonElement envelope in message.GetProperty("Payload").GetProperty("Events").EnumerateArray())
                _events.Enqueue(envelope);
        }

        _messages.Add(message);
        return true;
    }

    /// <summary>
    /// 경기 상태를 클라이언트처럼 맞춘다(경기 시작의 전체 스냅샷에 상태 갱신의 차이를 적용). 차이로 온 상태 갱신에는 맞춘 상태를
    /// Payload.Snapshot 에 채워 테스트가 메시지마다 상태를 바로 읽게 한다. 차이를 적용한 상태가 서버의 해시와 다르면 실패.
    /// </summary>
    private JsonElement WithSnapshot(JsonElement message, string json)
    {
        switch (ProtocolJson.DecodeServer(json))
        {
            case MatchStartedMessage started:
                _snapshots.Reset(started.Snapshot);
                return message;
            case StateUpdateMessage update:
                GameSnapshot? snapshot = _snapshots.Receive(update, out _);
                Assert.True(snapshot != null, "상태 갱신의 차이를 적용한 상태가 서버의 해시와 다르다");
                if (update.Snapshot != null)
                {
                    FullUpdates++;
                    return message;
                }

                ChangeUpdates++;
                JsonObject filled = JsonNode.Parse(json)!.AsObject();
                filled["Payload"]!["Snapshot"] = JsonNode.Parse(ProtocolJson.ToTree(snapshot!).ToString(Newtonsoft.Json.Formatting.None));
                return JsonDocument.Parse(filled.ToJsonString()).RootElement.Clone();
            default:
                return message;
        }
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
