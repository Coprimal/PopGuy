using System.Diagnostics;
using PopGuy.Linux.Core.Composer;

namespace PopGuy.Linux.Tests.Composer;

public class ShellRcBlockTests
{
    private const string Body = "export VISUAL='/home/u/.local/bin/popguy-edit'";
    private const string Rc = "# my rc\nalias ll='ls -l'\n\nexport FOO=1\n";

    [Fact]
    public void Insert_AddsTheMarkedBlockAfterABlankLine()
    {
        var result = ShellRcBlock.Insert(Rc, Body);
        Assert.Equal(Rc + "\n" + ShellRcBlock.BeginMarker + "\n" + Body + "\n" + ShellRcBlock.EndMarker + "\n", result);
    }

    [Fact]
    public void Insert_IsIdempotent()
    {
        var once = ShellRcBlock.Insert(Rc, Body);
        Assert.Equal(once, ShellRcBlock.Insert(once, Body));
    }

    [Fact]
    public void Insert_ReplacesTheBodyInPlace()
    {
        var once = ShellRcBlock.Insert(Rc + "export LAST=1\n", Body);
        var twice = ShellRcBlock.Insert(once, "export VISUAL='/usr/bin/popguy-edit'");
        Assert.Contains("export VISUAL='/usr/bin/popguy-edit'", twice);
        Assert.DoesNotContain("/home/u/", twice);
        Assert.Equal(1, twice.Split(ShellRcBlock.BeginMarker).Length - 1);
        Assert.EndsWith("export LAST=1\n\n" + ShellRcBlock.BeginMarker + "\nexport VISUAL='/usr/bin/popguy-edit'\n" + ShellRcBlock.EndMarker + "\n", twice);
    }

    [Fact]
    public void Remove_LeavesEveryOtherLineByteIdentical()
    {
        var text = "a\r\nb  \n\n" + ShellRcBlock.BeginMarker + "\n" + Body + "\n" + ShellRcBlock.EndMarker + "\n\tc\n# end";
        Assert.Equal("a\r\nb  \n\tc\n# end", ShellRcBlock.Remove(text));
    }

    [Fact]
    public void Remove_WithoutABlockReturnsTheTextUnchanged() => Assert.Equal(Rc, ShellRcBlock.Remove(Rc));

    [Fact]
    public void InsertThenRemove_RoundTrips()
    {
        Assert.Equal(Rc, ShellRcBlock.Remove(ShellRcBlock.Insert(Rc, Body)));
        Assert.Equal("", ShellRcBlock.Remove(ShellRcBlock.Insert("", Body)));
    }

    [Fact]
    public void Status_ReportsAbsentPresentAndUnterminated()
    {
        Assert.Equal(ShellRcBlockStatus.Absent, ShellRcBlock.Status(Rc));
        var with = ShellRcBlock.Insert(Rc, Body);
        Assert.Equal(ShellRcBlockStatus.Present, ShellRcBlock.Status(with));
        Assert.Equal(Body, ShellRcBlock.Body(with));
        Assert.Equal(ShellRcBlockStatus.Unterminated, ShellRcBlock.Status(Rc + ShellRcBlock.BeginMarker + "\nexport X=1\n"));
        Assert.Null(ShellRcBlock.Body(Rc));
    }

    [Fact]
    public void UnterminatedBlock_IsRefusedByInsertAndRemove()
    {
        var broken = Rc + ShellRcBlock.BeginMarker + "\nexport X=1\n";
        Assert.Throws<FormatException>(() => ShellRcBlock.Insert(broken, Body));
        Assert.Throws<FormatException>(() => ShellRcBlock.Remove(broken));
    }

    [Theory]
    [InlineData("", "''")]
    [InlineData("a b", "'a b'")]
    [InlineData("it's", @"'it'\''s'")]
    [InlineData("$(x)", "'$(x)'")]
    [InlineData("`x`", "'`x`'")]
    [InlineData("a\nb", "'a\nb'")]
    public void ShellQuote_QuotesTheWholeString(string input, string expected) =>
        Assert.Equal(expected, ShellQuote.Quote(input));

    [Fact]
    public void ShellQuote_RejectsNul() => Assert.Throws<ArgumentException>(() => ShellQuote.Quote("a\0b"));

    [Fact]
    public void ShellQuote_ThroughShPrintsThePathUnchanged()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows() && File.Exists("/bin/sh"), "needs a POSIX /bin/sh");
        const string path = "/tmp/x $(touch pwned) `id` it's a\"b/popguy-edit";
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("printf %s " + ShellQuote.Quote(path));
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(path, output);
    }
}
