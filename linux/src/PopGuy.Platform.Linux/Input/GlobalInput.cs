using System.Threading.Channels;
using PopGuy.Platform.Session;

namespace PopGuy.Platform.Input;

/// <summary>
/// A key press or release. Only the keys PopGuy watches (every modifier, C, Esc, the navigation keys, A pressed while
/// Ctrl is down, and a swallowed Enter) carry their codes, as Windows virtual-key codes; any other key arrives as
/// <see cref="OtherKey"/> with no code, so the stream never holds what the user types (passwords), yet still breaks a
/// double tap. Same shape as the Windows type.
/// </summary>
/// <param name="VirtualKey">The Windows virtual-key code (sided modifiers: VK_LCONTROL...), or <see cref="OtherKey"/>.</param>
/// <param name="ScanCode">Always 0 on Linux (nothing needs it).</param>
/// <param name="IsKeyDown">A press, else a release.</param>
/// <param name="Timestamp">The X server time in milliseconds (wraps after 49.7 days); consistent between events only.</param>
/// <param name="Injected">The event came from the XTEST device: PopGuy's own keys or another tool's (xdotool, a remote-control tool).</param>
/// <param name="IsPopGuyMarker">The event is injected and PopGuy announced it (<c>X11Backend.OwnSyntheticKeys</c>): PopGuy synthesized it.</param>
/// <param name="ClipboardSequence">On a C press while Ctrl is down only: the clipboard sequence before the app copies. Null on every other event.</param>
/// <param name="Swallowed">An Enter press or release kept from the foreground app (<see cref="GlobalInput.SwallowEnterFor"/>).</param>
public readonly record struct KeyEvent(
    uint VirtualKey, uint ScanCode, bool IsKeyDown, uint Timestamp, bool Injected, bool IsPopGuyMarker, uint? ClipboardSequence,
    bool Swallowed = false)
{
    /// <summary>The <see cref="VirtualKey"/> of a key PopGuy does not watch (no real key has code 0).</summary>
    public const uint OtherKey = 0;

    public bool IsKeyUp => !IsKeyDown;

    /// <summary>A key PopGuy does not watch: its code was not published.</summary>
    public bool IsOtherKey => VirtualKey == OtherKey;
}

/// <summary>What a <see cref="MouseEvent"/> is. Raw input delivers no double-clicks, only each press and release.</summary>
public enum MouseEventKind
{
    Move,
    LeftDown,
    LeftUp,
    RightDown,
    RightUp,
    MiddleDown,
    MiddleUp,
    XDown,
    XUp,
    Wheel,
    HorizontalWheel,
}

/// <summary>A global mouse event.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="X">The pointer's x in screen pixels.</param>
/// <param name="Y">The pointer's y in screen pixels.</param>
/// <param name="WheelDelta">For the wheel kinds: the signed distance (120 per notch; horizontal: positive = right), else 0.</param>
/// <param name="XButton">For <see cref="MouseEventKind.XDown"/> and <see cref="MouseEventKind.XUp"/>: 1 (back) or 2 (forward), else 0.</param>
/// <param name="Timestamp">The X server time in milliseconds.</param>
/// <param name="Injected">The event came from the XTEST pointer device.</param>
/// <param name="IsPopGuyMarker">Always false: PopGuy does not synthesize mouse events.</param>
/// <param name="ClickCount">For left down/up: the place in a series of quick presses at one spot (1, 2 = double-click, 3 = triple-click...), else 0.</param>
public readonly record struct MouseEvent(
    MouseEventKind Kind, int X, int Y, int WheelDelta, int XButton, uint Timestamp, bool Injected, bool IsPopGuyMarker, int ClickCount);

/// <summary>
/// Global keyboard and mouse input, same public API as the Windows type, fed by <see cref="LinuxSession.Backend"/> (the
/// X11 backend reads XInput2 raw events on its own thread). This type never branches on the session: a backend without
/// global input (GNOME Wayland until 13.2) simply delivers nothing and refuses <see cref="ArmEnterFor"/>.
/// <para>
/// Security: the key stream is the shape of a keylogger, so only the keys PopGuy watches carry their code and no key is
/// logged or kept (see <see cref="KeyEvent"/>). The channels are bounded (256) and drop their oldest event.
/// </para>
/// <para>
/// Threading: every member may be called from any thread. The backend input is started by the constructor and ended,
/// for good, by <see cref="Dispose"/>, which also completes the channels.
/// </para>
/// </summary>
public sealed class GlobalInput : IDisposable
{
    /// <summary>Kept for API parity with Windows (ERROR_HOTKEY_ALREADY_REGISTERED).</summary>
    public const int ErrorAlreadyRegistered = 1409;

    private readonly Channel<int> _hotKeys = Channel.CreateBounded<int>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true,
        AllowSynchronousContinuations = false,
    });

    private readonly ISessionBackend _backend = LinuxSession.Backend;
    private int _disposed;

    public GlobalInput(Action<string>? log = null, bool includeMouseMoves = false) =>
        _backend.StartInput(includeMouseMoves, log);

    /// <summary>Key presses and releases (see <see cref="KeyEvent"/>).</summary>
    public ChannelReader<KeyEvent> Keys => _backend.Keys;

    /// <summary>Mouse events.</summary>
    public ChannelReader<MouseEvent> Mouse => _backend.Mouse;

    /// <summary>The id of each registered hotkey press (fed by the hotkey task, 13.3).</summary>
    public ChannelReader<int> HotKeys => _hotKeys.Reader;

    /// <summary>
    /// While this window (not 0) is the focused window, an Enter press with no modifier held is kept from it and published
    /// as VK_RETURN, and so is its release. Any other window gets Enter as usual. Any other key typed in that window
    /// disarms it, and so does a 30 s timeout. 0 = off. Set with <see cref="ArmEnterFor"/>. Always 0 where the backend
    /// cannot grab Enter (GNOME Wayland).
    /// </summary>
    public nint SwallowEnterFor => _backend.SwallowEnterFor;

    /// <summary>Sets <see cref="SwallowEnterFor"/> to <paramref name="target"/> only if it is still <paramref name="expected"/>; false otherwise, or when the backend cannot.</summary>
    public bool ArmEnterFor(nint expected, nint target) => _backend.ArmEnter(expected, target);

    /// <summary>Whether the user holds the modifier <paramref name="virtualKey"/> (sided or generic Windows virtual key); PopGuy's own synthetic keys do not count. False for any other key.</summary>
    public bool IsUserKeyDown(uint virtualKey) => _backend.IsUserKeyDown(virtualKey);

    /// <summary>Registers a global hotkey through the backend; 0 when it could not (the hotkey task, 13.3, defines the key code).</summary>
    public int Register(HotKeyModifiers modifiers, uint virtualKey) => _backend.RegisterHotkey(modifiers, virtualKey);

    /// <summary>Removes the hotkey <paramref name="id"/> (the hotkey task, 13.3).</summary>
    public void Unregister(int id)
    {
    }

    /// <summary>Ends the backend input, releases any Enter grab and completes the channels.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _backend.StopInput();
        _hotKeys.Writer.TryComplete();
    }
}
