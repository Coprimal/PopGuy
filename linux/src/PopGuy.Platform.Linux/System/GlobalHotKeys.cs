using PopGuy.Core.Settings;
using PopGuy.Linux.Core.Input;
using PopGuy.Platform.Interop;
using Tmds.DBus.Protocol;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>
/// Global shortcuts on GNOME Wayland, through the xdg-desktop-portal GlobalShortcuts portal (ported from EchoDiar): they work
/// while other apps are in front. A press (the portal's <c>Activated</c>) raises <see cref="Pressed"/> with the id the
/// caller gave to <see cref="Register"/>.
/// <para>
/// Portal flow, on the thread pool: after the app registration (<see cref="Portal.RegisterAppAsync"/>), <c>CreateSession</c>
/// and then <c>BindShortcuts</c> with every registered shortcut, each through the portal's Request object. The first bind of
/// a shortcut shows GNOME's "Add Keyboard Shortcuts" dialog; later ones (and later launches) are silent, as GNOME keeps the
/// grant per app id. A session binds only once, so a change closes the session and binds the whole set in a new one; changes
/// within 100 ms (<see cref="HotkeyService"/> registers its set in a row) make one session, and a set equal to the bound one
/// binds nothing. The portal shortcut id is the trigger (<c>CTRL-ALT-r</c>, only letters, digits and <c>-</c> and <c>_</c>,
/// as GNOME stores it in dconf), never the caller's id: GNOME keeps the trigger it stored for a known id and asks again about
/// a new one, and <see cref="HotkeyService"/> hands out new ids on every apply.
/// </para>
/// <para>
/// <see cref="Register"/> returns at once, before the portal answers (the dialog waits for the user). It returns an error
/// only for what is already known: a key with no layout-independent keysym, too many keys, a key another id has, no usable
/// portal (<see cref="ErrorNotSupported"/>, or <see cref="ErrorAccessDenied"/> when the portal refuses the app for lack of
/// an app id), or this key refused before (the dialog cancelled). A refusal that comes later is logged and the key has no
/// shortcut. Nothing here throws except <see cref="ObjectDisposedException"/>.
/// </para>
/// <para>
/// Security: a press carries the shortcut's id and nothing else (no key stream). Key repeats are no presses
/// (<see cref="ShortcutPressFilter"/>, with its 2.25 s fallback when the portal sends no <c>Deactivated</c>). At most
/// <see cref="MaxShortcuts"/> shortcuts.
/// </para>
/// <para>Threading: any thread; <see cref="Pressed"/> is raised on the thread pool and a handler that throws is logged.</para>
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class GlobalHotKeys : IDisposable
{
    /// <summary>ERROR_HOTKEY_ALREADY_REGISTERED: another id here has the shortcut (GNOME does not report a clash with other apps).</summary>
    public const int ErrorAlreadyRegistered = 1409;

    /// <summary>ERROR_ACCESS_DENIED: the user cancelled the shortcuts dialog, or the portal refused an app with no app id.</summary>
    public const int ErrorAccessDenied = 5;

    /// <summary>ERROR_NOT_SUPPORTED: the key has no layout-independent keysym, there are too many keys, or there is no GlobalShortcuts portal.</summary>
    public const int ErrorNotSupported = 50;

    /// <summary>The most shortcuts bound at once.</summary>
    public const int MaxShortcuts = 32;

    private static readonly TimeSpan BindDelay = TimeSpan.FromMilliseconds(100);

    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _disposing = new();
    private readonly Lock _lock = new();

    // Under _lock.
    private readonly Dictionary<int, Key> _wanted = [];
    /// <summary>Keys the portal refused (by key: the caller's ids change on every apply), with the error <see cref="Register"/> reports for them again.</summary>
    private readonly Dictionary<Key, int> _refused = [];
    /// <summary>The portal shortcut ids GNOME bound in this process: binding them again asks nothing.</summary>
    private readonly HashSet<string> _granted = new(StringComparer.Ordinal);
    /// <summary>The portal shortcut ids of the bound session.</summary>
    private HashSet<string> _boundIds = [];
    private int _generation;
    private int _boundGeneration;
    private int _unavailable;
    private string? _session;
    private bool _bindPosted;
    private bool _binding;
    private IDisposable? _watch;
    private readonly ShortcutPressFilter _presses = new();
    private bool _disposed;

    private readonly record struct Key(ShortcutModifiers Modifiers, uint VirtualKey);

    public GlobalHotKeys(Action<string>? log = null) => _log = log;

    /// <summary>A registered shortcut was pressed: its id. Thread pool.</summary>
    public event Action<int>? Pressed;

    /// <summary>Replaces the shortcut <paramref name="id"/>. 0 (bound in the background), or a Win32-style error; the id then has no shortcut.</summary>
    public int Register(int id, ShortcutModifiers modifiers, uint virtualKey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = new Key(modifiers, virtualKey);
        lock (_lock)
        {
            var error = _unavailable != 0 ? _unavailable
                : KeySymMap.ToTrigger(modifiers, virtualKey) is null ? ErrorNotSupported
                : !_wanted.ContainsKey(id) && _wanted.Count >= MaxShortcuts ? ErrorNotSupported
                : _wanted.Any(w => w.Key != id && w.Value == key) ? ErrorAlreadyRegistered
                : _refused.TryGetValue(key, out var refused) ? refused
                : 0;
            if (error == 0)
            {
                if (!_wanted.TryGetValue(id, out var current) || current != key)
                {
                    _wanted[id] = key;
                    Changed();
                }
                return 0;
            }
            if (_wanted.Remove(id)) Changed();
            return error;
        }
    }

    /// <summary>Removes the shortcut <paramref name="id"/>, if any.</summary>
    public void Unregister(int id)
    {
        lock (_lock)
        {
            if (!_disposed && _wanted.Remove(id)) Changed();
        }
    }

    /// <summary>Closes the portal session (no press follows) and cancels a bind in progress.</summary>
    public void Dispose()
    {
        string? session;
        IDisposable? watch;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _wanted.Clear();
            session = _session;
            _session = null;
            watch = _watch;
            _watch = null;
        }
        _disposing.Cancel();
        watch?.Dispose();
        if (session is not null) _ = Portal.CloseSessionAsync(session);
    }

    /// <summary>Under <see cref="_lock"/>: the wanted set changed. The bind starts after <see cref="BindDelay"/>, so a run of changes makes one session.</summary>
    private void Changed()
    {
        _generation++;
        if (_bindPosted) return;
        _bindPosted = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(BindDelay, _disposing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            StartBinding();
        });
    }

    private void StartBinding()
    {
        lock (_lock)
        {
            _bindPosted = false;
            if (_binding || _disposed) return;
            _binding = true;
        }
        _ = Task.Run(BindLoopAsync);
    }

    /// <summary>Binds until the bound set is the latest wanted one; one loop at a time. Never throws.</summary>
    private async Task BindLoopAsync()
    {
        try
        {
            await WaitForRegistrationAsync().ConfigureAwait(false);
            while (true)
            {
                int generation;
                KeyValuePair<int, Key>[] wanted;
                lock (_lock)
                {
                    if (_disposed || _generation == _boundGeneration)
                    {
                        _binding = false;
                        return;
                    }
                    generation = _generation;
                    wanted = [.. _wanted];
                    // The same set again (an apply that registered the same keys): the session stands.
                    if (_session is not null && wanted.Length > 0
                        && SetOf(wanted).SetEquals(_boundIds))
                    {
                        _boundGeneration = generation;
                        continue;
                    }
                }
                await BindAsync(generation, wanted).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            if (e is not OperationCanceledException) Log($"bind failed: {e.GetBaseException().Message}");
            lock (_lock) _binding = false;
        }
    }

    private async Task WaitForRegistrationAsync()
    {
        try
        {
            await Portal.EnsureRegisteredAsync(_disposing.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"portal registration failed: {e.GetBaseException().Message}; binding anyway");
        }
    }

    private async Task BindAsync(int generation, KeyValuePair<int, Key>[] wanted)
    {
        string? previous;
        lock (_lock)
        {
            previous = _session;
            _session = null;
            _boundIds = [];
        }
        if (previous is not null) await Portal.CloseSessionAsync(previous).ConfigureAwait(false);
        if (wanted.Length == 0)
        {
            lock (_lock) _boundGeneration = generation;
            return;
        }

        string session;
        DBusConnection connection;
        try
        {
            connection = await DBus.SessionAsync().ConfigureAwait(false)
                ?? throw new InvalidOperationException("no session bus");
            await WatchSignalsAsync(connection).ConfigureAwait(false);
            _ = Task.Run(ReadKeyRepeat);
            try
            {
                session = await Portal.CreateSessionAsync(connection, _disposing.Token).ConfigureAwait(false);
            }
            catch (Exception first) when (Portal.IsNotAllowed(first))
            {
                // The registration may have come before the .desktop file: register again (a failed call is not kept) and
                // try once more.
                if (!await Portal.RegisterAppAsync().ConfigureAwait(false)) throw;
                session = await Portal.CreateSessionAsync(connection, _disposing.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var error = Portal.IsNotAllowed(e) ? ErrorAccessDenied : ErrorNotSupported;
            Log($"no global shortcuts (error {error}): {e.GetBaseException().Message}");
            lock (_lock)
            {
                _unavailable = error;
                _wanted.Clear();
                _boundGeneration = _generation;
            }
            return;
        }

        var adopted = false;
        try
        {
            var shortcuts = wanted
                .Select(w => (Id: ShortcutId(w.Value), Description: Describe(w.Value), Trigger: TriggerOf(w.Value)))
                .ToArray();
            // ERROR_ACCESS_DENIED when the portal answers "not approved" (GNOME's Cancel answers 2), ERROR_NOT_SUPPORTED when
            // the call fails (an error reply, the call's time limit, a closed connection).
            int refusal;
            Dictionary<string, string>? bound;
            try
            {
                var (code, results) = await Portal.BindShortcutsAsync(connection, session, shortcuts, _disposing.Token)
                    .ConfigureAwait(false);
                bound = Portal.BoundTriggers(results);
                refusal = code == 0 ? 0 : ErrorAccessDenied;
                Log($"BindShortcuts response {code}, {bound?.Count.ToString() ?? "no readable list of"} shortcuts");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log($"BindShortcuts failed: {e.GetBaseException().Message}");
                bound = null;
                refusal = ErrorNotSupported;
            }
            lock (_lock)
            {
                // Changed meanwhile: the loop binds the new set (asking again for what is new).
                if (_disposed || generation != _generation) return;
                // A Cancel refuses only what the dialog asked about: shortcuts bound before stay wanted and are bound
                // again (silently) in a new session. With nothing new, everything is refused (no dialog was shown).
                HashSet<string>? refused = null;
                if (refusal == ErrorAccessDenied)
                {
                    var asked = shortcuts.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                    var fresh = asked.Where(id => !_granted.Contains(id)).ToHashSet(StringComparer.Ordinal);
                    refused = fresh.Count > 0 ? fresh : asked;
                }
                var rebind = false;
                var boundIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (id, key) in wanted)
                {
                    var shortcutId = ShortcutId(key);
                    if (refusal == 0 && (bound is null || bound.ContainsKey(shortcutId)))
                    {
                        _granted.Add(shortcutId);
                        boundIds.Add(shortcutId);
                        continue;
                    }
                    if (refused is not null && !refused.Contains(shortcutId))
                    {
                        rebind = true;
                        continue;
                    }
                    if (_refused.Count >= MaxShortcuts * 2) _refused.Clear();
                    _refused[key] = refusal == 0 ? ErrorAccessDenied : refusal;
                    _wanted.Remove(id);
                }
                _boundGeneration = generation;
                if (rebind) _generation++; // the loop binds what is left
                if (refusal == 0 && _wanted.Count > 0)
                {
                    _session = session;
                    _boundIds = boundIds;
                    adopted = true;
                }
            }
        }
        finally
        {
            if (!adopted) await Portal.CloseSessionAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary>Watches <c>Activated</c> and <c>Deactivated</c> once for this object's lifetime.</summary>
    private async Task WatchSignalsAsync(DBusConnection connection)
    {
        lock (_lock)
        {
            if (_watch is not null) return;
        }
        var activated = await Portal.WatchShortcutSignalAsync(connection, "Activated", OnActivated).ConfigureAwait(false);
        IDisposable deactivated;
        try
        {
            deactivated = await Portal.WatchShortcutSignalAsync(connection, "Deactivated", OnDeactivated).ConfigureAwait(false);
        }
        catch
        {
            activated.Dispose(); // the next bind watches both again
            throw;
        }
        var both = new Watches(activated, deactivated);
        lock (_lock)
        {
            if (_watch is null && !_disposed)
            {
                _watch = both;
                return;
            }
        }
        both.Dispose();
    }

    private sealed class Watches(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            first.Dispose();
            second.Dispose();
        }
    }

    /// <summary>
    /// A press, on the D-Bus callback: dropped unless it comes from the bound session, names a key still registered, and is
    /// no key repeat (<see cref="ShortcutPressFilter"/>). Raised on the thread pool.
    /// </summary>
    private void OnActivated(string session, string shortcut)
    {
        var id = -1;
        lock (_lock)
        {
            if (_disposed || session != _session || ParseShortcutId(shortcut) is not { } pressed) return;
            foreach (var (wantedId, key) in _wanted)
            {
                if (key == pressed) id = wantedId;
            }
            if (id < 0 || !_presses.Activated(shortcut, Environment.TickCount64)) return;
        }
        // The user may have changed the keyboard settings since the last press.
        _ = Task.Run(ReadKeyRepeat);
        _ = Task.Run(() =>
        {
            try
            {
                Pressed?.Invoke(id);
            }
            catch (Exception e)
            {
                Log($"a shortcut handler failed: {e.GetType().Name}");
            }
        });
    }

    private void OnDeactivated(string session, string shortcut)
    {
        lock (_lock)
        {
            if (!_disposed && session == _session) _presses.Deactivated(shortcut, Environment.TickCount64);
        }
    }

    /// <summary>The user's key repeat settings, for <see cref="ShortcutPressFilter.HeldWait"/>. Off the callback (runs gsettings, 5 s at most).</summary>
    private void ReadKeyRepeat()
    {
        const string schema = "org.gnome.desktop.peripherals.keyboard";
        var wait = KeyRepeat.ReleaseWait(ShellHelper.GSettings("get", schema, "repeat"),
            ShellHelper.GSettings("get", schema, "delay"), ShellHelper.GSettings("get", schema, "repeat-interval"));
        lock (_lock) _presses.HeldWait = wait;
    }

    private static HashSet<string> SetOf(KeyValuePair<int, Key>[] wanted) =>
        wanted.Select(w => ShortcutId(w.Value)).ToHashSet(StringComparer.Ordinal);

    private static string TriggerOf(Key key) => KeySymMap.ToTrigger(key.Modifiers, key.VirtualKey)!;

    /// <summary>The trigger with <c>-</c> for <c>+</c> (no mapped keysym name has a <c>-</c>): <c>CTRL-ALT-r</c>.</summary>
    private static string ShortcutId(Key key) => TriggerOf(key).Replace('+', '-');

    private static string Describe(Key key) => "PopGuy shortcut " + new Shortcut(key.VirtualKey, key.Modifiers);

    private static Key? ParseShortcutId(string shortcut) =>
        KeySymMap.TryParseTrigger(shortcut.Replace('-', '+'), out var modifiers, out var vk) ? new Key(modifiers, vk) : null;

    private void Log(string message)
    {
        try
        {
            _log?.Invoke($"global shortcuts: {message}");
        }
        catch (Exception)
        {
            // A log must not break the caller (a D-Bus callback).
        }
    }
}
