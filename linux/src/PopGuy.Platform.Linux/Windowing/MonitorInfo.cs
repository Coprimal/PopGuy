using System.Drawing;
using PopGuy.Linux.Core.Windowing;

namespace PopGuy.Platform.Windowing;

/// <summary>
/// The monitor under a point, in X pixels (the toolbar's positioning space, <c>PanelPositioning</c>). The monitor
/// nearest to the point when no monitor holds it. Monitors come from RandR, the work area from _NET_WORKAREA and the
/// scale from Xft.dpi (<see cref="X11Displays"/>). Any thread.
/// </summary>
public static class MonitorInfo
{
    /// <summary>The work area (the monitor without the panel and dock) of the monitor under <paramref name="point"/>; empty when unreadable.</summary>
    public static Rectangle WorkArea(Point point)
    {
        if (Pick(point) is not { } monitor) return Rectangle.Empty;
        var work = WindowMath.WorkAreaOf(Bounds(monitor), X11Displays.WorkArea() is { } w ? new XRect(w.X, w.Y, w.Width, w.Height) : null);
        return new Rectangle(work.X, work.Y, work.Width, work.Height);
    }

    /// <summary>The effective DPI of the monitor under <paramref name="point"/> (Xft.dpi); 96 when unreadable.</summary>
    public static uint Dpi(Point point) =>
        Pick(point) is { } monitor && monitor.Scale > 0 ? (uint)Math.Max(1, Math.Round(monitor.Scale * ScaleMath.BaseDpi)) : 96;

    /// <summary>The scale of the monitor under <paramref name="point"/> (X pixels per logical pixel: 1.0 at 96 DPI).</summary>
    public static double Scale(Point point) => Dpi(point) / 96.0;

    /// <summary>The bounds of every monitor in X pixels (empty when no X server answers), for the Uno display-area list.</summary>
    public static IReadOnlyList<Rectangle> Monitors() =>
        [.. X11Displays.Monitors().Select(m => new Rectangle(m.X, m.Y, m.Width, m.Height))];

    private static X11Monitor? Pick(Point point)
    {
        var monitors = X11Displays.Monitors();
        var index = WindowMath.NearestRect([.. monitors.Select(Bounds)], new XPoint(point.X, point.Y));
        return index < 0 ? null : monitors[index];
    }

    private static XRect Bounds(X11Monitor m) => new(m.X, m.Y, m.Width, m.Height);
}
