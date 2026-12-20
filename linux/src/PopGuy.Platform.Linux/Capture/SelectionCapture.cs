using System.Drawing;
using PopGuy.Core.Toolbar;
using PopGuy.Linux.Core.Capture;
using PopGuy.Platform.Browser;
using PopGuy.Platform.Input;
using PopGuy.Platform.Interop;
using PopGuy.Platform.Session;
using PopGuy.Platform.SystemServices;
using PopGuy.Platform.Windowing;

namespace PopGuy.Platform.Capture;

/// <summary>What asked for the capture: it decides when the synthetic copy may run.</summary>
public enum CaptureMode
{
    /// <summary>
    /// A hotkey or the chord-replacement shortcut: the synthetic copy for any app <see cref="CaptureFallbackPolicy"/>
    /// allows. Never the Ctrl+C+C chord, which reads the copy the user's own presses made. PRIMARY is not read (no gesture
    /// to tell a fresh selection from a stale one).
    /// </summary>
    Explicit,

    /// <summary>
    /// The passive selection pipeline: PRIMARY when the gesture changed it, then AT-SPI, then a synthetic copy only for a
    /// mouse-up drag in a Monaco editor (<see cref="SelectionGesture.ShouldAttemptClipboardFallback"/>), and still only where
    /// the policy allows it.
    /// </summary>
    Passive,
}

/// <summary>How a capture ended.</summary>
public enum SelectionCaptureStatus
{
    /// <summary><see cref="SelectionCaptureResult.Text"/> holds the selection (never empty or only white space).</summary>
    Captured,

    /// <summary>AT-SPI found no selection, and no copy ran.</summary>
    Empty,

    /// <summary>Nothing was read: see <see cref="SelectionCaptureResult.Reason"/>.</summary>
    Unavailable,

    /// <summary>The target cannot be reached by synthetic input. Never produced on Linux (no privilege levels); kept for API parity.</summary>
    Blocked,
}

/// <summary>Where the captured text came from.</summary>
public enum SelectionCaptureMethod
{
    /// <summary>Nothing was captured.</summary>
    None,

    /// <summary>The accessibility read (AT-SPI here; the Windows name is kept).</summary>
    Uia,

    /// <summary>The synthetic copy (Ctrl+C) through a <see cref="ClipboardTransaction"/>.</summary>
    SyntheticCopy,

    /// <summary>The PRIMARY selection, read after its owner changed during the mouse gesture (Linux only).</summary>
    Primary,
}

/// <summary>A capture's outcome, for the toolbar (Core PresentationGate's text) and for logs (never log the text).</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Text">The selection; "" unless <see cref="SelectionCaptureStatus.Captured"/>.</param>
/// <param name="IsEditable">
/// A paste can replace the selection: AT-SPI's EDITABLE verdict (also for a PRIMARY capture, which asks AT-SPI for the
/// focused element's state only); with no verdict, true only for a code editor (Monaco) in <see cref="CaptureMode.Passive"/>.
/// For the synthetic copy: true in <see cref="CaptureMode.Passive"/> after an editor drag, false in <see cref="CaptureMode.Explicit"/>.
/// </param>
/// <param name="Method">Where the text came from.</param>
/// <param name="Reason">
/// A short reason for logs: "primary" or "uia" (captured); "noGesture" (passive: no drag in a Monaco editor); a
/// <see cref="CaptureFallbackDecision.Reason"/> (a refusal, or, for a copy, why it was allowed); "passwordField"; a
/// <see cref="ClipboardTransaction.TryBegin"/> refusal; "foregroundChanged"; "foreignClipboardWrite" (the clipboard changed
/// between the copy and its read: nothing read, and the restore never overwrites that write); "notInserted", "copyNotLanded"
/// or "copyEmpty" (the copy brought no text).
/// </param>
/// <param name="SelectionRects">AT-SPI's selection rectangles (screen pixels); empty for PRIMARY and for a copy.</param>
/// <param name="UiaStatus">How the AT-SPI read ended (<see cref="UiaCaptureStatus.Unavailable"/> when PRIMARY answered first).</param>
/// <param name="IsTruncated">The selection was longer than 1,000,000 characters: <paramref name="Text"/> holds the first million.</param>
/// <param name="ClipboardRestore">How the clipboard came back after the copy; null when no copy ran.</param>
public sealed record SelectionCaptureResult(
    SelectionCaptureStatus Status,
    string Text,
    bool IsEditable,
    SelectionCaptureMethod Method,
    string Reason,
    IReadOnlyList<Rectangle> SelectionRects,
    UiaCaptureStatus UiaStatus,
    bool IsTruncated = false,
    ClipboardRestoreResult? ClipboardRestore = null);

/// <summary>
/// Captures the source app's selection: PRIMARY first (only when <see cref="PrimaryGesture.IsFresh"/>), then AT-SPI, then a
/// synthetic copy (<see cref="InputSynth.SendCopy"/>) where the mode and <see cref="CaptureFallbackPolicy"/> allow it. A
/// PRIMARY read that the backend marks too large skips AT-SPI and goes straight to the policy-allowed copy. The copy runs
/// inside a <see cref="ClipboardTransaction"/> (one at a time per process): snapshot, send (only while the source is still
/// focused and nobody wrote the clipboard since the snapshot), wait up to 500 ms for the clipboard to change, read the text at
/// the settle point 150 ms later and restore the user's clipboard 300 ms after the change, unless someone copied again
/// meanwhile. X11 has no clipboard-owner process id, so the Windows "the source process owns the contents" check is replaced
/// by "the sequence number did not move between the copy and its read".
/// </summary>
public static class SelectionCapture
{
    private static readonly TimeSpan CopyTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>After the copy's change: the copy counts as settled and is read.</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>After the copy's change: the user's clipboard comes back.</summary>
    private static readonly TimeSpan RestoreDelay = TimeSpan.FromMilliseconds(300);

    // 4 bytes per character covers every UTF-8 text of the 1,000,000-character cap.
    private const int PrimaryMaxBytes = UiaSelectionReader.MaxTextLength * 4;

    // The a11y bus connect starts with the first use of this class, so the first read does not wait for it.
    static SelectionCapture() => AtSpi.Start();

    /// <summary>
    /// Captures the selection in <paramref name="app"/> (the foreground app when the trigger fired). Runs on the thread pool;
    /// takes up to about 2 s with a copy (1.5 s for AT-SPI alone). A copy's result comes after the clipboard restore.
    /// </summary>
    /// <param name="fromMouseUp">Passive only: the schedule came from a left mouse-up.</param>
    /// <param name="mouseReleasePoint">Passive only: the gesture anchor's release point (a drag or a double-click), else null.</param>
    /// <param name="isUserKeyDown">Whether the user still holds a key; accepted for API parity (the backend handles held modifiers).</param>
    /// <param name="keyboardSelectAll">Passive keyboard schedules only: the selection came from Ctrl+A (used with a browser, task 16.5).</param>
    /// <param name="selectAllCopyAllowed">For <paramref name="keyboardSelectAll"/> in a browser: whether the copy may run; null refuses it.</param>
    public static Task<SelectionCaptureResult> CaptureAsync(
        CaptureMode mode,
        ForegroundApp app,
        bool fromMouseUp = false,
        Point? mouseReleasePoint = null,
        Func<uint, bool>? isUserKeyDown = null,
        bool keyboardSelectAll = false,
        Func<bool>? selectAllCopyAllowed = null) =>
        CaptureAsync(mode, app, null, fromMouseUp, mouseReleasePoint, isUserKeyDown, keyboardSelectAll, selectAllCopyAllowed);

    /// <summary>As the public overload, with what <see cref="SelectionPipeline"/> saw of PRIMARY around the gesture (null: PRIMARY is not read).</summary>
    internal static Task<SelectionCaptureResult> CaptureAsync(
        CaptureMode mode, ForegroundApp app, PrimaryGesture? primary, bool fromMouseUp, Point? mouseReleasePoint,
        Func<uint, bool>? isUserKeyDown, bool keyboardSelectAll, Func<bool>? selectAllCopyAllowed) =>
        Task.Run(() => CaptureCoreAsync(mode, app, primary, fromMouseUp, mouseReleasePoint, keyboardSelectAll, selectAllCopyAllowed));

    private static async Task<SelectionCaptureResult> CaptureCoreAsync(
        CaptureMode mode, ForegroundApp app, PrimaryGesture? primary, bool fromMouseUp, Point? mouseReleasePoint,
        bool keyboardSelectAll, Func<bool>? selectAllCopyAllowed)
    {
        var primaryTooLarge = false;
        if (primary is { IsFresh: true } && !app.IsOwnProcess)
        {
            var read = LinuxSession.Backend.ReadPrimary(PrimaryMaxBytes);
            primaryTooLarge = read.TooLarge;
            if (!string.IsNullOrWhiteSpace(read.Text)) return FromPrimary(mode, app, read.Text);
        }

        var uia = primaryTooLarge ? UiaSelection.Unavailable : UiaSelectionReader.ReadFocused();
        if (uia.Status == UiaCaptureStatus.Captured)
        {
            return new(SelectionCaptureStatus.Captured, uia.Text, uia.IsEditable, SelectionCaptureMethod.Uia, "uia",
                uia.SelectionRects, uia.Status, uia.IsTruncated);
        }
        var inBrowser = BrowserUrlReader.IsSupportedBrowser(app.Exe);
        var browserSelectAll = mode == CaptureMode.Passive && !fromMouseUp && keyboardSelectAll && inBrowser;
        if (mode == CaptureMode.Passive)
        {
            var inEditor = app.Exe is { } exe
                && (SelectionGesture.UsesClipboardFallback(exe) || SelectionGesture.UsesCopyOnlySelection(exe));
            // A too-large PRIMARY after a real drag or double-click is a selection that exists: only the copy can read it.
            var largeSelection = primaryTooLarge && fromMouseUp && mouseReleasePoint is not null;
            if (!largeSelection
                && !SelectionGesture.ShouldAttemptClipboardFallback(fromMouseUp, mouseReleasePoint, inEditor, keyboardSelectAll, inBrowser))
            {
                return NotCaptured(uia, "noGesture");
            }
        }
        var info = (LinuxSession.Backend as IWindowProcessInfo)?.ProcessInfo(app.Hwnd);
        var decision = CaptureFallbackPolicy.Decide(
            uia.Status, info?.WmClass, info?.Comm, uia.FocusedElementHint, uia.ReadFailed,
            keyboardSelectAll: browserSelectAll, selectAllCopyAllowed, hasPtyChild: info?.HasPtyChild ?? false);
        if (!decision.Allowed) return NotCaptured(uia, decision.Reason);
        var copyOnlyApp = app.Exe is { } copyExe && SelectionGesture.UsesCopyOnlySelection(copyExe);
        var isEditable = CopyIsEditable(mode, browserSelectAll, copyOnlyApp);
        return await CopyAsync(app.Hwnd, uia, decision.Reason, isEditable).ConfigureAwait(false);
    }

    // PRIMARY holds the user's selection: AT-SPI is asked only for the focused element's state (password, editable), never its text.
    private static SelectionCaptureResult FromPrimary(CaptureMode mode, ForegroundApp app, string raw)
    {
        var target = UiaSelectionReader.ProbePasteTarget();
        if (target.IsPassword)
        {
            return new(SelectionCaptureStatus.Unavailable, "", false, SelectionCaptureMethod.None, "passwordField", [],
                UiaCaptureStatus.PasswordField);
        }
        var text = AtSpiModel.CleanText(raw, UiaSelectionReader.MaxTextLength, out var truncated);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new(SelectionCaptureStatus.Empty, "", false, SelectionCaptureMethod.None, "primaryEmpty", [], UiaCaptureStatus.Unavailable);
        }
        // No verdict (the app is not on the a11y bus: a terminal, a Monaco editor): only a code editor takes a paste in place.
        var isEditable = target.IsEditable
            ?? (mode == CaptureMode.Passive && app.Exe is { } exe && SelectionGesture.UsesClipboardFallback(exe));
        return new(SelectionCaptureStatus.Captured, text, isEditable, SelectionCaptureMethod.Primary, "primary", [],
            UiaCaptureStatus.Unavailable, truncated);
    }

    /// <summary>
    /// Whether a paste can replace a copied selection: true after a passive editor drag (it only runs in editors); false
    /// after a browser select-all, in an app whose read-only text only a copy can read (<paramref name="copyOnlyApp"/>) and
    /// for an explicit capture (any app).
    /// </summary>
    internal static bool CopyIsEditable(CaptureMode mode, bool browserSelectAll, bool copyOnlyApp = false) =>
        !browserSelectAll && !copyOnlyApp && mode == CaptureMode.Passive;

    private static async Task<SelectionCaptureResult> CopyAsync(
        nint source, UiaSelection uia, string allowedReason, bool isEditable)
    {
        if (!ClipboardTransaction.TryBegin(out var transaction, out var refusal)) return NotCaptured(uia, refusal);
        using (transaction)
        {
            // The AT-SPI read and the snapshot took time: the copy would hit another window.
            if (!ForegroundGuard.IsStill(source)) return NotCaptured(uia, "foregroundChanged");
            var abortReason = "foregroundChanged";
            var sequenceAtSend = transaction.SequenceBefore;
            // The policy allowed a code editor only for a positively identified editor pane: SendCopy may go there.
            var sent = InputSynth.SendCopy(stillAllowed: () =>
            {
                // Right before the send: a write since the snapshot is someone else's, and the restore would erase it.
                sequenceAtSend = ClipboardGuard.SequenceNumber;
                if (sequenceAtSend != transaction.SequenceBefore)
                {
                    abortReason = "foreignClipboardWrite";
                    return false;
                }
                return ForegroundGuard.IsStill(source);
            }, editorFocusChecked: true);
            if (sent == InputSendResult.Aborted) return NotCaptured(uia, abortReason);

            ClipboardGuard.WaitForChange(sequenceAtSend, CopyTimeout);
            await Task.Delay(SettleDelay).ConfigureAwait(false);
            // A copy that landed after the 500 ms wait counts too, so the restore does not skip and leave the synthetic copy on the clipboard.
            var landed = ClipboardGuard.SequenceNumber != sequenceAtSend;
            string? text = null;
            var waited = false;
            if (landed)
            {
                var before = ClipboardGuard.SequenceNumber;
                text = ClipboardGuard.ReadText();
                if (text is null)
                {
                    // Nothing readable yet (the owner still converting, or busy): once more at the restore point.
                    await Task.Delay(RestoreDelay - SettleDelay).ConfigureAwait(false);
                    waited = true;
                    before = ClipboardGuard.SequenceNumber;
                    text = ClipboardGuard.ReadText();
                }
                var after = ClipboardGuard.SequenceNumber;
                if (before != after)
                {
                    // Someone else wrote the clipboard during the read: never taken for the copy, never restored over.
                    return NotCaptured(uia, "foreignClipboardWrite") with { ClipboardRestore = transaction.Restore() };
                }
                transaction.MarkAsOwn(after);
            }
            if (!waited) await Task.Delay(RestoreDelay - SettleDelay).ConfigureAwait(false);
            var restore = transaction.Restore();

            if (string.IsNullOrWhiteSpace(text))
            {
                var reason = sent == InputSendResult.NotInserted ? "notInserted" : landed ? "copyEmpty" : "copyNotLanded";
                return NotCaptured(uia, reason) with { ClipboardRestore = restore };
            }
            text = AtSpiModel.CleanText(text, UiaSelectionReader.MaxTextLength, out var truncated);
            if (string.IsNullOrWhiteSpace(text)) return NotCaptured(uia, "copyEmpty") with { ClipboardRestore = restore };
            return new(SelectionCaptureStatus.Captured, text, isEditable, SelectionCaptureMethod.SyntheticCopy,
                allowedReason, [], uia.Status, truncated, restore);
        }
    }

    /// <summary>Nothing captured: <see cref="SelectionCaptureStatus.Empty"/> when AT-SPI saw an empty selection.</summary>
    private static SelectionCaptureResult NotCaptured(UiaSelection uia, string reason) => new(
        uia.Status == UiaCaptureStatus.Empty ? SelectionCaptureStatus.Empty : SelectionCaptureStatus.Unavailable,
        "", false, SelectionCaptureMethod.None, reason, [], uia.Status);
}
