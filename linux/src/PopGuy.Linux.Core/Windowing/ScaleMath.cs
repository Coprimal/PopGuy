using System.Globalization;

namespace PopGuy.Linux.Core.Windowing;

/// <summary>A point in logical (layout, DIP) pixels.</summary>
public readonly record struct LogicalPoint(double X, double Y);

/// <summary>A rectangle in logical (layout, DIP) pixels.</summary>
public readonly record struct LogicalRect(double X, double Y, double Width, double Height);

/// <summary>A point in X server pixels.</summary>
public readonly record struct XPoint(int X, int Y);

/// <summary>A rectangle in X server pixels.</summary>
public readonly record struct XRect(int X, int Y, int Width, int Height);

/// <summary>
/// Logical px (what Uno lays out) to X px (what the X server and XWayland use), pure and without X11.
/// The rule (spikes/decisions.md 2.2): X px = logical px x scale, with scale = Xft.dpi / 96, fractional on plain X11.
/// Under XWayland the compositor only offers integer scales, so a fractional monitor scale is rounded UP
/// (150 % gives 2) and Mutter publishes that as Xft.dpi (192).
/// </summary>
public static class ScaleMath
{
    public const double BaseDpi = 96;

    /// <summary>Plain X11: the fractional scale Uno draws with, Xft.dpi / 96; 1 when the dpi is unusable.</summary>
    public static double FromXftDpi(double xftDpi) =>
        double.IsFinite(xftDpi) && xftDpi > 0 ? xftDpi / BaseDpi : 1;

    /// <summary>XWayland: the integer scale for a monitor scale (1.5 gives 2); never below 1.</summary>
    public static double XWaylandScale(double monitorScale) =>
        double.IsFinite(monitorScale) && monitorScale > 1 ? Math.Ceiling(monitorScale) : 1;

    /// <summary>The Xft.dpi value in an X resource string (RESOURCE_MANAGER); 96 when absent or unparsable.</summary>
    public static double ParseXftDpi(string? resources)
    {
        foreach (var line in (resources ?? "").Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon < 0 || line[..colon].Trim() != "Xft.dpi") continue;
            return double.TryParse(line[(colon + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dpi)
                && double.IsFinite(dpi) && dpi > 0 ? dpi : BaseDpi;
        }
        return BaseDpi;
    }

    public static int ToX(double logical, double scale) => (int)Math.Round(logical * scale, MidpointRounding.AwayFromZero);

    public static double ToLogical(int x, double scale) => x / scale;

    public static XPoint ToX(LogicalPoint p, double scale) => new(ToX(p.X, scale), ToX(p.Y, scale));

    public static XRect ToX(LogicalRect r, double scale) =>
        new(ToX(r.X, scale), ToX(r.Y, scale), ToX(r.Width, scale), ToX(r.Height, scale));

    public static LogicalPoint ToLogical(XPoint p, double scale) => new(ToLogical(p.X, scale), ToLogical(p.Y, scale));

    public static LogicalRect ToLogical(XRect r, double scale) =>
        new(ToLogical(r.X, scale), ToLogical(r.Y, scale), ToLogical(r.Width, scale), ToLogical(r.Height, scale));
}
