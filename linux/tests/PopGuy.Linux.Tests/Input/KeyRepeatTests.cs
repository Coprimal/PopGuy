using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Tests.Input;

public class KeyRepeatTests
{
    [Theory]
    [InlineData(null, "uint32 500", "uint32 30")]
    [InlineData("garbage", "uint32 500", "uint32 30")]
    [InlineData("true", null, "uint32 30")]
    [InlineData("true", "uint32 500", "abc")]
    [InlineData("true", "uint32 99999", "uint32 30")]
    public void Unreadable_GivesUnknownWait(string? repeat, string? delay, string? interval) =>
        Assert.Equal(KeyRepeat.UnknownWait, KeyRepeat.ReleaseWait(repeat, delay, interval));

    [Fact]
    public void RepeatOff_GivesShortWait() =>
        Assert.Equal(KeyRepeat.NoRepeatWait, KeyRepeat.ReleaseWait("false\n", null, null));

    [Fact]
    public void ReadableSettings_UseTheLongerOfDelayAndInterval()
    {
        Assert.Equal(500 + KeyRepeat.Margin, KeyRepeat.ReleaseWait("true", "uint32 500", "uint32 30"));
        Assert.Equal(600 + KeyRepeat.Margin, KeyRepeat.ReleaseWait("true", "uint32 100", "600"));
    }
}
