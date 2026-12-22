namespace MiniChess.Server.Tests;

/// <summary>비밀 설정 파일(.env) 읽기: 줄 형식, 따옴표와 특수 문자, 이미 있는 환경 변수, 형식 오류. 임시 파일과 테스트마다 다른 환경 변수 이름으로 본다.</summary>
public sealed class EnvFileTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    private readonly string _prefix = "MINICHESS_ENVFILE_TEST_" + Guid.NewGuid().ToString("N")[..8] + "_";
    private readonly List<string> _names = new();

    public void Dispose()
    {
        File.Delete(_path);
        foreach (string name in _names)
            Environment.SetEnvironmentVariable(name, null);
    }

    // 이름=값 줄을 넣고, 빈 줄과 # 줄은 건너뛴다. 값은 첫 = 뒤 전부이고 앞뒤 공백만 벗긴다.
    [Fact]
    public void Load_SetsEachNameValueLine_AndSkipsCommentsAndBlankLines()
    {
        Write("# 주석", "", $"  {Name("A")} = Server=localhost;Password=pw  ", $"{Name("B")}=b");

        EnvFile.Load(_path);

        Assert.Equal("Server=localhost;Password=pw", Get("A"));
        Assert.Equal("b", Get("B"));
    }

    // 값을 감싼 따옴표 한 쌍만 벗기고, $ 와 \ 와 안쪽 따옴표는 그대로 둔다(비밀번호가 바뀌지 않게).
    [Fact]
    public void Load_StripsOneSurroundingQuotePair_AndKeepsSpecialCharacters()
    {
        Write($"{Name("A")}=\"p$ss\\w\"", $"{Name("B")}='x'", $"{Name("C")}=a\"b", $"{Name("D")}=$HOME");

        EnvFile.Load(_path);

        Assert.Equal("p$ss\\w", Get("A"));
        Assert.Equal("x", Get("B"));
        Assert.Equal("a\"b", Get("C"));
        Assert.Equal("$HOME", Get("D"));
    }

    // 이미 있는 환경 변수는 덮지 않는다(운영과 CI 의 환경 변수가 이긴다). 빈 값은 넣지 않는다.
    [Fact]
    public void Load_KeepsExistingVariables_AndIgnoresEmptyValues()
    {
        Environment.SetEnvironmentVariable(Name("A"), "from environment");
        Write($"{Name("A")}=from file", $"{Name("B")}=");

        EnvFile.Load(_path);

        Assert.Equal("from environment", Get("A"));
        Assert.Null(Get("B"));
    }

    // 형식이 틀린 줄은 줄 번호만 알리고 멈춘다. 줄 내용(비밀일 수 있다)은 알리지 않는다.
    [Theory]
    [InlineData("secret-without-name")]
    [InlineData("=secret")]
    [InlineData("two words=secret")]
    public void Load_RefusesABadLine_WithoutShowingIt(string bad)
    {
        Write("# 주석", bad);

        FormatException error = Assert.Throws<FormatException>(() => EnvFile.Load(_path));

        Assert.Contains("2번째 줄", error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }

    private string Name(string key)
    {
        string name = _prefix + key;
        if (!_names.Contains(name))
            _names.Add(name);
        return name;
    }

    private string? Get(string key) => Environment.GetEnvironmentVariable(Name(key));

    private void Write(params string[] lines) => File.WriteAllLines(_path, lines);
}
