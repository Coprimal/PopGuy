using PopGuy.Core.Toolbar;
using PopGuy.Linux.Core.Capture;
using PopGuy.Platform.Session;
using PopGuy.Platform.Windowing;

namespace PopGuy.Platform.Capture;

/// <summary>Whether a synthetic copy (Ctrl+C) may read the selection, and why (a short reason for logs).</summary>
/// <param name="Allowed">The fallback may run (still through <see cref="ClipboardTransaction"/>).</param>
/// <param name="Reason">
/// "captured" (an accessibility read got it: no fallback needed), "passwordField", "console" (a terminal: Ctrl+C there
/// is an interrupt), "integratedTerminal" (the focus inside a code editor is a terminal), "unknownFocusInEditor" (a code
/// editor whose focused element is not positively an editor), "remoteDesktop" (the keys would go to another machine),
/// "unknownProcess" (the window's process is not verified: fail closed), "uiaReadFailed" (the read failed outright),
/// "unavailable" (allowed: no text interface), "emptyCopyOnlyApp" (allowed: the app shows its selection only to a copy),
/// "emptyKnownEditor" (allowed: a code editor whose focus is positively an editor), "empty" (refused: no selection).
/// </param>
public readonly record struct CaptureFallbackDecision(bool Allowed, string Reason);

/// <summary>
/// When PopGuy may fall back on a synthetic copy after the accessibility read captured nothing: never in a password
/// field, never in a terminal (<see cref="PasteChord.IsTerminal"/>: the name table, xterm included, or a descendant on a
/// pty), never toward a remote desktop viewer or an unverified process, never after a failed read, and otherwise only when
/// the app has no text interface (<see cref="UiaCaptureStatus.Unavailable"/>). Names compare case-insensitively; a comm the
/// kernel cut to 15 characters still matches its full name.
/// </summary>
public static class CaptureFallbackPolicy
{
    // A code editor whose focused-element hint names one of these is an editor pane (no AT-SPI role label does today).
    private static readonly string[] EditorMarkers = ["monaco", "editor"];

    public static CaptureFallbackDecision Decide(
        UiaCaptureStatus status, string? windowClass, string? processName, string? focusedElementHint, bool readFailed,
        bool keyboardSelectAll = false, Func<bool>? selectAllCopyAllowed = null, bool hasPtyChild = false)
    {
        if (status == UiaCaptureStatus.Captured) return new(false, "captured");
        if (status == UiaCaptureStatus.PasswordField) return new(false, "passwordField");
        if (UnsafeTargetReason(windowClass, processName, focusedElementHint, hasPtyChild) is { } unsafeReason) return new(false, unsafeReason);
        if (readFailed) return new(false, "uiaReadFailed");
        var isTerminalHostEditor = HostsXtermTerminals(processName);
        if (isTerminalHostEditor && !NamesAnEditor(focusedElementHint)) return new(false, "unknownFocusInEditor");
        if (status == UiaCaptureStatus.Unavailable) return new(true, "unavailable");
        if (isTerminalHostEditor) return new(true, "emptyKnownEditor");
        return HidesSelection(processName) ? new(true, "emptyCopyOnlyApp") : new(false, "empty");
    }

    /// <inheritdoc cref="FallbackTargetRules.UnsafeTargetReason"/>
    public static string? UnsafeTargetReason(string? windowClass, string? processName, string? focusedElementHint, bool hasPtyChild = false) =>
        FallbackTargetRules.UnsafeTargetReason(windowClass, processName, focusedElementHint, hasPtyChild);

    /// <inheritdoc cref="FallbackTargetRules.HostsXtermTerminals"/>
    public static bool HostsXtermTerminals(string? processName) => FallbackTargetRules.HostsXtermTerminals(processName);

    private static bool NamesAnEditor(string? hint) =>
        !string.IsNullOrEmpty(hint) && EditorMarkers.Any(marker => hint.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static bool HidesSelection(string? processName) =>
        processName is not null && SelectionGesture.UsesCopyOnlySelection(processName);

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
