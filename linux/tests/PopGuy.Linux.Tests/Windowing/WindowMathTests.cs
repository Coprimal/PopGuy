using PopGuy.Linux.Core.Windowing;

namespace PopGuy.Linux.Tests.Windowing;

public sealed class WindowMathTests
{
    private static readonly XRect Left = new(0, 0, 1920, 1080);
    private static readonly XRect Right = new(1920, 0, 1920, 1080);

    [Fact]
    public void NearestRectPicksTheContainingMonitorElseTheNearest()
    {
        Assert.Equal(1, WindowMath.NearestRect([Left, Right], new XPoint(2000, 10)));
        Assert.Equal(0, WindowMath.NearestRect([Left, Right], new XPoint(-50, 500)));
        Assert.Equal(-1, WindowMath.NearestRect([], new XPoint(0, 0)));
    }

    [Fact]
    public void WorkAreaIsTheMonitorMinusTheStrut() =>
        Assert.Equal(new XRect(0, 32, 1920, 1048), WindowMath.WorkAreaOf(Left, new XRect(0, 32, 3840, 1048)));

    [Fact]
    public void WorkAreaFallsBackToTheMonitorWhenUnsetOrDisjoint()
    {
        Assert.Equal(Right, WindowMath.WorkAreaOf(Right, null));
        Assert.Equal(Right, WindowMath.WorkAreaOf(Right, new XRect(0, 0, 100, 100)));
    }

    [Fact]
    public void ClampMovesInsideAndShrinksWhenLarger()
    {
        Assert.Equal(new XRect(1820, 1000, 100, 80), WindowMath.Clamp(new XRect(1900, 1050, 100, 80), Left));
        Assert.Equal(new XRect(0, 0, 1920, 1080), WindowMath.Clamp(new XRect(-5, -5, 5000, 5000), Left));
    }

    [Fact]
    public void PopupGoesBelowTheAnchorAndFlipsAboveAtTheBottomEdge()
    {
        Assert.Equal(new XRect(100, 150, 80, 30), WindowMath.PlacePopup(new XRect(100, 100, 50, 50), 80, 30, Left));
        Assert.Equal(new XRect(100, 1010, 80, 30), WindowMath.PlacePopup(new XRect(100, 1040, 50, 30), 80, 30, Left));
    }

    [Fact]
    public void PopupIsClampedHorizontally() =>
        Assert.Equal(1840, WindowMath.PlacePopup(new XRect(1900, 100, 20, 20), 80, 30, Left).X);

    [Fact]
    public void PopupFlipsAboveWhenTheRealFrameDoesNotFitBelow()
    {
        var anchor = new XRect(100, 700, 50, 254); // bottom = 954, work area bottom = 988
        var area = new XRect(0, 0, 1920, 988);
        Assert.Equal(new XRect(100, 954, 80, 32), WindowMath.PlacePopupClient(anchor, 80, 32, (0, 0, 0, 0), area));
        // The window really has a 37 px title bar: the frame (69) no longer fits below, so it goes above, never over the anchor.
        var client = WindowMath.PlacePopupClient(anchor, 80, 32, (0, 0, 37, 0), area);
        Assert.Equal(new XRect(100, 700 - 69 + 37, 80, 32), client);
        Assert.True(client.Y - 37 + 69 <= anchor.Y);
    }

    [Fact]
    public void OuterGrowsTheClientByTheFrameExtents() =>
        Assert.Equal(new XRect(97, 70, 206, 133), WindowMath.Outer(new XRect(100, 100, 200, 100), 3, 3, 30, 3));
}
