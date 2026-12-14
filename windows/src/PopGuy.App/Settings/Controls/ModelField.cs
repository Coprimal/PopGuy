using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PopGuy.Controls;
using PopGuy.Core.Actions;
using PopGuy.Core.Providers;
using PopGuy.LocalLLM;
using PopGuy.Settings.ViewModels;
using VirtualKey = Windows.System.VirtualKey;

namespace PopGuy.Settings.Controls;

/// <summary>
/// The Model input of an action card (macOS ModelField): free text, a menu of the provider's suggested models
/// (<see cref="ProviderKindExtensions.CuratedModels"/>; the local model's <see cref="GgufCatalog"/> ids), Check (a one-token call through ProviderModelValidator) whose
/// outcome shows for 1 s, and a notice with a one-click replacement when the text is a deprecated id
/// (<see cref="ModelDeprecations"/>). Providers with a list endpoint (<see cref="ProviderKindExtensions.ListsModels"/>)
/// get "Load models" instead of suggestions: the loaded ids sit in <see cref="ModelListCache.Shared"/>, shared by every
/// field of the provider, and show in an "N models" flyout with a search box (fuzzy, ranked by <see cref="ModelSearch"/>;
/// Up/Down move the selection, Enter picks it, the top match by default); a caption under the row keeps the load's error or note until
/// the next load or a provider change. The text is handed to <see cref="Committed"/> 500 ms after the last keystroke, on
/// Enter, when a suggestion is picked and when the box loses focus. Enter, a focus loss after typing and a loaded-model
/// pick also mark an Ollama or Custom model as chosen (<see cref="ModelChosen"/>, not the keystroke debounce). Styles come from the
/// owning card, so they follow the theme. UI thread only.
/// </summary>
public sealed partial class ModelField : UserControl
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FeedbackDuration = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LoadSpinnerDelay = TimeSpan.FromMilliseconds(150);

    private readonly TextBox _box = new() { PlaceholderText = "Model", MinWidth = 200, MaxWidth = 280 };
    private readonly Button _suggestions = new() { Padding = new Thickness(8, 6, 8, 6) };
    private readonly TextBlock _suggestionsTitle = new() { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly MenuFlyout _suggestionMenu = new();
    private readonly Flyout _loadedFlyout = new() { Placement = FlyoutPlacementMode.Bottom };
    private readonly TextBox _loadedSearch = new() { PlaceholderText = "Search models…", Width = 340 };
    private readonly ListView _loadedList = new()
    {
        Width = 340, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.Single,
    };
    private readonly TextBlock _loadedNone = new()
    {
        Text = "No matching models", HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
    };
    private readonly Button _load = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _loadTitle = new() { Text = "Load models" };
    private readonly ProgressRing _loadRing = new() { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock _loadCaption = new()
    {
        TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 360,
        HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed,
    };
    private readonly Button _check = new() { Content = "Check" };
    private readonly ProgressRing _ring = new() { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly StackPanel _feedback = new() { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly FontIcon _feedbackIcon = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _feedbackText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _deprecation = new() { ColumnSpacing = 6, Visibility = Visibility.Collapsed };
    private readonly FontIcon _deprecationIcon = new() { Glyph = "\uE7BA", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _deprecationText = new();
    private readonly Button _replace = new();
    private readonly Grid _smallModel = new() { ColumnSpacing = 6, Visibility = Visibility.Collapsed };
    private readonly FontIcon _smallModelIcon = new() { Glyph = "\uE7BA", VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _smallModelText = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 360 };

    private static readonly IReadOnlyList<string> LocalModelIds = [.. GgufCatalog.All.Select(m => m.Id)];

    private ActionsViewModel? _model;
    private Func<string, Style>? _style;
    private ProviderKind _kind;
    private IReadOnlyList<string> _shownSuggestions = [];

    /// <summary>The loaded ids the open flyout filters (taken when it opens).</summary>
    private IReadOnlyList<string> _loadedModels = [];
    private DispatcherQueueTimer? _saveTimer;
    private DispatcherQueueTimer? _dismissTimer;
    private CancellationTokenSource? _checkRun;
    private CancellationTokenSource? _loadRun;
    private DispatcherQueueTimer? _loadSpinnerTimer;
    private readonly DispatcherQueue _dispatcher;

    /// <summary>Subscribed to <see cref="ModelListCache.Changed"/> (from Loaded until Unloaded or Release).</summary>
    private bool _listening;

    /// <summary>The box is being set from the settings: its change events are not the user's.</summary>
    private bool _syncing;

    /// <summary>
    /// The user typed since the box last lost focus: only then is a focus loss a model choice (a provider switch keeps
    /// the old model's text, which a pass through the box must not hand to the other actions).
    /// </summary>
    private bool _typedSinceFocusLoss;

    public ModelField()
    {
        _dispatcher = DispatcherQueue;
        AutomationProperties.SetName(_box, "Model");
        var suggestionsContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        suggestionsContent.Children.Add(_suggestionsTitle);
        suggestionsContent.Children.Add(new FontIcon { FontSize = 12, Glyph = "\uE70D", VerticalAlignment = VerticalAlignment.Center });
        _suggestions.Content = suggestionsContent;
        _suggestions.Flyout = _suggestionMenu;
        BuildLoadedFlyout();
        ShowSuggestionsIdentity(loadable: false);

        // The title keeps the button's width while the ring shows over it.
        var loadContent = new Grid();
        _loadRing.HorizontalAlignment = HorizontalAlignment.Center;
        _loadRing.VerticalAlignment = VerticalAlignment.Center;
        loadContent.Children.Add(_loadTitle);
        loadContent.Children.Add(_loadRing);
        _load.Content = loadContent;
        AutomationProperties.SetName(_load, "Load models");

        var input = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var element in new FrameworkElement[] { _box, _suggestions, _load, _check, _ring })
        {
            element.VerticalAlignment = VerticalAlignment.Center;
            input.Children.Add(element);
        }

        _feedback.HorizontalAlignment = HorizontalAlignment.Right;
        _feedback.Children.Add(_feedbackIcon);
        _feedback.Children.Add(_feedbackText);

        // The notice: icon, text, then the replacement button.
        _deprecation.HorizontalAlignment = HorizontalAlignment.Right;
        for (var i = 0; i < 3; i++) _deprecation.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _deprecation.Children.Add(_deprecationIcon);
        _deprecationText.VerticalAlignment = VerticalAlignment.Center;
        _deprecationText.TextWrapping = TextWrapping.Wrap;
        _deprecationText.MaxWidth = 360;
        Grid.SetColumn(_deprecationText, 1);
        _deprecation.Children.Add(_deprecationText);
        _replace.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_replace, 2);
        _deprecation.Children.Add(_replace);

        // A small local model's warning: icon, then text.
        _smallModel.HorizontalAlignment = HorizontalAlignment.Right;
        for (var i = 0; i < 2; i++) _smallModel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _smallModel.Children.Add(_smallModelIcon);
        Grid.SetColumn(_smallModelText, 1);
        _smallModel.Children.Add(_smallModelText);

        var root = new StackPanel { Spacing = 4 };
        root.Children.Add(input);
        root.Children.Add(_loadCaption);
        root.Children.Add(_feedback);
        root.Children.Add(_deprecation);
        root.Children.Add(_smallModel);
        Content = root;
        IsTabStop = false;

        _box.TextChanged += (_, _) => OnTextChanged();
        _box.LostFocus += (_, _) =>
        {
            Flush();
            if (_typedSinceFocusLoss) ModelChosen();
            _typedSinceFocusLoss = false;
        };
        _box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            Flush();
            ModelChosen();
        };
        _check.Click += async (_, _) => await CheckAsync();
        _load.Click += async (_, _) => await LoadModelsAsync();
        _replace.Click += (_, _) => SetAndCommit(_kind.MigratedModel(_box.Text));
        Loaded += (_, _) => StartListening();
        Unloaded += (_, _) =>
        {
            // The Settings window's re-attach takes the page out and puts it back in one tick.
            if (!IsLoaded) Release();
        };
    }

    /// <summary>The text to save as the action's model.</summary>
    internal event Action<string>? Committed;

    /// <summary>The check runs through <paramref name="model"/>; <paramref name="style"/> resolves the card's styles.</summary>
    internal void Attach(ActionsViewModel model, Func<string, Style> style)
    {
        _model = model;
        _style = style;
        _feedbackText.Style = style("CaptionStyle");
        _deprecationText.Style = style("CaptionStyle");
        _deprecationIcon.Style = style("CautionIconStyle");
        _smallModelText.Style = style("CaptionStyle");
        _smallModelIcon.Style = style("CautionIconStyle");
    }

    /// <summary>
    /// Shows <paramref name="kind"/>'s suggestions (or its loaded models) and the saved <paramref name="model"/>; a box
    /// being edited keeps its text. A provider change cancels a running check and load and clears their outcomes.
    /// </summary>
    internal void Show(ProviderKind kind, string model)
    {
        if (kind != _kind)
        {
            _kind = kind;
            CancelCheck();
            HideFeedback();
            CancelLoad();
            HideLoadCaption();
        }
        var loadable = kind.ListsModels();
        ShowSuggestionsIdentity(loadable);
        _load.Visibility = loadable ? Visibility.Visible : Visibility.Collapsed;
        HoverTooltip.SetText(_load, $"Lists the models of {kind.DisplayName()}");
        _box.PlaceholderText = loadable ? kind.DefaultModel() ?? "Model" : "Model";
        if (loadable)
            RefreshLoadedModels();
        else
            ShowSuggestions(kind);
        _check.Visibility = ActionsViewModel.CanCheckModel(kind) ? Visibility.Visible : Visibility.Collapsed;
        if (_box.FocusState == FocusState.Unfocused && _saveTimer?.IsRunning != true && _box.Text != model)
        {
            _syncing = true;
            _box.Text = model;
            _syncing = false;
        }
        Refresh();
    }

    /// <summary>The suggestions of a provider without a list endpoint: the CLI aliases, the local model's catalog.</summary>
    private void ShowSuggestions(ProviderKind kind)
    {
        // The local model's ids come from its catalog, which Core cannot see.
        var suggestions = kind == ProviderKind.MlxLocal ? LocalModelIds : kind.CuratedModels();
        if (!suggestions.SequenceEqual(_shownSuggestions))
        {
            _shownSuggestions = suggestions;
            _suggestionMenu.Items.Clear();
            foreach (var id in suggestions)
            {
                var item = new MenuFlyoutItem { Text = id };
                if (kind == ProviderKind.MlxLocal && GgufCatalog.Find(id)?.SettingsWarning is not null)
                    item.Icon = new FontIcon { Glyph = "\uE7BA" };
                item.Click += (_, _) => SetAndCommit(id);
                _suggestionMenu.Items.Add(item);
            }
        }
        _suggestions.Visibility = suggestions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Hands a pending edit to <see cref="Committed"/> now.</summary>
    internal void Flush()
    {
        if (_saveTimer?.IsRunning == true) Commit();
    }

    /// <summary>The card goes: the pending edit is saved, a running check or load stops and the lists stop being watched.</summary>
    internal void Release()
    {
        Flush();
        CancelCheck();
        CancelLoad();
        StopListening();
        _dismissTimer?.Stop();
    }

    private void OnTextChanged()
    {
        if (_syncing) return;
        _typedSinceFocusLoss = true;
        HideFeedback();
        Refresh();
        _saveTimer ??= CreateTimer(SaveDelay, Commit);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Commit()
    {
        _saveTimer?.Stop();
        Committed?.Invoke(_box.Text);
    }

    /// <summary>
    /// After <see cref="Committed"/> saved the field's own action: a non-empty Ollama or Custom model is set up, so the
    /// actions whose provider is not set up move to it (<see cref="ActionsViewModel.AdoptModelAsync"/>).
    /// </summary>
    private void ModelChosen()
    {
        if (_model is null || _kind is not (ProviderKind.Ollama or ProviderKind.Custom) || _box.Text.Trim().Length == 0) return;
        _ = _model.AdoptModelAsync(_kind, _box.Text);
    }

    private void SetAndCommit(string model)
    {
        _syncing = true;
        _box.Text = model;
        _syncing = false;
        HideFeedback();
        Refresh();
        Commit();
    }

    /// <summary>
    /// Check needs a non-blank model and no running check; the notice names a deprecated id's replacement; a small local
    /// model shows its warning.
    /// </summary>
    private void Refresh()
    {
        _check.IsEnabled = _checkRun is null && _box.Text.Trim().Length > 0;
        var warning = _kind == ProviderKind.MlxLocal ? GgufCatalog.Resolve(_box.Text.Trim()).SettingsWarning : null;
        _smallModel.Visibility = warning is null ? Visibility.Collapsed : Visibility.Visible;
        _smallModelText.Text = warning ?? "";
        var replacement = _kind.MigratedModel(_box.Text);
        var deprecated = replacement != _box.Text;
        _deprecation.Visibility = deprecated ? Visibility.Visible : Visibility.Collapsed;
        if (!deprecated) return;
        _deprecationText.Text = $"{_box.Text.Trim()} is deprecated.";
        _replace.Content = $"Use {replacement}";
    }

    // Check.

    private async Task CheckAsync()
    {
        if (_model is null || _checkRun is not null) return;
        var model = _box.Text.Trim();
        if (model.Length == 0) return;
        Flush();
        _dismissTimer?.Stop();
        HideFeedback();
        var run = _checkRun = new CancellationTokenSource();
        ShowRunning(true);
        VerifyOutcome outcome;
        try
        {
            outcome = await _model.CheckModelAsync(_kind, model, run.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (_checkRun == run) _checkRun = null;
            run.Dispose();
            ShowRunning(_checkRun is not null);
        }
        ShowOutcome(outcome);
    }

    private void CancelCheck()
    {
        _checkRun?.Cancel();
        _checkRun = null;
        ShowRunning(false);
    }

    private void ShowRunning(bool running)
    {
        _ring.IsActive = running;
        _ring.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
    }

    private void ShowOutcome(VerifyOutcome outcome)
    {
        if (_style is null) return;
        var (glyph, iconStyle, textStyle) = outcome switch
        {
            VerifyOutcome.Valid => ("\uE73E", "SuccessIconStyle", "CaptionStyle"),
            VerifyOutcome.Invalid => ("\uEA39", "CriticalIconStyle", "ErrorTextStyle"),
            VerifyOutcome.NoKey => ("\uE8D7", "SecondaryIconStyle", "CaptionStyle"),
            _ => ("\uE7BA", "CautionIconStyle", "CaptionStyle"),
        };
        _feedbackIcon.Glyph = glyph;
        _feedbackIcon.Style = _style(iconStyle);
        _feedbackText.Style = _style(textStyle);
        _feedbackText.Text = ActionsViewModel.CheckText(outcome);
        _feedback.Visibility = Visibility.Visible;
        _dismissTimer ??= CreateTimer(FeedbackDuration, HideFeedback);
        _dismissTimer.Stop();
        _dismissTimer.Start();
    }

    private void HideFeedback()
    {
        _dismissTimer?.Stop();
        _feedback.Visibility = Visibility.Collapsed;
    }

    // Load models (macOS ModelField.loadModels).

    /// <summary>
    /// The menu button: a chevron with "Suggested models" (the suggestion menu), or "N models" with "Loaded models" (the
    /// searchable flyout) for a loadable provider.
    /// </summary>
    private void ShowSuggestionsIdentity(bool loadable)
    {
        var name = loadable ? "Loaded models" : "Suggested models";
        _suggestions.Flyout = loadable ? _loadedFlyout : _suggestionMenu;
        _suggestionsTitle.Visibility = loadable ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_suggestions, name);
        HoverTooltip.SetText(_suggestions, name);
    }

    /// <summary>"N models", shown once the shared cache holds a non-empty list for this provider (and base URL).</summary>
    private void RefreshLoadedModels()
    {
        if (!_kind.ListsModels()) return;
        var count = _model?.LoadedModels(_kind)?.Count ?? 0;
        _suggestionsTitle.Text = count == 1 ? "1 model" : $"{count} models";
        _suggestions.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The search box above the list of loaded ids; the list is virtualized (lists can hold 2000 ids).</summary>
    private void BuildLoadedFlyout()
    {
        AutomationProperties.SetName(_loadedSearch, "Search models");
        AutomationProperties.SetName(_loadedList, "Loaded models");
        var listArea = new Grid();
        listArea.Children.Add(_loadedList);
        listArea.Children.Add(_loadedNone);
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(_loadedSearch);
        content.Children.Add(listArea);
        _loadedFlyout.Content = content;

        _loadedFlyout.Opening += (_, _) => FillLoadedModels();
        _loadedFlyout.Opened += (_, _) =>
        {
            _loadedSearch.Focus(FocusState.Programmatic);
            // Laid out now: Opening's scroll may have run before the list had a size.
            if (_loadedList.SelectedItem is { } selected) _loadedList.ScrollIntoView(selected);
        };
        // A blank search (also the reset on opening) selects the current id, a query its top match.
        _loadedSearch.TextChanged += (_, _) => FilterLoadedModels(selectTop: _loadedSearch.Text.Trim().Length > 0);
        _loadedSearch.PreviewKeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case VirtualKey.Down:
                    MoveLoadedSelection(1);
                    break;
                case VirtualKey.Up:
                    MoveLoadedSelection(-1);
                    break;
                case VirtualKey.Enter:
                    if (_loadedList.SelectedItem is string id) PickLoadedModel(id);
                    break;
                default:
                    return;
            }
            e.Handled = true;
        };
        _loadedList.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is string id) PickLoadedModel(id);
        };
    }

    /// <summary>Opening: the shared list, the search cleared, the current id selected and in view.</summary>
    private void FillLoadedModels()
    {
        _loadedModels = _model?.LoadedModels(_kind) ?? [];
        // Sized for the whole list, so the flyout keeps its height while filtering.
        _loadedList.Height = Math.Min(_loadedModels.Count * 40, 320);
        _loadedNone.Height = _loadedList.Height;
        _loadedSearch.Text = "";
        FilterLoadedModels(selectTop: false);
    }

    /// <summary>The ids matching the search; <paramref name="selectTop"/> selects the top match, else the current id.</summary>
    private void FilterLoadedModels(bool selectTop)
    {
        var matches = ModelSearch.Filter(_loadedModels, _loadedSearch.Text);
        _loadedList.ItemsSource = matches;
        _loadedNone.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (matches.Count == 0) return;
        var current = _box.Text.Trim();
        _loadedList.SelectedIndex = selectTop || !matches.Contains(current) ? 0 : matches.ToList().IndexOf(current);
        _loadedList.ScrollIntoView(_loadedList.SelectedItem);
    }

    private void MoveLoadedSelection(int step)
    {
        var count = _loadedList.Items.Count;
        if (count == 0) return;
        _loadedList.SelectedIndex = Math.Clamp(_loadedList.SelectedIndex + step, 0, count - 1);
        _loadedList.ScrollIntoView(_loadedList.SelectedItem);
    }

    private void PickLoadedModel(string id)
    {
        _loadedFlyout.Hide();
        SetAndCommit(id);
        ModelChosen();
    }

    private void StartListening()
    {
        if (!_listening)
        {
            ModelListCache.Shared.Changed += OnModelListChanged;
            _listening = true;
        }
        RefreshLoadedModels();
    }

    private void StopListening()
    {
        if (!_listening) return;
        ModelListCache.Shared.Changed -= OnModelListChanged;
        _listening = false;
    }

    /// <summary>Raised on the loading thread: a load in another card of the provider fills this field's menu too.</summary>
    private void OnModelListChanged(string key) => _dispatcher.TryEnqueue(() =>
    {
        if (_listening) RefreshLoadedModels();
    });

    /// <summary>
    /// Disables the button at once (a click while loading does nothing), shows the ring only on slow loads, and keeps
    /// the outcome's caption until the next load or a provider change; a load that is cancelled shows nothing.
    /// </summary>
    private async Task LoadModelsAsync()
    {
        if (_model is null || _loadRun is not null || !_kind.ListsModels()) return;
        HideLoadCaption();
        var run = _loadRun = new CancellationTokenSource();
        var token = run.Token;
        ShowLoading(true);
        ModelLoadOutcome outcome;
        try
        {
            outcome = await _model.LoadModelsAsync(_kind, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (_loadRun == run)
            {
                _loadRun = null;
                ShowLoading(false);
            }
            run.Dispose();
        }
        if (token.IsCancellationRequested) return;
        RefreshLoadedModels();
        ShowLoadCaption(outcome);
    }

    private void CancelLoad()
    {
        _loadRun?.Cancel();
        _loadRun = null;
        ShowLoading(false);
    }

    private void ShowLoading(bool loading)
    {
        _load.IsEnabled = !loading;
        if (loading)
        {
            _loadSpinnerTimer ??= CreateTimer(LoadSpinnerDelay, () => ShowLoadSpinner(_loadRun is not null));
            _loadSpinnerTimer.Stop();
            _loadSpinnerTimer.Start();
        }
        else
        {
            _loadSpinnerTimer?.Stop();
            ShowLoadSpinner(false);
        }
    }

    private void ShowLoadSpinner(bool shown)
    {
        _loadRing.IsActive = shown;
        _loadRing.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        _loadTitle.Opacity = shown ? 0 : 1;
    }

    /// <summary>Red for errors (selectable), grey for an empty list; nothing for a list with models.</summary>
    private void ShowLoadCaption(ModelLoadOutcome outcome)
    {
        var (text, error) = outcome switch
        {
            ModelLoadOutcome.Loaded { Count: 0 } => ("No models listed; type the model id.", false),
            ModelLoadOutcome.NoKey => ("Save an API key first.", true),
            ModelLoadOutcome.NoEndpoint => ("Set the base URL first.", true),
            ModelLoadOutcome.Failed failed => (failed.Message, true),
            _ => ((string?)null, false),
        };
        if (text is null || _style is null) return;
        _loadCaption.Style = _style(error ? "ErrorTextStyle" : "CaptionStyle");
        _loadCaption.IsTextSelectionEnabled = error;
        _loadCaption.Text = text;
        _loadCaption.Visibility = Visibility.Visible;
    }

    private void HideLoadCaption()
    {
        _loadCaption.Visibility = Visibility.Collapsed;
        _loadCaption.Text = "";
    }

    private DispatcherQueueTimer CreateTimer(TimeSpan interval, Action tick)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = interval;
        timer.IsRepeating = false;
        timer.Tick += (sender, _) =>
        {
            sender.Stop();
            tick();
        };
        return timer;
    }
}
