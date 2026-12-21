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
    private const uint ShiftMask = 1 << 0, ControlMask = 1 << 2, Mod1Mask = 1 << 3, Mod4Mask = 1 << 6;
    private const uint HotkeyStateMask = ShiftMask | ControlMask | Mod1Mask | Mod4Mask;
    private const int BadAccess = 10;
    private const int HotkeyRequestWaitMs = 2000;

    /// <summary>The most global hotkeys grabbed at once.</summary>
    internal const int MaxHotkeys = 32;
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
    private readonly Action<int>? _onHotkey;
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

    // Hotkeys: requests come from any thread, the input thread owns the grabs (it owns the connection).
    private readonly Lock _hotkeyGate = new();
    private readonly List<HotkeyRequest> _hotkeyRequests = [];
    private int _nextHotkeyId;
    private int _hotkeyCount;
    private readonly Dictionary<int, (int Keycode, uint State)> _hotkeys = [];
    private readonly HashSet<int> _hotkeysHeld = [];
    /// <summary>Set while no hotkey key is held (its grab is not active); see <see cref="WaitHotkeyKeysUp"/>.</summary>
    private readonly ManualResetEventSlim _hotkeyKeysUp = new(true);

    /// <param name="onChord">
    /// Called on the input thread when the Ctrl+C+C chord completes (time, step): it must return at once. The chord reads the
    /// same published key codes as <see cref="Keys"/> consumers (Ctrl, C, other keys without a code) and PopGuy's marker flag.
    /// </param>
    /// <param name="onHotkey">Called on the input thread with the id of a grabbed hotkey that was pressed (never a key repeat): it must return at once.</param>
    internal X11Input(
        ChannelWriter<KeyEvent> keys, ChannelWriter<MouseEvent> mouse, Func<uint> clipboardSequence, bool includeMoves, Action<string>? log,
        Action<uint, ChordStep>? onChord = null, Action<int>? onHotkey = null)
    {
        _onChord = onChord;
        _onHotkey = onHotkey;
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
        // Held hotkeys arrive as one press, not as release + press pairs (a key repeat is no new press).
        if (XkbSetDetectableAutoRepeat(_d, 1, out _) == 0) _log?.Invoke("global input: no detectable auto-repeat, a held hotkey may repeat");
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
                ProcessHotkeyRequests();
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
                // Only grabbed keys reach this connection as core key events: a hotkey, or the armed Return.
                var isPress = *(int*)ev == KeyPress;
                var code = *(int*)(ev + 84);
                if (OnGrabbedHotkey(isPress, code, *(uint*)(ev + 80))) break;
                // While a hotkey's key is held its grab delivers every key here: only the armed Return is ours to handle (and
                // to replay), any other key is dropped.
                if (Array.IndexOf(_returnCodes, code) >= 0) OnGrabbedEnter(isPress, code, (uint)*(ulong*)(ev + 56));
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

    // ---- Hotkeys ----

    private sealed class HotkeyRequest
    {
        public int Id;
        public bool Unregister;
        public uint Modifiers;
        public uint VirtualKey;
        public int Result;
        /// <summary>The caller gave up waiting (under the hotkey gate): the input thread skips the request.</summary>
        public bool Abandoned;
        public readonly ManualResetEventSlim Done = new();
    }

    /// <summary>
    /// Grabs the key on the root window, with and without CapsLock and NumLock, on the input thread. The id (more than 0),
    /// 0 when the key cannot be grabbed (no layout-independent keysym, not on this keyboard, too many hotkeys, input not
    /// running), -1 when another client (or an earlier hotkey of ours) holds it. Any thread; waits up to 2 s.
    /// </summary>
    public int RegisterHotkey(HotKeyModifiers modifiers, uint virtualKey)
    {
        if (!OperatingSystem.IsLinux() || !_started || _stop) return 0;
        if (KeySymMap.ToKeysym(virtualKey) is null || ((uint)modifiers & ~0xFu) != 0) return 0;
        HotkeyRequest request;
        lock (_hotkeyGate)
        {
            if (_hotkeyCount >= MaxHotkeys) return 0;
            request = new HotkeyRequest { Id = ++_nextHotkeyId, Modifiers = (uint)modifiers, VirtualKey = virtualKey };
            _hotkeyCount++;
            _hotkeyRequests.Add(request);
        }
        if (!request.Done.Wait(HotkeyRequestWaitMs))
        {
            lock (_hotkeyGate)
            {
                // Served meanwhile: take its result. Else the thread will skip it and the count goes back.
                if (!request.Done.IsSet)
                {
                    request.Abandoned = true;
                    _hotkeyCount--;
                    return 0;
                }
            }
        }
        if (request.Result <= 0)
        {
            lock (_hotkeyGate) _hotkeyCount--;
        }
        return request.Result;
    }

    /// <summary>Releases the grab of hotkey <paramref name="id"/> (no-op for an unknown id). Any thread.</summary>
    public void UnregisterHotkey(int id)
    {
        if (!_started || _stop) return;
        var request = new HotkeyRequest { Id = id, Unregister = true };
        lock (_hotkeyGate) _hotkeyRequests.Add(request);
        request.Done.Wait(HotkeyRequestWaitMs);
    }

    /// <summary>Input thread: serves the queued register and unregister requests.</summary>
    private void ProcessHotkeyRequests()
    {
        HotkeyRequest[] requests;
        lock (_hotkeyGate)
        {
            if (_hotkeyRequests.Count == 0) return;
            requests = [.. _hotkeyRequests];
            _hotkeyRequests.Clear();
        }
        foreach (var request in requests)
        {
            try
            {
                if (request.Unregister)
                {
                    if (_hotkeys.Remove(request.Id, out var old))
                    {
                        GrabHotkey(old.Keycode, old.State, grab: false);
                        lock (_hotkeyGate) _hotkeyCount--;
                    }
                    _hotkeysHeld.Remove(request.Id);
                    UpdateHotkeyKeysUp();
                }
                else
                {
                    // Under the gate, so a caller giving up cannot leave a grab behind.
                    lock (_hotkeyGate)
                    {
                        if (!request.Abandoned) request.Result = GrabNewHotkey(request);
                    }
                }
            }
            finally { request.Done.Set(); }
        }
    }

    private int GrabNewHotkey(HotkeyRequest request)
    {
        var keysym = KeySymMap.ToKeysym(request.VirtualKey);
        int keycode = keysym is { } k ? X11.XKeysymToKeycode(_d, (nint)k) : 0;
        if (keycode == 0) return 0;
        var state = ((request.Modifiers & (uint)HotKeyModifiers.Shift) != 0 ? ShiftMask : 0)
            | ((request.Modifiers & (uint)HotKeyModifiers.Control) != 0 ? ControlMask : 0)
            | ((request.Modifiers & (uint)HotKeyModifiers.Alt) != 0 ? Mod1Mask : 0)
            | ((request.Modifiers & (uint)HotKeyModifiers.Win) != 0 ? Mod4Mask : 0);
        if (_hotkeys.Values.Any(h => h.Keycode == keycode && h.State == state)) return -1;
        // XGrabKey always returns 1: BadAccess (another client holds the key) arrives as an X error after the sync.
        X11.TakeWatchedError();
        GrabHotkey(keycode, state, grab: true);
        var error = X11.TakeWatchedError();
        if (error != 0)
        {
            GrabHotkey(keycode, state, grab: false);
            _log?.Invoke(error == BadAccess ? "global input: a hotkey is held by another client" : "global input: a hotkey grab was refused");
            return error == BadAccess ? -1 : 0;
        }
        _hotkeys[request.Id] = (keycode, state);
        return request.Id;
    }

    private void GrabHotkey(int keycode, uint state, bool grab)
    {
        foreach (var variant in GrabModifiers)
        {
            if (grab) X11.XGrabKey(_d, keycode, state | variant, _root, 0, 1, 1);
            else X11.XUngrabKey(_d, keycode, state | variant, _root);
        }
        X11.XSync(_d, 0);
    }

    private void ReleaseAllHotkeys()
    {
        foreach (var (keycode, state) in _hotkeys.Values) GrabHotkey(keycode, state, grab: false);
        X11.TakeWatchedError();
        _hotkeys.Clear();
        _hotkeysHeld.Clear();
        UpdateHotkeyKeysUp();
        // Nobody waits forever on a request the stopped thread will not serve.
        lock (_hotkeyGate)
        {
            foreach (var request in _hotkeyRequests) request.Done.Set();
            _hotkeyRequests.Clear();
        }
    }

    /// <summary>
    /// A grabbed key event: true when it belongs to a hotkey. A press (the lock keys masked out) fires the hotkey once while
    /// its key is held; the release ends the hold, whatever the modifiers are by then. No key code leaves this method: the
    /// callback gets the hotkey's id.
    /// </summary>
    private bool OnGrabbedHotkey(bool isPress, int keycode, uint state)
    {
        if (_hotkeys.Count == 0) return false;
        var masked = state & HotkeyStateMask;
        foreach (var (id, (code, hotState)) in _hotkeys)
        {
            if (code != keycode) continue;
            if (!isPress)
            {
                if (!_hotkeysHeld.Remove(id)) continue;
                UpdateHotkeyKeysUp();
                return true;
            }
            if (hotState != masked) continue;
            // A repeat of the held key is no press (without detectable auto-repeat it arrives as release + press, see Setup).
            if (_hotkeysHeld.Add(id))
            {
                UpdateHotkeyKeysUp();
                _onHotkey?.Invoke(id);
            }
            return true;
        }
        return false;
    }

    /// <summary>Input thread, after every change of <see cref="_hotkeysHeld"/>.</summary>
    private void UpdateHotkeyKeysUp()
    {
        if (_hotkeysHeld.Count == 0) _hotkeyKeysUp.Set();
        else _hotkeyKeysUp.Reset();
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> until no hotkey key is held. While one is, its passive grab is active and
    /// the X server delivers every key event, XTEST ones included, to this connection instead of the focused window, so a
    /// synthetic Ctrl+C sent right after a hotkey press would be lost. Any thread but the input thread. False on timeout.
    /// </summary>
    public bool WaitHotkeyKeysUp(int timeoutMs) => _hotkeyKeysUp.Wait(timeoutMs);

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
            ReleaseAllHotkeys();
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
    private static extern int XkbSetDetectableAutoRepeat(nint display, int detectable, out int supported);

    [DllImport(X11.LibX11, ExactSpelling = true)]
    private static extern int XQueryKeymap(nint display, byte* keys);
}
