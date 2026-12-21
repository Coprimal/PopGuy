using PopGuy.Linux.Core.SystemServices;

namespace PopGuy.Linux.Tests.SystemServices;

public class DesktopExecTests
{
    [Fact]
    public void PathWithSpaceDollarAndQuoteEncodesToTheExactExecValue()
    {
        // Quoting escapes " ` $ \ with a backslash, then the file's string escaping doubles every backslash:
        // the file holds \\" \\` \\$ \\\\ and a literal % as %%.
        Assert.Equal(@"""/opt/My App/\\$HOME\\""x""", DesktopExec.Quote("/opt/My App/$HOME\"x"));
    }
}
