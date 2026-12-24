using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MiniChess.Server.Accounts;
using MiniChess.Server.Tests.Support;
using MiniChess.Server.Users;

namespace MiniChess.Server.Tests;

/// <summary>
/// 만료된 접속 토큰 정리(AccessTokenCleanup): 시작할 때 한 번, 그 뒤 주기마다 지우고, 지우지 못해도 다음 주기에 다시 한다.
/// 가짜 계정(FakeAccounts)과 가짜 시계로 본다. 실제로 지우는 규칙은 MiniChess.Server.Users.Tests 가 본다.
/// </summary>
public class AccessTokenCleanupTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly FakeAccounts _accounts = new();
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task DeletesWhenTheServerStarts_ThenEveryInterval()
    {
        using AccessTokenCleanup cleanup = Create();
        await cleanup.StartAsync(CancellationToken.None);
        await MatchSteps.WaitUntilAsync(() => _accounts.Cleanups == 1);

        _time.Advance(Interval - TimeSpan.FromSeconds(1));
        Assert.Equal(1, _accounts.Cleanups);

        _time.Advance(TimeSpan.FromSeconds(1));
        await MatchSteps.WaitUntilAsync(() => _accounts.Cleanups == 2);

        _time.Advance(Interval);
        await MatchSteps.WaitUntilAsync(() => _accounts.Cleanups == 3);
        await cleanup.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Failure_IsRetriedAtTheNextInterval()
    {
        _accounts.CleanupError = new InvalidOperationException("DB 끊김");
        using AccessTokenCleanup cleanup = Create();
        await cleanup.StartAsync(CancellationToken.None);
        await MatchSteps.WaitUntilAsync(() => _accounts.Cleanups == 1);

        _accounts.CleanupError = null;
        _time.Advance(Interval);
        await MatchSteps.WaitUntilAsync(() => _accounts.Cleanups == 2);
        Assert.NotEqual(TaskStatus.Faulted, cleanup.ExecuteTask!.Status);
        await cleanup.StopAsync(CancellationToken.None);
        Assert.Equal(TaskStatus.RanToCompletion, cleanup.ExecuteTask.Status);
    }

    [Fact]
    public void ZeroInterval_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => new AccessTokenCleanup(
            _accounts, new UsersOptions { AccessTokenCleanupInterval = TimeSpan.Zero }, _time, NullLogger<AccessTokenCleanup>.Instance));
    }

    private AccessTokenCleanup Create() =>
        new(_accounts, new UsersOptions { AccessTokenCleanupInterval = Interval }, _time, NullLogger<AccessTokenCleanup>.Instance);
}
