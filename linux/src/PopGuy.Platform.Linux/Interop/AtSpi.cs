using System.Drawing;
using PopGuy.Linux.Core.Capture;
using Tmds.DBus.Protocol;

namespace PopGuy.Platform.Interop;

/// <summary>An AT-SPI accessible: the owning connection's unique bus name and its object path.</summary>
internal sealed record AccessibleRef(string Bus, string Path);

/// <summary>The focused accessible as the reader needs it (no name, no text).</summary>
/// <param name="HasText">Its interface list has org.a11y.atspi.Text.</param>
internal sealed record AtSpiElement(AccessibleRef Ref, uint Role, ulong States, bool HasText)
{
    public bool IsPassword => AtSpiModel.IsPassword(Role);
    public bool IsEditable => AtSpiModel.IsEditable(States);
}

internal enum AtSpiStatus
{
    Ok,

    /// <summary>No accessibility bus, or no focused accessible known (nothing is known about the focus).</summary>
    Unavailable,

    /// <summary>The focused application did not answer in time, or the bus failed.</summary>
    Failed,
}

internal readonly record struct AtSpiFocus(AtSpiStatus Status, AtSpiElement? Element);

/// <summary>
/// What was selected in one text accessible; the texts are cleaned and capped, never logged. <see cref="HasEmbeddedObjects"/>:
/// the selection covers child objects (a browser document), so its text is not readable here and the texts are empty.
/// </summary>
internal sealed record AtSpiSelection(
    IReadOnlyList<string> Texts, long Chars, bool Truncated, IReadOnlyList<Rectangle> Rects, int RangeCount,
    bool HasEmbeddedObjects = false)
{
    public static readonly AtSpiSelection Embedded = new([], 0, false, [], 0, HasEmbeddedObjects: true);
}

/// <summary>
/// The AT-SPI client: asks the session bus for the accessibility bus address (org.a11y.Bus.GetAddress), connects to
/// it, and keeps the focused accessible from the object:state-changed:focused and window activate/deactivate events.
/// Reads go straight to that accessible over the a11y bus: Accessible (GetRole, GetState, GetInterfaces) and Text
/// (GetNSelections, GetSelection, GetText, GetRangeExtents, GetCharacterExtents; CaretOffset through Properties.Get).
/// Everything is bounded: 1.5 s per request and per connect, at most <see cref="MaxRanges"/> ranges, a text budget of
/// 1 MiB characters. An application is untrusted: its numbers are clamped and its strings cleaned
/// (<see cref="AtSpiModel"/>). No text, name or title is ever logged. Nothing here throws to a caller.
/// </summary>
internal static class AtSpi
{
    internal const int MaxTextLength = 1_000_000;
    internal const int MaxRanges = 16;

    private const string Registry = "org.a11y.atspi.Registry";
    private const string RegistryPath = "/org/a11y/atspi/registry";
    private const string AccessibleInterface = "org.a11y.atspi.Accessible";
    private const string TextInterface = AtSpiModel.TextInterface;
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const uint ScreenCoords = 0;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>After a failed start the a11y bus is not asked again for this long (each ask can cost a connect timeout).</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    private static readonly Lock s_lock = new();
    private static Task<DBusConnection?>? s_bus;
    private static long s_retryAtTicks;
    private static volatile AccessibleRef? s_focus;

    /// <summary>
    /// The last focused accessible of each application (by bus name), so a window that comes back to the front gets its
    /// focus back: GTK sends no focus event for the widget that kept the focus inside a reactivated window. Read only after
    /// <see cref="GetFocusedAsync"/> checked that it still has the focused state. At most <see cref="MaxRemembered"/> apps.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AccessibleRef> s_lastFocus = new();

    private const int MaxRemembered = 64;

    /// <summary>
    /// A global hotkey's keyboard grab takes the focus from the app for a moment: GTK sends focused false, then about 30 ms
    /// later focused true. A read that finds no focus this soon after one was lost waits for it (the rest of this window).
    /// </summary>
    private static readonly TimeSpan FocusBounce = TimeSpan.FromMilliseconds(250);

    private static long s_focusLostAt = long.MinValue;

    /// <summary>A focus or window event as the reader (inside the message) saw it.</summary>
    private readonly record struct AtSpiEvent(string Sender, string Path, string Member, int Detail1);

    /// <summary>Starts connecting in the background (idempotent); the first read waits for it anyway.</summary>
    public static void Start() => _ = BusAsync();

    /// <summary>The focused accessible and what it is; <see cref="AtSpiStatus.Unavailable"/> when none is known.</summary>
    public static async Task<AtSpiFocus> GetFocusedAsync(CancellationToken ct)
    {
        try
        {
            var bus = await BusAsync().WaitAsync(RequestTimeout, ct).ConfigureAwait(false);
            if (bus is null) return new(AtSpiStatus.Unavailable, null);
            var focus = s_focus ?? await WaitFocusBounceAsync(ct).ConfigureAwait(false);
            if (focus is null) return new(AtSpiStatus.Unavailable, null);

            var roleTask = CallAsync(bus, focus, AccessibleInterface, "GetRole", null, static (m, _) => m.GetBodyReader().ReadUInt32(), ct);
            var stateTask = CallAsync(bus, focus, AccessibleInterface, "GetState", null,
                static (m, _) => m.GetBodyReader().ReadArrayOfUInt32(), ct);
            var interfacesTask = CallAsync(bus, focus, AccessibleInterface, "GetInterfaces", null,
                static (m, _) => m.GetBodyReader().ReadArrayOfString(), ct);
            await Task.WhenAll(roleTask, stateTask, interfacesTask).ConfigureAwait(false);
            var (role, state, interfaces) = (roleTask.Result, stateTask.Result, interfacesTask.Result);

            if (role.Outcome == CallOutcome.TimedOut || state.Outcome == CallOutcome.TimedOut
                || interfaces.Outcome == CallOutcome.TimedOut)
            {
                return new(AtSpiStatus.Failed, null);
            }
            if (!role.Ok || !state.Ok)
            {
                // The accessible is gone (a closed window): forget it, nothing is known about the focus now.
                ForgetFocus(focus);
                return new(AtSpiStatus.Unavailable, null);
            }
            var states = AtSpiModel.DecodeStates(state.Value);
            if (!AtSpiModel.IsSet(states, AtSpiModel.StateFocused) || AtSpiModel.IsSet(states, AtSpiModel.StateDefunct))
            {
                // A cached focus that no longer has it (a missed event): never read from a stale accessible.
                ForgetFocus(focus);
                return new(AtSpiStatus.Unavailable, null);
            }
            var hasText = interfaces.Ok && interfaces.Value is { } names && Array.IndexOf(names, TextInterface) >= 0;
            return new(AtSpiStatus.Ok, new AtSpiElement(focus, role.Value, states, hasText));
        }
        catch (Exception)
        {
            return new(AtSpiStatus.Failed, null);
        }
    }

    /// <summary>
    /// Whether the first selection range is non-empty, from its offsets only (no text read); null when it cannot be
    /// told (the element has no Text interface, a call failed or timed out).
    /// </summary>
    public static async Task<bool?> HasSelectionAsync(AtSpiElement element, CancellationToken ct)
    {
        try
        {
            if (!element.HasText) return null;
            var bus = await BusAsync().WaitAsync(RequestTimeout, ct).ConfigureAwait(false);
            if (bus is null) return null;
            var count = await SelectionCountAsync(bus, element.Ref, ct).ConfigureAwait(false);
            if (count is null) return null;
            if (count <= 0) return false;
            var range = await SelectionRangeAsync(bus, element.Ref, 0, ct).ConfigureAwait(false);
            return range is null ? null : range.Value.Start != range.Value.End;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The selected text, range by range, and the selection's bounding box in screen pixels (X11 root coordinates).
    /// Null when the element has no Text interface or a required call failed. Not for a password element: the caller
    /// checks <see cref="AtSpiElement.IsPassword"/> first, and this refuses one as well.
    /// </summary>
    public static async Task<AtSpiSelection?> ReadSelectionAsync(AtSpiElement element, CancellationToken ct)
    {
        try
        {
            if (!element.HasText || element.IsPassword) return null;
            var bus = await BusAsync().WaitAsync(RequestTimeout, ct).ConfigureAwait(false);
            if (bus is null) return null;
            var count = await SelectionCountAsync(bus, element.Ref, ct).ConfigureAwait(false);
            if (count is null) return null;
            var texts = new List<string>();
            var rects = new List<Rectangle>();
            var remaining = MaxTextLength;
            long chars = 0;
            var truncated = false;
            var ranges = Math.Min(count.Value, MaxRanges);
            if (count.Value > MaxRanges) truncated = true;
            for (var i = 0; i < ranges; i++)
            {
                if (remaining <= 0)
                {
                    truncated = true;
                    break;
                }
                var raw = await SelectionRangeAsync(bus, element.Ref, i, ct).ConfigureAwait(false);
                if (raw is null) return null;
                if (AtSpiModel.ClampRange(raw.Value.Start, raw.Value.End, remaining) is not { } range) continue;
                var text = await CallAsync(bus, element.Ref, TextInterface, "GetText", static (ref MessageWriter w, (int, int) a) =>
                    {
                        w.WriteInt32(a.Item1);
                        w.WriteInt32(a.Item2);
                    }, range, "ii", static (m, _) => m.GetBodyReader().ReadString(), ct).ConfigureAwait(false);
                if (!text.Ok) return null;
                // Embedded objects hide the selected text in child elements: unreadable here, the copy reads it.
                if (AtSpiModel.HasEmbeddedObjects(text.Value)) return AtSpiSelection.Embedded;
                var cleaned = AtSpiModel.CleanText(text.Value, remaining, out var cut);
                chars += cleaned.Length;
                truncated |= cut || raw.Value.End - raw.Value.Start > remaining;
                remaining -= cleaned.Length;
                texts.Add(cleaned);
                if (await RangeExtentsAsync(bus, element.Ref, range, ct).ConfigureAwait(false) is { } rect) rects.Add(rect);
            }
            return new AtSpiSelection(texts, chars, truncated, rects, count.Value);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The caret character's box in screen pixels (the character at the caret, else the one before it); null when unknown.</summary>
    public static async Task<Rectangle?> ReadCaretAsync(AtSpiElement element, CancellationToken ct)
    {
        try
        {
            if (!element.HasText || element.IsPassword) return null;
            var bus = await BusAsync().WaitAsync(RequestTimeout, ct).ConfigureAwait(false);
            if (bus is null) return null;
            var offset = await CallAsync(bus, element.Ref, PropertiesInterface, "Get", static (ref MessageWriter w, int _) =>
                {
                    w.WriteString(TextInterface);
                    w.WriteString("CaretOffset");
                }, 0, "ss", static (m, _) => m.GetBodyReader().ReadVariantValue().GetInt32(), ct).ConfigureAwait(false);
            if (!offset.Ok || offset.Value < 0) return null;
            foreach (var at in offset.Value > 0 ? new[] { offset.Value, offset.Value - 1 } : new[] { offset.Value })
            {
                var box = await CallAsync(bus, element.Ref, TextInterface, "GetCharacterExtents", static (ref MessageWriter w, int o) =>
                    {
                        w.WriteInt32(o);
                        w.WriteUInt32(ScreenCoords);
                    }, at, "iu", ReadBox, ct).ConfigureAwait(false);
                if (box.Ok && SaneBox(box.Value) is { } rect) return rect;
            }
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>AT-SPI's combo box role: Firefox reports its address field (id urlbar-input) with it, not as an entry.</summary>
    private const uint RoleComboBox = 11;

    /// <summary>The roles a browser's address bar can have (an entry; some toolkits say plain text; Firefox a combo box).</summary>
    private static bool IsAddressBarRole(uint role) => role is AtSpiModel.RoleEntry or AtSpiModel.RoleText or RoleComboBox;

    /// <summary>Roles whose subtree is page content (document frames and their kinds): never searched for the address bar.</summary>
    private static bool IsDocumentRole(uint role) => role is 82 or (>= 92 and <= 96);

    /// <summary>
    /// The text of the address bar in the application that has the focused accessible: a bounded breadth-first walk from
    /// the application's root (at most <paramref name="maxNodes"/> accessibles, <paramref name="maxDepth"/> levels, page
    /// documents skipped) for an entry that <paramref name="isAddressBar"/> accepts from its object attributes and name.
    /// The text is untrusted and private: the caller extracts what it needs and never logs it. Null when there is no
    /// a11y bus, no focus, no such entry, or nothing answered in time.
    /// </summary>
    public static async Task<string?> ReadAddressBarAsync(
        Func<IReadOnlyDictionary<string, string>, string, bool> isAddressBar, int maxNodes, int maxDepth, CancellationToken ct)
    {
        try
        {
            var bus = await BusAsync().WaitAsync(RequestTimeout, ct).ConfigureAwait(false);
            if (bus is null || s_focus is not { } focus)
            {
                ProbeUrlBar(bus is not null, false, 0, false);
                return null;
            }
            var root = new AccessibleRef(focus.Bus, "/org/a11y/atspi/accessible/root");
            var queue = new Queue<(AccessibleRef Ref, int Depth)>();
            queue.Enqueue((root, 0));
            var visited = 0;
            while (queue.Count > 0 && visited < maxNodes)
            {
                ct.ThrowIfCancellationRequested();
                var (node, depth) = queue.Dequeue();
                visited++;
                var role = await CallAsync(bus, node, AccessibleInterface, "GetRole", null,
                    static (m, _) => m.GetBodyReader().ReadUInt32(), ct).ConfigureAwait(false);
                if (!role.Ok) continue;
                if (IsAddressBarRole(role.Value))
                {
                    if (await ReadIfAddressBarAsync(bus, node, isAddressBar, ct).ConfigureAwait(false) is { } text)
                    {
                        ProbeUrlBar(true, true, visited, true);
                        return text;
                    }
                    // An entry or plain text is a leaf; a combo box that is not the address bar may hold one.
                    if (role.Value != RoleComboBox) continue;
                }
                if (depth >= maxDepth || IsDocumentRole(role.Value)) continue;
                var children = await CallAsync(bus, node, AccessibleInterface, "GetChildren", null, static (m, _) =>
                {
                    var reader = m.GetBodyReader();
                    var list = new List<AccessibleRef>();
                    var array = reader.ReadArrayStart(DBusType.Struct);
                    while (reader.HasNext(array) && list.Count < 512)
                    {
                        reader.AlignStruct();
                        var bus = reader.ReadString();
                        list.Add(new AccessibleRef(bus, reader.ReadObjectPathAsString()));
                    }
                    return list;
                }, ct).ConfigureAwait(false);
                if (!children.Ok || children.Value is not { } found) continue;
                foreach (var child in found) queue.Enqueue((child, depth + 1));
            }
            ProbeUrlBar(true, true, visited, false);
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>DEBUG-only numbers of an address-bar walk (never the address): whether a focus was known and how far the walk got.</summary>
    [System.Diagnostics.Conditional("DEBUG")]
    private static void ProbeUrlBar(bool bus, bool focus, int visited, bool found)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            PopGuy.Linux.Core.Diagnostics.ProbeLog.Write("browser", new Dictionary<string, object?>
            {
                ["event"] = "urlbar", ["bus"] = bus, ["focus"] = focus, ["visited"] = visited, ["found"] = found,
            });
        }
        catch (Exception)
        {
            // A probe never breaks the read.
        }
    }

    private static async Task<string?> ReadIfAddressBarAsync(
        DBusConnection bus, AccessibleRef node, Func<IReadOnlyDictionary<string, string>, string, bool> isAddressBar, CancellationToken ct)
    {
        var attributes = await CallAsync(bus, node, AccessibleInterface, "GetAttributes", null,
            static (m, _) =>
            {
                // a{ss}: capped, as the walk's other lists.
                var reader = m.GetBodyReader();
                var map = new Dictionary<string, string>();
                var array = reader.ReadArrayStart(DBusType.DictEntry);
                while (reader.HasNext(array) && map.Count < 64)
                {
                    reader.AlignStruct();
                    var key = reader.ReadString();
                    map[key] = reader.ReadString();
                }
                return map;
            }, ct).ConfigureAwait(false);
        var name = await CallAsync(bus, node, PropertiesInterface, "Get", static (ref MessageWriter w, int _) =>
            {
                w.WriteString(AccessibleInterface);
                w.WriteString("Name");
            }, 0, "ss", static (m, _) => m.GetBodyReader().ReadVariantValue().GetString(), ct).ConfigureAwait(false);
        IReadOnlyDictionary<string, string> attributeMap = attributes.Ok && attributes.Value is { } map ? map : new Dictionary<string, string>();
        if (!isAddressBar(attributeMap, name.Ok ? name.Value ?? "" : "")) return null;
        var text = await CallAsync(bus, node, TextInterface, "GetText", static (ref MessageWriter w, (int, int) a) =>
            {
                w.WriteInt32(a.Item1);
                w.WriteInt32(a.Item2);
            }, (0, -1), "ii", static (m, _) => m.GetBodyReader().ReadString(), ct).ConfigureAwait(false);
        // End offset -1 reads to the end: Firefox answers an empty string when the end lies past the text's length.
        return text.Ok && text.Value is { Length: <= MaxAddressChars } value ? value : null;
    }

    /// <summary>The longest address read from an address bar; anything longer has no host a person could mean.</summary>
    private const int MaxAddressChars = 2048;

    private static async Task<int?> SelectionCountAsync(DBusConnection bus, AccessibleRef element, CancellationToken ct)
    {
        var count = await CallAsync(bus, element, TextInterface, "GetNSelections", null,
            static (m, _) => m.GetBodyReader().ReadInt32(), ct).ConfigureAwait(false);
        return count.Ok ? Math.Max(count.Value, 0) : null;
    }

    private static async Task<(int Start, int End)?> SelectionRangeAsync(
        DBusConnection bus, AccessibleRef element, int index, CancellationToken ct)
    {
        // GetSelection(i) returns two flat int32 (start, end), not a struct.
        var range = await CallAsync(bus, element, TextInterface, "GetSelection", static (ref MessageWriter w, int n) => w.WriteInt32(n),
            index, "i", static (m, _) =>
            {
                var reader = m.GetBodyReader();
                var start = reader.ReadInt32();
                return (Start: start, End: reader.ReadInt32());
            }, ct).ConfigureAwait(false);
        return range.Ok ? range.Value : null;
    }

    private static async Task<Rectangle?> RangeExtentsAsync(
        DBusConnection bus, AccessibleRef element, (int Start, int End) range, CancellationToken ct)
    {
        // GetRangeExtents(start, end, coordType) returns four flat int32 (x, y, width, height).
        var box = await CallAsync(bus, element, TextInterface, "GetRangeExtents", static (ref MessageWriter w, (int Start, int End) r) =>
            {
                w.WriteInt32(r.Start);
                w.WriteInt32(r.End);
                w.WriteUInt32(ScreenCoords);
            }, range, "iiu", ReadBox, ct).ConfigureAwait(false);
        return box.Ok ? SaneBox(box.Value) : null;
    }

    private static (int X, int Y, int W, int H) ReadBox(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        var x = reader.ReadInt32();
        var y = reader.ReadInt32();
        var w = reader.ReadInt32();
        return (x, y, w, reader.ReadInt32());
    }

    /// <summary>A box with a positive size and coordinates in a plausible range; a toolkit that cannot say sends zeros or -1.</summary>
    private static Rectangle? SaneBox((int X, int Y, int W, int H) box) =>
        box.W > 0 && box.H > 0 && box.W < 100_000 && box.H < 100_000 && Math.Abs(box.X) < 1_000_000 && Math.Abs(box.Y) < 1_000_000
            ? new Rectangle(box.X, box.Y, box.W, box.H)
            : null;

    private static Task<CallResult<T>> CallAsync<T>(
        DBusConnection bus, AccessibleRef target, string iface, string member, DBus.MessageBody? body,
        MessageValueReader<T> reader, CancellationToken ct) =>
        DBus.CallAsync(bus, (ref MessageWriter writer) =>
        {
            writer.WriteMethodCallHeader(target.Bus, target.Path, iface, member, "", MessageFlags.None);
            body?.Invoke(ref writer);
        }, reader, RequestTimeout, ct);

    private static Task<CallResult<T>> CallAsync<T, TArg>(
        DBusConnection bus, AccessibleRef target, string iface, string member, WriteArgs<TArg> write, TArg arg, string signature,
        MessageValueReader<T> reader, CancellationToken ct) =>
        DBus.CallAsync(bus, (ref MessageWriter writer) =>
        {
            writer.WriteMethodCallHeader(target.Bus, target.Path, iface, member, signature, MessageFlags.None);
            write(ref writer, arg);
        }, reader, RequestTimeout, ct);

    private delegate void WriteArgs<TArg>(ref MessageWriter writer, TArg arg);

    // --- connection and focus tracking ---

    private static Task<DBusConnection?> BusAsync()
    {
        lock (s_lock)
        {
            if (s_bus is { IsCompleted: true } done && done.Result is null && Environment.TickCount64 >= Interlocked.Read(ref s_retryAtTicks))
            {
                s_bus = null;
            }
            return s_bus ??= Task.Run(StartAsync);
        }
    }

    private static async Task<DBusConnection?> StartAsync()
    {
        DBusConnection? bus = null;
        try
        {
            var session = await DBus.SessionAsync().ConfigureAwait(false);
            if (session is null) return Fail(null);
            var address = await DBus.CallAsync(session, static (ref MessageWriter w) =>
                    w.WriteMethodCallHeader("org.a11y.Bus", "/org/a11y/bus", "org.a11y.Bus", "GetAddress", "", MessageFlags.None),
                static (m, _) => m.GetBodyReader().ReadString(), RequestTimeout, CancellationToken.None).ConfigureAwait(false);
            if (!address.Ok || string.IsNullOrEmpty(address.Value)) return Fail(null);
            bus = await DBus.ConnectAsync(address.Value).ConfigureAwait(false);
            if (bus is null) return Fail(null);

            // Focus changes of every application: the "focused" state-changed signals (arg0 filters on the state name),
            // and window activation. Signals are broadcast: no eavesdropping, only these matches.
            await bus.AddMatchAsync(new MatchRule
            {
                Type = MessageType.Signal, Interface = "org.a11y.atspi.Event.Object", Member = "StateChanged", Arg0 = "focused",
            }, ReadEvent, OnEvent, false, ObserverFlags.EmitOnConnectionClosed).ConfigureAwait(false);
            await bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Interface = "org.a11y.atspi.Event.Window" },
                ReadEvent, OnEvent, false, ObserverFlags.EmitOnConnectionClosed).ConfigureAwait(false);
            await RegisterEventsAsync(bus).ConfigureAwait(false);
            return bus;
        }
        catch (Exception)
        {
            bus?.Dispose();
            return Fail(null);
        }
    }

    /// <summary>
    /// Tells the registry we listen, so toolkits that only emit to listeners send these events: RegisterEvent(event,
    /// properties, app bus name) in at-spi2-core 2.46 and later, RegisterEvent(event) before it. Best effort.
    /// </summary>
    private static async Task RegisterEventsAsync(DBusConnection bus)
    {
        foreach (var name in new[] { "object:state-changed:focused", "window:activate", "window:deactivate" })
        {
            var modern = await DBus.CallAsync(bus, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(Registry, RegistryPath, Registry, "RegisterEvent", "sass", MessageFlags.None);
                w.WriteString(name);
                w.WriteArray(Array.Empty<string>());
                w.WriteString("");
            }, static (_, _) => true, RequestTimeout, CancellationToken.None).ConfigureAwait(false);
            if (modern.Ok) continue;
            await DBus.CallAsync(bus, (ref MessageWriter w) =>
            {
                w.WriteMethodCallHeader(Registry, RegistryPath, Registry, "RegisterEvent", "s", MessageFlags.None);
                w.WriteString(name);
            }, static (_, _) => true, RequestTimeout, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static DBusConnection? Fail(DBusConnection? value)
    {
        Interlocked.Exchange(ref s_retryAtTicks, Environment.TickCount64 + (long)RetryAfter.TotalMilliseconds);
        return value;
    }

    /// <summary>Reads the first fields of an event body (string, int32 detail1, ...) and the message's routing fields.</summary>
    private static AtSpiEvent ReadEvent(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        reader.ReadString();
        var detail1 = reader.ReadInt32();
        return new(message.SenderIsSet ? message.SenderAsString! : "", message.PathIsSet ? message.PathAsString! : "",
            message.MemberIsSet ? message.MemberAsString! : "", detail1);
    }

    private static void OnEvent(Notification<AtSpiEvent> notification)
    {
        try
        {
            if (!notification.HasValue)
            {
                // The connection closed or the reader failed: start over at the next read.
                lock (s_lock)
                {
                    s_bus = null;
                }
                s_focus = null;
                s_lastFocus.Clear();
                return;
            }
            var e = notification.Value;
            if (e.Sender.Length == 0 || e.Path.Length == 0) return;
            var current = s_focus;
            // GTK 3 names the window events Activate/Deactivate, GTK 4 activate/deactivate. An activation never clears the
            // focus: GNOME Shell activates its own window right after a closed menu hands the focus back to the app (whose
            // focused event came first). A stale focus is caught by the focused-state check before every read.
            switch (e.Member.ToLowerInvariant())
            {
                case "statechanged" when e.Detail1 != 0:
                    var focused = new AccessibleRef(e.Sender, e.Path);
                    s_focus = focused;
                    if (s_lastFocus.Count >= MaxRemembered) s_lastFocus.Clear();
                    s_lastFocus[e.Sender] = focused;
                    break;
                case "statechanged":
                    if (current is not null && current.Bus == e.Sender && current.Path == e.Path)
                    {
                        Interlocked.Exchange(ref s_focusLostAt, Environment.TickCount64);
                        s_focus = null;
                    }
                    break;
                case "deactivate":
                    if (current is not null && current.Bus == e.Sender)
                    {
                        Interlocked.Exchange(ref s_focusLostAt, Environment.TickCount64);
                        s_focus = null;
                    }
                    break;
                case "activate":
                    if (current is null && s_lastFocus.TryGetValue(e.Sender, out var remembered)) s_focus = remembered;
                    break;
            }
        }
        catch (Exception)
        {
            // A callback never throws into the connection's reader.
        }
    }

    /// <summary>The focus that comes back within <see cref="FocusBounce"/> of one lost by its own event; null otherwise.</summary>
    private static async Task<AccessibleRef?> WaitFocusBounceAsync(CancellationToken ct)
    {
        var until = Interlocked.Read(ref s_focusLostAt) + (long)FocusBounce.TotalMilliseconds;
        while (Environment.TickCount64 < until)
        {
            await Task.Delay(15, ct).ConfigureAwait(false);
            if (s_focus is { } back) return back;
        }
        return s_focus;
    }

    private static void ForgetFocus(AccessibleRef seen)
    {
        // Only the entry that was seen: a newer focus event may already have replaced it.
        if (ReferenceEquals(s_focus, seen)) s_focus = null;
        s_lastFocus.TryRemove(new KeyValuePair<string, AccessibleRef>(seen.Bus, seen));
    }
}
