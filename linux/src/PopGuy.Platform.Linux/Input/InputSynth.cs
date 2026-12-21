using PopGuy.Linux.Core.Capture;
using PopGuy.Linux.Core.Input;
using PopGuy.Platform.Capture;
using PopGuy.Platform.Session;

namespace PopGuy.Platform.Input;

/// <summary>How a synthetic chord ended.</summary>
public enum InputSendResult
{
    /// <summary>The backend sent every key event (a target that ignores synthetic keys is not reported: check the effect).</summary>
    Sent,

    /// <summary>The backend could not send the keys (no XTEST, a keysym missing from the layout, a Wayland backend without the key), or the chord is refused for this target (Ctrl+C in a terminal).</summary>
    NotInserted,

    /// <summary>Nothing was sent: the caller's <c>stillAllowed</c> check failed right before the send.</summary>
    Aborted,
}

/// <summary>
/// Synthetic copy (Ctrl+C), paste (the target's paste chord), Enter into the focused app, through
/// <see cref="LinuxSession.Backend"/>. The backend releases held modifiers first and marks the events as PopGuy's own.
/// A terminal never gets a synthetic Ctrl+C (SIGINT): <see cref="SendCopy"/> returns <see cref="InputSendResult.NotInserted"/>.
/// <c>isUserKeyDown</c> is accepted for API parity with Windows and unused: the backend does the modifier handling.
/// </summary>
public static class InputSynth
{
    /// <summary>Kept for API parity with Windows, where it tags SendInput events. On Linux the backend marks its own events.</summary>
    public const uint Marker = 0x50475559;

    /// <summary>
    /// Ctrl+C to the focused app. <see cref="InputSendResult.NotInserted"/> (nothing sent) for a terminal, for a window whose
    /// process is not verified (fail closed), and for a code editor that hosts a terminal unless <paramref name="editorFocusChecked"/>
    /// (the caller's <see cref="CaptureFallbackPolicy"/> decision positively identified an editor pane).
    /// </summary>
    public static InputSendResult SendCopy(
        Func<uint, bool>? isUserKeyDown = null, Func<bool>? stillAllowed = null, bool editorFocusChecked = false)
    {
        var (comm, wmClass, hasPtyChild) = FocusedProcess();
        if (string.IsNullOrWhiteSpace(comm)) return InputSendResult.NotInserted;
        if (CaptureFallbackPolicy.HostsXtermTerminals(comm) && !editorFocusChecked) return InputSendResult.NotInserted;
        if (PasteChord.CopyChord(PasteChord.IsTerminal(comm, wmClass, hasPtyChild)) is not { } chord) return InputSendResult.NotInserted;
        return Send(chord, stillAllowed);
    }

    public static InputSendResult SendPaste(Func<uint, bool>? isUserKeyDown = null, Func<bool>? stillAllowed = null)
    {
        var (comm, wmClass, hasPtyChild) = FocusedProcess();
        return Send(PasteChord.Resolve(comm, wmClass, hasPtyChild), stillAllowed);
    }

    /// <summary>NotInserted when the backend cannot send Enter (the GNOME Wayland backend never can), so callers never treat it as sent.</summary>
    public static InputSendResult SendEnter(Func<uint, bool>? isUserKeyDown = null, Func<bool>? stillAllowed = null) =>
        Send(KeyChord.Enter, stillAllowed);

    /// <summary>Not supported: PasteBack types emoji by pasting them through the clipboard.</summary>
    public static InputSendResult SendUnicode(string text, Func<uint, bool>? isUserKeyDown = null, Func<bool>? stillAllowed = null) =>
        InputSendResult.NotInserted;

    private static InputSendResult Send(KeyChord chord, Func<bool>? stillAllowed)
    {
        if (stillAllowed is not null && !stillAllowed()) return InputSendResult.Aborted;
        return LinuxSession.Backend.SendKeys(chord) ? InputSendResult.Sent : InputSendResult.NotInserted;
    }

    // The focused window's comm and WM_CLASS; (null, null, false) where the backend cannot tell (ShellBackend): Ctrl+V.
    private static (string? Comm, string? WmClass, bool HasPtyChild) FocusedProcess()
    {
        var backend = LinuxSession.Backend;
        if (backend is not IWindowProcessInfo info) return (null, null, false);
        var window = backend.FocusedWindow();
        var process = window == 0 ? null : info.ProcessInfo(window);
        return (process?.Comm, process?.WmClass, process?.HasPtyChild ?? false);
    }
}
