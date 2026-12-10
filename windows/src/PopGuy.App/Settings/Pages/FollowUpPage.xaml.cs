using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using PopGuy.Controls;
using PopGuy.Core.Actions;
using PopGuy.Core.Settings;
using PopGuy.FollowUp;
using PopGuy.LocalLLM;
using PopGuy.Services;
using PopGuy.Settings.Controls;
using PopGuy.Settings.ViewModels;

namespace PopGuy.Settings.Pages;

/// <summary>
/// Settings → Follow-up (macOS FollowUpSettingsView.swift). The navigation parameter is the AppServices. Every control
/// saves through <see cref="SettingsStore.Update"/> at once and the page follows <see cref="SettingsStore.Changed"/>.
/// The model for typed instructions is the Prompt action's, or a custom provider and model (the Actions page's provider
/// picker and <see cref="ModelField"/>, limited to the Prompt action's providers: no DeepL or Google Translate). Windows
/// has no completion-only local model, so the macOS guard against one has no equivalent here. The action buttons are
/// the button-eligible actions in toolbar order (<see cref="FollowUpTranscript.IsButtonEligible"/>, also ones switched
/// off on the Actions page, as the window ignores that switch), at most <see cref="AppSettings.FollowUpActionLimit"/>,
/// shown as the Follow-up window shows them. UI thread only.
/// </summary>
public sealed partial class FollowUpPage : Page
{
    private static readonly IReadOnlyList<ProviderKind> Providers = ProviderKindExtensions.AllowedProviders(ActionKind.Prompt);

    private AppServices? _services;
    private ActionsViewModel? _model;
    private bool _subscribed;

    /// <summary>The controls are being set from the settings: their change events are not the user's.</summary>
    private bool _syncing;

    /// <summary>The chosen actions the rows were built for, and whether they were enabled.</summary>
    private (List<FollowUpActionItem> Items, bool Enabled)? _shownRows;

    public FollowUpPage()
    {
        InitializeComponent();
        foreach (var provider in Providers) ProviderBox.Items.Add(provider.DisplayName());
        ActionsCard.Description = $"Up to {AppSettings.FollowUpActionLimit} actions.";
        EnabledToggle.Toggled += (_, _) => Save("followUpEnabled", s => s with { FollowUpEnabled = EnabledToggle.IsOn });
        SendModeBox.SelectionChanged += (_, _) => OnSendModePicked();
        ModelSourceBox.SelectionChanged += (_, _) => OnModelSourcePicked();
        ProviderBox.SelectionChanged += (_, _) => OnProviderPicked();
        ModelBox.Committed += OnModelCommitted;
        ResetButton.Click += (_, _) => Save("followUpActionIDs", s => s with { FollowUpActionIds = null });
        HoverTooltip.SetText(ResetButton, "Use the first 3 actions of the toolbar");
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _services = e.Parameter as AppServices;
        if (_services is null) return;
        _model = new ActionsViewModel(
            _services.Settings, _services.Credentials, _services.Providers, _services.LocalModels.Downloader, _services.Log.Write);
        ModelBox.Attach(_model, key => (Style)Resources[key]);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_services is null) return;
        if (!_subscribed) _services.Settings.Changed += OnSettingsChanged;
        _subscribed = true;
        Refresh();
    }

    /// <summary>The window's first-show re-attach may raise Loaded before this Unloaded: a page still loaded keeps listening.</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_services is null || IsLoaded) return;
        _services.Settings.Changed -= OnSettingsChanged;
        _subscribed = false;
    }

    /// <summary>Queued: a change may be saved from any thread.</summary>
    private void OnSettingsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Refresh);

    /// <summary>Every control shows the current settings.</summary>
    private void Refresh()
    {
        if (_services is null) return;
        var current = _services.Settings.Current;
        var enabled = current.FollowUpEnabled;
        _syncing = true;
        EnabledToggle.IsOn = enabled;
        SendModeBox.SelectedIndex = current.FollowUpSendMode == FollowUpSendMode.FullConversation ? 1 : 0;
        SendModeCard.IsEnabled = enabled;
        RefreshModel(current, enabled);
        _syncing = false;
        RefreshActions(current, enabled);
    }

    // Provider and model.

    private void RefreshModel(AppSettings current, bool enabled)
    {
        var prompt = current.PromptConfig;
        var own = current.FollowUpProviderKind is not null;
        ModelSourceBox.SelectedIndex = own ? 1 : 0;
        ModelSourceCaption.Text = own
            ? "DeepL and Google Translate can't follow instructions."
            : $"Prompt action: {ProviderModel(prompt.ProviderKind, prompt.Model)}";
        ModelSourceCard.IsEnabled = enabled;
        ProviderCard.IsEnabled = enabled;
        ModelCard.IsEnabled = enabled;
        ProviderCard.Visibility = own ? Visibility.Visible : Visibility.Collapsed;
        ModelCard.Visibility = own ? Visibility.Visible : Visibility.Collapsed;
        if (current.FollowUpProviderKind is { } kind)
        {
            ProviderBox.SelectedIndex = IndexOf(Providers, kind);
            var latency = kind.LatencyWarning();
            LatencyWarningText.Text = latency ?? "";
            LatencyWarning.Visibility = latency is null ? Visibility.Collapsed : Visibility.Visible;
            ModelBox.Show(kind, current.FollowUpModel ?? "");
        }
        var status = ModelStatus(current);
        ModelWarningText.Text = status ?? "";
        ModelWarning.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>A warning when typed instructions can't use the chosen model (macOS modelStatus).</summary>
    private static string? ModelStatus(AppSettings current)
    {
        if (current.EffectiveFollowUpConfig() is null)
            return "No model that follows instructions: the Follow-up window can't send typed messages. Choose a model here or for the Prompt action.";
        if (current.FollowUpProviderKind is not null && string.IsNullOrEmpty(current.FollowUpModel))
            return "Choose a model. Until then, Follow-up uses the Prompt action's model.";
        return null;
    }

    private void OnSendModePicked()
    {
        if (_syncing || SendModeBox.SelectedIndex < 0) return;
        var mode = SendModeBox.SelectedIndex == 1 ? FollowUpSendMode.FullConversation : FollowUpSendMode.LastMessage;
        Save("followUpSendMode", s => s with { FollowUpSendMode = mode });
    }

    /// <summary>Custom starts from the Prompt action's provider and model; Same as Prompt clears both.</summary>
    private void OnModelSourcePicked()
    {
        if (_syncing || ModelSourceBox.SelectedIndex < 0) return;
        if (ModelSourceBox.SelectedIndex == 1)
        {
            Save("followUpProviderKind", s => s.FollowUpProviderKind is not null
                ? s
                : s with { FollowUpProviderKind = s.PromptConfig.ProviderKind, FollowUpModel = s.PromptConfig.Model });
        }
        else
        {
            Save("followUpProviderKind", s => s with { FollowUpProviderKind = null, FollowUpModel = null });
        }
    }

    private void OnProviderPicked()
    {
        if (_syncing || ProviderBox.SelectedIndex < 0 || ProviderBox.SelectedIndex >= Providers.Count) return;
        var kind = Providers[ProviderBox.SelectedIndex];
        if (_services?.Settings.Current.FollowUpProviderKind == kind) return;
        Save("followUpProviderKind", s => s.FollowUpProviderKind == kind
            ? s
            : s with { FollowUpProviderKind = kind, FollowUpModel = InitialModel(s, kind) });
    }

    /// <summary>Only while a custom provider is chosen: a late save after Same as Prompt is dropped.</summary>
    private void OnModelCommitted(string text)
    {
        if (_services?.Settings.Current is not { FollowUpProviderKind: not null } current || current.FollowUpModel == text) return;
        Save("followUpModel", s => s.FollowUpProviderKind is null ? s : s with { FollowUpModel = text });
    }

    /// <summary>
    /// The model picked when the provider changes: the Prompt action's model on its provider, else the default local
    /// model (the local provider) or the provider's default model; "" when it has none.
    /// </summary>
    private static string InitialModel(AppSettings settings, ProviderKind kind)
    {
        if (kind == settings.PromptConfig.ProviderKind) return settings.PromptConfig.Model;
        if (kind == ProviderKind.MlxLocal) return (GgufCatalog.Find(settings.DefaultLocalModelId) ?? GgufCatalog.Default).Id;
        return kind.DefaultModel() ?? "";
    }

    private static string ProviderModel(ProviderKind kind, string model) =>
        kind.UsesModel() && model.Length > 0 ? $"{kind.DisplayName()} · {model}" : kind.DisplayName();

    private static int IndexOf(IReadOnlyList<ProviderKind> list, ProviderKind kind)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == kind) return i;
        }
        return -1;
    }

    // Actions.

    private void RefreshActions(AppSettings current, bool enabled)
    {
        var limit = AppSettings.FollowUpActionLimit;
        var chosen = current.EffectiveFollowUpActionIds();
        var items = chosen.Select(id => Item(current, id)).ToList();
        CountText.Text = $"{chosen.Count} of {limit}";
        ActionsCard.IsEnabled = enabled;
        ResetButton.Visibility = current.FollowUpActionIds is not null ? Visibility.Visible : Visibility.Collapsed;

        var available = current.ActionOrder
            .Where(id => FollowUpTranscript.IsButtonEligible(id, current.CustomActions) && !chosen.Contains(id))
            .ToList();
        AddActionButton.IsEnabled = chosen.Count < limit && available.Count > 0;
        AddActionMenu.Items.Clear();
        foreach (var id in available)
        {
            var item = Item(current, id);
            var entry = new MenuFlyoutItem { Text = item.Label, Icon = Icon(item) };
            entry.Click += (_, _) => Save("followUpActionIDs", s => s.EffectiveFollowUpActionIds().Contains(id)
                ? s
                : s with { FollowUpActionIds = [.. s.EffectiveFollowUpActionIds(), id] });
            AddActionMenu.Items.Add(entry);
        }

        if (_shownRows is { } shown && shown.Enabled == enabled && shown.Items.SequenceEqual(items)) return;
        _shownRows = (items, enabled);
        ChosenList.Children.Clear();
        for (var i = 0; i < items.Count; i++)
            ChosenList.Children.Add(Row(items[i], first: i == 0, last: i == items.Count - 1, enabled));
    }

    /// <summary>One chosen action: icon and title, then Move up, Move down and Remove.</summary>
    private SettingsCard Row(FollowUpActionItem item, bool first, bool last, bool enabled)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        buttons.Children.Add(RowButton("", "Move up", !first, () => Move(item.Id, -1)));
        buttons.Children.Add(RowButton("", "Move down", !last, () => Move(item.Id, 1)));
        buttons.Children.Add(RowButton("", "Remove from the Follow-up window", true, () => Remove(item.Id)));
        return new SettingsCard
        {
            HeaderIcon = Icon(item),
            Header = item.Label,
            Content = buttons,
            IsEnabled = enabled,
        };
    }

    private static Button RowButton(string glyph, string label, bool isEnabled, Action click)
    {
        var button = new Button
        {
            Content = new FontIcon { FontSize = 14, Glyph = glyph },
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            IsEnabled = isEnabled,
        };
        AutomationProperties.SetName(button, label);
        HoverTooltip.SetText(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    private void Move(ActionIdentifier id, int offset) => Save("followUpActionIDs", s =>
    {
        var ids = s.EffectiveFollowUpActionIds().ToList();
        var index = ids.IndexOf(id);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= ids.Count) return s;
        (ids[index], ids[target]) = (ids[target], ids[index]);
        return s with { FollowUpActionIds = ids };
    });

    private void Remove(ActionIdentifier id) => Save("followUpActionIDs", s =>
    {
        var ids = s.EffectiveFollowUpActionIds().ToList();
        return ids.Remove(id) ? s with { FollowUpActionIds = ids } : s;
    });

    /// <summary>The action's title and icon as the Follow-up window shows its button; an untitled custom action reads "(untitled)".</summary>
    private static FollowUpActionItem Item(AppSettings settings, ActionIdentifier id)
    {
        var item = FollowUpViewModel.ItemFor(settings, id) ?? new FollowUpActionItem(id, "Custom", "", null);
        return item.Label.Length == 0 ? item with { Label = "(untitled)" } : item;
    }

    private static FontIcon Icon(FollowUpActionItem item) => item.Emoji is { } emoji
        ? new FontIcon { FontFamily = new FontFamily("Segoe UI Emoji"), Glyph = emoji }
        : new FontIcon { Glyph = item.Glyph ?? "" };

    /// <summary>Saves one change; a failed write is logged and the controls go back to the saved settings.</summary>
    private void Save(string key, Func<AppSettings, AppSettings> change)
    {
        if (_syncing || _model is null) return;
        if (!_model.Save(key, change)) Refresh();
    }
}
