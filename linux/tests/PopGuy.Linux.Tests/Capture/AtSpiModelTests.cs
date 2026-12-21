using PopGuy.Linux.Core.Capture;

namespace PopGuy.Linux.Tests.Capture;

public class AtSpiModelTests
{
    [Fact]
    public void DecodeStates_JoinsTwoWordsLowFirst()
    {
        var states = AtSpiModel.DecodeStates([1u << AtSpiModel.StateEditable, 1u << (AtSpiModel.StateReadOnly - 32)]);
        Assert.True(AtSpiModel.IsSet(states, AtSpiModel.StateEditable));
        Assert.True(AtSpiModel.IsSet(states, AtSpiModel.StateReadOnly));
        Assert.False(AtSpiModel.IsSet(states, AtSpiModel.StateFocused));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(new uint[0])]
    public void DecodeStates_BrokenReplyIsEmpty(uint[]? words) => Assert.Equal(0UL, AtSpiModel.DecodeStates(words));

    [Fact]
    public void IsEditable_NeedsEditableAndNotReadOnly()
    {
        Assert.True(AtSpiModel.IsEditable(1UL << AtSpiModel.StateEditable));
        Assert.False(AtSpiModel.IsEditable((1UL << AtSpiModel.StateEditable) | (1UL << AtSpiModel.StateReadOnly)));
        Assert.False(AtSpiModel.IsEditable(0));
    }

    [Fact]
    public void IsSet_OutOfRangeIsFalse()
    {
        Assert.False(AtSpiModel.IsSet(ulong.MaxValue, -1));
        Assert.False(AtSpiModel.IsSet(ulong.MaxValue, 64));
    }

    [Fact]
    public void Password_IsRolePasswordText()
    {
        Assert.True(AtSpiModel.IsPassword(40));
        Assert.False(AtSpiModel.IsPassword(79));
    }

    [Theory]
    [InlineData(5, 2, 100, 2, 5)]
    [InlineData(0, 10, 4, 0, 5)]
    public void ClampRange_OrdersAndCaps(int start, int end, int budget, int expectedStart, int expectedEnd) =>
        Assert.Equal((expectedStart, expectedEnd), AtSpiModel.ClampRange(start, end, budget));

    [Theory]
    [InlineData(3, 3, 10)]
    [InlineData(-1, 4, 10)]
    [InlineData(0, 4, 0)]
    public void ClampRange_RefusesEmptyAndInvalid(int start, int end, int budget) =>
        Assert.Null(AtSpiModel.ClampRange(start, end, budget));

    [Fact]
    public void CleanText_DropsControlsAndNormalizesLineEnds()
    {
        Assert.Equal("a\tb\nc\nd", AtSpiModel.CleanText("a\0\u001b\tb\r\nc\rd", 100, out var truncated));
        Assert.False(truncated);
    }

    [Theory]
    [InlineData("\uFFFC", true)]
    [InlineData("see \uFFFC here", true)]
    [InlineData("plain text", false)]
    [InlineData(null, false)]
    public void HasEmbeddedObjects_SpotsTheObjectReplacementCharacter(string? text, bool expected) =>
        Assert.Equal(expected, AtSpiModel.HasEmbeddedObjects(text));

    [Fact]
    public void CleanText_TruncatesWithoutSplittingASurrogatePair()
    {
        var result = AtSpiModel.CleanText("ab\U0001F600cd", 3, out var truncated);
        Assert.Equal("ab", result);
        Assert.True(truncated);
    }
}
