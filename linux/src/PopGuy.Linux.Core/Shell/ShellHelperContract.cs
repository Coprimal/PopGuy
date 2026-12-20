using System.Text;
using System.Text.Json;

namespace PopGuy.Linux.Core.Shell;

/// <summary>A request the app sends to the shell helper.</summary>
public enum ShellHelperMethod
{
    /// <summary>The pointer position (logical px) and monitor.</summary>
    GetPointer,
    /// <summary>The focused window: id, pid, WM class.</summary>
    GetFocusedWindow,
    /// <summary>The PRIMARY selection text, or <c>tooLarge</c>.</summary>
    ReadPrimary,
    /// <summary>Injects one of the three <see cref="ShellKey"/> chords into the focused window.</summary>
    SendKeys,
}

/// <summary>
/// The helper's key allowlist: exactly these three chords, nothing else (user decision 2026-12-18). Deliberately
/// separate from <c>KeyChord</c> (no Enter, no Shift+Insert, no text).
/// </summary>
public enum ShellKey
{
    /// <summary>Wire name <c>ctrl+c</c>.</summary>
    CtrlC,
    /// <summary>Wire name <c>ctrl+v</c>.</summary>
    CtrlV,
    /// <summary>Wire name <c>ctrl+shift+v</c>.</summary>
    CtrlShiftV,
}

/// <summary>A mouse button in a button signal.</summary>
public enum ShellButton
{
    Left,
    Right,
    Middle,
}

/// <summary>An error line's code; <c>Unknown</c> for a code this app does not know yet.</summary>
public enum ShellHelperError
{
    Unknown,
    AccessDenied,
    BadRequest,
    UnknownMethod,
    KeyNotAllowed,
    Failed,
}

/// <summary>The focused window as the helper describes it. <paramref name="WmClass"/> is sanitized (no control
/// characters, at most <see cref="ShellHelperContract.MaxWmClassLength"/> chars); <paramref name="Pid"/> is 0 when unknown.</summary>
public sealed record ShellWindow(ulong Id, int Pid, string WmClass);

/// <summary>The pointer in logical pixels.</summary>
public sealed record ShellPointer(int X, int Y, int Monitor);

/// <summary>One line from the helper. <c>T</c> values are the helper's CLOCK_MONOTONIC time in microseconds.</summary>
public abstract record ShellHelperMessage;

/// <summary>The first line once the helper accepted the app.</summary>
public sealed record ShellHello(int Version, long T) : ShellHelperMessage;

/// <summary>An error line (<paramref name="Id"/> null when the request id was unreadable, and for <c>AccessDenied</c>).</summary>
public sealed record ShellErrorReply(long? Id, ShellHelperError Error) : ShellHelperMessage;

/// <summary>Reply to GetPointer.</summary>
public sealed record ShellPointerReply(long Id, ShellPointer Pointer, long T) : ShellHelperMessage;

/// <summary>Reply to GetFocusedWindow (<paramref name="Window"/> null when nothing is focused).</summary>
public sealed record ShellFocusedWindowReply(long Id, ShellWindow? Window, long T) : ShellHelperMessage;

/// <summary>Reply to ReadPrimary: <paramref name="Text"/> (possibly empty) with TooLarge false, or null text with TooLarge true.</summary>
public sealed record ShellReadPrimaryReply(long Id, string? Text, bool TooLarge, long T) : ShellHelperMessage;

/// <summary>Reply to SendKeys (the keys were injected).</summary>
public sealed record ShellSendKeysReply(long Id, long T) : ShellHelperMessage;

/// <summary>A button went down anywhere on the desktop.</summary>
public sealed record ShellButtonPressed(ShellButton Button, int X, int Y, long T) : ShellHelperMessage;

/// <summary>A button was released anywhere on the desktop.</summary>
public sealed record ShellButtonReleased(ShellButton Button, int X, int Y, long T) : ShellHelperMessage;

/// <summary>The PRIMARY selection owner changed; <paramref name="ButtonDown"/> is the button state at that moment.</summary>
public sealed record ShellPrimaryOwnerChanged(bool HasOwner, bool ButtonDown, long T) : ShellHelperMessage;

/// <summary>The CLIPBOARD selection owner changed.</summary>
public sealed record ShellClipboardOwnerChanged(bool HasOwner, bool ButtonDown, long T) : ShellHelperMessage;

/// <summary>The focused window changed (<paramref name="Window"/> null when nothing is focused).</summary>
public sealed record ShellFocusChanged(ShellWindow? Window, long T) : ShellHelperMessage;

/// <summary>A line that is not one of the above: malformed, oversize, or of a shape this app does not know.</summary>
public sealed record ShellParseFailure(string Reason) : ShellHelperMessage;

/// <summary>The decode of one request line (helper side, also used by tests and fake helpers).</summary>
public abstract record ShellRequestParse;

/// <summary>A valid request. <paramref name="Key"/> is set only for SendKeys.</summary>
public sealed record ShellRequest(long Id, ShellHelperMethod Method, ShellKey? Key) : ShellRequestParse;

/// <summary>A request to answer with <see cref="ShellHelperContract.ErrorLine"/> (<paramref name="Id"/> null when unreadable).</summary>
public sealed record ShellRequestRejected(long? Id, ShellHelperError Error) : ShellRequestParse;

/// <summary>
/// The wire contract between PopGuy and the GNOME Shell helper extension: newline-delimited JSON over a unix socket,
/// protocol version 1, at most <see cref="MaxLineBytes"/> per line on both sides. All names live here as strings and are
/// mirrored by the extension. Every line from the peer is untrusted: decoders never throw.
/// </summary>
public static class ShellHelperContract
{
    /// <summary>The protocol version (the hello's <c>version</c>).</summary>
    public const int ProtocolVersion = 1;

    /// <summary>The longest line, in UTF-8 bytes without its newline, both directions.</summary>
    public const int MaxLineBytes = 64 * 1024;

    /// <summary>The longest PRIMARY text (UTF-8 bytes) the helper sends. 10 KiB: even if every byte is a control
    /// character escaped to six bytes, the reply stays under <see cref="MaxLineBytes"/>. Larger gives tooLarge.</summary>
    public const int MaxPrimaryTextBytes = 10 * 1024;

    /// <summary>WM class strings are cut to this many UTF-16 chars.</summary>
    public const int MaxWmClassLength = 256;

    /// <summary>The hello's <c>hello</c> value.</summary>
    public const string HelloName = "PopGuy helper";

    /// <summary>The signal names, in wire form.</summary>
    public static readonly IReadOnlyList<string> SignalNames =
        ["ButtonPressed", "ButtonReleased", "PrimaryOwnerChanged", "ClipboardOwnerChanged", "FocusChanged"];

    /// <summary>The only key names the helper accepts, in wire form (exact, lower case).</summary>
    public static readonly IReadOnlyList<string> KeyNames = ["ctrl+c", "ctrl+v", "ctrl+shift+v"];

    /// <summary>The wire name of a method.</summary>
    public static string MethodName(ShellHelperMethod m) => m switch
    {
        ShellHelperMethod.GetPointer => "GetPointer",
        ShellHelperMethod.GetFocusedWindow => "GetFocusedWindow",
        ShellHelperMethod.ReadPrimary => "ReadPrimary",
        ShellHelperMethod.SendKeys => "SendKeys",
        _ => throw new ArgumentOutOfRangeException(nameof(m)),
    };

    /// <summary>The wire name of a key.</summary>
    public static string KeyName(ShellKey k) => k switch
    {
        ShellKey.CtrlC => "ctrl+c",
        ShellKey.CtrlV => "ctrl+v",
        ShellKey.CtrlShiftV => "ctrl+shift+v",
        _ => throw new ArgumentOutOfRangeException(nameof(k)),
    };

    /// <summary>Maps a wire key name to a key: ordinal and exact, so empty, other case, padding or a CR/LF suffix fail.</summary>
    public static bool TryParseKey(string? name, out ShellKey key)
    {
        switch (name)
        {
            case "ctrl+c": key = ShellKey.CtrlC; return true;
            case "ctrl+v": key = ShellKey.CtrlV; return true;
            case "ctrl+shift+v": key = ShellKey.CtrlShiftV; return true;
            default: key = default; return false;
        }
    }

    /// <summary>The wire name of an error code.</summary>
    public static string ErrorName(ShellHelperError e) => e switch
    {
        ShellHelperError.AccessDenied => "AccessDenied",
        ShellHelperError.BadRequest => "BadRequest",
        ShellHelperError.UnknownMethod => "UnknownMethod",
        ShellHelperError.KeyNotAllowed => "KeyNotAllowed",
        ShellHelperError.Failed => "Failed",
        _ => throw new ArgumentOutOfRangeException(nameof(e)),
    };

    /// <summary>
    /// Whether the socket's server is gnome-shell: the server's <c>SO_PEERCRED</c> pid equals the pid owning
    /// <c>org.gnome.Shell</c> on the session bus. A pid of 0 or less (a failed lookup) never matches.
    /// </summary>
    public static bool IsTrustedServer(long socketPeerPid, long shellOwnerPid) =>
        socketPeerPid > 0 && socketPeerPid == shellOwnerPid;

    // ---- app side: encode requests, decode helper lines ----

    /// <summary>The request line for a key-less method, newline included. SendKeys needs <see cref="Request(long, ShellKey)"/>.</summary>
    public static string Request(long id, ShellHelperMethod method)
    {
        if (method == ShellHelperMethod.SendKeys) throw new ArgumentException("SendKeys needs a key", nameof(method));
        return Write(w =>
        {
            w.WriteNumber("id", id);
            w.WriteString("method", MethodName(method));
        });
    }

    /// <summary>The SendKeys request line for one of the three allowed keys, newline included.</summary>
    public static string Request(long id, ShellKey key) => Write(w =>
    {
        w.WriteNumber("id", id);
        w.WriteString("method", MethodName(ShellHelperMethod.SendKeys));
        w.WriteString("key", KeyName(key));
    });

    /// <summary>Parses one helper line (UTF-8, newline optional). Never throws; unknown fields are ignored.</summary>
    public static ShellHelperMessage Parse(ReadOnlyMemory<byte> line)
    {
        if (line.Length > MaxLineBytes) return new ShellParseFailure("line too long");
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new ShellParseFailure("not an object");
            return ParseObject(root) ?? new ShellParseFailure("unexpected shape");
        }
        catch (Exception e) // JsonException or a wrong-kind read: a bad line must never end the reader loop
        {
            return new ShellParseFailure(e.GetType().Name);
        }
    }

    private static ShellHelperMessage? ParseObject(JsonElement o)
    {
        if (o.TryGetProperty("signal", out var signal))
            return signal.ValueKind == JsonValueKind.String ? ParseSignal(signal.GetString(), o) : null;
        if (o.TryGetProperty("hello", out var hello))
            return hello.ValueKind == JsonValueKind.String && Int(o, "version") is { } version && Long(o, "t") is { } helloT
                ? new ShellHello(version, helloT)
                : null;
        if (o.TryGetProperty("error", out var error))
            return error.ValueKind == JsonValueKind.String && OptionalId(o, out var errorId)
                ? new ShellErrorReply(errorId, ErrorCode(error.GetString()))
                : null;
        if (o.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && Long(o, "id") is { } id && Long(o, "t") is { } t)
            return ParseResult(id, result, t);
        return null;
    }

    private static ShellHelperMessage? ParseResult(long id, JsonElement r, long t)
    {
        if (r.TryGetProperty("tooLarge", out var tooLarge))
            return tooLarge.ValueKind == JsonValueKind.True && !r.TryGetProperty("text", out _)
                ? new ShellReadPrimaryReply(id, null, true, t)
                : null;
        if (r.TryGetProperty("text", out var text))
            return text.ValueKind == JsonValueKind.String ? new ShellReadPrimaryReply(id, text.GetString(), false, t) : null;
        if (r.TryGetProperty("window", out var window))
        {
            if (window.ValueKind == JsonValueKind.Null) return new ShellFocusedWindowReply(id, null, t);
            return Window(window) is { } w ? new ShellFocusedWindowReply(id, w, t) : null;
        }
        if (Int(r, "x") is { } x && Int(r, "y") is { } y && Int(r, "monitor") is { } monitor)
            return new ShellPointerReply(id, new ShellPointer(x, y, monitor), t);
        // SendKeys succeeded: an empty result object.
        if (!r.EnumerateObject().MoveNext()) return new ShellSendKeysReply(id, t);
        return null;
    }

    private static ShellHelperMessage? ParseSignal(string? signal, JsonElement o)
    {
        if (Long(o, "t") is not { } t) return null;
        switch (signal)
        {
            case "ButtonPressed" or "ButtonReleased":
                if (Button(o) is not { } button || Int(o, "x") is not { } x || Int(o, "y") is not { } y) return null;
                return signal == "ButtonPressed" ? new ShellButtonPressed(button, x, y, t) : new ShellButtonReleased(button, x, y, t);
            case "PrimaryOwnerChanged" or "ClipboardOwnerChanged":
                if (Bool(o, "hasOwner") is not { } hasOwner || Bool(o, "buttonDown") is not { } down) return null;
                return signal == "PrimaryOwnerChanged"
                    ? new ShellPrimaryOwnerChanged(hasOwner, down, t)
                    : new ShellClipboardOwnerChanged(hasOwner, down, t);
            case "FocusChanged":
                if (!o.TryGetProperty("window", out var window)) return null;
                if (window.ValueKind == JsonValueKind.Null) return new ShellFocusChanged(null, t);
                return Window(window) is { } w ? new ShellFocusChanged(w, t) : null;
            default:
                return null;
        }
    }

    private static ShellWindow? Window(JsonElement w)
    {
        if (w.ValueKind != JsonValueKind.Object) return null;
        if (Long(w, "id") is not { } id || id < 0 || Int(w, "pid") is not { } pid) return null;
        if (!w.TryGetProperty("wmClass", out var cls) || cls.ValueKind != JsonValueKind.String) return null;
        return new ShellWindow((ulong)id, pid, Sanitize(cls.GetString() ?? ""));
    }

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder(Math.Min(s.Length, MaxWmClassLength));
        foreach (var c in s)
        {
            if (sb.Length >= MaxWmClassLength) break;
            if (!char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    private static ShellButton? Button(JsonElement o) =>
        o.TryGetProperty("button", out var b) && b.ValueKind == JsonValueKind.String
            ? b.GetString() switch
            {
                "left" => ShellButton.Left,
                "right" => ShellButton.Right,
                "middle" => ShellButton.Middle,
                _ => null,
            }
            : null;

    private static ShellHelperError ErrorCode(string? name) => name switch
    {
        "AccessDenied" => ShellHelperError.AccessDenied,
        "BadRequest" => ShellHelperError.BadRequest,
        "UnknownMethod" => ShellHelperError.UnknownMethod,
        "KeyNotAllowed" => ShellHelperError.KeyNotAllowed,
        "Failed" => ShellHelperError.Failed,
        _ => ShellHelperError.Unknown,
    };

    private static bool OptionalId(JsonElement o, out long? id)
    {
        id = null;
        if (!o.TryGetProperty("id", out var p) || p.ValueKind == JsonValueKind.Null) return true;
        id = Long(o, "id");
        return id is not null;
    }

    private static long? Long(JsonElement o, string name) =>
        o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : null;

    private static int? Int(JsonElement o, string name) =>
        o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;

    private static bool? Bool(JsonElement o, string name) =>
        o.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;

    // ---- helper side (fake helpers, tests, and the extension's mirror): decode requests, encode replies ----

    /// <summary>
    /// Decodes one request line. Never throws. SendKeys accepts only the three <see cref="KeyNames"/>, exact; any other
    /// or missing key is <see cref="ShellHelperError.KeyNotAllowed"/>; a method outside the four is UnknownMethod.
    /// Fields other than id, method and key are ignored and never carried (no text ever reaches a key injection).
    /// </summary>
    public static ShellRequestParse ParseRequest(ReadOnlyMemory<byte> line)
    {
        if (line.Length > MaxLineBytes) return new ShellRequestRejected(null, ShellHelperError.BadRequest);
        try
        {
            using var doc = JsonDocument.Parse(line);
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object) return new ShellRequestRejected(null, ShellHelperError.BadRequest);
            var id = Long(o, "id");
            if (id is null || !o.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String)
                return new ShellRequestRejected(id, ShellHelperError.BadRequest);
            switch (m.GetString())
            {
                case "GetPointer": return new ShellRequest(id.Value, ShellHelperMethod.GetPointer, null);
                case "GetFocusedWindow": return new ShellRequest(id.Value, ShellHelperMethod.GetFocusedWindow, null);
                case "ReadPrimary": return new ShellRequest(id.Value, ShellHelperMethod.ReadPrimary, null);
                case "SendKeys":
                    var name = o.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                    return TryParseKey(name, out var key)
                        ? new ShellRequest(id.Value, ShellHelperMethod.SendKeys, key)
                        : new ShellRequestRejected(id, ShellHelperError.KeyNotAllowed);
                default: return new ShellRequestRejected(id, ShellHelperError.UnknownMethod);
            }
        }
        catch (Exception)
        {
            return new ShellRequestRejected(null, ShellHelperError.BadRequest);
        }
    }

    /// <summary>The hello line.</summary>
    public static string HelloLine(long t) => Write(w =>
    {
        w.WriteString("hello", HelloName);
        w.WriteNumber("version", ProtocolVersion);
        w.WriteNumber("t", t);
    });

    /// <summary>An error line; <paramref name="id"/> null writes <c>"id":null</c> (except for AccessDenied, which has no id).</summary>
    public static string ErrorLine(long? id, ShellHelperError error) => Write(w =>
    {
        if (error != ShellHelperError.AccessDenied)
        {
            if (id is { } v) w.WriteNumber("id", v); else w.WriteNull("id");
        }
        w.WriteString("error", ErrorName(error));
    });

    /// <summary>The ReadPrimary reply: the text, or tooLarge when it is over <see cref="MaxPrimaryTextBytes"/> UTF-8 bytes.</summary>
    public static string PrimaryReplyLine(long id, string text, long t) =>
        Encoding.UTF8.GetByteCount(text) > MaxPrimaryTextBytes ? PrimaryTooLargeLine(id, t) : PrimaryTextLine(id, text, t);

    /// <summary>A ReadPrimary reply with text (the caller guarantees the cap; prefer <see cref="PrimaryReplyLine"/>).</summary>
    public static string PrimaryTextLine(long id, string text, long t) => Reply(id, t, w => w.WriteString("text", text));

    /// <summary>A ReadPrimary reply for a selection over the cap: <c>tooLarge</c> and no text.</summary>
    public static string PrimaryTooLargeLine(long id, long t) => Reply(id, t, w => w.WriteBoolean("tooLarge", true));

    private static string Reply(long id, long t, Action<Utf8JsonWriter> result) => Write(w =>
    {
        w.WriteNumber("id", id);
        w.WritePropertyName("result");
        w.WriteStartObject();
        result(w);
        w.WriteEndObject();
        w.WriteNumber("t", t);
    });

    // Relaxed escaping keeps "+" and quotes readable (\" not \u0022); control characters are still \u00XX.
    private static readonly JsonWriterOptions WriterOptions =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Write(Action<Utf8JsonWriter> body)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan) + "\n";
    }
}
