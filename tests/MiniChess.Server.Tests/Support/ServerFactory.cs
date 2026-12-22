using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MiniChess.Server.Game;
using MiniChess.Server.Lobby;
using MiniChess.Server.Users;

namespace MiniChess.Server.Tests.Support;

/// <summary>
/// 테스트용 서버. 경고 이상만 콘솔 로그에 남겨 테스트 출력이 서버 로그로 덮이지 않게 하고, 파일 로그는 쓰지 않는다.
/// 사용자 DB 는 쓰지 않는다. 시작할 때의 마이그레이션(UsersMigration)을 빼고 계정은 메모리 가짜(FakeAccounts.Shared)로 바꾸므로 MySQL 없이 돈다
/// (DB 는 MiniChess.Server.Users.Tests 가 본다).
/// </summary>
public sealed class ServerFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Warning",
            ["MiniChess:Log:Folder"] = "",
            // 서버는 페퍼 없이 시작하지 않는다. 계정은 가짜라 이 값으로 해시하지는 않는다.
            ["PasswordPeppers:1"] = Convert.ToBase64String(new byte[PasswordHasher.MinPepperBytes]),
        }));
        builder.ConfigureServices(services =>
        {
            foreach (ServiceDescriptor migration in services.Where(s => s.ImplementationType == typeof(UsersMigration)).ToList())
                services.Remove(migration);
            services.AddSingleton<IAccounts>(FakeAccounts.Shared);
        });
    }

    /// <summary>
    /// 설정을 바꾼 새 서버(바꾸지 않은 설정은 코드의 기본값).
    /// remoteAddress 를 주면 모든 요청이 그 주소에서 온 것으로 보인다(테스트 서버는 보낸 쪽 주소가 없다).
    /// </summary>
    public WebApplicationFactory<Program> With(
        Action<GameSessionOptions>? game = null, Action<ServerOptions>? server = null, Action<GameHostOptions>? host = null,
        Action<LobbyOptions>? lobby = null, IPAddress? remoteAddress = null)
    {
        var gameOptions = new GameSessionOptions();
        game?.Invoke(gameOptions);
        var serverOptions = new ServerOptions();
        server?.Invoke(serverOptions);
        var hostOptions = new GameHostOptions();
        host?.Invoke(hostOptions);
        var lobbyOptions = new LobbyOptions();
        lobby?.Invoke(lobbyOptions);
        return WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton(gameOptions);
            services.AddSingleton(serverOptions);
            services.AddSingleton(hostOptions);
            services.AddSingleton(lobbyOptions);
            if (remoteAddress != null)
                services.AddTransient<IStartupFilter>(_ => new RemoteAddressFilter(remoteAddress));
        }));
    }

    /// <summary>요청마다 보낸 쪽 주소를 정해 둔 값으로 바꾼다.</summary>
    private sealed class RemoteAddressFilter : IStartupFilter
    {
        private readonly IPAddress _address;

        public RemoteAddressFilter(IPAddress address)
        {
            _address = address;
        }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use((context, nextMiddleware) =>
                {
                    context.Connection.RemoteIpAddress = _address;
                    return nextMiddleware(context);
                });
                next(app);
            };
        }
    }
}
