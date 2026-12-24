using MiniChess.Server.Users;

namespace MiniChess.Server.Accounts;

/// <summary>
/// 만료된 접속 토큰을 사용자 DB 에서 지운다(IAccounts.DeleteExpiredAccessTokensAsync). 서버가 시작할 때 한 번, 그 뒤 UsersOptions.AccessTokenCleanupInterval 마다 한다.
/// 시작할 때의 마이그레이션(UsersMigration)은 웹 서버가 열리기 전에 끝나므로 그 뒤에 돈다.
/// 지우지 못하면(DB 끊김 등) 경고만 남기고 다음 주기에 다시 한다. 서버는 계속 돈다.
/// </summary>
public sealed class AccessTokenCleanup : BackgroundService
{
    private readonly IAccounts _accounts;
    private readonly TimeSpan _interval;
    private readonly TimeProvider _time;
    private readonly ILogger<AccessTokenCleanup> _log;

    /// <exception cref="ArgumentException">AccessTokenCleanupInterval 이 0 이하다.</exception>
    public AccessTokenCleanup(IAccounts accounts, UsersOptions options, TimeProvider time, ILogger<AccessTokenCleanup> log)
    {
        if (options.AccessTokenCleanupInterval <= TimeSpan.Zero)
            throw new ArgumentException("UsersOptions.AccessTokenCleanupInterval 은 0 보다 길어야 한다", nameof(options));

        _accounts = accounts;
        _interval = options.AccessTokenCleanupInterval;
        _time = time;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval, _time);
        try
        {
            do
            {
                await CleanUpAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 서버를 끈다.
        }
    }

    private async Task CleanUpAsync(CancellationToken cancellation)
    {
        try
        {
            int deleted = await _accounts.DeleteExpiredAccessTokensAsync(cancellation);
            if (deleted > 0)
                _log.LogInformation("Deleted {Count} expired access tokens", deleted);
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            _log.LogWarning(e, "Could not delete expired access tokens, trying again in {Interval}", _interval);
        }
    }
}
