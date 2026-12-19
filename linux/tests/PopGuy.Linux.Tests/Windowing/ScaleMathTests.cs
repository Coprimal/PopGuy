using PopGuy.Linux.Core.Windowing;

namespace PopGuy.Linux.Tests.Windowing;

public sealed class ScaleMathTests
{
    [Fact]
    public void XWayland150PercentRoundsUpToScale2AndMapsLogicalPointToXPx()
    {
        var scale = ScaleMath.XWaylandScale(1.5);
        Assert.Equal(2.0, scale);
        Assert.Equal(new XPoint(300, 150), ScaleMath.ToX(new LogicalPoint(150, 75), scale));
    }

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(1.25, 2.0)]
    [InlineData(2.0, 2.0)]
    [InlineData(0, 1.0)]
    public void XWaylandScaleIsCeilingWithMinimumOne(double monitor, double expected) =>
        Assert.Equal(expected, ScaleMath.XWaylandScale(monitor));

    [Theory]
    [InlineData(96, 1.0)]
    [InlineData(144, 1.5)]
    [InlineData(192, 2.0)]
    [InlineData(0, 1.0)]
    [InlineData(-5, 1.0)]
    public void PlainX11ScaleIsFractionalXftDpiOver96(double dpi, double expected) =>
        Assert.Equal(expected, ScaleMath.FromXftDpi(dpi));

    [Theory]
    [InlineData("Xft.antialias:\t1\nXft.dpi:\t144\nXft.hinting: 1", 144.0)]
    [InlineData("Xft.dpi: 96", 96.0)]
    [InlineData("Xft.antialias: 1", 96.0)]
    [InlineData("Xft.dpi: abc", 96.0)]
    [InlineData("", 96.0)]
    [InlineData(null, 96.0)]
    public void ParseXftDpiDefaultsTo96(string? resources, double expected) =>
        Assert.Equal(expected, ScaleMath.ParseXftDpi(resources));

    [Fact]
    public void RectRoundTripsAndPointRoundsToNearest()
    {
        var logical = new LogicalRect(10.5, 20, 260, 89);
        var x = ScaleMath.ToX(logical, 1.5);
        Assert.Equal(new XRect(16, 30, 390, 134), x);
        Assert.Equal(new LogicalPoint(100, 50), ScaleMath.ToLogical(new XPoint(150, 75), 1.5));
        Assert.Equal(new LogicalRect(10, 20, 260, 90), ScaleMath.ToLogical(new XRect(15, 30, 390, 135), 1.5));
    }
}
