using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using MySqlConnector;

namespace MiniChess.Server.Users;

/// <summary>
/// 사용자 DB 연결 설정과 스키마 올리기. 서버와 테스트는 접속 설정(UsersDb 절)으로 연결 문자열을 만들고(ConnectionString),
/// 서버, 테스트, 마이그레이션 도구가 모두 Configure 로 같은 설정을 쓴다.
/// </summary>
public static class UsersDatabase
{
    /// <summary>
    /// 대상 MySQL 버전. 정해 두면 설정할 때 DB 에 접속해 버전을 묻지 않는다(마이그레이션 도구는 DB 없이 돈다).
    /// 이보다 새 MySQL 에서도 돈다.
    /// </summary>
    private static readonly MySqlServerVersion ServerVersion = new(new Version(8, 0));

    /// <summary>
    /// 마이그레이션 기록 표도 소문자로 둔다. EF 기본 이름(__EFMigrationsHistory)은 Windows 의 MySQL 이 소문자로 바꿔 저장해,
    /// DB 를 다른 OS 의 MySQL 로 옮기면 기록을 찾지 못하고 마이그레이션을 처음부터 다시 적용하려 한다.
    /// </summary>
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    /// <summary>
    /// DB 접속 설정의 절 이름. 항목마다 한 줄이다(환경 변수로는 UsersDb__Server 처럼). Server, Database, User, Password 는 꼭 있어야 하고,
    /// Port(없으면 3306)와 그 밖의 MySQL 연결 옵션(SslMode 등, MySqlConnector 의 연결 문자열 이름)도 같은 식으로 더한다.
    /// </summary>
    public const string Section = "UsersDb";

    /// <summary>
    /// 설정의 UsersDb 절로 연결 문자열을 만든다. 꼭 있어야 하는 항목이 빠졌거나 MySQL 연결 옵션이 아닌 이름이 있으면 ArgumentException 을 낸다.
    /// 오류에는 항목 이름만 넣고 값은 넣지 않는다(비밀번호가 들어 있다).
    /// </summary>
    public static string ConnectionString(IConfiguration configuration)
    {
        var builder = new MySqlConnectionStringBuilder();
        foreach (IConfigurationSection item in configuration.GetSection(Section).GetChildren())
        {
            if (string.IsNullOrEmpty(item.Value))
                continue;
            try
            {
                builder[item.Key] = item.Value;
            }
            catch (Exception e) when (e is ArgumentException or FormatException or InvalidCastException or OverflowException)
            {
                throw new ArgumentException($"{Section}:{item.Key} 는 MySQL 연결 옵션이 아니거나 그 값의 형식이 틀렸다");
            }
        }

        var missing = new List<string>();
        if (string.IsNullOrEmpty(builder.Server))
            missing.Add("Server");
        if (string.IsNullOrEmpty(builder.Database))
            missing.Add("Database");
        if (string.IsNullOrEmpty(builder.UserID))
            missing.Add("User");
        if (string.IsNullOrEmpty(builder.Password))
            missing.Add("Password");
        if (missing.Count > 0)
            throw new ArgumentException($"사용자 DB 접속 설정에 {string.Join(", ", missing.Select(name => $"{Section}:{name}"))} 가 없다");
        return builder.ConnectionString;
    }

    public static void Configure(DbContextOptionsBuilder options, string connectionString)
    {
        options.UseMySql(connectionString, ServerVersion, mysql => mysql.MigrationsHistoryTable(MigrationsHistoryTable));
    }

    /// <summary>DB 를 최신 마이그레이션까지 올린다(DB 가 없으면 만든다). 이미 최신이면 아무것도 하지 않는다.</summary>
    public static async Task MigrateAsync(IDbContextFactory<UsersDbContext> factory, CancellationToken cancellation = default)
    {
        await using UsersDbContext db = await factory.CreateDbContextAsync(cancellation);
        await db.Database.MigrateAsync(cancellation);
    }

    /// <summary>
    /// 마이그레이션 도구(dotnet ef migrations add)가 모델을 읽을 때 쓴다. 마이그레이션을 만드는 데는 DB 연결이 필요 없어 빈 주소를 준다.
    /// DB 에 적용하는 일은 서버가 시작할 때 한다(MigrateAsync).
    /// </summary>
    internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<UsersDbContext>
    {
        public UsersDbContext CreateDbContext(string[] args)
        {
            var options = new DbContextOptionsBuilder<UsersDbContext>();
            Configure(options, "Server=localhost");
            return new UsersDbContext(options.Options);
        }
    }
}
