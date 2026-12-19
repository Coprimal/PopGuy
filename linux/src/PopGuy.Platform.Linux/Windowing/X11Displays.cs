using PopGuy.Linux.Core.Windowing;
using PopGuy.Platform.Interop;

namespace PopGuy.Platform.Windowing;

/// <summary>One monitor in X px; <see cref="Scale"/> is X px per logical px.</summary>
internal sealed record X11Monitor(string Name, int X, int Y, int Width, int Height, bool Primary, double Scale);

/// <summary>The EWMH work area (_NET_WORKAREA, first desktop) in X px.</summary>
internal sealed record X11WorkArea(int X, int Y, int Width, int Height);

/// <summary>
/// Reads scale, monitors and work area from the X server (RESOURCE_MANAGER Xft.dpi, RandR 1.5, _NET_WORKAREA).
/// Every call falls back to a sensible default and never throws.
/// </summary>
internal static unsafe class X11Displays
{
    /// <summary>X px per logical px: Xft.dpi / 96, the value Mutter also sets under XWayland; 1 when unreadable.</summary>
    public static double Scale() => X11.Run(d =>
        ScaleMath.FromXftDpi(ScaleMath.ParseXftDpi(ResourceManager(d))), 1.0);

    /// <summary>The active monitors; one monitor of the root size when RandR is missing; empty when no X server.</summary>
    public static IReadOnlyList<X11Monitor> Monitors() => X11.Run<IReadOnlyList<X11Monitor>>(d =>
    {
        var scale = ScaleMath.FromXftDpi(ScaleMath.ParseXftDpi(ResourceManager(d)));
        if (X11.RandrAvailable)
        {
            var monitors = X11.XRRGetMonitors(d, X11.Root(d), 1, out var count);
            if (monitors != null)
            {
                try
                {
                    var list = new List<X11Monitor>(Math.Max(count, 0));
                    for (var i = 0; i < count; i++)
                    {
                        var m = monitors[i];
                        var name = (m.Name != 0 ? X11.AtomName(d, m.Name) : null) ?? $"monitor{i}";
                        list.Add(new X11Monitor(name, m.X, m.Y, m.Width, m.Height, m.Primary != 0, scale));
                    }
                    if (list.Count > 0) return list;
                }
                finally
                {
                    X11.XRRFreeMonitors(monitors);
                }
            }
        }
        var screen = X11.XDefaultScreen(d);
        return [new X11Monitor("screen", 0, 0, X11.XDisplayWidth(d, screen), X11.XDisplayHeight(d, screen), true, scale)];
    }, []);

    /// <summary>_NET_WORKAREA of the first desktop; null when the window manager does not set it.</summary>
    public static X11WorkArea? WorkArea() => X11.Run(d =>
    {
        var v = X11.GetLongs(d, X11.Root(d), X11.Atom(d, "_NET_WORKAREA"), X11.XaCardinal);
        return v is { Length: >= 4 } ? new X11WorkArea((int)v[0], (int)v[1], (int)v[2], (int)v[3]) : null;
    }, null);

    private static string? ResourceManager(nint d)
    {
        var text = X11.GetText(d, X11.Root(d), X11.Atom(d, "RESOURCE_MANAGER"), X11.XaString);
        if (text != null) return text;
        var p = X11.XResourceManagerString(d);
        return p == 0 ? null : System.Runtime.InteropServices.Marshal.PtrToStringUTF8(p);
    }
}
