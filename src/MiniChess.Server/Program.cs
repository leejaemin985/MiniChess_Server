using MiniChess.Protocol;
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

// 서버 운영 설정(동시 세션 수, 입장/재접속 시간 등)은 appsettings.json 의 "MiniChess" 절에서 읽는다. 없는 항목은 코드의 기본값을 쓴다.
builder.Services.AddSingleton(services => Settings<ServerOptions>(services, "Server"));
builder.Services.AddSingleton(services => Settings<GameHostOptions>(services, "GameHost"));
builder.Services.AddSingleton(services => Settings<GameSessionOptions>(services, "GameSession"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<GameHost>();
builder.Services.AddSingleton<Matchmaker>();
builder.Services.AddSingleton<Lobby>();
builder.Services.AddSingleton<GameEntry>();

WebApplication app = builder.Build();
app.UseWebSockets();

// 서버를 끌 때(Ctrl+C 등): 연결이 끊기기 전에 짝짓기를 멈추고 기다리던 연결을 닫은 뒤, 남은 경기를 승자 없이 끝낸다.
// 이렇게 하지 않으면 서버가 연결을 끊는 순서대로 먼저 끊긴 쪽이 진다. 여기서 미리 만들어 두므로 설정 오류도 시작할 때 드러난다.
Matchmaker matchmaker = app.Services.GetRequiredService<Matchmaker>();
GameHost games = app.Services.GetRequiredService<GameHost>();
app.Lifetime.ApplicationStopping.Register(() =>
{
    matchmaker.Shutdown();
    games.Shutdown();
});

app.MapGet("/", () => "MiniChess server");

// 클라이언트 접속 지점. 메시지 형식은 MiniChess.Protocol.ProtocolJson 참고.
// 로비 연결: 참가(JoinMatch)와 짝짓기. 짝지어지면 경기 배정(GameAssigned)을 보내고 닫는다.
MapClientSocket("/ws", (services, connection, cancellation) => services.GetRequiredService<Lobby>().RunAsync(connection, cancellation));
// 인게임 연결: 배정받은 세션 Id 와 좌석 토큰으로 입장(EnterGame)해 경기를 한다. 경로는 로비 주소에 대한 상대 경로(ProtocolInfo.GamePath).
MapClientSocket("/" + ProtocolInfo.GamePath, (services, connection, cancellation) => services.GetRequiredService<GameEntry>().RunAsync(connection, cancellation));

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

// appsettings 의 "MiniChess:{section}" 절을 설정 객체에 읽어 넣는다. 오타 난 항목은 무시하지 않고 오류로 알린다.
static T Settings<T>(IServiceProvider services, string section) where T : new()
{
    var options = new T();
    services.GetRequiredService<IConfiguration>().GetSection($"MiniChess:{section}")
        .Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
    return options;
}

// 통합 테스트(WebApplicationFactory)에서 참조한다.
public partial class Program;
