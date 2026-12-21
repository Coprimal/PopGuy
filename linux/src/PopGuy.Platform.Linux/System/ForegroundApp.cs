using PopGuy.Platform.Session;
using PopGuy.Platform.Windowing;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>The focused window's app, taken when a trigger fires (the capture's and the paste's source).</summary>
/// <param name="Hwnd">The focused window (its X window id); 0 when there is none.</param>
/// <param name="ProcessId">Its process as the X server reports it (XRes, not the forgeable _NET_WM_PID); 0 when unknown.</param>
/// <param name="Exe">The executable's file name in lowercase, else the process's comm name; null when neither can be read.</param>
/// <param name="DisplayName">The window's WM_CLASS class, else <paramref name="Exe"/>, else "".</param>
/// <param name="IsElevated">Always false on Linux (no UIPI-style input filtering between privilege levels).</param>
/// <param name="IsOwnProcess">The window is PopGuy's own (e.g. its Settings window).</param>
public sealed record ForegroundApp(nint Hwnd, uint ProcessId, string? Exe, string DisplayName, bool IsElevated, bool IsOwnProcess)
{
    /// <summary>The focused window's app right now. Any thread.</summary>
    public static ForegroundApp Snapshot() => Of(LinuxSession.Backend.FocusedWindow());

    /// <summary><paramref name="hwnd"/>'s app by the same rules as <see cref="Snapshot"/>. Any thread.</summary>
    public static ForegroundApp Of(nint hwnd)
    {
        var info = hwnd == 0 ? null : (LinuxSession.Backend as IWindowProcessInfo)?.ProcessInfo(hwnd);
        // Ownership comes from the XID registry (cannot be spoofed), never from a pid a foreign window claims.
        var own = hwnd != 0 && X11Windows.IsOwn(hwnd);
        if (info is null || info.Pid == 0)
            return new(hwnd, 0, null, info?.WmClass ?? "", IsElevated: false, IsOwnProcess: own);

        var file = info.ExePath is null ? null : Path.GetFileName(info.ExePath);
        var exe = (string.IsNullOrEmpty(file) ? info.Comm : file)?.ToLowerInvariant();
        var display = !string.IsNullOrEmpty(info.WmClass) ? info.WmClass : exe ?? "";
        return new(hwnd, info.Pid, exe, display, IsElevated: false, IsOwnProcess: own || info.Pid == (uint)Environment.ProcessId);
    }
}
