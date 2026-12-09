using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PopGuy.Controls;
using PopGuy.Core.Toolbar;
using PopGuy.Platform.Windowing;
using PopGuy.Services;
using PopGuy.Toolbar;
using Windows.Graphics;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;
using DrawingRectangle = System.Drawing.Rectangle;
using VirtualKey = Windows.System.VirtualKey;

namespace PopGuy.FollowUp;

/// <summary>
/// One Follow-up window (macOS FollowUpView.swift, hosted by FollowUpPanelController.swift): the conversation that
/// started from a toolbar result. A normal WinUI window on the solid base background (the app theme through
/// <see cref="ThemeApplier"/>) that takes the foreground for typing, unlike the toolbar: a topmost tool window (no
/// taskbar button, not in Alt+Tab), so it cannot be minimized (nothing would bring it back) or maximized; it is
/// resizable down to <see cref="MinWidth"/> × <see cref="MinHeight"/>. The state comes from a
/// <see cref="FollowUpViewModel"/> over the Core <see cref="FollowUpSession"/>; the message rows and the action buttons
/// are built in code.
/// <para>
/// Closing: the header's Close, the title bar's close button and Alt+F4 ask with <see cref="FollowUpCloseTrigger.CloseButton"/>
/// (a pinned window closes, an unpinned one shows "Close this follow-up?"); Esc while the window is active asks with
/// <see cref="FollowUpCloseTrigger.Escape"/>; the window losing the foreground to another app asks with
/// <see cref="FollowUpCloseTrigger.ClickOutside"/> (macOS: a click outside the panel), except while
/// <see cref="IsPuttingBack"/>. Pinned windows ignore every trigger but Close. Discard closes, Keep hides the strip,
/// Pin pins.
/// </para>
/// <para>
/// Pin: the header's toggle pins (through the confirmation's Pin, so a showing strip closes) and unpins (the
/// confirmation comes back). A window opened pinned from the toolbar's Pin hides its input and action buttons until its
/// Follow-up button (absent when Follow-up is off in Settings); Copy / Put back and the selected-text header always show.
/// </para>
/// <para>
/// For the controller (FollowUpController), the whole API:
/// <list type="bullet">
/// <item><see cref="ShowAndActivate"/> places the window near the toolbar the first time and gives it the foreground
/// (<see cref="ShowWithoutActivation"/>: a pinned window with its input hidden leaves it to the source app);
/// <see cref="Position"/> is its top-left (the controller's cascade); <see cref="Hwnd"/> is its handle (the toolbar's
/// own-window guard).</item>
/// <item><see cref="PutBackRequested"/> and <see cref="CopyRequested"/> carry the text to paste into the source or to
/// put on the clipboard; the window writes neither itself. Put back shows only while <see cref="CanPutBack"/> (the
/// controller knows the source window) and the seed's source is editable.</item>
/// <item><see cref="IsPuttingBack"/>: the controller sets it around its paste. It disables Put back and stops the
/// window's deactivation (the source taking the foreground) from asking to close.</item>
/// <item><see cref="RequestClose"/>: a close trigger from outside (a new selection elsewhere). After a successful Put
/// back, <c>RequestClose(FollowUpCloseTrigger.PutBack)</c> shows an unpinned window's confirmation and leaves a
/// pinned one as it is (macOS).</item>
/// <item><see cref="ShowNotice"/>: a short note under the footer (a Put back that copied instead).</item>
/// <item><see cref="CloseWindow"/> closes at once (app exit); the window's <see cref="Window.Closed"/> event says it is
/// gone, however it closed. Closing stops the session's run.</item>
/// </list>
/// </para>
/// UI thread only. UNTRUSTED DATA: the selection, instructions and results go into plain text elements or through
/// <see cref="DiffView"/> and <see cref="MarkdownView"/> (plain runs), never through a markup parser, and are never logged.
/// </summary>
public sealed partial class FollowUpWindow : Window
{
    // The window's size in DIPs (macOS: a 440 × 460 card, at least 360 × 320, plus the title bar here).
    private const double DefaultWidth = 440;
    private const double DefaultHeight = 500;
    private const double MinWidth = 360;
    private const double MinHeight = 360;

    /// <summary>The space kept between the window and the work area's edges when it is placed.</summary>
    private const double EdgeInset = 8;

    /// <summary>How long a Copy button shows its checkmark (macOS: 500 ms).</summary>
    private static readonly TimeSpan CopiedDuration = TimeSpan.FromMilliseconds(500);

    private const string CopyGlyph = "";
    private const string CopiedGlyph = "";
    private const string PinGlyph = "\uE718";
    private const string UnpinGlyph = "\uE77A";

    private readonly FollowUpViewModel _viewModel;

    /// <summary>The row of each message, by message id (messages are only appended).</summary>
    private readonly Dictionary<Guid, MessageRow> _rows = [];

    private readonly List<ActionButton> _actionButtons = [];
    private IReadOnlyList<FollowUpActionItem>? _shownActions;

    // What the last sync showed, to scroll to the newest message only when it changed.
    private int _shownCount;
    private string? _shownLastText;
    private bool _shownRunning;
    private bool _scrollQueued;

    private bool _placed;
    private bool _activatedOnce;
    private bool _composing;
    private bool _closingByCode;
    private bool _closed;

    internal FollowUpWindow(FollowUpViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        Hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        // Settings → Appearance's theme; the system title bar follows it too (ApplyTitleBarTheme).
        ThemeApplier.Attach(this, RootGrid);
        ApplyTitleBarTheme();
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.IsResizable = true;
        }
        // Before the first show: a topmost tool window (no taskbar button). The toolbar's style, with activation
        // allowed again at once, since this window takes the foreground for typing.
        ToolbarWindowStyle.Apply(Hwnd);
        ToolbarWindowStyle.AllowActivation(Hwnd, allow: true);

        SelectedTextLabel.Text = viewModel.SelectedTextDisplay;
        HoverTooltip.SetText(SelectedTextHeader, viewModel.SelectedTextTooltip);
        HoverTooltip.SetText(CloseButton, "Close");
        HoverTooltip.SetText(StopButton, "Stop");
        HoverTooltip.SetText(CopyButton, "Copy");

        PinButton.Click += OnPinClick;
        RevealInputButton.Click += OnRevealInputClick;
        CloseButton.Click += OnCloseClick;
        DiscardButton.Click += OnDiscardClick;
        KeepButton.Click += OnKeepClick;
        ConfirmPinButton.Click += OnConfirmPinClick;
        SendButton.Click += OnSendClick;
        StopButton.Click += OnStopClick;
        CopyButton.Click += OnCopyClick;
        PutBackButton.Click += OnPutBackClick;
        InputBox.PreviewKeyDown += OnInputPreviewKeyDown;
        InputBox.TextChanged += OnInputTextChanged;
        InputBox.TextCompositionStarted += OnInputCompositionStarted;
        InputBox.TextCompositionEnded += OnInputCompositionEnded;
        InputBox.Loaded += OnInputLoaded;
        RootGrid.Loaded += OnRootLoaded;
        RootGrid.PreviewKeyDown += OnRootPreviewKeyDown;
        RootGrid.ActualThemeChanged += OnActualThemeChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Activated += OnActivated;
        Closed += OnClosed;
        _viewModel.Changed += Sync;

        Sync();
    }

    // Requests to the controller.

    /// <summary>Put back was clicked; the argument is the latest result, to paste into the source.</summary>
    public event Action<string>? PutBackRequested;

    /// <summary>A Copy was clicked (the footer's: the latest result; a message's: its Markdown text), for the clipboard.</summary>
    public event Action<string>? CopyRequested;

    // State from the controller.

    public nint Hwnd { get; }

    /// <summary>The conversation this window shows (its seed, its pin state).</summary>
    public FollowUpSession Session => _viewModel.Session;

    /// <summary>The controller can paste into the source (it knows the source window); false: no Put back.</summary>
    public bool CanPutBack
    {
        get => _viewModel.CanPutBack;
        set => _viewModel.CanPutBack = value;
    }

    /// <summary>
    /// A Put back is running (set by the controller around the paste): Put back is disabled, and the window losing the
    /// foreground (the paste gives it to the source) does not ask to close.
    /// </summary>
    public bool IsPuttingBack
    {
        get => _viewModel.IsPuttingBack;
        set => _viewModel.IsPuttingBack = value;
    }

    /// <summary>Shows <paramref name="text"/> under the footer; null hides it.</summary>
    public void ShowNotice(string? text) => _viewModel.Notice = string.IsNullOrEmpty(text) ? null : text;

    // Show and close.

    /// <summary>
    /// Shows the window and gives it the foreground, with the keyboard focus in the instruction input. The first time it
    /// is placed with its top-left corner at <paramref name="near"/>'s (the toolbar's frame, physical pixels), kept
    /// inside that monitor's work area; null: centered on the monitor with the pointer.
    /// </summary>
    public void ShowAndActivate(DrawingRectangle? near)
    {
        if (_closed) return;
        PlaceOnce(near);
        Activate();
        if (ToolbarWindowStyle.ForegroundWindow() != Hwnd) ToolbarWindowStyle.ForceForeground(Hwnd);
        InputBox.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// Shows the window placed as <see cref="ShowAndActivate"/> does, but leaves the foreground where it is (a pinned
    /// window whose input is hidden: there is nothing to type into, so the source app keeps the keyboard). A click on
    /// the window activates it.
    /// </summary>
    public void ShowWithoutActivation(DrawingRectangle? near)
    {
        if (_closed) return;
        PlaceOnce(near);
        AppWindow.Show(activateWindow: false);
        // Without Activate() nothing raises it: put it above the other topmost windows (an older Follow-up window
        // clicked since), still without activating.
        var bounds = ToolbarWindowStyle.WindowRect(Hwnd);
        if (!bounds.IsEmpty) ToolbarWindowStyle.SetBounds(Hwnd, bounds);
    }

    /// <summary>The window's top-left corner (physical pixels, the coordinates <see cref="Place"/> moves it in).</summary>
    public System.Drawing.Point Position => new(AppWindow.Position.X, AppWindow.Position.Y);

    private void PlaceOnce(DrawingRectangle? near)
    {
        if (_placed) return;
        _placed = true;
        Place(near);
    }

    /// <summary>
    /// Asks the session to close for <paramref name="trigger"/>, and closes when it agrees (a pinned window and the
    /// close button). An unpinned window shows its confirmation instead; a pinned one ignores every other trigger.
    /// </summary>
    public void RequestClose(FollowUpCloseTrigger trigger)
    {
        if (_closed || _closingByCode) return;
        if (_viewModel.RequestClose(trigger)) CloseWindow();
    }

    /// <summary>Closes the window now, without confirmation; the session's run stops.</summary>
    public void CloseWindow()
    {
        if (_closed || _closingByCode) return;
        _closingByCode = true;
        _viewModel.Detach();
        Close();
    }

    /// <summary>
    /// The title bar's close button and Alt+F4 are the close button: the window stays until the session agrees, asked
    /// on the next dispatcher turn (not from inside the Closing event).
    /// </summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closingByCode || _closed) return;
        args.Cancel = true;
        DispatcherQueue.TryEnqueue(() => RequestClose(FollowUpCloseTrigger.CloseButton));
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _viewModel.Detach();
        _viewModel.Changed -= Sync;
        PinButton.Click -= OnPinClick;
        RevealInputButton.Click -= OnRevealInputClick;
        CloseButton.Click -= OnCloseClick;
        DiscardButton.Click -= OnDiscardClick;
        KeepButton.Click -= OnKeepClick;
        ConfirmPinButton.Click -= OnConfirmPinClick;
        SendButton.Click -= OnSendClick;
        StopButton.Click -= OnStopClick;
        CopyButton.Click -= OnCopyClick;
        PutBackButton.Click -= OnPutBackClick;
        InputBox.PreviewKeyDown -= OnInputPreviewKeyDown;
        InputBox.TextChanged -= OnInputTextChanged;
        InputBox.TextCompositionStarted -= OnInputCompositionStarted;
        InputBox.TextCompositionEnded -= OnInputCompositionEnded;
        InputBox.Loaded -= OnInputLoaded;
        RootGrid.Loaded -= OnRootLoaded;
        RootGrid.PreviewKeyDown -= OnRootPreviewKeyDown;
        RootGrid.ActualThemeChanged -= OnActualThemeChanged;
        AppWindow.Closing -= OnAppWindowClosing;
        Activated -= OnActivated;
        Closed -= OnClosed;
    }

    /// <summary>
    /// The window lost the foreground to another app (macOS: a click outside the panel): asks to close, on the next
    /// dispatcher turn, once the new foreground window is known. PopGuy's own windows (another Follow-up window, a
    /// popup) do not count, nor a deactivation during a Put back.
    /// </summary>
    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            _activatedOnce = true;
            return;
        }
        if (!_activatedOnce || _closed || _closingByCode || _viewModel.IsPuttingBack) return;
        DispatcherQueue.TryEnqueue(() => CheckForegroundAfterDeactivation(ForegroundRetries));
    }

    /// <summary>Looks for the foreground window again this many times (about 50 ms apart) while there is none.</summary>
    private const int ForegroundRetries = 10;

    /// <summary>
    /// Asks to close when another app has the foreground. While activation moves between windows the foreground can
    /// be none for a moment; no further Deactivated event comes, so look again shortly instead of giving up.
    /// </summary>
    private void CheckForegroundAfterDeactivation(int retriesLeft)
    {
        if (_closed || _closingByCode || _viewModel.IsPuttingBack) return;
        var foreground = ToolbarWindowStyle.ForegroundWindow();
        if (foreground == 0)
        {
            if (retriesLeft > 0) RetryForegroundCheck(retriesLeft - 1);
            return;
        }
        if (ToolbarWindowStyle.ProcessIdOf(foreground) == (uint)Environment.ProcessId) return;
        RequestClose(FollowUpCloseTrigger.ClickOutside);
    }

    /// <summary>Runs the foreground check again after a short delay, back on the UI thread.</summary>
    private async void RetryForegroundCheck(int retriesLeft)
    {
        await Task.Delay(50);
        CheckForegroundAfterDeactivation(retriesLeft);
    }

    /// <summary>The default size (DIPs at that monitor's scale), at <paramref name="near"/>'s top-left or centered, inside the work area.</summary>
    private void Place(DrawingRectangle? near)
    {
        var anchor = near is { IsEmpty: false } rect ? rect.Location : ToolbarWindowStyle.CursorPosition();
        var work = DisplayArea.GetFromPoint(new PointInt32(anchor.X, anchor.Y), DisplayAreaFallback.Nearest).WorkArea;
        var scale = MonitorInfo.Scale(anchor);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Px(MinWidth, scale);
            presenter.PreferredMinimumHeight = Px(MinHeight, scale);
        }
        var inset = Px(EdgeInset, scale);
        var width = Math.Max(1, Math.Min(Px(DefaultWidth, scale), work.Width - 2 * inset));
        var height = Math.Max(1, Math.Min(Px(DefaultHeight, scale), work.Height - 2 * inset));
        int x, y;
        if (near is { IsEmpty: false })
        {
            var origin = FollowUpPlacement.ClampedOrigin(
                anchor, new System.Drawing.Size(width, height),
                new DrawingRectangle(work.X, work.Y, work.Width, work.Height), inset);
            x = origin.X;
            y = origin.Y;
        }
        else
        {
            x = work.X + (work.Width - width) / 2;
            y = work.Y + (work.Height - height) / 2;
        }
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    private static int Px(double dips, double scale) => (int)Math.Round(dips * scale);

    // State → view.

    private void Sync()
    {
        if (_closed) return;
        var vm = _viewModel;
        ConfirmStrip.Visibility = ToVisibility(vm.IsConfirmingClose);
        SyncPinButton();
        InputArea.Visibility = ToVisibility(vm.IsInputRevealed);
        RevealInputButton.Visibility = ToVisibility(vm.ShowsRevealInput);
        SendButton.Visibility = ToVisibility(!vm.IsRunning);
        StopButton.Visibility = ToVisibility(vm.IsRunning);
        SyncSendButton();
        PutBackButton.Visibility = ToVisibility(vm.ShowsPutBack);
        PutBackButton.IsEnabled = !vm.IsPuttingBack;
        HoverTooltip.SetText(PutBackButton, vm.ShowsPutBack ? vm.PutBackTooltip : null);
        NoticeText.Text = vm.Notice ?? "";
        NoticeText.Visibility = ToVisibility(vm.Notice is not null);
        SyncActions();
        SyncMessages();
    }

    /// <summary>The Pin toggle shows what a click does: Pin while unpinned, Unpin while pinned.</summary>
    private void SyncPinButton()
    {
        var label = _viewModel.IsPinned ? "Unpin" : "Pin";
        PinIcon.Glyph = _viewModel.IsPinned ? UnpinGlyph : PinGlyph;
        AutomationProperties.SetName(PinButton, label);
        HoverTooltip.SetText(PinButton, label);
    }

    /// <summary>Send is enabled with text to send while idle; its tooltip says why not when there is no Follow-up model.</summary>
    private void SyncSendButton()
    {
        SendButton.IsEnabled = _viewModel.CanSend;
        HoverTooltip.SetText(SendWrapper, _viewModel.IsRunning ? null : _viewModel.InstructionDisabledReason ?? "Send");
    }

    private void SyncMessages()
    {
        var vm = _viewModel;
        var messages = vm.Messages;
        foreach (var message in messages)
        {
            if (!_rows.TryGetValue(message.Id, out var row))
            {
                row = new MessageRow(this, message.Role);
                _rows[message.Id] = row;
                // In the tree before the first update: the diff reads its colours for the row's theme.
                MessageList.Children.Add(row.Root);
            }
            row.Update(message, vm);
        }
        var lastText = messages.Count > 0 ? messages[^1].Text : null;
        if (messages.Count != _shownCount || !string.Equals(lastText, _shownLastText, StringComparison.Ordinal)
            || vm.IsRunning != _shownRunning)
        {
            _shownCount = messages.Count;
            _shownLastText = lastText;
            _shownRunning = vm.IsRunning;
            ScrollToEndSoon();
        }
    }

    /// <summary>Scrolls to the newest message once the layout has the new content (a low-priority dispatcher turn).</summary>
    private void ScrollToEndSoon()
    {
        if (_scrollQueued) return;
        _scrollQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _scrollQueued = false;
            if (_closed) return;
            MessageScroll.UpdateLayout();
            MessageScroll.ChangeView(null, MessageScroll.ScrollableHeight, null, disableAnimation: true);
        });
    }

    /// <summary>Rebuilds the action buttons when the list changed; enables them and shows the running one's spinner.</summary>
    private void SyncActions()
    {
        var vm = _viewModel;
        if (!ReferenceEquals(vm.Actions, _shownActions))
        {
            _shownActions = vm.Actions;
            foreach (var old in _actionButtons) old.Button.Click -= OnActionClick;
            _actionButtons.Clear();
            ActionRow.Children.Clear();
            foreach (var item in vm.Actions)
            {
                var action = new ActionButton(item);
                action.Button.Click += OnActionClick;
                _actionButtons.Add(action);
                ActionRow.Children.Add(action.Wrapper);
            }
        }
        ActionScroll.Visibility = ToVisibility(_actionButtons.Count > 0);
        foreach (var action in _actionButtons)
        {
            var reason = vm.ActionDisabledReason(action.Item.Id);
            action.Button.IsEnabled = !vm.IsRunning && reason is null;
            HoverTooltip.SetText(action.Wrapper, reason);
            action.SetRunning(vm.IsRunning && action.Item.Id == vm.RunningActionId);
        }
    }

    private static Visibility ToVisibility(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    // Clicks.

    private void OnCloseClick(object sender, RoutedEventArgs e) => RequestClose(FollowUpCloseTrigger.CloseButton);

    private void OnPinClick(object sender, RoutedEventArgs e) => _viewModel.TogglePin();

    /// <summary>
    /// The Follow-up button of a pinned window opened with its input hidden: shows the input and gives the window the
    /// foreground (it was shown without it), then focuses the input once it is laid out.
    /// </summary>
    private void OnRevealInputClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RevealInput();
        Activate();
        if (ToolbarWindowStyle.ForegroundWindow() != Hwnd) ToolbarWindowStyle.ForceForeground(Hwnd);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed) InputBox.Focus(FocusState.Programmatic);
        });
    }

    private void OnDiscardClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Confirm(FollowUpCloseChoice.Discard)) CloseWindow();
    }

    private void OnKeepClick(object sender, RoutedEventArgs e)
    {
        _viewModel.Confirm(FollowUpCloseChoice.Keep);
        InputBox.Focus(FocusState.Programmatic);
    }

    private void OnConfirmPinClick(object sender, RoutedEventArgs e) => _viewModel.Confirm(FollowUpCloseChoice.Pin);

    private void OnSendClick(object sender, RoutedEventArgs e) => SendDraft();

    private void OnStopClick(object sender, RoutedEventArgs e) => _viewModel.Stop();

    private void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FollowUpActionItem item }) _viewModel.Run(item.Id);
    }

    /// <summary>The footer's Copy: the latest finished result (a streaming one is skipped).</summary>
    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        CopyRequested?.Invoke(_viewModel.LatestResult);
        FlashCopied(CopyIcon);
    }

    private void OnPutBackClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsPuttingBack || !_viewModel.ShowsPutBack) return;
        _viewModel.Notice = null;
        PutBackRequested?.Invoke(_viewModel.LatestResult);
    }

    /// <summary>A message's Copy as Markdown: its raw text (an AI result's Markdown source, a user message's instruction).</summary>
    private void CopyMessage(string text, FontIcon icon)
    {
        if (text.Length == 0) return;
        CopyRequested?.Invoke(text);
        FlashCopied(icon);
    }

    /// <summary>The Copy icon shows a checkmark briefly; a second click restarts it.</summary>
    private async void FlashCopied(FontIcon icon)
    {
        var stamp = (icon.Tag is int previous ? previous : 0) + 1;
        icon.Tag = stamp;
        icon.Glyph = CopiedGlyph;
        await Task.Delay(CopiedDuration);
        if (!_closed && icon.Tag is int current && current == stamp) icon.Glyph = CopyGlyph;
    }

    // Input.

    /// <summary>Sends the draft (Enter or Send); the input keeps the focus.</summary>
    private void SendDraft()
    {
        // TextChanged may not have run yet for the last keys typed.
        _viewModel.Draft = InputBox.Text;
        if (_viewModel.CanSend && _viewModel.Send(InputBox.Text)) InputBox.Text = "";
        InputBox.Focus(FocusState.Programmatic);
    }

    private void OnInputTextChanged(object sender, TextChangedEventArgs e)
    {
        _viewModel.Draft = InputBox.Text;
        SyncSendButton();
    }

    /// <summary>
    /// Enter sends and is handled, so it never adds a line; Shift+Enter is left to the text box (it adds a line) and
    /// never sends. Enter during an IME composition belongs to the IME.
    /// </summary>
    private void OnInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _composing || IsDown(VirtualKey.Shift)) return;
        e.Handled = true;
        SendDraft();
    }

    private void OnInputCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args) => _composing = true;

    private void OnInputCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args) => _composing = false;

    private void OnInputLoaded(object sender, RoutedEventArgs e) => InputBox.Focus(FocusState.Programmatic);

    /// <summary>Esc while the window is active asks to close (not during an IME composition, which Esc cancels).</summary>
    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || _composing) return;
        e.Handled = true;
        RequestClose(FollowUpCloseTrigger.Escape);
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    // Theme.

    /// <summary>The diff colours are set on the runs: a theme switch builds them again. The title bar follows.</summary>
    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_closed) return;
        ApplyTitleBarTheme();
        foreach (var row in _rows.Values) row.RefreshTheme();
    }

    /// <summary>The rows built before the window's tree was live: their diff colours are read again for its theme.</summary>
    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows.Values) row.RefreshTheme();
    }

    /// <summary>The system title bar in the content's theme (by itself it follows Windows' theme, not the app setting).</summary>
    private void ApplyTitleBarTheme() =>
        AppWindow.TitleBar.PreferredTheme = RootGrid.ActualTheme == ElementTheme.Light ? TitleBarTheme.Light : TitleBarTheme.Dark;

    private Style Resource(string key) => (Style)RootGrid.Resources[key];

    // Rows.

    /// <summary>One action button (macOS ToolbarActionButton): icon and title, a spinner in place of the icon while it runs.</summary>
    private sealed class ActionButton
    {
        private readonly FrameworkElement _icon;
        private readonly ProgressRing _ring;

        public ActionButton(FollowUpActionItem item)
        {
            Item = item;
            _icon = item.Emoji is { } emoji
                ? new TextBlock { Text = emoji, VerticalAlignment = VerticalAlignment.Center }
                : new FontIcon { FontSize = 14, Glyph = item.Glyph ?? "" };
            _ring = new ProgressRing { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed };
            var cell = new Grid();
            cell.Children.Add(_icon);
            cell.Children.Add(_ring);
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(cell);
            content.Children.Add(new TextBlock { Text = item.Label, VerticalAlignment = VerticalAlignment.Center });
            Button = new Button
            {
                Content = content,
                Tag = item,
                AllowFocusOnInteraction = false,
                Style = (Style)Application.Current.Resources["PanelButtonStyle"],
            };
            AutomationProperties.SetName(Button, item.Label);
            // The transparent wrapper takes the pointer, so the reason's tooltip still shows while the button is disabled.
            Wrapper = new Grid { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent) };
            Wrapper.Children.Add(Button);
        }

        public FollowUpActionItem Item { get; }

        public Button Button { get; }

        public Grid Wrapper { get; }

        public void SetRunning(bool running)
        {
            _icon.Visibility = ToVisibility(!running);
            _ring.IsActive = running;
            _ring.Visibility = ToVisibility(running);
        }
    }

    /// <summary>
    /// One message's row (macOS FollowUpView.userMessage / aiMessage): a user message is a right-aligned bubble with
    /// its Copy as Markdown; an AI message is a card with the Diff/Text toggle (or a spinner while streaming), Copy as
    /// Markdown, and its body: the error, "Working…", plain text (streaming or stopped output, or without "Preserve
    /// formatting"), the inline diff, or the rendered Markdown. Built once, updated in place.
    /// </summary>
    private sealed class MessageRow
    {
        private readonly FollowUpWindow _owner;
        private readonly FollowUpRole _role;
        private readonly FontIcon _copyIcon = new() { FontSize = 12, Glyph = CopyGlyph };
        private readonly Button _copyButton;
        private readonly TextBlock _plain;

        // AI only.
        private readonly Grid? _toggle;
        private readonly Button? _diffOption;
        private readonly Button? _textOption;
        private readonly ProgressRing? _ring;
        private readonly RichTextBlock? _diffBlock;
        private readonly RichTextBlock? _markdownBlock;
        private readonly DiffView? _diffView;
        private readonly MarkdownView? _markdownView;
        private readonly Grid? _errorRow;
        private readonly TextBlock? _errorText;
        private readonly TextBlock? _working;
        private readonly TextBlock? _stopped;

        private FollowUpMessage? _message;

        public MessageRow(FollowUpWindow owner, FollowUpRole role)
        {
            _owner = owner;
            _role = role;
            _copyButton = new Button
            {
                Content = _copyIcon,
                AllowFocusOnInteraction = false,
                VerticalAlignment = VerticalAlignment.Top,
                Style = owner.Resource("MessageIconButtonStyle"),
            };
            AutomationProperties.SetName(_copyButton, "Copy as Markdown");
            HoverTooltip.SetText(_copyButton, "Copy as Markdown");
            _copyButton.Click += (_, _) =>
            {
                if (_message is { } message) _owner.CopyMessage(message.Text, _copyIcon);
            };
            _plain = NoFlyouts(new TextBlock { Style = owner.Resource("MessageTextStyle") });

            if (role == FollowUpRole.User)
            {
                Root = UserRoot(owner);
                return;
            }

            _diffOption = ToggleOption(owner, "Diff", diff: true);
            _textOption = ToggleOption(owner, "Text", diff: false);
            Grid.SetColumn(_textOption, 1);
            _toggle = new Grid { Style = owner.Resource("DiffToggleTrackStyle"), HorizontalAlignment = HorizontalAlignment.Left };
            _toggle.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _toggle.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _toggle.Children.Add(_diffOption);
            _toggle.Children.Add(_textOption);
            _ring = new ProgressRing
            {
                Width = 16,
                Height = 16,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _diffBlock = NoFlyouts(new RichTextBlock { Style = owner.Resource("MessageRichTextStyle") });
            _markdownBlock = NoFlyouts(new RichTextBlock { Style = owner.Resource("MessageRichTextStyle") });
            // The Follow-up diff has no accept/reject (macOS): a click on a change does nothing.
            _diffView = new DiffView(_diffBlock, _ => { });
            _markdownView = new MarkdownView(_markdownBlock);
            _errorText = NoFlyouts(new TextBlock { Style = owner.Resource("MessageErrorTextStyle") });
            Grid.SetColumn(_errorText, 1);
            _errorRow = new Grid { ColumnSpacing = 6 };
            _errorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _errorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _errorRow.Children.Add(new FontIcon
            {
                FontSize = 12,
                Glyph = "",
                Margin = new Thickness(0, 3, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Style = owner.Resource("MessageErrorIconStyle"),
            });
            _errorRow.Children.Add(_errorText);
            _working = new TextBlock { Style = owner.Resource("MessageSecondaryTextStyle"), Text = "Working…" };
            _stopped = new TextBlock { Style = owner.Resource("MessageSecondaryTextStyle"), Text = "Stopped" };
            Root = AiRoot(owner);
        }

        public FrameworkElement Root { get; }

        public void Update(FollowUpMessage message, FollowUpViewModel vm)
        {
            _message = message;
            _plain.FontSize = vm.ResultFontSize;
            _plain.LineHeight = vm.ResultLineHeight;
            if (_role == FollowUpRole.User)
            {
                SetText(_plain, message.Text);
                _copyButton.IsEnabled = message.Text.Length > 0;
                return;
            }

            var segments = vm.DiffSegments(message);
            var showsDiff = segments is not null && vm.ShowsDiff(message);
            _toggle!.Visibility = ToVisibility(segments is not null);
            if (segments is not null)
            {
                SetStyle(_diffOption!, showsDiff ? "DiffToggleSelectedOptionStyle" : "DiffToggleOptionStyle");
                SetStyle(_textOption!, showsDiff ? "DiffToggleOptionStyle" : "DiffToggleSelectedOptionStyle");
            }
            var spinning = segments is null && message.IsStreaming;
            _ring!.IsActive = spinning;
            _ring.Visibility = ToVisibility(spinning);
            _copyButton.Visibility = ToVisibility(!message.IsStreaming);
            _copyButton.IsEnabled = message.Text.Length > 0;
            _diffBlock!.FontSize = vm.ResultFontSize;
            _markdownBlock!.FontSize = vm.ResultFontSize;

            var body = message switch
            {
                { IsError: true } => Body.Error,
                { IsStreaming: true, Text.Length: 0 } => Body.Working,
                // Partial output stays plain text: incomplete Markdown is unsafe to parse.
                { IsStreaming: true } or { IsStopped: true } => Body.Plain,
                _ when showsDiff => Body.Diff,
                _ when vm.PreserveFormatting => Body.Markdown,
                _ => Body.Plain,
            };
            _errorRow!.Visibility = ToVisibility(body == Body.Error);
            _working!.Visibility = ToVisibility(body == Body.Working);
            _plain.Visibility = ToVisibility(body == Body.Plain);
            _diffBlock.Visibility = ToVisibility(body == Body.Diff);
            _markdownBlock.Visibility = ToVisibility(body == Body.Markdown);
            _stopped!.Visibility = ToVisibility(message.IsStopped);
            switch (body)
            {
                case Body.Error:
                    SetText(_errorText!, message.Text);
                    break;
                case Body.Plain:
                    SetText(_plain, message.Text);
                    break;
                case Body.Diff:
                    _diffView!.Show(segments!, FollowUpViewModel.NoRejectedHunks);
                    break;
                case Body.Markdown:
                    _markdownView!.Show(message.Text);
                    break;
            }
        }

        /// <summary>The theme switched: the diff's colours are built again.</summary>
        public void RefreshTheme() => _diffView?.Refresh();

        private enum Body { Plain, Working, Error, Diff, Markdown }

        /// <summary>A right-aligned bubble with the instruction or the action name, its Copy on its left.</summary>
        private Grid UserRoot(FollowUpWindow owner)
        {
            _plain.Margin = new Thickness(10, 6, 10, 6);
            var bubble = new Grid();
            bubble.Children.Add(new Border { Style = owner.Resource("UserBubbleFillStyle") });
            bubble.Children.Add(_plain);
            Grid.SetColumn(bubble, 1);
            var root = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(40, 0, 0, 0),
                ColumnSpacing = 6,
            };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.Children.Add(_copyButton);
            root.Children.Add(bubble);
            return root;
        }

        /// <summary>The card: the toggle or spinner and Copy, the body, then "Stopped" for a stopped run.</summary>
        private Border AiRoot(FollowUpWindow owner)
        {
            var leading = new Grid { VerticalAlignment = VerticalAlignment.Center };
            leading.Children.Add(_toggle!);
            leading.Children.Add(_ring!);
            Grid.SetColumn(_copyButton, 1);
            var header = new Grid { MinHeight = 28 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(leading);
            header.Children.Add(_copyButton);

            var body = new Grid();
            body.Children.Add(_errorRow!);
            body.Children.Add(_working!);
            body.Children.Add(_plain);
            body.Children.Add(_diffBlock!);
            body.Children.Add(_markdownBlock!);

            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(header);
            stack.Children.Add(body);
            stack.Children.Add(_stopped!);
            return new Border { Style = owner.Resource("AiMessageCardStyle"), Child = stack };
        }

        private Button ToggleOption(FollowUpWindow owner, string title, bool diff)
        {
            var button = new Button
            {
                Content = title,
                AllowFocusOnInteraction = false,
                Style = owner.Resource("DiffToggleOptionStyle"),
            };
            AutomationProperties.SetName(button, title);
            button.Click += (_, _) =>
            {
                if (_message is { } message) _owner._viewModel.SetShowsDiff(message.Id, diff);
            };
            return button;
        }

        private void SetStyle(Button button, string key)
        {
            var style = _owner.Resource(key);
            if (!ReferenceEquals(button.Style, style)) button.Style = style;
        }

        /// <summary>Selectable text without the default context and selection menus (they attach default tooltips).</summary>
        private static TextBlock NoFlyouts(TextBlock block)
        {
            block.ContextFlyout = null;
            block.SelectionFlyout = null;
            return block;
        }

        private static RichTextBlock NoFlyouts(RichTextBlock block)
        {
            block.ContextFlyout = null;
            block.SelectionFlyout = null;
            return block;
        }

        /// <summary>Sets the text only when it changed (a streamed message refreshes about every 50 ms).</summary>
        private static void SetText(TextBlock block, string text)
        {
            if (!string.Equals(block.Text, text, StringComparison.Ordinal)) block.Text = text;
        }
    }
}
