using MiniChess.Protocol;
using MiniChess.Server.Connections;
using MiniChess.Server.Game;

namespace MiniChess.Server.Entry;

/// <summary>참가나 입장을 마친 연결이 보낸 메시지 하나를 처리한다: Ping 에 답하고, 명령은 좌석을 통해 세션에 넘긴다.</summary>
public static class SeatMessages
{
    /// <summary>seat 가 null 이면 아직 세션에 앉지 않았다(짝을 기다리는 중).</summary>
    public static async Task HandleAsync(PlayerConnection connection, GameSeat? seat, ClientMessage? message, ILogger logger)
    {
        switch (message)
        {
            case PingMessage:
                connection.Send(new PongMessage());
                break;
            case CommandMessage command when seat != null:
                await seat.HandleAsync(command);
                break;
            case CommandMessage:
                connection.Send(new ErrorMessage { Message = "아직 상대를 기다리는 중입니다" });
                break;
            case null:
                logger.LogWarning("[{Connection}] could not decode message", connection.Id);
                connection.Send(new ErrorMessage { Message = "해석할 수 없는 메시지입니다" });
                break;
            default:
                connection.Send(new ErrorMessage { Message = "지금 받을 수 없는 메시지입니다" });
                break;
        }
    }
}
