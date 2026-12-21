using System.Drawing;
using System.Threading.Channels;
using PopGuy.Linux.Core.Input;
using PopGuy.Platform.Capture;
using PopGuy.Linux.Core.Shell;
using PopGuy.Core.Settings;
using PopGuy.Platform.Input;
using PopGuy.Platform.Ocr;
using PopGuy.Platform.Interop;
using PopGuy.Platform.SystemServices;
using PopGuy.Platform.Windowing;
using Windows.Graphics.Imaging;

namespace PopGuy.Platform.Session;

/// <summary>
/// The GNOME Wayland backend, over the GNOME Shell extension helper (<see cref="ShellHelper"/>). SendKeys returns false for
/// <see cref="KeyChord.Enter"/> and <see cref="KeyChord.ShiftInsert"/> (the helper contract has no such keys). Without a
/// connected helper nothing is delivered (no mouse events, no selection, no keys) and nothing throws. Payloads (selection
/// text) are never logged.
/// </summary>
public sealed class ShellBackend : ISessionBackend, IWindowProcessInfo
{
    private const int PointerCapMs = 100;
    private const int PointerFreshMs = 250;
    private const int RequestCapMs = 2500;
    private const int ActivateWaitMs = 300;
    private const uint DoubleClickMs = 400;
    private static readonly Size DoubleClickSize = new(10, 10);

    private static readonly BoundedChannelOptions ChannelOptions = new(256)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    };

    private readonly Channel<MouseEvent> _mouse = Channel.CreateBounded<MouseEvent>(ChannelOptions);
    // The helper carries no raw keys: this channel stays empty (completed at StopInput).
    private readonly Channel<KeyEvent> _keys = Channel.CreateBounded<KeyEvent>(ChannelOptions);
    private readonly object _gate = new();
    private readonly PopGuy.Core.Toolbar.ClickCounter _clicks = new();
    private bool _started, _stopped, _includeMoves;
    private Point _lastPointer;
    private long _lastPointerTick = long.MinValue;
    private bool _focusKnown;
    private ShellWindow? _focus;
    private uint _primarySeq, _clipboardSeq;
    private readonly object _chordGate = new();
    private readonly OwnerChangeChord _chord = new();
    private readonly OwnClipboardLedger _ownWrites = new();
    private Action<ChordFire>? _chordFired;

    /// <summary>The helper's state, for Settings (incl. <see cref="ShellHelperState.UnsupportedShell"/>).</summary>
    public ShellHelperState HelperState => ShellHelper.State;

    public void StartInput(bool includeMouseMoves, Action<string>? log)
    {
        if (!OperatingSystem.IsLinux()) return;
        lock (_gate)
        {
            if (_started || _stopped) return;
            _started = true;
            _log = log;
            _includeMoves = includeMouseMoves;
            ShellHelper.Signal += OnSignal;
        }
        // Nothing else connects the client: without the helper the channels simply stay silent.
        _ = ShellHelper.StartAsync();
        log?.Invoke($"shell input: started, helper {ShellHelper.State}");
    }

    public void StopInput()
    {
        bool wasStarted;
        lock (_gate)
        {
            wasStarted = _started;
            _stopped = true;
            _started = false;
            if (wasStarted) ShellHelper.Signal -= OnSignal;
            Monitor.PulseAll(_gate);
        }
        lock (_chordGate)
        {
            _chord.Reset();
            _ownWrites.Clear();
        }
        if (wasStarted && OperatingSystem.IsLinux()) ShellHelper.Stop();
        GlobalHotKeys? hotkeys;
        lock (_gate)
        {
            hotkeys = _hotkeys;
            _hotkeys = null;
        }
        if (OperatingSystem.IsLinux()) hotkeys?.Dispose();
        _mouse.Writer.TryComplete();
        _keys.Writer.TryComplete();
    }

    private void OnSignal(ShellHelperMessage message)
    {
        try
        {
            switch (message)
            {
                case ShellButtonPressed down: OnButton(down.Button, true, down.X, down.Y, down.T); break;
                case ShellButtonReleased up: OnButton(up.Button, false, up.X, up.Y, up.T); break;
                case ShellPrimaryOwnerChanged: Interlocked.Increment(ref _primarySeq); break;
                case ShellClipboardOwnerChanged: OnClipboardOwnerChanged(); break;
                case ShellFocusChanged focus:
                    lock (_gate)
                    {
                        _focusKnown = true;
                        _focus = focus.Window;
                        Remember(focus.Window);
                        Monitor.PulseAll(_gate);
                    }
                    break;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A signal must never take the helper's reader down.
        }
    }

    private void OnButton(ShellButton button, bool isDown, int x, int y, long tMicros)
    {
        var point = ToXPx(x, y);
        x = point.X;
        y = point.Y;
        var time = unchecked((uint)(tMicros / 1000));
        MouseEvent e;
        lock (_gate)
        {
            _lastPointer = point;
            _lastPointerTick = Environment.TickCount64;
            switch (button)
            {
                case ShellButton.Left:
                    var count = isDown ? _clicks.Press(point, time, DoubleClickMs, DoubleClickSize) : _clicks.Count;
                    e = new MouseEvent(isDown ? MouseEventKind.LeftDown : MouseEventKind.LeftUp, x, y, 0, 0, time, false, false, count);
                    break;
                case ShellButton.Right:
                    if (isDown) _clicks.Reset();
                    e = new MouseEvent(isDown ? MouseEventKind.RightDown : MouseEventKind.RightUp, x, y, 0, 0, time, false, false, 0);
                    break;
                default:
                    if (isDown) _clicks.Reset();
                    e = new MouseEvent(isDown ? MouseEventKind.MiddleDown : MouseEventKind.MiddleUp, x, y, 0, 0, time, false, false, 0);
                    break;
            }
        }
        _mouse.Writer.TryWrite(e);
        X11Backend.DebugMouseObserver?.Invoke(e);
    }

    /// <summary>
    /// The pointer in logical pixels: the position of the latest button signal while it is fresh, else the helper's answer
    /// (capped at 100 ms), else the latest signal's position (empty when there is none).
    /// </summary>
    public Point PointerPosition()
    {
        lock (_gate)
        {
            if (_lastPointerTick != long.MinValue && Environment.TickCount64 - _lastPointerTick <= PointerFreshMs) return _lastPointer;
        }
        if (OperatingSystem.IsLinux() && ShellHelper.State == ShellHelperState.Enabled)
        {
            var pointer = Wait(ShellHelper.GetPointerAsync(), PointerCapMs);
            if (pointer is not null) return ToXPx(pointer.X, pointer.Y);
        }
        lock (_gate) return _lastPointerTick == long.MinValue ? Point.Empty : _lastPointer;
    }

    private const long ScaleCacheMs = 2000;
    private double _xScale = 1.0;
    private long _xScaleTick = long.MinValue;

    /// <summary>
    /// The helper reports compositor logical pixels; every consumer works in X px (XWayland runs at native scale and
    /// Mutter sets Xft.dpi to 96 x the monitor scale), so a point is multiplied by that scale (cached 2 s; 1 when the
    /// X server cannot be read).
    /// </summary>
    private Point ToXPx(int x, int y)
    {
        double scale;
        bool stale;
        lock (_gate)
        {
            scale = _xScale;
            stale = _xScaleTick == long.MinValue || Environment.TickCount64 - _xScaleTick > ScaleCacheMs;
        }
        if (stale)
        {
            scale = OperatingSystem.IsLinux() ? X11Displays.Scale() : 1.0;
            lock (_gate)
            {
                _xScale = scale;
                _xScaleTick = Environment.TickCount64;
            }
        }
        return scale == 1.0 ? new Point(x, y) : new Point((int)Math.Round(x * scale), (int)Math.Round(y * scale));
    }

    public ChannelReader<MouseEvent> Mouse => _mouse.Reader;

    public ChannelReader<KeyEvent> Keys => _keys.Reader;

    /// <summary>
    /// The Ctrl+C+C chord fired: two CLIPBOARD owner-change signals from the helper less than 300 ms apart (Core's
    /// <see cref="OwnerChangeChord"/>), none of them PopGuy's own write or helper Ctrl+C. Only while input is started (the
    /// signals only flow then, and only with a connected helper). Raised on the thread pool, never on the signal thread;
    /// a throwing subscriber is skipped. The fire carries both clipboard sequence numbers as the X11 backend does, meaning
    /// the value BEFORE each copy (a signal arrives after its copy, so the counter after the change minus one).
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

    private void OnClipboardOwnerChanged()
    {
        var now = Environment.TickCount64;
        OwnerChangeStep step;
        uint after;
        lock (_chordGate)
        {
            // PopGuy's own write already advanced the sequence in NotifyOwnClipboardWrite: its signal does not count again.
            if (_ownWrites.TryMatchSignal(now))
            {
                _chord.NotifyOwnWrite();
                after = Volatile.Read(ref _clipboardSeq);
            }
            else
            {
                after = (uint)Interlocked.Increment(ref _clipboardSeq);
            }
            // The signal carries the sequence after its copy; ChordMonitor wants the one before it (the restore is keyed
            // by it and the wait for the second copy starts from it).
            step = _chord.OnOwnerChange(now, unchecked(after - 1));
        }
        if (!step.Fired || Volatile.Read(ref _chordFired) is null) return;
        var arming = step.ArmingSequence;
        var second = step.SecondSequence;
        var stamp = unchecked((uint)now);
        _ = Task.Run(() =>
        {
            ChordFire fire;
            try
            {
                fire = new ChordFire(stamp, ForegroundApp.Snapshot(), null, false)
                {
                    ArmingSequence = arming,
                    SecondSequence = second,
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

    public void NotifyOwnClipboardWrite()
    {
        lock (_chordGate)
        {
            if (!_started) return;
            _ownWrites.Expect(Environment.TickCount64);
            // The write is certain once ownership is taken: the sequence ClipboardGuard reads next includes it.
            Interlocked.Increment(ref _clipboardSeq);
        }
    }

    public nint FocusedWindow()
    {
        ShellWindow? window;
        bool known;
        lock (_gate)
        {
            known = _focusKnown;
            window = _focus;
        }
        if (!known)
        {
            if (!OperatingSystem.IsLinux() || ShellHelper.State != ShellHelperState.Enabled) return 0;
            var reply = Wait(ShellHelper.GetFocusedWindowAsync(), RequestCapMs);
            if (reply is null) return 0;
            window = reply.Window;
            lock (_gate) Remember(window);
        }
        return MapWindow(window);
    }

    /// <summary>True when the helper described this window id lately (a native Wayland window has no X window to ask).</summary>
    internal bool KnowsWindow(nint window)
    {
        if (window == 0) return false;
        lock (_gate) return _seen.ContainsKey((ulong)(long)window);
    }

    private const int SeenCap = 16;
    private readonly Dictionary<ulong, ShellWindow> _seen = [];

    // Callers hold _gate. The windows the helper described lately (id to pid and class): ProcessInfo has no other source.
    private void Remember(ShellWindow? window)
    {
        if (window is null || window.Id == 0) return;
        if (!_seen.ContainsKey(window.Id) && _seen.Count >= SeenCap) _seen.Clear();
        _seen[window.Id] = window;
    }

    /// <summary>
    /// The process behind a window the helper described (the compositor's own pid for the window, which a client cannot
    /// choose); null for an unknown id. HasPtyChild follows the X11 rule.
    /// </summary>
    WindowProcessInfo? IWindowProcessInfo.ProcessInfo(nint window)
    {
        if (window == 0) return null;
        ShellWindow? known;
        lock (_gate) _seen.TryGetValue((ulong)(long)window, out known);
        if (known is null) return null;
        var pid = known.Pid > 0 ? (uint)known.Pid : 0u;
        var wmClass = string.IsNullOrEmpty(known.WmClass) ? null : known.WmClass;
        if (pid == 0) return new WindowProcessInfo(0, null, null, wmClass);
        var info = new WindowProcessInfo(pid, X11Backend.ReadComm(pid), X11Backend.ReadExe(pid), wmClass);
        return CaptureFallbackPolicy.HostsXtermTerminals(info.Comm) ? info : info with { HasPtyChild = X11Backend.HasPtyChild(pid) };
    }

    // The helper's id, except PopGuy's own windows: they map to an own XID so own-window checks compare XIDs.
    private static nint MapWindow(ShellWindow? window)
    {
        if (window is null) return 0;
        if (window.Pid == Environment.ProcessId) return OwnFocusedXid();
        return (nint)(long)window.Id;
    }

    private static nint OwnFocusedXid()
    {
        var own = X11Windows.All();
        if (own.Count == 0) return 0;
        var focus = X11.Run(d => X11.XGetInputFocus(d, out var f, out _) != 0 ? f : 0, 0);
        if (focus != 0 && X11Windows.IsOwn(focus)) return focus;
        foreach (var xid in own)
        {
            if (!X11Windows.IsHidden(xid)) return xid;
        }
        return 0;
    }

    public string? WindowTitle(nint window) => null;

    public nint TopAppWindow() => 0;

    /// <summary>
    /// Foreign targets only (own windows are activated by the X11 path). Hides PopGuy's focused window, so the shell hands
    /// the focus back, and waits up to 300 ms for a FocusChanged naming the target; false otherwise.
    /// </summary>
    public bool ActivateWindow(nint window)
    {
        if (window == 0 || X11Windows.IsOwn(window)) return false;
        var target = (ulong)(long)window;
        bool ownFocused;
        lock (_gate)
        {
            if (!_started) return false;
            if (_focusKnown && _focus is { } now && now.Id == target) return true;
            ownFocused = _focus is { } own && own.Pid == Environment.ProcessId;
        }
        if (ownFocused)
        {
            var xid = OwnFocusedXid();
            if (xid != 0) X11Windows.Hide(xid);
        }
        lock (_gate)
        {
            var deadline = Environment.TickCount64 + ActivateWaitMs;
            while (!(_focus is { } f && f.Id == target))
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0 || _stopped) return false;
                Monitor.Wait(_gate, (int)left);
            }
            return true;
        }
    }

    public PrimaryReadResult ReadPrimary(int maxBytes)
    {
        if (maxBytes <= 0 || !OperatingSystem.IsLinux() || ShellHelper.State != ShellHelperState.Enabled) return PrimaryReadResult.None;
        var reply = Wait(ShellHelper.ReadPrimaryAsync(), RequestCapMs);
        if (reply is null) return PrimaryReadResult.None;
        if (reply.TooLarge) return new PrimaryReadResult(null, true);
        if (string.IsNullOrEmpty(reply.Text)) return PrimaryReadResult.None;
        return System.Text.Encoding.UTF8.GetByteCount(reply.Text) > maxBytes ? new PrimaryReadResult(null, true) : new PrimaryReadResult(reply.Text, false);
    }

    public uint PrimarySequence() => Volatile.Read(ref _primarySeq);

    public uint ClipboardSequence() => Volatile.Read(ref _clipboardSeq);

    public bool SendKeys(KeyChord chord)
    {
        ShellKey key;
        switch (chord)
        {
            case KeyChord.CtrlC: key = ShellKey.CtrlC; break;
            case KeyChord.CtrlV: key = ShellKey.CtrlV; break;
            case KeyChord.CtrlShiftV: key = ShellKey.CtrlShiftV; break;
            default: return false;
        }
        if (!OperatingSystem.IsLinux() || ShellHelper.State != ShellHelperState.Enabled) return false;
        // Its copy changes the owner too: never the user's chord (the quiet period covers the owner change landing late).
        // The helper sends the keys only once the hotkey's modifiers are released (up to 1 s), so the period restarts
        // when it answers.
        if (chord == KeyChord.CtrlC) lock (_chordGate) _chord.NotifyOwnCopy(Environment.TickCount64);
        var sent = Wait(ShellHelper.SendKeysAsync(key), RequestCapMs);
        if (sent && chord == KeyChord.CtrlC) lock (_chordGate) _chord.NotifyOwnCopy(Environment.TickCount64);
        return sent;
    }

    // Unsupported on Wayland (no Enter key in the helper): Composer auto-submit and Enter-on-result are gaps.
    public bool ArmEnter(nint expected, nint target) => false;

    /// <summary>
    /// The xdg-desktop-portal Screenshot of the whole screen, cut to <paramref name="rectPx"/> (X pixels of the root
    /// window) here. The image is in physical pixels, so a rect is scaled by image size over root size when they differ
    /// (a fractional scale under XWayland). The portal's temp file is always deleted. Null on denial or any failure.
    /// </summary>
    public async Task<SoftwareBitmap?> ScreenshotArea(Rectangle rectPx)
    {
        var path = await Portal.ScreenshotAsync(CancellationToken.None).ConfigureAwait(false);
        if (path is null) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length > 256L * 1024 * 1024) return null;
            var png = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var root = ScreenCapture.VirtualScreen();
            ScreenCapture.PixelScale? scale = null;
            var decoded = ScreenCapture.TryDecodePngRegion(png, (width, height) =>
            {
                if (root.Width <= 0 || root.Height <= 0 || (root.Width == width && root.Height == height)) return rectPx;
                scale = new((double)width / root.Width, (double)height / root.Height);
                return scale.Apply(rectPx);
            }, out var rect, out var bgra);
            var bitmap = decoded ? ScreenCapture.CreateBitmap(bgra, rect.Width, rect.Height) : null;
            // The bitmap is in image pixels: a later crop by X pixels (the OCR overlay's selection) is scaled to them.
            if (bitmap is not null && scale is not null) ScreenCapture.SetScale(bitmap, scale);
            return bitmap;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// A hotkey press from the GlobalShortcuts portal (<see cref="GlobalHotKeys"/>): the id and nothing else, raised on the
    /// thread pool. Hotkeys work without the helper (a portal path, spike 2.4).
    /// </summary>
    public event Action<int>? HotkeyPressed;

    private GlobalHotKeys? _hotkeys;
    private volatile Action<string>? _log;
    private int _nextHotkeyId;

    /// <summary>
    /// Binds the key through the portal in the background (GNOME asks the user once for a new key): the id (more than 0), 0
    /// when it is known not to work (no keysym on every layout, too many hotkeys, no portal or app id), -1 when another
    /// hotkey here has it. A refusal that comes later is logged and the id never fires.
    /// </summary>
    public int RegisterHotkey(HotKeyModifiers modifiers, uint keyCode)
    {
        if (!OperatingSystem.IsLinux()) return 0;
        GlobalHotKeys hotkeys;
        lock (_gate)
        {
            if (_stopped) return 0;
            if (_hotkeys is null)
            {
                _hotkeys = new GlobalHotKeys(message => _log?.Invoke(message));
                _hotkeys.Pressed += id => HotkeyPressed?.Invoke(id);
            }
            hotkeys = _hotkeys;
        }
        var id = Interlocked.Increment(ref _nextHotkeyId);
        var error = hotkeys.Register(id, (ShortcutModifiers)(uint)modifiers, keyCode);
        return error == 0 ? id : error == GlobalHotKeys.ErrorAlreadyRegistered ? -1 : 0;
    }

    public void UnregisterHotkey(int id)
    {
        GlobalHotKeys? hotkeys;
        lock (_gate) hotkeys = _hotkeys;
        if (OperatingSystem.IsLinux()) hotkeys?.Unregister(id);
    }

    // Sync-over-async on the thread pool (no sync context), capped: the default result when it takes longer or fails.
    private static T? Wait<T>(Task<T> task, int capMs)
    {
        try
        {
            return task.Wait(capMs) ? task.Result : default;
        }
        catch (Exception e) when (e is AggregateException or OperationCanceledException)
        {
            return default;
        }
    }
}
