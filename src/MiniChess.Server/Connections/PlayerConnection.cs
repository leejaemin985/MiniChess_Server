using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Game;

namespace MiniChess.Server.Connections;

/// <summary>
/// 클라이언트 WebSocket 연결 하나. 텍스트 메시지 단위로 주고받는다. 세션에는 IGameClient 로 넘어간다.
///   - 보내기: Send 는 보낼 메시지를 큐에 넣기만 하고 바로 돌아온다(경기 잠금을 쥔 채 네트워크를 기다리지 않는다).
///     보내기 루프가 하나씩 보내며, 제한 시간 안에 못 보내거나 큐가 넘치면(상대가 받지 않음) 연결을 끊는다.
///   - 받기: 한 곳(연결의 메시지 루프)에서만 차례로 부른다. 제한 시간(ServerOptions.ConnectionTimeout) 동안 아무 메시지도 오지 않으면 끊긴 것으로 본다.
/// 메시지 본문은 Debug 로그로만 남긴다(appsettings 에서 "MiniChess.Server.Connections": "Debug" 로 켠다). 좌석 토큰, 방 토큰, 플레이어 키 값은 가린다.
/// </summary>
public sealed class PlayerConnection : IGameClient
{
    /// <summary>로그에 남길 메시지 본문의 최대 길이. 넘으면 잘라서 남긴다.</summary>
    private const int MaxLoggedChars = 400;

    /// <summary>보내지 못하고 쌓인 메시지가 이만큼이면 상대가 받지 않는 것으로 보고 끊는다.</summary>
    private const int MaxQueuedMessages = 256;

    /// <summary>메시지 본문 안의 비밀 값(좌석 토큰, 방 토큰, 플레이어 키). 로그에 남기지 않는다.</summary>
    private static readonly Regex SecretValue = new("\"(SessionToken|RoomToken|PlayerKey)\"\\s*:\\s*\"[^\"]*\"", RegexOptions.Compiled);

    private readonly WebSocket _socket;
    private readonly ILogger _logger;
    private readonly ServerOptions _options;
    private readonly Channel<Outgoing> _outbox = Channel.CreateBounded<Outgoing>(MaxQueuedMessages);
    private readonly Task _sendLoop;

    /// <summary>받기 버퍼와 여러 조각으로 온 메시지를 모으는 곳. 받기는 한 곳에서만 차례로 부르므로 메시지마다 새로 만들지 않는다.</summary>
    private readonly byte[] _receiveBuffer = new byte[4096];
    private readonly MemoryStream _message = new();

    /// <summary>닫기(Close/Flush/Abort)를 시작해 더는 메시지를 받지 않는다. 이후의 Send 는 끊지 않고 버린다.</summary>
    private volatile bool _closing;

    /// <summary>보낼 것 하나: 메시지(Json) 또는 닫기 요청(CloseReason).</summary>
    private readonly record struct Outgoing(string? Json, string? CloseReason);

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];

    public PlayerConnection(WebSocket socket, ILogger<PlayerConnection> logger, ServerOptions options)
    {
        _socket = socket;
        _logger = logger;
        _options = options;
        _logger.LogInformation("[{Connection}] connected", Id);
        _sendLoop = Task.Run(SendLoopAsync);
    }

    /// <summary>
    /// 다음 텍스트 메시지. 연결이 끊겼거나, 닫혔거나, 제한 시간(기본 ServerOptions.ConnectionTimeout) 동안 아무것도 오지 않았으면 null.
    /// </summary>
    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken, TimeSpan? within = null)
    {
        TimeSpan limit = within ?? _options.ConnectionTimeout;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        _message.SetLength(0);

        try
        {
            while (true)
            {
                WebSocketReceiveResult result = await _socket.ReceiveAsync(_receiveBuffer, timeout.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _logger.LogInformation("[{Connection}] closed by client", Id);
                    return null;
                }

                _message.Write(_receiveBuffer, 0, result.Count);
                if (_message.Length > ProtocolInfo.MaxMessageBytes)
                {
                    _logger.LogWarning("[{Connection}] message too large ({Bytes} bytes)", Id, _message.Length);
                    return null;
                }

                if (!result.EndOfMessage)
                    continue;

                if (result.MessageType != WebSocketMessageType.Text)
                    return null;

                string text = Encoding.UTF8.GetString(_message.GetBuffer(), 0, (int)_message.Length);
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("[{Connection}] <= {Message}", Id, ForLog(text));
                return text;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("[{Connection}] timed out: nothing received for {Seconds}s", Id, limit.TotalSeconds);
            return null;
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            _logger.LogInformation("[{Connection}] connection lost: {Reason}", Id, exception.Message);
            return null;
        }
    }

    /// <summary>
    /// 메시지를 보낼 큐에 넣는다. 큐가 넘치면(상대가 받지 않음) 연결을 끊는다.
    /// 닫기를 시작한 뒤의 메시지(경기 종료 직후 도착한 Ping 의 응답 등)는 버린다. 끊어 버리면 큐에 남은 경기 종료 메시지가 사라진다.
    /// </summary>
    public void Send(ServerMessage message)
    {
        string json = ProtocolJson.Encode(message);
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("[{Connection}] => {Message}", Id, ForLog(json));

        if (_outbox.Writer.TryWrite(new Outgoing(json, null)))
            return;

        if (_closing)
            _logger.LogDebug("[{Connection}] dropped after close: {Message}", Id, ForLog(json));
        else
            Abort("send queue full");
    }

    /// <summary>거절: 연결 오류 코드를 보내고 닫는다(클라이언트는 닫힐 때 이 이유를 띄운다). 설명은 로그에만 남긴다.</summary>
    public void Reject(Refusal refusal)
    {
        if (!ConnectionErrors.ClosesConnection(refusal.Code))
            throw new ArgumentException($"{refusal.Code} 는 연결을 닫는 오류가 아니다", nameof(refusal));

        _logger.LogWarning("[{Connection}] rejected: {Code} ({Detail})", Id, refusal.Code, refusal.Detail);
        Send(new ErrorMessage { Code = refusal.Code });
        Close("rejected");
    }

    /// <summary>앞서 넣은 메시지를 모두 보낸 뒤 닫는다.</summary>
    public void Close(string reason)
    {
        _closing = true;
        _outbox.Writer.TryWrite(new Outgoing(null, reason));
        _outbox.Writer.TryComplete();
    }

    /// <summary>
    /// 남은 메시지를 다 보내고 닫을 때까지 기다린다(연결 처리를 끝내기 전에 호출). 아직 닫지 않았으면 여기서 닫는다.
    /// 클라이언트가 먼저 닫았거나 끊긴 좌석이라 아무도 닫지 않은 연결도, 닫기에 답하지 않으면 클라이언트의 닫기가 오류로 끝난다.
    /// </summary>
    public async Task FlushAsync()
    {
        Close("connection finished");
        await Task.WhenAny(_sendLoop, Task.Delay(_options.SendTimeout));
    }

    private async Task SendLoopAsync()
    {
        await foreach (Outgoing outgoing in _outbox.Reader.ReadAllAsync())
        {
            using var timeout = new CancellationTokenSource(_options.SendTimeout);
            try
            {
                if (_socket.State != WebSocketState.Open && _socket.State != WebSocketState.CloseReceived)
                    continue;

                if (outgoing.Json != null)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(outgoing.Json);
                    await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, timeout.Token);
                }
                else
                {
                    _logger.LogInformation("[{Connection}] closing: {Reason}", Id, outgoing.CloseReason);
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, outgoing.CloseReason, timeout.Token);
                }
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // 상대가 받지 않거나 이미 끊겼다. 끊김 처리는 받기 쪽(ReceiveAsync → null)에서 한다.
                Abort($"send failed: {exception.Message}");
                return;
            }
        }
    }

    private void Abort(string reason)
    {
        _logger.LogInformation("[{Connection}] aborting: {Reason}", Id, reason);
        _closing = true;
        _outbox.Writer.TryComplete();
        _socket.Abort();
    }

    /// <summary>로그에 남길 메시지 본문: 좌석 토큰(GameAssigned, EnterGame)과 플레이어 키(JoinMatch) 값을 가리고 길면 자른다.</summary>
    private static string ForLog(string json)
    {
        string text = SecretValue.Replace(json, "\"$1\":\"(hidden)\"");
        return text.Length <= MaxLoggedChars ? text : text[..MaxLoggedChars] + $"... ({text.Length} chars)";
    }
}
