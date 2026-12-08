using System.Net;
using System.Net.WebSockets;
using MiniChess.Protocol;
using MiniChess.Server.Connections;
using MiniChess.Server.Game;
using MiniChess.Server.Matches;

namespace MiniChess.Server.Entry;

/// <summary>
/// 클라이언트 연결 하나의 입구(진입 계층). 받은 WebSocket 을 연결(PlayerConnection)로 감싸 연결 목록에 넣고(연결 수 제한),
/// 첫 메시지를 검사한 뒤(EntryCheck) 로비(JoinMatch)나 인게임(EnterGame)으로 넘긴다.
/// 끝나면 보내기 큐에 남은 메시지를 다 보내고 닫은 뒤 목록에서 뺀다.
/// </summary>
public sealed class ClientEntry
{
    private readonly ConnectionRegistry _connections;
    private readonly Lobby _lobby;
    private readonly GameEntry _games;
    private readonly ServerOptions _options;
    private readonly ILogger<PlayerConnection> _connectionLogger;

    public ClientEntry(ConnectionRegistry connections, Lobby lobby, GameEntry games, ServerOptions options, ILogger<PlayerConnection> connectionLogger)
    {
        _connections = connections;
        _lobby = lobby;
        _games = games;
        _options = options;
        _connectionLogger = connectionLogger;
    }

    /// <summary>로비 연결(/ws): 대기방 참가(JoinMatch)와 준비.</summary>
    public Task RunLobbyAsync(WebSocket socket, IPAddress? address, CancellationToken cancellationToken) =>
        RunAsync<JoinMatchMessage>(socket, address, (connection, join) => _lobby.RunAsync(connection, join, cancellationToken), cancellationToken);

    /// <summary>인게임 연결(ProtocolInfo.GamePath): 배정받은 세션에 입장(EnterGame)해 경기를 한다.</summary>
    public Task RunGameAsync(WebSocket socket, IPAddress? address, CancellationToken cancellationToken) =>
        RunAsync<EnterGameMessage>(socket, address, (connection, enter) => _games.RunAsync(connection, enter, cancellationToken), cancellationToken);

    private async Task RunAsync<T>(WebSocket socket, IPAddress? address, Func<PlayerConnection, T, Task> run, CancellationToken cancellationToken)
        where T : ClientMessage
    {
        var connection = new PlayerConnection(socket, _connectionLogger, _options);
        Refusal? refusal = _connections.TryAdd(connection, address);
        if (refusal != null)
        {
            connection.Reject(refusal);
            await connection.FlushAsync();
            return;
        }

        try
        {
            if (await EntryCheck.ReceiveFirstAsync<T>(connection, _options, cancellationToken) is { } first)
                await run(connection, first);
        }
        finally
        {
            await connection.FlushAsync();
            _connections.Remove(connection);
        }
    }
}
