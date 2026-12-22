using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using MySqlConnector;

namespace MiniChess.Server.Users.Tests.Support;

/// <summary>
/// 테스트 실행 하나가 쓰는 DB. 서버의 연결 문자열에서 DB 이름만 minichess_test_(무작위) 로 바꿔 새로 만들고 마이그레이션을 적용한다(마이그레이션도 같이 시험한다).
/// 실행이 끝나면 지운다. 테스트끼리는 같은 DB 를 쓰므로 각 테스트는 자기가 만든 계정만 본다.
/// 접속 설정(UsersDb 절)은 서버와 같은 곳(저장소 맨 위의 .env, 없으면 환경 변수)에서 읽는다(서버의 EnvFile 을 같이 컴파일한다).
/// </summary>
public sealed class TestDatabase : IAsyncLifetime
{
    public TestDatabase()
    {
        EnvFile.Load();
        IConfiguration configuration = new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .Build();
        string connectionString;
        try
        {
            connectionString = UsersDatabase.ConnectionString(configuration);
        }
        catch (ArgumentException e)
        {
            throw new InvalidOperationException($"사용자 DB 테스트에는 MySQL 접속 설정이 필요하다. {e.Message}. 저장소 맨 위의 .env(.env.example 참고)나 환경 변수 UsersDb__Server 처럼 넣는다(README \"사용자 DB\")", e);
        }

        var builder = new MySqlConnectionStringBuilder(connectionString) { Database = "minichess_test_" + Guid.NewGuid().ToString("N")[..8] };
        var options = new DbContextOptionsBuilder<UsersDbContext>();
        UsersDatabase.Configure(options, builder.ConnectionString);
        Factory = new Factory(options.Options);
    }

    public IDbContextFactory<UsersDbContext> Factory { get; }

    public Task InitializeAsync() => UsersDatabase.MigrateAsync(Factory);

    public async Task DisposeAsync()
    {
        await using UsersDbContext db = Factory.CreateDbContext();
        await db.Database.EnsureDeletedAsync();
    }
}

internal sealed class Factory : IDbContextFactory<UsersDbContext>
{
    private readonly DbContextOptions<UsersDbContext> _options;

    public Factory(DbContextOptions<UsersDbContext> options)
    {
        _options = options;
    }

    public UsersDbContext CreateDbContext() => new(_options);
}

[CollectionDefinition(Name)]
public sealed class DatabaseCollection : ICollectionFixture<TestDatabase>
{
    public const string Name = "Users database";
}
