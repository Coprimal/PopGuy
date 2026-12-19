using PopGuy.Linux.Core.Capture;
using PopGuy.Platform.Session;
using PopGuy.Platform.Windowing;

namespace PopGuy.Platform.Capture;

/// <summary>Whether a synthetic copy (Ctrl+C) may read the selection, and why (a short reason for logs).</summary>
/// <param name="Allowed">The fallback may run (still through <see cref="ClipboardTransaction"/>).</param>
/// <param name="Reason">
/// "captured" (an accessibility read got it: no fallback needed), "passwordField", "console" (a terminal: Ctrl+C there
/// is an interrupt), "uiaReadFailed" (the read failed outright), "unavailable" (allowed: no text interface),
/// "empty" (refused: no selection), "emptyKnownEditor" is not used on Linux.
/// </param>
public readonly record struct CaptureFallbackDecision(bool Allowed, string Reason);

/// <summary>
/// When PopGuy may fall back on a synthetic copy after the accessibility read captured nothing: never in a password
/// field, never in a terminal (<see cref="PasteChord.IsTerminal"/>: the name table, xterm included, or a child on a pty), never after a failed read, and
/// otherwise only when the app has no text interface (<see cref="UiaCaptureStatus.Unavailable"/>). Names compare case-insensitively.
/// </summary>
public static class CaptureFallbackPolicy
{
    public static CaptureFallbackDecision Decide(
        UiaCaptureStatus status, string? windowClass, string? processName, string? focusedElementHint, bool readFailed,
        bool keyboardSelectAll = false, Func<bool>? selectAllCopyAllowed = null, bool hasPtyChild = false)
    {
        if (status == UiaCaptureStatus.Captured) return new(false, "captured");
        if (status == UiaCaptureStatus.PasswordField) return new(false, "passwordField");
        if (UnsafeTargetReason(windowClass, processName, focusedElementHint, hasPtyChild) is { } unsafeReason) return new(false, unsafeReason);
        if (readFailed) return new(false, "uiaReadFailed");
        return status == UiaCaptureStatus.Unavailable ? new(true, "unavailable") : new(false, "empty");
    }

    /// <summary>Why no synthetic key may go to this target, whatever the selection: "console" for a terminal; null otherwise. Pure.</summary>
    public static string? UnsafeTargetReason(string? windowClass, string? processName, string? focusedElementHint, bool hasPtyChild = false) =>
        PasteChord.IsTerminal(processName, windowClass, hasPtyChild) ? "console" : null;

    /// <summary>No Linux editor needs the Windows xterm.js special case here: always false.</summary>
    public static bool HostsXtermTerminals(string? processName) => false;

    public static CaptureFallbackDecision Decide(UiaSelection selection, nint window)
    {
        var info = Info(window);
        return Decide(selection.Status, info?.WmClass, info?.Comm, selection.FocusedElementHint, selection.ReadFailed,
            hasPtyChild: info?.HasPtyChild ?? false);
    }

    /// <summary>The window's WM_CLASS class part, or null.</summary>
    public static string? ClassNameOf(nint window) => Info(window)?.WmClass;

    /// <summary>The comm (/proc/pid/comm) of the process behind the window, from the server-verified pid, or null.</summary>
    public static string? ProcessNameOf(nint window) => Info(window)?.Comm;

    private static WindowProcessInfo? Info(nint window) =>
        window == 0 || LinuxSession.Backend is not IWindowProcessInfo info ? null : info.ProcessInfo(window);
}
