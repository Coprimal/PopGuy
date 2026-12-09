using System.Drawing;
using PopGuy.Core.Toolbar;

namespace PopGuy.Tests.Core;

// Contract: a new Follow-up window cascades 24 DIPs right and down from the last open one (macOS
// FollowUpPinTests), converted at that monitor's scale, and stays inside the work area.
public sealed class FollowUpPlacementTests
{
    [Fact]
    public void CascadeMovesRightAndDownAtTheMonitorScale()
    {
        var last = new Point(100, 300);

        Assert.Equal(new Point(124, 324), FollowUpPlacement.CascadeOrigin(last, 1.0));
        Assert.Equal(new Point(136, 336), FollowUpPlacement.CascadeOrigin(last, 1.5));
    }

    [Fact]
    public void CascadePastTheWorkAreaEdgeIsClampedInsideIt()
    {
        var workArea = new Rectangle(0, 0, 1000, 800);
        var size = new Size(440, 500);
        var origin = FollowUpPlacement.CascadeOrigin(new Point(540, 290), 1.0);

        var clamped = FollowUpPlacement.ClampedOrigin(origin, size, workArea, inset: 8);

        Assert.Equal(new Point(552, 292), clamped);
        Assert.True(Rectangle.Inflate(workArea, -8, -8).Contains(new Rectangle(clamped, size)));
    }
}
