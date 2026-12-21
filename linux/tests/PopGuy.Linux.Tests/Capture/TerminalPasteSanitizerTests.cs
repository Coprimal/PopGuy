using PopGuy.Linux.Core.Capture;

namespace PopGuy.Linux.Tests.Capture;

public class TerminalPasteSanitizerTests
{
    [Fact]
    public void BracketedPasteEnd_EscIsStripped()
    {
        Assert.Equal("a[201~rm -rf ~", TerminalPasteSanitizer.Sanitize("a\u001b[201~rm -rf ~"));
    }

    [Theory]
    [InlineData("one\ntwo", "one two")]
    [InlineData("one\r\ntwo", "one two")]
    [InlineData("one\n\n\r\r\ntwo", "one two")]
    [InlineData("one \ntwo", "one two")]
    [InlineData("\nlead", "lead")]
    [InlineData("trail\n", "trail")]
    public void Newlines_BecomeOneSpace(string input, string expected) =>
        Assert.Equal(expected, TerminalPasteSanitizer.Sanitize(input));

    [Fact]
    public void Tab_IsKept() => Assert.Equal("a\tb", TerminalPasteSanitizer.Sanitize("a\tb"));

    [Theory]
    [InlineData("a\u0000b\u0007c\u0008d\u007fe", "abcde")]
    [InlineData("a\u0080b\u009bc\u009fd", "abcd")]
    [InlineData("a\u001bb", "ab")]
    public void ControlCharacters_AreStripped(string input, string expected) =>
        Assert.Equal(expected, TerminalPasteSanitizer.Sanitize(input));

    [Fact]
    public void UnicodeAndEmoji_AreKept()
    {
        const string text = "caf\u00e9 \u65e5\u672c\u8a9e \ud83d\ude00 \u00a0x \u00a1";
        Assert.Equal(text, TerminalPasteSanitizer.Sanitize(text));
    }

    [Fact]
    public void Empty_StaysEmpty() => Assert.Equal("", TerminalPasteSanitizer.Sanitize(""));
}
