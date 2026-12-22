using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using PopGuy.Services;
using Windows.Foundation;

namespace PopGuy.Controls;

/// <summary>
/// The fast hover tooltip (macOS <c>ToolbarTooltipModifier</c> and <c>HoverTooltip.swift</c>): the only tooltip in the
/// app, since the default WinUI tooltip's delay cannot be made short enough (the Windows form of the <c>.help()</c> ban).
/// Set <see cref="TextProperty"/> on an element: 120 ms after the pointer enters it, a Popup shows the text below it,
/// right-aligned with it (left-aligned when that would start left of the window). The Popup is unconstrained (its own
/// window, so it may extend past a small window) and not hit-testable; the Phase 3 spike showed it never activates the
/// toolbar. Any press on the element hides it until the pointer enters again. One tooltip at a time. UI thread only.
/// </summary>
public static class HoverTooltip
{
    /// <summary>How long the pointer rests on the element first (macOS: 120 ms, instant but no flicker on a pass).</summary>
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(120);

    /// <summary>The space between the element and the tooltip.</summary>
    private const double Gap = 4;

    /// <summary>Longer text wraps (macOS: 300).</summary>
    private const double MaxTextWidth = 300;

    /// <summary>The bubble, from markup so its theme brushes follow the theme the tooltip gets from its element.</summary>
    private const string BubbleXaml = """
        <Border
            xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
            Background="{ThemeResource ToolTipBackground}"
            BorderBrush="{ThemeResource ToolTipBorderBrush}">
            <TextBlock Foreground="{ThemeResource ToolTipForeground}" />
        </Border>
        """;

    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(HoverTooltip), new PropertyMetadata(null, OnTextChanged));

    private static readonly PointerEventHandler EnteredHandler = OnPointerEntered;
    private static readonly PointerEventHandler ExitedHandler = OnPointerExited;
    private static readonly PointerEventHandler PressedHandler = OnPointerPressed;
    private static readonly RoutedEventHandler UnloadedHandler = OnUnloaded;

    private static DispatcherQueueTimer? _timer;
    private static Popup? _popup;
    private static TextBlock? _label;

    /// <summary>The element under the pointer: waiting for the delay, or showing its tooltip.</summary>
    private static FrameworkElement? _hovered;

    /// <summary>
    /// The element last pressed: no tooltip until the pointer really leaves it. A button disabled while its action runs
    /// and enabled again gets a new pointer-entered with the pointer still on it (VM QA: the tooltip came back after a click).
    /// </summary>
    private static FrameworkElement? _pressed;

    /// <summary>A tooltip from <see cref="ShowFor"/>: its part of <see cref="_hovered"/> (the element's coordinates) and text.</summary>
    private static Rect? _area;
    private static string? _areaText;

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    /// <summary>Sets the tooltip of <paramref name="element"/>; null or empty removes it.</summary>
    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    /// <summary>
    /// Shows <paramref name="text"/> for a part of <paramref name="element"/> (<paramref name="area"/>, in the element's
    /// coordinates) after the same delay, for an element whose parts have their own tooltips (a token in a text box). The
    /// caller follows the pointer and calls <see cref="Dismiss"/> when it leaves the part; the same part and text again
    /// change nothing.
    /// </summary>
    public static void ShowFor(FrameworkElement element, Rect area, string text)
    {
        if (ReferenceEquals(_hovered, element) && _area == area && _areaText == text) return;
        Dismiss();
        _hovered = element;
        _area = area;
        _areaText = text;
        _timer ??= CreateTimer();
        _timer.Start();
    }

    /// <summary>A tooltip from <see cref="ShowFor"/> for <paramref name="element"/> is pending or shown (no other took over).</summary>
    public static bool IsShowingFor(FrameworkElement element) => ReferenceEquals(_hovered, element) && _area is not null;

    /// <summary>Hides the tooltip now (its window hides, a menu opens).</summary>
    public static void Dismiss()
    {
        _timer?.Stop();
        _hovered = null;
        _area = null;
        _areaText = null;
        if (_popup is not null) _popup.IsOpen = false;
#if HAS_UNO
        HoverTooltipWindow.Hide();
#endif
    }

    private static void OnTextChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var had = !string.IsNullOrEmpty(e.OldValue as string);
        var has = !string.IsNullOrEmpty(e.NewValue as string);
        if (has && !had)
        {
            element.PointerEntered += EnteredHandler;
            element.PointerExited += ExitedHandler;
            element.PointerCanceled += ExitedHandler;
            // Buttons handle their presses: listen to handled ones too.
            element.AddHandler(UIElement.PointerPressedEvent, PressedHandler, true);
            element.Unloaded += UnloadedHandler;
        }
        else if (had && !has)
        {
            element.PointerEntered -= EnteredHandler;
            element.PointerExited -= ExitedHandler;
            element.PointerCanceled -= ExitedHandler;
            element.RemoveHandler(UIElement.PointerPressedEvent, PressedHandler);
            element.Unloaded -= UnloadedHandler;
            if (_hovered == element) Dismiss();
        }
        else if (has && _hovered == element && _label is not null)
        {
            _label.Text = (string)e.NewValue;
#if HAS_UNO
            HoverTooltipWindow.SetText((string)e.NewValue);
#endif
        }
    }

    private static void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || ReferenceEquals(_pressed, element)) return;
        Dismiss();
        _hovered = element;
        _timer ??= CreateTimer();
        _timer.Start();
    }

    private static void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(_hovered, sender)) Dismiss();
        if (ReferenceEquals(_pressed, sender) && sender is FrameworkElement element)
        {
            // An exit with the pointer still inside (the element was disabled) keeps the suppression.
            var point = e.GetCurrentPoint(element).Position;
            if (point.X < 0 || point.Y < 0 || point.X >= element.ActualWidth || point.Y >= element.ActualHeight) _pressed = null;
        }
    }

    private static void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Dismiss();
        _pressed = sender as FrameworkElement;
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(_hovered, sender)) Dismiss();
        if (ReferenceEquals(_pressed, sender)) _pressed = null;
    }

    private static DispatcherQueueTimer CreateTimer()
    {
        var timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = Delay;
        timer.IsRepeating = false;
        timer.Tick += OnTick;
        return timer;
    }

    private static void OnTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_hovered is not { XamlRoot: { } root } element || (_areaText ?? GetText(element)) is not { Length: > 0 } text) return;
        if (element.ActualWidth <= 0 || element.Visibility != Visibility.Visible) return;
        var popup = PopupFor(root);
        _label!.Text = text;
        var bubble = (FrameworkElement)popup.Child;
        // The popup is not in the window root's tree: give it the element's theme (the app setting) at each show.
        ThemeApplier.Apply(bubble, element);
        bubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // In the window's coordinates, the element's render transforms (the toolbar zoom) included.
        var bounds = element.TransformToVisual(null).TransformBounds(_area ?? new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        var x = bounds.Right - bubble.DesiredSize.Width;
        popup.HorizontalOffset = x < 0 ? bounds.Left : x;
        popup.VerticalOffset = bounds.Bottom + Gap;
#if HAS_UNO
        // LINUX: Uno draws a Popup inside its window, so a tooltip that does not fit there (below a toolbar button, outside
        // the toolbar's card) shows in its own window instead.
        if ((popup.HorizontalOffset + bubble.DesiredSize.Width > root.Size.Width ||
                popup.VerticalOffset + bubble.DesiredSize.Height > root.Size.Height) &&
            HoverTooltipWindow.Show(element, bounds, text))
        {
            return;
        }
#endif
        popup.IsOpen = true;
    }

    /// <summary>The tooltip's Popup for the window of <paramref name="root"/>, made the first time (and after a window change).</summary>
    private static Popup PopupFor(XamlRoot root)
    {
        if (_popup is not null && _popup.XamlRoot == root) return _popup;
        if (_popup is not null) _popup.IsOpen = false;
        var bubble = (Border)XamlReader.Load(BubbleXaml);
        bubble.Padding = new Thickness(8, 5, 8, 7);
        bubble.BorderThickness = new Thickness(1);
        bubble.CornerRadius = Resource<CornerRadius>("OverlayCornerRadius");
        bubble.IsHitTestVisible = false;
        _label = (TextBlock)bubble.Child;
        _label.Style = Resource<Style>("CaptionTextBlockStyle");
        _label.TextWrapping = TextWrapping.Wrap;
        _label.MaxWidth = MaxTextWidth;
        _popup = new Popup
        {
            XamlRoot = root,
            Child = bubble,
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = false,
        };
        return _popup;
    }

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];
}
