using System.Net;
using System.Net.WebSockets;
using MiniChess.Protocol;
using MiniChess.Server;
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
builder.Services.AddSingleton(services => Settings<LobbyOptions>(services, "Lobby"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<GameHost>();
builder.Services.AddSingleton<Matchmaker>();
builder.Services.AddSingleton<Lobby>();
builder.Services.AddSingleton<GameEntry>();
builder.Services.AddSingleton<ConnectionRegistry>();
builder.Services.AddSingleton<ClientEntry>();

// 방 목록은 웹 빌드가 다른 주소(페이지 주소)에서 부르므로 그 경로에만 CORS 를 연다(읽기 전용 공개 정보).
const string RoomListCors = "RoomList";
builder.Services.AddCors(options => options.AddPolicy(RoomListCors, policy => policy.AllowAnyOrigin().WithMethods("GET")));

WebApplication app = builder.Build();
app.UseWebSockets();
app.UseCors();

// 서버를 끌 때(Ctrl+C 등): 연결이 끊기기 전에 대기방을 닫고(방에 있던 연결도 닫음), 남은 경기를 승자 없이 끝내고,
// 마지막으로 남은 연결(첫 메시지 전 등)을 닫는다. 이렇게 하지 않으면 서버가 연결을 끊는 순서대로 먼저 끊긴 쪽이 진다.
// 여기서 미리 만들어 두므로 설정 오류도 시작할 때 드러난다.
Matchmaker matchmaker = app.Services.GetRequiredService<Matchmaker>();
GameHost games = app.Services.GetRequiredService<GameHost>();
ConnectionRegistry connections = app.Services.GetRequiredService<ConnectionRegistry>();
app.Lifetime.ApplicationStopping.Register(() =>
{
    matchmaker.Shutdown();
    games.Shutdown();
    connections.Shutdown();
});

app.MapGet("/", () => "MiniChess server");

// 운영 확인: 지금 연결 수, 대기방 수(경기 중인 방 포함), 도는 경기 수. 서버가 도는 PC 에서 접속할 때만 답한다.
app.MapGet("/status", (HttpContext context) => IsLocal(context.Connection.RemoteIpAddress)
    ? Results.Json(new { connections = connections.Count, rooms = matchmaker.RoomCount, sessions = games.Count })
    : Results.NotFound());

// 방 목록(HTTP GET, Protocol 의 ProtocolInfo.RoomsPath): 방마다 Id, 인원, 상태(Matchmaker.ListRooms). 로그인 없이 누구나 본다.
// 요청 수 제한은 아직 두지 않는다. 필요해지면 ASP.NET 의 엔드포인트별 제한(RequireRateLimiting)을 여기와 접속 지점에 붙인다.
app.MapGet("/" + ProtocolInfo.RoomsPath, (HttpContext context, Matchmaker rooms) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text(ProtocolJson.Encode(rooms.ListRooms()), "application/json", System.Text.Encoding.UTF8);
    })
    .RequireCors(RoomListCors);

// 클라이언트 접속 지점(WebSocket). 메시지 형식은 MiniChess.Protocol.ProtocolJson 참고. 연결 하나의 처리는 ClientEntry 가 맡는다.
// 로비 연결: 대기방 참가(JoinMatch)와 준비. 두 사람이 모두 준비하면 경기 배정(GameAssigned)을 보내고 닫는다. 경기가 끝나면 새 로비 연결로 방에 돌아온다.
MapClientSocket("/ws", (entry, socket, address, cancellation) => entry.RunLobbyAsync(socket, address, cancellation));
// 인게임 연결: 배정받은 세션 Id 와 좌석 토큰으로 입장(EnterGame)해 경기를 한다. 경로는 로비 주소에 대한 상대 경로(ProtocolInfo.GamePath).
MapClientSocket("/" + ProtocolInfo.GamePath, (entry, socket, address, cancellation) => entry.RunGameAsync(socket, address, cancellation));

app.Run();

// WebSocket 요청만 받아 run 에 넘긴다(보낸 쪽 주소와 함께).
void MapClientSocket(string path, Func<ClientEntry, WebSocket, IPAddress?, CancellationToken, Task> run)
{
    app.Map(path, async (HttpContext context, ClientEntry entry) =>
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        await run(entry, socket, context.Connection.RemoteIpAddress, context.RequestAborted);
    });
}

// 서버가 도는 PC 에서 온 요청인지(루프백 주소). 주소를 모르면 아니다.
static bool IsLocal(IPAddress? address) => address != null && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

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
