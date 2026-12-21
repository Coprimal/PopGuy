using PopGuy.Platform.Capture;
using PopGuy.Platform.Session;
using PopGuy.Platform.SystemServices;

namespace PopGuy.Composer;

/// <summary>The tray composer's target window (0: none, copy only); <see cref="ComposeSource.Find"/> sets FromZOrder when it was not the foreground.</summary>
internal readonly record struct ComposeTarget(nint Hwnd, bool FromZOrder);

/// <summary>
/// Linux twin of windows/src/PopGuy.App/Composer/ComposeSource.cs. The window the tray's New Composer pastes into: the
/// foreground window when it is an app's (not PopGuy's own, not the shell's), else the topmost ordinary app window of the
/// session backend's stacking order (X11 only; the Wayland backends have none and answer 0). A stacking-order target is a
/// guess, so it is flagged FromZOrder. None when nothing qualifies. Any thread.
/// </summary>
internal static class ComposeSource
{
    /// <summary>The GNOME Shell's own surfaces (panel, overview, lock screen), by WM_CLASS.</summary>
    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal) { "gnome-shell", "Gnome-shell" };

    public static ComposeTarget Find(nint foreground)
    {
        if (foreground != 0 && !IsOwnOrShell(foreground)) return new(foreground, FromZOrder: false);
        var top = LinuxSession.Backend.TopAppWindow();
        return top != 0 ? new(top, FromZOrder: true) : new(0, FromZOrder: false);
    }

    private static bool IsOwnOrShell(nint window) =>
        ForegroundApp.Of(window).IsOwnProcess
        || CaptureFallbackPolicy.ClassNameOf(window) is { } name && ShellClasses.Contains(name);
}
