// LINUX: the toolbar's menus (More actions, the Translate picker) in their own window. Uno's Skia host draws a flyout
// inside the window that owns it, so a MenuFlyout on the toolbar is cut to the toolbar's card; spike 2.2 chose separate
// small non-activating X windows for what must reach outside the card (PopupWindows), never an oversize window.
using System.Drawing;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PopGuy.Platform.Windowing;
using PopGuy.Services;
using PopGuy.Shims;

namespace PopGuy.Toolbar;

/// <summary>
/// One reused menu window for a toolbar: <see cref="Show"/> lists a <see cref="MenuFlyout"/>'s items (built by the
/// flyout's Opening handler) as buttons, next to an anchor element, without taking the focus. A press anywhere but the
/// menu and its anchor closes it; so do <see cref="Close"/> and a pick. <c>closed</c> runs once per show. UI thread.
/// </summary>
internal sealed class ToolbarMenuPopup
{
    private const string CheckGlyph = "\uE73E";

    /// <summary>How often an open menu reads the pointer for a press outside it (the toolbar never gets those presses).</summary>
    private static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(25);

    private Window? _window;
    /// <summary>The window's AppWindow through the shim: Uno's own Hide does nothing on X11.</summary>
    private AppWindowShim? _appWindow;
    private Border? _card;
    private StackPanel? _list;
    private nint _hwnd;
    private nint _owner;
    private DispatcherQueueTimer? _watch;
    private Rectangle _anchorRect;
    private Rectangle _bounds;
    private Action? _closed;
    private readonly List<(Button Button, RoutedEventHandler Click)> _buttons = [];

    /// <summary>The menu shows.</summary>
    public bool IsOpen => _closed is not null;

    /// <summary>The flyout the open menu lists; null when closed.</summary>
    public MenuFlyout? Source { get; private set; }

    /// <summary>
    /// Shows <paramref name="menu"/>'s items below <paramref name="anchor"/> (above when there is no room), or beside it
    /// (<paramref name="beside"/>: right, or left at the screen edge, top-aligned). A pick runs <paramref name="pick"/>
    /// with a button tagged like the item, then closes the menu. False, with nothing shown, when the toolbar's window
    /// cannot be found.
    /// </summary>
    public bool Show(FrameworkElement anchor, MenuFlyout menu, RoutedEventHandler pick, bool beside, Action closed)
    {
        Close();
        var owner = X11Wiring.XidOf(anchor.XamlRoot);
        if (owner == 0 || anchor.XamlRoot is not { } root) return false;
        if (X11Windows.ClientRect(owner) is not { } client) return false;
        var scale = root.RasterizationScale > 0 ? root.RasterizationScale : 1;
        var span = anchor.TransformToVisual(null).TransformBounds(new global::Windows.Foundation.Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        _anchorRect = new Rectangle(
            client.X + (int)Math.Floor(span.X * scale), client.Y + (int)Math.Floor(span.Y * scale),
            (int)Math.Ceiling(span.Width * scale), (int)Math.Ceiling(span.Height * scale));

        EnsureWindow();
        Fill(menu, pick, anchor);
        _card!.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = new Size(
            (int)Math.Ceiling(_card.DesiredSize.Width * scale), (int)Math.Ceiling(_card.DesiredSize.Height * scale));
        if (size.Width <= 0 || size.Height <= 0)
        {
            Unhook();
            return false;
        }

        if (_owner != owner)
        {
            PopupWindows.Prepare(owner, _hwnd);
            _owner = owner;
        }
        X11Windows.SetFixedSize(_hwnd, size.Width, size.Height);
        _bounds = beside ? Beside(_anchorRect, size) : PopupWindows.Position(_anchorRect, size);
        ToolbarWindowStyle.SetBounds(_hwnd, _bounds);
        _appWindow!.Show(false);
        // The first show creates the X window: bounds asked for before then are applied once it exists, and again here.
        ToolbarWindowStyle.SetBounds(_hwnd, _bounds);

        Source = menu;
        _closed = closed;
        _watch!.Start();
        return true;
    }

    /// <summary>Closes the menu (no pick); runs the show's <c>closed</c>. Nothing when it is closed.</summary>
    public void Close()
    {
        if (_closed is not { } closed) return;
        _closed = null;
        Source = null;
        _watch?.Stop();
        _appWindow?.Hide();
        Unhook();
        closed();
    }

    /// <summary>Closes the menu and its window for good (the toolbar's window closed).</summary>
    public void Dispose()
    {
        Close();
        if (_watch is not null) _watch.Tick -= OnWatchTick;
        _watch = null;
        if (_window is null) return;
        if (_hwnd != 0) PopupWindows.Close(_hwnd);
        _window.Close();
        _window = null;
        _appWindow = null;
        _hwnd = 0;
        _owner = 0;
    }

    private void EnsureWindow()
    {
        if (_window is not null) return;
        _list = new StackPanel { Padding = new Thickness(4) };
        _card = new Border
        {
            Child = _list,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
        };
        _window = new Window { Content = _card, Title = "PopGuy menu" };
        ThemeApplier.Attach(_window, _card);
        void ApplyBrushes()
        {
            _card.Background = ThemeApplier.Brush("SolidBackgroundFillColorBaseBrush", _card);
            _card.BorderBrush = ThemeApplier.Brush("CardStrokeColorDefaultBrush", _card);
        }
        ApplyBrushes();
        _card.Loaded += (_, _) => ApplyBrushes();
        _card.ActualThemeChanged += (_, _) => ApplyBrushes();
        _appWindow = new AppWindowShim(_window.AppWindow, _window);
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
        }
        _appWindow.IsShownInSwitchers = false;
        _hwnd = Win32Interop.GetWindowFromWindowId(_appWindow.Id);
        ToolbarWindowStyle.Apply(_hwnd);
        _watch = _window.DispatcherQueue.CreateTimer();
        _watch.Interval = WatchInterval;
        _watch.IsRepeating = true;
        _watch.Tick += OnWatchTick;
    }

    /// <summary>One flat button per item: its icon (a check mark for a checked toggle item), its text, its state and tag.</summary>
    private void Fill(MenuFlyout menu, RoutedEventHandler pick, FrameworkElement themeSource)
    {
        Unhook();
        _list!.Children.Clear();
        _card!.RequestedTheme = themeSource.ActualTheme;
        var hasCheck = menu.Items.OfType<ToggleMenuFlyoutItem>().Any();
        foreach (var entry in menu.Items)
        {
            if (entry is not MenuFlyoutItem item) continue;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            var glyph = item is ToggleMenuFlyoutItem toggle
                ? toggle.IsChecked ? CheckGlyph : ""
                : (item.Icon as FontIcon)?.Glyph;
            if (glyph is not null || hasCheck)
            {
                var source = item.Icon as FontIcon;
                row.Children.Add(new FontIcon
                {
                    Glyph = glyph ?? "",
                    FontFamily = source?.FontFamily ?? (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
                    FontSize = 14,
                    Width = 16,
                });
            }
            row.Children.Add(new TextBlock { Text = item.Text, VerticalAlignment = VerticalAlignment.Center });
            var button = new Button
            {
                Content = row,
                Tag = item.Tag,
                IsEnabled = item.IsEnabled,
                AllowFocusOnInteraction = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 6, 16, 6),
                MinWidth = 120,
            };
            RoutedEventHandler click = (sender, e) =>
            {
                pick(sender, e);
                Close();
            };
            button.Click += click;
            _buttons.Add((button, click));
            _list.Children.Add(button);
        }
    }

    private void Unhook()
    {
        foreach (var (button, click) in _buttons) button.Click -= click;
        _buttons.Clear();
    }

    /// <summary>A primary press outside the menu and its anchor closes it (the anchor's own click toggles it).</summary>
    private void OnWatchTick(DispatcherQueueTimer sender, object args)
    {
        if (!IsOpen || !ToolbarWindowStyle.IsPrimaryButtonDown()) return;
        var point = ToolbarWindowStyle.CursorPosition();
        if (_bounds.Contains(point) || _anchorRect.Contains(point)) return;
        Close();
    }

    /// <summary>Right of the anchor, top-aligned (left of it when there is no room), inside the anchor's work area.</summary>
    private static Rectangle Beside(Rectangle anchor, Size size)
    {
        var area = MonitorInfo.WorkArea(new Point(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2));
        if (area.IsEmpty) return new Rectangle(anchor.Right, anchor.Top, size.Width, size.Height);
        var x = anchor.Right + size.Width <= area.Right ? anchor.Right : anchor.Left - size.Width;
        x = Math.Max(area.Left, Math.Min(x, area.Right - size.Width));
        var y = Math.Max(area.Top, Math.Min(anchor.Top, area.Bottom - size.Height));
        return new Rectangle(x, y, size.Width, size.Height);
    }
}
