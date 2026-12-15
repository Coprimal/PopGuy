using System.Text;
using PopGuy.Core.Actions;
using PopGuy.Core.Diagnostics;
using PopGuy.Core.History;
using PopGuy.Core.Json;
using PopGuy.Core.Providers;
using PopGuy.Core.Settings;

namespace PopGuy.Core.Toolbar;

// The state of one Follow-up window (macOS FollowUpSession.swift, FollowUpRunner.swift and FollowUpSeed.swift): the
// conversation that started from a toolbar result, the draft instruction, pin and close-confirmation state.
//
// Turn rules:
//   - The seed's result is turn 1 (its action, no typed instruction).
//   - A turn's baseline is the latest successful AI text, else the selection. An action button runs on the baseline;
//     a typed instruction is composed by FollowUpTranscript with the send mode (last message or full conversation).
//   - Only successful results feed later turns: error and stopped (partial) messages are skipped, so a stopped run
//     never becomes the next input.
//
// UNTRUSTED DATA: the selection, instructions and results are plain text; the session never interprets them.

/// <summary>
/// The immutable snapshot a toolbar result hands to a Follow-up window (macOS <c>FollowUpSeed</c>,
/// <see cref="ToolbarSession.TryGetFollowUpSeed"/>). The window owns its state from then on, so a new selection cannot
/// change an open window. Core holds no window or process: the App keeps the source app it captured for the toolbar
/// run beside the seed, for Paste back.
/// </summary>
/// <param name="SelectionText">The text the user selected.</param>
/// <param name="FirstMessage">The first AI message: exactly what the toolbar's Copy copies.</param>
/// <param name="ActionName">The name of the action that produced the result, as recorded in history.</param>
public sealed record FollowUpSeed(string SelectionText, string FirstMessage, string ActionName)
{
    /// <summary>That action renders a diff against the selection (Improve, Proofread).</summary>
    public bool IsDiffCapable { get; init; }

    /// <summary>The source app's exe name; null when unknown.</summary>
    public string? SourceExeName { get; init; }

    /// <summary>The source app's display name (<c>{{app}}</c>); null when unknown.</summary>
    public string? SourceAppName { get; init; }

    /// <summary>The browser host (<c>{{domain}}</c>), set only while ignored domains are on.</summary>
    public string? SourceDomain { get; init; }

    /// <summary>The toolbar's Translate target (BCP-47), which built-in Translate uses; null means the default target.</summary>
    public string? TargetLanguage { get; init; }

    /// <summary>The toolbar's <c>{{language}}</c> value; null means the target language code.</summary>
    public string? LanguageName { get; init; }

    /// <summary>The result can be pasted back into the source (an editable field of a known app), as Paste back.</summary>
    public bool CanPasteBack { get; init; }

    /// <summary>The toolbar run's history record that Follow-up turns append to; null when it wrote no history.</summary>
    public Guid? HistoryId { get; init; }
}

/// <summary>Who wrote a Follow-up message.</summary>
public enum FollowUpRole { User, Ai }

/// <summary>One message of a Follow-up conversation (macOS <c>FollowUpMessage</c>).</summary>
/// <param name="Text">User: the typed instruction or the action name. AI: the result (so far, while streaming), or the
/// error message.</param>
public sealed record FollowUpMessage(Guid Id, FollowUpRole Role, string Text)
{
    /// <summary>The turn's typed instruction; null for an action-button turn.</summary>
    public string? Instruction { get; init; }

    /// <summary>The action that ran the turn; null for a typed instruction.</summary>
    public string? ActionName { get; init; }

    /// <summary>AI: the text the turn ran on (the latest successful AI text, else the selection), for the diff view.</summary>
    public string? Baseline { get; init; }

    /// <summary>AI: the run failed and <see cref="Text"/> is the error message.</summary>
    public bool IsError { get; init; }

    /// <summary>AI: the run is still streaming into <see cref="Text"/>.</summary>
    public bool IsStreaming { get; init; }

    /// <summary>AI: the user stopped the run; <see cref="Text"/> is the partial result.</summary>
    public bool IsStopped { get; init; }

    /// <summary>A finished, successful AI result: the only messages later turns build on.</summary>
    public bool IsSuccessfulResult => Role == FollowUpRole.Ai && !IsError && !IsStreaming && !IsStopped;
}

/// <summary>
/// What asked a Follow-up window to close (macOS <c>FollowUpSession.CloseTrigger</c>): its close button, Esc, the
/// window losing the foreground to another app, a new text selection elsewhere, or a successful Put back. Only the
/// close button closes a pinned window; the others are ignored there. Put back closes an unpinned window at once.
/// </summary>
public enum FollowUpCloseTrigger { CloseButton, Escape, ClickOutside, NewSelection, PutBack }

/// <summary>A Follow-up window's close state.</summary>
public enum FollowUpCloseState
{
    Open,

    /// <summary>The close confirmation is showing.</summary>
    Confirming,
}

/// <summary>The user's answer to the close confirmation.</summary>
public enum FollowUpCloseChoice { Discard, Keep, Pin }

/// <summary>
/// One Follow-up window's conversation and runs. Each session has its own lock, generation and cancellation, so windows
/// and the toolbar never cancel each other's runs. <see cref="Changed"/> is raised on any thread (the App marshals to
/// its UI thread), outside the lock: on every state transition, and while streaming at most once per
/// <see cref="ToolbarSession.ProgressInterval"/>. A run that is stopped or replaced sends no more changes and writes no
/// history. Local models need no gate here: the local-model provider serializes its requests (one at a time), so a
/// second run, from this window or the toolbar, waits for the first.
/// </summary>
public sealed class FollowUpSession
{
    /// <summary>Why a typed instruction cannot run: no usable Follow-up model (same text as macOS).</summary>
    public const string NoModelReason = "Choose a Follow-up model in Settings → Follow-up";

    /// <summary>Why an action button cannot run in Follow-up (same text as macOS).</summary>
    public const string UnavailableActionReason = "This action is not available in Follow-up";

    private readonly ActionEngine _engine;
    private readonly HistoryStore _history;
    private readonly Func<AppSettings> _settings;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly List<FollowUpMessage> _messages;
    private int _generation;
    private CancellationTokenSource? _cts;

    // The streaming AI message of the current run and its text so far (progress is throttled, so Stop reads the buffer).
    private Guid? _runningId;
    private StringBuilder? _runningBuffer;

    private string _draft = "";
    private bool _pinned;
    private bool _inputRevealed;
    private FollowUpCloseState _closeState = FollowUpCloseState.Open;

    public FollowUpSession(
        FollowUpSeed seed, ActionEngine engine, HistoryStore history, Func<AppSettings> settings, TimeProvider? clock = null)
    {
        Seed = seed;
        _engine = engine;
        _history = history;
        _settings = settings;
        _clock = clock ?? TimeProvider.System;
        _messages =
        [
            new FollowUpMessage(Guid.NewGuid(), FollowUpRole.Ai, seed.FirstMessage)
            {
                ActionName = seed.ActionName,
                Baseline = seed.SelectionText,
            },
        ];
    }

    public event Action? Changed;

    public FollowUpSeed Seed { get; }

    /// <summary>
    /// The diagnostics log: a failed run that was not stopped or replaced writes one content-free line (macOS
    /// FollowUpRunner); a cancellation none. Null: nothing is logged.
    /// </summary>
    public Action<string>? Log { get; init; }

    /// <summary>A snapshot of the conversation, oldest first; the seed's result is the first message.</summary>
    public IReadOnlyList<FollowUpMessage> Messages
    {
        get
        {
            lock (_gate)
                return [.. _messages];
        }
    }

    /// <summary>A run is streaming; sends and action buttons are refused until it ends.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
                return _runningId is not null;
        }
    }

    /// <summary>The latest successful AI text, else the selection: the next turn's input and baseline.</summary>
    public string LatestResult
    {
        get
        {
            lock (_gate)
                return LatestResultLocked();
        }
    }

    /// <summary>
    /// The instruction input's text. Setting it raises no <see cref="Changed"/> (the input already shows it); a send
    /// that starts clears it and raises one.
    /// </summary>
    public string Draft
    {
        get
        {
            lock (_gate)
                return _draft;
        }
        set
        {
            lock (_gate)
                _draft = value;
        }
    }

    /// <summary>The window is pinned: only its close button closes it, without confirmation.</summary>
    public bool IsPinned
    {
        get
        {
            lock (_gate)
                return _pinned;
        }
        set => Set(ref _pinned, value);
    }

    /// <summary>The instruction input is shown.</summary>
    public bool IsInputRevealed
    {
        get
        {
            lock (_gate)
                return _inputRevealed;
        }
        set => Set(ref _inputRevealed, value);
    }

    public FollowUpCloseState CloseState
    {
        get
        {
            lock (_gate)
                return _closeState;
        }
    }

    /// <summary>Why a typed instruction cannot run now (<see cref="NoModelReason"/>); null when it can (the caller
    /// also disables the input while <see cref="IsRunning"/>).</summary>
    public string? InstructionDisabledReason => _settings().EffectiveFollowUpConfig() is null ? NoModelReason : null;

    /// <summary>Why the action button <paramref name="id"/> cannot run (<see cref="UnavailableActionReason"/>); null when
    /// it can (the caller also disables it while <see cref="IsRunning"/>).</summary>
    public string? DisabledReason(ActionIdentifier id) =>
        ResolveAction(id, _settings()) is null ? UnavailableActionReason : null;

    /// <summary>
    /// Sends a typed instruction through the Follow-up model (<see cref="AppSettings.EffectiveFollowUpConfig"/>), composed
    /// with the settings' send mode and run as the engine's literal prompt (never token-expanded). The task completes
    /// when the run ends. A blank instruction, a send while running and a missing model change nothing (the draft is
    /// kept); a started send clears the draft.
    /// </summary>
    public Task SendAsync(string instruction)
    {
        var typed = instruction.Trim();
        if (typed.Length == 0)
            return Task.CompletedTask;
        var s = _settings();
        if (s.EffectiveFollowUpConfig() is not { } config)
            return Task.CompletedTask;

        Guid messageId;
        string baseline;
        ActionRequest request;
        int generation;
        CancellationToken ct;
        lock (_gate)
        {
            if (_runningId is not null)
                return Task.CompletedTask;
            baseline = LatestResultLocked();
            var (prompt, input) = FollowUpTranscript.Compose(typed, s.FollowUpSendMode, Seed.SelectionText, TurnsLocked());
            request = new ActionRequest(new EngineAction.Custom(""), input, config.ProviderKind, config.Model)
            {
                LiteralPrompt = prompt,
            };
            messageId = BeginLocked(typed, actionName: null, baseline, out generation, out ct);
            _draft = "";
        }
        Changed?.Invoke();
        var language = Seed.LanguageName ?? Seed.TargetLanguage ?? s.DefaultTargetLanguage;
        return Stream(request, config.ProviderKind, config.Model, language, s, typed, actionName: null, baseline,
            messageId, generation, ct);
    }

    /// <summary>
    /// Runs the action button <paramref name="actionId"/> on <see cref="LatestResult"/>, resolved and prompted exactly as
    /// on the toolbar. The task completes when the run ends. An action that is not a Follow-up button, cannot be
    /// resolved, or a run while running changes nothing.
    /// </summary>
    public Task RunAsync(ActionIdentifier actionId)
    {
        var s = _settings();
        if (ResolveAction(actionId, s) is not { } resolved)
            return Task.CompletedTask;

        Guid messageId;
        string baseline;
        int generation;
        CancellationToken ct;
        lock (_gate)
        {
            if (_runningId is not null)
                return Task.CompletedTask;
            baseline = LatestResultLocked();
            messageId = BeginLocked(typed: null, resolved.ActionName, baseline, out generation, out ct);
        }
        Changed?.Invoke();
        var request = new ActionRequest(resolved.Action, baseline, resolved.Kind, resolved.Model);
        return Stream(request, resolved.Kind, resolved.Model, resolved.Language, s, typed: null, resolved.ActionName,
            baseline, messageId, generation, ct);
    }

    /// <summary>Stops the current run: its AI message keeps the partial text, marked stopped; nothing is recorded.</summary>
    public void Stop()
    {
        bool stopped;
        lock (_gate)
            stopped = StopLocked();
        if (stopped)
            Changed?.Invoke();
    }

    /// <summary>
    /// Asks to close the window; true when it should close now. Pinned: only the close button closes, without
    /// confirmation (the run stops); other triggers (Escape, ClickOutside, NewSelection, PutBack) are ignored. Unpinned:
    /// a finished Put back closes at once (the run stops; the text went where it belongs), every other trigger shows the
    /// confirmation.
    /// </summary>
    public bool RequestClose(FollowUpCloseTrigger trigger)
    {
        bool close;
        lock (_gate)
        {
            if (_pinned)
            {
                if (trigger != FollowUpCloseTrigger.CloseButton)
                    return false;
                StopLocked();
                close = true;
            }
            else if (trigger == FollowUpCloseTrigger.PutBack)
            {
                StopLocked();
                close = true;
            }
            else
            {
                _closeState = FollowUpCloseState.Confirming;
                close = false;
            }
        }
        Changed?.Invoke();
        return close;
    }

    /// <summary>
    /// Answers the close confirmation; true when the window should close. Discard stops the run and closes, Keep stays
    /// open, Pin pins the window and stays open.
    /// </summary>
    public bool Confirm(FollowUpCloseChoice choice)
    {
        lock (_gate)
        {
            _closeState = FollowUpCloseState.Open;
            switch (choice)
            {
                case FollowUpCloseChoice.Discard:
                    StopLocked();
                    break;
                case FollowUpCloseChoice.Pin:
                    _pinned = true;
                    break;
            }
        }
        Changed?.Invoke();
        return choice == FollowUpCloseChoice.Discard;
    }

    // macOS followUpTarget + resolve: only Follow-up buttons, through the toolbar's own mapping. The text is not read.
    private ToolbarSession.Resolved? ResolveAction(ActionIdentifier id, AppSettings s)
    {
        if (!FollowUpTranscript.IsButtonEligible(id, s.CustomActions))
            return null;
        return ToolbarSession.Resolve(new ToolbarRun(id, "")
        {
            TargetLanguage = Seed.TargetLanguage,
            LanguageName = Seed.LanguageName,
        }, s);
    }

    // Appends the user message and the streaming AI message, and starts a new generation.
    private Guid BeginLocked(string? typed, string? actionName, string baseline, out int generation, out CancellationToken ct)
    {
        _messages.Add(new FollowUpMessage(Guid.NewGuid(), FollowUpRole.User, typed ?? actionName ?? "")
        {
            Instruction = typed,
            ActionName = actionName,
        });
        var id = Guid.NewGuid();
        _messages.Add(new FollowUpMessage(id, FollowUpRole.Ai, "")
        {
            Instruction = typed,
            ActionName = actionName,
            Baseline = baseline,
            IsStreaming = true,
        });
        _generation++;
        generation = _generation;
        _cts = new CancellationTokenSource();
        ct = _cts.Token;
        _runningId = id;
        _runningBuffer = new StringBuilder();
        return id;
    }

    private async Task Stream(
        ActionRequest plain, ProviderKind kind, string model, string language, AppSettings s, string? typed,
        string? actionName, string baseline, Guid messageId, int generation, CancellationToken ct)
    {
        var startedAt = _clock.GetUtcNow();
        var request = plain with
        {
            BaseUrl = ProviderFactory.ResolveBaseUrl(kind, s),
            ExecutablePath = ProviderFactory.ResolveExecutablePath(kind, s),
            PreserveFormatting = s.PreserveFormatting,
            GlobalPrompt = s.GlobalPrompt,
            Context = new PromptContext(
                Seed.SourceAppName ?? "", Seed.SourceDomain ?? "",
                PromptContext.DateString(startedAt, _clock.LocalTimeZone), language),
        };

        var lastRaised = startedAt;
        string? output = null;
        string? error = null;
        Exception? failure = null;
        try
        {
            // Every engine failure surfaces on the first MoveNextAsync, so one try covers the whole enumeration.
            await foreach (var token in _engine.StreamAsync(request, ct))
            {
                string? progress;
                lock (_gate)
                {
                    if (generation != _generation)
                        return;
                    _runningBuffer!.Append(token);
                    var now = _clock.GetUtcNow();
                    progress = now - lastRaised < ToolbarSession.ProgressInterval ? null : _runningBuffer.ToString();
                    if (progress is not null)
                    {
                        lastRaised = now;
                        ReplaceLocked(messageId, m => m with { Text = progress });
                    }
                }
                if (progress is not null)
                    Changed?.Invoke();
            }
            lock (_gate)
            {
                if (generation != _generation)
                    return;
                output = ActionEngine.StripWrappingQuotes(_runningBuffer!.ToString(), baseline);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return; // Stopped: Stop already marked the message.
        }
        catch (Exception e)
        {
            error = e.Message;
            failure = e;
        }

        lock (_gate)
        {
            if (generation != _generation)
                return;
            ReplaceLocked(messageId, m => m with { Text = error ?? output!, IsError = error is not null, IsStreaming = false });
            _runningId = null;
            _runningBuffer = null;
            _cts?.Dispose();
            _cts = null;
        }
        Changed?.Invoke();

        // Metadata only: the error's kind or status, never its message.
        if (failure is not null && Log is { } log && !DiagnosticsFormat.IsCancellation(failure))
            log($"followup: request failed, provider={RawValueEnumConverter<ProviderKind>.ToRaw(kind)} "
                + $"model={DiagnosticsFormat.SafeModel(model)}, {DiagnosticsFormat.ErrorSummary(failure)}");

        if (s.HistoryEnabled && Seed.HistoryId is { } recordId)
        {
            _history.AppendFollowUp(recordId, new FollowUpTurn
            {
                Instruction = typed,
                ActionName = actionName,
                Input = baseline,
                Output = output ?? "",
                ProviderKind = kind,
                Model = model,
                Success = error is null,
                ErrorMessage = error,
            }, s.HistoryStoreFullText);
        }
    }

    // Bump the generation first so the run's late tokens and completion are discarded. The cancelled source is not
    // disposed: its stream may still register on the token while it unwinds.
    private bool StopLocked()
    {
        if (_runningId is not { } id)
            return false;
        _generation++;
        _cts?.Cancel();
        _cts = null;
        var partial = _runningBuffer?.ToString() ?? "";
        ReplaceLocked(id, m => m with { Text = partial, IsStreaming = false, IsStopped = true });
        _runningId = null;
        _runningBuffer = null;
        return true;
    }

    private void ReplaceLocked(Guid id, Func<FollowUpMessage, FollowUpMessage> change)
    {
        var index = _messages.FindIndex(m => m.Id == id);
        if (index >= 0)
            _messages[index] = change(_messages[index]);
    }

    private string LatestResultLocked() => _messages.LastOrDefault(m => m.IsSuccessfulResult)?.Text ?? Seed.SelectionText;

    // Earlier turns for the transcript: every successful AI result, oldest first.
    private List<FollowUpTranscript.Turn> TurnsLocked() =>
        [.. _messages.Where(m => m.IsSuccessfulResult).Select(m => new FollowUpTranscript.Turn(m.Instruction, m.ActionName, m.Text))];

    /// <summary>Sets a flag; raises <see cref="Changed"/> only when it changed.</summary>
    private void Set(ref bool flag, bool value)
    {
        lock (_gate)
        {
            if (flag == value) return;
            flag = value;
        }
        Changed?.Invoke();
    }
}
