using Microsoft.UI.Dispatching;
using PopGuy.Core.Actions;
using PopGuy.Core.Diff;
using PopGuy.Core.Icons;
using PopGuy.Core.Settings;
using PopGuy.Core.Toolbar;

namespace PopGuy.FollowUp;

/// <summary>One Follow-up action button: its title and its icon, a Segoe Fluent Icons glyph or an emoji (exactly one is set).</summary>
internal sealed record FollowUpActionItem(ActionIdentifier Id, string Label, string? Glyph, string? Emoji);

/// <summary>
/// The state one <see cref="FollowUpWindow"/> shows (macOS FollowUpView's state): a snapshot of the Core
/// <see cref="FollowUpSession"/> and the settings it reads, refreshed on the UI thread. The session raises its changes on
/// any thread (streaming runs on the pool): they are marshalled through the dispatcher and coalesced, so a burst of
/// tokens is one refresh. <see cref="Changed"/> is raised on the UI thread after each refresh; the window then reads
/// the properties. Also holds the view-only state: the per-message Diff/Text choice, each finished message's diff
/// (computed once), and which action button started the current run.
/// <para>
/// Diff/Text (macOS showsDiff): a finished AI message offers the toggle when its diff has a change (the seed result
/// only when its action is Improve or Proofread). A message the user clicked keeps that choice. Otherwise the seed
/// result opens as Text, and only the LAST AI message of a later turn defaults to Diff, when its turn rewrites the text
/// (a typed instruction or built-in Improve/Proofread). A new AI message opens on Text instead when the seed cannot be
/// diffed (a translation) or the user's latest Diff/Text click in this window (on any message) was Text: that choice is
/// set once when the message appears, so a later click on another message does not flip it. Core messages do not carry
/// the rewrite flag, so it is recorded per message id when the message first appears (an action turn from the action
/// this view model started). A new turn makes the previous last message Text again (its default changes).
/// </para>
/// UI thread only (except the session and settings events). UNTRUSTED DATA: texts are shown as plain text or through
/// the Markdown renderer, never as markup, and never logged.
/// </summary>
internal sealed class FollowUpViewModel
{
    /// <summary>Longest selection the header's tooltip shows in full (macOS selectedTextTooltipLimit, as the toolbar).</summary>
    private const int SelectedTextTooltipLimit = 600;

    /// <summary>The Follow-up diff has no accept/reject: every hunk is accepted (one shared instance, for DiffView's reference check).</summary>
    public static readonly IReadOnlySet<int> NoRejectedHunks = new HashSet<int>();

    private readonly FollowUpSession _session;
    private readonly SettingsStore _settings;
    private readonly DispatcherQueue _dispatcher;

    /// <summary>Per AI message: its turn rewrites the text (a typed instruction or Improve/Proofread), so it may default to Diff.</summary>
    private readonly Dictionary<Guid, bool> _diffCapable = [];

    /// <summary>Diff (true) or Text (false) the user picked per AI message; messages without an entry use the default.</summary>
    private readonly Dictionary<Guid, bool> _diffChoices = [];

    /// <summary>The user's latest Diff (true) or Text (false) click in this window, on any message; null: none yet.</summary>
    private bool? _lastDiffChoice;

    /// <summary>The diff of each finished AI message against its baseline; null when it has none worth showing.</summary>
    private readonly Dictionary<Guid, IReadOnlyList<DiffSegment>?> _diffCache = [];

    /// <summary>While <see cref="Run"/> starts an action: whether that action rewrites the text, for its new AI message.</summary>
    private bool? _pendingActionDiffCapable;

    private int _refreshQueued;
    private bool _detached;
    private bool _canPutBack;
    private bool _isPuttingBack;
    private string? _notice;

    public FollowUpViewModel(FollowUpSession session, SettingsStore settings, DispatcherQueue dispatcher)
    {
        _session = session;
        _settings = settings;
        _dispatcher = dispatcher;
        var selection = session.Seed.SelectionText;
        SelectedTextDisplay = string.Join(' ', selection.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        SelectedTextTooltip = TruncateForTooltip(selection);
        _session.Changed += OnSessionChanged;
        _settings.Changed += OnSettingsChanged;
        Refresh();
    }

    /// <summary>Raised on the UI thread after the state was read again.</summary>
    public event Action? Changed;

    public FollowUpSession Session => _session;

    public FollowUpSeed Seed => _session.Seed;

    /// <summary>The conversation, oldest first (the seed's result first).</summary>
    public IReadOnlyList<FollowUpMessage> Messages { get; private set; } = [];

    public bool IsRunning { get; private set; }

    /// <summary>The close confirmation is showing.</summary>
    public bool IsConfirmingClose { get; private set; }

    public bool IsPinned { get; private set; }

    /// <summary>The input and the action buttons show (a pinned window opens without them until its Follow-up button).</summary>
    public bool IsInputRevealed { get; private set; }

    /// <summary>
    /// The Follow-up button that reveals a hidden input shows: the input is hidden and Follow-up is on in Settings (off:
    /// a pinned window keeps only its messages, Copy and Put back).
    /// </summary>
    public bool ShowsRevealInput { get; private set; }

    /// <summary>The action button that started the current run (it shows the spinner); null for a typed instruction.</summary>
    public ActionIdentifier? RunningActionId { get; private set; }

    /// <summary>The selection with every whitespace run as one space (macOS SelectedTextHeader.displayText).</summary>
    public string SelectedTextDisplay { get; }

    /// <summary>The selection for the header's tooltip: at most <see cref="SelectedTextTooltipLimit"/> characters plus "…".</summary>
    public string SelectedTextTooltip { get; }

    /// <summary>"Preserve formatting": finished results render as Markdown.</summary>
    public bool PreserveFormatting { get; private set; }

    /// <summary>The result text's font size (resultFontSize: the Caption, Body and Body Large sizes; the window has no zoom).</summary>
    public double ResultFontSize { get; private set; } = 14;

    public double ResultLineHeight { get; private set; } = 20;

    /// <summary>The action buttons (at most <see cref="AppSettings.FollowUpActionLimit"/>), as the toolbar shows them.</summary>
    public IReadOnlyList<FollowUpActionItem> Actions { get; private set; } = [];

    /// <summary>Why a typed instruction cannot run (no Follow-up model); null when it can.</summary>
    public string? InstructionDisabledReason { get; private set; }

    /// <summary>The input has text to send and a send can start now.</summary>
    public bool CanSend =>
        !IsRunning && InstructionDisabledReason is null && !string.IsNullOrWhiteSpace(_session.Draft);

    /// <summary>The instruction input's text (the session's draft). Setting it raises nothing.</summary>
    public string Draft
    {
        get => _session.Draft;
        set => _session.Draft = value;
    }

    /// <summary>The latest finished, successful result (a streaming or stopped one is skipped), else the selection.</summary>
    public string LatestResult => _session.LatestResult;

    /// <summary>The controller can paste into the window's source (its source window is known).</summary>
    public bool CanPutBack
    {
        get => _canPutBack;
        set => SetAndRaise(ref _canPutBack, value);
    }

    /// <summary>A Put back is running: the button is disabled.</summary>
    public bool IsPuttingBack
    {
        get => _isPuttingBack;
        set => SetAndRaise(ref _isPuttingBack, value);
    }

    /// <summary>
    /// Put back shows: the controller can paste, the seed's source is an editable field of a known app, and the window
    /// is not pinned (a pinned window is a reference to keep: Copy only).
    /// </summary>
    public bool ShowsPutBack => _canPutBack && Seed.CanPasteBack && !IsPinned;

    public string PutBackTooltip => $"Put back into {(string.IsNullOrEmpty(Seed.SourceAppName) ? "the app" : Seed.SourceAppName)}";

    /// <summary>A short note under the footer (a Put back that copied instead); null: none.</summary>
    public string? Notice
    {
        get => _notice;
        set
        {
            if (_notice == value) return;
            _notice = value;
            if (!_detached) Changed?.Invoke();
        }
    }

    /// <summary>Why the action button <paramref name="id"/> cannot run; null when it can or while a run is going (macOS).</summary>
    public string? ActionDisabledReason(ActionIdentifier id) => IsRunning ? null : _session.DisabledReason(id);

    // Diff/Text.

    /// <summary>The message's diff when it offers the Diff/Text toggle; null otherwise. The same list each time (cached).</summary>
    public IReadOnlyList<DiffSegment>? DiffSegments(FollowUpMessage message) =>
        message.IsSuccessfulResult && _diffCache.TryGetValue(message.Id, out var segments) ? segments : null;

    /// <summary>
    /// The user's choice (or the Text set when the message appeared), else Text for the seed result, else Diff only for
    /// the last AI message of a turn that rewrites the text.
    /// </summary>
    public bool ShowsDiff(FollowUpMessage message)
    {
        if (_diffChoices.TryGetValue(message.Id, out var choice)) return choice;
        if (Messages.Count == 0 || Messages[0].Id == message.Id) return false;
        var lastAi = Messages.LastOrDefault(m => m.Role == FollowUpRole.Ai);
        return lastAi?.Id == message.Id && _diffCapable.GetValueOrDefault(message.Id);
    }

    /// <summary>The user picked Diff (true) or Text (false) for one message; new responses follow that pick.</summary>
    public void SetShowsDiff(Guid messageId, bool diff)
    {
        _diffChoices[messageId] = diff;
        _lastDiffChoice = diff;
        if (!_detached) Changed?.Invoke();
    }

    // Commands.

    /// <summary>
    /// Sends a typed instruction (Enter or Send). True when the turn started (the session cleared its draft); false
    /// while running, without a Follow-up model, or for a blank text.
    /// </summary>
    public bool Send(string text)
    {
        if (_detached || _session.IsRunning || _session.InstructionDisabledReason is not null) return false;
        var before = _session.Messages.Count;
        _ = _session.SendAsync(text);
        var started = _session.Messages.Count != before;
        if (started) RunningActionId = null;
        Refresh();
        return started;
    }

    /// <summary>Runs the action button <paramref name="id"/> on the latest result; nothing while running.</summary>
    public void Run(ActionIdentifier id)
    {
        if (_detached || _session.IsRunning) return;
        RunningActionId = id;
        // The session adds the turn's messages and raises Changed before it returns (on this thread: refreshed at once).
        _pendingActionDiffCapable = IsDiffAction(id);
        try
        {
            _ = _session.RunAsync(id);
        }
        finally
        {
            _pendingActionDiffCapable = null;
        }
        Refresh();
    }

    public void Stop() => _session.Stop();

    /// <summary>
    /// The header's Pin toggle. Pinning answers the confirmation with Pin (a showing confirmation closes too); unpinning
    /// brings the confirmation back for every close trigger.
    /// </summary>
    public void TogglePin()
    {
        if (_detached) return;
        if (_session.IsPinned) _session.IsPinned = false;
        else _session.Confirm(FollowUpCloseChoice.Pin);
    }

    /// <summary>The Follow-up button: shows the input and the action buttons.</summary>
    public void RevealInput()
    {
        if (!_detached) _session.IsInputRevealed = true;
    }

    /// <summary>Asks the session to close (see <see cref="FollowUpSession.RequestClose"/>); true when the window should close now.</summary>
    public bool RequestClose(FollowUpCloseTrigger trigger) => !_detached && _session.RequestClose(trigger);

    /// <summary>Answers the close confirmation; true when the window should close now.</summary>
    public bool Confirm(FollowUpCloseChoice choice) => !_detached && _session.Confirm(choice);

    /// <summary>The window closed: stops following the session and the settings, and stops a run.</summary>
    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _session.Changed -= OnSessionChanged;
        _settings.Changed -= OnSettingsChanged;
        _session.Stop();
    }

    // Refresh.

    private void OnSessionChanged() => QueueRefresh();

    private void OnSettingsChanged(object? sender, EventArgs e) => QueueRefresh();

    /// <summary>On the UI thread now (a click reacts at once), else once on the next dispatcher turn.</summary>
    private void QueueRefresh()
    {
        if (_dispatcher.HasThreadAccess)
        {
            Refresh();
            return;
        }
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _dispatcher.TryEnqueue(() =>
        {
            Volatile.Write(ref _refreshQueued, 0);
            Refresh();
        });
    }

    private void Refresh()
    {
        if (_detached) return;
        Messages = _session.Messages;
        IsRunning = _session.IsRunning;
        IsConfirmingClose = _session.CloseState == FollowUpCloseState.Confirming;
        IsPinned = _session.IsPinned;
        IsInputRevealed = _session.IsInputRevealed;
        if (!IsRunning) RunningActionId = null;
        var s = _settings.Current;
        ShowsRevealInput = !IsInputRevealed && s.FollowUpEnabled;
        PreserveFormatting = s.PreserveFormatting;
        (ResultFontSize, ResultLineHeight) = s.ResultFontSize switch
        {
            Core.Settings.ResultFontSize.Small => (12d, 16d),
            Core.Settings.ResultFontSize.Big => (18d, 24d),
            _ => (14d, 20d),
        };
        var actions = Items(s);
        if (!actions.SequenceEqual(Actions)) Actions = actions;
        InstructionDisabledReason = _session.InstructionDisabledReason;
        UpdateDiffState();
        Changed?.Invoke();
    }

    /// <summary>
    /// Records each new AI message's diff-capable flag (and its Text default, see the class summary), and computes each
    /// newly finished message's diff once.
    /// </summary>
    private void UpdateDiffState()
    {
        var firstId = Messages.Count > 0 ? Messages[0].Id : Guid.Empty;
        foreach (var message in Messages)
        {
            if (message.Role != FollowUpRole.Ai) continue;
            if (!_diffCapable.ContainsKey(message.Id))
            {
                if (message.Id == firstId)
                {
                    _diffCapable[message.Id] = Seed.IsDiffCapable;
                }
                else if (message.Instruction is not null)
                {
                    _diffCapable[message.Id] = true;
                }
                else
                {
                    _diffCapable[message.Id] = _pendingActionDiffCapable ?? false;
                    _pendingActionDiffCapable = null;
                }
                if (message.Id != firstId && (_lastDiffChoice == false || !Seed.IsDiffCapable))
                    _diffChoices.TryAdd(message.Id, false);
            }
            if (!message.IsSuccessfulResult || _diffCache.ContainsKey(message.Id) || message.Baseline is not { } baseline)
                continue;
            // The seed result offers a diff only when its action does (Improve, Proofread), as in the toolbar.
            if (message.Id == firstId && !Seed.IsDiffCapable)
            {
                _diffCache[message.Id] = null;
                continue;
            }
            var segments = DiffAlgorithm.Diff(baseline, message.Text);
            _diffCache[message.Id] = segments.Any(segment => segment.Kind != DiffKind.Equal) ? segments : null;
        }
    }

    private void SetAndRaise(ref bool field, bool value)
    {
        if (field == value) return;
        field = value;
        if (!_detached) Changed?.Invoke();
    }

    private static bool IsDiffAction(ActionIdentifier id) =>
        id is { Type: ActionIdentifierType.Builtin, BuiltinKind: ActionKind.Improve or ActionKind.Proofread };

    /// <summary>The first <see cref="SelectedTextTooltipLimit"/> characters plus "…"; a surrogate pair is never split.</summary>
    private static string TruncateForTooltip(string text)
    {
        if (text.Length <= SelectedTextTooltipLimit) return text;
        var length = char.IsHighSurrogate(text[SelectedTextTooltipLimit - 1])
            ? SelectedTextTooltipLimit - 1
            : SelectedTextTooltipLimit;
        return string.Concat(text.AsSpan(0, length), "…");
    }

    // The buttons' labels and icons (macOS FollowUpView.actionDisplay): Prompt, Speak and Look up never appear.

    private static List<FollowUpActionItem> Items(AppSettings settings) =>
        [.. settings.EffectiveFollowUpActionIds()
            .Take(AppSettings.FollowUpActionLimit)
            .Select(id => ItemFor(settings, id))
            .OfType<FollowUpActionItem>()];

    internal static FollowUpActionItem? ItemFor(AppSettings settings, ActionIdentifier id)
    {
        switch (id.Type)
        {
            case ActionIdentifierType.Builtin:
                return id.BuiltinKind switch
                {
                    ActionKind.Improve => Builtin(id, "Improve", "wand.and.stars"),
                    ActionKind.Shorten => Builtin(id, "Shorten", "text.badge.minus"),
                    ActionKind.Proofread => Builtin(id, "Proofread", "checkmark.bubble"),
                    ActionKind.Translate => Builtin(id, "Translate", "character.bubble"),
                    _ => null,
                };
            case ActionIdentifierType.Custom:
                var custom = settings.CustomActions.FirstOrDefault(a => a.Id == id.CustomId);
                if (custom is null) return null;
                return custom.Icon.Type == ActionIconType.Emoji
                    ? new FollowUpActionItem(id, custom.Title, null, custom.Icon.Value)
                    : new FollowUpActionItem(id, custom.Title, SymbolMap.Glyph(custom.Icon.Value), null);
            default:
                return null;
        }
    }

    private static FollowUpActionItem Builtin(ActionIdentifier id, string label, string sfSymbol) =>
        new(id, label, SymbolMap.Glyph(sfSymbol), null);
}
