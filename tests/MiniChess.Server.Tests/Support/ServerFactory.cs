using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MiniChess.Server.Game;

namespace MiniChess.Server.Tests.Support;

/// <summary>테스트용 서버. 경고 이상만 로그에 남겨 테스트 출력이 서버 로그로 덮이지 않게 한다.</summary>
public sealed class ServerFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Warning",
        }));
    }

    /// <summary>설정을 바꾼 새 서버(바꾸지 않은 설정은 코드의 기본값).</summary>
    public WebApplicationFactory<Program> With(
        Action<GameSessionOptions>? game = null, Action<ServerOptions>? server = null, Action<GameHostOptions>? host = null)
    {
        var gameOptions = new GameSessionOptions();
        game?.Invoke(gameOptions);
        var serverOptions = new ServerOptions();
        server?.Invoke(serverOptions);
        var hostOptions = new GameHostOptions();
        host?.Invoke(hostOptions);
        return WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton(gameOptions);
            services.AddSingleton(serverOptions);
            services.AddSingleton(hostOptions);
        }));
    }
}
