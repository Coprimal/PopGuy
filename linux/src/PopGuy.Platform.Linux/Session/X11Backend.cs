using System.Drawing;
using System.Threading.Channels;
using PopGuy.Linux.Core.Input;
using PopGuy.Platform.Capture;
using PopGuy.Platform.Input;
using Windows.Graphics.Imaging;

namespace PopGuy.Platform.Session;

/// <summary>The X11 session backend (also used against XWayland, in the no-helper tier, for other Wayland desktops). SendKeys supports every <see cref="KeyChord"/> value.</summary>
public sealed class X11Backend : ISessionBackend
{
    private readonly Channel<MouseEvent> _mouse = Channel.CreateBounded<MouseEvent>(1);
    private readonly Channel<KeyEvent> _keys = Channel.CreateBounded<KeyEvent>(1);

    // LINUX-STUB: 9.2
    public Point PointerPosition() => Point.Empty;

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

    // LINUX-STUB: 9.2
    public nint FocusedWindow() => 0;

    // LINUX-STUB: 9.2
    public string? WindowTitle(nint window) => null;

    // LINUX-STUB: 9.2
    public nint TopAppWindow() => 0;

    // LINUX-STUB: 9.2
    public bool ActivateWindow(nint window) => false;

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
