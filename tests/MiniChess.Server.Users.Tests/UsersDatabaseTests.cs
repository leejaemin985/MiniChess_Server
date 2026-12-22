using Microsoft.Extensions.Configuration;
using MySqlConnector;

namespace MiniChess.Server.Users.Tests;

/// <summary>DB 접속 설정(UsersDb 절)으로 연결 문자열 만들기: 항목, 그 밖의 연결 옵션, 빠진 항목, 틀린 이름. DB 없이 돈다.</summary>
public class UsersDatabaseTests
{
    // 항목마다 한 줄인 설정이 연결 문자열 하나가 된다. 비밀번호에 ; 와 = 가 있어도 그대로다. 그 밖의 연결 옵션도 넘어간다.
    [Fact]
    public void ConnectionString_IsBuiltFromEachItem_AndPassesOtherOptions()
    {
        var built = new MySqlConnectionStringBuilder(UsersDatabase.ConnectionString(Settings(
            ("Server", "db.example"), ("Port", "3307"), ("Database", "minichess"), ("User", "minichess"), ("Password", "p;w=d"), ("SslMode", "Required"))));

        Assert.Equal("db.example", built.Server);
        Assert.Equal(3307u, built.Port);
        Assert.Equal("minichess", built.Database);
        Assert.Equal("minichess", built.UserID);
        Assert.Equal("p;w=d", built.Password);
        Assert.Equal(MySqlSslMode.Required, built.SslMode);
    }

    // 꼭 있어야 하는 항목이 빠지면(빈 값 포함) 그 이름을 모두 알린다. 포트는 없으면 기본 포트를 쓴다.
    [Fact]
    public void ConnectionString_NamesEveryMissingItem()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => UsersDatabase.ConnectionString(Settings(("Server", "localhost"), ("Password", ""))));

        Assert.Contains("UsersDb:Database", error.Message);
        Assert.Contains("UsersDb:User", error.Message);
        Assert.Contains("UsersDb:Password", error.Message);
        Assert.DoesNotContain("UsersDb:Server", error.Message);
        Assert.DoesNotContain("UsersDb:Port", error.Message);
    }

    // MySQL 연결 옵션이 아닌 이름이나 형식이 틀린 값은 그 이름만 알린다(값은 비밀일 수 있어 알리지 않는다).
    [Theory]
    [InlineData("Passwrod", "secret")]
    [InlineData("Port", "secret")]
    public void ConnectionString_RefusesABadItem_WithoutShowingItsValue(string name, string value)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => UsersDatabase.ConnectionString(Settings(
            ("Server", "localhost"), ("Database", "minichess"), ("User", "minichess"), ("Password", "pw"), (name, value))));

        Assert.Contains($"UsersDb:{name}", error.Message);
        Assert.DoesNotContain(value, error.Message);
    }

    private static IConfiguration Settings(params (string Name, string Value)[] items) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(items.Select(item => new KeyValuePair<string, string?>($"{UsersDatabase.Section}:{item.Name}", item.Value)))
            .Build();
}
