using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PopGuy.Linux.Core.Diagnostics;
using PopGuy.Linux.Core.Shell;
using PopGuy.Platform.Interop;
using Tmds.DBus.Protocol;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>Whether the GNOME Shell helper extension can be used (GNOME Wayland only).</summary>
public enum ShellHelperState
{
    /// <summary>The first check has not finished yet.</summary>
    Checking,

    /// <summary>No GNOME Shell on the session bus, or a GNOME Shell older than 50 (or one the extension does not list).
    /// Nothing is installed.</summary>
    UnsupportedShell,

    /// <summary>The extension is neither in the user's nor in the system's extension folder.</summary>
    NotInstalled,

    /// <summary>Installed, but GNOME's user extensions are turned off (<c>disable-user-extensions</c>, stock Ubuntu):
    /// the shell then ignores <c>enabled-extensions</c> altogether. Turning them on needs the user's consent.</summary>
    UserExtensionsOff,

    /// <summary>Installed, not in <c>enabled-extensions</c> (or in <c>disabled-extensions</c>).</summary>
    Disabled,

    /// <summary>Installed and enabled, but not loaded: GNOME Shell on Wayland loads new extensions only at log in. Also
    /// while the screen is locked, and when the loaded extension speaks another protocol version.</summary>
    NeedsRelogin,

    /// <summary>Loaded: requests and signals work once <see cref="ShellHelper.StartAsync"/> connected.</summary>
    Enabled,
}

/// <summary>
/// The app's client of the GNOME Shell helper extension (linux/gnome-extension/popguy-helper@coprimal.dev; wire
/// protocol in <see cref="ShellHelperContract"/>): button edges, the focused window, the PRIMARY text and the copy and
/// paste keys, which a Wayland client cannot get itself.
/// <para>
/// One process-wide client. Before it trusts the socket, the server's <c>SO_PEERCRED</c> pid must be the pid owning
/// <c>org.gnome.Shell</c> (<see cref="ShellHelperContract.IsTrustedServer"/>); the extension in turn accepts only the
/// process owning <c>dinh.thi.PopGuy</c> whose executable is <c>PopGuy</c>. The first line must be a hello of this
/// protocol version. Lines are framed with <see cref="ShellLineFramer"/> (64 KiB cap) and decoded by
/// <see cref="ShellHelperContract"/>; no JSON is written by hand here. Every request has a 2 s timeout and fails (null /
/// false) when it is exceeded or the connection drops; pending requests are failed at a disconnect.
/// </para>
/// <para>
/// A dropped connection (a lock screen, a replaced client, an extension restart) is reopened while the client is
/// wanted (<see cref="StartAsync"/>), after 1, 2, 5, 10, then every 30 s, or at once when the shell reports the
/// extension's state changed. An access denial or a protocol mismatch waits 60 s.
/// </para>
/// <para>
/// Threading: everything runs on the thread pool; <see cref="StateChanged"/> and <see cref="Signal"/> are raised on a
/// background thread. Nothing here throws into callers. Nothing a reply carries (the PRIMARY text, window classes) is
/// ever logged, only statuses and lengths.
/// </para>
/// </summary>
public static class ShellHelper
{
    /// <summary>The extension's uuid (its folder name and its entry in <c>org.gnome.shell enabled-extensions</c>).</summary>
    public const string Uuid = "popguy-helper@coprimal.dev";

    /// <summary>The first GNOME Shell major version the extension supports.</summary>
    public const int MinimumShellMajor = 50;

    private const string Shell = "org.gnome.Shell";
    private const string ShellPath = "/org/gnome/Shell";
    private const string ExtensionsInterface = "org.gnome.Shell.Extensions";
    private const string BusService = "org.freedesktop.DBus";
    private const string BusPath = "/org/freedesktop/DBus";
    private const string ShellSchema = "org.gnome.shell";
    private const string BundleFolder = "gnome-extension";

    // GNOME Shell's ExtensionState (misc/extensionUtils.js): ACTIVE (ENABLED before GNOME 46) and OUT_OF_DATE.
    private const double ExtensionActive = 1;
    private const double ExtensionOutOfDate = 4;

    // Where GNOME Shell looks for system extensions; not the app's XDG_DATA_DIRS, which an AppImage changes.
    private static readonly string[] SystemDataDirs = ["/usr/local/share", "/usr/share"];

    private static readonly TimeSpan BusWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HelloWait = TimeSpan.FromSeconds(5); // the extension checks the peer with 2 bus calls
    private static readonly TimeSpan RequestWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProcessWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InstallWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RefusedWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private static readonly Lock s_lock = new();
    private static ShellHelperState s_state = ShellHelperState.Checking;
    private static bool s_started;
    private static bool s_wanted;
    private static bool s_versionMismatch;
    private static Task<ShellHelperState>? s_probe;
    private static Connection? s_connection;
    private static Task<Connection?>? s_connecting;
    private static int s_failures;
    private static long s_retryAt; // Environment.TickCount64
    private static bool s_reconnectPending;

#if DEBUG
    /// <summary>DEBUG harness (<c>--fake-shell-version</c>): this version is used instead of reading <c>org.gnome.Shell</c>.</summary>
    internal static string? FakeShellVersion { get; set; }
#endif

    /// <summary>The last known state; the first read starts the check (<see cref="ShellHelperState.Checking"/> until it
    /// ends, then <see cref="StateChanged"/>).</summary>
    public static ShellHelperState State
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return ShellHelperState.UnsupportedShell;
            EnsureStarted();
            lock (s_lock) return s_state;
        }
    }

    /// <summary>The state changed. Background thread.</summary>
    public static event Action<ShellHelperState>? StateChanged;

    /// <summary>A signal from the helper, as one of <see cref="ShellButtonPressed"/>, <see cref="ShellButtonReleased"/>,
    /// <see cref="ShellPrimaryOwnerChanged"/>, <see cref="ShellClipboardOwnerChanged"/> or <see cref="ShellFocusChanged"/>.
    /// Background thread.</summary>
    public static event Action<ShellHelperMessage>? Signal;

    /// <summary>The pointer; null when the helper is unavailable or does not answer within 2 s.</summary>
    public static async Task<ShellPointer?> GetPointerAsync() =>
        await RequestAsync(id => ShellHelperContract.Request(id, ShellHelperMethod.GetPointer)).ConfigureAwait(false)
            is ShellPointerReply reply ? reply.Pointer : null;

    /// <summary>The focused window (<see cref="ShellFocusedWindowReply.Window"/> null when none); the reply itself is null
    /// when the helper is unavailable or does not answer within 2 s.</summary>
    public static async Task<ShellFocusedWindowReply?> GetFocusedWindowAsync() =>
        await RequestAsync(id => ShellHelperContract.Request(id, ShellHelperMethod.GetFocusedWindow)).ConfigureAwait(false)
            as ShellFocusedWindowReply;

    /// <summary>The PRIMARY selection text (or <see cref="ShellReadPrimaryReply.TooLarge"/>); null when unavailable.</summary>
    public static async Task<ShellReadPrimaryReply?> ReadPrimaryAsync() =>
        await RequestAsync(id => ShellHelperContract.Request(id, ShellHelperMethod.ReadPrimary)).ConfigureAwait(false)
            as ShellReadPrimaryReply;

    /// <summary>Sends one of the three allowed chords to the focused window; true when the helper confirmed it.</summary>
    public static async Task<bool> SendKeysAsync(ShellKey key) =>
        await RequestAsync(id => ShellHelperContract.Request(id, key)).ConfigureAwait(false) is ShellSendKeysReply;

    /// <summary>
    /// Wants the client connected: connects now (once the state is <see cref="ShellHelperState.Enabled"/>) and reconnects
    /// after every drop until <see cref="Stop"/>. True when connected and verified. Never throws.
    /// </summary>
    public static async Task<bool> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            lock (s_lock) s_wanted = true;
            EnsureStarted();
            return await ConnectAsync().ConfigureAwait(false) is not null;
        }
        catch (Exception e)
        {
            Log($"start failed ({e.GetType().Name})");
            return false;
        }
    }

    /// <summary>Closes the connection and stops reconnecting (the extension then does nothing).</summary>
    public static void Stop()
    {
        Connection? open;
        lock (s_lock)
        {
            s_wanted = false;
            open = s_connection;
            s_connection = null;
        }
        open?.Close("stopped", deliberate: true);
    }

    /// <summary>Checks the state again (after the one running, if any) and returns it. Never throws.</summary>
    public static Task<ShellHelperState> RefreshAsync()
    {
        if (!OperatingSystem.IsLinux()) return Task.FromResult(ShellHelperState.UnsupportedShell);
        lock (s_lock)
        {
            var previous = s_probe;
            s_probe = previous is { IsCompleted: false } ? ProbeAfterAsync(previous) : Task.Run(ProbeAndApplyAsync);
            return s_probe;
        }
    }

    /// <summary>
    /// Installs the extension for this user: copies the one bundled next to the app (<c>gnome-extension/&lt;uuid&gt;</c> in
    /// the publish folder) to <c>~/.local/share/gnome-shell/extensions/&lt;uuid&gt;</c> (a system copy from the .deb is
    /// used as it is when nothing is bundled), then adds the uuid to <c>org.gnome.shell enabled-extensions</c> and removes
    /// it from <c>disabled-extensions</c> with <c>gsettings</c> (argument lists, never a shell). The other entries are
    /// kept; a list that does not parse is left alone and the install fails. A symlinked target, or a link anywhere in
    /// the source or the copied tree, is refused. GNOME Shell older than 50 installs nothing.
    /// <paramref name="turnOnUserExtensions"/> also sets <c>disable-user-extensions</c> to false, which turns on the
    /// user's other extensions too: pass it only with the user's explicit consent. Returns whether it worked;
    /// <paramref name="report"/> gets one line per step. Never throws.
    /// </summary>
    public static async Task<bool> InstallAsync(bool turnOnUserExtensions = false, Action<string>? report = null)
    {
        void Say(string message)
        {
            Log(message);
            report?.Invoke(message);
        }

        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            if (await RefreshAsync().WaitAsync(InstallWait).ConfigureAwait(false) == ShellHelperState.UnsupportedShell)
            {
                Say("not installed: no GNOME Shell session, or a GNOME Shell version the extension does not support");
                return false;
            }
            if (BundledFolder() is { } bundled)
            {
                var target = UserFolder();
                CopyBundle(bundled, target);
                Say("copied the extension to the user's extension folder");
            }
            else if (InstalledFolder() is null)
            {
                Say("not installed: the extension is neither bundled nor installed");
                return false;
            }
            if (!EditList("enabled-extensions", add: true) || !EditList("disabled-extensions", add: false))
            {
                Say("not enabled: could not update org.gnome.shell enabled-extensions with gsettings");
                return false;
            }
            Say("added the extension to org.gnome.shell enabled-extensions");
            if (ReadUserExtensionsOff())
            {
                if (!turnOnUserExtensions)
                    Say("user extensions are turned off (org.gnome.shell disable-user-extensions)");
                else if (GSettings("set", ShellSchema, "disable-user-extensions", "false") is null)
                {
                    Say("not enabled: could not turn on user extensions with gsettings");
                    return false;
                }
                else
                    Say("turned on user extensions (org.gnome.shell disable-user-extensions)");
            }
            var state = await RefreshAsync().WaitAsync(InstallWait).ConfigureAwait(false);
            Say($"installed: {state}");
            return true;
        }
        catch (Exception e)
        {
            Say($"not installed: {e.GetType().Name}");
            return false;
        }
    }

#if DEBUG
    /// <summary>
    /// DEBUG harness (<c>--helper-selftest</c>): writes <paramref name="line"/> (newline added) straight to the verified
    /// socket, bypassing the encoder, and returns the helper's error code for request <paramref name="id"/>; null when
    /// there is no connection, the reply is not an error or it times out.
    /// </summary>
    internal static async Task<ShellHelperError?> SendRawForErrorAsync(long id, string line)
    {
        Connection? connection;
        lock (s_lock) connection = s_connection is { IsOpen: true } open ? open : null;
        if (connection is null) return null;
        return await connection.RequestAsync(id, line + "\n").ConfigureAwait(false) is ShellErrorReply error ? error.Error : null;
    }
#endif

    // ---- State ----

    private static void EnsureStarted()
    {
        lock (s_lock)
        {
            if (s_started) return;
            s_started = true;
        }
        _ = RefreshAsync();
        _ = Task.Run(WatchExtensionStateAsync);
    }

    private static async Task<ShellHelperState> ProbeAfterAsync(Task previous)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // ProbeAndApplyAsync never throws; nothing to do.
        }
        return await ProbeAndApplyAsync().ConfigureAwait(false);
    }

    private static async Task<ShellHelperState> ProbeAndApplyAsync()
    {
        ShellHelperState state;
        try
        {
            state = await ProbeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"no GNOME Shell session ({e.GetType().Name})");
            state = ShellHelperState.UnsupportedShell;
        }
        SetState(state);
        return state;
    }

    private static async Task<ShellHelperState> ProbeAsync()
    {
        if (SocketPath() is null) return ShellHelperState.UnsupportedShell;
        var version = await ShellVersionAsync().ConfigureAwait(false);
        if (!MajorOf(version, out var major) || major < MinimumShellMajor) return ShellHelperState.UnsupportedShell;
        var installed = InstalledFolder();
        if ((installed ?? BundledFolder()) is not { } folder) return ShellHelperState.NotInstalled;
        if (!Supports(folder, version!)) return ShellHelperState.UnsupportedShell;
        if (installed is null) return ShellHelperState.NotInstalled;
        var loaded = await ExtensionStateAsync().ConfigureAwait(false);
        if (loaded == ExtensionOutOfDate) return ShellHelperState.UnsupportedShell;
        bool mismatch;
        lock (s_lock) mismatch = s_versionMismatch;
        if (loaded == ExtensionActive) return mismatch ? ShellHelperState.NeedsRelogin : ShellHelperState.Enabled;
        if (ReadUserExtensionsOff()) return ShellHelperState.UserExtensionsOff;
        return IsEnabled() ? ShellHelperState.NeedsRelogin : ShellHelperState.Disabled;
    }

    private static void SetState(ShellHelperState state)
    {
        lock (s_lock)
        {
            if (s_state == state) return;
            s_state = state;
        }
        Log($"state {state}");
        Probe(new() { ["event"] = "state", ["state"] = state.ToString() });
        Raise(StateChanged, state);
        if (state == ShellHelperState.Enabled) ScheduleReconnect();
    }

    /// <summary>Re-checks the state whenever the shell reports a change of this extension (enabled, disabled, the lock
    /// screen, an error).</summary>
    private static async Task WatchExtensionStateAsync()
    {
        try
        {
            var bus = await DBus.SessionAsync().WaitAsync(BusWait).ConfigureAwait(false);
            if (bus is null) return;
            await bus.WatchSignalAsync(Shell, ShellPath, ExtensionsInterface, "ExtensionStateChanged",
                (Message m, object? _) => m.GetBodyReader().ReadString(),
                (Notification<string> notification) =>
                {
                    // D-Bus thread: never throws (RefreshAsync only starts a task).
                    if (notification.HasValue && notification.Value == Uuid) _ = RefreshAsync();
                },
                ObserverFlags.None, false, null).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"no extension state events ({e.GetType().Name})");
        }
    }

    private static bool MajorOf(string? version, out int major)
    {
        major = 0;
        return version is not null
            && int.TryParse(version.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out major);
    }

    /// <summary>Whether <paramref name="folder"/>'s metadata.json lists this shell's major version ("50"), or this exact version.</summary>
    private static bool Supports(string folder, string shellVersion)
    {
        try
        {
            using var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "metadata.json")));
            if (!metadata.RootElement.TryGetProperty("shell-version", out var versions) ||
                versions.ValueKind != JsonValueKind.Array) return false;
            var major = shellVersion.Split('.')[0];
            foreach (var entry in versions.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { } listed) continue;
                if (listed == major || listed == shellVersion || shellVersion.StartsWith(listed + ".", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log($"could not read the extension's metadata.json ({e.GetType().Name})");
            return false;
        }
    }

    /// <summary>In <c>enabled-extensions</c> and not in <c>disabled-extensions</c>. False when gsettings cannot tell.</summary>
    private static bool IsEnabled()
    {
        if (GSettings("get", ShellSchema, "enabled-extensions") is not { } enabledText ||
            GSettingsText.ParseStringArray(enabledText) is not { } enabled || !enabled.Contains(Uuid)) return false;
        return !(GSettings("get", ShellSchema, "disabled-extensions") is { } disabledText &&
            GSettingsText.ParseStringArray(disabledText) is { } disabled && disabled.Contains(Uuid));
    }

    /// <summary>The shell then ignores all of <c>enabled-extensions</c>, also a system copy (the .deb's). False when
    /// gsettings cannot tell.</summary>
    private static bool ReadUserExtensionsOff() =>
        GSettings("get", ShellSchema, "disable-user-extensions")?.Trim() == "true";

    // ---- Requests and signals ----

    private static async Task<ShellHelperMessage?> RequestAsync(Func<long, string> encode)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            Connection? connection;
            lock (s_lock) connection = s_connection is { IsOpen: true } open ? open : null;
            if (connection is null) return null; // requests never open the socket: StartAsync keeps it open
            return await connection.RequestAsync(encode).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"request failed ({e.GetType().Name})");
            return null;
        }
    }

    private static void Raise<T>(Action<T>? handlers, T value)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<T>>())
        {
            try
            {
                handler(value);
            }
            catch (Exception e)
            {
                Log($"a {typeof(T).Name} handler failed ({e.GetType().Name})");
            }
        }
    }

    private static void OnMessage(ShellHelperMessage message)
    {
        switch (message)
        {
            case ShellButtonPressed or ShellButtonReleased or ShellPrimaryOwnerChanged or ShellClipboardOwnerChanged or ShellFocusChanged:
                Raise(Signal, message);
                break;
            case ShellErrorReply error:
                Log($"the helper reported {error.Error}");
                break;
            case ShellParseFailure failure:
                Log($"skipped a line from the helper ({failure.Reason})");
                break;
        }
    }

    // ---- Connection lifetime ----

    /// <summary>The open connection, or a new one; null when the helper is not available, a recent attempt failed (until
    /// its backoff ends), or this attempt failed.</summary>
    private static Task<Connection?> ConnectAsync()
    {
        EnsureStarted();
        lock (s_lock)
        {
            if (s_connection is { IsOpen: true } open) return Task.FromResult<Connection?>(open);
            if (s_connecting is { IsCompleted: false } pending) return pending;
            if (Environment.TickCount64 < s_retryAt) return Task.FromResult<Connection?>(null);
            s_connecting = Task.Run(OpenAsync);
            return s_connecting;
        }
    }

    private static async Task<Connection?> OpenAsync()
    {
        Task<ShellHelperState>? probe;
        lock (s_lock) probe = s_state == ShellHelperState.Checking ? s_probe : null;
        if (probe is not null) await probe.ConfigureAwait(false);
        lock (s_lock)
        {
            if (!s_wanted || s_state != ShellHelperState.Enabled) return null; // SetState(Enabled) reconnects
        }
        try
        {
            var connection = await Connection.OpenAsync(SocketPath()!).ConfigureAwait(false);
            lock (s_lock)
            {
                if (!s_wanted)
                {
                    connection.Close("stopped", deliberate: true);
                    return null;
                }
                s_connection = connection;
                s_failures = 0;
                s_retryAt = 0;
            }
            Log("connected");
            Probe(new() { ["event"] = "connected" });
            connection.Start();
            return connection;
        }
        catch (RefusedException e)
        {
            if (e.VersionMismatch)
            {
                lock (s_lock) s_versionMismatch = true;
                SetState(ShellHelperState.NeedsRelogin);
            }
            Failed(e.Message, RefusedWait);
        }
        catch (Exception e)
        {
            Failed(e is SocketException or IOException or TimeoutException or OperationCanceledException ? e.GetType().Name : e.Message, null);
            _ = RefreshAsync(); // the socket may be gone because the extension was turned off
        }
        return null;
    }

    private static void Failed(string why, TimeSpan? wait)
    {
        TimeSpan delay;
        lock (s_lock)
        {
            delay = wait ?? Backoff[Math.Min(s_failures, Backoff.Length - 1)];
            s_failures++;
            s_retryAt = Environment.TickCount64 + (long)delay.TotalMilliseconds;
        }
        Log($"not connected ({why}); next try in {delay.TotalSeconds:0} s");
        ScheduleReconnect();
    }

    /// <summary>While wanted, connects once the current backoff ends (at once when there is none).</summary>
    private static void ScheduleReconnect()
    {
        long wait;
        lock (s_lock)
        {
            if (!s_wanted || s_reconnectPending || s_connection is { IsOpen: true }) return;
            s_reconnectPending = true;
            wait = Math.Max(0, s_retryAt - Environment.TickCount64);
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(wait)).ConfigureAwait(false);
            bool wanted;
            lock (s_lock)
            {
                s_reconnectPending = false;
                wanted = s_wanted;
            }
            if (wanted) await ConnectAsync().ConfigureAwait(false);
        });
    }

    private static void OnClosed(Connection connection, string why, bool deliberate)
    {
        lock (s_lock)
        {
            if (s_connection == connection) s_connection = null;
            if (!deliberate) s_retryAt = Environment.TickCount64 + (long)Backoff[0].TotalMilliseconds;
        }
        Log($"disconnected ({why})");
        if (deliberate) return;
        ScheduleReconnect();
        _ = RefreshAsync();
    }

    // ---- Bus, files, processes ----

    private static async Task<string?> ShellVersionAsync()
    {
#if DEBUG
        if (FakeShellVersion is { } fake) return fake;
#endif
        var bus = await DBus.SessionAsync().WaitAsync(BusWait).ConfigureAwait(false);
        if (bus is null) return null;
        var result = await DBus.CallAsync(bus,
            (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(Shell, ShellPath, "org.freedesktop.DBus.Properties", "Get", "ss", MessageFlags.None);
                w.WriteString(Shell);
                w.WriteString("ShellVersion");
            },
            (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetString(),
            BusWait, CancellationToken.None).ConfigureAwait(false);
        return result.Ok ? result.Value : null;
    }

    /// <summary>The shell's state number for the extension; null when the shell does not know it (installed after log in
    /// on Wayland) or cannot say.</summary>
    private static async Task<double?> ExtensionStateAsync()
    {
        var bus = await DBus.SessionAsync().WaitAsync(BusWait).ConfigureAwait(false);
        if (bus is null) return null;
        var result = await DBus.CallAsync(bus,
            (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(Shell, ShellPath, ExtensionsInterface, "GetExtensionInfo", "s", MessageFlags.None);
                w.WriteString(Uuid);
            },
            (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue(),
            BusWait, CancellationToken.None).ConfigureAwait(false);
        if (!result.Ok || result.Value is not { } info || !info.TryGetValue("state", out var value)) return null;
        if (value.Type == VariantValueType.Variant) value = value.GetVariantValue();
        return value.Type switch
        {
            VariantValueType.Double => value.GetDouble(),
            VariantValueType.Int32 => value.GetInt32(),
            VariantValueType.UInt32 => value.GetUInt32(),
            _ => null,
        };
    }

    /// <summary>The pid of the process owning <c>org.gnome.Shell</c>; 0 when it cannot be read.</summary>
    private static async Task<long> ShellPidAsync()
    {
        var bus = await DBus.SessionAsync().WaitAsync(BusWait).ConfigureAwait(false);
        if (bus is null) return 0;
        var result = await DBus.CallAsync(bus,
            (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(BusService, BusPath, BusService, "GetConnectionUnixProcessID", "s", MessageFlags.None);
                w.WriteString(Shell);
            },
            (Message m, object? _) => (long)m.GetBodyReader().ReadUInt32(),
            BusWait, CancellationToken.None).ConfigureAwait(false);
        return result.Ok ? result.Value : 0;
    }

    /// <summary>The socket's server pid (<c>SO_PEERCRED</c>: SOL_SOCKET 1, option 17, <c>struct ucred { pid; uid; gid; }</c>);
    /// 0 when it cannot be read.</summary>
    private static long PeerPid(Socket socket)
    {
        try
        {
            Span<byte> credentials = stackalloc byte[12];
            return socket.GetRawSocketOption(1, 17, credentials) >= 4 ? BitConverter.ToInt32(credentials) : 0;
        }
        catch (Exception e) when (e is SocketException or PlatformNotSupportedException)
        {
            return 0;
        }
    }

    private static string? SocketPath() =>
        Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime
            ? Path.Combine(runtime, "popguy", "shell-helper.sock")
            : null;

    private static string UserFolder()
    {
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } home && Path.IsPathRooted(home)
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(data, "gnome-shell", "extensions", Uuid);
    }

    /// <summary>The installed copy GNOME Shell uses: the user's, else a system one; null when there is none.</summary>
    private static string? InstalledFolder() =>
        new[] { UserFolder() }.Concat(SystemDataDirs.Select(dir => Path.Combine(dir, "gnome-shell", "extensions", Uuid)))
            .FirstOrDefault(folder => File.Exists(Path.Combine(folder, "metadata.json")));

    private static string? BundledFolder()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, BundleFolder, Uuid);
        return File.Exists(Path.Combine(folder, "metadata.json")) ? folder : null;
    }

    /// <summary>Whether <paramref name="path"/> or anything below it is a symbolic link (never followed).</summary>
    private static bool ContainsLink(string path)
    {
        var info = new DirectoryInfo(path);
        if (info.LinkTarget is not null) return true;
        if (!info.Exists) return false;
        foreach (var entry in info.EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null) return true;
            if (entry is DirectoryInfo directory && ContainsLink(directory.FullName)) return true;
        }
        return false;
    }

    /// <summary>Replaces <paramref name="target"/> with a copy of <paramref name="source"/>. Refuses a symlinked (or
    /// non-directory) target and links in the source; checks the copy for links and removes it when it has one.</summary>
    private static void CopyBundle(string source, string target)
    {
        if (new DirectoryInfo(target).LinkTarget is not null || File.Exists(target))
            throw new InvalidOperationException("the target is a symbolic link or a file");
        if (ContainsLink(source)) throw new InvalidOperationException("the bundled extension contains a symbolic link");
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, overwrite: false);
        }
        if (!ContainsLink(target) && File.Exists(Path.Combine(target, "metadata.json"))) return;
        Directory.Delete(target, recursive: true);
        throw new InvalidOperationException("the copied extension is not a plain folder");
    }

    /// <summary>Adds <see cref="Uuid"/> to, or removes it from, a string-list key of <c>org.gnome.shell</c>, keeping
    /// the other entries. False when the list cannot be read exactly or written.</summary>
    private static bool EditList(string key, bool add)
    {
        if (GSettings("get", ShellSchema, key) is not { } text || GSettingsText.ParseStringArray(text) is not { } list)
            return false;
        if (list.Contains(Uuid) == add) return true;
        IEnumerable<string> edited = add ? [.. list, Uuid] : list.Where(item => item != Uuid);
        return GSettings("set", ShellSchema, key, GSettingsText.FormatStringArray(edited)) is not null;
    }

    /// <summary>Runs <c>gsettings</c> (an argument list, never a shell); its output, or null when it is missing, fails
    /// or takes longer than 5 s.</summary>
    internal static string? GSettings(params string[] args)
    {
        var info = new ProcessStartInfo("gsettings")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(info);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(ProcessWait))
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // It exited meanwhile.
                }
                Log($"gsettings {args[0]} {args[2]} took too long");
                return null;
            }
            process.WaitForExit(); // Drains the redirected output.
            if (process.ExitCode == 0) return output.Result;
            Log($"gsettings {args[0]} {args[2]} failed (exit {process.ExitCode})");
            return null;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            Log($"could not run gsettings ({e.GetType().Name})");
            return null;
        }
    }

    private static void Log(string message) => Debug.WriteLine($"PopGuy: shell helper: {message}");

    /// <summary>One line to the helper probe log (DEBUG builds only): statuses, ids and lengths, never text.</summary>
    [Conditional("DEBUG")]
    private static void Probe(Dictionary<string, object?> fields)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            ProbeLog.Write("helper", fields);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log($"probe log write failed ({e.GetType().Name})");
        }
    }

    /// <summary>The helper or this process refused the connection: wait longer before the next try.</summary>
    private sealed class RefusedException(string message, bool versionMismatch = false) : Exception(message)
    {
        public bool VersionMismatch { get; } = versionMismatch;
    }

    /// <summary>One verified socket connection: a reader loop and requests matched by id.</summary>
    private sealed class Connection
    {
        private readonly Socket _socket;
        private readonly ShellLineFramer _framer;
        private readonly List<byte[]> _early;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<ShellHelperMessage?>> _pending = new();
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly CancellationTokenSource _closing = new();
        private long _nextId;
        private int _closed;

        private Connection(Socket socket, ShellLineFramer framer, List<byte[]> early)
        {
            _socket = socket;
            _framer = framer;
            _early = early;
        }

        public bool IsOpen => Volatile.Read(ref _closed) == 0;

        /// <summary>
        /// Connects, checks that the server is gnome-shell, and reads the first line before writing anything: a hello of
        /// this protocol version. Throws <see cref="RefusedException"/> for a foreign server, an access denial or another
        /// version, and other exceptions for a missing socket or a timeout.
        /// </summary>
        public static async Task<Connection> OpenAsync(string path)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                using var timeout = new CancellationTokenSource(HelloWait);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token).ConfigureAwait(false);
                var peerPid = PeerPid(socket);
                var shellPid = await ShellPidAsync().ConfigureAwait(false);
                if (!ShellHelperContract.IsTrustedServer(peerPid, shellPid))
                    throw new RefusedException("the socket's server is not gnome-shell");
                var framer = new ShellLineFramer();
                var buffer = new byte[4096];
                IReadOnlyList<byte[]> lines;
                do
                {
                    var read = await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token).ConfigureAwait(false);
                    if (read == 0) throw new IOException("the helper closed the connection before its hello");
                    lines = framer.Push(buffer.AsSpan(0, read));
                } while (lines.Count == 0);
                switch (ShellHelperContract.Parse(lines[0]))
                {
                    case ShellHello { Version: ShellHelperContract.ProtocolVersion } hello:
                        Probe(new() { ["event"] = "hello", ["protocol"] = hello.Version });
                        break;
                    case ShellHello hello:
                        Probe(new() { ["event"] = "hello", ["protocol"] = hello.Version });
                        throw new RefusedException(
                            $"the helper speaks protocol {hello.Version}, this app {ShellHelperContract.ProtocolVersion}",
                            versionMismatch: true);
                    case ShellErrorReply { Error: ShellHelperError.AccessDenied }:
                        throw new RefusedException("the helper denied access");
                    default:
                        throw new IOException("the helper's first line is not a hello");
                }
                return new Connection(socket, framer, [.. lines.Skip(1)]);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public void Start() => _ = Task.Run(ReadLoopAsync);

        /// <summary>The reply to the request <paramref name="encode"/> builds; null on a timeout (2 s) or when the
        /// connection closes.</summary>
        public Task<ShellHelperMessage?> RequestAsync(Func<long, string> encode) =>
            RequestAsync(Interlocked.Increment(ref _nextId), encode);

        /// <summary>A pre-encoded line for request <paramref name="id"/> (DEBUG harness only).</summary>
        public Task<ShellHelperMessage?> RequestAsync(long id, string line) => RequestAsync(id, _ => line);

        private async Task<ShellHelperMessage?> RequestAsync(long id, Func<long, string> encode)
        {
            var reply = new TaskCompletionSource<ShellHelperMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = reply;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
                timeout.CancelAfter(RequestWait);
                var line = Encoding.UTF8.GetBytes(encode(id));
                await _write.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    for (var sent = 0; sent < line.Length;)
                        sent += await _socket.SendAsync(line.AsMemory(sent), SocketFlags.None, timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    _write.Release();
                }
                return await reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (IsOpen) Log("a request got no reply within 2 s");
                return null;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
            {
                Close(e.GetType().Name, deliberate: false);
                return null;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        /// <summary>Closes once: pending requests fail (null), then the client learns of it.</summary>
        public void Close(string why, bool deliberate)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _closing.Cancel();
            _socket.Dispose();
            foreach (var pending in _pending.Values) pending.TrySetResult(null);
            OnClosed(this, why, deliberate);
        }

        private async Task ReadLoopAsync()
        {
            var why = "the helper closed the connection";
            try
            {
                foreach (var line in _early) Handle(line);
                var buffer = new byte[16 * 1024];
                while (IsOpen)
                {
                    var read = await _socket.ReceiveAsync(buffer, SocketFlags.None, _closing.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    var dropped = _framer.DroppedLines;
                    foreach (var line in _framer.Push(buffer.AsSpan(0, read))) Handle(line);
                    if (_framer.DroppedLines != dropped) Log("skipped a line longer than the protocol allows");
                }
            }
            catch (OperationCanceledException)
            {
                why = "closed";
            }
            catch (Exception e)
            {
                why = e.GetType().Name;
            }
            Close(why, deliberate: false);
        }

        private void Handle(byte[] line)
        {
            var message = ShellHelperContract.Parse(line);
            long? id = message switch
            {
                ShellPointerReply reply => reply.Id,
                ShellFocusedWindowReply reply => reply.Id,
                ShellReadPrimaryReply reply => reply.Id,
                ShellSendKeysReply reply => reply.Id,
                ShellErrorReply { Id: { } errorId } => errorId,
                _ => null,
            };
            if (id is { } replyId)
            {
                if (_pending.TryGetValue(replyId, out var pending)) pending.TrySetResult(message);
                return;
            }
            OnMessage(message);
        }
    }
}
