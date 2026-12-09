using System.Drawing;

namespace PopGuy.Core.Toolbar;

/// <summary>
/// Where a Follow-up window opens (macOS FollowUpPanelController cascadeAnchor / initialFrame), in physical screen
/// pixels with a top-left origin and y down: at the toolbar's top-left, or cascaded from the last open window, kept
/// inside the monitor's work area.
/// </summary>
public static class FollowUpPlacement
{
    /// <summary>How far a new window's top-left moves right and down from the last open window's, in DIPs.</summary>
    public const double CascadeOffset = 24;

    /// <summary>
    /// The top-left of a window cascaded from the last open window at <paramref name="lastTopLeft"/>:
    /// <see cref="CascadeOffset"/> right and down, at <paramref name="scale"/> (that monitor's DPI / 96).
    /// </summary>
    public static Point CascadeOrigin(Point lastTopLeft, double scale)
    {
        var offset = (int)Math.Round(CascadeOffset * scale);
        return new Point(lastTopLeft.X + offset, lastTopLeft.Y + offset);
    }

    /// <summary>
    /// <paramref name="anchor"/> as the top-left of a window of <paramref name="size"/>, moved so the window stays at
    /// least <paramref name="inset"/> inside <paramref name="workArea"/> (at the top-left inset when it is too large).
    /// </summary>
    public static Point ClampedOrigin(Point anchor, Size size, Rectangle workArea, int inset)
    {
        var minX = workArea.X + inset;
        var minY = workArea.Y + inset;
        var x = Math.Clamp(anchor.X, minX, Math.Max(minX, workArea.Right - inset - size.Width));
        var y = Math.Clamp(anchor.Y, minY, Math.Max(minY, workArea.Bottom - inset - size.Height));
        return new Point(x, y);
    }
}
