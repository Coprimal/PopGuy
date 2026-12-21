using PopGuy.Core.Text;

namespace PopGuy.Linux.Core.Capture;

/// <summary>
/// Pure AT-SPI decoding and sanitizing, kept apart from the D-Bus code so it is tested on any OS: the state set bits,
/// the role numbers PopGuy cares about, and the clamping and cleaning of what an application returns (an application
/// is untrusted: its offsets, text and counts can be anything).
/// </summary>
public static class AtSpiModel
{
    /// <summary>AtspiStateType values (the bit index in the 64-bit state set).</summary>
    public const int StateEditable = 7;
    public const int StateFocused = 12;
    public const int StateMultiLine = 17;
    public const int StateSingleLine = 26;
    public const int StateDefunct = 6;
    public const int StateReadOnly = 43;

    /// <summary>AtspiRole values.</summary>
    public const uint RolePasswordText = 40;
    public const uint RoleTerminal = 60;
    public const uint RoleText = 61;
    public const uint RoleEntry = 79;

    /// <summary>The Text interface name, as listed by Accessible.GetInterfaces.</summary>
    public const string TextInterface = "org.a11y.atspi.Text";

    /// <summary>
    /// Joins the two 32-bit words of Accessible.GetState (word 0 = states 0..31, word 1 = states 32..63) into one set;
    /// a reply with fewer than two words (a broken app) counts the missing ones as empty.
    /// </summary>
    public static ulong DecodeStates(IReadOnlyList<uint>? words)
    {
        if (words is null || words.Count == 0) return 0;
        var low = words[0];
        var high = words.Count > 1 ? words[1] : 0u;
        return ((ulong)high << 32) | low;
    }

    public static bool IsSet(ulong states, int state) => state is >= 0 and < 64 && (states & (1UL << state)) != 0;

    /// <summary>
    /// The element takes typing: the EDITABLE state, and not READ_ONLY (GTK and Qt set EDITABLE only on editable
    /// widgets; the read-only state guards a toolkit that sets both).
    /// </summary>
    public static bool IsEditable(ulong states) => IsSet(states, StateEditable) && !IsSet(states, StateReadOnly);

    public static bool IsPassword(uint role) => role == RolePasswordText;

    /// <summary>A short role label for the focused-element hint (never the element's name or text).</summary>
    public static string RoleLabel(uint role) => role switch
    {
        RolePasswordText => "password",
        RoleTerminal => "terminal",
        RoleText => "text",
        RoleEntry => "entry",
        _ => "role" + role.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// The text range to ask for from a selection (start, end) the application reported: ordered, negative offsets
    /// refused (null), and cut to <paramref name="budget"/> + 1 characters (one more than the budget tells a selection
    /// of exactly the budget from a longer one). Null for an empty or invalid range.
    /// </summary>
    public static (int Start, int End)? ClampRange(int start, int end, int budget)
    {
        if (budget <= 0 || start < 0 || end < 0) return null;
        if (start > end) (start, end) = (end, start);
        if (start == end) return null;
        var limit = (long)start + budget + 1;
        return (start, (int)Math.Min(end, Math.Min(limit, int.MaxValue)));
    }

    /// <summary>
    /// Whether a Text interface's text stands in for child objects (U+FFFC, the embedded-object character): a browser
    /// document reports each paragraph or link inside it that way, so the text is not what the user selected.
    /// </summary>
    public static bool HasEmbeddedObjects(string? text) => text?.Contains('\uFFFC') == true;

    /// <summary>
    /// An application's text made safe to hand on: control characters other than new line and tab are dropped (an
    /// embedded NUL or escape must not reach a provider or the paste), line breaks become "\n", and the result is cut
    /// to <paramref name="maxLength"/> UTF-16 units without splitting a surrogate pair.
    /// </summary>
    public static string CleanText(string? text, int maxLength, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(text)) return "";
        var cleaned = text.Any(static c => char.IsControl(c) && c is not ('\n' or '\t' or '\r')) ? StripControls(text) : text;
        cleaned = LineEndings.ToLf(cleaned);
        if (cleaned.Length > maxLength)
        {
            truncated = true;
            var cut = maxLength;
            if (cut > 0 && char.IsHighSurrogate(cleaned[cut - 1])) cut--;
            cleaned = cleaned[..cut];
        }
        return cleaned;
    }

    private static string StripControls(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (!char.IsControl(c) || c is '\n' or '\t' or '\r') builder.Append(c);
        }
        return builder.ToString();
    }
}
