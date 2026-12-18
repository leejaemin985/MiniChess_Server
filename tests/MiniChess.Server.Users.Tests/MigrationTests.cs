using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MiniChess.Server.Users.Tests;

/// <summary>마이그레이션이 지금 모델과 맞는지. 마이그레이션을 적용해 보는 일은 TestDatabase 가 한다. 이 테스트는 DB 없이 돈다.</summary>
public class MigrationTests
{
    [Fact]
    public void Model_HasNoChangesMissingAMigration()
    {
        using UsersDbContext db = new UsersDatabase.DesignTimeFactory().CreateDbContext(Array.Empty<string>());
        IModel? snapshot = db.GetService<IMigrationsAssembly>().ModelSnapshot?.Model;
        Assert.NotNull(snapshot);
        if (snapshot is IMutableModel mutable)
            snapshot = mutable.FinalizeModel();
        snapshot = db.GetService<IModelRuntimeInitializer>().Initialize(snapshot);

        bool changed = db.GetService<IMigrationsModelDiffer>()
            .HasDifferences(snapshot.GetRelationalModel(), db.GetService<IDesignTimeModel>().Model.GetRelationalModel());

        Assert.False(changed, "UsersDbContext 모델이 바뀌었는데 마이그레이션이 없다. dotnet ef migrations add <이름> --project src/MiniChess.Server.Users --output-dir Migrations 로 만든다(README \"DB 스키마 변경\")");
    }
}
