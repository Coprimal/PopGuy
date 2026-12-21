using PopGuy.Linux.Core.SystemServices;

namespace PopGuy.Linux.Tests.SystemServices;

public class ProcStatTests
{
    private const string Tail = " S 1 4242 4242 0 -1 4194304 100 0 0 0 5 6 0 0 20 0 1 0 987654 1000 200 18446744073709551615";

    [Fact]
    public void Parse_ReadsParentGroupAndStartTime() =>
        Assert.Equal(new ProcStat(1, 4242, 987654), ProcStat.Parse("123 (bash)" + Tail));

    [Fact]
    public void Parse_HandlesSpacesAndParenthesesInComm() =>
        Assert.Equal(new ProcStat(1, 4242, 987654), ProcStat.Parse("123 (a b) c)" + Tail));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123 bash S 1")]
    [InlineData("123 (bash) S 1 2")]
    [InlineData("123 (bash) S x y z 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0")]
    public void Parse_ReturnsNullWhenMalformed(string? content) => Assert.Null(ProcStat.Parse(content));
}
