using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using MySqlConnector;

namespace MiniChess.Server.Users.Tests.Support;

/// <summary>
/// 테스트 실행 하나가 쓰는 DB. 서버의 연결 문자열에서 DB 이름만 minichess_test_(무작위) 로 바꿔 새로 만들고 마이그레이션을 적용한다(마이그레이션도 같이 시험한다).
/// 실행이 끝나면 지운다. 테스트끼리는 같은 DB 를 쓰므로 각 테스트는 자기가 만든 계정만 본다.
/// </summary>
public sealed class TestDatabase : IAsyncLifetime
{
    /// <summary>서버 프로젝트(MiniChess.Server.csproj)의 UserSecretsId. 개발 PC 에서는 서버와 같은 연결 문자열을 쓴다.</summary>
    private const string ServerUserSecretsId = "29d3b2e1-6fe2-4fe0-a79a-ae69d41c16b4";

    public TestDatabase()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddUserSecrets(ServerUserSecretsId)
            .AddEnvironmentVariables()
            .Build();
        string? connectionString = configuration.GetConnectionString("Users");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("사용자 DB 테스트에는 MySQL 연결 문자열이 필요하다. 서버의 user-secrets 나 환경 변수 ConnectionStrings__Users 에 넣는다(README \"사용자 DB\")");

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
