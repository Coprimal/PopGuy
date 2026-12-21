using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using PopGuy.Controls;
using PopGuy.Core.Actions;
using PopGuy.Core.Dictionaries;
using PopGuy.Core.Text;
using PopGuy.Core.Toolbar;
using PopGuy.Services;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;
using VirtualKey = Windows.System.VirtualKey;
using UISettings = Windows.UI.ViewManagement.UISettings;

namespace PopGuy.Toolbar;

/// <summary>
/// The toolbar's content (macOS <c>ToolbarView.swift</c>): the action bar and the body, bound to
/// <see cref="ViewModel"/>; its clicks go to the view model. No window code: <see cref="ToolbarWindow"/> hosts it (size,
/// position, activation, drag, the foreground hand-back), and the Settings window can show it as a preview. The window
/// follows the text boxes (<see cref="TextBoxes"/>, <see cref="TextBoxShown"/>) and the menus
/// (<see cref="MenuOpened"/>, <see cref="MenuClosed"/>). UI thread only.
/// </summary>
public sealed partial class ToolbarView : UserControl
{
    /// <summary>The body's minimum width, so a short bar does not wrap the result into a narrow column (spec-1 §3.3).</summary>
    private const double MinBodyWidth = 340;

    /// <summary>The result panel's left and right padding together (12 + 12 DIP in the XAML).</summary>
    private const double ResultHorizontalPadding = 24;

    /// <summary>How long Copy shows "Copied" (macOS: the checkmark for 500 ms).</summary>
    private static readonly TimeSpan CopiedInterval = TimeSpan.FromMilliseconds(500);

    private static readonly ActionIdentifier TranslateId = ActionIdentifier.Builtin(ActionKind.Translate);

    /// <summary>The Speak button's glyph while playing (macOS stop.fill; the Stop button's glyph).</summary>
    private const string StopGlyph = "\uE71A";

    /// <summary>The menu's glyphs: More actions (the bar's More button), its chevron, and the system buttons'.</summary>
    private const string MoreGlyph = "\uE700";
    private const string ChevronGlyph = "\uE76C";
    private const string IgnoreSiteGlyph = "\uF140";
    private const string IgnoreAppGlyph = "\uE7ED";
    private const string SettingsGlyph = "\uE713";

    private readonly DispatcherQueueTimer _copiedTimer;
    private readonly DiffView _diffView;
    private readonly MarkdownView _markdownView;
    private ToolbarViewModel _viewModel = null!;
    private bool _closed;
    private Storyboard? _diffThumbStoryboard;
    private double _diffThumbTarget;

    /// <summary>The action row's buttons (the actions and the Translate picker): disabled while an action runs.</summary>
    private readonly List<Button> _rowButtons = [];

    /// <summary>
    /// The parts of a speech button on the row (Speak or a Speech custom action): it follows the Speak phase (its title,
    /// then Stop with a spinner while loading; Speak also shows the stop glyph while playing), and stays enabled while an
    /// action runs (macOS).
    /// </summary>
    private sealed record SpeakButtonParts(Button Button, FrameworkElement Icon, ProgressRing Ring, TextBlock? Label);

    private readonly List<SpeakButtonParts> _speakButtons = [];

    /// <summary>The "Menu" style's rows (actions, More actions, system rows), while the menu is built.</summary>
    private readonly List<Button> _menuButtons = [];

    /// <summary>The Translate picker's menu and code, while Translate is on the row.</summary>
    private MenuFlyout? _languageMenu;
    private TextBlock? _languageLabel;
#if HAS_UNO

    /// <summary>LINUX: the menus open in their own window (Uno draws a flyout inside the toolbar's card).</summary>
    private readonly ToolbarMenuPopup _popup = new();

    /// <summary>LINUX: Uno keeps a named element only weakly once it leaves the tree; the detached More menu stays here.</summary>
    private MenuFlyout? _moreMenu;
#endif

    /// <summary>Which text boxes show, as last seen (the view model raises every state property on each refresh).</summary>
    private bool _promptShown;
    private bool _editorShown;

    /// <summary>A body fit is queued for after the current bindings (<see cref="QueueFitBodyWidth"/>).</summary>
    private bool _bodyFitQueued;

    public ToolbarView()
    {
        InitializeComponent();

        _copiedTimer = DispatcherQueue.CreateTimer();
        _copiedTimer.Interval = CopiedInterval;
        _copiedTimer.IsRepeating = false;
        _copiedTimer.Tick += OnCopiedTick;

        // Brushes set in code follow Settings → Appearance's theme (the root's forced theme), not the system's.
        Loaded += OnThemeBrushesInvalidated;
        ActualThemeChanged += OnThemeBrushesInvalidated;

        CloseButton.Click += OnCloseClick;
        StopButton.Click += OnStopClick;
        CopyButton.Click += OnCopyClick;
        PasteBackButton.Click += OnPasteBackClick;
        RegenerateButton.Click += OnRegenerateClick;
        FollowUpButton.Click += OnFollowUpClick;
        PinButton.Click += OnPinClick;
        RetryButton.Click += OnRegenerateClick;
        CloseAnywayButton.Click += OnCloseAnywayClick;
        DisableConfirmButton.Click += OnDisableConfirmClick;
        KeepOpenButton.Click += OnKeepOpenClick;
        DiffModeButton.Click += OnDiffModeClick;
        TextModeButton.Click += OnTextModeClick;
        EditButton.Click += OnEditClick;
        DoneButton.Click += OnDoneClick;
        PromptRunButton.Click += OnPromptRunClick;
        PromptCancelButton.Click += OnPromptCancelClick;
        SettingsButton.Click += OnSettingsClick;
        IgnoreSiteButton.Click += OnIgnoreSiteClick;
        IgnoreAppButton.Click += OnIgnoreAppClick;
        IgnoreConfirmButton.Click += OnIgnoreConfirmClick;
        IgnoreCancelButton.Click += OnIgnoreCancelClick;
        ListenAgainButton.Click += OnListenAgainClick;
        LogoCardButton.Click += OnLogoCardClick;
        Lookup.ListenRequested += OnLookupListen;
        MoreMenu.Opening += OnMoreMenuOpening;
        MoreMenu.Closed += OnMenuClosed;
#if HAS_UNO
        _moreMenu = MoreMenu;
        MoreButton.Flyout = null;
        MoreButton.Click += OnMoreButtonClick;
#endif
        // Opened beside the menu's More actions row: hovering another row still reaches it (and closes the menu).
        MoreMenu.OverlayInputPassThroughElement = MenuList;
        // The icon-only buttons' titles (the actions get theirs with the row); macOS toolbarTooltip.
        HoverTooltip.SetText(MoreButton, "More actions");
        HoverTooltip.SetText(IgnoreSiteButton, "Ignore this site");
        HoverTooltip.SetText(IgnoreAppButton, "Ignore this app");
        HoverTooltip.SetText(SettingsButton, "Settings");
        HoverTooltip.SetText(CloseButton, "Close");
        HoverTooltip.SetText(LogoCardButton, "Open PopGuy");
        HoverTooltip.SetText(EditButton, "Edit");
        HoverTooltip.SetText(RegenerateButton, "Regenerate");
        HoverTooltip.SetText(PinButton, "Pin");
        HoverTooltip.SetText(ListenAgainButton, "Listen again");
        HoverTooltip.SetText(DiffToggleRow, "Click a highlighted change to revert or restore it");
        PromptBox.TextChanged += OnPromptTextChanged;
        EditBox.TextChanged += OnEditTextChanged;
        // Before the text box's own handling: Enter would already be a new line in KeyDown.
        PromptBox.PreviewKeyDown += OnInputPreviewKeyDown;
#if HAS_UNO
        PopGuy.Shims.UnoKeyInput.StopTextInputWhenHandled(PromptBox);
#endif
        _diffView = new DiffView(DiffBlock, OnHunkClick);
        _markdownView = new MarkdownView(MarkdownBlock);

        // Esc reaches the toolbar only while it is activated (text input): the focus is in one of the text boxes.
        Card.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnCardKeyDown), true);
        Bar.SizeChanged += OnBarSizeChanged;
    }

    /// <summary>The state shown. Set it once, before the view is shown; the bindings start at once.</summary>
    public ToolbarViewModel ViewModel
    {
        get => _viewModel;
        set
        {
            if (_closed || ReferenceEquals(_viewModel, value)) return;
            if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel = value;
            _viewModel.PropertyChanged += OnViewModelChanged;
            SyncDiffMode(animate: false);
            RebuildActionRow();
            RebuildMenuList();
            SyncLookup();
            SyncSelectedTextTooltip();
            Lookup.SetSpeakState(_viewModel.SpeakPhase, _viewModel.CanReplaySpeak);
            UpdateBindings();
        }
    }

    /// <summary>The text boxes that take focus (prompt, edit): the window's text input.</summary>
    public IReadOnlyList<TextBox> TextBoxes => [PromptBox, EditBox];

    /// <summary>The inline actions' buttons, in row order: the Settings layout editor hit-tests them.</summary>
    internal IEnumerable<(ActionIdentifier Id, FrameworkElement Button)> ActionButtons =>
        _rowButtons.Where(b => b.Tag is ToolbarActionItem).Select(b => (((ToolbarActionItem)b.Tag).Id, (FrameworkElement)b));

    /// <summary>A text box opened (true) or closed (false), after its text was reset or seeded.</summary>
    public event Action<TextBox, bool>? TextBoxShown;

    /// <summary>More actions or the Translate picker is opening (popup windows that take the foreground while open).</summary>
    public event Action? MenuOpened;

    /// <summary>The menu that was open closed.</summary>
    public event Action? MenuClosed;

    /// <summary>
    /// Updates the bindings now. x:Bind bindings start on Loading, which the content of a never-activated window does
    /// not get (VM QA: every state panel showed at once); the window calls this before it reads the size.
    /// </summary>
    public void UpdateBindings() => Bindings.Update();

    /// <summary><paramref name="box"/> (one of <see cref="TextBoxes"/>) shows.</summary>
    public bool IsTextBoxShown(TextBox box) =>
        box == PromptBox ? ViewModel.IsPromptInputActive : ViewModel.ShowsEditor;

    /// <summary>Closes More actions and the Translate picker.</summary>
    public void CloseMenus()
    {
#if HAS_UNO
        // The flyouts are never attached on Linux (Uno's Hide of the detached More menu throws): only the menu window shows.
        _popup.Close();
#else
        MoreMenu.Hide();
        _languageMenu?.Hide();
#endif
    }

    /// <summary>Stops the view (its window closed): it no longer follows the view model or handles its controls.</summary>
    public void Detach()
    {
        if (_closed) return;
        _closed = true;
        _copiedTimer.Stop();
        _copiedTimer.Tick -= OnCopiedTick;
        Loaded -= OnThemeBrushesInvalidated;
        ActualThemeChanged -= OnThemeBrushesInvalidated;
        CloseButton.Click -= OnCloseClick;
        StopButton.Click -= OnStopClick;
        CopyButton.Click -= OnCopyClick;
        PasteBackButton.Click -= OnPasteBackClick;
        RegenerateButton.Click -= OnRegenerateClick;
        FollowUpButton.Click -= OnFollowUpClick;
        PinButton.Click -= OnPinClick;
        RetryButton.Click -= OnRegenerateClick;
        CloseAnywayButton.Click -= OnCloseAnywayClick;
        DisableConfirmButton.Click -= OnDisableConfirmClick;
        KeepOpenButton.Click -= OnKeepOpenClick;
        DiffModeButton.Click -= OnDiffModeClick;
        TextModeButton.Click -= OnTextModeClick;
        EditButton.Click -= OnEditClick;
        DoneButton.Click -= OnDoneClick;
        PromptRunButton.Click -= OnPromptRunClick;
        PromptCancelButton.Click -= OnPromptCancelClick;
        SettingsButton.Click -= OnSettingsClick;
        IgnoreSiteButton.Click -= OnIgnoreSiteClick;
        IgnoreAppButton.Click -= OnIgnoreAppClick;
        IgnoreConfirmButton.Click -= OnIgnoreConfirmClick;
        IgnoreCancelButton.Click -= OnIgnoreCancelClick;
        ListenAgainButton.Click -= OnListenAgainClick;
        LogoCardButton.Click -= OnLogoCardClick;
        Lookup.ListenRequested -= OnLookupListen;
        Lookup.Detach();
        MoreMenu.Opening -= OnMoreMenuOpening;
        MoreMenu.Closed -= OnMenuClosed;
#if HAS_UNO
        MoreButton.Click -= OnMoreButtonClick;
        _popup.Dispose();
        _moreMenu = null;
#endif
        ClearMenu(MoreMenu);
        PromptBox.TextChanged -= OnPromptTextChanged;
        EditBox.TextChanged -= OnEditTextChanged;
        PromptBox.PreviewKeyDown -= OnInputPreviewKeyDown;
        foreach (var button in _rowButtons) button.Click -= OnActionClick;
        ClearMenuList();
        if (_languageMenu is not null)
        {
            _languageMenu.Opening -= OnLanguageMenuOpening;
            _languageMenu.Closed -= OnMenuClosed;
            ClearMenu(_languageMenu);
        }
        if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelChanged;
        Bar.SizeChanged -= OnBarSizeChanged;
    }

    /// <summary>Enter runs the prompt; Shift+Enter falls through as a new line (the editor keeps Enter).</summary>
    private void OnInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_closed || e.Key != VirtualKey.Enter) return;
        if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)) return;
        e.Handled = true;
        ViewModel.SubmitPrompt();
    }

    private void OnCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_closed || e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        ViewModel.RequestEscape();
    }

    // The boxes' text: drafts and the edit buffer keep "\n" line breaks (a WinUI TextBox returns a bare "\r").

    private void OnPromptTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_closed) return;
        ViewModel.PromptDraft = LineEndings.ToLf(PromptBox.Text);
        PromptRunButton.IsEnabled = ViewModel.PromptDraft.Trim().Length > 0;
    }

    private void OnEditTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_closed && ViewModel.IsEditing) ViewModel.SetEditText(LineEndings.ToLf(EditBox.Text));
    }

    // The action row: built from the view model's items (the row is dynamic, from the settings). A divider goes between
    // two actions, and Translate carries its target-language picker (macOS actionBar).

    private void RebuildActionRow()
    {
        foreach (var button in _rowButtons) button.Click -= OnActionClick;
        _rowButtons.Clear();
        _speakButtons.Clear();
        if (_languageMenu is not null)
        {
            _languageMenu.Opening -= OnLanguageMenuOpening;
            _languageMenu.Closed -= OnMenuClosed;
            ClearMenu(_languageMenu);
            _languageMenu = null;
            _languageLabel = null;
        }
        ActionRow.Children.Clear();
        foreach (var item in ViewModel.Actions)
        {
            if (ActionRow.Children.Count > 0) ActionRow.Children.Add(Divider());
            var button = ActionButton(item);
            if (item.Id != TranslateId)
            {
                ActionRow.Children.Add(button);
                continue;
            }
            var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            group.Children.Add(button);
            group.Children.Add(LanguagePicker());
            ActionRow.Children.Add(group);
        }
    }

    /// <summary>An action's button: the icon and the title (labeledActionIDs), else the icon with the title as its tooltip.</summary>
    private Button ActionButton(ToolbarActionItem item)
    {
        var icon = Icon(item);
        FrameworkElement content = icon;
        ProgressRing? ring = null;
        TextBlock? label = null;
        if (item.IsSpeech)
        {
            // The icon and a spinner in one cell: the spinner replaces the icon while loading.
            ring = new ProgressRing { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed };
            var cell = new Grid();
            cell.Children.Add(content);
            cell.Children.Add(ring);
            content = cell;
        }
        if (item.ShowsLabel)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            label = new TextBlock { Text = item.Label, VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(content);
            panel.Children.Add(label);
            content = panel;
        }
        var button = new Button
        {
            Content = content,
            Tag = item,
            AllowFocusOnInteraction = false,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsEnabled = item.IsSpeech || ViewModel.ActionsEnabled,
        };
        AutomationProperties.SetName(button, item.Label);
        if (!item.ShowsLabel) HoverTooltip.SetText(button, item.Label);
        button.Click += OnActionClick;
        _rowButtons.Add(button);
        if (ring is not null)
        {
            var parts = new SpeakButtonParts(button, icon, ring, label);
            _speakButtons.Add(parts);
            SyncSpeakButton(parts);
        }
        return button;
    }

    /// <summary>The speech buttons follow the phase (macOS): their title when idle, else Stop (a spinner while loading).</summary>
    private void SyncSpeakButtons()
    {
        foreach (var parts in _speakButtons) SyncSpeakButton(parts);
    }

    private void SyncSpeakButton(SpeakButtonParts parts)
    {
        if (parts.Button.Tag is not ToolbarActionItem item) return;
        var phase = ViewModel.SpeakPhase;
        var title = phase == SpeakPhase.Idle ? item.Label : "Stop";
        // Only Speak shows the stop glyph while playing; a Speech action keeps its own icon (macOS).
        if (parts.Icon is FontIcon glyph && item.Id.Type == ActionIdentifierType.Speak)
            glyph.Glyph = phase == SpeakPhase.Playing ? StopGlyph : item.Glyph ?? "";
        parts.Icon.Visibility = phase == SpeakPhase.Loading ? Visibility.Collapsed : Visibility.Visible;
        parts.Ring.IsActive = phase == SpeakPhase.Loading;
        parts.Ring.Visibility = phase == SpeakPhase.Loading ? Visibility.Visible : Visibility.Collapsed;
        if (parts.Label is not null) parts.Label.Text = title;
        else HoverTooltip.SetText(parts.Button, title);
        AutomationProperties.SetName(parts.Button, title);
    }

    /// <summary>The Translate picker (macOS LanguagePicker): the target's code; picking a language does not run Translate.</summary>
    private Button LanguagePicker()
    {
        _languageLabel = new TextBlock { Text = ViewModel.TargetLanguage.Code, VerticalAlignment = VerticalAlignment.Center };
        _languageMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft, ShouldConstrainToRootBounds = false };
        _languageMenu.Opening += OnLanguageMenuOpening;
        _languageMenu.Closed += OnMenuClosed;
        var picker = new Button
        {
            Content = _languageLabel,
#if !HAS_UNO
            Flyout = _languageMenu,
#endif
            AllowFocusOnInteraction = false,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsEnabled = ViewModel.ActionsEnabled,
        };
#if HAS_UNO
        picker.Click += OnLanguagePickerClick;
#endif
        AutomationProperties.SetName(picker, "Target language");
        _rowButtons.Add(picker);
        return picker;
    }

    /// <summary>An action's icon as on its button (the layout editor's More actions chips use it too).</summary>
    internal static FrameworkElement Icon(ToolbarActionItem item) => item.Emoji is { } emoji
        ? new TextBlock { Text = emoji, VerticalAlignment = VerticalAlignment.Center }
        : new FontIcon { FontFamily = SymbolFont, FontSize = 14, Glyph = item.Glyph ?? "" };

    private static FontFamily SymbolFont =>
        Application.Current.Resources.TryGetValue("SymbolThemeFontFamily", out var found) && found is FontFamily family
            ? family
            : new FontFamily("Segoe Fluent Icons");

    private Rectangle Divider() => new()
    {
        Width = 1,
        Height = 16,
        Margin = new Thickness(2, 0, 2, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Fill = DividerBrush,
    };

    private Brush DividerBrush => ThemeApplier.Brush("DividerStrokeColorDefaultBrush", this);

    /// <summary>
    /// Loaded or the theme switched: the brushes set in code (the Diff/Text labels, the dividers of the row and the
    /// menu, the diff colours) are read again for the view's theme.
    /// </summary>
    private void OnThemeBrushesInvalidated(object sender, object args)
    {
        if (_closed || _viewModel is null) return;
        SyncDiffModeLabels();
        foreach (var divider in ActionRow.Children.Concat(MenuList.Children).OfType<Rectangle>()) divider.Fill = DividerBrush;
        _diffView.Refresh();
    }

    // The "Menu" style (macOS ToolbarMenuList): rebuilt each time it shows, from the view model's items. A pick runs
    // through the same click as the bar's buttons (the view model leaves the menu first); More actions opens the
    // bar's More actions menu beside its row.

    private void RebuildMenuList()
    {
        ClearMenuList();
        if (!ViewModel.ShowsMenu) return;
        foreach (var item in ViewModel.Actions)
        {
            var (title, glyph) = MenuTitleAndGlyph(item);
            var row = MenuRow(Icon(item with { Glyph = glyph }), title, chevron: false, OnActionClick);
            row.Tag = item;
            row.IsEnabled = item.IsSpeech || ViewModel.ActionsEnabled;
        }
        if (ViewModel.HasOverflow)
        {
            var more = MenuRow(GlyphIcon(MoreGlyph), "More actions", chevron: true, OnMoreRowClick);
            more.PointerEntered -= OnMenuRowPointerEntered;
            more.PointerEntered += OnMoreRowPointerEntered;
        }
        if (!ViewModel.ShowsIgnoreSite && !ViewModel.ShowsIgnoreApp && !ViewModel.ShowsSettingsButton) return;
        if (MenuList.Children.Count > 0)
        {
            MenuList.Children.Add(new Rectangle
            {
                Height = 1,
                Margin = new Thickness(8, 4, 8, 4),
                Fill = DividerBrush,
            });
        }
        if (ViewModel.ShowsIgnoreSite) MenuRow(GlyphIcon(IgnoreSiteGlyph), "Ignore this site", chevron: false, OnIgnoreSiteClick);
        if (ViewModel.ShowsIgnoreApp)
        {
            // Disabled without the source app's exe name, as the bar's button.
            MenuRow(GlyphIcon(IgnoreAppGlyph), "Ignore this app", chevron: false, OnIgnoreAppMenuClick).IsEnabled =
                ViewModel.CanIgnoreApp;
        }
        if (ViewModel.ShowsSettingsButton) MenuRow(GlyphIcon(SettingsGlyph), "Settings", chevron: false, OnSettingsClick);
    }

    /// <summary>
    /// A menu row, added to the list: the icon, the title (one line, trimmed) and an optional chevron at the trailing
    /// edge. Its title shows, so no tooltip; hovering it closes More actions.
    /// </summary>
    private Button MenuRow(FrameworkElement icon, string title, bool chevron, RoutedEventHandler click)
    {
        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(icon);
        var label = new TextBlock
        {
            Text = title,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 1);
        content.Children.Add(label);
        if (chevron)
        {
            var mark = new FontIcon
            {
                FontFamily = SymbolFont,
                FontSize = 10,
                Glyph = ChevronGlyph,
                Margin = new Thickness(16, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(mark, 2);
            content.Children.Add(mark);
        }
        var row = new Button { Content = content, AllowFocusOnInteraction = false };
        AutomationProperties.SetName(row, title);
        row.Click += click;
        row.PointerEntered += OnMenuRowPointerEntered;
        _menuButtons.Add(row);
        MenuList.Children.Add(row);
        return row;
    }

    private static FontIcon GlyphIcon(string glyph) => new() { FontFamily = SymbolFont, FontSize = 14, Glyph = glyph };

    private void ClearMenuList()
    {
        foreach (var row in _menuButtons)
        {
            row.Click -= OnActionClick;
            row.Click -= OnMoreRowClick;
            row.Click -= OnIgnoreSiteClick;
            row.Click -= OnIgnoreAppMenuClick;
            row.Click -= OnSettingsClick;
            row.PointerEntered -= OnMenuRowPointerEntered;
            row.PointerEntered -= OnMoreRowPointerEntered;
        }
        _menuButtons.Clear();
        MenuList.Children.Clear();
    }

    /// <summary>
    /// More actions beside its row (macOS: the submenu on hover, or on a click), aligned with the row's top; WinUI
    /// moves it to the other side at a screen edge. Transient: it opens without taking the keyboard focus.
    /// </summary>
    private void OpenMoreBesideRow(Button row)
    {
        if (_closed || !ViewModel.ShowsMenu || MoreMenu.IsOpen) return;
#if HAS_UNO
        if (_popup.Source == MoreMenu) return;
        ShowPopupMenu(row, MoreMenu, OnActionClick, beside: true);
#else
        MoreMenu.ShowAt(row, new FlyoutShowOptions
        {
            Placement = FlyoutPlacementMode.RightEdgeAlignedTop,
            ShowMode = FlyoutShowMode.Transient,
        });
#endif
    }

    private void OnMoreRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button row) OpenMoreBesideRow(row);
    }

    private void OnMoreRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button row) OpenMoreBesideRow(row);
    }

    /// <summary>Another row is hovered: More actions closes (macOS: any other row closes the submenu).</summary>
    private void OnMenuRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_closed && MoreMenu.IsOpen) MoreMenu.Hide();
#if HAS_UNO
        if (!_closed) _popup.Close();
#endif
    }

    /// <summary>
    /// "Ignore this app" in the menu: its confirmation shows below the bar, so the menu turns into the bar first (macOS
    /// keeps the menu: there the confirmation is a dialog).
    /// </summary>
    private void OnIgnoreAppMenuClick(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        ViewModel.LeaveMenu();
        ViewModel.RequestIgnoreApp();
    }

    /// <summary>
    /// An action's title and glyph in a menu (macOS overflowMenuTitleAndSymbol): Speak and a Speech action read Stop
    /// while loading or playing; only Speak takes the stop glyph while playing.
    /// </summary>
    private (string Title, string? Glyph) MenuTitleAndGlyph(ToolbarActionItem item)
    {
        var phase = item.IsSpeech ? ViewModel.SpeakPhase : SpeakPhase.Idle;
        var stopGlyph = phase == SpeakPhase.Playing && item.Id.Type == ActionIdentifierType.Speak;
        return (phase == SpeakPhase.Idle ? item.Label : "Stop", stopGlyph ? StopGlyph : item.Glyph);
    }

    // The menus: built when they open, so they show the current actions and target. The window follows them
    // (MenuOpened, MenuClosed).

    private void OnMoreMenuOpening(object? sender, object e)
    {
        if (_closed) return;
        OnMenuOpening();
        ClearMenu(MoreMenu);
        foreach (var item in ViewModel.OverflowActions)
        {
            // Speak and a Speech action are never disabled.
            var (title, glyph) = MenuTitleAndGlyph(item);
            var entry = new MenuFlyoutItem
            {
                Text = title,
                Tag = item,
                Icon = item.Emoji is { } emoji
                    ? new FontIcon { FontFamily = new FontFamily("Segoe UI Emoji"), Glyph = emoji }
                    : new FontIcon { FontFamily = SymbolFont, Glyph = glyph ?? "" },
                IsEnabled = item.IsSpeech || ViewModel.ActionsEnabled,
                AllowFocusOnInteraction = false,
            };
            entry.Click += OnActionClick;
            MoreMenu.Items.Add(entry);
        }
    }

    private void OnLanguageMenuOpening(object? sender, object e)
    {
        if (_closed || _languageMenu is not { } menu) return;
        OnMenuOpening();
        ClearMenu(menu);
        foreach (var language in TargetLanguages.All)
        {
            var entry = new ToggleMenuFlyoutItem
            {
                Text = language.Name,
                Tag = language,
                IsChecked = language == ViewModel.TargetLanguage,
                AllowFocusOnInteraction = false,
            };
            entry.Click += OnLanguageClick;
            menu.Items.Add(entry);
        }
    }

    private void OnMenuOpening()
    {
        MenuOpened?.Invoke();
        HoverTooltip.Dismiss();
    }

    private void OnMenuClosed(object? sender, object e) => MenuClosed?.Invoke();
#if HAS_UNO

    /// <summary>
    /// LINUX: <paramref name="menu"/>'s Opening handler builds its items (and raises <see cref="MenuOpened"/>), then they
    /// show in the menu window; its close raises <see cref="MenuClosed"/>. Clicking the open menu's anchor closes it.
    /// </summary>
    private void ShowPopupMenu(FrameworkElement anchor, MenuFlyout menu, RoutedEventHandler pick, bool beside)
    {
        if (_closed) return;
        if (_popup.Source == menu)
        {
            _popup.Close();
            return;
        }
        _popup.Close();
        if (menu == MoreMenu) OnMoreMenuOpening(menu, EventArgs.Empty);
        else OnLanguageMenuOpening(menu, EventArgs.Empty);
        if (!_popup.Show(anchor, menu, pick, beside, () => OnMenuClosed(menu, EventArgs.Empty)))
            OnMenuClosed(menu, EventArgs.Empty);
    }

    private void OnMoreButtonClick(object sender, RoutedEventArgs e) =>
        ShowPopupMenu(MoreButton, MoreMenu, OnActionClick, beside: false);

    private void OnLanguagePickerClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button picker && _languageMenu is { } menu) ShowPopupMenu(picker, menu, OnLanguageClick, beside: false);
    }
#endif

    private void ClearMenu(MenuFlyout menu)
    {
        foreach (var entry in menu.Items)
        {
            if (entry is not MenuFlyoutItem item) continue;
            item.Click -= OnActionClick;
            item.Click -= OnLanguageClick;
        }
        menu.Items.Clear();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        QueueFitBodyWidth();
        switch (e.PropertyName)
        {
            case nameof(ToolbarViewModel.Actions):
                RebuildActionRow();
                break;
            case nameof(ToolbarViewModel.ActionsEnabled):
                foreach (var button in _rowButtons)
                    button.IsEnabled = button.Tag is ToolbarActionItem { IsSpeech: true } || ViewModel.ActionsEnabled;
                foreach (var row in _menuButtons)
                {
                    if (row.Tag is ToolbarActionItem item) row.IsEnabled = item.IsSpeech || ViewModel.ActionsEnabled;
                }
                break;
            case nameof(ToolbarViewModel.ShowsMenu):
                // Built for each presentation in the menu style (the layout is current: it is raised after it).
                if (ViewModel.ShowsMenu) RebuildMenuList();
                break;
            case nameof(ToolbarViewModel.SpeakPhase):
                SyncSpeakButtons();
                Lookup.SetSpeakState(ViewModel.SpeakPhase, ViewModel.CanReplaySpeak);
                break;
            case nameof(ToolbarViewModel.CanReplaySpeak):
                Lookup.SetSpeakState(ViewModel.SpeakPhase, ViewModel.CanReplaySpeak);
                break;
            case nameof(ToolbarViewModel.DictionaryResults):
                // Raised with every state refresh; LookupView rebuilds only when the results change.
                SyncLookup();
                break;
            case nameof(ToolbarViewModel.ShowsSelectedText):
                SyncSelectedTextTooltip();
                break;
            case nameof(ToolbarViewModel.TargetLanguage):
                if (_languageLabel is not null) _languageLabel.Text = ViewModel.TargetLanguage.Code;
                break;
            case nameof(ToolbarViewModel.Zoom):
                CardScale.ScaleX = ViewModel.Zoom;
                CardScale.ScaleY = ViewModel.Zoom;
                break;
            case nameof(ToolbarViewModel.ShowsSystemGap):
                // The gap takes the bar's spare width only before the system buttons (inline ones stay with the actions).
                GapColumn.Width = ViewModel.ShowsSystemGap ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                break;
            case nameof(ToolbarViewModel.ShowsBody):
            case nameof(ToolbarViewModel.OcrThumbnailWidth):
                SyncBarMinWidth();
                break;
            case nameof(ToolbarViewModel.OcrThumbnailSource):
                // Raised before the old thumbnail is disposed: the brush lets go of it first.
                OcrPreviewBrush.ImageSource = ViewModel.OcrThumbnailSource;
                break;
            case nameof(ToolbarViewModel.IsResult):
                if (!ViewModel.IsResult) ResetCopyButton();
                break;
            case nameof(ToolbarViewModel.ShowDiff):
                SyncDiffMode();
                break;
            case nameof(ToolbarViewModel.ShowsDiffView):
                // Rebuilt only when the diff or the rejected hunks change (DiffView compares the snapshots).
                if (ViewModel.ShowsDiffView) _diffView.Show(ViewModel.DiffSegments, ViewModel.RejectedHunks);
                break;
            case nameof(ToolbarViewModel.ShowsMarkdownResult):
                // Rebuilt only when the text changes (MarkdownView compares it).
                if (ViewModel.ShowsMarkdownResult) _markdownView.Show(ViewModel.ResultText);
                break;
            case nameof(ToolbarViewModel.IsPromptInputActive):
                if (ViewModel.IsPromptInputActive == _promptShown) break;
                _promptShown = ViewModel.IsPromptInputActive;
                // A closed input drops its draft.
                if (!ViewModel.IsPromptInputActive) PromptBox.Text = "";
                TextBoxShown?.Invoke(PromptBox, ViewModel.IsPromptInputActive);
                break;
            case nameof(ToolbarViewModel.ShowsEditor):
                if (ViewModel.ShowsEditor == _editorShown) break;
                _editorShown = ViewModel.ShowsEditor;
                // Seeded with the result as shown (the edit buffer), the caret at the end.
                if (ViewModel.ShowsEditor)
                {
                    EditBox.Text = ViewModel.ResultText;
                    EditBox.Select(EditBox.Text.Length, 0);
                }
                TextBoxShown?.Invoke(EditBox, ViewModel.ShowsEditor);
                break;
        }
    }

    /// <summary>The selected-text header's tooltip: the selection, uncollapsed and capped; none while the header is hidden.</summary>
    private void SyncSelectedTextTooltip() =>
        HoverTooltip.SetText(SelectedTextHeader, ViewModel.ShowsSelectedText ? ViewModel.SelectedTextTooltip : null);

    private void SyncLookup()
    {
        if (ViewModel.IsDictionaryResult) Lookup.Show(ViewModel.DictionaryResults, ViewModel.IsDictionaryNotFound);
    }

    /// <summary>
    /// The Diff/Text toggle shows the view model's choice: the accent thumb slides under the selected option (moves at
    /// once when <paramref name="animate"/> is false or Windows animations are off) and its label turns white.
    /// </summary>
    private void SyncDiffMode(bool animate = true)
    {
        var showDiff = ViewModel.ShowDiff;
        SyncDiffModeLabels();

        // The view model raises ShowDiff on every refresh: a slide already heading there keeps going.
        var target = showDiff ? 0 : DiffToggleRow.ColumnDefinitions[0].Width.Value;
        if (target == _diffThumbTarget) return;
        _diffThumbTarget = target;
        _diffThumbStoryboard?.Stop();
        _diffThumbStoryboard = null;
        if (!animate || !new UISettings().AnimationsEnabled)
        {
            DiffModeThumbOffset.X = target;
            return;
        }
        var from = DiffModeThumbOffset.X;
        // The base value is the end position, so a stopped slide leaves the thumb there.
        DiffModeThumbOffset.X = target;
        var slide = new DoubleAnimation
        {
            From = from,
            To = target,
            Duration = TimeSpan.FromMilliseconds(250),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, DiffModeThumbOffset);
        Storyboard.SetTargetProperty(slide, "X");
        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        _diffThumbStoryboard = storyboard;
        storyboard.Begin();
    }

    /// <summary>The selected option's label is white (on the accent thumb), the other the primary text colour.</summary>
    private void SyncDiffModeLabels()
    {
        var showDiff = ViewModel.ShowDiff;
        DiffModeLabel.Foreground = DiffModeLabelBrush(showDiff);
        TextModeLabel.Foreground = DiffModeLabelBrush(!showDiff);
    }

    private Brush DiffModeLabelBrush(bool selected) =>
        ThemeApplier.Brush(selected ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush", this);

    // Clicks.

    private void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (!_closed && sender is FrameworkElement { Tag: ToolbarActionItem item }) ViewModel.Invoke(item.Id);
    }

    private void OnLanguageClick(object sender, RoutedEventArgs e)
    {
        if (!_closed && sender is FrameworkElement { Tag: TargetLanguage language }) ViewModel.SetTargetLanguage(language);
    }

    /// <summary>The logo card (macOS logoControl): the bar, or the "Menu" style's menu, opens out of it at once.</summary>
    private void OnLogoCardClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.ExpandFromLogo(allowMenu: true);
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestSettings();
    }

    private void OnIgnoreSiteClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestIgnoreSite();
    }

    private void OnIgnoreAppClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestIgnoreApp();
    }

    private void OnIgnoreConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.ConfirmIgnoreApp();
    }

    private void OnIgnoreCancelClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.CancelIgnoreApp();
    }

    private void OnListenAgainClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestReplay();
    }

    private void OnLookupListen(DictionaryEntry entry)
    {
        if (!_closed) ViewModel.RequestListen(entry);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestClose();
    }

    private void OnStopClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestStop();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        ViewModel.RequestCopy();
        // The confirmation shows at once (click reacts first): the checkmark and "Copied" for 500 ms.
        CopyIcon.Glyph = "";
        CopyLabel.Text = "Copied";
        _copiedTimer.Stop();
        _copiedTimer.Start();
    }

    private void OnCopiedTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (!_closed) ResetCopyButton();
    }

    private void ResetCopyButton()
    {
        _copiedTimer.Stop();
        CopyIcon.Glyph = "";
        CopyLabel.Text = "Copy";
    }

    private void OnPasteBackClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestPasteBack();
    }

    private void OnRegenerateClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.Regenerate();
    }

    private void OnFollowUpClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestFollowUp();
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestPin();
    }

    private void OnCloseAnywayClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestCloseAnyway();
    }

    private void OnDisableConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestDisableCloseConfirmation();
    }

    private void OnKeepOpenClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.KeepOpen();
    }

    private void OnDiffModeClick(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        ViewModel.SetShowDiff(true);
        SyncDiffMode();
    }

    private void OnTextModeClick(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        ViewModel.SetShowDiff(false);
        SyncDiffMode();
    }

    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.BeginEditing();
    }

    private void OnDoneClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.EndEditing();
    }

    private void OnPromptRunClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.SubmitPrompt();
    }

    private void OnPromptCancelClick(object sender, RoutedEventArgs e)
    {
        if (!_closed) ViewModel.RequestPromptCancel();
    }

    private void OnHunkClick(int hunk)
    {
        if (!_closed) ViewModel.ToggleHunk(hunk);
    }

    // Width: the body follows the bar (the window follows the card's size).

    /// <summary>
    /// macOS: while a body shows, the bar is at least its minimum width, so the gap reaches the card's edge; under an OCR
    /// thumbnail, at least the thumbnail's width (its margins are the bar's padding), so the card has no empty strip.
    /// </summary>
    private void SyncBarMinWidth()
    {
        var thumbnail = ViewModel.ShowsOcrThumbnail ? ViewModel.OcrThumbnailWidth + Bar.Padding.Left + Bar.Padding.Right : 0;
        Bar.MinWidth = Math.Max(ViewModel.ShowsBody ? MinBodyWidth : 0, thumbnail);
    }

    private void OnBarSizeChanged(object sender, SizeChangedEventArgs e) => FitBodyWidth();

    /// <summary>
    /// The body is as wide as the bar, at least <see cref="MinBodyWidth"/>, so its text wraps (spec-1 §3.3), and wide
    /// enough for the result buttons, which never wrap (VM QA: the last one was cut off at the minimum width).
    /// </summary>
    private void FitBodyWidth()
    {
        if (_closed) return;
        ResultActions.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        Body.Width = Math.Max(Math.Max(Bar.ActualWidth, MinBodyWidth), ResultActions.DesiredSize.Width + ResultHorizontalPadding);
    }

    /// <summary>Fits the body once this change's bindings have run, so the result row holds its new buttons.</summary>
    private void QueueFitBodyWidth()
    {
        if (_bodyFitQueued) return;
        _bodyFitQueued = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _bodyFitQueued = false;
            FitBodyWidth();
        });
    }
}
