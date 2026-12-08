using System.Text.RegularExpressions;

namespace MiniChess.Server.Game.Tests;

/// <summary>좌석 토큰: 짐작할 수 없고, 자기 값만 맞으며, 로그에 값이 드러나지 않는다.</summary>
public class SessionTokenTests
{
    [Fact]
    public void NewTokens_AreUrlSafe_AndAllDifferent()
    {
        List<string> values = Enumerable.Range(0, 200).Select(_ => SessionToken.New().Value).ToList();

        Assert.All(values, value => Assert.Matches(new Regex("^[A-Za-z0-9_-]{43}$"), value));
        Assert.Equal(values.Count, values.Distinct().Count());
    }

    [Fact]
    public void Matches_OnlyItsOwnValue()
    {
        SessionToken token = SessionToken.New();

        Assert.True(token.Matches(token.Value));
        Assert.False(token.Matches(SessionToken.New().Value));
        Assert.False(token.Matches(token.Value[..^1]));
        Assert.False(token.Matches(token.Value + "A"));
        Assert.False(token.Matches(token.Value.ToUpperInvariant() == token.Value ? token.Value.ToLowerInvariant() : token.Value.ToUpperInvariant()));
        Assert.False(token.Matches(""));
        Assert.False(token.Matches(null));
    }

    [Fact]
    public void ToString_DoesNotRevealTheValue()
    {
        SessionToken token = SessionToken.New();

        Assert.DoesNotContain(token.Value, token.ToString());
    }
}
