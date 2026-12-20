using System.Text;
using PopGuy.Platform.Interop;

namespace PopGuy.Platform.Windowing;

/// <summary>
/// PopGuy's own X windows (the toolbar, its popups, the prompt box, Composer, emoji picker, follow-up): the registry of
/// their XIDs and the X-side recipe shared by <see cref="ToolbarWindowStyle"/> and <see cref="PopupWindows"/>. PopGuy's
/// windows are X windows in both sessions (XWayland on GNOME). Every call returns false or a default when the window is
/// gone or no X server answers; none throws. Any thread.
/// <para>
/// Hiding (spike 2.2, decisions.md): Uno's own hide does nothing on X11, so a reused window is hidden through X. On
/// XWayland the prompt-box hand-back is <c>XUnmapWindow</c> + <c>XMapWindow</c> (focus returns to the source in 6 to 8 ms);
/// a click-only dismissal is moved off-screen and kept mapped (an unmap/map cycle without a prompt breaks the second show).
/// On plain Xorg every hide is <c>XWithdrawWindow</c> + map (Uno needs a repaint nudge after the map: the caller's job).
/// </para>
/// </summary>
public static unsafe class X11Windows
{
    private const nint NetWmStateRemove = 0, NetWmStateAdd = 1, SourceApplication = 1, SourcePager = 2;
    private const nint MwmHintsDecorations = 1 << 1;
    private const nint XaWmSizeHints = 41;
    private const int OffScreenCoordinate = -20000;
    private const int RevertToParent = 2;

    private enum HideKind { None, OffScreen, Unmapped }

    private sealed class State(nint owner)
    {
        public nint Owner { get; } = owner;
        public HideKind Hidden { get; set; }
        public int SavedX { get; set; } = int.MinValue;
        public int SavedY { get; set; }
        public bool Input { get; set; }
        public bool Activated { get; set; }
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<nint, State> Windows = [];
    private static bool? _xwayland;

    // ---- Handles ----

    /// <summary>
    /// The head's handle lookup: a window's handle can be a pseudo handle while Uno has not created its X window (the shared
    /// App reads <c>Hwnd</c> once, in the window's constructor); this maps it to the XID, 0 while there is none, and any
    /// other handle (an XID, a foreign window) to itself. Null on a head without pseudo handles.
    /// </summary>
    public static Func<nint, nint>? Resolver { get; set; }

    private static readonly HashSet<nint> Pending = [];
    private static readonly Dictionary<nint, ((int X, int Y)? Move, (int Width, int Height)? Size)> PendingBounds = [];

    /// <summary>
    /// The XID a handle stands for (0 while its X window does not exist). The first time a pseudo handle resolves, the
    /// recipe asked for before that is applied (the window is mapped by then: the spike's "styled-after-map" path).
    /// </summary>
    public static nint Real(nint handle)
    {
        var resolver = Resolver;
        if (resolver is null || handle == 0) return handle;
        var xid = resolver(handle);
        if (xid == 0 || xid == handle) return xid;
        bool pending;
        lock (Gate) pending = Pending.Remove(handle);
        if (pending) ApplyRecipe(xid);
        ((int X, int Y)? Move, (int Width, int Height)? Size) bounds = default;
        bool hasBounds;
        lock (Gate)
        {
            hasBounds = PendingBounds.TryGetValue(handle, out bounds);
            if (hasBounds) PendingBounds.Remove(handle);
        }
        if (hasBounds)
        {
            MoveResize(xid, bounds.Move?.X ?? 0, bounds.Move?.Y ?? 0, bounds.Size?.Width ?? 0, bounds.Size?.Height ?? 0,
                bounds.Move is not null, bounds.Size is not null);
        }
        return xid;
    }

    // ---- Registry ----

    /// <summary>Records <paramref name="xid"/> as one of PopGuy's own windows.</summary>
    public static void Register(nint xid) => Track(Real(xid), Real(xid));

    /// <summary>Records <paramref name="xid"/> as a window owned by <paramref name="owner"/> (a popup of the toolbar).</summary>
    public static void RegisterOwned(nint owner, nint xid)
    {
        owner = Real(owner);
        xid = Real(xid);
        Track(owner == 0 ? xid : owner, xid);
    }

    /// <summary>Forgets a window that is destroyed.</summary>
    public static void Forget(nint xid)
    {
        xid = Real(xid);
        lock (Gate) Windows.Remove(xid);
        ToolbarWindowStyle.Forget(xid);
    }

    /// <summary>The window is one of PopGuy's own (or a popup of one).</summary>
    public static bool IsOwn(nint xid)
    {
        xid = Real(xid);
        lock (Gate) return xid != 0 && Windows.ContainsKey(xid);
    }

    /// <summary>The owner of an own window (itself for a top-level one); 0 when the window is not PopGuy's.</summary>
    public static nint OwnerOf(nint xid)
    {
        xid = Real(xid);
        lock (Gate) return Windows.TryGetValue(xid, out var state) ? state.Owner : 0;
    }

    /// <summary><paramref name="owner"/> and every window registered as owned by it.</summary>
    public static IReadOnlyList<nint> OwnedBy(nint owner)
    {
        owner = Real(owner);
        lock (Gate) return [.. Windows.Where(w => w.Key == owner || w.Value.Owner == owner).Select(w => w.Key)];
    }

    /// <summary>Every registered window (ShellBackend maps PopGuy's own pid to one of them).</summary>
    public static IReadOnlyList<nint> All()
    {
        lock (Gate) return [.. Windows.Keys];
    }

    /// <summary>Whether <see cref="Hide"/> hid the window and <see cref="Show"/> has not shown it again.</summary>
    public static bool IsHidden(nint xid)
    {
        xid = Real(xid);
        lock (Gate) return Windows.TryGetValue(xid, out var state) && state.Hidden != HideKind.None;
    }

    // ---- The window recipe ----

    /// <summary>
    /// The recipe applied before every map: no decorations (_MOTIF_WM_HINTS), _NET_WM_WINDOW_TYPE_UTILITY, a kept position
    /// (WM_NORMAL_HINTS USPosition | PPosition), _NET_WM_STATE above + skip-taskbar + skip-pager, and focus refused
    /// (WM_HINTS input False, no WM_TAKE_FOCUS). Not override-redirect: Uno resets the geometry of a re-mapped
    /// override-redirect window.
    /// </summary>
    public static bool ApplyRecipe(nint handle)
    {
        var xid = Real(handle);
        if (xid == 0)
        {
            // A pseudo handle whose X window Uno has not created yet (before the first show): styled once it exists (Real).
            if (handle == 0 || Resolver is null) return false;
            lock (Gate) Pending.Add(handle);
            return true;
        }
        Register(xid);
        var ok = X11.Run(d => StyleOn(d, xid) && SetInputOn(d, xid, false), false);
        if (ok) SetInputState(xid, false);
        return ok;
    }

    /// <summary>ICCCM "Passive" (input True: the window manager may focus it) or "No Input" (False); WM_TAKE_FOCUS stays out.</summary>
    public static bool SetInput(nint xid, bool input)
    {
        xid = Real(xid);
        if (xid == 0) return false;
        var ok = X11.Run(d => SetInputOn(d, xid, input), false);
        if (ok) SetInputState(xid, input);
        return ok;
    }

    /// <summary>
    /// Pager-style activation (_NET_ACTIVE_WINDOW, source indication 2, the server's time): window managers honour it
    /// without a focus-stealing check. True when the request was sent; the focus follows asynchronously.
    /// </summary>
    public static bool ActivateAsPager(nint xid)
    {
        xid = Real(xid);
        if (xid == 0) return false;
        var sent = X11.Run(d =>
        {
            if (!X11.Exists(d, xid, out _)) return false;
            X11.SendToRoot(d, xid, X11.Atom(d, "_NET_ACTIVE_WINDOW"), SourcePager, X11.ServerTime(d));
            X11.XFlush(d);
            return true;
        }, false);
        if (sent) MarkActivated(xid);
        return sent;
    }

    /// <summary><c>XSetInputFocus</c> on a mapped window: the lever when the pager request did not move the focus.</summary>
    public static bool SetInputFocus(nint xid) => (xid = Real(xid)) != 0 && X11.Run(d =>
    {
        if (!X11.Exists(d, xid, out var mapped) || !mapped) return false;
        X11.XSetInputFocus(d, xid, RevertToParent, 0);
        return true;
    }, false);

    // ---- Hide and show ----

    /// <summary>
    /// Hides a window that stays alive for reuse: unmapped (withdrawn on Xorg) after the prompt box was activated or on
    /// Xorg, otherwise moved off-screen and kept mapped (click-only dismissal under XWayland).
    /// </summary>
    public static bool Hide(nint xid)
    {
        xid = Real(xid);
        if (xid == 0) return false;
        var xwayland = IsXWayland();
        bool activated;
        lock (Gate)
        {
            // Already hidden: a second Hide must not overwrite the saved position with the off-screen coordinates.
            if (Windows.TryGetValue(xid, out var current) && current.Hidden != HideKind.None) return true;
            activated = current is not null && current.Activated;
        }
        var kind = !xwayland || activated ? HideKind.Unmapped : HideKind.OffScreen;
        var hidden = X11.TryRun(d =>
        {
            if (!X11.Exists(d, xid, out _)) return false;
            if (kind == HideKind.Unmapped)
            {
                if (xwayland) X11.XUnmapWindow(d, xid);
                else X11.XWithdrawWindow(d, xid, X11.XDefaultScreen(d));
            }
            else
            {
                if (X11.XTranslateCoordinates(d, xid, X11.Root(d), 0, 0, out var x, out var y, out _) != 0) Save(xid, x, y);
                X11.XMoveWindow(d, xid, OffScreenCoordinate, OffScreenCoordinate);
                // Mutter keeps an X window inside the work area, so the move alone leaves the toolbar showing in the
                // top-left corner: fully transparent while hidden (cleared again in Show).
                X11.SetLongs(d, xid, X11.Atom(d, "_NET_WM_WINDOW_OPACITY"), X11.XaCardinal, [0]);
            }
            return true;
        }, out var ok, out var error) && ok && error == 0;
        if (!hidden) return false;
        lock (Gate)
        {
            if (Windows.TryGetValue(xid, out var state))
            {
                state.Hidden = kind;
                state.Activated = false;
            }
        }
        return true;
    }

    /// <summary>
    /// Shows a window <see cref="Hide"/> hid: back to its saved position (off-screen hide), or the recipe again and a map
    /// (the window manager drops _NET_WM_STATE when a window is withdrawn). False when the window was not hidden by
    /// <see cref="Hide"/> or is gone.
    /// </summary>
    public static bool Show(nint xid)
    {
        xid = Real(xid);
        State? state;
        lock (Gate) Windows.TryGetValue(xid, out state);
        if (state is null || state.Hidden == HideKind.None) return false;
        var kind = state.Hidden;
        var input = state.Input;
        var shown = X11.Run(d =>
        {
            if (!X11.Exists(d, xid, out _)) return false;
            if (kind == HideKind.OffScreen)
            {
                if (state.SavedX != int.MinValue) X11.XMoveWindow(d, xid, state.SavedX, state.SavedY);
                X11.XDeleteProperty(d, xid, X11.Atom(d, "_NET_WM_WINDOW_OPACITY"));
            }
            else
            {
                StyleOn(d, xid);
                SetInputOn(d, xid, input);
                X11.XMapWindow(d, xid);
            }
            X11.XFlush(d);
            return true;
        }, false);
        if (shown) lock (Gate) state.Hidden = HideKind.None;
        return shown;
    }

    // ---- Geometry ----

    /// <summary>
    /// Moves and/or sizes the window (X px). While it is hidden off-screen the new position is only remembered for
    /// <see cref="Show"/>; its size still changes.
    /// </summary>
    public static bool MoveResize(nint xid, int x, int y, int width, int height, bool move, bool resize)
    {
        var handle = xid;
        xid = Real(xid);
        if (xid == 0 && handle != 0 && Resolver is not null && !(resize && (width <= 0 || height <= 0)))
        {
            // The X window does not exist yet (pseudo handle): the bounds are applied when it does (Real).
            lock (Gate)
            {
                PendingBounds.TryGetValue(handle, out var p);
                PendingBounds[handle] = (move ? (x, y) : p.Move, resize ? (width, height) : p.Size);
            }
            return true;
        }
        if (xid == 0 || (resize && (width <= 0 || height <= 0))) return false;
        bool offScreen;
        lock (Gate)
        {
            offScreen = Windows.TryGetValue(xid, out var state) && state.Hidden == HideKind.OffScreen;
            if (offScreen && move && state is not null)
            {
                state.SavedX = x;
                state.SavedY = y;
            }
        }
        return X11.Run(d =>
        {
            if (!X11.Exists(d, xid, out var mapped)) return false;
            if (move) KeepPositionOn(d, xid);
            var place = move && !offScreen;
            if (place && resize) X11.XMoveResizeWindow(d, xid, x, y, (uint)width, (uint)height);
            else if (place) X11.XMoveWindow(d, xid, x, y);
            else if (resize) X11.XResizeWindow(d, xid, (uint)width, (uint)height);
            if (resize && move && mapped) X11.XRaiseWindow(d, xid);
            X11.XFlush(d);
            return true;
        }, false);
    }

    /// <summary>The client rectangle in root coordinates (X px); null when unreadable.</summary>
    public static (int X, int Y, int Width, int Height)? ClientRect(nint xid) => (xid = Real(xid)) == 0 ? null :
        X11.Run<(int, int, int, int)?>(d =>
        {
            if (X11.XGetGeometry(d, xid, out var root, out _, out _, out var w, out var h, out _, out _) == 0) return null;
            if (X11.XTranslateCoordinates(d, xid, root, 0, 0, out var x, out var y, out _) == 0) return null;
            return (x, y, (int)w, (int)h);
        }, null);

    /// <summary>_NET_FRAME_EXTENTS (left, right, top, bottom); zeros when the window manager sets none.</summary>
    public static (int Left, int Right, int Top, int Bottom) FrameExtents(nint xid) => (xid = Real(xid)) == 0 ? default :
        X11.Run(d =>
        {
            var v = X11.GetLongs(d, xid, X11.Atom(d, "_NET_FRAME_EXTENTS"), X11.XaCardinal);
            return v is { Length: >= 4 } ? ((int)v[0], (int)v[1], (int)v[2], (int)v[3]) : default;
        }, default((int, int, int, int)));

    // ---- Switchers and theme ----

    /// <summary>Adds or removes _NET_WM_STATE skip-taskbar and skip-pager (AppWindow.IsShownInSwitchers).</summary>
    public static bool SetSkipSwitchers(nint xid, bool skip) => (xid = Real(xid)) != 0 && X11.Run(d =>
    {
        if (!X11.Exists(d, xid, out var mapped)) return false;
        nint[] atoms = [X11.Atom(d, "_NET_WM_STATE_SKIP_TASKBAR"), X11.Atom(d, "_NET_WM_STATE_SKIP_PAGER")];
        var state = X11.Atom(d, "_NET_WM_STATE");
        if (mapped)
        {
            var action = skip ? NetWmStateAdd : NetWmStateRemove;
            X11.SendToRoot(d, xid, state, action, atoms[0], atoms[1], SourceApplication);
        }
        else
        {
            var current = X11.GetLongs(d, xid, state, X11.XaAtom) ?? [];
            X11.SetLongs(d, xid, state, X11.XaAtom, skip ? current.Union(atoms).ToArray() : current.Except(atoms).ToArray());
        }
        return true;
    }, false);

    /// <summary>
    /// _GTK_THEME_VARIANT ("dark" or "light"; null removes it): the title bar theme the window manager draws for the
    /// window (Mutter honours it). The AppWindow title bar theme on Linux.
    /// </summary>
    public static bool SetThemeVariant(nint xid, string? variant) => (xid = Real(xid)) != 0 && X11.Run(d =>
    {
        if (!X11.Exists(d, xid, out _)) return false;
        var property = X11.Atom(d, "_GTK_THEME_VARIANT");
        if (variant is null)
        {
            X11.XDeleteProperty(d, xid, property);
            return true;
        }
        var bytes = Encoding.UTF8.GetBytes(variant);
        fixed (byte* data = bytes)
            X11.XChangeProperty(d, xid, property, X11.Atom(d, "UTF8_STRING"), 8, X11.PropModeReplace, data, bytes.Length);
        return true;
    }, false);

    /// <summary>The X server is XWayland (the XWAYLAND extension exists); computed once it could be asked.</summary>
    public static bool IsXWayland()
    {
        if (_xwayland is { } known) return known;
        if (!X11.TryRun(d => X11.XQueryExtension(d, "XWAYLAND", out _, out _, out _) != 0, out var found, out var error) || error != 0)
            return false;
        return (_xwayland = found).Value;
    }

    // ---- Internals ----

    private static void Track(nint owner, nint xid)
    {
        if (xid == 0) return;
        lock (Gate)
        {
            if (!Windows.ContainsKey(xid)) Windows[xid] = new State(owner);
        }
    }

    private static void Save(nint xid, int x, int y)
    {
        lock (Gate)
        {
            if (!Windows.TryGetValue(xid, out var state)) return;
            state.SavedX = x;
            state.SavedY = y;
        }
    }

    private static void SetInputState(nint xid, bool input)
    {
        lock (Gate)
        {
            if (Windows.TryGetValue(xid, out var state)) state.Input = input;
        }
    }

    private static void MarkActivated(nint xid)
    {
        lock (Gate)
        {
            if (Windows.TryGetValue(xid, out var state)) state.Activated = true;
        }
    }

    internal static bool StyleOn(nint d, nint w)
    {
        if (!X11.Exists(d, w, out var mapped)) return false;
        var motif = X11.Atom(d, "_MOTIF_WM_HINTS");
        var hints = X11.GetLongs(d, w, motif, motif) is { Length: 5 } read ? read : new nint[5];
        hints[0] |= MwmHintsDecorations;
        hints[2] = 0;
        X11.SetLongs(d, w, motif, motif, hints);
        X11.SetLongs(d, w, X11.Atom(d, "_NET_WM_WINDOW_TYPE"), X11.XaAtom, [X11.Atom(d, "_NET_WM_WINDOW_TYPE_UTILITY")]);
        KeepPositionOn(d, w);
        nint[] states =
        [
            X11.Atom(d, "_NET_WM_STATE_ABOVE"),
            X11.Atom(d, "_NET_WM_STATE_SKIP_TASKBAR"),
            X11.Atom(d, "_NET_WM_STATE_SKIP_PAGER"),
        ];
        var state = X11.Atom(d, "_NET_WM_STATE");
        if (mapped)
        {
            X11.SendToRoot(d, w, state, NetWmStateAdd, states[0], states[1], SourceApplication);
            X11.SendToRoot(d, w, state, NetWmStateAdd, states[2], 0, SourceApplication);
        }
        else
        {
            var current = X11.GetLongs(d, w, state, X11.XaAtom) ?? [];
            X11.SetLongs(d, w, state, X11.XaAtom, current.Union(states).ToArray());
        }
        return true;
    }

    /// <summary>WM_NORMAL_HINTS USPosition | PPosition: the window manager keeps the position the client asks for.</summary>
    internal static void KeepPositionOn(nint d, nint w)
    {
        var property = X11.Atom(d, "WM_NORMAL_HINTS");
        var hints = X11.GetLongs(d, w, property, XaWmSizeHints) is { Length: >= 18 } current ? current : new nint[18];
        hints[0] |= (nint)(X11.USPosition | X11.PPosition);
        X11.SetLongs(d, w, property, XaWmSizeHints, hints);
    }

    /// <summary>WM_NORMAL_HINTS PSize | PMinSize | PMaxSize = <paramref name="width"/> x <paramref name="height"/>: the window manager and Uno keep that exact client size.</summary>
    public static bool SetFixedSize(nint xid, int width, int height) => (xid = Real(xid)) != 0 && width > 0 && height > 0 && X11.Run(d =>
    {
        if (!X11.Exists(d, xid, out _)) return false;
        var property = X11.Atom(d, "WM_NORMAL_HINTS");
        var hints = X11.GetLongs(d, xid, property, XaWmSizeHints) is { Length: >= 18 } current ? current : new nint[18];
        hints[0] |= (nint)(8 | 16 | 32);
        hints[3] = width;
        hints[4] = height;
        hints[5] = hints[7] = width;
        hints[6] = hints[8] = height;
        X11.SetLongs(d, xid, property, XaWmSizeHints, hints);
        return true;
    }, false);

    internal static bool SetInputOn(nint d, nint w, bool input)
    {
        if (!X11.Exists(d, w, out _)) return false;
        var property = X11.Atom(d, "WM_HINTS");
        var hints = X11.GetLongs(d, w, property, X11.XaWmHints) is { Length: >= 9 } current ? current : new nint[9];
        hints[0] |= (nint)X11.InputHint;
        hints[1] = input ? 1 : 0;
        X11.SetLongs(d, w, property, X11.XaWmHints, hints);
        var protocols = X11.Atom(d, "WM_PROTOCOLS");
        var takeFocus = X11.Atom(d, "WM_TAKE_FOCUS");
        if (X11.GetLongs(d, w, protocols, X11.XaAtom) is { } list && list.Contains(takeFocus))
            X11.SetLongs(d, w, protocols, X11.XaAtom, list.Where(a => a != takeFocus).ToArray());
        return true;
    }
}
