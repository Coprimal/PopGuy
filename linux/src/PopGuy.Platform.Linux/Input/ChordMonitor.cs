using PopGuy.Core.Diagnostics;
using PopGuy.Core.Settings;
using PopGuy.Core.Text;
using PopGuy.Platform.Capture;
using PopGuy.Platform.Session;
using PopGuy.Platform.SystemServices;

namespace PopGuy.Platform.Input;

/// <summary>A Ctrl+C+C chord that fired (spec-1 section 1.4). Same public shape as the Windows type.</summary>
/// <param name="Timestamp">The second tap's time in milliseconds (the X server time on Linux).</param>
/// <param name="App">The foreground app when the chord fired (the capture's source).</param>
/// <param name="ClipboardText">
/// The text the user's own copy put on the clipboard (read once the copy settled), or null when the clipboard did not
/// change since the first tap (or the first tap had no clipboard sequence number), holds no text, holds a secret (its owner
/// set the password-manager hint) or could not be read. Use it only when accessibility captures nothing, never when it
/// reports a password field (the user's copy may hold the password), and only in memory (never log it).
/// </param>
/// <param name="IsTruncated">The copy was longer than 1,000,000 characters: <paramref name="ClipboardText"/> holds the first million.</param>
public sealed record ChordFire(uint Timestamp, ForegroundApp App, string? ClipboardText, bool IsTruncated)
{
    /// <summary>The clipboard sequence number the first tap saw before its copy (what the restore is keyed by); null when it had none. Set by the session backend.</summary>
    internal uint? ArmingSequence { get; init; }

    /// <summary>The clipboard sequence number the second tap saw before its copy (what the wait for its copy starts from); null when it had none. Set by the session backend.</summary>
    internal uint? SecondSequence { get; init; }
}

/// <summary>
/// The Ctrl+C+C chord, Linux side: the session backend detects the two taps (<see cref="ISessionBackend.ChordFired"/>:
/// the X11 input thread runs Core's DoubleTapDetector over the XInput2 raw keys, 300 ms strict, Ctrl only, any other key
/// resets, PopGuy's own synthetic keys never count); this monitor never branches on the session. On a fire it reads the
/// user's own copy and puts the clipboard from before the first tap back afterwards, as the Windows monitor does.
/// <para>
/// The chord never sends a copy: both of the user's Ctrl+C presses reached the app, which copied the selection. On a
/// fire, the monitor waits for the second copy (500 ms at most), lets it settle (150 ms), reads its text (never when the
/// clipboard's owner marked it secret), raises <see cref="Fired"/>, and 150 ms later restores the cached snapshot keyed
/// by the first tap's clipboard sequence number (<see cref="ClipboardHistoryCache"/>), only if it is complete and nobody
/// copied since the settle point. A missing or incomplete entry means no restore (logged): the clipboard keeps the
/// user's copy. The wait-to-restore window holds <see cref="ClipboardTransaction.Gate"/> (the lock every
/// <see cref="ClipboardTransaction"/> holds), so no capture or paste runs in between. The App must not run
/// <see cref="SelectionCapture"/> in <see cref="CaptureMode.Explicit"/> for the chord: it reads accessibility and falls
/// back to <see cref="ChordFire.ClipboardText"/>.
/// </para>
/// <para>
/// Differences from Windows, by design: detection is in the backend, so <see cref="Handle"/> (still called by the shared
/// key loop for every key) does nothing; and the cache's arming (<see cref="ClipboardHistoryCache.MarkArming"/>) is
/// marked when the chord fires (at most 300 ms after the first tap), not at the first tap: the pre-copy entry is still
/// cached then (an entry is only evicted five seconds after the clipboard moved on).
/// </para>
/// Threading: <see cref="Enabled"/> and <see cref="Apply"/> may be called from any thread. <see cref="Fired"/> is raised
/// on the thread pool.
/// </summary>
public sealed class ChordMonitor : IDisposable
{
    /// <summary>How long the monitor waits for the second tap's copy to land.</summary>
    private static readonly TimeSpan CopyTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>After the copy landed: it counts as settled and is read.</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>After the capture (the settle point): the clipboard from before the chord comes back.</summary>
    private static readonly TimeSpan RestoreDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>How long a fire waits for a running clipboard transaction (a capture lasts about 1.3 s at most).</summary>
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(2);

    private const string PasswordHintTarget = "x-kde-passwordManagerHint";
    private static readonly byte[] PasswordHintValue = "secret"u8.ToArray();

    private readonly ClipboardHistoryCache _cache;
    private readonly Action<string>? _log;
    private readonly ISessionBackend _backend = LinuxSession.Backend;
    private volatile bool _enabled = true;
    private int _disposed;

    /// <param name="input">Kept for API parity: the backend owns the key stream, this monitor does not read it.</param>
    /// <param name="cache">The clipboard history the restore comes from.</param>
    /// <param name="log">Gets restore outcomes and failures; never the clipboard's text.</param>
    public ChordMonitor(GlobalInput input, ClipboardHistoryCache cache, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        _cache = cache;
        _log = log;
        _backend.ChordFired += OnBackendFired;
    }

    /// <summary>
    /// The chord fired. Raised on the thread pool once the user's copy settled; the restore follows 150 ms later,
    /// whatever the handler does (a toolbar already showing, an empty selection).
    /// </summary>
    public event Action<ChordFire>? Fired;

    /// <summary>Whether the chord is on. While off, a fire is dropped. Any thread.</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>
    /// Turns the chord on or off from the settings: off when <see cref="AppSettings.TriggerChordEnabled"/> is false or
    /// <see cref="AppSettings.ChordReplacementShortcut"/> is set (the replacement hotkey takes over). Any thread.
    /// </summary>
    public void Apply(AppSettings settings) =>
        Enabled = settings.TriggerChordEnabled && settings.ChordReplacementShortcut is null;

    /// <summary>API parity with Windows: the shared key loop calls it for every key. Detection is in the session backend, so it does nothing.</summary>
    public void Handle(KeyEvent key)
    {
    }

    /// <summary>Stops listening to the backend.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _backend.ChordFired -= OnBackendFired;
    }

    // On the pool already (the backend raises there); starts the work and returns.
    private void OnBackendFired(ChordFire fire)
    {
        if (!_enabled || Volatile.Read(ref _disposed) == 1)
        {
            // Off: the first tap's arming was never marked, so there is nothing to release.
            return;
        }
        _ = Task.Run(() => FireAsync(fire));
    }

    private async Task FireAsync(ChordFire fire)
    {
        var arming = fire.ArmingSequence;
        var second = fire.SecondSequence;
        try
        {
            if (arming is { } armed) _cache.MarkArming(armed);
            else _log?.Invoke("chord: a first tap without a clipboard sequence number, no restore");
            if (!await ClipboardTransaction.Gate.WaitAsync(GateTimeout).ConfigureAwait(false))
            {
                // Another transaction holds the clipboard: read it anyway, but do not restore over that transaction.
                _log?.Invoke("chord: clipboard transaction in progress, no restore");
                Raise(fire, await ReadCopyAsync(arming, second).ConfigureAwait(false));
                if (arming is { } a) _cache.CompleteArming(a);
                return;
            }
            try
            {
                var (text, settled) = await ReadCopyAsync(arming, second).ConfigureAwait(false);
                Raise(fire, (text, settled));
                await Task.Delay(RestoreDelay - SettleDelay).ConfigureAwait(false);
                Restore(arming, settled);
            }
            finally
            {
                ClipboardTransaction.Gate.Release();
            }
        }
        catch (Exception e)
        {
            _log?.Invoke($"chord: fire failed, {DiagnosticsFormat.ErrorSummary(e)}");
            if (arming is { } a) _cache.CompleteArming(a);
        }
    }

    /// <summary>Waits for the second tap's copy, lets it settle, and reads its text and the settled sequence number.</summary>
    private async Task<(string? Text, uint Settled)> ReadCopyAsync(uint? arming, uint? second)
    {
        if (second is { } before) ClipboardGuard.WaitForChange(before, CopyTimeout);
        await Task.Delay(SettleDelay).ConfigureAwait(false);
        var settled = ClipboardGuard.SequenceNumber;
        // Unchanged since the first tap: neither press copied anything (no selection), so the text is not the selection.
        // Without the first tap's number, a change cannot be told from stale contents: no text.
        string? text = null;
        if (arming is { } first && settled != first)
        {
            if (IsMarkedSecret()) _log?.Invoke("chord: the copy is marked secret, not read");
            else text = ClipboardGuard.ReadText();
        }
        return (string.IsNullOrWhiteSpace(text) ? null : text, settled);
    }

    /// <summary>The clipboard's owner set the password-manager hint to "secret": its text is never read.</summary>
    private static bool IsMarkedSecret()
    {
        var selection = X11Selection.Get();
        if (selection is null) return false;
        var offered = selection.ReadTargets(SelectionKind.Clipboard);
        if (offered.Status != SelectionReadStatus.Ok || !offered.Names.Contains(PasswordHintTarget)) return false;
        var hint = selection.Read(SelectionKind.Clipboard, PasswordHintTarget, 1024);
        return hint.Status == SelectionReadStatus.Ok && hint.Data is not null && hint.Data.AsSpan().SequenceEqual(PasswordHintValue);
    }

    private void Raise(ChordFire detected, (string? Text, uint Settled) copy)
    {
        var text = copy.Text is { } copied ? LineEndings.ToLf(copied) : null;
        var truncated = text is not null && text.Length > UiaSelectionReader.MaxTextLength;
        if (truncated) text = text![..UiaSelectionReader.MaxTextLength];
        var fire = new ChordFire(detected.Timestamp, detected.App, text, truncated);
        // Off this thread: a handler that starts a clipboard transaction must not wait on the gate held here.
        _ = Task.Run(() =>
        {
            try
            {
                Fired?.Invoke(fire);
            }
            catch (Exception e)
            {
                _log?.Invoke($"chord: a Fired handler threw, {DiagnosticsFormat.ErrorSummary(e)}");
            }
        });
    }

    /// <summary>Puts back the clipboard from before the first tap, if complete and unchanged since <paramref name="settled"/>.</summary>
    private void Restore(uint? arming, uint settled)
    {
        if (arming is not { } key) return; // logged at the fire
        try
        {
            string outcome;
            if (!_cache.TryGetBefore(key, out var cached)) outcome = "missing";
            else if (!cached.IsComplete) outcome = cached.IsTooLarge ? "tooLarge" : "incomplete";
            else outcome = ClipboardGuard.RestoreIfUnchanged(cached, settled).ToString();
            _log?.Invoke($"chord: restore {outcome}");
        }
        finally
        {
            _cache.CompleteArming(key);
        }
    }
}
