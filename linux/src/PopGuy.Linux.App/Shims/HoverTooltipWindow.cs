// LINUX: the hover tooltip in its own window when it does not fit in its element's window. Uno's Skia host draws a
// Popup inside the window that owns it, so a tooltip below a toolbar button (outside the toolbar's card) was cut off and
// never seen. Same recipe as ToolbarMenuPopup (spike 2.2: separate small non-activating X windows, shown without
// activation).
using System.Drawing;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using PopGuy.Platform.Windowing;
using PopGuy.Services;
using PopGuy.Shims;

namespace PopGuy.Controls;

/// <summary>
/// One reused tooltip window for <see cref="HoverTooltip"/>: <see cref="Show"/> puts the text below an element (above
/// when there is no room), right-aligned with it, inside the work area, without taking the focus. Uno raises no
/// PointerExited when the pointer leaves its window for another app's, so while the tooltip shows the pointer is read
/// and the tooltip dismissed once it is off the element (VM QA: the tooltip stayed after the pointer left the toolbar).
/// UI thread.
/// </summary>
internal static class HoverTooltipWindow
{
    /// <summary>The space between the element and the tooltip, in layout pixels (HoverTooltip's Gap).</summary>
    private const double Gap = 4;

    /// <summary>How often a shown tooltip reads the pointer.</summary>
    private static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The bubble of HoverTooltip, the same theme resources.</summary>
    private const string BubbleXaml = """
        <Border
            xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            Background="{ThemeResource ToolTipBackground}"
            BorderBrush="{ThemeResource ToolTipBorderBrush}">
            <TextBlock Foreground="{ThemeResource ToolTipForeground}" />
        </Border>
        """;

    private static Window? _window;
    /// <summary>The window's AppWindow through the shim: Uno's own Hide does nothing on X11.</summary>
    private static AppWindowShim? _appWindow;
    private static Border? _bubble;
    private static TextBlock? _label;
    private static nint _hwnd;
    private static nint _owner;
    private static bool _shown;
    private static Rectangle _anchor;
    private static FrameworkElement? _element;
    private static global::Windows.Foundation.Rect _bounds;
    private static DispatcherQueueTimer? _watch;

    /// <summary>
    /// Shows <paramref name="text"/> next to <paramref name="bounds"/> (the element in its window's coordinates, layout
    /// pixels) with <paramref name="element"/>'s theme. True, with nothing shown, when the pointer is already off the
    /// element. False, with nothing shown, when the element's window cannot be found.
    /// </summary>
    public static bool Show(FrameworkElement element, global::Windows.Foundation.Rect bounds, string text)
    {
        if (element.XamlRoot is not { } root) return false;
        var owner = X11Wiring.XidOf(root);
        if (owner == 0 || X11Windows.ClientRect(owner) is not { } client) return false;
        var scale = root.RasterizationScale > 0 ? root.RasterizationScale : 1;
        var anchor = new Rectangle(
            client.X + (int)Math.Floor(bounds.X * scale), client.Y + (int)Math.Floor(bounds.Y * scale),
            (int)Math.Ceiling(bounds.Width * scale), (int)Math.Ceiling(bounds.Height * scale));
        // The pointer already left for another app (no PointerExited came): no tooltip.
        if (ToolbarWindowStyle.CursorPosition() is { IsEmpty: false } point && !anchor.Contains(point)) return true;

        EnsureWindow();
        _label!.Text = text;
        ThemeApplier.Apply(_bubble!, element);
        _bubble!.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = new Size(
            (int)Math.Ceiling(_bubble.DesiredSize.Width * scale), (int)Math.Ceiling(_bubble.DesiredSize.Height * scale));
        if (size.Width <= 0 || size.Height <= 0) return false;

        if (_owner != owner)
        {
            PopupWindows.Prepare(owner, _hwnd);
            _owner = owner;
        }
        X11Windows.SetFixedSize(_hwnd, size.Width, size.Height);
        var placed = Below(anchor, size, (int)Math.Round(Gap * scale));
        ToolbarWindowStyle.SetBounds(_hwnd, placed);
        _appWindow!.Show(false);
        // The first show creates the X window: bounds asked for before then are applied once it exists, and again here.
        ToolbarWindowStyle.SetBounds(_hwnd, placed);
        _anchor = anchor;
        _element = element;
        _bounds = bounds;
        _shown = true;
        _watch!.Start();
        return true;
    }

    /// <summary>Changes the shown tooltip's text (its element's tooltip changed while it shows).</summary>
    public static void SetText(string text)
    {
        // Sized and placed again for the new text.
        if (_shown && _element is { } element) Show(element, _bounds, text);
    }

    /// <summary>Hides the tooltip. Nothing when it is hidden.</summary>
    public static void Hide()
    {
        if (!_shown) return;
        _shown = false;
        _element = null;
        _watch?.Stop();
        _appWindow?.Hide();
    }

    private static void EnsureWindow()
    {
        if (_window is not null) return;
        _bubble = (Border)XamlReader.Load(BubbleXaml);
        _bubble.Padding = new Thickness(8, 5, 8, 7);
        _bubble.BorderThickness = new Thickness(1);
        _bubble.CornerRadius = (CornerRadius)Application.Current.Resources["OverlayCornerRadius"];
        _bubble.IsHitTestVisible = false;
        _label = (TextBlock)_bubble.Child;
        _label.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        _label.TextWrapping = TextWrapping.Wrap;
        _label.MaxWidth = 300;
        _window = new Window { Content = _bubble, Title = "PopGuy tooltip" };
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

    /// <summary>The pointer is off the element: dismiss (an unreadable pointer, the empty point, keeps the tooltip).</summary>
    private static void OnWatchTick(DispatcherQueueTimer sender, object args)
    {
        if (!_shown)
        {
            sender.Stop();
            return;
        }
        var point = ToolbarWindowStyle.CursorPosition();
        if (point.IsEmpty || _anchor.Contains(point)) return;
        HoverTooltip.Dismiss();
    }

    /// <summary>
    /// Below the anchor (above when there is no room), right-aligned with it (left-aligned when that would start left of
    /// the work area), inside the anchor's work area: HoverTooltip's placement, in X pixels.
    /// </summary>
    private static Rectangle Below(Rectangle anchor, Size size, int gap)
    {
        var x = anchor.Right - size.Width;
        var y = anchor.Bottom + gap;
        var area = MonitorInfo.WorkArea(new Point(anchor.X + anchor.Width / 2, anchor.Y + anchor.Height / 2));
        if (area.IsEmpty) return new Rectangle(x, y, size.Width, size.Height);
        if (x < area.Left) x = anchor.Left;
        x = Math.Max(area.Left, Math.Min(x, area.Right - size.Width));
        if (y + size.Height > area.Bottom) y = anchor.Top - gap - size.Height;
        y = Math.Max(area.Top, Math.Min(y, area.Bottom - size.Height));
        return new Rectangle(x, y, size.Width, size.Height);
    }
}
