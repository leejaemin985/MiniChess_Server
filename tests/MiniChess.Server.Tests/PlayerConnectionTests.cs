using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server;
using MiniChess.Server.Connections;
using MiniChess.Server.Game;

namespace MiniChess.Server.Tests;

/// <summary>
/// 연결 하나: 보내기 큐(닫기 전에 넣은 메시지는 모두 나가고, 닫은 뒤의 Send 는 연결을 끊지 않는다), 거절에 쓰는 오류 코드,
/// Debug 로그의 비밀 값 가림. 지연을 줄 수 있는 가짜 소켓으로 본다.
/// </summary>
public class PlayerConnectionTests
{
    // 거절(보내고 닫기)에는 연결을 닫는 오류만 쓴다. 연결을 그대로 두는 오류(InvalidMessage)로 닫으면 정의와 동작이 어긋난다.
    [Fact]
    public void Reject_RefusesAnErrorThatKeepsTheConnection()
    {
        var connection = new PlayerConnection(new SlowSocket(TimeSpan.Zero), NullLogger<PlayerConnection>.Instance, new ServerOptions());

        Assert.Throws<ArgumentException>(() => connection.Reject(new Refusal(ConnectionErrors.InvalidMessage, "test")));
    }

    // 경기 종료(Close) 직후 상대 Ping 의 응답(Send)이 오면, 앞서 넣은 경기 종료 메시지를 보내기 전에 연결을 끊으면 안 된다.
    [Fact]
    public async Task SendAfterClose_IsDropped_AndQueuedMessagesStillGoOut()
    {
        var socket = new SlowSocket(TimeSpan.FromMilliseconds(100));
        var connection = new PlayerConnection(socket, NullLogger<PlayerConnection>.Instance, new ServerOptions());

        connection.Send(new ErrorMessage { Code = "MatchAborted" });
        connection.Close("game over");
        connection.Send(new PongMessage());
        await connection.FlushAsync();

        Assert.False(socket.Aborted);
        Assert.Single(socket.Sent);
        Assert.Contains("MatchAborted", socket.Sent[0]);
        Assert.Equal("game over", socket.ClosedWith);
    }

    // 클라이언트가 먼저 닫았으면(아무도 Close 하지 않은 연결) 연결 처리를 끝낼 때 닫기에 답한다.
    [Fact]
    public async Task Flush_AnswersTheClientsClose()
    {
        var socket = new SlowSocket(TimeSpan.Zero, WebSocketState.CloseReceived);
        var connection = new PlayerConnection(socket, NullLogger<PlayerConnection>.Instance, new ServerOptions());

        await connection.FlushAsync();

        Assert.False(socket.Aborted);
        Assert.NotNull(socket.ClosedWith);
    }

    // 메시지 본문을 남기는 Debug 로그에도 좌석 토큰 값은 남지 않는다.
    [Fact]
    public async Task DebugLog_HidesSessionTokens()
    {
        var logs = new ListLogger();
        var connection = new PlayerConnection(new SlowSocket(TimeSpan.Zero), logs, new ServerOptions());

        connection.Send(new GameAssignedMessage { SessionId = "0a1b2c3d4e5f", SessionToken = "secret-token" });
        await connection.FlushAsync();

        Assert.Contains(logs.Messages, message => message.Contains("GameAssigned") && message.Contains("0a1b2c3d4e5f"));
        Assert.DoesNotContain(logs.Messages, message => message.Contains("secret-token"));
    }

    // 받은 참가 메시지의 접속 토큰도 Debug 로그에 남지 않는다(참가 방식은 남는다).
    [Fact]
    public async Task DebugLog_HidesAccessTokens()
    {
        var logs = new ListLogger();
        var socket = new SlowSocket(TimeSpan.Zero);
        socket.Incoming.Enqueue(ProtocolJson.Encode(new JoinMatchMessage { Mode = MatchMode.CreateRoom, AccessToken = "secret-access-token" }));
        var connection = new PlayerConnection(socket, logs, new ServerOptions());

        Assert.NotNull(await connection.ReceiveAsync(CancellationToken.None));

        Assert.Contains(logs.Messages, message => message.Contains("JoinMatch") && message.Contains("CreateRoom"));
        Assert.DoesNotContain(logs.Messages, message => message.Contains("secret-access-token"));
    }

    /// <summary>모든 수준의 로그 문장을 모은다.</summary>
    private sealed class ListLogger : ILogger<PlayerConnection>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages)
                Messages.Add(formatter(state, exception));
        }
    }

    /// <summary>보내기마다 지연이 있는 소켓. 보낸 메시지와 닫기/강제 종료를 기록한다.</summary>
    private sealed class SlowSocket : WebSocket
    {
        private readonly TimeSpan _delay;
        private WebSocketState _state;

        public List<string> Sent { get; } = new();
        public string? ClosedWith { get; private set; }
        public bool Aborted { get; private set; }

        public SlowSocket(TimeSpan delay, WebSocketState state = WebSocketState.Open)
        {
            _delay = delay;
            _state = state;
        }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => ClosedWith;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            await Task.Delay(_delay, cancellationToken);
            Sent.Add(Encoding.UTF8.GetString(buffer));
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            ClosedWith = statusDescription;
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Abort()
        {
            Aborted = true;
            _state = WebSocketState.Aborted;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        /// <summary>받을 메시지(한 번에 한 메시지 전체). 비었으면 받기를 지원하지 않는다.</summary>
        public Queue<string> Incoming { get; } = new();

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!Incoming.TryDequeue(out string? text))
                throw new NotSupportedException();

            int count = Encoding.UTF8.GetBytes(text, buffer);
            return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Text, true));
        }

        public override void Dispose()
        {
        }
    }
}
