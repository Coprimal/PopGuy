using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PopGuy.Linux.Core.Capture;
using PopGuy.Platform.Capture;
using PopGuy.Platform.Input;
using PopGuy.Platform.Session;
using PopGuy.Platform.SystemServices;
using PopGuy.Platform.Windowing;

namespace PopGuy.Platform.Output;

/// <summary>How a paste-back ended.</summary>
public enum PasteBackStatus
{
    /// <summary>The paste chord reached the source (the effect is not checked: the paste replaces its selection, or lands at the caret).</summary>
    Pasted,

    /// <summary>Kept for API parity with Windows ("uipi"); never returned on Linux, which has no privilege filter between apps.</summary>
    Blocked,

    /// <summary>
    /// Not pasted (see <see cref="PasteBackResult.Reason"/>): no key reached the source (but for "notInserted"), and the
    /// user's clipboard was never touched or is back. The App can offer the result as a copy instead.
    /// </summary>
    Refused,
}

/// <summary>
/// A paste-back's outcome, for the App and for logs (never log the text). Reasons: "pasted"; "empty"; "unknownProcess"
/// (no source window, no readable process, or PopGuy's own window); "sourceGone"; "sourceNotForeground" (the target did not
/// come to the front within 300 ms); "foregroundChanged" (the source was not, or no longer, the focused window; nothing
/// sent); "modifierHeld" (the user kept a modifier down for 500 ms); a <see cref="ClipboardTransaction.TryBegin"/> refusal
/// ("transactionInProgress", "clipboardBusy", "tooLarge", "formatsSkipped"); "writeFailed"; "notInserted" (the backend could
/// not send the chord).
/// </summary>
public sealed record PasteBackResult(PasteBackStatus Status, string Reason, ClipboardRestoreResult? ClipboardRestore = null);

/// <summary>
/// Pastes a result back into the source app through the clipboard, which is always given back. The flow (spike 2.3): snapshot
/// the clipboard, own CLIPBOARD (and PRIMARY for xterm, which pastes with Shift+Insert) with the text, send the target's
/// paste chord (<see cref="PasteChord"/>) only while the source is still the focused window, wait until PopGuy served the
/// target's read (+30 ms), and give the user's clipboard back at least 150 ms after the paste, never while a transfer is in
/// flight and never over a newer copy by the user. Every refusal leaves the clipboard untouched (or already back).
/// Terminals are not refused: their chord is in <see cref="PasteChord"/>.
/// </summary>
public static class PasteBack
{
    private static readonly TimeSpan RestoreDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>After the Composer's or the emoji picker's paste: the target was just reactivated and may read the clipboard late.</summary>
    private static readonly TimeSpan ReactivatedRestoreDelay = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan ForegroundTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ForegroundPollInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan ForegroundSettleDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan ModifierWait = TimeSpan.FromMilliseconds(500);
    private const int ServedTimeoutMs = 1000;
    private const int ServedGraceMs = 30;
    private const int InFlightTimeoutMs = 1000;

    // The Windows virtual-key codes isUserKeyDown is asked about (the delegate is the shared App's, API parity): Shift, Ctrl, Alt, Win.
    private static readonly uint[] ModifierKeys = [0x10, 0x11, 0x12, 0x5B, 0x5C];

    /// <summary>
    /// Pastes <paramref name="text"/> into <paramref name="source"/> (the capture's <see cref="ForegroundApp"/>), which must
    /// still be the focused window: the toolbar never takes the focus on X11, so a changed focus means the user moved on.
    /// The result comes after the clipboard restore.
    /// </summary>
    /// <param name="isUserKeyDown">Whether the user still holds a key (Windows virtual-key codes), for the modifier check.</param>
    public static Task<PasteBackResult> PasteAsync(string text, ForegroundApp source, Func<uint, bool>? isUserKeyDown = null) =>
        Run(text, source, isUserKeyDown, activate: false, ReactivatedOrNot(false));

    /// <summary>
    /// The Terminal Composer's paste into <paramref name="target"/> (the window it was opened from): the target is activated
    /// first, then pasted into with a 500 ms clipboard restore.
    /// </summary>
    /// <param name="log">Gets the reason code of a paste that did not go through (never the text); called on any thread.</param>
    public static async Task<PasteBackResult> PasteForComposeAsync(
        string text, nint target, Func<uint, bool>? isUserKeyDown = null, Action<string>? log = null)
    {
        var result = await Run(text, ForegroundApp.Of(target), isUserKeyDown, activate: true, ReactivatedOrNot(true)).ConfigureAwait(false);
        if (result.Status != PasteBackStatus.Pasted) log?.Invoke($"compose paste: {result.Status} ({result.Reason})");
        return result;
    }

    /// <summary>
    /// The Emoji Picker's insertion: <paramref name="source"/> gets the focus back and the emoji is pasted through the
    /// clipboard (X11 has no Unicode key typing: <see cref="InputSynth.SendUnicode"/> is not used).
    /// </summary>
    public static async Task<PasteBackResult> TypeForEmojiAsync(
        string text, ForegroundApp source, Func<uint, bool>? isUserKeyDown = null, Action<string>? log = null)
    {
        var result = await Run(text, source, isUserKeyDown, activate: true, ReactivatedOrNot(true)).ConfigureAwait(false);
        if (result.Status != PasteBackStatus.Pasted) log?.Invoke($"emoji typing: {result.Status} ({result.Reason})");
        return result;
    }

    private static TimeSpan ReactivatedOrNot(bool reactivated) => reactivated ? ReactivatedRestoreDelay : RestoreDelay;

    private static Task<PasteBackResult> Run(
        string text, ForegroundApp source, Func<uint, bool>? isUserKeyDown, bool activate, TimeSpan restoreDelay)
    {
        if (string.IsNullOrEmpty(text)) return Task.FromResult(Refused("empty"));
        if (source.Hwnd == 0 || source.IsOwnProcess || source.Exe is null) return Task.FromResult(Refused("unknownProcess"));
        return Task.Run(() => RunCoreAsync(text, source.Hwnd, isUserKeyDown, activate, restoreDelay));
    }

    private static async Task<PasteBackResult> RunCoreAsync(
        string text, nint source, Func<uint, bool>? isUserKeyDown, bool activate, TimeSpan restoreDelay)
    {
        if (!ToolbarWindowStyle.IsAlive(source)) return Refused("sourceGone");
        if (!ForegroundGuard.IsStill(source))
        {
            if (!activate) return Refused("foregroundChanged");
            ToolbarWindowStyle.SetForeground(source);
            if (!await WaitForForegroundAsync(source).ConfigureAwait(false)) return Refused("sourceNotForeground");
            await Task.Delay(ForegroundSettleDelay).ConfigureAwait(false);
        }
        if (!await WaitModifiersReleasedAsync(isUserKeyDown).ConfigureAwait(false)) return Refused("modifierHeld");

        // The chord of the window that will receive it (the same lookup InputSynth.SendPaste does at send time).
        var info = (LinuxSession.Backend as IWindowProcessInfo)?.ProcessInfo(source);
        var hasPtyChild = info?.HasPtyChild ?? false;
        var paste = PasteChord.Describe(info?.Comm, info?.WmClass, hasPtyChild);
        // Pastejacking: a terminal runs pasted newlines and honours escape sequences, so AI-derived text is made inert first.
        if (PasteChord.IsTerminal(info?.Comm, info?.WmClass, hasPtyChild))
        {
            text = TerminalPasteSanitizer.Sanitize(text);
            if (text.Length == 0) return Refused("empty");
        }

        if (!ClipboardTransaction.TryBegin(out var transaction, out var beginRefusal)) return Refused(beginRefusal);
        using (transaction)
        {
            // Set once the clipboard was written and cleared once the restore ran: a throw in between still restores it.
            var needsRestore = false;
            try
            {
                // The snapshot took time: the paste would hit another window.
                if (!ForegroundGuard.IsStill(source)) return Refused("foregroundChanged");
                var wrote = ClipboardGuard.WriteText(text, excludeFromHistory: true, restoreOnFailure: null, alsoPrimary: paste.NeedsPrimary, out var sequence);
                // Marked even on a failed write: a half-done takeover is then put back (RestoreIfUnchanged).
                transaction.MarkAsOwn(sequence);
                needsRestore = true;
                if (!wrote) return Refused("writeFailed") with { ClipboardRestore = RestoreNow(transaction, ref needsRestore) };

                var selection = X11Selection.Get();
                var servedBefore = selection?.ServedData ?? 0;
                // The check right before the chord leaves: the focus may have moved while the clipboard was written.
                var sent = InputSynth.SendPaste(isUserKeyDown, () => ForegroundGuard.IsStill(source));
                if (sent == InputSendResult.Aborted) return Refused("foregroundChanged") with { ClipboardRestore = RestoreNow(transaction, ref needsRestore) };
                if (sent != InputSendResult.Sent) return Refused("notInserted") with { ClipboardRestore = RestoreNow(transaction, ref needsRestore) };

                var sinceSend = Stopwatch.StartNew();
                if (selection is not null && selection.WaitServed(servedBefore, ServedTimeoutMs)) await Task.Delay(ServedGraceMs).ConfigureAwait(false);
                var remaining = restoreDelay - sinceSend.Elapsed;
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining).ConfigureAwait(false);
                // Never swap the data under a transfer that is still running (an INCR paste of a long text).
                await WaitNoTransferAsync(selection).ConfigureAwait(false);
                return new PasteBackResult(PasteBackStatus.Pasted, "pasted", RestoreNow(transaction, ref needsRestore));
            }
            finally
            {
                // An exception between the write and the restore: the user's clipboard still comes back.
                if (needsRestore) RestoreNow(transaction, ref needsRestore);
                // After the restore: PRIMARY held PopGuy's text only for the Shift+Insert paste.
                if (paste.NeedsPrimary) ClipboardGuard.ReleasePrimary();
            }
        }
    }

    private static ClipboardRestoreResult RestoreNow(ClipboardTransaction transaction, ref bool needsRestore)
    {
        needsRestore = false;
        return transaction.Restore();
    }

    /// <summary>Waits up to 500 ms for the user to let go of Shift, Ctrl, Alt and Win; true at once without a probe.</summary>
    private static async Task<bool> WaitModifiersReleasedAsync(Func<uint, bool>? isUserKeyDown)
    {
        if (isUserKeyDown is null) return true;
        var watch = Stopwatch.StartNew();
        while (ModifierKeys.Any(isUserKeyDown))
        {
            if (watch.Elapsed >= ModifierWait) return false;
            await Task.Delay(ForegroundPollInterval).ConfigureAwait(false);
        }
        return true;
    }

    private static async Task WaitNoTransferAsync(X11Selection? selection)
    {
        if (selection is null) return;
        var watch = Stopwatch.StartNew();
        while (selection.InFlight > 0 && watch.ElapsedMilliseconds < InFlightTimeoutMs) await Task.Delay(5).ConfigureAwait(false);
    }

    private static async Task<bool> WaitForForegroundAsync(nint source)
    {
        var watch = Stopwatch.StartNew();
        while (!ForegroundGuard.IsStill(source))
        {
            if (watch.Elapsed >= ForegroundTimeout) return false;
            await Task.Delay(ForegroundPollInterval).ConfigureAwait(false);
        }
        return true;
    }

    private static PasteBackResult Refused(string reason) => new(PasteBackStatus.Refused, reason);
}

/// <summary>
/// A fingerprint of the clipboard's contents for the paste probe: SHA-256 over the sorted "target:sha256(data)" lines of a
/// snapshot, so two equal clipboards give the same value without anything readable leaving the process.
/// </summary>
public static class ClipboardFingerprint
{
    /// <summary>The fingerprint of the clipboard now; null when it could not be read. Blocks: not on the UI thread.</summary>
    public static string? Compute()
    {
        using var snapshot = ClipboardGuard.Snapshot();
        if (snapshot is null) return null;
        var lines = snapshot.Targets
            .Select(t => $"{t.Target}:{Convert.ToHexString(SHA256.HashData(t.Data))}")
            .Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }
}

/// <summary>DEBUG-probe support: preloads the clipboard with arbitrary targets and names the chord a window gets.</summary>
public static class PasteProbeSupport
{
    /// <summary>Makes PopGuy the CLIPBOARD owner of exactly <paramref name="targets"/> (target name = data type). False if the takeover failed.</summary>
    public static bool Preload(IReadOnlyList<(string Target, byte[] Data)> targets)
    {
        var selection = X11Selection.Get();
        if (selection is null) return false;
        var owned = targets.Select(t => new OwnedTarget(t.Target, t.Target, t.Data)).ToList();
        return selection.Own(owned, alsoPrimary: false, null, out _) == OwnResult.Ok;
    }

    /// <summary>The name of the paste chord <see cref="PasteBack"/> sends to <paramref name="hwnd"/> (a <see cref="KeyChord"/> name).</summary>
    public static string ChordName(nint hwnd)
    {
        var info = (LinuxSession.Backend as IWindowProcessInfo)?.ProcessInfo(hwnd);
        return PasteChord.Describe(info?.Comm, info?.WmClass, info?.HasPtyChild ?? false).Chord.ToString();
    }
}
