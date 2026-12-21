using System.Diagnostics;
using PopGuy.Linux.Core.Diagnostics;
using PopGuy.Platform.Interop;
using Tmds.DBus.Protocol;

// Not PopGuy.Platform.System: that namespace would hide System for every System.-qualified name under PopGuy.Platform.
namespace PopGuy.Platform.SystemServices;

/// <summary>An item of <see cref="NotifyIcon"/>'s menu; <see cref="Text"/> null is a separator.</summary>
/// <param name="Text">The title; an "&amp;" shows as itself (no access key).</param>
/// <param name="Click">Runs after the menu closed, on a thread-pool thread (see <see cref="NotifyIcon"/>).</param>
public sealed record NotifyIconMenuItem(string? Text, Action? Click = null, bool Enabled = true, bool Checked = false)
{
    public static NotifyIconMenuItem Separator { get; } = new((string?)null);
}

/// <summary>
/// A tray icon as a StatusNotifierItem (<c>org.kde.StatusNotifierItem-&lt;pid&gt;-&lt;n&gt;</c>, registered with
/// <c>org.kde.StatusNotifierWatcher</c>) with its menu as <c>com.canonical.dbusmenu</c>, over its own session bus
/// connection. <see cref="Clicked"/> is raised when the host calls Activate; GNOME's AppIndicator host opens the menu on
/// a left click and never calls it, so Clicked may never fire there (the menu's first item is what opens Settings).
/// <see cref="MenuItems"/> is read each time the host asks for the menu.
/// <para>
/// Without a StatusNotifierWatcher (no tray host) the icon is absent until one starts (it is registered whenever the
/// watcher gets an owner, also after the shell restarts): nothing throws meanwhile. Registration runs in the background;
/// the constructor does not wait for the bus.
/// </para>
/// <para>
/// Threading: events, menu builds and menu clicks run on thread-pool threads (not the UI thread); a handler that throws
/// is logged. <see cref="SessionEnding"/> and <see cref="TaskbarThemeChanged"/> are never raised on Linux (the session
/// manager ends the process, and the icon takes no theme).
/// </para>
/// </summary>
public sealed class NotifyIcon : IDisposable
{
    private const string ItemPath = "/StatusNotifierItem";
    private const string MenuPath = "/MenuBar";
    private const string ItemInterface = "org.kde.StatusNotifierItem";
    private const string MenuInterface = "com.canonical.dbusmenu";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string WatcherName = "org.kde.StatusNotifierWatcher";
    private const string AppIconName = "dinh.thi.PopGuy";
    private const string AppId = "dinh.thi.PopGuy";

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(2);

    private static int s_counter;

    private readonly object _gate = new();
    private readonly Action<string>? _log;
    private readonly string _tooltip;
    private readonly CancellationTokenSource _cancel = new();
    private readonly SemaphoreSlim _registering = new(1, 1);
    private string _iconPath;
    private bool _dimmed;
    private bool _badged;
    private bool _disposed;
    private IReadOnlyList<NotifyIconPixels.Frame> _logo = [];
    private (int Size, byte[] Bytes)[] _pixmaps = [];
    private NotifyIconMenuItem[] _menu = [];
    private uint _revision = 1;
    private DBusConnection? _connection;

    /// <summary>Starts adding the icon in the background.</summary>
    /// <param name="iconPath">An .ico file; its PNG frames are the pixmaps.</param>
    /// <param name="dimmed">Show it dimmed (see <see cref="SetIcon"/>).</param>
    /// <param name="badged">Show the update badge (see <see cref="SetIcon"/>).</param>
    public NotifyIcon(string iconPath, bool dimmed, string tooltip, Action<string>? log = null, bool badged = false)
    {
        _log = log;
        _tooltip = tooltip;
        _iconPath = iconPath;
        _dimmed = dimmed;
        _badged = badged;
        if (!OperatingSystem.IsLinux()) return;
        LoadFrames(iconPath);
        _pixmaps = Render();
        _ = Task.Run(() => RunAsync(_cancel.Token));
    }

    /// <summary>The host called Activate on the icon. A thread-pool thread.</summary>
    public event Action? Clicked;

    /// <summary>Never raised on Linux (kept so the App's code compiles unchanged).</summary>
    public event Action? SessionEnding
    {
        add { }
        remove { }
    }

    /// <summary>Never raised on Linux (kept so the App's code compiles unchanged).</summary>
    public event Action? TaskbarThemeChanged
    {
        add { }
        remove { }
    }

    /// <summary>Builds the menu each time the host asks for it; null or no items: an empty menu.</summary>
    public Func<IReadOnlyList<NotifyIconMenuItem>>? MenuItems { get; set; }

    /// <summary>
    /// The shell is light: the portal's <c>org.freedesktop.appearance</c> <c>color-scheme</c> is not 1 (1 dark, 2 light,
    /// 0 no preference, treated as light). False when the portal does not answer. Any thread; waits at most a few seconds.
    /// </summary>
    public static bool TaskbarUsesLightTheme()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            return Task.Run(ReadColorSchemeAsync).GetAwaiter().GetResult() is { } scheme && scheme != 1;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Shows the .ico file <paramref name="iconPath"/>, <paramref name="dimmed"/> to its alpha times 0.4, with a green
    /// download badge at its bottom-right corner while <paramref name="badged"/> (as on Windows). A file that cannot be
    /// read leaves the app's themed icon name.
    /// </summary>
    public void SetIcon(string iconPath, bool dimmed, bool badged = false)
    {
        if (!OperatingSystem.IsLinux()) return;
        DBusConnection? connection;
        lock (_gate)
        {
            if (_disposed || (iconPath == _iconPath && dimmed == _dimmed && badged == _badged)) return;
            if (iconPath != _iconPath)
            {
                _iconPath = iconPath;
                LoadFrames(iconPath);
            }
            _dimmed = dimmed;
            _badged = badged;
            _pixmaps = Render();
            connection = _connection;
        }
        if (connection is not null) Emit(connection, ItemPath, ItemInterface, "NewIcon");
    }

    /// <summary>Removes the icon (closing the connection drops its bus name).</summary>
    public void Dispose()
    {
        DBusConnection? connection;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            connection = _connection;
            _connection = null;
        }
        _cancel.Cancel();
        connection?.Dispose();
    }

    private void LoadFrames(string iconPath)
    {
        _logo = NotifyIconPixels.ReadIcoFrames(iconPath);
        if (_logo.Count == 0) Log("tray icon: no usable frames in the icon file");
    }

    private (int Size, byte[] Bytes)[] Render() =>
        [.. _logo.Select(f => NotifyIconPixels.Render(f, _dimmed, _badged)).Select(f => (f.Size, NotifyIconPixels.ToPixmapBytes(f.Pixels)))];

    private void Log(string message)
    {
        try
        {
            _log?.Invoke(message);
        }
        catch (Exception)
        {
            // A logger must not take the bus reader down.
        }
    }

    [Conditional("DEBUG")]
    private static void Probe(bool watcher, bool registered)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            ProbeLog.Write("services", new Dictionary<string, object?>
            {
                ["event"] = "tray", ["watcher"] = watcher, ["registered"] = registered,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"PopGuy: tray: probe log write failed ({e.GetType().Name})");
        }
    }

    // ---- Registration -------------------------------------------------------------------------------------------

    private async Task RunAsync(CancellationToken ct)
    {
        DBusConnection? connection = null;
        try
        {
            connection = await DBus.ConnectAsync(DBusAddress.Session ?? "").ConfigureAwait(false);
            if (connection is null) return;
            var name = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-{Interlocked.Increment(ref s_counter)}";
            connection.AddMethodHandler(new Handler(this, isMenu: false));
            connection.AddMethodHandler(new Handler(this, isMenu: true));
            if (!await connection.TryRequestNameAsync(name, RequestNameOptions.None).AsTask().WaitAsync(CallTimeout, ct).ConfigureAwait(false))
            {
                Log("tray: bus name refused");
                return;
            }
            lock (_gate)
            {
                if (_disposed) return;
                _connection = connection;
            }
            var kept = connection;
            connection = null; // Kept by the icon now.

            // The watcher may start after PopGuy (autostart runs before the shell's AppIndicator host) or start again
            // (the shell restarted): register each time it gets an owner. Watched before NameHasOwner, so a watcher
            // that appears in between is not missed (registering twice is harmless). arg0 lets the bus send only the
            // watcher's changes.
            try
            {
                await kept.AddMatchAsync(new MatchRule
                {
                    Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Path = "/org/freedesktop/DBus",
                    Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = WatcherName,
                },
                    static (Message m, object? _) =>
                    {
                        try
                        {
                            var reader = m.GetBodyReader();
                            var changed = reader.ReadString();
                            reader.ReadString();
                            return changed == WatcherName && reader.ReadString().Length > 0;
                        }
                        catch (Exception)
                        {
                            return false;
                        }
                    },
                    (Notification<bool> notification) =>
                    {
                        // D-Bus thread: never throws (RegisterAsync only starts a task).
                        if (notification.HasValue && notification.Value) _ = RegisterAsync(kept, name, ct);
                    },
                    false, ObserverFlags.None).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log($"tray: no watcher events ({e.GetType().Name})");
            }

            var owned = await DBus.CallAsync(kept, static (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s", MessageFlags.None);
                w.WriteString(WatcherName);
            }, static (m, _) => m.GetBodyReader().ReadBool(), CallTimeout, ct).ConfigureAwait(false);
            if (owned.Ok && owned.Value)
            {
                await RegisterAsync(kept, name, ct).ConfigureAwait(false);
            }
            else
            {
                Log("tray: no StatusNotifierWatcher yet; the icon is added when one starts");
                Probe(watcher: false, registered: false);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log($"tray: registration failed ({e.GetType().Name})");
        }
        catch (Exception)
        {
            // Disposed while starting.
        }
        finally
        {
            connection?.Dispose();
        }
    }

    /// <summary>Registers the item with the watcher; one call at a time.</summary>
    private async Task RegisterAsync(DBusConnection connection, string name, CancellationToken ct)
    {
        try
        {
            await _registering.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var result = await DBus.CallAsync(connection, (ref MessageWriter w) =>
                {
                    w.WriteMethodCallHeader(WatcherName, "/StatusNotifierWatcher", WatcherName, "RegisterStatusNotifierItem", "s", MessageFlags.None);
                    w.WriteString(name);
                }, static (_, _) => true, CallTimeout, ct).ConfigureAwait(false);
                var registered = result.Ok;
                if (ct.IsCancellationRequested) return; // Disposed meanwhile (a cancelled call reads as a timeout).
                Log(registered ? "tray: registered" : "tray: the StatusNotifierWatcher did not register the icon");
                Probe(watcher: true, registered);
            }
            finally
            {
                _registering.Release();
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Log($"tray: registration failed ({e.GetType().Name})");
        }
        catch (Exception)
        {
            // Disposed meanwhile.
        }
    }

    private static async Task<uint?> ReadColorSchemeAsync()
    {
        var bus = await DBus.SessionAsync().ConfigureAwait(false);
        if (bus is null) return null;
        var result = await DBus.CallAsync(bus, static (ref MessageWriter w) =>
        {
            w.WriteMethodCallHeader("org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop",
                "org.freedesktop.portal.Settings", "Read", "ss", MessageFlags.None);
            w.WriteString("org.freedesktop.appearance");
            w.WriteString("color-scheme");
        }, static (m, _) =>
        {
            // Read wraps the value in a variant, and older portals wrap it twice.
            var value = m.GetBodyReader().ReadVariantValue();
            while (value.Type == VariantValueType.Variant) value = value.GetVariantValue();
            return value.GetUInt32();
        }, CallTimeout, CancellationToken.None).ConfigureAwait(false);
        return result.Ok ? result.Value : null;
    }

    private static void Emit(DBusConnection connection, string path, string iface, string member)
    {
        try
        {
            connection.TrySendMessage(DBus.Build(connection, (ref MessageWriter w) =>
                w.WriteSignalHeader(null, path, iface, member, null)));
        }
        catch (Exception)
        {
            // The connection is gone: the icon is gone with it.
        }
    }

    // ---- The two exported objects ----------------------------------------------------------------------------------

    private void RaiseClicked() => RunHandler(Clicked, "Clicked");

    private void RunHandler(Action? action, string what)
    {
        if (action is null) return;
        _ = Task.Run(() =>
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Log($"tray: {what} handler failed ({e.GetType().Name})");
            }
        });
    }

    private void RebuildMenu()
    {
        NotifyIconMenuItem[] items = [];
        try
        {
            if (MenuItems?.Invoke() is { } built) items = [.. built];
        }
        catch (Exception e)
        {
            Log($"tray: menu build failed ({e.GetType().Name})");
        }
        lock (_gate)
        {
            _menu = items;
            _revision++;
        }
    }

    private void ClickMenuItem(int id)
    {
        NotifyIconMenuItem? item;
        lock (_gate) item = id >= 1 && id <= _menu.Length ? _menu[id - 1] : null;
        if (item is { Text: not null, Enabled: true }) RunHandler(item.Click, "menu click");
    }

    private sealed class Handler(NotifyIcon owner, bool isMenu) : IPathMethodHandler
    {
        private static readonly string[] ItemProps =
        [
            "Category", "Id", "Title", "Status", "WindowId", "IconName", "IconPixmap", "OverlayIconName", "OverlayIconPixmap",
            "AttentionIconName", "AttentionIconPixmap", "AttentionMovieName", "ToolTip", "ItemIsMenu", "Menu",
        ];

        private static readonly string[] MenuProps = ["Version", "TextDirection", "Status", "IconThemePath"];

        public string Path => isMenu ? MenuPath : ItemPath;

        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try
            {
                var request = context.Request;
                var iface = request.InterfaceAsString;
                var member = request.MemberAsString ?? "";
                if (iface == PropertiesInterface) Properties(context, member);
                else if (isMenu && iface == MenuInterface) Menu(context, member);
                else if (!isMenu && iface == ItemInterface) Item(context, member);
                else context.ReplyUnknownMethodError();
            }
            catch (Exception e)
            {
                owner.Log($"tray: request failed ({e.GetType().Name})");
                try
                {
                    context.ReplyError("org.freedesktop.DBus.Error.Failed", "Failed");
                }
                catch (Exception)
                {
                    // Already answered, or the connection is gone.
                }
            }
            return default;
        }

        private static void ReplyWith(MethodContext context, string? signature, DBus.MessageBody body)
        {
            var writer = context.CreateReplyWriter(signature);
            try
            {
                body(ref writer);
                context.Reply(writer.CreateMessage());
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void ReplyEmpty(MethodContext context) => ReplyWith(context, null, static (ref MessageWriter _) => { });

        // ---- org.freedesktop.DBus.Properties ---------------------------------------------------------------------

        private void Properties(MethodContext context, string member)
        {
            var reader = context.Request.GetBodyReader();
            var iface = reader.ReadString();
            if (iface != (isMenu ? MenuInterface : ItemInterface))
            {
                context.ReplyError("org.freedesktop.DBus.Error.UnknownInterface", "Unknown interface");
                return;
            }
            var names = isMenu ? MenuProps : ItemProps;
            if (member == "Get")
            {
                var name = reader.ReadString();
                if (Array.IndexOf(names, name) < 0)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", "Unknown property");
                    return;
                }
                ReplyWith(context, "v", (ref MessageWriter w) => WriteProperty(ref w, name));
            }
            else if (member == "GetAll")
            {
                ReplyWith(context, "a{sv}", (ref MessageWriter w) =>
                {
                    var start = w.WriteDictionaryStart();
                    foreach (var name in names)
                    {
                        w.WriteDictionaryEntryStart();
                        w.WriteString(name);
                        WriteProperty(ref w, name);
                    }
                    w.WriteDictionaryEnd(start);
                });
            }
            else
            {
                context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", "Read only");
            }
        }

        private void WriteProperty(ref MessageWriter w, string name)
        {
            if (isMenu)
            {
                switch (name)
                {
                    case "Version": w.WriteVariantUInt32(3); break;
                    case "TextDirection": w.WriteVariantString("ltr"); break;
                    case "Status": w.WriteVariantString("normal"); break;
                    default: w.WriteSignature("as"); w.WriteArray(Array.Empty<string>()); break;
                }
                return;
            }
            switch (name)
            {
                case "Category": w.WriteVariantString("ApplicationStatus"); break;
                case "Id": w.WriteVariantString(AppId); break;
                case "Title": w.WriteVariantString(owner._tooltip); break;
                case "Status": w.WriteVariantString("Active"); break;
                case "WindowId": w.WriteVariantUInt32(0); break;
                case "IconName":
                    (int Size, byte[] Bytes)[] shown;
                    lock (owner._gate) shown = owner._pixmaps;
                    w.WriteVariantString(shown.Length == 0 ? AppIconName : "");
                    break;
                case "IconPixmap":
                    (int Size, byte[] Bytes)[] pixmaps;
                    lock (owner._gate) pixmaps = owner._pixmaps;
                    w.WriteSignature("a(iiay)");
                    WritePixmaps(ref w, pixmaps);
                    break;
                case "OverlayIconPixmap":
                case "AttentionIconPixmap":
                    w.WriteSignature("a(iiay)");
                    WritePixmaps(ref w, []);
                    break;
                case "ToolTip":
                    w.WriteSignature("(sa(iiay)ss)");
                    w.WriteStructureStart();
                    w.WriteString("");
                    WritePixmaps(ref w, []);
                    w.WriteString(owner._tooltip);
                    w.WriteString("");
                    break;
                case "ItemIsMenu": w.WriteVariantBool(false); break; // Hosts that can call Activate do; the menu is on ContextMenu.
                case "Menu": w.WriteVariantObjectPath(MenuPath); break;
                default: w.WriteVariantString(""); break; // OverlayIconName, AttentionIconName, AttentionMovieName
            }
        }

        private static void WritePixmaps(ref MessageWriter w, (int Size, byte[] Bytes)[] pixmaps)
        {
            var start = w.WriteArrayStart(DBusType.Struct);
            foreach (var (size, bytes) in pixmaps)
            {
                w.WriteStructureStart();
                w.WriteInt32(size);
                w.WriteInt32(size);
                w.WriteArray(bytes);
            }
            w.WriteArrayEnd(start);
        }

        // ---- org.kde.StatusNotifierItem --------------------------------------------------------------------------

        private void Item(MethodContext context, string member)
        {
            switch (member)
            {
                case "Activate":
                    ReplyEmpty(context);
                    owner.RaiseClicked();
                    break;
                case "ContextMenu":
                case "SecondaryActivate":
                case "Scroll":
                    ReplyEmpty(context);
                    break;
                default:
                    context.ReplyUnknownMethodError();
                    break;
            }
        }

        // ---- com.canonical.dbusmenu ------------------------------------------------------------------------------

        private void Menu(MethodContext context, string member)
        {
            var reader = context.Request.GetBodyReader();
            switch (member)
            {
                case "GetLayout":
                {
                    var parent = reader.ReadInt32();
                    if (parent == 0) owner.RebuildMenu();
                    NotifyIconMenuItem[] menu;
                    uint revision;
                    lock (owner._gate) (menu, revision) = (owner._menu, owner._revision);
                    ReplyWith(context, "u(ia{sv}av)", (ref MessageWriter w) =>
                    {
                        w.WriteUInt32(revision);
                        if (parent == 0) WriteRoot(ref w, menu);
                        else WriteItem(ref w, parent, parent >= 1 && parent <= menu.Length ? menu[parent - 1] : null);
                    });
                    break;
                }
                case "GetGroupProperties":
                {
                    var ids = reader.ReadArrayOfInt32();
                    NotifyIconMenuItem[] menu;
                    lock (owner._gate) menu = owner._menu;
                    var wanted = ids.Length == 0 ? Enumerable.Range(1, menu.Length).ToArray() : ids;
                    ReplyWith(context, "a(ia{sv})", (ref MessageWriter w) =>
                    {
                        var start = w.WriteArrayStart(DBusType.Struct);
                        foreach (var id in wanted)
                        {
                            if (id < 1 || id > menu.Length) continue;
                            w.WriteStructureStart();
                            w.WriteInt32(id);
                            WriteProps(ref w, menu[id - 1]);
                        }
                        w.WriteArrayEnd(start);
                    });
                    break;
                }
                case "AboutToShow":
                {
                    if (reader.ReadInt32() == 0) owner.RebuildMenu();
                    ReplyWith(context, "b", static (ref MessageWriter w) => w.WriteBool(true));
                    break;
                }
                case "AboutToShowGroup":
                {
                    owner.RebuildMenu();
                    ReplyWith(context, "aiai", static (ref MessageWriter w) =>
                    {
                        w.WriteArray(new[] { 0 });
                        w.WriteArray(Array.Empty<int>());
                    });
                    break;
                }
                case "Event":
                {
                    var id = reader.ReadInt32();
                    var type = reader.ReadString();
                    ReplyEmpty(context);
                    if (type == "clicked") owner.ClickMenuItem(id);
                    break;
                }
                case "EventGroup":
                {
                    List<int> clicked = [];
                    var events = reader.ReadArrayStart(DBusType.Struct);
                    while (reader.HasNext(events))
                    {
                        reader.AlignStruct();
                        var id = reader.ReadInt32();
                        var type = reader.ReadString();
                        reader.ReadVariantValue();
                        reader.ReadUInt32();
                        if (type == "clicked") clicked.Add(id);
                    }
                    ReplyWith(context, "ai", static (ref MessageWriter w) => w.WriteArray(Array.Empty<int>()));
                    foreach (var id in clicked) owner.ClickMenuItem(id);
                    break;
                }
                default:
                    context.ReplyUnknownMethodError();
                    break;
            }
        }

        /// <summary>The layout struct <c>(ia{sv}av)</c> of the root: its items are the children, one level deep.</summary>
        private static void WriteRoot(ref MessageWriter w, NotifyIconMenuItem[] menu)
        {
            w.WriteStructureStart();
            w.WriteInt32(0);
            var props = w.WriteDictionaryStart();
            w.WriteDictionaryEntryStart();
            w.WriteString("children-display");
            w.WriteVariantString("submenu");
            w.WriteDictionaryEnd(props);
            var children = w.WriteArrayStart(DBusType.Variant);
            for (var i = 0; i < menu.Length; i++)
            {
                w.WriteSignature("(ia{sv}av)");
                WriteItem(ref w, i + 1, menu[i]);
            }
            w.WriteArrayEnd(children);
        }

        /// <summary>A leaf layout struct <c>(ia{sv}av)</c> (an unknown id gives bare properties).</summary>
        private static void WriteItem(ref MessageWriter w, int id, NotifyIconMenuItem? item)
        {
            w.WriteStructureStart();
            w.WriteInt32(id);
            WriteProps(ref w, item);
            var none = w.WriteArrayStart(DBusType.Variant);
            w.WriteArrayEnd(none);
        }

        private static void WriteProps(ref MessageWriter w, NotifyIconMenuItem? item)
        {
            var start = w.WriteDictionaryStart();
            if (item is { Text: null })
            {
                w.WriteDictionaryEntryStart();
                w.WriteString("type");
                w.WriteVariantString("separator");
            }
            else if (item is not null)
            {
                w.WriteDictionaryEntryStart();
                w.WriteString("label");
                // "_" marks an access key in dbusmenu; doubled it shows as itself.
                w.WriteVariantString(item.Text!.Replace("_", "__"));
                w.WriteDictionaryEntryStart();
                w.WriteString("enabled");
                w.WriteVariantBool(item.Enabled);
                if (item.Checked)
                {
                    w.WriteDictionaryEntryStart();
                    w.WriteString("toggle-type");
                    w.WriteVariantString("checkmark");
                    w.WriteDictionaryEntryStart();
                    w.WriteString("toggle-state");
                    w.WriteVariantInt32(1);
                }
            }
            w.WriteDictionaryEnd(start);
        }
    }
}
