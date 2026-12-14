using PopGuy.Core.Providers;

namespace PopGuy.Tests.Core;

// Contract: the "Load models" picker's search (ModelSearchTests.swift). Every word must match, whole-word hits rank
// above scattered letters, segment edges rank higher, ties go to the shorter id and then keep the list order.
public sealed class ModelSearchTests
{
    private static readonly string[] Models =
    [
        "anthropic/claude-3.5-sonnet",
        "anthropic/claude-sonnet-4",
        "openai/gpt-4o-mini",
        "openai/gpt-4o",
        "google/gemini-2.5-flash",
        "qwen/qwen3-coder",
    ];

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankQueryKeepsTheWholeListInOrder(string query) =>
        Assert.Equal(Models, ModelSearch.Filter(Models, query));

    [Fact]
    public void MatchingIgnoresCaseAndNeedsEveryWord()
    {
        Assert.Equal(["anthropic/claude-sonnet-4"], ModelSearch.Filter(Models, "CLAUDE sonnet 4"));
        Assert.Empty(ModelSearch.Filter(Models, "gemini coder"));
    }

    [Fact]
    public void ScatteredLettersMatchBelowWholeWordHits()
    {
        Assert.Equal(["google/gemini-2.5-flash"], ModelSearch.Filter(Models, "gflash"));
        Assert.Equal(["qwen/qwen3-coder"], ModelSearch.Filter(Models, "qcoder"));
        // Whole "abc" (longer id) beats the scattered a-b-c.
        Assert.Equal(["long/vendor/abcdef", "x/a-b-c"], ModelSearch.Filter(["x/a-b-c", "long/vendor/abcdef"], "abc"));
    }

    [Fact]
    public void EqualScoresGoToTheShorterIdThenKeepTheListOrder()
    {
        Assert.Equal(["openai/gpt-4o", "openai/gpt-4o-mini"], ModelSearch.Filter(Models, "gpt-4o"));
        Assert.Equal("openai/gpt-4o", ModelSearch.Filter(Models, "openai/gpt-4o")[0]);
        Assert.Equal(["anthropic/claude-sonnet-4", "anthropic/claude-3.5-sonnet"], ModelSearch.Filter(Models, "claude"));
        Assert.Equal(["b/x-1", "a/x-2"], ModelSearch.Filter(["b/x-1", "a/x-2"], "x"));
    }

    [Fact]
    public void NoMatchGivesAnEmptyList() => Assert.Empty(ModelSearch.Filter(Models, "llama"));
}
