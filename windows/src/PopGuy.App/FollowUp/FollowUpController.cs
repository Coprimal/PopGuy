using Microsoft.UI.Dispatching;
using PopGuy.Core.Actions;
using PopGuy.Core.Diagnostics;
using PopGuy.Core.History;
using PopGuy.Core.Settings;
using PopGuy.Core.Toolbar;
using PopGuy.Platform.Capture;
using PopGuy.Platform.Output;
using PopGuy.Platform.SystemServices;
using PopGuy.Platform.Windowing;
using PopGuy.Toolbar;
using DrawingRectangle = System.Drawing.Rectangle;

namespace PopGuy.FollowUp;

/// <summary>
/// Owns the Follow-up windows (macOS FollowUpPanelController.swift): one <see cref="FollowUpWindow"/> per conversation,
/// each with its own Core <see cref="FollowUpSession"/>. Several may be open at once (pinned ones stay until their close
/// button).
/// <para>
/// Close triggers: a new selection elsewhere (<see cref="SelectionChanged"/>) asks every window with
/// <see cref="FollowUpCloseTrigger.NewSelection"/>; Esc and the window losing the foreground are the window's own. An
/// unpinned window shows its confirmation, a pinned one ignores them.
/// </para>
/// <para>
/// Put back pastes into the source app the toolbar captured for that run, through <see cref="PasteBack"/> (the user's
/// clipboard comes back). Only while that window still exists and still belongs to the same process and executable (a
/// window handle or process id can be reused); otherwise nothing happens. Windows refusing the foreground copies the
/// text instead, with the toolbar's "Copied instead" note; any other refusal does nothing. While it runs (one at a time,
/// app-wide), neither a new selection nor the window's deactivation (the paste gives the source the foreground) asks to
/// close. A successful paste then asks with <see cref="FollowUpCloseTrigger.PutBack"/>: an unpinned window closes at
/// once (a pinned one shows no Put back).
/// </para>
/// UI thread only, except <see cref="IsOwnWindow"/> (any thread). UNTRUSTED DATA: results are plain text, never logged.
/// </summary>
internal sealed class FollowUpController
{
    private readonly ActionEngine _engine;
    private readonly HistoryStore _history;
    private readonly SettingsStore _settings;
    private readonly DispatcherQueue _dispatcher;
    private readonly Func<uint, bool> _isUserKeyDown;
    private readonly Action<string> _log;

    /// <summary>The open windows, oldest first.</summary>
    private readonly List<Entry> _entries = [];

    /// <summary>The open windows' handles, replaced on each open and close, for <see cref="IsOwnWindow"/> on any thread.</summary>
    private nint[] _hwnds = [];

    /// <summary>
    /// A Put back is running. App-wide on purpose (macOS): the paste changes the source app's selection, which must not
    /// ask any window to close.
    /// </summary>
    private bool _isPuttingBack;

    public FollowUpController(
        ActionEngine engine, HistoryStore history, SettingsStore settings, DispatcherQueue dispatcher,
        Func<uint, bool> isUserKeyDown, Action<string> log)
    {
        _engine = engine;
        _history = history;
        _settings = settings;
        _dispatcher = dispatcher;
        _isUserKeyDown = isUserKeyDown;
        _log = log;
    }

    /// <summary>One open window and the source app of its toolbar run (null: no Put back).</summary>
    private sealed record Entry(FollowUpWindow Window, ForegroundApp? Source);

    /// <summary>
    /// Opens a Follow-up window for <paramref name="seed"/>, placed at <paramref name="near"/>'s top-left (the toolbar's
    /// frame, physical pixels; null: centered on the pointer's monitor), or cascaded from the last open window
    /// (<see cref="FollowUpPlacement.CascadeOffset"/> DIPs right and down at its monitor's scale, still with the toolbar's
    /// width for a compact window), inside the work area. It takes the foreground for typing, except a pinned window
    /// opened with its input hidden (the toolbar's Pin): there is nothing to type into, so the source app keeps the
    /// keyboard, and the window opens compact (about the toolbar's width, as tall as its content). <paramref name="source"/> is the app the
    /// toolbar captured for that run: Put back shows only when it is another app's window with a known process and
    /// executable.
    /// </summary>
    public FollowUpWindow Open(FollowUpSeed seed, ForegroundApp? source, bool pinned, bool inputRevealed, DrawingRectangle? near)
    {
        if (_entries.Count > 0)
        {
            var last = _entries[^1].Window.Position;
            var origin = FollowUpPlacement.CascadeOrigin(last, MonitorInfo.Scale(last));
            // Only the top-left moves: the toolbar's width still sizes a compact window.
            near = new DrawingRectangle(origin, near is { IsEmpty: false } toolbar ? toolbar.Size : new System.Drawing.Size(1, 1));
        }
        var session = new FollowUpSession(seed, _engine, _history, () => _settings.Current)
        {
            Log = _log,
            // Before the view model reads the session.
            IsPinned = pinned,
            IsInputRevealed = inputRevealed,
        };
        var window = new FollowUpWindow(new FollowUpViewModel(session, _settings, _dispatcher))
        {
            CanPutBack = HasIdentity(source),
        };
        var entry = new Entry(window, source);
        _entries.Add(entry);
        PublishHwnds();
        window.PutBackRequested += text => PutBack(entry, text);
        window.CopyRequested += Copy;
        window.Closed += (_, _) => OnClosed(entry);
        if (pinned && !inputRevealed) window.ShowWithoutActivation(near);
        else window.ShowAndActivate(near);
        return window;
    }

    /// <summary>
    /// A new text selection was made outside the Follow-up windows: every unpinned window shows its confirmation.
    /// Ignored while a Put back runs (its paste changes the source's selection).
    /// </summary>
    public void SelectionChanged()
    {
        if (_isPuttingBack) return;
        foreach (var entry in _entries.ToArray()) entry.Window.RequestClose(FollowUpCloseTrigger.NewSelection);
    }

    /// <summary>
    /// <paramref name="hwnd"/> is an open Follow-up window or a window it owns (a popup), for the toolbar's own-selection
    /// guard. Any thread.
    /// </summary>
    public bool IsOwnWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        foreach (var window in Volatile.Read(ref _hwnds))
        {
            if (ToolbarWindowStyle.IsToolbarOrOwned(hwnd, window)) return true;
        }
        return false;
    }

    /// <summary>Closes every window now, without confirmation (app exit); their runs stop.</summary>
    public void CloseAll()
    {
        foreach (var entry in _entries.ToArray()) entry.Window.CloseWindow();
    }

    private void OnClosed(Entry entry)
    {
        _entries.Remove(entry);
        PublishHwnds();
    }

    private void PublishHwnds() => Volatile.Write(ref _hwnds, [.. _entries.Select(e => e.Window.Hwnd)]);

    // Put back and Copy.

    /// <summary>
    /// Pastes <paramref name="text"/> into the entry's source. Called from the click on the UI thread, and PasteBack is
    /// started before any await: Windows lets PopGuy give the source the foreground only while it has it.
    /// </summary>
    private async void PutBack(Entry entry, string text)
    {
        if (_isPuttingBack || text.Length == 0 || !_entries.Contains(entry)) return;
        if (entry.Source is not { } source || !IsSameApp(source))
        {
            _log("follow-up put back: source gone or changed, nothing done");
            return;
        }
        var window = entry.Window;
        _isPuttingBack = true;
        window.IsPuttingBack = true;
        PasteBackResult result;
        try
        {
            result = await PasteBack.PasteAsync(text, source, _isUserKeyDown);
        }
        catch (Exception e)
        {
            _log($"follow-up put back: failed, {DiagnosticsFormat.ErrorSummary(e)}");
            result = new PasteBackResult(PasteBackStatus.Refused, "failed");
        }
        finally
        {
            // Resumes on the UI thread (the dispatcher's synchronization context).
            _isPuttingBack = false;
            window.IsPuttingBack = false;
        }
        _log($"follow-up put back: {result.Status} ({result.Reason}), {text.Length} chars, restore {result.ClipboardRestore?.ToString() ?? "none"}");
        if (!_entries.Contains(entry)) return; // closed meanwhile
        switch (result)
        {
            case { Status: PasteBackStatus.Pasted }:
                window.RequestClose(FollowUpCloseTrigger.PutBack);
                break;
            case { Status: PasteBackStatus.Refused, Reason: "sourceNotForeground" or "foregroundChanged" }:
                // Windows refused the foreground: the text goes on the clipboard instead, as on the toolbar.
                CopyInBackground(text, "follow-up put back, copied instead");
                window.ShowNotice($"Copied instead — {ToolbarController.RefusalReason(result.Reason)}");
                break;
        }
    }

    /// <summary>A deliberate copy by the user: the clipboard is not restored and the text may go to clipboard history.</summary>
    private void Copy(string text)
    {
        if (text.Length > 0) CopyInBackground(text, "follow-up copy");
    }

    private void CopyInBackground(string text, string what) => _ = Task.Run(() =>
    {
        try
        {
            var written = ClipboardGuard.WriteText(text, excludeFromHistory: false);
            _log($"{what}: {text.Length} chars, written {written}");
        }
        catch (Exception e)
        {
            _log($"{what}: failed, {e.GetType().Name}");
        }
    });

    /// <summary>
    /// The source can be pasted into: another app's window with a known process and executable, to check its identity
    /// against at Put back.
    /// </summary>
    private static bool HasIdentity(ForegroundApp? source) =>
        source is { Hwnd: not 0, ProcessId: not 0, Exe: not null, IsOwnProcess: false };

    /// <summary>
    /// The source window still exists and still belongs to the captured process and executable (a window handle or a
    /// process id may have been reused). A source without that identity never passes.
    /// </summary>
    private static bool IsSameApp(ForegroundApp source)
    {
        if (!HasIdentity(source) || !ToolbarWindowStyle.IsAlive(source.Hwnd)) return false;
        var now = ForegroundApp.Of(source.Hwnd);
        return now.ProcessId == source.ProcessId
            && string.Equals(now.Exe, source.Exe, StringComparison.OrdinalIgnoreCase);
    }
}
