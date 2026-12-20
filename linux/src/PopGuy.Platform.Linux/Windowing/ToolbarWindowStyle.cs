using System.Drawing;
using PopGuy.Platform.Interop;
using PopGuy.Platform.Session;

namespace PopGuy.Platform.Windowing;

/// <summary>An activation or focus message one of the toolbar's windows received. X11 has none to report, see <see cref="ToolbarWindowStyle.SubclassNoActivate"/>.</summary>
/// <param name="Hwnd">The window that received it.</param>
/// <param name="ClassName">The window's class, for telling the windows apart in a log.</param>
/// <param name="Message">The message name.</param>
/// <param name="Detail">What happened.</param>
public readonly record struct ToolbarWindowMessage(nint Hwnd, string ClassName, string Message, string Detail);

/// <summary>
/// The floating toolbar's window on Linux: an above, skip-taskbar utility X window that never takes the focus from the
/// app whose text is selected. Same public API as the Windows type; a handle is the window's XID (<c>nint</c>), points
/// and rects are X pixels (physical, the positioning space of <see cref="MonitorInfo"/>). PopGuy's own windows are X
/// windows in both sessions (XWayland on GNOME), so everything on an own window is X11 and does not depend on the
/// session; only a foreign window (the source app) is handed to <see cref="LinuxSession.Backend"/>.
/// <para>
/// Order for the App: <see cref="Apply"/> before the first show (the EWMH state and hints are read at map), the first show
/// is <c>AppWindow.Show(activateWindow: false)</c>, never <c>Window.Activate()</c>. Text input (a prompt box) is the one
/// time the window takes the focus: <see cref="AllowActivation"/> true turns WM_HINTS input on and
/// <see cref="SetForeground"/> activates it (pager-style, no focus-stealing check); <see cref="AllowActivation"/> false
/// and <see cref="HandBackForeground"/> give it back. Threading: the window's (UI) thread for what changes the window; the
/// reads from any thread. No call throws: a failed X request or a missing X server gives false or a default.
/// </para>
/// </summary>
public static class ToolbarWindowStyle
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<nint, ToolbarState> Toolbars = [];

    /// <summary>
    /// The window recipe (<see cref="X11Windows.ApplyRecipe"/>): _NET_WM_STATE above + skip-taskbar + skip-pager,
    /// _NET_WM_WINDOW_TYPE_UTILITY, no decorations, a kept position, and focus refused (WM_HINTS input False, no
    /// WM_TAKE_FOCUS). Rounded corners and the transparent backdrop are the window's own (ARGB visual, transparent root),
    /// not a window-manager attribute. The window becomes one of PopGuy's own. False when the window is gone.
    /// </summary>
    public static bool Apply(nint hwnd) => X11Windows.ApplyRecipe(hwnd);

    /// <summary>Moves and sizes the window without activating it and raises it. False when the window is gone.</summary>
    public static bool SetBounds(nint hwnd, Rectangle bounds) =>
        X11Windows.MoveResize(hwnd, bounds.X, bounds.Y, bounds.Width, bounds.Height, move: true, resize: true);

    /// <summary>Moves the window's top-left corner to (<paramref name="x"/>, <paramref name="y"/>) without activating it.</summary>
    public static bool Move(nint hwnd, int x, int y) => X11Windows.MoveResize(hwnd, x, y, 0, 0, move: true, resize: false);

    /// <summary>Sizes the window, its top-left corner fixed, without activating it.</summary>
    public static bool Resize(nint hwnd, int width, int height) =>
        X11Windows.MoveResize(hwnd, 0, 0, width, height, move: false, resize: true);

    /// <summary>The window's frame (the client rectangle grown by _NET_FRAME_EXTENTS) in root coordinates; empty when it cannot be read.</summary>
    public static Rectangle WindowRect(nint hwnd)
    {
        if (X11Windows.ClientRect(hwnd) is not { } client) return Rectangle.Empty;
        var (left, right, top, bottom) = X11Windows.FrameExtents(hwnd);
        return new Rectangle(client.X - left, client.Y - top, client.Width + left + right, client.Height + top + bottom);
    }

    /// <summary>How much larger the window is than its client area (_NET_FRAME_EXTENTS: left + right, top + bottom); empty when it cannot be read.</summary>
    public static Size FrameExtent(nint hwnd)
    {
        if (X11Windows.ClientRect(hwnd) is null) return Size.Empty;
        var (left, right, top, bottom) = X11Windows.FrameExtents(hwnd);
        return new Size(Math.Max(0, left + right), Math.Max(0, top + bottom));
    }

    /// <summary>False once the window is destroyed. Under GNOME Wayland a window the helper described (a native Wayland window has no X window) counts as alive; the foreground guard catches one that closed.</summary>
    public static bool IsAlive(nint hwnd) =>
        (LinuxSession.Backend is ShellBackend shell && shell.KnowsWindow(hwnd))
        || ((hwnd = X11Windows.Real(hwnd)) != 0 && X11.Run(d => X11.Exists(d, hwnd, out _), false));

    /// <summary>The focused window's id; 0 when none. Under GNOME Wayland the backend maps PopGuy's own pid to its own XID.</summary>
    public static nint ForegroundWindow() => LinuxSession.Backend.FocusedWindow();

    /// <summary>The id of the process that owns <paramref name="hwnd"/> as the X server reports it (XRes, not the forgeable _NET_WM_PID); 0 when unknown or the window is gone.</summary>
    public static uint ProcessIdOf(nint hwnd) => (hwnd = X11Windows.Real(hwnd)) == 0 ? 0 : X11.Run(d =>
        X11.VerifiedPid(d, hwnd), 0u);

    /// <summary><paramref name="window"/> is the toolbar or one of the windows it owns (a popup registered through <see cref="PopupWindows.Prepare"/>).</summary>
    public static bool IsToolbarOrOwned(nint window, nint toolbar) =>
        (window = X11Windows.Real(window)) != 0 && (toolbar = X11Windows.Real(toolbar)) != 0 && (window == toolbar || X11Windows.OwnerOf(window) == toolbar);

    /// <summary>
    /// The window under <paramref name="point"/> is the toolbar or one of its popups: the top-level window the X server
    /// finds at that screen point is the one of the toolbar or of a window it owns. Any thread.
    /// </summary>
    public static bool IsToolbarOrOwnedAt(Point point, nint toolbar)
    {
        if ((toolbar = X11Windows.Real(toolbar)) == 0) return false;
        var owned = X11Windows.OwnedBy(toolbar);
        if (owned.Count == 0) return false;
        return X11.Run(d =>
        {
            var root = X11.Root(d);
            if (X11.XTranslateCoordinates(d, root, root, point.X, point.Y, out _, out _, out var child) == 0 || child == 0) return false;
            foreach (var window in owned)
            {
                if (X11.Exists(d, window, out var mapped) && mapped && X11.TopLevel(d, window) == child) return true;
            }
            return false;
        }, false);
    }

    /// <summary>The focused window is the toolbar or one of the windows it owns: a press made it the foreground.</summary>
    public static bool IsToolbarOrOwnedForeground(nint toolbar) => IsToolbarOrOwned(ForegroundWindow(), toolbar);

    /// <summary>The focused window to hand back to later: the current one, unless it is the toolbar or one of its windows (then 0: keep what was remembered before).</summary>
    public static nint RememberForeground(nint toolbar)
    {
        var foreground = ForegroundWindow();
        return foreground != 0 && !IsToolbarOrOwned(foreground, toolbar) ? foreground : 0;
    }

    /// <summary>
    /// Gives the focus back to <paramref name="source"/> (a foreign window, through <see cref="LinuxSession.Backend"/>)
    /// when the toolbar or one of its windows has it. True only when it handed back.
    /// </summary>
    public static bool HandBackForeground(nint toolbar, nint source) =>
        source != 0 && IsToolbarOrOwnedForeground(toolbar) && SetForeground(source);

    /// <summary>
    /// Gives the focus to <paramref name="window"/> when it still exists. A PopGuy-owned window (prompt box, Composer, emoji
    /// picker, follow-up) is activated pager-style on its X window in both sessions (true when the request was sent: the
    /// focus follows within a few ms); a foreign window goes through <see cref="LinuxSession.Backend"/>
    /// (<c>ActivateWindow</c>). False when the window is gone or the activation did not succeed.
    /// </summary>
    public static bool SetForeground(nint window)
    {
        if (!IsAlive(window)) return false;
        return X11Windows.IsOwn(window) ? X11Windows.ActivateAsPager(window) : LinuxSession.Backend.ActivateWindow(window);
    }

    /// <summary>
    /// The lever for when <see cref="SetForeground"/> did not take. Pager activation already bypasses the focus-stealing
    /// check, so on an own window this repeats it and, when the window is still not the focused one a few ms later, sets the
    /// X input focus on it directly. A foreign window is the same as <see cref="SetForeground"/>. False when the window is gone.
    /// </summary>
    public static bool ForceForeground(nint hwnd)
    {
        hwnd = X11Windows.Real(hwnd);
        if (!IsAlive(hwnd)) return false;
        if (!X11Windows.IsOwn(hwnd)) return LinuxSession.Backend.ActivateWindow(hwnd);
        var sent = X11Windows.ActivateAsPager(hwnd);
        for (var i = 0; i < 3 && sent; i++)
        {
            Thread.Sleep(10);
            if (ForegroundWindow() == hwnd) return true;
        }
        return X11Windows.SetInputFocus(hwnd) || sent;
    }

    /// <summary>
    /// Nothing to unlock on Linux: no window manager restricts a process from taking the focus for another one's window
    /// (the activation is requested for the window, not by the process). True.
    /// </summary>
    public static bool AllowForegroundFor(uint processId) => true;

    /// <summary>
    /// Lets the toolbar be activated (text input: WM_HINTS input True) or stops it again (False), and records it for
    /// <see cref="IsActivationAllowed"/>. Unlike Windows, a click does not turn it on by itself: the App calls this, then
    /// <see cref="SetForeground"/>. False when the window is gone.
    /// </summary>
    public static bool AllowActivation(nint hwnd, bool allow)
    {
        lock (Gate)
        {
            var key = Key(hwnd);
            if (!Toolbars.TryGetValue(key, out var state)) Toolbars[key] = state = new ToolbarState();
            state.AllowActivation = allow;
        }
        return X11Windows.SetInput(hwnd, allow);
    }

    /// <summary>Whether text input has activation on (<see cref="AllowActivation"/>).</summary>
    public static bool IsActivationAllowed(nint toolbar)
    {
        lock (Gate) return Toolbars.TryGetValue(Key(toolbar), out var state) && state.AllowActivation;
    }

    /// <summary>
    /// The part of the toolbar that is the prompt box, in X pixels relative to the window's top-left corner (the window
    /// has no frame). Recorded for the App and the probes. It does not shape the input region: with input off the window
    /// manager never focuses the window on a click, and shaping the input to the prompt would let clicks on the other
    /// buttons fall through to the windows below. <see cref="Rectangle.Empty"/> = nowhere. Any thread.
    /// </summary>
    public static void SetActivationRegion(nint toolbar, Rectangle clientRegion)
    {
        lock (Gate)
        {
            var key = Key(toolbar);
            if (!Toolbars.TryGetValue(key, out var state)) Toolbars[key] = state = new ToolbarState();
            state.ActivationRegion = clientRegion;
        }
    }

    /// <summary>
    /// The primary mouse button is down now: button 1 in the pointer's button mask, which is the logical primary button
    /// (the left one, or the right one when the buttons are swapped). Read from the server, so it holds when the pointer
    /// is outside every window of this process. Any thread.
    /// </summary>
    public static bool IsPrimaryButtonDown()
    {
        const uint button1Mask = 1 << 8;
        return X11.Run(d =>
        {
            X11.XQueryPointer(d, X11.Root(d), out _, out _, out _, out _, out _, out _, out var mask);
            return (mask & button1Mask) != 0;
        }, false);
    }

    /// <summary>
    /// LINUX-PERMANENT: a no-op returning 0. Windows subclasses the toolbar's window procedure to answer
    /// WM_MOUSEACTIVATE; X11 has no such message. The focus policy is WM_HINTS input (<see cref="AllowActivation"/>), and
    /// the activation region is recorded by <see cref="SetActivationRegion"/>. <paramref name="onMessage"/> is never called.
    /// </summary>
    public static int SubclassNoActivate(nint toolbar, Action<ToolbarWindowMessage>? onMessage) => 0;

    /// <summary>The pointer's position in X pixels.</summary>
    public static Point CursorPosition() => LinuxSession.Backend.PointerPosition();

    /// <summary>The effective DPI of the monitor under <paramref name="point"/> (or the nearest one); 96 when unreadable.</summary>
    public static uint DpiAt(Point point) => MonitorInfo.Dpi(point);

    /// <summary>The work area of the monitor under <paramref name="point"/> (or the nearest one); empty when unreadable.</summary>
    public static Rectangle MonitorWorkArea(Point point) => MonitorInfo.WorkArea(point);

    // The XID once the window exists, else the raw (pseudo) handle.
    private static nint Key(nint hwnd)
    {
        var real = X11Windows.Real(hwnd);
        return real != 0 ? real : hwnd;
    }

    /// <summary>Drops the toolbar's recorded state when its window is destroyed (called by <see cref="X11Windows.Forget"/>).</summary>
    internal static void Forget(nint xid)
    {
        lock (Gate) Toolbars.Remove(xid);
    }

    private sealed class ToolbarState
    {
        public bool AllowActivation { get; set; }

        public Rectangle ActivationRegion { get; set; }
    }
}
