using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using PopGuy.Linux.Core.Input;
using PopGuy.Platform.Input;
using PopGuy.Platform.Interop;

namespace PopGuy.Platform.Session;

/// <summary>
/// Global input on X11: XInput2 raw button, motion and key events selected on the root window, read on ONE dedicated
/// thread ("PopGuy input") with its OWN X connection (never the shared locked one of <see cref="X11.Run{T}"/>), plus the
/// temporary Return grab behind "Enter on a result".
/// <para>
/// SECURITY: raw key events show every keystroke of the session (the shape of a keylogger). So a key code is never
/// logged, never stored (no history, no buffer), and only the keys PopGuy watches leave this class with their code:
/// every other key is published as <see cref="KeyEvent.OtherKey"/> (see <see cref="KeyPolicy"/>), exactly as the Windows
/// hook does. The channels are bounded and drop their oldest event. The key-state table holds modifiers only.
/// </para>
/// <para>
/// Own keys: a key event of the XTEST keyboard device is <c>Injected</c>; when PopGuy announced it
/// (<see cref="X11Backend.OwnSyntheticKeys"/>, consumed here exactly once per event, in order) it is also
/// <c>IsPopGuyMarker</c>, and it does not count as the user's key (<see cref="IsUserKeyDown"/>). Later consumers (the chord
/// detector) read those two flags and never consume the counter themselves.
/// </para>
/// </summary>
internal sealed unsafe class X11Input
{
    private const int XiRawEventSelectBytes = 4;
    private const int KeyRepeatFlag = 1 << 16;
    private const int XiSlavePointer = 3, XiSlaveKeyboard = 4;
    private const int GenericEvent = 35, MappingNotify = 34, KeyPress = 2, KeyRelease = 3, MappingPointer = 2;
    private const int PollSliceMs = 10;
    private const long ArmTimeoutMs = 30_000;
    private const uint LockMask = 1 << 1, Mod2Mask = 1 << 4;
    private static readonly uint[] GrabModifiers = [0, LockMask, Mod2Mask, LockMask | Mod2Mask];
    private const int WheelNotch = 120;
    private const uint DoubleClickMs = 400;
    private static readonly Size DoubleClickSize = new(10, 10);

    private readonly ChannelWriter<KeyEvent> _keys;
    private readonly ChannelWriter<MouseEvent> _mouse;
    private readonly Func<uint> _clipboardSequence;
    private readonly bool _includeMoves;
    private readonly Action<string>? _log;
    private readonly ManualResetEventSlim _ready = new();
    private readonly UserModifiers _user = new();
    private readonly KeyPolicy _policy = new();
    private readonly ChordTracker _chord = new();
    private readonly Action<uint, ChordStep>? _onChord;
    private readonly PopGuy.Core.Toolbar.ClickCounter _clicks = new();
    private readonly uint[] _vkOf = new uint[256];

    private Thread? _thread;
    private volatile bool _stop;
    private bool _started;

    // Input thread only.
    private nint _d;
    private nint _root;
    private nint _activeWindowAtom;
    private int _xiOpcode;
    private int _xtestKeyboard = -1, _xtestPointer = -1;
    private int[] _returnCodes = [];
    private bool _grabInstalled;
    private bool _enterSwallowed;
    private nint _grabRefusedFor;
    private Point _lastPoint;
    private uint _lastTime;
    private bool _movePending;

    private nint _swallowEnterFor;
    private long _armedAt;

    /// <param name="onChord">
    /// Called on the input thread when the Ctrl+C+C chord completes (time, step): it must return at once. The chord reads the
    /// same published key codes as <see cref="Keys"/> consumers (Ctrl, C, other keys without a code) and PopGuy's marker flag.
    /// </param>
    internal X11Input(
        ChannelWriter<KeyEvent> keys, ChannelWriter<MouseEvent> mouse, Func<uint> clipboardSequence, bool includeMoves, Action<string>? log,
        Action<uint, ChordStep>? onChord = null)
    {
        _onChord = onChord;
        _keys = keys;
        _mouse = mouse;
        _clipboardSequence = clipboardSequence;
        _includeMoves = includeMoves;
        _log = log;
    }

    public nint SwallowEnterFor => Volatile.Read(ref _swallowEnterFor);

    public bool IsUserKeyDown(uint virtualKey) => _user.IsDown(virtualKey);

    /// <summary>Compare-exchange of the armed window; the input thread installs or releases the grab within one poll slice.</summary>
    public bool ArmEnter(nint expected, nint target)
    {
        Volatile.Write(ref _armedAt, Environment.TickCount64);
        return Interlocked.CompareExchange(ref _swallowEnterFor, target, expected) == expected;
    }

    /// <summary>Starts the thread and waits (5 s) for its setup. False, with the reason logged, when raw input is not available.</summary>
    public bool Start()
    {
        if (_started) return true;
        _started = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "PopGuy input" };
        _thread.Start();
        var ok = _ready.Wait(TimeSpan.FromSeconds(5)) && !_stop;
        if (!ok) _log?.Invoke("global input: X11 raw input did not start");
        return ok;
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(TimeSpan.FromSeconds(2));
        _keys.TryComplete();
        _mouse.TryComplete();
    }

    private void Run()
    {
        try
        {
            if (!Setup())
            {
                _stop = true;
                return;
            }
            _ready.Set();
            Loop();
        }
        catch (Exception e)
        {
            // The type only: a message could carry text that is not ours.
            _log?.Invoke($"global input: stopped, {e.GetType().Name}");
        }
        finally
        {
            _stop = true;
            _ready.Set();
            Teardown();
            _keys.TryComplete();
            _mouse.TryComplete();
        }
    }

    // ---- Setup ----

    private bool Setup()
    {
        if (!X11.IsAvailable || !X11.Xi2Available) return Fail("libX11 or libXi is missing");
        X11.EnsureErrorHandler();
        _d = X11.XOpenDisplay(0);
        if (_d == 0) return Fail("cannot open the X display");
        X11.WatchErrors(_d);
        _root = X11.Root(_d);
        // XQueryExtension returns a Bool: non-zero = present.
        if (X11.XQueryExtension(_d, "XInputExtension", out _xiOpcode, out _, out _) == 0) return Fail("no XInput extension");
        // XIQueryVersion returns Success (0) when the server supports a version >= the one asked; BadRequest (1) otherwise.
        // On Success major/minor hold the version the server will use.
        int major = 2, minor = 0;
        if (X11.XIQueryVersion(_d, ref major, ref minor) != 0 || major < 2) return Fail("XInput 2 is not supported");
        _activeWindowAtom = X11.XInternAtom(_d, "_NET_ACTIVE_WINDOW", 0);
        FindXTestDevices();
        BuildKeyTable();
        if (!SelectRawEvents()) return false;
        SeedModifiers();
        return true;
    }

    private bool Fail(string reason)
    {
        _log?.Invoke($"global input: {reason}");
        return false;
    }

    /// <summary>The XTEST slave devices ("Virtual core XTEST keyboard"/"pointer"): every event of theirs is injected input.</summary>
    private void FindXTestDevices()
    {
        // XIAllDevices = 0. XIDeviceInfo is 40 bytes on LP64: deviceid int at 0, name char* at 8, use int at 16.
        var info = X11.XIQueryDevice(_d, 0, out var count);
        if (info == 0) return;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var entry = (byte*)info + i * 40;
                var name = Marshal.PtrToStringUTF8(*(nint*)(entry + 8));
                if (name is null || !name.Contains("XTEST", StringComparison.Ordinal)) continue;
                var use = *(int*)(entry + 16);
                if (use == XiSlaveKeyboard) _xtestKeyboard = *(int*)entry;
                else if (use == XiSlavePointer) _xtestPointer = *(int*)entry;
            }
        }
        finally { X11.XIFreeDeviceInfo(info); }
    }

    /// <summary>Resolves the watched keysyms to the keycodes of the current layout. Again after a MappingNotify.</summary>
    private void BuildKeyTable()
    {
        Array.Clear(_vkOf);
        var returns = new List<int>();
        foreach (var (keysym, vk) in WinKeys.WatchedKeysyms)
        {
            int code = X11.XKeysymToKeycode(_d, (nint)keysym);
            if (code == 0 || _vkOf[code] != 0) continue;
            _vkOf[code] = vk;
            if (vk == WinKeys.Return) returns.Add(code);
        }
        _returnCodes = [.. returns];
    }

    private bool SelectRawEvents()
    {
        // XIEventMask { int deviceid; int mask_len; unsigned char* mask; }. Bits: raw key press/release, raw button
        // press/release, and raw motion only when the consumer wants moves.
        var mask = stackalloc byte[XiRawEventSelectBytes];
        new Span<byte>(mask, XiRawEventSelectBytes).Clear();
        foreach (var ev in new[] { X11.XiRawKeyPress, X11.XiRawKeyRelease, X11.XiRawButtonPress, X11.XiRawButtonRelease })
            mask[ev >> 3] |= (byte)(1 << (ev & 7));
        if (_includeMoves) mask[X11.XiRawMotion >> 3] |= (byte)(1 << (X11.XiRawMotion & 7));
        var eventMask = stackalloc byte[16];
        // XIAllDevices, not XIAllMasterDevices: while a client holds an implicit pointer grab (any app during a drag) the
        // server withholds the master's raw button release, but the slave devices' raw events always arrive. Each event
        // arrives for the master and for its slave; HandleRaw keeps the slave's copy (deviceid == sourceid).
        *(int*)eventMask = X11.XiAllDevices;
        *(int*)(eventMask + 4) = XiRawEventSelectBytes;
        *(nint*)(eventMask + 8) = (nint)mask;
        X11.TakeWatchedError();
        // XISelectEvents returns Success (0); a refusal is an asynchronous X error, seen after the sync.
        var status = X11.XISelectEvents(_d, _root, eventMask, 1);
        X11.XSync(_d, 0);
        if (status != 0 || X11.TakeWatchedError() != 0) return Fail("the server refused raw input events");
        return true;
    }

    /// <summary>Keys already held when input starts (a hotkey's Ctrl, say) count as held by the user.</summary>
    private void SeedModifiers()
    {
        var map = stackalloc byte[32];
        XQueryKeymap(_d, map);
        for (var code = 8; code < 256; code++)
            if ((map[code / 8] & (1 << (code % 8))) != 0) _user.Track(_vkOf[code], true);
    }

    // ---- Loop ----

    private void Loop()
    {
        var ev = (byte*)NativeMemory.AllocZeroed(192);
        try
        {
            var fd = X11.XConnectionNumber(_d);
            while (!_stop)
            {
                ApplyGrab();
                // Events can sit in Xlib's queue while the socket is quiet: drain XPending before every wait.
                while (X11.XPending(_d) > 0)
                {
                    X11.XNextEvent(_d, ev);
                    Handle(ev);
                }
                FlushMove();
                if (X11.XPending(_d) > 0) continue;
                var poll = new PollFd { Fd = fd, Events = PollIn };
                Poll(&poll, 1, PollSliceMs);
            }
        }
        finally { NativeMemory.Free(ev); }
    }

    private void Handle(byte* ev)
    {
        switch (*(int*)ev)
        {
            case GenericEvent when *(int*)(ev + 32) == _xiOpcode:
                HandleRaw(ev);
                break;
            case MappingNotify:
                XRefreshKeyboardMapping(ev);
                if (*(int*)(ev + 40) != MappingPointer) BuildKeyTable();
                break;
            case KeyPress or KeyRelease:
                // Only the grabbed Return reaches this connection as a core key event.
                OnGrabbedEnter(*(int*)ev == KeyPress, *(int*)(ev + 84), (uint)*(ulong*)(ev + 56));
                break;
        }
    }

    private void HandleRaw(byte* ev)
    {
        // Every XGetEventData is paired with an XFreeEventData, whatever is read in between.
        // XGetEventData returns a Bool: True when the cookie data was fetched.
        if (X11.XGetEventData(_d, ev) == 0) return;
        int evtype, source, detail, flags, device;
        uint time;
        try
        {
            var raw = *(byte**)(ev + 48);
            if (raw == null) return;
            evtype = *(int*)(raw + 36);
            time = (uint)*(ulong*)(raw + 40);
            device = *(int*)(raw + 48);
            source = *(int*)(raw + 52);
            detail = *(int*)(raw + 56);
            flags = *(int*)(raw + 60);
        }
        finally { X11.XFreeEventData(_d, ev); }

        // The master's copy of the same event (deviceid is the master, sourceid the slave): see SelectRawEvents.
        if (device != source) return;

        switch (evtype)
        {
            case X11.XiRawKeyPress:
                OnRawKey(true, detail, source, flags, time);
                break;
            case X11.XiRawKeyRelease:
                OnRawKey(false, detail, source, flags, time);
                break;
            case X11.XiRawButtonPress:
                OnRawButton(true, detail, source, time);
                break;
            case X11.XiRawButtonRelease:
                OnRawButton(false, detail, source, time);
                break;
            case X11.XiRawMotion:
                _movePending = true;
                _lastTime = time;
                break;
        }
    }

    // ---- Keys ----

    private void OnRawKey(bool isDown, int keycode, int source, int flags, uint time)
    {
        if ((flags & KeyRepeatFlag) != 0) return;
        var injected = source == _xtestKeyboard;
        var own = injected && X11Backend.OwnSyntheticKeys.TryConsume();
        var vk = (uint)keycode < _vkOf.Length ? _vkOf[keycode] : 0;
        if (!own) _user.Track(vk, isDown);
        // A grabbed Return is published from the grab's own core event (see OnGrabbedEnter), with the swallow decision.
        if (vk == WinKeys.Return && !own && _grabInstalled && !_user.Any) return;
        if (isDown && !own && !UserModifiers.IsModifier(vk)) DisarmIfTypedOn();
        var watched = _policy.IsWatched(vk, isDown, _user.ControlDown);
        uint? sequence = isDown && vk == WinKeys.C && _user.ControlDown ? _clipboardSequence() : null;
        var published = watched ? vk : KeyEvent.OtherKey;
        _keys.TryWrite(new KeyEvent(published, 0, isDown, time, injected, own, sequence));
        TrackChord(published, isDown, time, own, sequence);
    }

    /// <summary>
    /// Feeds the chord detector with exactly what was published (never a code PopGuy does not watch) and the marker flag
    /// resolved above (the own-key counter is consumed once per event, there). Ctrl-only comes from the user's modifier
    /// table at event time, which PopGuy's synthetic modifier events never touch.
    /// </summary>
    private void TrackChord(uint published, bool isDown, uint time, bool own, uint? sequence)
    {
        if (_onChord is null) return;
        var ctrlOnly = _user.IsDown(WinKeys.Control) && !_user.IsDown(WinKeys.Shift) && !_user.IsDown(WinKeys.Menu)
            && !_user.IsDown(WinKeys.LWin) && !_user.IsDown(WinKeys.RWin);
        var step = _chord.Handle(time, isDown, published, own, ctrlOnly, sequence);
        if (step.Fired) _onChord(time, step);
    }

    /// <summary>The user typed on in the armed window: a later Enter is theirs.</summary>
    private void DisarmIfTypedOn()
    {
        var target = Volatile.Read(ref _swallowEnterFor);
        if (target != 0 && ActiveWindow() == target) Interlocked.CompareExchange(ref _swallowEnterFor, 0, target);
    }

    private nint ActiveWindow()
    {
        var v = X11.GetLongs(_d, _root, _activeWindowAtom, X11.XaWindow);
        return v is { Length: > 0 } ? v[0] : 0;
    }

    // ---- The Return grab ----

    /// <summary>Installs or releases the grab to match <see cref="SwallowEnterFor"/>; also the safety timeout.</summary>
    private void ApplyGrab()
    {
        var target = Volatile.Read(ref _swallowEnterFor);
        if (target != 0 && Environment.TickCount64 - Volatile.Read(ref _armedAt) > ArmTimeoutMs)
        {
            Interlocked.CompareExchange(ref _swallowEnterFor, 0, target);
            target = Volatile.Read(ref _swallowEnterFor);
        }
        if (target == 0)
        {
            _grabRefusedFor = 0;
            if (_grabInstalled) ReleaseGrab();
        }
        else if (!_grabInstalled && _grabRefusedFor != target)
        {
            InstallGrab(target);
        }
    }

    private void InstallGrab(nint target)
    {
        if (_returnCodes.Length == 0)
        {
            _grabRefusedFor = target;
            return;
        }
        X11.TakeWatchedError();
        // Return and keypad Enter, with no modifier but the lock keys (Ctrl+Enter is not "Enter on a result").
        // XGrabKey always returns 1: BadAccess (another client holds the key) arrives as an X error after the sync.
        foreach (var code in _returnCodes)
            foreach (var mods in GrabModifiers)
                X11.XGrabKey(_d, code, mods, _root, 0, 1, 1);
        X11.XSync(_d, 0);
        if (X11.TakeWatchedError() != 0)
        {
            ReleaseGrab();
            _grabRefusedFor = target;
            _log?.Invoke("global input: the Enter grab was refused, Enter goes to the app");
            return;
        }
        _grabInstalled = true;
    }

    private void ReleaseGrab()
    {
        foreach (var code in _returnCodes)
            foreach (var mods in GrabModifiers)
                X11.XUngrabKey(_d, code, mods, _root);
        X11.XSync(_d, 0);
        X11.TakeWatchedError();
        _grabInstalled = false;
        _enterSwallowed = false;
    }

    private void OnGrabbedEnter(bool isDown, int keycode, uint time)
    {
        if (!isDown)
        {
            if (_enterSwallowed) _keys.TryWrite(new KeyEvent(WinKeys.Return, 0, false, time, false, false, null, true));
            _enterSwallowed = false;
            return;
        }
        var target = Volatile.Read(ref _swallowEnterFor);
        // Only while the target is in front: Enter in any other app (after Alt+Tab) passes.
        if (target != 0 && !_user.Any && ActiveWindow() == target)
        {
            _enterSwallowed = true;
            _keys.TryWrite(new KeyEvent(WinKeys.Return, 0, true, time, false, false, null, true));
            return;
        }
        // The grab already took this press: disarm, give the key up and send the Enter on to the app.
        _enterSwallowed = false;
        Interlocked.CompareExchange(ref _swallowEnterFor, 0, target);
        ReleaseGrab();
        ReplayEnter(keycode);
        _keys.TryWrite(new KeyEvent(KeyEvent.OtherKey, 0, true, time, false, false, null));
    }

    private void ReplayEnter(int keycode)
    {
        if (!X11.XTestAvailable) return;
        X11Backend.OwnSyntheticKeys.Expect(2);
        // XTestFakeKeyEvent returns non-zero on success.
        if (X11.XTestFakeKeyEvent(_d, (uint)keycode, 1, 0) == 0 | X11.XTestFakeKeyEvent(_d, (uint)keycode, 0, 0) == 0)
            _log?.Invoke("global input: could not pass Enter on");
        X11.XFlush(_d);
    }

    // ---- Mouse ----

    private void OnRawButton(bool isDown, int button, int source, uint time)
    {
        var point = QueryPointer();
        _lastTime = time;
        var injected = source == _xtestPointer;
        // X buttons: 1 left, 2 middle, 3 right, 4/5 wheel up/down, 6/7 wheel left/right, 8/9 back/forward.
        switch (button)
        {
            case 1:
                Publish(isDown ? MouseEventKind.LeftDown : MouseEventKind.LeftUp, point, 0, 0, time, injected,
                    isDown ? _clicks.Press(point, time, DoubleClickMs, DoubleClickSize) : _clicks.Count);
                break;
            case 2 or 3:
                if (isDown) _clicks.Reset();
                Publish(button == 2 ? (isDown ? MouseEventKind.MiddleDown : MouseEventKind.MiddleUp)
                                    : (isDown ? MouseEventKind.RightDown : MouseEventKind.RightUp), point, 0, 0, time, injected, 0);
                break;
            case >= 4 and <= 7:
                // One event per notch: the press (the release of a wheel button carries nothing).
                if (isDown)
                    Publish(button <= 5 ? MouseEventKind.Wheel : MouseEventKind.HorizontalWheel, point,
                        button is 4 or 7 ? WheelNotch : -WheelNotch, 0, time, injected, 0);
                break;
            case 8 or 9:
                if (isDown) _clicks.Reset();
                Publish(isDown ? MouseEventKind.XDown : MouseEventKind.XUp, point, 0, button - 7, time, injected, 0);
                break;
        }
    }

    private void Publish(MouseEventKind kind, Point point, int wheel, int xButton, uint time, bool injected, int clicks)
    {
        var mouse = new MouseEvent(kind, point.X, point.Y, wheel, xButton, time, injected, false, clicks);
        _mouse.TryWrite(mouse);
        X11Backend.DebugMouseObserver?.Invoke(mouse);
    }

    /// <summary>One Move per drained batch of raw motion events (the position is read once, not per event).</summary>
    private void FlushMove()
    {
        if (!_movePending) return;
        _movePending = false;
        Publish(MouseEventKind.Move, QueryPointer(), 0, 0, _lastTime, false, 0);
    }

    private Point QueryPointer()
    {
        // XQueryPointer returns a Bool: False when the pointer is on another screen (the coordinates are then unset).
        if (X11.XQueryPointer(_d, _root, out _, out _, out var x, out var y, out _, out _, out _) != 0) _lastPoint = new Point(x, y);
        return _lastPoint;
    }

    // ---- Teardown ----

    private void Teardown()
    {
        if (_d == 0) return;
        try
        {
            if (_grabInstalled) ReleaseGrab();
            X11.WatchErrors(0);
            X11.XCloseDisplay(_d);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        _d = 0;
    }

    // ---- Native ----

    private const short PollIn = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc.so.6", EntryPoint = "poll")]
    private static extern int Poll(PollFd* fds, ulong count, int timeoutMs);

    [DllImport(X11.LibX11, ExactSpelling = true)]
    private static extern int XRefreshKeyboardMapping(byte* mappingEvent);

    [DllImport(X11.LibX11, ExactSpelling = true)]
    private static extern int XQueryKeymap(nint display, byte* keys);
}
