using Tmds.DBus.Protocol;

namespace PopGuy.Platform.Interop;

/// <summary>
/// The xdg-desktop-portal calls PopGuy makes on the session bus (Tmds.DBus.Protocol through <see cref="DBus"/>): the app
/// registration (the single <c>Registry.Register</c> call, shared with the head's DesktopRegistration), and the Request/Response and Session plumbing of the GlobalShortcuts portal (<see cref="GlobalHotKeys"/>
/// uses it). Ported from EchoDiar. Every call here either returns a value or throws; callers catch. The payloads are
/// shortcut ids and triggers (never typed text).
/// </summary>
internal static class Portal
{
    /// <summary>The portal app id (the user .desktop file and <c>Registry.Register</c> use it).</summary>
    public const string AppId = "dinh.thi.PopGuy";

    public const string Service = "org.freedesktop.portal.Desktop";
    public const string Path = "/org/freedesktop/portal/desktop";
    public const string ShortcutsInterface = "org.freedesktop.portal.GlobalShortcuts";
    private const string FileChooserInterface = "org.freedesktop.portal.FileChooser";
    private const string ScreenshotInterface = "org.freedesktop.portal.Screenshot";
    private const string RequestInterface = "org.freedesktop.portal.Request";
    private const string SessionInterface = "org.freedesktop.portal.Session";

    // The portal answers a call at once (results come with Response); a first start of xdg-desktop-portal by D-Bus
    // activation can take a few seconds.
    private static readonly TimeSpan CallWait = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RegisterWait = TimeSpan.FromSeconds(5);

    /// <summary>How long a portal session waits for the head's <c>DesktopRegistration</c> (which writes the user .desktop file first) before it registers itself.</summary>
    private static readonly TimeSpan HeadWait = TimeSpan.FromSeconds(5);

    private static readonly Lock s_lock = new();
    private static readonly TaskCompletionSource s_ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static Task? s_registered;

    /// <summary>Writes a portal call whose options carry <c>handle_token</c> = the given token.</summary>
    public delegate void RequestBody(ref MessageWriter writer, string token);

    /// <summary>
    /// <c>org.freedesktop.host.portal.Registry.Register(app id, {})</c>: the one call (the head's DesktopRegistration calls
    /// it after writing the .desktop file; a portal session calls it when the head did not within 5 s, see
    /// <see cref="EnsureRegisteredAsync"/>). A call that worked is shared by every caller; a failed one is not kept, so a
    /// later call retries (without the .desktop file the portal answers "App info not found", spike 2.4). Waits at most 5 s,
    /// never throws, and returns whether the portal accepted the registration.
    /// </summary>
    public static Task<bool> RegisterAppAsync()
    {
        lock (s_lock)
        {
            s_registered ??= Task.Run(RegisterCoreAsync);
            return (Task<bool>)s_registered;
        }
    }

    private static async Task<bool> RegisterCoreAsync()
    {
        var ok = false;
        try
        {
            var bus = await DBus.SessionAsync().ConfigureAwait(false);
            if (bus is not null)
            {
                var result = await DBus.CallAsync(bus, (ref MessageWriter w) =>
                {
                    w.WriteMethodCallHeader(Service, Path,
                        "org.freedesktop.host.portal.Registry", "Register", "sa{sv}", MessageFlags.None);
                    w.WriteString(AppId);
                    w.WriteDictionary(new Dictionary<string, VariantValue>());
                }, static (_, _) => true, RegisterWait, CancellationToken.None).ConfigureAwait(false);
                ok = result.Ok;
            }
        }
        catch (Exception)
        {
            // Best effort: a missing registration shows up as a refused CreateSession.
        }
        if (!ok)
        {
            lock (s_lock) s_registered = null;
        }
        s_ended.TrySetResult();
        return ok;
    }

    /// <summary>
    /// Before a portal session: waits up to 5 s for the head's registration to end (whatever its outcome), then registers
    /// itself (a run with a hand-made .desktop file and no AppImage never registers elsewhere).
    /// </summary>
    public static async Task EnsureRegisteredAsync(CancellationToken ct)
    {
        if (!s_ended.Task.IsCompleted)
        {
            await Task.WhenAny(s_ended.Task, Task.Delay(HeadWait, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        if (!s_ended.Task.IsCompleted) await RegisterAppAsync().WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary><c>CreateSession</c> of the GlobalShortcuts portal: the session's object path. Throws when there is no portal or it refuses.</summary>
    public static async Task<string> CreateSessionAsync(DBusConnection connection, CancellationToken ct)
    {
        var sessionToken = NewToken();
        var (code, results) = await RequestAsync(connection, (ref MessageWriter writer, string token) =>
        {
            writer.WriteMethodCallHeader(Service, Path, ShortcutsInterface, "CreateSession", "a{sv}", MessageFlags.None);
            writer.WriteDictionary(new Dictionary<string, VariantValue>
            {
                ["handle_token"] = VariantValue.String(token),
                ["session_handle_token"] = VariantValue.String(sessionToken),
            });
        }, ct).ConfigureAwait(false);
        if (code != 0) throw new InvalidOperationException($"CreateSession answered {code}.");
        if (!results.TryGetValue("session_handle", out var handle))
            throw new InvalidOperationException("CreateSession returned no session handle.");
        // A string in the portals measured (spike 1.4), an object path in the spec.
        return handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
    }

    /// <summary><c>BindShortcuts</c> of <paramref name="shortcuts"/> in <paramref name="session"/>: the response (waits for GNOME's dialog).</summary>
    public static Task<(uint Code, Dictionary<string, VariantValue> Results)> BindShortcutsAsync(DBusConnection connection,
        string session, (string Id, string Description, string Trigger)[] shortcuts, CancellationToken ct) =>
        RequestAsync(connection, (ref MessageWriter writer, string token) =>
        {
            writer.WriteMethodCallHeader(Service, Path, ShortcutsInterface, "BindShortcuts", "oa(sa{sv})sa{sv}",
                MessageFlags.None);
            writer.WriteObjectPath(session);
            var array = writer.WriteArrayStart(DBusType.Struct);
            foreach (var shortcut in shortcuts)
            {
                writer.WriteStructureStart();
                writer.WriteString(shortcut.Id);
                writer.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["description"] = VariantValue.String(shortcut.Description),
                    ["preferred_trigger"] = VariantValue.String(shortcut.Trigger),
                });
            }
            writer.WriteArrayEnd(array);
            writer.WriteString(""); // parent_window
            writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String(token) });
        }, ct);

    /// <summary>
    /// The FileChooser portal: <c>OpenFile</c> (or <c>SaveFile</c> when <paramref name="save"/>), one filter per entry of
    /// <paramref name="filters"/> (a name and glob patterns). Returns the chosen <c>file://</c> URIs as paths, or null when
    /// the user cancelled or the portal refused or is missing. Waits for the user without a time limit; never throws
    /// (apart from cancellation).
    /// </summary>
    public static async Task<string[]?> ChooseFilesAsync(bool save, string title, bool multiple, bool directory,
        string? acceptLabel, string? currentName, IReadOnlyList<(string Name, string[] Globs)> filters, CancellationToken ct)
    {
        try
        {
            await EnsureRegisteredAsync(ct).ConfigureAwait(false);
            var bus = await DBus.SessionAsync().ConfigureAwait(false);
            if (bus is null) return null;
            var (code, results) = await RequestAsync(bus, (ref MessageWriter writer, string token) =>
            {
                writer.WriteMethodCallHeader(Service, Path, FileChooserInterface, save ? "SaveFile" : "OpenFile", "ssa{sv}",
                    MessageFlags.None);
                writer.WriteString(""); // parent_window
                writer.WriteString(title);
                var options = writer.WriteDictionaryStart();
                writer.WriteDictionaryEntryStart();
                writer.WriteString("handle_token");
                writer.WriteVariantString(token);
                if (multiple)
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("multiple");
                    writer.WriteVariantBool(true);
                }
                if (directory)
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("directory");
                    writer.WriteVariantBool(true);
                }
                if (!string.IsNullOrEmpty(acceptLabel))
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("accept_label");
                    writer.WriteVariantString(acceptLabel);
                }
                if (!string.IsNullOrEmpty(currentName))
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("current_name");
                    writer.WriteVariantString(currentName);
                }
                if (filters.Count > 0)
                {
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString("filters");
                    writer.WriteSignature("a(sa(us))");
                    var list = writer.WriteArrayStart(DBusType.Struct);
                    foreach (var (name, globs) in filters)
                    {
                        writer.WriteStructureStart();
                        writer.WriteString(name);
                        var patterns = writer.WriteArrayStart(DBusType.Struct);
                        foreach (var glob in globs)
                        {
                            writer.WriteStructureStart();
                            writer.WriteUInt32(0); // 0 = a glob pattern
                            writer.WriteString(glob);
                        }
                        writer.WriteArrayEnd(patterns);
                    }
                    writer.WriteArrayEnd(list);
                }
                writer.WriteDictionaryEnd(options);
            }, ct).ConfigureAwait(false);
            if (code != 0 || !results.TryGetValue("uris", out var uris)) return null;
            var paths = new List<string>();
            for (var i = 0; i < uris.Count; i++)
            {
                if (Uri.TryCreate(uris.GetItem(i).GetString(), UriKind.Absolute, out var uri) && uri.IsFile)
                    paths.Add(uri.LocalPath);
            }
            return paths.Count == 0 ? null : [.. paths];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The Screenshot portal (<c>interactive</c> false): the path of the PNG the portal wrote, from its <c>file://</c>
    /// URI (any other scheme is refused). The first call makes GNOME ask the user for permission (only while a PopGuy
    /// window is focused). Null when the user denied, the portal is missing or anything failed; never throws (apart from
    /// cancellation). The caller deletes the file.
    /// </summary>
    public static async Task<string?> ScreenshotAsync(CancellationToken ct)
    {
        try
        {
            await EnsureRegisteredAsync(ct).ConfigureAwait(false);
            var bus = await DBus.SessionAsync().ConfigureAwait(false);
            if (bus is null) return null;
            var (code, results) = await RequestAsync(bus, (ref MessageWriter writer, string token) =>
            {
                writer.WriteMethodCallHeader(Service, Path, ScreenshotInterface, "Screenshot", "sa{sv}", MessageFlags.None);
                writer.WriteString(""); // parent_window
                var options = writer.WriteDictionaryStart();
                writer.WriteDictionaryEntryStart();
                writer.WriteString("handle_token");
                writer.WriteVariantString(token);
                writer.WriteDictionaryEntryStart();
                writer.WriteString("interactive");
                writer.WriteVariantBool(false);
                writer.WriteDictionaryEnd(options);
            }, ct).ConfigureAwait(false);
            if (code != 0 || !results.TryGetValue("uri", out var value)) return null;
            return Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc
                ? uri.LocalPath
                : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Closes a portal session (its shortcuts are released). Never throws.</summary>
    public static async Task CloseSessionAsync(string session)
    {
        try
        {
            var bus = await DBus.SessionAsync().ConfigureAwait(false);
            if (bus is null) return;
            await DBus.CallAsync(bus, (ref MessageWriter writer) =>
                    writer.WriteMethodCallHeader(Service, session, SessionInterface, "Close", null, MessageFlags.None),
                static (_, _) => true, CallWait, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The session ends with the connection anyway.
        }
    }

    /// <summary>
    /// Watches the portal's <c>Activated</c> or <c>Deactivated</c> (<c>o session, s shortcut_id, t, a{sv}</c>); the
    /// handler gets the session and the shortcut id. The reader and the handler must not throw (a throwing one would close
    /// the shared connection).
    /// </summary>
    public static async Task<IDisposable> WatchShortcutSignalAsync(DBusConnection connection, string member,
        Action<string, string> handler) =>
        await connection.WatchSignalAsync<(string Session, string Shortcut)>(null, Path, ShortcutsInterface, member,
            (Message m, object? _) =>
            {
                try
                {
                    var reader = m.GetBodyReader();
                    return (reader.ReadObjectPathAsString(), reader.ReadString());
                }
                catch (Exception)
                {
                    return ("", "");
                }
            },
            (Notification<(string Session, string Shortcut)> notification) =>
            {
                if (notification.HasValue) handler(notification.Value.Session, notification.Value.Shortcut);
            },
            ObserverFlags.None, false, null).ConfigureAwait(false);

    /// <summary>
    /// The <c>shortcuts</c> of a BindShortcuts response that have a trigger: id to trigger_description. Null when the
    /// list is missing or unreadable (untrusted reply): then every shortcut of an approved bind counts as bound.
    /// </summary>
    public static Dictionary<string, string>? BoundTriggers(Dictionary<string, VariantValue> results)
    {
        var bound = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (!results.TryGetValue("shortcuts", out var shortcuts)) return null;
            for (var i = 0; i < shortcuts.Count; i++)
            {
                var shortcut = shortcuts.GetItem(i);
                var options = shortcut.GetItem(1).GetDictionary<string, VariantValue>();
                if (options.TryGetValue("trigger_description", out var trigger))
                    bound[shortcut.GetItem(0).GetString()] = trigger.GetString();
            }
        }
        catch (Exception)
        {
            return null;
        }
        return bound;
    }

    public static bool IsNotAllowed(Exception e) =>
        e.GetBaseException() is DBusErrorReplyException { ErrorName: "org.freedesktop.portal.Error.NotAllowed" };

    /// <summary>
    /// Calls a portal method that returns a Request handle and waits for the request's <c>Response(u, a{sv})</c>: watched
    /// at the path the token predicts before the call, so it can't be missed. No time limit on the response (the bind waits
    /// for the user in GNOME's dialog); <paramref name="ct"/> cancels.
    /// </summary>
    private static async Task<(uint Code, Dictionary<string, VariantValue> Results)> RequestAsync(
        DBusConnection connection, RequestBody body, CancellationToken ct)
    {
        var sender = connection.UniqueName ?? throw new InvalidOperationException("no unique name on the bus");
        var token = NewToken();
        var expected = $"{Path}/request/{sender.TrimStart(':').Replace('.', '_')}/{token}";
        var response = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = await WatchResponseAsync(connection, expected, response).ConfigureAwait(false);
        var message = DBus.Build(connection, (ref MessageWriter writer) => body(ref writer, token));
        var handle = await connection.CallMethodAsync(message,
                (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString())
            .WaitAsync(CallWait, ct).ConfigureAwait(false);
        // A portal older than handle_token (before 0.9) picks its own request path.
        using var moved = handle == expected ? null : await WatchResponseAsync(connection, handle, response).ConfigureAwait(false);
        return await response.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Watches <c>Response(u response, a{sv} results)</c> at <paramref name="path"/>; a closed connection ends the wait as a failure.</summary>
    private static async Task<IDisposable> WatchResponseAsync(DBusConnection connection, string path,
        TaskCompletionSource<(uint, Dictionary<string, VariantValue>)> response) =>
        await connection.WatchSignalAsync<(uint, Dictionary<string, VariantValue>)>(null, path, RequestInterface, "Response",
            (Message m, object? _) =>
            {
                try
                {
                    var reader = m.GetBodyReader();
                    return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
                }
                catch (Exception)
                {
                    return (2u, new Dictionary<string, VariantValue>());
                }
            },
            (Notification<(uint, Dictionary<string, VariantValue>)> notification) =>
            {
                if (notification.HasValue) response.TrySetResult(notification.Value);
                else if (notification.IsCompletion)
                    response.TrySetException(new IOException("The session bus connection closed."));
            },
            ObserverFlags.EmitOnConnectionClosed, false, null).ConfigureAwait(false);

    private static string NewToken() => "popguy_" + Guid.NewGuid().ToString("N");
}
