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
}
