using PopGuy.Linux.Core.Shell;

namespace PopGuy.Linux.Tests.Shell;

// The user's other extensions live in enabled-extensions: a list that is not read exactly is never rewritten.
public sealed class GSettingsTextTests
{
    [Theory]
    [InlineData("[]", new string[0])]
    [InlineData("@as []", new string[0])]
    [InlineData("['a@b', \"c@d\"]\n", new[] { "a@b", "c@d" })]
    [InlineData("['it\\'s']", new[] { "it's" })]
    public void ParsesStringArrays(string text, string[] expected) =>
        Assert.Equal(expected, GSettingsText.ParseStringArray(text));

    [Theory]
    [InlineData("")]
    [InlineData("['a'")]
    [InlineData("['a' 'b']")]
    [InlineData("['a'] x")]
    [InlineData("[1]")]
    [InlineData("['a\\n']")]
    public void RejectsAnythingElse(string text) => Assert.Null(GSettingsText.ParseStringArray(text));

    [Fact]
    public void FormatRoundTrips()
    {
        string[] items = ["a@b", "it's", "back\\slash"];
        Assert.Equal(items, GSettingsText.ParseStringArray(GSettingsText.FormatStringArray(items)));
    }
}
