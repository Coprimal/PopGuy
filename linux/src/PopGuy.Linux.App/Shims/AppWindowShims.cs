// Linux shims: the wrapper behind "internal new AppWindowShim AppWindow" in each shared window's Linux partial part (the
// pattern of EchoDiar's PillAppWindowShim). Uno's AppWindow.MoveAndResize, ResizeClient, Hide, IsShownInSwitchers and
// TitleBar.PreferredTheme are not implemented on desktop: Move + Resize stand in for the first two, and the rest are
// LINUX-STUB: 9.3 (X11 window withdraw, _NET_WM_STATE_SKIP_TASKBAR and the title bar theme come with the X11 backend).
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Foundation;
using Windows.Graphics;

namespace PopGuy.Shims
{
    internal sealed class AppWindowShim(AppWindow inner)
    {
        public AppWindow Inner => inner;

        public static implicit operator AppWindow(AppWindowShim shim) => shim.Inner;

        public WindowId Id => inner.Id;

        public AppWindowPresenter Presenter => inner.Presenter;

        public SizeInt32 Size => inner.Size;

        public SizeInt32 ClientSize => inner.ClientSize;

        public PointInt32 Position => inner.Position;

        public bool IsVisible => inner.IsVisible;

        public bool IsShownInSwitchers
        {
            get => true;
            set
            {
                // LINUX-STUB: 9.3
            }
        }

        public TitleBarShim TitleBar { get; } = new(inner.TitleBar);

        public event TypedEventHandler<AppWindow, AppWindowClosingEventArgs> Closing
        {
            add => inner.Closing += value;
            remove => inner.Closing -= value;
        }

        public void SetIcon(string path) => inner.SetIcon(path);

        public void SetPresenter(AppWindowPresenter presenter) => inner.SetPresenter(presenter);

        public void SetPresenter(AppWindowPresenterKind kind) => inner.SetPresenter(kind);

        public void Show() => inner.Show();

        public void Show(bool activateWindow) => inner.Show(activateWindow);

        public void Hide()
        {
            // LINUX-STUB: 9.3 (withdraw the X11 window)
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

    internal sealed class TitleBarShim(AppWindowTitleBar inner)
    {
        public Windows.UI.Color? ButtonBackgroundColor { get => inner.ButtonBackgroundColor; set => inner.ButtonBackgroundColor = value; }

        public Windows.UI.Color? ButtonInactiveBackgroundColor { get => inner.ButtonInactiveBackgroundColor; set => inner.ButtonInactiveBackgroundColor = value; }

        public Windows.UI.Color? ButtonHoverBackgroundColor { get => inner.ButtonHoverBackgroundColor; set => inner.ButtonHoverBackgroundColor = value; }

        public Windows.UI.Color? ButtonPressedBackgroundColor { get => inner.ButtonPressedBackgroundColor; set => inner.ButtonPressedBackgroundColor = value; }

        public Windows.UI.Color? ButtonForegroundColor { get => inner.ButtonForegroundColor; set => inner.ButtonForegroundColor = value; }

        public Windows.UI.Color? ButtonHoverForegroundColor { get => inner.ButtonHoverForegroundColor; set => inner.ButtonHoverForegroundColor = value; }

        public Windows.UI.Color? ButtonPressedForegroundColor { get => inner.ButtonPressedForegroundColor; set => inner.ButtonPressedForegroundColor = value; }

        public Windows.UI.Color? ButtonInactiveForegroundColor { get => inner.ButtonInactiveForegroundColor; set => inner.ButtonInactiveForegroundColor = value; }

        /// <summary>LINUX-STUB: 9.3 (the title bar theme of the X11 window).</summary>
        public TitleBarTheme PreferredTheme { get; set; }

        public TitleBarHeightOption PreferredHeightOption { get => inner.PreferredHeightOption; set => inner.PreferredHeightOption = value; }
    }
}

// The Linux partial parts of the seven shared windows: AppWindow resolves to the shim.
namespace PopGuy.Settings
{
    public sealed partial class SettingsWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow);
    }
}

namespace PopGuy.Toolbar
{
    public sealed partial class ToolbarWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow);
    }
}

namespace PopGuy.FollowUp
{
    public sealed partial class FollowUpWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow);
    }
}

namespace PopGuy.Composer
{
    public sealed partial class ComposerWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow);
    }
}

namespace PopGuy.Ocr
{
    public sealed partial class RegionOverlayWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow);
    }
}

namespace PopGuy.EmojiPicker
{
    public sealed partial class EmojiPickerWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow);
    }
}

namespace PopGuy.Onboarding
{
    public sealed partial class OnboardingWindow
    {
        private PopGuy.Shims.AppWindowShim? _appWindowShim;

        internal new PopGuy.Shims.AppWindowShim AppWindow => _appWindowShim ??= new(base.AppWindow);
    }
}
