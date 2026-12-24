using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using MiniChess.Protocol;
using MiniChess.Server;
using MiniChess.Server.Accounts;
using MiniChess.Server.Entry;
using MiniChess.Server.Game;
using MiniChess.Server.Lobby;
using MiniChess.Server.Users;
using Serilog;
using Serilog.Extensions.Logging;

// 개발 PC 의 비밀 설정(저장소 맨 위의 .env)을 환경 변수로 넣는다. 설정을 읽기 전에 해야 한다(EnvFile).
EnvFile.Load();
WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// 한 줄 로그 + 시각. 접속/끊김, 세션 생성과 종료, 명령 결과가 남는다. 콘솔과 파일(Log 절)에 같은 수준으로 남는다.
// 주고받은 메시지 본문까지 보려면 appsettings 의 Logging:LogLevel 에 "MiniChess.Server.Connections": "Debug" 를 넣는다.
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss.fff ";
});
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
// DB 에 보낸 SQL 문장 하나하나는 남기지 않는다(실패는 경고 이상으로 남는다). 마이그레이션 적용 로그는 남긴다.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
builder.Services.AddSingleton<ILoggerProvider>(services => FileLog(services.GetRequiredService<LogOptions>()));

// 서버 운영 설정(동시 세션 수, 입장/재접속 시간 등)은 appsettings.json 의 "MiniChess" 절에서 읽는다. 없는 항목은 코드의 기본값을 쓴다.
builder.Services.AddSingleton(services => Settings<ServerOptions>(services, "Server"));
builder.Services.AddSingleton(services => Settings<GameHostOptions>(services, "GameHost"));
builder.Services.AddSingleton(services => Settings<GameSessionOptions>(services, "GameSession"));
builder.Services.AddSingleton(services => Settings<LobbyOptions>(services, "Lobby"));
builder.Services.AddSingleton(services => Settings<LogOptions>(services, "Log"));
builder.Services.AddSingleton(services => Settings<UsersOptions>(services, "Users"));

// 사용자 DB(MySQL). 접속 정보(주소, 계정, 비밀번호)는 비밀이라 UsersDb 절에 항목마다 둔다(개발 PC 는 .env, 운영은 환경 변수. README "사용자 DB").
// 서버가 접속을 받기 전에 스키마를 최신으로 올리고(UsersMigration), DB 에 연결하지 못하면 시작하지 않는다.
builder.Services.AddDbContextFactory<UsersDbContext>((services, options) => UsersDatabase.Configure(options, UsersConnectionString(services)));
builder.Services.AddHostedService<UsersMigration>();
// 비밀번호 해시의 페퍼(서버 비밀 키)도 비밀이라 DB 와 appsettings 에 두지 않고 PasswordPeppers:<번호> 에 둔다(README "사용자 DB"). 없으면 시작하지 않는다.
builder.Services.AddSingleton(services => PasswordHasherFrom(services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<IAccounts, AccountService>();
// 만료된 접속 토큰은 서버가 시작할 때와 그 뒤 Users:AccessTokenCleanupInterval 마다 지운다(AccessTokenCleanup).
builder.Services.AddHostedService<AccessTokenCleanup>();
AccountEndpoints.AddServices(builder.Services);

// 리버스 프록시 뒤에서는 프록시가 보낸 X-Forwarded-For 의 주소를 클라이언트 주소로 쓴다(주소별 연결 제한, /status).
// 같은 PC 의 프록시(루프백)는 기본으로 믿고, 다른 PC 의 프록시는 Server:TrustedProxies 에 넣는다. 믿지 않는 곳에서 온 이 헤더는 무시한다(주소를 속이지 못하게).
builder.Services.AddOptions<ForwardedHeadersOptions>().Configure<ServerOptions>((forwarded, server) =>
{
    forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
    foreach (string proxy in server.TrustedProxies)
        Trust(forwarded, proxy);
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<GameHost>();
builder.Services.AddSingleton<Matchmaker>();
builder.Services.AddSingleton<LobbyEntry>();
builder.Services.AddSingleton<GameEntry>();
builder.Services.AddSingleton<ConnectionRegistry>();
builder.Services.AddSingleton<ClientEntry>();

// 방 목록은 웹 빌드가 다른 주소(페이지 주소)에서 부르므로 그 경로에만 CORS 를 연다(읽기 전용 공개 정보).
const string RoomListCors = "RoomList";
builder.Services.AddCors(options => options.AddPolicy(RoomListCors, policy => policy.AllowAnyOrigin().WithMethods("GET")));

WebApplication app = builder.Build();
app.UseForwardedHeaders();
app.UseWebSockets();
app.UseCors();
// 속도 제한은 프록시가 보낸 클라이언트 주소로 센다(UseForwardedHeaders 뒤). 지금은 게스트 계정 만들기에만 붙는다(AccountEndpoints).
app.UseRateLimiter();

// 서버를 끌 때(Ctrl+C 등): 연결이 끊기기 전에 대기방을 닫고(방에 있던 연결도 닫음), 남은 경기를 승자 없이 끝내고,
// 마지막으로 남은 연결(첫 메시지 전 등)을 닫는다. 이렇게 하지 않으면 서버가 연결을 끊는 순서대로 먼저 끊긴 쪽이 진다.
// 여기서 미리 만들어 두므로 설정 오류도 시작할 때 드러난다(비밀번호 페퍼도 같이 확인한다).
app.Services.GetRequiredService<PasswordHasher>();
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
// 프록시를 거쳐 온 요청은 X-Forwarded-For 의 클라이언트 주소로 보므로 답하지 않는다(프록시가 그 헤더를 보내야 한다. README "리버스 프록시 뒤에 배포할 때").
app.MapGet("/status", (HttpContext context) => IsLocal(context.Connection.RemoteIpAddress)
    ? Results.Json(new { connections = connections.Count, rooms = matchmaker.RoomCount, sessions = games.Count })
    : Results.NotFound());

// 방 목록(HTTP GET, Protocol 의 ProtocolInfo.RoomsPath): 방마다 Id, 인원, 상태(Matchmaker.ListRooms). 로그인 없이 누구나 본다.
// 목록은 계속 바뀌므로 캐시하지 않게 한다(no-store).
// 요청 수 제한은 아직 두지 않는다. 필요해지면 ASP.NET 의 엔드포인트별 제한(RequireRateLimiting)을 여기와 접속 지점에 붙인다.
app.MapGet("/" + ProtocolInfo.RoomsPath, (HttpContext context, Matchmaker rooms) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text(ProtocolJson.Encode(rooms.ListRooms()), "application/json", System.Text.Encoding.UTF8);
    })
    .RequireCors(RoomListCors);

// 계정 HTTP API(Protocol 의 Accounts): 아이디/비밀번호와 게스트의 계정 만들기와 로그인, 내 계정, 닉네임 바꾸기. 규칙은 AccountEndpoints 요약 주석.
AccountEndpoints.Map(app);

// 클라이언트 접속 지점(WebSocket). 메시지 형식은 MiniChess.Protocol.ProtocolJson 참고. 연결 하나의 처리는 ClientEntry 가 맡는다.
// 로비 연결: 대기방 참가(JoinMatch)와 준비. 두 사람이 모두 준비하면 경기 배정(GameAssigned)을 보내고 닫는다. 경기가 끝나면 새 로비 연결로 방에 돌아온다.
// 경로는 ProtocolInfo.LobbyPath(클라이언트의 서버 주소 경로와 같다).
MapClientSocket("/" + ProtocolInfo.LobbyPath,(entry, socket, address, cancellation) => entry.RunLobbyAsync(socket, address, cancellation));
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

// 믿을 프록시 하나(IP 주소, 또는 "주소/길이" 대역)를 더한다. 형식이 틀리면 서버가 시작하지 않는다.
static void Trust(ForwardedHeadersOptions forwarded, string proxy)
{
    string[] parts = proxy.Trim().Split('/');
    if (parts.Length == 1 && IPAddress.TryParse(parts[0], out IPAddress? address))
    {
        forwarded.KnownProxies.Add(address);
        return;
    }

    if (parts.Length == 2 && IPAddress.TryParse(parts[0], out IPAddress? prefix) && int.TryParse(parts[1], out int length)
        && length >= 0 && length <= (prefix.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))
    {
        forwarded.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(prefix, length));
        return;
    }

    throw new FormatException($"MiniChess:Server:TrustedProxies 의 \"{proxy}\" 는 IP 주소나 \"주소/길이\" 대역이 아니다");
}

// 파일 로그: Log:Folder 에 하루 한 파일(server-날짜.log). 어느 수준까지 남길지는 콘솔과 같은 Logging:LogLevel 이 정한다.
// 백그라운드로 쓰므로 잠금 안에서 남기는 로그가 디스크를 기다리지 않는다(밀린 로그가 넘치면 버린다). 폴더를 비우면 쓰지 않는다.
static ILoggerProvider FileLog(LogOptions options)
{
    if (string.IsNullOrWhiteSpace(options.Folder))
        return NullLoggerProvider.Instance;

    Serilog.Core.Logger logger = new LoggerConfiguration()
        .MinimumLevel.Verbose()
        .WriteTo.Async(sink => sink.File(
            Path.Combine(options.Folder, "server-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: options.RetainedFiles,
            rollOnFileSizeLimit: true,
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3} {SourceContext}: {Message:lj}{NewLine}{Exception}"))
        .CreateLogger();
    return new SerilogLoggerProvider(logger, dispose: true);
}

// 사용자 DB 연결 문자열(UsersDb 절, UsersDatabase.ConnectionString). 빠졌거나 틀린 항목이 있으면 어디에 넣는지 알려 주고 멈춘다.
static string UsersConnectionString(IServiceProvider services)
{
    try
    {
        return UsersDatabase.ConnectionString(services.GetRequiredService<IConfiguration>());
    }
    catch (ArgumentException e)
    {
        throw new InvalidOperationException($"{e.Message}. 개발 PC 는 저장소 맨 위의 .env(.env.example 참고), 운영은 환경 변수에 UsersDb__Server 처럼 넣는다(README \"사용자 DB\")", e);
    }
}

// 비밀번호 해시(PasswordHasher). 페퍼는 PasswordPeppers:<번호> = 32바이트 이상 난수의 base64 이고, 새 해시는 가장 큰 번호를 쓴다.
// 없거나 형식이 틀리면 어디에 넣는지 알려 주고 멈춘다. 이미 쓴 번호의 키는 지우거나 바꾸지 않는다(그 번호로 저장한 계정이 로그인하지 못한다).
static PasswordHasher PasswordHasherFrom(IConfiguration configuration)
{
    const string where = "개발 PC 는 저장소 맨 위의 .env(.env.example 참고), 운영은 환경 변수에 PasswordPeppers__1 로 32바이트 이상 난수의 base64 를 넣는다(README \"사용자 DB\")";
    var peppers = new Dictionary<int, byte[]>();
    foreach (IConfigurationSection pepper in configuration.GetSection("PasswordPeppers").GetChildren())
    {
        if (!int.TryParse(pepper.Key, out int id))
            throw new InvalidOperationException($"PasswordPeppers 의 키 \"{pepper.Key}\" 는 번호여야 한다. {where}");
        try
        {
            peppers[id] = Convert.FromBase64String(pepper.Value ?? "");
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"PasswordPeppers:{id} 가 base64 가 아니다. {where}");
        }
    }

    if (peppers.Count == 0)
        throw new InvalidOperationException($"비밀번호 페퍼 PasswordPeppers:1 이 없다. {where}");
    try
    {
        return new PasswordHasher(peppers);
    }
    catch (ArgumentException e)
    {
        throw new InvalidOperationException($"{e.Message}. {where}", e);
    }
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
