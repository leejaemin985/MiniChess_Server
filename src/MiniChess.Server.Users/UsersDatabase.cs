using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MiniChess.Server.Users;

/// <summary>
/// 사용자 DB 연결 설정과 스키마 올리기. 서버, 테스트, 마이그레이션 도구가 모두 Configure 로 같은 설정을 쓴다.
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
