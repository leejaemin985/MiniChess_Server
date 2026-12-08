using MiniChess.Protocol;
using MiniChess.Protocol.Connection;
using MiniChess.Server.Connections;
using MiniChess.Server.Game;

namespace MiniChess.Server.Entry;

/// <summary>세션 좌석에 들어간 인게임 연결이 보낸 메시지 하나를 처리한다: Ping 에 답하고, 명령과 재동기화 요청은 좌석을 통해 세션에 넘긴다.</summary>
public static class SeatMessages
{
    public static async Task HandleAsync(PlayerConnection connection, GameSeat seat, ClientMessage? message, ILogger logger)
    {
        switch (message)
        {
            case PingMessage:
                connection.Send(new PongMessage());
                break;
            case CommandMessage command:
                await seat.HandleAsync(command);
                break;
            case ResyncMessage:
                await seat.ResyncAsync();
                break;
            case null:
                logger.LogWarning("[{Connection}] could not decode message", connection.Id);
                connection.Send(new ErrorMessage { Code = ConnectionErrors.InvalidMessage });
                break;
            default:
                connection.Send(new ErrorMessage { Code = ConnectionErrors.InvalidMessage });
                break;
        }
    }
}
