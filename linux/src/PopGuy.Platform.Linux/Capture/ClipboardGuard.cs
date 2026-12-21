using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using PopGuy.Core.Diagnostics;
using PopGuy.Linux.Core.Capture;
using PopGuy.Platform.Session;

namespace PopGuy.Platform.Capture;

/// <summary>
/// A copy of the clipboard's contents: every kept target's bytes, byte-exact (the targets <see cref="SelectionTargets"/>
/// keeps; protocol-meta targets are never stored). Dispose it, which zeroes the bytes. Only a snapshot that is
/// <see cref="IsComplete"/> is ever restored: one over 64 MiB (<see cref="IsTooLarge"/>, which holds no data), with a
/// target left out, or with its data omitted would bring the clipboard back only partly.
/// </summary>
public sealed class ClipboardSnapshot : IDisposable
{
    private readonly List<OwnedTarget> _targets;
    private readonly Lock _gate = new();
    private bool _disposed;

    internal ClipboardSnapshot(
        uint sequenceNumber,
        List<OwnedTarget> targets,
        long totalBytes,
        bool isTooLarge,
        int skippedFormatCount,
        bool isExcludedFromMonitoring,
        bool isDataOmitted)
    {
        SequenceNumber = sequenceNumber;
        _targets = targets;
        TotalBytes = totalBytes;
        IsTooLarge = isTooLarge;
        SkippedFormatCount = skippedFormatCount;
        IsExcludedFromMonitoring = isExcludedFromMonitoring;
        IsDataOmitted = isDataOmitted;
    }

    /// <summary>The clipboard sequence number the contents had (the owner-change counter, read before and after the snapshot).</summary>
    public uint SequenceNumber { get; }

    /// <summary>The bytes held (or, when too large, the bytes read before giving up).</summary>
    public long TotalBytes { get; }

    /// <summary>The contents exceed the 64 MiB cap; the snapshot holds no data and is never restored.</summary>
    public bool IsTooLarge { get; }

    /// <summary>Offered targets left out: unreadable (timeout, not 8-bit data) or with an invalid name. Never restored then.</summary>
    public int SkippedFormatCount { get; }

    /// <summary>The owner marked the contents secret (x-kde-passwordManagerHint = secret): clipboard history must not keep them.</summary>
    public bool IsExcludedFromMonitoring { get; }

    /// <summary>The data of an excluded clipboard was deliberately not read.</summary>
    public bool IsDataOmitted { get; }

    /// <summary>True when restoring it would bring the clipboard back whole.</summary>
    public bool IsComplete => !IsTooLarge && SkippedFormatCount == 0 && !IsDataOmitted;

    /// <summary>How many targets are held.</summary>
    public int FormatCount
    {
        get
        {
            lock (_gate) return _targets.Count;
        }
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate) return _disposed;
        }
    }

    /// <summary>The held targets (a copy of the list; the arrays are shared, so do not dispose while it is used).</summary>
    internal IReadOnlyList<OwnedTarget> Targets
    {
        get
        {
            lock (_gate) return [.. _targets];
        }
    }

    /// <summary>Zeroes and frees the held data.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var target in _targets) CryptographicOperations.ZeroMemory(target.Data);
            _targets.Clear();
        }
    }
}

/// <summary>How a conditional clipboard restore ended.</summary>
public enum ClipboardRestoreResult
{
    /// <summary>The snapshot is back on the clipboard.</summary>
    Restored,

    /// <summary>Nothing to do: the clipboard still holds the snapshot's contents (nobody changed it).</summary>
    Unchanged,

    /// <summary>
    /// Not restored: someone else changed the clipboard after PopGuy's own change (the user copied something new), and
    /// their contents are never overwritten.
    /// </summary>
    SkippedClipboardChanged,

    /// <summary>
    /// The snapshot cannot be restored: not <see cref="ClipboardSnapshot.IsComplete"/> (too large, a target left out,
    /// data omitted), so a restore would bring the clipboard back only partly.
    /// </summary>
    NotRestorable,

    /// <summary>The selection could not be taken over or a target was refused.</summary>
    Failed,
}

/// <summary>
/// The clipboard around a synthetic copy or paste, so the user's clipboard is never left clobbered. Use
/// <see cref="ClipboardTransaction"/>: it takes the <see cref="Snapshot"/> first and refuses to start when the
/// clipboard could not be saved completely, writes, and restores only what PopGuy itself changed. X11 has no clipboard
/// storage: PopGuy "writes" by becoming the CLIPBOARD owner and serving the data, and "restores" by serving the snapshot
/// (through <see cref="X11Selection"/>, in X11 and, via XWayland, GNOME Wayland sessions). The sequence number is the
/// CLIPBOARD owner-change counter of the session backend. Any thread.
/// </summary>
public static class ClipboardGuard
{
    /// <summary>A snapshot whose targets exceed this in total is stored as too large.</summary>
    internal const long MaxSnapshotBytes = SelectionTargets.MaxTotalBytes;

    /// <summary><see cref="ReadText"/> refuses text over this.</summary>
    internal const long MaxTextBytes = 16L * 1024 * 1024;

    private const string PasswordHintTarget = "x-kde-passwordManagerHint";
    private static readonly byte[] PasswordHintValue = "secret"u8.ToArray();

    private static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>One snapshot may take this long in all; a target left unread then counts as skipped.</summary>
    private const int SnapshotBudgetMs = 8000;

    /// <summary>The clipboard's change counter: moves whenever its owner changes (any client, PopGuy's own writes included).</summary>
    public static uint SequenceNumber => LinuxSession.Backend.ClipboardSequence();

    /// <summary>
    /// Copies every kept target of the clipboard byte-exact. Null when it could not be read reliably (no X server, the
    /// owner did not answer, or the clipboard changed while it was read, twice). An empty clipboard gives a complete
    /// snapshot with no targets. Zero it with Dispose.
    /// </summary>
    public static ClipboardSnapshot? Snapshot() => Snapshot(omitExcludedData: false);

    /// <summary>
    /// <see cref="Snapshot()"/>; with <paramref name="omitExcludedData"/>, contents their owner marked secret are
    /// recognized from the hint alone and their data is never read (<see cref="ClipboardSnapshot.IsDataOmitted"/>).
    /// </summary>
    internal static ClipboardSnapshot? Snapshot(bool omitExcludedData)
    {
        var selection = X11Selection.Get();
        if (selection is null) return null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var before = SequenceNumber;
            var snapshot = Collect(selection, before, omitExcludedData);
            if (snapshot is null) return null;
            // A copy in the middle makes the snapshot torn (targets of two contents): read again.
            if (SequenceNumber == before) return snapshot;
            snapshot.Dispose();
        }
        return null;
    }

    private static ClipboardSnapshot? Collect(X11Selection selection, uint sequence, bool omitExcludedData)
    {
        if (!selection.HasOwner(SelectionKind.Clipboard))
            return new ClipboardSnapshot(sequence, [], 0, false, 0, false, false);
        var offered = selection.ReadTargets(SelectionKind.Clipboard);
        // An owner that cannot even list its targets: the clipboard cannot be saved.
        if (offered.Status != SelectionReadStatus.Ok) return null;

        var watch = Stopwatch.StartNew();
        var skipped = offered.Invalid;
        var excluded = false;
        if (offered.Names.Contains(PasswordHintTarget))
        {
            var hint = selection.Read(SelectionKind.Clipboard, PasswordHintTarget, 1024, totalMs: SnapshotBudgetMs);
            excluded = hint.Status == SelectionReadStatus.Ok && hint.Data is not null && hint.Data.AsSpan().SequenceEqual(PasswordHintValue);
            if (excluded && omitExcludedData) return new ClipboardSnapshot(sequence, [], 0, false, skipped, true, true);
        }

        var targets = new List<OwnedTarget>();
        long total = 0;
        foreach (var name in offered.Names)
        {
            var left = SnapshotBudgetMs - (int)watch.ElapsedMilliseconds;
            if (left <= 0)
            {
                skipped++;
                continue;
            }
            var remaining = SelectionTargets.MaxTotalBytes - total;
            var read = selection.Read(SelectionKind.Clipboard, name, Math.Min(SelectionTargets.MaxTargetBytes, remaining), totalMs: left);
            switch (read.Status)
            {
                case SelectionReadStatus.Ok when read.Format == 8 && read.Data is not null:
                    var type = SelectionTargets.IsValidName(read.Type) ? read.Type! : name;
                    total += read.Data.Length;
                    targets.Add(new OwnedTarget(name, type, read.Data));
                    break;
                case SelectionReadStatus.TooLarge:
                    foreach (var held in targets) CryptographicOperations.ZeroMemory(held.Data);
                    return new ClipboardSnapshot(sequence, [], total, true, skipped, excluded, false);
                case SelectionReadStatus.Refused:
                    // The owner listed it but cannot convert it: there is no data to lose.
                    break;
                default:
                    // Timeout, not 8-bit data, a failed read: the target cannot be brought back.
                    skipped++;
                    break;
            }
        }
        return new ClipboardSnapshot(sequence, targets, total, false, skipped, excluded, false);
    }

    /// <summary>
    /// Becomes the clipboard owner and serves <paramref name="snapshot"/>; an empty snapshot gives the clipboard up. False
    /// when the snapshot is not <see cref="ClipboardSnapshot.IsComplete"/> or the takeover failed. Waits (at most 1 s)
    /// for requests PopGuy is still serving before it swaps the data. After a delay, prefer <see cref="RestoreIfUnchanged"/>:
    /// a change made meanwhile by someone else must not be overwritten.
    /// </summary>
    public static bool Restore(ClipboardSnapshot snapshot) => RestoreCore(snapshot, null) == ClipboardRestoreResult.Restored;

    /// <summary>
    /// Restores <paramref name="snapshot"/> only if the clipboard's sequence number is still
    /// <paramref name="expectedSequence"/> (the contents PopGuy caused). Otherwise
    /// <see cref="ClipboardRestoreResult.SkippedClipboardChanged"/>, or <see cref="ClipboardRestoreResult.Unchanged"/>
    /// when the clipboard holds the snapshot's own contents. <see cref="ClipboardRestoreResult.NotRestorable"/>
    /// (clipboard untouched) when the snapshot is not <see cref="ClipboardSnapshot.IsComplete"/>.
    /// </summary>
    public static ClipboardRestoreResult RestoreIfUnchanged(ClipboardSnapshot snapshot, uint expectedSequence)
    {
        if (!snapshot.IsComplete || snapshot.IsDisposed) return ClipboardRestoreResult.NotRestorable;
        var current = SequenceNumber;
        if (current == snapshot.SequenceNumber) return ClipboardRestoreResult.Unchanged;
        if (current != expectedSequence) return ClipboardRestoreResult.SkippedClipboardChanged;
        // The owner takes over only if the counter still equals the expected one once the pending events are applied.
        return RestoreCore(snapshot, expectedSequence);
    }

    private static ClipboardRestoreResult RestoreCore(ClipboardSnapshot snapshot, uint? requireSequence)
    {
        if (!snapshot.IsComplete || snapshot.IsDisposed) return ClipboardRestoreResult.NotRestorable;
        var selection = X11Selection.Get();
        if (selection is null) return ClipboardRestoreResult.Failed;
        var targets = snapshot.Targets;
        if (targets.Count == 0)
        {
            // An empty clipboard comes back as one: drop PopGuy's data and the ownership.
            if (requireSequence is { } expected && SequenceNumber != expected) return ClipboardRestoreResult.SkippedClipboardChanged;
            selection.Release(SelectionKind.Clipboard);
            LinuxSession.Backend.NotifyOwnClipboardWrite();
            return ClipboardRestoreResult.Restored;
        }
        return selection.Own(targets, alsoPrimary: false, requireSequence, out _) switch
        {
            OwnResult.Ok => RestoredNotified(),
            OwnResult.SequenceChanged => ClipboardRestoreResult.SkippedClipboardChanged,
            _ => ClipboardRestoreResult.Failed,
        };
    }

    /// <summary>Own() succeeded: tell the backend, so its sequence counts the write.</summary>
    private static ClipboardRestoreResult RestoredNotified()
    {
        LinuxSession.Backend.NotifyOwnClipboardWrite();
        return ClipboardRestoreResult.Restored;
    }

    /// <summary>
    /// Puts <paramref name="text"/> on the clipboard (UTF8_STRING, text/plain;charset=utf-8, text/plain, STRING, TEXT). With
    /// <paramref name="excludeFromHistory"/>, also the x-kde-passwordManagerHint target with the value "secret", which
    /// clipboard managers and history features honor. False if PopGuy could not become the owner; the snapshot in
    /// <paramref name="restoreOnFailure"/> is then given back, else the clipboard is left as it was.
    /// </summary>
    public static bool WriteText(string text, bool excludeFromHistory, ClipboardSnapshot? restoreOnFailure = null) =>
        WriteText(text, excludeFromHistory, restoreOnFailure, out _);

    /// <summary><see cref="WriteText(string, bool, ClipboardSnapshot?)"/>, plus the sequence number right after the write.</summary>
    internal static bool WriteText(string text, bool excludeFromHistory, ClipboardSnapshot? restoreOnFailure, out uint sequenceAfter) =>
        WriteText(text, excludeFromHistory, restoreOnFailure, alsoPrimary: false, out sequenceAfter);

    /// <summary>
    /// <see cref="WriteText(string, bool, ClipboardSnapshot?, out uint)"/>; with <paramref name="alsoPrimary"/> PopGuy
    /// owns PRIMARY too (xterm pastes it with Shift+Insert). That replaces the user's primary selection: give it up
    /// with <see cref="ReleasePrimary"/> after the paste.
    /// </summary>
    internal static bool WriteText(string text, bool excludeFromHistory, ClipboardSnapshot? restoreOnFailure, bool alsoPrimary, out uint sequenceAfter)
    {
        sequenceAfter = SequenceNumber;
        var selection = X11Selection.Get();
        if (selection is null) return false;
        var ok = selection.Own(TextTargets(text, excludeFromHistory), alsoPrimary, null, out _) == OwnResult.Ok;
        if (ok) LinuxSession.Backend.NotifyOwnClipboardWrite();
        if (!ok && restoreOnFailure is not null) Restore(restoreOnFailure);
        sequenceAfter = SequenceNumber;
        return ok;
    }

    /// <summary>Gives PRIMARY up if PopGuy owns it (see <see cref="WriteText(string, bool, ClipboardSnapshot?, bool, out uint)"/>).</summary>
    internal static void ReleasePrimary() => X11Selection.Get()?.Release(SelectionKind.Primary);

    private static List<OwnedTarget> TextTargets(string text, bool excludeFromHistory)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        // STRING is ISO 8859-1 by ICCCM: what does not fit becomes "?".
        var latin1 = Encoding.Latin1.GetBytes(text);
        List<OwnedTarget> targets =
        [
            new("UTF8_STRING", "UTF8_STRING", utf8),
            new("text/plain;charset=utf-8", "text/plain;charset=utf-8", utf8),
            new("text/plain", "text/plain", utf8),
            new("STRING", "STRING", latin1),
            new("TEXT", "STRING", latin1),
        ];
        if (excludeFromHistory) targets.Add(new OwnedTarget(PasswordHintTarget, PasswordHintTarget, PasswordHintValue.ToArray()));
        return targets;
    }

    /// <summary>
    /// The clipboard's text (UTF8_STRING, else text/plain;charset=utf-8, else STRING), or null if there is none, it is over
    /// 16 MiB, or the clipboard could not be read.
    /// </summary>
    public static string? ReadText()
    {
        var selection = X11Selection.Get();
        if (selection is null) return null;
        foreach (var target in new[] { "UTF8_STRING", "text/plain;charset=utf-8", "STRING" })
        {
            var read = selection.Read(SelectionKind.Clipboard, target, MaxTextBytes);
            if (read.Status == SelectionReadStatus.TooLarge) return null;
            if (read.Status != SelectionReadStatus.Ok || read.Data is null || read.Format != 8) continue;
            return target == "STRING" ? Encoding.Latin1.GetString(read.Data) : Encoding.UTF8.GetString(read.Data);
        }
        return null;
    }

    /// <summary>
    /// The clipboard's image/png bytes (a screenshot, a browser's "Copy Image"), or null if it offers none, it is over
    /// 32 MiB, or the clipboard could not be read. Uno's own clipboard reads text, HTML and file lists only.
    /// </summary>
    public static byte[]? ReadPng()
    {
        var selection = X11Selection.Get();
        if (selection is null) return null;
        var read = selection.Read(SelectionKind.Clipboard, "image/png", SelectionTargets.MaxTargetBytes);
        return read.Status == SelectionReadStatus.Ok && read.Format == 8 && read.Data is { Length: > 0 } data ? data : null;
    }

    /// <summary>
    /// Waits until the clipboard's sequence number differs from <paramref name="sequenceBefore"/>, polling every 10 ms
    /// for up to <paramref name="timeout"/> (500 ms by default). True if it changed. Blocks the caller.
    /// </summary>
    public static bool WaitForChange(uint sequenceBefore, TimeSpan? timeout = null)
    {
        var limit = timeout ?? DefaultWaitTimeout;
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (SequenceNumber != sequenceBefore) return true;
            if (watch.Elapsed >= limit) return false;
            Thread.Sleep(PollInterval);
        }
    }
}

/// <summary>
/// One clipboard save/write/restore around a synthetic copy or paste. Begin with <see cref="TryBegin"/>, which snapshots the
/// clipboard and refuses when it could not be saved completely; write with <see cref="WriteText"/> (the snapshot is put back
/// at once when that fails) or let the source app change the clipboard by a synthetic copy and call
/// <see cref="MarkCurrentAsOwn"/> once the copy landed; <see cref="Restore"/> after the delay puts the snapshot back only
/// if the clipboard still holds PopGuy's change, never over a newer copy by the user. Dispose zeroes the snapshot; it
/// never restores by itself. One transaction at a time per process: <see cref="TryBegin"/> waits for the previous one.
/// </summary>
public sealed class ClipboardTransaction : IDisposable
{
    /// <summary>Held from <see cref="TryBegin"/> to <see cref="Dispose"/>. Internal so a restore outside a transaction can take it too.</summary>
    internal static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>How long <see cref="TryBegin"/> waits for the running transaction.</summary>
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(2);

    private readonly ClipboardSnapshot _snapshot;
    private uint? _ownSequence;
    private int _disposed;

    private ClipboardTransaction(ClipboardSnapshot snapshot) => _snapshot = snapshot;

    /// <summary>The clipboard's sequence number when the transaction began.</summary>
    public uint SequenceBefore => _snapshot.SequenceNumber;

    /// <summary>The bytes saved (for logs).</summary>
    public long SavedBytes => _snapshot.TotalBytes;

    /// <summary>
    /// Waits up to 2 s for the running transaction to end, then snapshots the clipboard. False, with
    /// <paramref name="refusal"/> "transactionInProgress", "clipboardBusy" (it could not be read), "tooLarge" (over 64 MiB) or
    /// "formatsSkipped" (a target unreadable), when the user's clipboard could not be brought back: the caller must then
    /// leave the clipboard alone. Blocks: call it off the UI thread.
    /// </summary>
    public static bool TryBegin([NotNullWhen(true)] out ClipboardTransaction? transaction, [NotNullWhen(false)] out string? refusal)
    {
        transaction = null;
        if (!Gate.Wait(GateTimeout))
        {
            refusal = "transactionInProgress";
            return false;
        }
        ClipboardSnapshot? snapshot = null;
        try
        {
            snapshot = ClipboardGuard.Snapshot();
            refusal = snapshot is null ? "clipboardBusy"
                : snapshot.IsTooLarge ? "tooLarge"
                : snapshot.SkippedFormatCount > 0 ? "formatsSkipped"
                : null;
        }
        catch
        {
            Gate.Release();
            throw;
        }
        if (refusal is not null)
        {
            snapshot?.Dispose();
            Gate.Release();
            return false;
        }
        transaction = new ClipboardTransaction(snapshot!);
        return true;
    }

    /// <summary>
    /// Writes <paramref name="text"/> (see <see cref="ClipboardGuard.WriteText(string, bool, ClipboardSnapshot?)"/>) and
    /// records the write as PopGuy's own. False if it failed; the snapshot is then already back.
    /// </summary>
    public bool WriteText(string text, bool excludeFromHistory)
    {
        var ok = ClipboardGuard.WriteText(text, excludeFromHistory, _snapshot, out var sequenceAfter);
        _ownSequence = sequenceAfter;
        return ok;
    }

    /// <summary>
    /// Records the clipboard's current contents as PopGuy's own change (the copy its synthetic copy asked the source app
    /// for), so <see cref="Restore"/> may replace them. Call it once the copy has settled: some apps change the owner twice
    /// in a row. A change by someone else before this call would be taken for PopGuy's.
    /// </summary>
    public void MarkCurrentAsOwn() => _ownSequence = ClipboardGuard.SequenceNumber;

    /// <summary><see cref="MarkCurrentAsOwn"/> for the contents of sequence number <paramref name="sequence"/>, checked earlier.</summary>
    internal void MarkAsOwn(uint sequence) => _ownSequence = sequence;

    /// <summary>
    /// Puts the snapshot back if the clipboard still holds PopGuy's change: <see cref="ClipboardRestoreResult.Unchanged"/>
    /// when nothing changed, <see cref="ClipboardRestoreResult.SkippedClipboardChanged"/> when the clipboard changed
    /// but not (or no longer) by PopGuy.
    /// </summary>
    public ClipboardRestoreResult Restore()
    {
        if (_snapshot.IsExcludedFromMonitoring && _ownSequence is { } secretOwn) return GiveUpSecret(secretOwn);
        if (_ownSequence is { } own) return ClipboardGuard.RestoreIfUnchanged(_snapshot, own);
        return ClipboardGuard.SequenceNumber == _snapshot.SequenceNumber
            ? ClipboardRestoreResult.Unchanged
            : ClipboardRestoreResult.SkippedClipboardChanged;
    }

    // The user's clipboard was a password manager's secret (x-kde-passwordManagerHint = secret). PopGuy never serves such
    // a secret as the owner: restoring it would make PopGuy the owner for as long as it runs, and the password manager's
    // auto-clear (which only fires when it still owns the selection) would never run. So the secret is not put back: PopGuy
    // gives the clipboard up (the paste already happened) and zeroes the snapshot. NotRestorable tells the caller so.
    private ClipboardRestoreResult GiveUpSecret(uint ownSequence)
    {
        var current = ClipboardGuard.SequenceNumber;
        // Nothing of PopGuy's was ever written: the secret is still its owner's.
        if (current == _snapshot.SequenceNumber) return ClipboardRestoreResult.Unchanged;
        // The user copied something newer meanwhile: theirs, never touched.
        if (current != ownSequence) return ClipboardRestoreResult.SkippedClipboardChanged;
        X11Selection.Get()?.Release(SelectionKind.Clipboard);
        _snapshot.Dispose();
        return ClipboardRestoreResult.NotRestorable;
    }

    /// <summary>Zeroes and frees the snapshot and lets the next transaction begin. Does not restore.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _snapshot.Dispose();
        Gate.Release();
    }
}

/// <summary>
/// Recent clipboard snapshots by sequence number, so the Ctrl+C+C chord can restore the user's clipboard from before the
/// app copied the selection. Same retention rules as the Windows cache: the current contents (one entry), none for
/// contents their owner marked secret (every other entry is dropped then, but the one a pending arming needs), a replaced
/// entry evicted 5 s after it was replaced unless an arming needs it (an arming lasts until
/// <see cref="CompleteArming"/> or 5 s), at most 4 entries; evicted snapshots are zeroed. The X11 selection tracker
/// reports each CLIPBOARD owner change; a worker snapshots once the burst is over (150 ms after the last change, at most 1 s
/// after the first), because a copy usually changes the owner more than once (Mutter's bridge, apps that re-own).
/// </summary>
public sealed class ClipboardHistoryCache : IDisposable
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EvictionInterval = TimeSpan.FromSeconds(1);
    private const int MaxEntries = 4;
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MaxDebounce = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WorkerStopTimeout = TimeSpan.FromSeconds(2);

    private readonly Action<string>? _log;
    private readonly Channel<uint> _updates = Channel.CreateUnbounded<uint>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>Oldest first, so the last is the clipboard's current contents (unless replaced). Guarded by itself.</summary>
    private readonly List<Entry> _entries = [];
    private readonly Task _worker;
    private readonly X11Selection? _selection;
    private readonly Timer _evictionTimer;

    /// <summary>The pending arming sequence number, or -1 when none. Guarded by <see cref="_entries"/>.</summary>
    private long _arming = -1;
    private long _armedAt;
    private bool _disposed;

    /// <summary>Starts the listener and the worker, and queues the first snapshot. <paramref name="log"/> gets failures and notable drops.</summary>
    public ClipboardHistoryCache(Action<string>? log = null)
    {
        _log = log;
        _worker = Task.Run(ProcessUpdatesAsync);
        _selection = X11Selection.Get();
        if (_selection is not null) _selection.ClipboardChanged += OnClipboardChanged;
        else _log?.Invoke("clipboard cache: no X server, nothing will be cached");
        _evictionTimer = new Timer(_ => Evict(), null, EvictionInterval, EvictionInterval);
        _updates.Writer.TryWrite(ClipboardGuard.SequenceNumber);
    }

    /// <summary>
    /// Records <paramref name="sequenceNumber"/>, read on the arming Ctrl+C key-down: the entry with it (or the newest
    /// before it) is kept until <see cref="CompleteArming"/> or for 5 s. Any thread; never blocks for long.
    /// </summary>
    public void MarkArming(uint sequenceNumber)
    {
        lock (_entries)
        {
            _arming = sequenceNumber;
            _armedAt = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>Ends the arming <paramref name="sequenceNumber"/> (the chord restored or gave up): its entry may go.</summary>
    public void CompleteArming(uint sequenceNumber)
    {
        lock (_entries)
        {
            if (_arming == sequenceNumber) _arming = -1;
        }
        Evict();
    }

    /// <summary>
    /// Gets the snapshot taken at <paramref name="sequenceNumber"/> (the clipboard before the chord's copy). The cache owns
    /// it: do not dispose it. Restore it with <see cref="ClipboardGuard.RestoreIfUnchanged"/>, and check
    /// <see cref="ClipboardSnapshot.IsComplete"/> first.
    /// </summary>
    public bool TryGetBefore(uint sequenceNumber, [NotNullWhen(true)] out ClipboardSnapshot? snapshot)
    {
        lock (_entries)
        {
            snapshot = _entries.Find(e => e.Key == sequenceNumber)?.Snapshot;
            return snapshot is not null;
        }
    }

    /// <summary>Stops the listener and the worker and disposes every snapshot.</summary>
    public void Dispose()
    {
        lock (_entries)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _evictionTimer.Dispose();
        if (_selection is not null) _selection.ClipboardChanged -= OnClipboardChanged;
        _updates.Writer.TryComplete();
        if (!_worker.Wait(WorkerStopTimeout)) _log?.Invoke("clipboard cache: the snapshot worker did not stop");
        lock (_entries)
        {
            foreach (var entry in _entries) entry.Snapshot.Dispose();
            _entries.Clear();
        }
    }

    // Runs on the tracker's pump thread: only queue the number.
    private void OnClipboardChanged(uint sequenceNumber) => _updates.Writer.TryWrite(sequenceNumber);

    private async Task ProcessUpdatesAsync()
    {
        var reader = _updates.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            // The burst: every update until none came for 150 ms (or 1 s passed); the last one is snapshotted.
            uint sequenceNumber = 0;
            while (reader.TryRead(out var update)) sequenceNumber = update;
            var burst = Stopwatch.StartNew();
            while (burst.Elapsed < MaxDebounce)
            {
                await Task.Delay(Debounce).ConfigureAwait(false);
                var more = false;
                while (reader.TryRead(out var update))
                {
                    sequenceNumber = update;
                    more = true;
                }
                if (!more) break;
            }
            try
            {
                Capture(sequenceNumber);
            }
            catch (Exception e)
            {
                _log?.Invoke($"clipboard cache: snapshot {sequenceNumber} failed, {DiagnosticsFormat.ErrorSummary(e)}");
            }
        }
    }

    private void Capture(uint sequenceNumber)
    {
        lock (_entries)
        {
            if (_disposed || _entries.Exists(e => e.Key == sequenceNumber)) return;
        }
        // Stale: a newer update is queued and will be snapshotted instead.
        if (ClipboardGuard.SequenceNumber != sequenceNumber) return;

        var snapshot = ClipboardGuard.Snapshot(omitExcludedData: true);
        if (snapshot is null)
        {
            _log?.Invoke($"clipboard cache: snapshot {sequenceNumber} skipped, the clipboard is busy");
            Replaced(dropAll: false);
            return;
        }
        if (snapshot.SequenceNumber != sequenceNumber || ClipboardGuard.SequenceNumber != sequenceNumber)
        {
            snapshot.Dispose();
            _log?.Invoke($"clipboard cache: snapshot {sequenceNumber} dropped as torn");
            Replaced(dropAll: false);
            return;
        }
        if (snapshot.IsExcludedFromMonitoring)
        {
            snapshot.Dispose();
            _log?.Invoke($"clipboard cache: snapshot {sequenceNumber} skipped, its owner excluded it from clipboard monitors");
            Replaced(dropAll: true);
            return;
        }
        if (snapshot.IsTooLarge)
            _log?.Invoke($"clipboard cache: snapshot {sequenceNumber} is too large ({snapshot.TotalBytes}+ bytes), never restored");
        else if (snapshot.SkippedFormatCount > 0)
            _log?.Invoke($"clipboard cache: snapshot {sequenceNumber} left out {snapshot.SkippedFormatCount} target(s), never restored");
        Add(sequenceNumber, snapshot);
    }

    /// <summary>The clipboard changed but no entry was added: the newest entry is no longer current. With <paramref name="dropAll"/>, every entry goes now but the one a pending arming needs.</summary>
    private void Replaced(bool dropAll)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_entries)
        {
            if (_entries.Count > 0) _entries[^1].ReplacedAt ??= now;
            EvictLocked(now, dropAll);
        }
    }

    private void Add(uint sequenceNumber, ClipboardSnapshot snapshot)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_entries)
        {
            if (_disposed)
            {
                snapshot.Dispose();
                return;
            }
            if (_entries.Count > 0) _entries[^1].ReplacedAt ??= now;
            _entries.Add(new Entry(sequenceNumber, snapshot));
            EvictLocked(now, dropAll: false);
        }
    }

    private void Evict()
    {
        lock (_entries)
        {
            if (!_disposed) EvictLocked(Stopwatch.GetTimestamp(), dropAll: false);
        }
    }

    private void EvictLocked(long now, bool dropAll)
    {
        if (_arming >= 0 && Stopwatch.GetElapsedTime(_armedAt, now) > MaxAge) _arming = -1;
        var keep = _arming < 0 ? null : _entries.FindLast(e => e.Key <= _arming);
        _entries.RemoveAll(e =>
        {
            if (e == keep) return false;
            var expired = dropAll || e.ReplacedAt is { } replacedAt && Stopwatch.GetElapsedTime(replacedAt, now) > MaxAge;
            if (!expired) return false;
            e.Snapshot.Dispose();
            return true;
        });
        // Over the cap: the oldest go first (never the kept one or the current contents).
        for (var i = 0; _entries.Count > MaxEntries && i < _entries.Count - 1;)
        {
            if (_entries[i] == keep)
            {
                i++;
                continue;
            }
            _entries[i].Snapshot.Dispose();
            _entries.RemoveAt(i);
        }
    }

    private sealed class Entry(uint key, ClipboardSnapshot snapshot)
    {
        internal uint Key { get; } = key;
        internal ClipboardSnapshot Snapshot { get; } = snapshot;

        /// <summary>When the clipboard's contents stopped being this entry's (Stopwatch timestamp).</summary>
        internal long? ReplacedAt { get; set; }
    }
}
