using PopGuy.Linux.Core.Capture;

namespace PopGuy.Linux.Tests.Capture;

public class ProcChildrenTests
{
    [Fact]
    public void Parse_ReadsSpaceSeparatedPids() =>
        Assert.Equal<uint>([12, 345, 6], ProcChildren.Parse("12 345 6 \n", 64));

    [Fact]
    public void Parse_SkipsJunkAndZero() =>
        Assert.Equal<uint>([7, 9], ProcChildren.Parse("7 x -1 0 99999999999 9", 64));

    [Fact]
    public void Parse_IsBounded() =>
        Assert.Equal<uint>([1, 2], ProcChildren.Parse("1 2 3 4", 2));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_EmptyGivesNone(string? content) => Assert.Empty(ProcChildren.Parse(content, 64));

    // pid 1 -> 2, 3; 2 -> 4; 4 -> 5; 5 -> 6. Pid 6 matches.
    private static string? Tree(uint pid) => pid switch { 1 => "2 3", 2 => "4", 4 => "5", 5 => "6", _ => null };

    [Fact]
    public void HasDescendant_FindsAGrandchildWithinDepth() =>
        Assert.True(ProcChildren.HasDescendant(1, Tree, pid => pid == 4, 3, 64, 256));

    [Fact]
    public void HasDescendant_StopsAtTheDepthLimit()
    {
        Assert.True(ProcChildren.HasDescendant(1, Tree, pid => pid == 5, 3, 64, 256));
        Assert.False(ProcChildren.HasDescendant(1, Tree, pid => pid == 6, 3, 64, 256));
    }

    [Fact]
    public void HasDescendant_ReadsNoMoreThanTheTotalBound()
    {
        var reads = 0;
        string? Wide(uint pid) { reads++; return "10 11 12 13"; }
        Assert.False(ProcChildren.HasDescendant(1, Wide, _ => false, 3, 4, 6));
        Assert.True(reads <= 6);
    }

    [Fact]
    public void HasDescendant_NeverMatchesTheRoot() =>
        Assert.False(ProcChildren.HasDescendant(1, _ => null, pid => pid == 1, 3, 64, 256));
}

