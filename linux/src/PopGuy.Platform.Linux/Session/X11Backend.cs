using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using PopGuy.Linux.Core.Capture;
using PopGuy.Linux.Core.Input;
using PopGuy.Linux.Core.Windowing;
using PopGuy.Platform.Interop;
using PopGuy.Platform.Capture;
using PopGuy.Platform.Input;
using PopGuy.Platform.Ocr;
using PopGuy.Platform.SystemServices;
using PopGuy.Platform.Windowing;
using Windows.Graphics.Imaging;

namespace PopGuy.Platform.Session;

/// <summary>What /proc and WM_CLASS say about a window's process (any field may be null/0 when unreadable).</summary>
/// <param name="Pid">The pid of the window's X client as the server reports it (XRes); 0 when unknown (then Comm and ExePath are null).</param>
/// <param name="Comm">/proc/pid/comm.</param>
/// <param name="ExePath">/proc/pid/exe target.</param>
/// <param name="WmClass">The class part of WM_CLASS.</param>
/// <param name="HasPtyChild">A descendant (3 generations) of the (verified) process has a pseudo terminal as stdin: the window is a terminal, whatever its name. Always false for a code editor that hosts terminals.</param>
internal sealed record WindowProcessInfo(uint Pid, string? Comm, string? ExePath, string? WmClass, bool HasPtyChild = false);

/// <summary>Optional backend capability: the process behind a window id. ForegroundApp uses it when the backend has it.</summary>
internal interface IWindowProcessInfo
{
    WindowProcessInfo? ProcessInfo(nint window);
}

/// <summary>The X11 session backend (also used against XWayland, in the no-helper tier, for other Wayland desktops). SendKeys supports every <see cref="KeyChord"/> value.</summary>
public sealed class X11Backend : ISessionBackend, IWindowProcessInfo
{
    // Predefined atoms (Xatom.h) not in X11.cs.
    private const nint XaWmName = 39, XaWmClass = 67;
    private const int ActivateAttempts = 20;
    private const int ActivateRetryMs = 100;

    /// <summary>
    /// One writer (the input thread), one reader, at most 256 events: an undrained channel drops its oldest event, so a
    /// write never blocks the input thread, and no key history builds up. No synchronous continuations.
    /// </summary>
    private static readonly BoundedChannelOptions ChannelOptions = new(256)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true,
        AllowSynchronousContinuations = false,
    };

    private readonly Channel<MouseEvent> _mouse = Channel.CreateBounded<MouseEvent>(ChannelOptions);
    private readonly Channel<KeyEvent> _keys = Channel.CreateBounded<KeyEvent>(ChannelOptions);
    private readonly object _inputGate = new();
    private X11Input? _input;

    public Point PointerPosition() => X11.Run(d =>
    {
        X11.XQueryPointer(d, X11.Root(d), out _, out _, out var x, out var y, out _, out _, out _);
        return new Point(x, y);
    }, Point.Empty);

    public ChannelReader<MouseEvent> Mouse => _mouse.Reader;

    public ChannelReader<KeyEvent> Keys => _keys.Reader;

    /// <summary>
    /// Starts the XInput2 raw input thread once (see <see cref="X11Input"/>). A second call does nothing. When raw input
    /// is not available the channels stay silent and the reason is logged.
    /// </summary>
    public void StartInput(bool includeMouseMoves, Action<string>? log)
    {
        lock (_inputGate)
        {
            if (_input is not null) return;
            _log = log;
            _input = new X11Input(_keys.Writer, _mouse.Writer, ClipboardSequence, includeMouseMoves, log, OnChord, OnHotkey);
            _input.Start();
        }
    }

    public void StopInput()
    {
        X11Input? input;
        lock (_inputGate) input = _input;
        if (input is null)
        {
            _keys.Writer.TryComplete();
            _mouse.Writer.TryComplete();
            return;
        }
        input.Stop();
    }

    public bool IsUserKeyDown(uint virtualKey) => _input?.IsUserKeyDown(virtualKey) ?? false;

    public nint SwallowEnterFor => _input?.SwallowEnterFor ?? 0;

    private readonly object _chordGate = new();
    private Action<ChordFire>? _chordFired;
    private Action<string>? _log;

    /// <summary>
    /// A DEBUG harness's tap on the mouse stream (the QA probe measures mouse-up to toolbar-mapped with it): called on the
    /// input thread for every published mouse event, so it must return at once. Null in normal runs; carries no keys.
    /// </summary>
    public static Action<MouseEvent>? DebugMouseObserver { get; set; }

    /// <summary>
    /// The Ctrl+C+C chord fired (the input thread's detector, see <see cref="X11Input"/>): raised on the thread pool, never
    /// on the input thread, once the foreground app was snapshotted; a throwing subscriber is logged and skipped. The fire
    /// carries no clipboard text (<see cref="ChordMonitor"/> reads the user's copy); it carries both taps' clipboard
    /// sequence numbers for it.
    /// </summary>
    public event Action<ChordFire>? ChordFired
    {
        add
        {
            lock (_chordGate) _chordFired += value;
        }
        remove
        {
            lock (_chordGate) _chordFired -= value;
        }
    }

    private void OnChord(uint timestamp, ChordStep step)
    {
        if (Volatile.Read(ref _chordFired) is null) return;
        _ = Task.Run(() =>
        {
            ChordFire fire;
            try
            {
                // First, before anything else: the app the chord was typed in.
                fire = new ChordFire(timestamp, ForegroundApp.Snapshot(), null, false)
                {
                    ArmingSequence = step.Arming,
                    SecondSequence = step.Second,
                };
            }
            catch (Exception e)
            {
                _log?.Invoke($"chord: no fire, {PopGuy.Core.Diagnostics.DiagnosticsFormat.ErrorSummary(e)}");
                return;
            }
            var handlers = Volatile.Read(ref _chordFired);
            if (handlers is null) return;
            foreach (var handler in handlers.GetInvocationList().Cast<Action<ChordFire>>())
            {
                try
                {
                    handler(fire);
                }
                catch (Exception e)
                {
                    _log?.Invoke($"chord: a subscriber threw, {PopGuy.Core.Diagnostics.DiagnosticsFormat.ErrorSummary(e)}");
                }
            }
        });
    }

    public nint FocusedWindow() => X11.Run(ActiveWindow, 0);

    public string? WindowTitle(nint window) => window == 0 ? null : X11.Run(d =>
    {
        var title = X11.GetText(d, window, X11.Atom(d, "_NET_WM_NAME"), X11.Atom(d, "UTF8_STRING"));
        return !string.IsNullOrEmpty(title) ? title : X11.GetText(d, window, XaWmName, 0);
    }, null);

    public nint TopAppWindow() => X11.Run(d =>
    {
        var list = X11.GetLongs(d, X11.Root(d), X11.Atom(d, "_NET_CLIENT_LIST_STACKING"), X11.XaWindow);
        return list is null ? 0 : TopWindowSelector.Pick(Candidates(d, list), (uint)Environment.ProcessId);
    }, 0);

    public bool ActivateWindow(nint window)
    {
        if (window == 0) return false;
        for (var i = 0; i < ActivateAttempts; i++)
        {
            // The window is gone (X error), or the X server is unreachable: no point retrying.
            if (!X11.TryRun(d =>
                {
                    if (ActiveWindow(d) == window) return true;
                    // Source indication 2 (pager): window managers honour it without a focus-stealing check.
                    X11.SendToRoot(d, window, X11.Atom(d, "_NET_ACTIVE_WINDOW"), 2, X11.ServerTime(d), 0);
                    X11.XFlush(d);
                    return false;
                }, out var active, out var error) || error != 0)
                return false;
            if (active) return true;
            Thread.Sleep(ActivateRetryMs);
        }
        return X11.Run(d => ActiveWindow(d) == window, false);
    }

    WindowProcessInfo? IWindowProcessInfo.ProcessInfo(nint window)
    {
        if (window == 0) return null;
        var info = X11.Run(d =>
        {
            var pid = PidOf(d, window);
            var cls = X11.GetText(d, window, XaWmClass, X11.XaString)?.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var wmClass = cls is { Length: > 0 } ? cls[^1] : null;
            return new WindowProcessInfo(pid, pid == 0 ? null : ReadComm(pid), pid == 0 ? null : ReadExe(pid), wmClass);
        }, null);
        // /proc reads happen outside the X lock. Only a verified pid is looked at (0 = unknown app).
        // A code editor hosting terminals (VS Code: main, pty host, shell) keeps HasPtyChild false: the editor is told from
        // its integrated terminal by the focused element (CaptureFallbackPolicy), and the pty rule would turn its paste chord
        // into the terminal one for the editor pane too.
        return info is { Pid: not 0 } && !CaptureFallbackPolicy.HostsXtermTerminals(info.Comm)
            ? info with { HasPtyChild = HasPtyChild(info.Pid) }
            : info;
    }

    private const int MaxTasks = 64, MaxPerLevel = 64, MaxTotal = 256, MaxDepth = 3;

    /// <summary>
    /// True when a descendant of <paramref name="pid"/> down to 3 generations (a shell under the terminal, a multiplexer or
    /// a wrapper) has stdin on /dev/pts/*. At most 64 processes per generation and 256 in all (<see cref="ProcChildren.HasDescendant"/>);
    /// any /proc failure is "no".
    /// </summary>
    internal static bool HasPtyChild(uint pid)
    {
        try
        {
            return ProcChildren.HasDescendant(pid, ReadChildren, IsOnPty, MaxDepth, MaxPerLevel, MaxTotal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // The children of the first 64 threads of a process, as /proc lists them (joined); null when /proc cannot be read.
    private static string? ReadChildren(uint pid)
    {
        var all = new StringBuilder();
        var tasks = 0;
        try
        {
            foreach (var taskDir in Directory.EnumerateDirectories($"/proc/{pid}/task"))
            {
                if (++tasks > MaxTasks) break;
                try { all.Append(File.ReadAllText(Path.Combine(taskDir, "children"))).Append(' '); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return all.ToString();
    }

    private static bool IsOnPty(uint pid)
    {
        try
        {
            var target = new FileInfo($"/proc/{pid}/fd/0").LinkTarget;
            return target is not null && target.StartsWith("/dev/pts/", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static nint ActiveWindow(nint d)
    {
        var v = X11.GetLongs(d, X11.Root(d), X11.Atom(d, "_NET_ACTIVE_WINDOW"), X11.XaWindow);
        return v is { Length: > 0 } ? v[0] : 0;
    }

    private static uint PidOf(nint d, nint window)
    {
        // Not _NET_WM_PID: any client can claim another's pid there.
        return X11.VerifiedPid(d, window);
    }

    // The stacking list is bottom-to-top; yield top-to-bottom. Properties are read lazily, only until the rule matches.
    private static IEnumerable<WindowCandidate> Candidates(nint d, nint[] bottomToTop)
    {
        var normal = X11.Atom(d, "_NET_WM_WINDOW_TYPE_NORMAL");
        var hidden = X11.Atom(d, "_NET_WM_STATE_HIDDEN");
        var skip = X11.Atom(d, "_NET_WM_STATE_SKIP_TASKBAR");
        for (var i = bottomToTop.Length - 1; i >= 0; i--)
        {
            var w = bottomToTop[i];
            var types = X11.GetLongs(d, w, X11.Atom(d, "_NET_WM_WINDOW_TYPE"), X11.XaAtom);
            var state = X11.GetLongs(d, w, X11.Atom(d, "_NET_WM_STATE"), X11.XaAtom);
            var title = X11.GetText(d, w, X11.Atom(d, "_NET_WM_NAME"), X11.Atom(d, "UTF8_STRING"))
                        ?? X11.GetText(d, w, XaWmName, 0);
            yield return new WindowCandidate(
                w,
                types is not { Length: > 0 } || Array.IndexOf(types, normal) >= 0,
                state is not null && (Array.IndexOf(state, hidden) >= 0 || Array.IndexOf(state, skip) >= 0),
                PidOf(d, w),
                title,
                X11Windows.IsOwn(w));
        }
    }

    internal static string? ReadComm(uint pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/comm").Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string? ReadExe(uint pid)
    {
        try
        {
            var target = new FileInfo($"/proc/{pid}/exe").LinkTarget;
            const string deleted = " (deleted)";
            return target is not null && target.EndsWith(deleted, StringComparison.Ordinal) ? target[..^deleted.Length] : target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// PRIMARY as text (UTF8_STRING, else STRING), INCR included, through the selection tracker's own connection. Text over
    /// <paramref name="maxBytes"/> (or the 32 MiB target cap) is not returned at all: PopGuy never acts on part of a
    /// selection, and <c>TooLarge</c> is never set on X11 (the contract of this backend).
    /// </summary>
    public PrimaryReadResult ReadPrimary(int maxBytes)
    {
        var selection = X11Selection.Get();
        if (selection is null || maxBytes <= 0) return PrimaryReadResult.None;
        foreach (var target in new[] { "UTF8_STRING", "STRING" })
        {
            var read = selection.Read(SelectionKind.Primary, target, maxBytes);
            if (read.Status == SelectionReadStatus.TooLarge) return PrimaryReadResult.None;
            if (read.Status != SelectionReadStatus.Ok || read.Data is null || read.Format != 8) continue;
            var text = target == "STRING" ? Encoding.Latin1.GetString(read.Data) : Encoding.UTF8.GetString(read.Data);
            return text.Length == 0 ? PrimaryReadResult.None : new PrimaryReadResult(text, false);
        }
        return PrimaryReadResult.None;
    }

    /// <summary>The PRIMARY owner-change counter (XFixes; moves for every client's change, PopGuy's own included).</summary>
    public uint PrimarySequence() => X11Selection.Get()?.Sequence(SelectionKind.Primary) ?? 0;

    /// <summary>The CLIPBOARD owner-change counter (XFixes).</summary>
    public uint ClipboardSequence() => X11Selection.Get()?.Sequence(SelectionKind.Clipboard) ?? 0;

    /// <summary>
    /// Types <paramref name="chord"/> into the focused window with XTEST: first waits (up to 1 s) for a held hotkey key to
    /// come up, since its active grab would take the keys, then releases any modifier key currently held
    /// (a hotkey's Ctrl/Alt is usually still down, and Ctrl+Alt+V is not Ctrl+V), presses the chord's modifiers, taps the
    /// key, releases the modifiers in reverse. False (never an exception) when XTEST is missing, a keysym has no keycode
    /// in the current layout, or Xlib/XTEST fails. Every event is announced to <see cref="OwnSyntheticKeys"/> first.
    /// </summary>
    public bool SendKeys(KeyChord chord)
    {
        // A hotkey's key still held keeps its grab active and the keys would reach PopGuy, not the focused window.
        X11Input? input;
        lock (_inputGate) input = _input;
        input?.WaitHotkeyKeysUp(HotkeyKeysUpWaitMs);
        var ok = SendKeysCore(chord);
#if DEBUG
        if (OperatingSystem.IsLinux()) WriteInputProbe(chord, ok);
#endif
        return ok;
    }

    private static readonly object SendLock = new();

    /// <summary>How long <see cref="SendKeys"/> waits for a held hotkey key to come up before it sends anyway.</summary>
    private const int HotkeyKeysUpWaitMs = 1000;

    private static bool SendKeysCore(KeyChord chord)
    {
        try
        {
            if (!X11.XTestAvailable) return false;
            var keys = ChordKeys.For(chord);
            lock (SendLock) return X11.Run(d => SendOnDisplay(d, keys), false);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static unsafe bool SendOnDisplay(nint d, ChordKeys keys)
    {
        // Resolve everything first: a layout without one of the keysyms sends nothing at all.
        var modifierCodes = new List<uint>();
        foreach (var m in keys.Modifiers)
        {
            var code = X11.XKeysymToKeycode(d, (nint)m);
            if (code == 0) return false;
            modifierCodes.Add(code);
        }
        var keyCode = X11.XKeysymToKeycode(d, (nint)keys.Key);
        if (keyCode == 0) return false;

        var held = HeldModifierCodes(d);
        var pressed = new List<uint>();
        var ok = true;
        // Held keys are released first. The chord's own modifier may be among them: it is then pressed again below.
        foreach (var code in held) ok &= Fake(d, code, false);
        foreach (var code in modifierCodes)
        {
            if (!ok) break;
            ok = Fake(d, code, true);
            if (ok) pressed.Add(code);
        }
        if (ok) ok = Fake(d, keyCode, true) & Fake(d, keyCode, false);
        // Always release what was pressed, also after a failure, so no modifier stays stuck down.
        for (var i = pressed.Count - 1; i >= 0; i--) ok &= Fake(d, pressed[i], false);
        ok &= X11.XSync(d, 0) >= 0;
        return ok;
    }

    // XTestFakeKeyEvent returns non-zero on success, 0 when the extension is missing or the request failed.
    private static bool Fake(nint d, uint keycode, bool press)
    {
        OwnSyntheticKeys.Expect(1);
        return X11.XTestFakeKeyEvent(d, keycode, press ? 1 : 0, 0) != 0;
    }

    [DllImport(X11.LibX11, ExactSpelling = true)]
    private static extern unsafe int XQueryKeymap(nint display, byte* keys);

    private static unsafe List<uint> HeldModifierCodes(nint d)
    {
        var result = new List<uint>();
        byte* map = stackalloc byte[32];
        XQueryKeymap(d, map);
        foreach (var sym in ChordKeys.HeldModifierCandidates)
        {
            uint code = X11.XKeysymToKeycode(d, (nint)sym);
            if (code != 0 && (map[code / 8] & (1 << (int)(code % 8))) != 0 && !result.Contains(code)) result.Add(code);
        }
        return result;
    }

    /// <summary>
    /// Marks the keys PopGuy sends itself, so the Ctrl+C+C detector (11.x) ignores them, as the spike's own-synthetic
    /// filter did: each send adds the number of key events it is about to produce and a 300 ms deadline; the detector
    /// calls <see cref="TryConsume"/> for every key event of the XTEST keyboard device and skips the event when it
    /// returns true. Pending events expire at the deadline, so a failed send cannot swallow the user's keys later.
    /// </summary>
    internal static class OwnSyntheticKeys
    {
        private const long WindowMs = 300;
        private static readonly object Gate = new();
        private static int _pending;
        private static long _deadline;

        internal static void Expect(int events)
        {
            lock (Gate)
            {
                _pending += events;
                _deadline = Environment.TickCount64 + WindowMs;
            }
        }

        /// <summary>True when one pending own event is consumed: the key event just seen is PopGuy's.</summary>
        internal static bool TryConsume()
        {
            lock (Gate)
            {
                if (_pending > 0 && Environment.TickCount64 > _deadline) _pending = 0;
                if (_pending == 0) return false;
                _pending--;
                return true;
            }
        }
    }

#if DEBUG
    // Debug probe: input.jsonl {chord, ok, enterSent}. Never text.
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static void WriteInputProbe(KeyChord chord, bool ok)
    {
        try
        {
            PopGuy.Linux.Core.Diagnostics.ProbeLog.Write("input", new Dictionary<string, object?>
            {
                ["chord"] = chord.ToString(),
                ["ok"] = ok,
                ["enterSent"] = chord == KeyChord.Enter && ok,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
#endif

    /// <summary>
    /// Compare-exchange of the window whose next Enter is swallowed. While armed, the input thread holds a passive grab
    /// on Return and keypad Enter (no modifier but the lock keys), released on disarm, when the user types on in the
    /// window, or after 30 s. False when the input thread is not running or another window was armed meanwhile.
    /// </summary>
    public bool ArmEnter(nint expected, nint target) => _input?.ArmEnter(expected, target) ?? false;

    /// <summary>XGetImage on the root window, clamped to it and size-capped; null when it failed.</summary>
    public Task<SoftwareBitmap?> ScreenshotArea(Rectangle rectPx) => Task.FromResult(ScreenCapture.GrabRoot(rectPx));

    /// <summary>
    /// A hotkey press (a grabbed key on the root window, see <see cref="X11Input.RegisterHotkey"/>): raised on the INPUT
    /// THREAD with the hotkey's id and nothing else, so a subscriber must return at once (<see cref="GlobalInput"/> writes
    /// the id to a bounded channel).
    /// </summary>
    public event Action<int>? HotkeyPressed;

    /// <summary>
    /// XGrabKey on the root window with the NumLock and CapsLock variants, done by the input thread (it owns the X
    /// connection). The id; 0 when the key cannot be grabbed (unmapped, too many hotkeys, input not running); -1 when
    /// another client holds it (BadAccess). The grab consumes the keystroke, as Windows' RegisterHotKey does.
    /// </summary>
    public int RegisterHotkey(HotKeyModifiers modifiers, uint keyCode) => _input?.RegisterHotkey(modifiers, keyCode) ?? 0;

    public void UnregisterHotkey(int id) => _input?.UnregisterHotkey(id);

    private void OnHotkey(int id)
    {
        try
        {
            HotkeyPressed?.Invoke(id);
        }
        catch (Exception e)
        {
            _log?.Invoke($"hotkey: a subscriber threw, {e.GetType().Name}");
        }
    }
}
