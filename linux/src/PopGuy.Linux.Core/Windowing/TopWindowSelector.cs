namespace PopGuy.Linux.Core.Windowing;

/// <summary>One window of the stacking list with the properties the top-app rule looks at.</summary>
/// <param name="IsNormalOrUntyped">_NET_WM_WINDOW_TYPE is NORMAL, or the window has no type.</param>
/// <param name="IsHiddenOrSkipTaskbar">_NET_WM_STATE has HIDDEN or SKIP_TASKBAR.</param>
/// <param name="Pid">The server-verified process id of the window's client (never _NET_WM_PID); 0 when unknown.</param>
/// <param name="IsOwnWindow">The window is in PopGuy's own XID registry (cannot be spoofed by another client).</param>
public readonly record struct WindowCandidate(nint Id, bool IsNormalOrUntyped, bool IsHiddenOrSkipTaskbar, uint Pid, string? Title, bool IsOwnWindow = false);

/// <summary>The "topmost ordinary application window" rule, pure so it is testable without an X server.</summary>
public static class TopWindowSelector
{
    /// <summary>
    /// The first of <paramref name="topToBottom"/> that is a normal or untyped window, neither hidden nor skipped by the
    /// taskbar, not PopGuy's own (a registered XID, or a verified pid equal to <paramref name="ownPid"/>), with a non-empty title; 0 when none.
    /// </summary>
    public static nint Pick(IEnumerable<WindowCandidate> topToBottom, uint ownPid)
    {
        foreach (var w in topToBottom)
        {
            if (w.Id == 0 || !w.IsNormalOrUntyped || w.IsHiddenOrSkipTaskbar) continue;
            if (w.IsOwnWindow || (ownPid != 0 && w.Pid == ownPid)) continue;
            if (string.IsNullOrWhiteSpace(w.Title)) continue;
            return w.Id;
        }
        return 0;
    }
}
