using MiniChess.Server;
using MiniChess.Server.Connections;
using MiniChess.Server.Entry;
using MiniChess.Server.Game;
using MiniChess.Server.Matches;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// 한 줄 로그 + 시각. 접속/끊김, 세션 생성과 종료, 명령 결과가 남는다.
// 주고받은 메시지 본문까지 보려면 appsettings 의 Logging:LogLevel 에 "MiniChess.Server.Connections": "Debug" 를 넣는다.
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss.fff ";
});
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.AddSingleton<ServerOptions>();
builder.Services.AddSingleton<GameSessionOptions>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<GameHost>();
builder.Services.AddSingleton<Lobby>();
builder.Services.AddSingleton<GameEntry>();

WebApplication app = builder.Build();
app.UseWebSockets();

app.MapGet("/", () => "MiniChess server");

// 클라이언트 접속 지점. 메시지 형식은 MiniChess.Protocol.ProtocolJson 참고.
// 로비 연결: 참가(JoinMatch)와 짝짓기. 짝지으면 그 연결로 경기까지 한다.
MapClientSocket("/ws", (services, connection, cancellation) => services.GetRequiredService<Lobby>().RunAsync(connection, cancellation));
// 인게임 연결: 세션 Id 와 좌석 토큰으로 입장(EnterGame)한다.
MapClientSocket("/game", (services, connection, cancellation) => services.GetRequiredService<GameEntry>().RunAsync(connection, cancellation));

app.Run();

// WebSocket 을 받아 연결(PlayerConnection)로 감싸고 run 에 넘긴다. 끝나면 보내기 큐에 남은 메시지를 다 보낸다.
void MapClientSocket(string path, Func<IServiceProvider, PlayerConnection, CancellationToken, Task> run)
{
    app.Map(path, async (HttpContext context, ServerOptions options, ILogger<PlayerConnection> connectionLogger) =>
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var connection = new PlayerConnection(socket, connectionLogger, options);
        await run(context.RequestServices, connection, context.RequestAborted);
        await connection.FlushAsync();
    });
}

// 통합 테스트(WebApplicationFactory)에서 참조한다.
public partial class Program;
