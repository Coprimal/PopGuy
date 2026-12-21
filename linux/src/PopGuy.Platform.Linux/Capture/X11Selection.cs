using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using PopGuy.Linux.Core.Capture;
using PopGuy.Platform.Interop;

namespace PopGuy.Platform.Capture;

/// <summary>The X selections PopGuy reads and owns.</summary>
internal enum SelectionKind
{
    Primary = 0,
    Clipboard = 1,
}

/// <summary>How a selection read ended.</summary>
internal enum SelectionReadStatus
{
    /// <summary>The data is in <see cref="SelectionReadResult.Data"/>.</summary>
    Ok,

    /// <summary>The owner (or nobody) refused the target: the data does not exist.</summary>
    Refused,

    /// <summary>The owner did not answer in time.</summary>
    Timeout,

    /// <summary>The data exceeds the cap; none of it is returned.</summary>
    TooLarge,

    /// <summary>Anything else: a property that could not be read, a format other than 8-bit, no connection.</summary>
    Failed,
}

/// <summary>A selection read: the bytes of an 8-bit target (the items of a 32-bit one, as they are in memory) and their type.</summary>
internal sealed record SelectionReadResult(SelectionReadStatus Status, byte[]? Data = null, string? Type = null, int Format = 8);

/// <summary>The targets an owner offers, already filtered with <see cref="SelectionTargets.Filter"/>.</summary>
/// <param name="Invalid">How many offered targets were dropped for an invalid name or the count cap (meta targets do not count).</param>
internal sealed record SelectionTargetList(SelectionReadStatus Status, IReadOnlyList<string> Names, int Invalid);

/// <summary>One target PopGuy serves while it owns a selection.</summary>
/// <param name="Target">The target name requested.</param>
/// <param name="Type">The property type the data is delivered as (for example UTF8_STRING for the target text/plain).</param>
/// <param name="Data">The 8-bit data.</param>
internal sealed record OwnedTarget(string Target, string Type, byte[] Data);

/// <summary>How <see cref="X11Selection.Own"/> ended.</summary>
internal enum OwnResult
{
    Ok,

    /// <summary>The server did not make PopGuy the owner, or the input was refused (bad name, over the size cap).</summary>
    Failed,

    /// <summary>The clipboard changed since the sequence the caller required: nothing was changed.</summary>
    SequenceChanged,
}

/// <summary>
/// Reads and owns the X selections (PRIMARY, CLIPBOARD) and counts their owner changes. Works in X11 sessions and, through
/// XWayland (bridged by Mutter on GNOME), in Wayland ones. Everything that arrives is untrusted: sizes, INCR chunk
/// totals and the number of targets are capped, target names are validated, clipboard content is never logged, the
/// private window's property is cleared after each read and every property buffer is freed.
/// <para>
/// Two private connections, never the shared locked display of <see cref="X11.Run{T}"/> and never Uno's: the
/// <i>serve</i> connection (a pump thread) owns the selections, answers SelectionRequests (INCR out for large data) and
/// receives the XFixes owner-change events; the <i>reader</i> connection is used synchronously by callers under a lock
/// (ConvertSelection into a hidden window's property, INCR in). Keeping them apart lets PopGuy read a selection it owns
/// itself without waiting on its own pump.
/// </para>
/// </summary>
internal sealed unsafe class X11Selection
{
    /// <summary>Largest target list read and the most targets kept from it.</summary>
    public const int MaxTargets = 64;

    /// <summary>Data above this is served in INCR chunks.</summary>
    private const int IncrThreshold = 128 * 1024;

    private const int ServeChunkBytes = 64 * 1024;
    private const int MaxTransfers = 16;
    private const int DefaultStepMs = 2000;
    private const int DefaultTotalMs = 10_000;

    /// <summary>A transfer with no progress for this long is dropped (a leaked INCR must not block every later restore).</summary>
    private static readonly long StaleTransferTicks = Stopwatch.Frequency * 5;

    private const int IdleWaitMs = 1000;
    private const int OwnEventWaitMs = 250;

    // Event types and offsets (XEvent is 24 longs; every offset below is the 64-bit layout).
    private const int PropertyNotify = 28, SelectionClear = 29, SelectionRequest = 30, SelectionNotify = 31;
    private const int PropertyNewValue = 0, PropertyDelete = 1;

    private static readonly Lock InitGate = new();
    private static X11Selection? _instance;
    private static long _failedAt;

    // Reader connection (guarded by _readLock).
    private readonly Lock _readLock = new();
    private readonly nint _rd, _rw, _propA;
    private readonly Dictionary<string, nint> _readAtoms = [];

    // Serve connection (guarded by _lock; the pump takes it only while handling events).
    private readonly Lock _lock = new();
    private readonly nint _sd, _sw;
    private readonly Dictionary<string, nint> _serveAtoms = [];
    private readonly Dictionary<nint, Dictionary<nint, (nint Type, byte[] Data)>> _owned = [];
    private readonly List<Transfer> _transfers = [];
    private readonly int _fixesEventBase;
    private readonly nint _aClipboard, _aTargets, _aIncr, _aAtom;

    private readonly long[] _sequence = new long[2];
    private readonly long[] _ownChanges = new long[2];
    private long _servedData;

    private X11Selection(nint rd, nint rw, nint sd, nint sw, int fixesEventBase)
    {
        _rd = rd;
        _rw = rw;
        _sd = sd;
        _sw = sw;
        _fixesEventBase = fixesEventBase;
        _propA = InternRead("POPGUY_SELECTION");
        _aClipboard = InternRead("CLIPBOARD");
        _aTargets = InternRead("TARGETS");
        _aIncr = InternRead("INCR");
        _aAtom = X11.XaAtom;
    }

    /// <summary>The clipboard's owner changed (by anyone, PopGuy included); the argument is the new clipboard sequence. Raised on the pump thread, so a handler must not block.</summary>
    public event Action<uint>? ClipboardChanged;

    /// <summary>The process-wide instance; null when no X server can be reached (retried at most every 10 s).</summary>
    public static X11Selection? Get()
    {
        lock (InitGate)
        {
            if (_instance is not null) return _instance;
            if (_failedAt != 0 && Stopwatch.GetElapsedTime(_failedAt).TotalSeconds < 10) return null;
            try
            {
                _instance = Create();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                _instance = null;
            }
            if (_instance is null) _failedAt = Stopwatch.GetTimestamp();
            return _instance;
        }
    }

    /// <summary>The owner-change counter of <paramref name="kind"/>: moves on every owner change (any client), never goes back.</summary>
    public uint Sequence(SelectionKind kind) => unchecked((uint)Interlocked.Read(ref _sequence[(int)kind]));

    /// <summary>How many of the counter's changes were made by PopGuy's own window.</summary>
    public uint OwnChanges(SelectionKind kind) => unchecked((uint)Interlocked.Read(ref _ownChanges[(int)kind]));

    /// <summary>Requests PopGuy is serving right now (INCR transfers under way).</summary>
    public int InFlight
    {
        get
        {
            lock (_lock) return _transfers.Count;
        }
    }

    /// <summary>Data requests answered completely so far (a paste target's read of UTF8_STRING etc.), for "wait until served".</summary>
    public long ServedData => Interlocked.Read(ref _servedData);

    /// <summary>True while PopGuy's own window owns <paramref name="kind"/> as far as PopGuy knows.</summary>
    public bool Owns(SelectionKind kind)
    {
        lock (_lock) return _owned.ContainsKey(SelAtom(kind));
    }

    // ---- Setup ----

    private static X11Selection? Create()
    {
        if (!X11.IsAvailable) return null;
        // A swallowing handler, process-wide: a requestor that disappears mid-transfer gives an asynchronous BadWindow,
        // which Xlib's default handler turns into exit(). The same handler X11.TryRun uses (installed once, never swapped back).
        X11.EnsureErrorHandler();
        var rd = X11.XOpenDisplay(0);
        if (rd == 0) return null;
        var sd = X11.XOpenDisplay(0);
        if (sd == 0)
        {
            X11.XCloseDisplay(rd);
            return null;
        }
        var rw = X11.XCreateSimpleWindow(rd, X11.XDefaultRootWindow(rd), -10, -10, 1, 1, 0, 0, 0);
        var sw = X11.XCreateSimpleWindow(sd, X11.XDefaultRootWindow(sd), -10, -10, 1, 1, 0, 0, 0);
        if (rw == 0 || sw == 0)
        {
            X11.XCloseDisplay(rd);
            X11.XCloseDisplay(sd);
            return null;
        }
        X11.XSelectInput(rd, rw, X11.PropertyChangeMask);
        X11.XSelectInput(sd, sw, X11.PropertyChangeMask);
        X11.XStoreName(rd, rw, "PopGuy selection reader");
        X11.XStoreName(sd, sw, "PopGuy selection owner");

        var fixesBase = -1;
        if (X11.FixesAvailable && X11.XQueryExtension(sd, "XFIXES", out _, out var firstEvent, out _) != 0)
        {
            // Selection notifications exist from XFixes 2; the version call is in/out, so pass what we support.
            int major = 5, minor = 0;
            if (XFixesQueryVersionInOut(sd, ref major, ref minor) != 0 && major >= 2)
            {
                var root = X11.XDefaultRootWindow(sd);
                var clipboard = X11.XInternAtom(sd, "CLIPBOARD", 0);
                var mask = X11.XFixesSetSelectionOwnerNotifyMask | X11.XFixesSelectionWindowDestroyNotifyMask | X11.XFixesSelectionClientCloseNotifyMask;
                X11.XFixesSelectSelectionInput(sd, root, X11.XaPrimary, mask);
                X11.XFixesSelectSelectionInput(sd, root, clipboard, mask);
                fixesBase = firstEvent;
            }
        }
        X11.XSync(sd, 0);
        X11.XSync(rd, 0);
        var instance = new X11Selection(rd, rw, sd, sw, fixesBase);
        new Thread(instance.Pump) { IsBackground = true, Name = "popguy-x11-selection" }.Start();
        return instance;
    }

    // XFixesQueryVersion(display, int* major, int* minor) passes the client's version in and returns the server's.
    // X11.cs declares both as out; here they are ref so the requested version is really sent. Returns a Status (0 = failed).
    [DllImport(X11.LibXfixes, EntryPoint = "XFixesQueryVersion", ExactSpelling = true)]
    private static extern int XFixesQueryVersionInOut(nint display, ref int major, ref int minor);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc.so.6", EntryPoint = "poll", ExactSpelling = true)]
    private static extern int Poll(PollFd* fds, ulong count, int timeoutMs);

    private const short PollIn = 1, PollErrMask = 0x8 | 0x10 | 0x20;

    private nint SelAtom(SelectionKind kind) => kind == SelectionKind.Primary ? X11.XaPrimary : _aClipboard;

    // ---- Atoms ----

    private nint InternRead(string name)
    {
        lock (_readLock)
        {
            if (_readAtoms.TryGetValue(name, out var atom)) return atom;
            atom = X11.XInternAtom(_rd, name, 0);
            if (atom != 0) _readAtoms[name] = atom;
            return atom;
        }
    }

    // Caller holds _lock.
    private nint InternServe(string name)
    {
        if (_serveAtoms.TryGetValue(name, out var atom)) return atom;
        atom = X11.XInternAtom(_sd, name, 0);
        if (atom != 0) _serveAtoms[name] = atom;
        return atom;
    }

    // Caller holds _readLock. Null when the atom has no valid name.
    private string? ReadAtomName(nint atom)
    {
        var p = X11.XGetAtomName(_rd, atom);
        if (p == 0) return null;
        try
        {
            return Marshal.PtrToStringUTF8(p);
        }
        finally
        {
            X11.XFree(p);
        }
    }

    // ---- Reading (reader connection) ----

    /// <summary>True when some client owns <paramref name="kind"/>.</summary>
    public bool HasOwner(SelectionKind kind)
    {
        lock (_readLock) return X11.XGetSelectionOwner(_rd, SelAtom(kind)) != 0;
    }

    /// <summary>
    /// The content targets <paramref name="kind"/>'s owner offers. <see cref="SelectionReadStatus.Refused"/> when nobody owns
    /// it or the owner does not answer TARGETS.
    /// </summary>
    public SelectionTargetList ReadTargets(SelectionKind kind, int stepMs = DefaultStepMs, int totalMs = DefaultTotalMs)
    {
        lock (_readLock)
        {
            var read = ReadCore(SelAtom(kind), _aTargets, 64 * 1024, stepMs, totalMs);
            if (read.Status != SelectionReadStatus.Ok || read.Format != 32 || read.Data is null)
                return new SelectionTargetList(read.Status == SelectionReadStatus.Ok ? SelectionReadStatus.Failed : read.Status, [], 0);
            var atoms = MemoryMarshal.Cast<byte, nint>(read.Data.AsSpan(0, read.Data.Length / sizeof(nint) * sizeof(nint)));
            var names = new List<string>();
            var dropped = 0;
            foreach (var atom in atoms)
            {
                if (atom == 0) continue;
                if (names.Count >= MaxTargets)
                {
                    dropped++;
                    continue;
                }
                var name = ReadAtomName(atom);
                if (name is null || !SelectionTargets.IsValidName(name)) dropped++;
                else names.Add(name);
            }
            var kept = SelectionTargets.Filter(names);
            return new SelectionTargetList(SelectionReadStatus.Ok, kept, dropped);
        }
    }

    /// <summary>
    /// Reads <paramref name="target"/> of <paramref name="kind"/> (8-bit data, INCR supported): at most
    /// <paramref name="maxBytes"/> (never more than <see cref="SelectionTargets.MaxTargetBytes"/>; over it,
    /// <see cref="SelectionReadStatus.TooLarge"/> and no data), waiting at most <paramref name="stepMs"/> for each step
    /// (first answer, each INCR chunk) and <paramref name="totalMs"/> overall.
    /// </summary>
    public SelectionReadResult Read(SelectionKind kind, string target, long maxBytes, int stepMs = DefaultStepMs, int totalMs = DefaultTotalMs)
    {
        if (!SelectionTargets.IsValidName(target)) return new SelectionReadResult(SelectionReadStatus.Failed);
        lock (_readLock)
        {
            var atom = InternRead(target);
            return atom == 0 ? new SelectionReadResult(SelectionReadStatus.Failed) : ReadCore(SelAtom(kind), atom, maxBytes, stepMs, totalMs);
        }
    }

    // Caller holds _readLock.
    private SelectionReadResult ReadCore(nint selection, nint target, long maxBytes, int stepMs, int totalMs)
    {
        maxBytes = Math.Clamp(maxBytes, 0, Math.Max(SelectionTargets.MaxTargetBytes, 64 * 1024));
        var watch = Stopwatch.StartNew();
        var ev = stackalloc byte[192];
        int Step() => (int)Math.Min(stepMs, totalMs - watch.ElapsedMilliseconds);

        // Events of an earlier, timed-out read must not be taken for this one's.
        while (X11.XPending(_rd) > 0) X11.XNextEvent(_rd, ev);
        X11.XDeleteProperty(_rd, _rw, _propA);
        X11.XConvertSelection(_rd, selection, target, _propA, _rw, 0);
        X11.XFlush(_rd);
        try
        {
            nint property;
            while (true)
            {
                if (!NextEvent(_rd, ev, Step())) return new SelectionReadResult(SelectionReadStatus.Timeout);
                if (*(int*)ev == SelectionNotify && *(nint*)(ev + 32) == _rw && *(nint*)(ev + 40) == selection && *(nint*)(ev + 48) == target)
                {
                    property = *(nint*)(ev + 56);
                    break;
                }
            }
            if (property == 0) return new SelectionReadResult(SelectionReadStatus.Refused);

            var first = GetProperty(_rd, _rw, _propA, maxBytes);
            if (first.Status != SelectionReadStatus.Ok) return new SelectionReadResult(first.Status);
            if (first.Type != _aIncr) return new SelectionReadResult(SelectionReadStatus.Ok, first.Data, ReadAtomName(first.Type), first.Format);

            // INCR: the property was deleted by the read above, which tells the owner to send the first chunk.
            var accumulator = new IncrAccumulator(maxBytes);
            nint chunkType = 0;
            var chunkFormat = 8;
            while (true)
            {
                while (true)
                {
                    if (!NextEvent(_rd, ev, Step())) return new SelectionReadResult(SelectionReadStatus.Timeout);
                    if (*(int*)ev == PropertyNotify && *(nint*)(ev + 32) == _rw && *(nint*)(ev + 40) == _propA && *(int*)(ev + 56) == PropertyNewValue) break;
                }
                var remaining = maxBytes - accumulator.Length;
                var chunk = GetProperty(_rd, _rw, _propA, remaining);
                if (chunk.Status != SelectionReadStatus.Ok) return new SelectionReadResult(chunk.Status);
                if (chunk.Format != 8) return new SelectionReadResult(SelectionReadStatus.Failed);
                if (chunk.Data!.Length > 0 && chunkType == 0)
                {
                    chunkType = chunk.Type;
                    chunkFormat = chunk.Format;
                }
                var status = accumulator.Append(chunk.Data);
                if (status == IncrStatus.TooLarge) return new SelectionReadResult(SelectionReadStatus.TooLarge);
                if (status == IncrStatus.Complete) break;
            }
            return new SelectionReadResult(SelectionReadStatus.Ok, accumulator.ToArray(), chunkType == 0 ? null : ReadAtomName(chunkType), chunkFormat);
        }
        finally
        {
            // Never leave the other client's data in a property of our window.
            X11.XDeleteProperty(_rd, _rw, _propA);
            X11.XFlush(_rd);
        }
    }

    private readonly record struct PropertyRead(SelectionReadStatus Status, nint Type, int Format, byte[]? Data);

    // Reads and deletes the whole property (at most maxBytes); frees the Xlib buffer on every path.
    private static PropertyRead GetProperty(nint display, nint window, nint property, long maxBytes)
    {
        // The length is in 32-bit units. Delete = true: a fully read property goes (the INCR handshake); a partly
        // read one stays and is removed by the caller.
        var units = (nint)Math.Min(maxBytes / 4 + 2, int.MaxValue / 4);
        // XGetWindowProperty returns Success (0) when it worked.
        var rc = X11.XGetWindowProperty(display, window, property, 0, units, 1, 0, out var type, out var format, out var count, out var after, out var data);
        try
        {
            if (rc != 0 || data == null || type == 0) return new PropertyRead(SelectionReadStatus.Failed, 0, 0, null);
            var itemBytes = format switch { 8 => 1, 16 => sizeof(short), 32 => sizeof(nint), _ => 0 };
            if (itemBytes == 0) return new PropertyRead(SelectionReadStatus.Failed, type, format, null);
            var length = checked((long)count * itemBytes);
            if (after > 0 || length > maxBytes) return new PropertyRead(SelectionReadStatus.TooLarge, type, format, null);
            return new PropertyRead(SelectionReadStatus.Ok, type, format, new ReadOnlySpan<byte>(data, (int)length).ToArray());
        }
        finally
        {
            if (data != null) X11.XFree((nint)data);
        }
    }

    // Waits up to timeoutMs for the next event of the connection; false when none came.
    private static bool NextEvent(nint display, byte* ev, int timeoutMs)
    {
        if (timeoutMs <= 0) return false;
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (X11.XPending(display) > 0)
            {
                X11.XNextEvent(display, ev);
                return true;
            }
            X11.XFlush(display);
            var left = timeoutMs - (int)watch.ElapsedMilliseconds;
            if (left <= 0) return false;
            var fd = new PollFd { Fd = X11.XConnectionNumber(display), Events = PollIn };
            // Short slices: a round trip may have queued events in Xlib without waking poll.
            Poll(&fd, 1, Math.Min(left, 10));
        }
    }

    // ---- Owning (serve connection) ----

    /// <summary>
    /// Becomes owner of the clipboard (and, with <paramref name="alsoPrimary"/>, PRIMARY: the xterm Shift+Insert case) and
    /// serves <paramref name="targets"/> (copied). First waits up to 1 s for running transfers to finish, then drops
    /// the stale ones. With <paramref name="requireClipboardSequence"/>, nothing changes unless the clipboard's owner-change
    /// counter still equals it (checked after a round trip with the pending events applied).
    /// <paramref name="clipboardSequence"/> is the counter after the change, which includes PopGuy's own owner event
    /// (waited for up to 250 ms; if XFixes never reports it, the counter is bumped by hand so a write always moves it).
    /// </summary>
    public OwnResult Own(IReadOnlyList<OwnedTarget> targets, bool alsoPrimary, uint? requireClipboardSequence, out uint clipboardSequence)
    {
        clipboardSequence = Sequence(SelectionKind.Clipboard);
        long total = 0;
        foreach (var t in targets)
        {
            total += t.Data.Length;
            if (!SelectionTargets.IsValidName(t.Target) || !SelectionTargets.IsValidName(t.Type)
                || t.Data.Length > SelectionTargets.MaxTargetBytes || total > SelectionTargets.MaxTotalBytes)
                return OwnResult.Failed;
        }
        WaitIdle(IdleWaitMs);

        var kinds = alsoPrimary ? new[] { SelectionKind.Clipboard, SelectionKind.Primary } : [SelectionKind.Clipboard];
        var ownBefore = new uint[2];
        var changes = new List<uint>();
        OwnResult result;
        lock (_lock)
        {
            result = OwnLocked(targets, kinds, requireClipboardSequence, ownBefore, changes);
        }
        Raise(changes);
        if (result != OwnResult.Ok) return result;
        foreach (var kind in kinds) WaitOwnEvent(kind, ownBefore[(int)kind]);
        clipboardSequence = Sequence(SelectionKind.Clipboard);
        return OwnResult.Ok;
    }

    // Caller holds _lock.
    private OwnResult OwnLocked(IReadOnlyList<OwnedTarget> targets, SelectionKind[] kinds, uint? requireClipboardSequence, uint[] ownBefore, List<uint> changes)
    {
        _transfers.Clear();
        if (requireClipboardSequence is { } required)
        {
            X11.XSync(_sd, 0);
            DrainLocked(changes);
            if (Sequence(SelectionKind.Clipboard) != required) return OwnResult.SequenceChanged;
        }
        var table = new Dictionary<nint, (nint Type, byte[] Data)>();
        foreach (var t in targets)
        {
            var name = InternServe(t.Target);
            var type = InternServe(t.Type);
            if (name == 0 || type == 0) return OwnResult.Failed;
            table[name] = (type, t.Data.ToArray());
        }
        foreach (var kind in kinds)
        {
            var sel = SelAtom(kind);
            ownBefore[(int)kind] = OwnChanges(kind);
            _owned[sel] = table;
            // CurrentTime (0): the same choice as the spike; the server stamps it.
            X11.XSetSelectionOwner(_sd, sel, _sw, 0);
        }
        X11.XFlush(_sd);
        foreach (var kind in kinds)
        {
            // XSetSelectionOwner has no useful return; the round trip below is the check.
            if (X11.XGetSelectionOwner(_sd, SelAtom(kind)) == _sw) continue;
            foreach (var k in kinds) _owned.Remove(SelAtom(k));
            return OwnResult.Failed;
        }
        return OwnResult.Ok;
    }

    /// <summary>Gives up <paramref name="kind"/> if PopGuy owns it (the data is dropped, the selection becomes ownerless).</summary>
    public void Release(SelectionKind kind)
    {
        bool released;
        uint before;
        lock (_lock)
        {
            var sel = SelAtom(kind);
            before = Sequence(kind);
            released = _owned.Remove(sel) && X11.XGetSelectionOwner(_sd, sel) == _sw;
            if (released)
            {
                X11.XSetSelectionOwner(_sd, sel, 0, 0);
                X11.XFlush(_sd);
            }
        }
        // The change to "no owner" is not PopGuy's window: wait for the counter to move instead.
        if (released) WaitSequenceMove(kind, before);
    }

    /// <summary>Waits until no transfer is in flight, up to <paramref name="timeoutMs"/>; true when idle.</summary>
    public bool WaitIdle(int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (InFlight == 0) return true;
            if (watch.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep(2);
        }
    }

    /// <summary>Waits until <see cref="ServedData"/> is above <paramref name="before"/>, up to <paramref name="timeoutMs"/>.</summary>
    public bool WaitServed(long before, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (ServedData <= before)
        {
            if (watch.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep(2);
        }
        return true;
    }

    private void WaitOwnEvent(SelectionKind kind, uint ownBefore)
    {
        var watch = Stopwatch.StartNew();
        while (OwnChanges(kind) == ownBefore)
        {
            if (watch.ElapsedMilliseconds >= OwnEventWaitMs)
            {
                // The server sent no owner event (a re-own by the same window, or no XFixes): the write still counts.
                Interlocked.Increment(ref _ownChanges[(int)kind]);
                Interlocked.Increment(ref _sequence[(int)kind]);
                if (kind == SelectionKind.Clipboard) NotifyClipboardChanged(Sequence(kind));
                return;
            }
            Thread.Sleep(1);
        }
    }

    private void WaitSequenceMove(SelectionKind kind, uint before)
    {
        var watch = Stopwatch.StartNew();
        while (Sequence(kind) == before && watch.ElapsedMilliseconds < OwnEventWaitMs) Thread.Sleep(1);
    }

    // ---- The pump ----

    private void Pump()
    {
        var pollFd = new PollFd { Fd = X11.XConnectionNumber(_sd), Events = PollIn };
        while (true)
        {
            bool pending;
            var changes = new List<uint>();
            lock (_lock)
            {
                DrainLocked(changes);
                PurgeStaleLocked();
                X11.XFlush(_sd);
                pending = X11.XPending(_sd) > 0;
            }
            Raise(changes);
            if (pending) continue;
            pollFd.Revents = 0;
            Poll(&pollFd, 1, 100);
            // The connection is gone (the server quit): Xlib would end the process on the next call.
            if ((pollFd.Revents & PollErrMask) != 0) return;
        }
    }

    // Applies every pending event. Clipboard owner changes are collected in changes: raise them after releasing the lock.
    private void DrainLocked(List<uint> changes)
    {
        var ev = stackalloc byte[192];
        while (X11.XPending(_sd) > 0)
        {
            X11.XNextEvent(_sd, ev);
            var type = *(int*)ev;
            // send_event (offset 16): set on events another client sent with XSendEvent. SelectionClear and the XFixes
            // notifications are only ever genuine from the server, so a synthetic one is a spoof and is ignored.
            var synthetic = *(int*)(ev + 16) != 0;
            try
            {
                if (type == SelectionRequest) OnRequest(ev);
                else if (type == PropertyNotify) OnProperty(ev);
                else if (type == SelectionClear)
                {
                    if (!synthetic) OnClear(ev);
                }
                else if (!synthetic && _fixesEventBase >= 0 && type == _fixesEventBase && OnOwnerChange(ev) is { } sequence)
                    changes.Add(sequence);
            }
            catch (Exception e)
            {
                // Never let a managed exception end the pump thread (and the process): the type only, never data.
                System.Diagnostics.Debug.WriteLine($"X11Selection: event {type} failed, {e.GetType().Name}");
            }
        }
    }

    private void Raise(List<uint> changes)
    {
        foreach (var sequence in changes) NotifyClipboardChanged(sequence);
    }

    // Each subscriber on its own: one that throws must not stop the others, nor reach the pump thread.
    private void NotifyClipboardChanged(uint sequence)
    {
        var handlers = ClipboardChanged;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<uint>)handler)(sequence);
            }
            catch (Exception e)
            {
                System.Diagnostics.Debug.WriteLine($"X11Selection: ClipboardChanged handler failed, {e.GetType().Name}");
            }
        }
    }

    // XFixesSelectionNotifyEvent: window@32, subtype@40 (int), owner@48, selection@56. Returns the new clipboard sequence when the clipboard changed.
    private uint? OnOwnerChange(byte* ev)
    {
        var owner = *(nint*)(ev + 48);
        var selection = *(nint*)(ev + 56);
        SelectionKind kind;
        if (selection == X11.XaPrimary) kind = SelectionKind.Primary;
        else if (selection == _aClipboard) kind = SelectionKind.Clipboard;
        else return null;
        // Subtypes: owner set (0), owner window destroyed (1), owner client closed (2): all three change the owner.
        if (owner == _sw) Interlocked.Increment(ref _ownChanges[(int)kind]);
        var sequence = unchecked((uint)Interlocked.Increment(ref _sequence[(int)kind]));
        return kind == SelectionKind.Clipboard ? sequence : null;
    }

    private void OnClear(byte* ev)
    {
        // SelectionClear: window@32, selection@40. Another client took the selection: stop serving it.
        if (*(nint*)(ev + 32) != _sw) return;
        _owned.Remove(*(nint*)(ev + 40));
    }

    // SelectionRequest: owner@32, requestor@40, selection@48, target@56, property@64, time@72.
    private void OnRequest(byte* ev)
    {
        var requestor = *(nint*)(ev + 40);
        var selection = *(nint*)(ev + 48);
        var target = *(nint*)(ev + 56);
        var property = *(nint*)(ev + 64);
        var time = *(nint*)(ev + 72);
        nint reply = 0;
        // Refused: unknown selection or target, no requestor, MULTIPLE and every other target PopGuy does not hold.
        if (requestor != 0 && target != 0 && _owned.TryGetValue(selection, out var table))
        {
            // ICCCM: an obsolete client sends no property; use the target atom.
            if (property == 0) property = target;
            if (target == _aTargets)
            {
                Span<nint> atoms = stackalloc nint[table.Count + 1];
                atoms[0] = _aTargets;
                var i = 1;
                foreach (var key in table.Keys) atoms[i++] = key;
                X11.SetLongs(_sd, requestor, property, _aAtom, atoms);
                reply = property;
            }
            else if (table.TryGetValue(target, out var item))
            {
                reply = item.Data.Length > IncrThreshold ? StartIncr(requestor, property, item) : SetData(requestor, property, item);
            }
        }
        SendNotify(requestor, selection, target, reply, time);
        X11.XFlush(_sd);
    }

    private nint SetData(nint requestor, nint property, (nint Type, byte[] Data) item)
    {
        fixed (byte* p = item.Data)
            X11.XChangeProperty(_sd, requestor, property, item.Type, 8, X11.PropModeReplace, p, item.Data.Length);
        Interlocked.Increment(ref _servedData);
        return property;
    }

    private nint StartIncr(nint requestor, nint property, (nint Type, byte[] Data) item)
    {
        if (_transfers.Count >= MaxTransfers) return 0;
        // The requestor deletes the property to ask for each chunk: that is a PropertyNotify we must receive.
        X11.XSelectInput(_sd, requestor, X11.PropertyChangeMask);
        var length = (nint)item.Data.Length;
        X11.XChangeProperty(_sd, requestor, property, _aIncr, 32, X11.PropModeReplace, (byte*)&length, 1);
        _transfers.Add(new Transfer(requestor, property, item.Type, item.Data, Stopwatch.GetTimestamp()));
        return property;
    }

    // PropertyNotify: window@32, atom@40, time@48, state@56.
    private void OnProperty(byte* ev)
    {
        if (*(int*)(ev + 56) != PropertyDelete) return;
        var window = *(nint*)(ev + 32);
        var atom = *(nint*)(ev + 40);
        var transfer = _transfers.Find(t => t.Requestor == window && t.Property == atom);
        if (transfer is null) return;
        var n = Math.Min(ServeChunkBytes, transfer.Data.Length - transfer.Offset);
        fixed (byte* p = transfer.Data)
            X11.XChangeProperty(_sd, window, atom, transfer.Type, 8, X11.PropModeReplace, p + transfer.Offset, n);
        transfer.Offset += n;
        transfer.LastProgress = Stopwatch.GetTimestamp();
        if (n == 0)
        {
            // The zero-length chunk ends the transfer.
            _transfers.Remove(transfer);
            Interlocked.Increment(ref _servedData);
            DeselectIfUnused(window);
        }
        X11.XFlush(_sd);
    }

    private void PurgeStaleLocked()
    {
        if (_transfers.Count == 0) return;
        var now = Stopwatch.GetTimestamp();
        for (var i = _transfers.Count - 1; i >= 0; i--)
        {
            if (now - _transfers[i].LastProgress <= StaleTransferTicks) continue;
            var window = _transfers[i].Requestor;
            _transfers.RemoveAt(i);
            DeselectIfUnused(window);
        }
    }

    private void DeselectIfUnused(nint window)
    {
        if (!_transfers.Exists(t => t.Requestor == window)) X11.XSelectInput(_sd, window, 0);
    }

    // SelectionNotify to the requestor: requestor@32, selection@40, target@48, property@56 (0 = refused), time@64.
    private void SendNotify(nint requestor, nint selection, nint target, nint property, nint time)
    {
        if (requestor == 0) return;
        var ev = stackalloc byte[192];
        new Span<byte>(ev, 192).Clear();
        *(int*)ev = SelectionNotify;
        *(nint*)(ev + 32) = requestor;
        *(nint*)(ev + 40) = selection;
        *(nint*)(ev + 48) = target;
        *(nint*)(ev + 56) = property;
        *(nint*)(ev + 64) = time;
        // XSendEvent returns a Status: nonzero on success. A requestor that is gone is not an error worth more than a drop.
        X11.XSendEvent(_sd, requestor, 0, 0, ev);
    }

    private sealed class Transfer(nint requestor, nint property, nint type, byte[] data, long now)
    {
        public nint Requestor { get; } = requestor;
        public nint Property { get; } = property;
        public nint Type { get; } = type;
        public byte[] Data { get; } = data;
        public int Offset { get; set; }
        public long LastProgress { get; set; } = now;
    }
}
