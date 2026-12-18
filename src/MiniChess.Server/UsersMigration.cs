using Microsoft.EntityFrameworkCore;
using MiniChess.Server.Users;

namespace MiniChess.Server;

/// <summary>
/// 서버가 접속을 받기 전에(StartingAsync 는 웹 서버가 열리기 전에 끝난다) 사용자 DB 를 최신 마이그레이션까지 올린다.
/// 연결 문자열이 없거나 DB 에 연결하지 못하면 예외가 나 서버가 시작하지 않는다(DB 없이 도는 방식은 두지 않는다).
/// </summary>
public sealed class UsersMigration : IHostedLifecycleService
{
    private readonly IDbContextFactory<UsersDbContext> _db;
    private readonly ILogger<UsersMigration> _log;

    public UsersMigration(IDbContextFactory<UsersDbContext> db, ILogger<UsersMigration> log)
    {
        _db = db;
        _log = log;
    }

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await UsersDatabase.MigrateAsync(_db, cancellationToken);
        _log.LogInformation("Users database is up to date");
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
