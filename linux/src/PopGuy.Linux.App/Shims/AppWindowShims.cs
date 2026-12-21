// Linux shims: the wrapper behind "internal new AppWindowShim AppWindow" in each shared window's Linux partial part (the
// pattern of EchoDiar's PillAppWindowShim). Uno's AppWindow.MoveAndResize, ResizeClient, Hide, IsShownInSwitchers and
// TitleBar.PreferredTheme are not implemented on desktop: Move + Resize stand in for the first two, and the rest go
// through the window's X11 window (X11Windows: withdraw or off-screen hide, _NET_WM_STATE skip-taskbar, the title bar
// theme variant). The XID comes from Uno's X11 native window; Win32Interop.XidOf is wired to it by X11Wiring.Install.
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using PopGuy.Platform.Windowing;
using Uno.UI.NativeElementHosting;
using Uno.UI.Xaml;
using Windows.Foundation;
using Windows.Graphics;

namespace PopGuy.Shims
{
    /// <summary>
    /// The WinUI window id to X11 window id lookup (a window's handle on Linux is its XID) and the head's X11 hooks:
    /// <see cref="Install"/> (called once from Main) plugs the XID lookup and the real monitor list into the shadow types.
    /// </summary>
    internal static class X11Wiring
    {
        private static readonly Lock Gate = new();
        private static readonly Dictionary<ulong, WeakReference<Window>> Windows = [];

        public static void Install()
        {
            Win32Interop.XidOf = Handle;
            X11Windows.Resolver = ResolveHandle;
            DisplayArea.Provider = () => [.. MonitorInfo.Monitors().Select(m => new RectInt32(m.X, m.Y, m.Width, m.Height))];
        }

        /// <summary>Remembers which Window an AppWindow id belongs to (called when its shim is created).</summary>
        public static void Register(AppWindow appWindow, Window window)
        {
            lock (Gate) Windows[appWindow.Id.Value] = new WeakReference<Window>(window);
        }

        /// <summary>
        /// Marks a pseudo handle: the shared App reads a window's handle once, in its constructor, before Uno has created the
        /// X11 window (it exists after the first show). Until then the handle is this bit plus the window id; the platform
        /// layer maps it to the XID on every call (<see cref="X11Windows.Real"/>). X ids use 29 bits only.
        /// </summary>
        internal const long PseudoBit = 1L << 40;

        /// <summary>A window's handle: its XID once the X window exists, else the pseudo handle.</summary>
        public static nint Handle(WindowId id)
        {
            var xid = Resolve(id);
            return xid != 0 ? xid : unchecked((nint)(PseudoBit | (long)id.Value));
        }

        /// <summary>The XID of the registered window whose content is in <paramref name="root"/>; 0 when none is.</summary>
        public static nint XidOf(XamlRoot? root)
        {
            if (root is null) return 0;
            ulong? id = null;
            lock (Gate)
            {
                foreach (var (key, weak) in Windows)
                {
                    if (weak.TryGetTarget(out var window) && window.Content?.XamlRoot == root)
                    {
                        id = key;
                        break;
                    }
                }
            }
            return id is { } value ? Resolve(new WindowId { Value = value }) : 0;
        }

        private static nint ResolveHandle(nint handle) =>
            ((long)handle & PseudoBit) == 0 ? handle : Resolve(new WindowId { Value = unchecked((ulong)((long)handle & ~PseudoBit)) });

        /// <summary>The XID of a registered window (0 until Uno has created its X11 window); the XID is recorded as one of PopGuy's own.</summary>
        public static nint Resolve(WindowId id)
        {
            Window? window;
            lock (Gate) window = Windows.TryGetValue(id.Value, out var weak) && weak.TryGetTarget(out var w) ? w : null;
            if (window is null) return 0;
            try
            {
                if (WindowHelper.GetNativeWindow(window) is not X11NativeWindow native) return 0;
                var xid = unchecked((nint)native.WindowId);
                X11Windows.Register(xid);
                return xid;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }

    internal sealed class AppWindowShim(AppWindow inner, Window window)
    {
        private bool _shownOnce;

        public AppWindow Inner => inner;

        private nint Xid
        {
            get
            {
                X11Wiring.Register(inner, window);
                return X11Wiring.Resolve(inner.Id);
            }
        }

        public static implicit operator AppWindow(AppWindowShim shim) => shim.Inner;

        public WindowId Id
        {
            get
            {
                X11Wiring.Register(inner, window);
                return inner.Id;
            }
        }

        public AppWindowPresenter Presenter => inner.Presenter;

        public SizeInt32 Size => inner.Size;

        public SizeInt32 ClientSize => inner.ClientSize;

        public PointInt32 Position => inner.Position;

        public bool IsVisible => inner.IsVisible && !X11Windows.IsHidden(Xid);

        private bool _shownInSwitchers = true;

        public bool IsShownInSwitchers
        {
            get => _shownInSwitchers;
            set
            {
                _shownInSwitchers = value;
                X11Windows.SetSkipSwitchers(Xid, !value);
            }
        }

        public TitleBarShim TitleBar { get; } = new(inner.TitleBar, () => X11Wiring.Resolve(inner.Id));

        public event TypedEventHandler<AppWindow, AppWindowClosingEventArgs> Closing
        {
            add => inner.Closing += value;
            remove => inner.Closing -= value;
        }

        public void SetIcon(string path) => inner.SetIcon(path);

        public void SetPresenter(AppWindowPresenter presenter) => inner.SetPresenter(presenter);

        public void SetPresenter(AppWindowPresenterKind kind) => inner.SetPresenter(kind);

        public void Show() => Show(true);

        /// <summary>
        /// The first show is Uno's. A window this shim hid is shown again through X (<see cref="X11Windows.Show"/>: the
        /// recipe and a map, or back from off-screen), then its content is nudged so Uno repaints it.
        /// </summary>
        public void Show(bool activateWindow)
        {
            var xid = Xid;
            if (_shownOnce && xid != 0 && X11Windows.Show(xid))
            {
                Repaint();
                return;
            }
            inner.Show(activateWindow);
            _shownOnce = true;
            // The X window exists once Uno has shown the window. A recipe and bounds asked for before are pending under the
            // pseudo handle (PseudoBit | id), so resolve that one: X11Windows.Real registers the XID and applies them.
            _ = X11Windows.Real(unchecked((nint)(X11Wiring.PseudoBit | (long)inner.Id.Value)));
        }

        /// <summary>
        /// Uno's Hide does nothing on X11: the window is hidden through X (<see cref="X11Windows.Hide"/>: one reused window,
        /// unmapped for the prompt-box hand-back, off-screen for a click-only dismissal under XWayland, withdrawn on Xorg).
        /// </summary>
        public void Hide() => X11Windows.Hide(Xid);

        /// <summary>Uno paints nothing after a map again unless the content is invalidated (spike 2.2): an opacity nudge, twice.</summary>
        private async void Repaint()
        {
            if (window.Content is not FrameworkElement content) return;
            try
            {
                foreach (var delay in new[] { 30, 120 })
                {
                    await Task.Delay(delay);
                    content.Opacity = 0.99;
                    content.InvalidateMeasure();
                    await Task.Delay(16);
                    content.Opacity = 1;
                }
            }
            catch (Exception)
            {
                // The window closed meanwhile.
            }
        }

        public void Move(PointInt32 position) => inner.Move(position);

        public void Resize(SizeInt32 size) => inner.Resize(size);

        public void ResizeClient(SizeInt32 size) => inner.Resize(size);

        public void MoveAndResize(RectInt32 rect)
        {
            inner.Move(new PointInt32(rect.X, rect.Y));
            inner.Resize(new SizeInt32(rect.Width, rect.Height));
        }
    }

    internal sealed class TitleBarShim(AppWindowTitleBar inner, Func<nint> xid)
    {
        public Windows.UI.Color? ButtonBackgroundColor { get => inner.ButtonBackgroundColor; set => inner.ButtonBackgroundColor = value; }

        public Windows.UI.Color? ButtonInactiveBackgroundColor { get => inner.ButtonInactiveBackgroundColor; set => inner.ButtonInactiveBackgroundColor = value; }

        public Windows.UI.Color? ButtonHoverBackgroundColor { get => inner.ButtonHoverBackgroundColor; set => inner.ButtonHoverBackgroundColor = value; }

        public Windows.UI.Color? ButtonPressedBackgroundColor { get => inner.ButtonPressedBackgroundColor; set => inner.ButtonPressedBackgroundColor = value; }

        public Windows.UI.Color? ButtonForegroundColor { get => inner.ButtonForegroundColor; set => inner.ButtonForegroundColor = value; }

        public Windows.UI.Color? ButtonHoverForegroundColor { get => inner.ButtonHoverForegroundColor; set => inner.ButtonHoverForegroundColor = value; }

        public Windows.UI.Color? ButtonPressedForegroundColor { get => inner.ButtonPressedForegroundColor; set => inner.ButtonPressedForegroundColor = value; }

        public Windows.UI.Color? ButtonInactiveForegroundColor { get => inner.ButtonInactiveForegroundColor; set => inner.ButtonInactiveForegroundColor = value; }

        private TitleBarTheme _preferredTheme;

        /// <summary>The title bar theme the window manager draws: _GTK_THEME_VARIANT dark or light; the default removes it.</summary>
        public TitleBarTheme PreferredTheme
        {
            get => _preferredTheme;
            set
            {
                _preferredTheme = value;
                X11Windows.SetThemeVariant(xid(), value switch
                {
                    TitleBarTheme.Dark => "dark",
                    TitleBarTheme.Light => "light",
                    _ => null,
                });
            }
        }

        public TitleBarHeightOption PreferredHeightOption { get => inner.PreferredHeightOption; set => inner.PreferredHeightOption = value; }
    }
}

// The Linux partial parts of the seven shared windows: AppWindow resolves to the shim.
namespace PopGuy.Settings
{
    public sealed partial class SettingsWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow, this);
    }
}

namespace PopGuy.Toolbar
{
    public sealed partial class ToolbarWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow, this);
    }
}

namespace PopGuy.FollowUp
{
    public sealed partial class FollowUpWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow, this);
    }
}

namespace PopGuy.Composer
{
    public sealed partial class ComposerWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow, this);
    }
}

namespace PopGuy.Ocr
{
    public sealed partial class RegionOverlayWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow, this);
    }
}

namespace PopGuy.EmojiPicker
{
    public sealed partial class EmojiPickerWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow, this);
    }
}

namespace PopGuy.Onboarding
{
    public sealed partial class OnboardingWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow, this);
    }
}
