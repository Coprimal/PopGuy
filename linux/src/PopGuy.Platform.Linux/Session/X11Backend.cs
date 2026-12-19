using System.Drawing;
using System.Threading.Channels;
using PopGuy.Linux.Core.Input;
using PopGuy.Linux.Core.Windowing;
using PopGuy.Platform.Interop;
using PopGuy.Platform.Capture;
using PopGuy.Platform.Input;
using PopGuy.Platform.Windowing;
using Windows.Graphics.Imaging;

namespace PopGuy.Platform.Session;

/// <summary>What /proc and WM_CLASS say about a window's process (any field may be null/0 when unreadable).</summary>
/// <param name="Pid">The pid of the window's X client as the server reports it (XRes); 0 when unknown (then Comm and ExePath are null).</param>
/// <param name="Comm">/proc/pid/comm.</param>
/// <param name="ExePath">/proc/pid/exe target.</param>
/// <param name="WmClass">The class part of WM_CLASS.</param>
internal sealed record WindowProcessInfo(uint Pid, string? Comm, string? ExePath, string? WmClass);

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

    private readonly Channel<MouseEvent> _mouse = Channel.CreateBounded<MouseEvent>(1);
    private readonly Channel<KeyEvent> _keys = Channel.CreateBounded<KeyEvent>(1);

    public Point PointerPosition() => X11.Run(d =>
    {
        X11.XQueryPointer(d, X11.Root(d), out _, out _, out var x, out var y, out _, out _, out _);
        return new Point(x, y);
    }, Point.Empty);

    // LINUX-STUB: 11.1
    public ChannelReader<MouseEvent> Mouse => _mouse.Reader;

    // LINUX-STUB: 11.1
    public ChannelReader<KeyEvent> Keys => _keys.Reader;

    // LINUX-STUB: 11.4
    public event Action<ChordFire>? ChordFired
    {
        add { }
        remove { }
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

    WindowProcessInfo? IWindowProcessInfo.ProcessInfo(nint window) => window == 0 ? null : X11.Run(d =>
    {
        var pid = PidOf(d, window);
        var cls = X11.GetText(d, window, XaWmClass, X11.XaString)?.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var wmClass = cls is { Length: > 0 } ? cls[^1] : null;
        return new WindowProcessInfo(pid, pid == 0 ? null : ReadComm(pid), pid == 0 ? null : ReadExe(pid), wmClass);
    }, null);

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

    private static string? ReadComm(uint pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/comm").Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? ReadExe(uint pid)
    {
        try
        {
            var target = new FileInfo($"/proc/{pid}/exe").LinkTarget;
            const string deleted = " (deleted)";
            return target is not null && target.EndsWith(deleted, StringComparison.Ordinal) ? target[..^deleted.Length] : target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // LINUX-STUB: 10.2
    public PrimaryReadResult ReadPrimary(int maxBytes) => PrimaryReadResult.None;

    // LINUX-STUB: 10.2
    public uint PrimarySequence() => 0;

    // LINUX-STUB: 10.2
    public uint ClipboardSequence() => 0;

    // LINUX-STUB: 10.3
    public bool SendKeys(KeyChord chord) => false;

    // LINUX-STUB: 11.1
    public bool ArmEnter(nint expected, nint target) => false;

    // LINUX-STUB: 15.1
    public Task<SoftwareBitmap?> ScreenshotArea(Rectangle rectPx) => Task.FromResult<SoftwareBitmap?>(null);

    // LINUX-STUB: 13.3
    public int RegisterHotkey(HotKeyModifiers modifiers, uint keyCode) => 0;
}
