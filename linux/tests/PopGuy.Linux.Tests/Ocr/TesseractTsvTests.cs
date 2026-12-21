using PopGuy.Linux.Core.Ocr;

namespace PopGuy.Linux.Tests.Ocr;

public sealed class TesseractTsvTests
{
    private const string Header = "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext";

    [Fact]
    public void Parse_RecordedSample_JoinsWordsPerLineAndLinesByNewline()
    {
        var tsv = string.Join('\n',
            Header,
            "1\t1\t0\t0\t0\t0\t0\t0\t300\t100\t-1\t",
            "2\t1\t1\t0\t0\t0\t10\t10\t200\t60\t-1\t",
            "3\t1\t1\t1\t0\t0\t10\t10\t200\t60\t-1\t",
            "4\t1\t1\t1\t1\t0\t10\t10\t120\t20\t-1\t",
            "5\t1\t1\t1\t1\t1\t10\t10\t50\t20\t96.5\tHello",
            "5\t1\t1\t1\t1\t2\t70\t10\t60\t20\t95.1\tworld",
            "4\t1\t1\t1\t2\t0\t10\t50\t120\t20\t-1\t",
            "5\t1\t1\t1\t2\t1\t10\t50\t60\t20\t91.0\tSecond",
            "5\t1\t1\t1\t2\t2\t80\t50\t5\t20\t-1\t",
            "5\t1\t1\t1\t2\t3\t90\t50\t40\t20\t90.0\tline",
            "");
        Assert.Equal("Hello world\nSecond line", TesseractTsv.Parse(tsv));
    }

    [Theory]
    [InlineData("")]
    [InlineData("level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n")]
    public void Parse_NoWords_IsEmpty(string tsv) => Assert.Equal("", TesseractTsv.Parse(tsv));
}
