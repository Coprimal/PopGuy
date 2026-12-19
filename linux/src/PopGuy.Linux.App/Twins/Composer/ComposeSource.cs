namespace PopGuy.Composer;

/// <summary>The tray composer's target window (0: none, copy only); <see cref="ComposeSource.Find"/> sets FromZOrder when it was not the foreground.</summary>
internal readonly record struct ComposeTarget(nint Hwnd, bool FromZOrder);

// Linux twin of windows/src/PopGuy.App/Composer/ComposeSource.cs (user32 and DWM Z-order walk: Windows-only).
// Same public API. LINUX-STUB: 16.4 (the X11 stacking-order and GNOME helper lookup replace this body).
internal static class ComposeSource
{
    /// <summary>The target for the composer's paste: the foreground window when there is one, else none.</summary>
    public static ComposeTarget Find(nint foreground) => new(foreground, FromZOrder: false);
}
