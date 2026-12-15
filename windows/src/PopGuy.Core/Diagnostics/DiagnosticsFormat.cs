using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PopGuy.Core.Dictionaries;
using PopGuy.Core.Providers;

namespace PopGuy.Core.Diagnostics;

/// <summary>
/// Pure text formatting for the diagnostics log (macOS: DiagnosticsFormat.swift, same output byte for byte): error
/// summaries, scrubbing, the system-info header, the exported report and the prefilled issue URL. Nothing here reads
/// files or app state. Output is metadata only: an error is reduced to its kind, HTTP status, error code or type name,
/// never its message or response body. Any thread.
/// </summary>
public static class DiagnosticsFormat
{
    /// <summary>Cap on the percent-encoded issue body (GitHub rejects URLs near 8 KB).</summary>
    public const int IssueBodyLimit = 6_000;

    /// <summary>Cap on each free-text header field, in Unicode scalars.</summary>
    public const int HeaderFieldLimit = 80;

    public const string TruncationNote = "(truncated, see the exported log)";

    private const string IssueBaseUrl = "https://github.com/Coprimal/PopGuy/issues/new";
    private const string Redacted = "<redacted>";

    // MARK: - Error summary

    /// <summary>
    /// A short, content-free description of an error: its kind, HTTP status, error code, or the type name and HRESULT.
    /// Never <see cref="Exception.Message"/>, which can hold a response body, a URL with a key or user text.
    /// </summary>
    public static string ErrorSummary(Exception error) => error switch
    {
        // First: TaskCanceledException derives from it.
        OperationCanceledException => "cancelled",
        ProviderError e => ProviderSummary(e),
        // Kind only: the network and decoding cases carry free text.
        DictionaryLookupException e => $"DictionaryLookupException {e.Kind}",
        HttpRequestException e => e.StatusCode is { } status
            ? $"HttpRequestException {e.HttpRequestError} {Number((int)status)}"
            : $"HttpRequestException {e.HttpRequestError}",
        Win32Exception e => $"Win32Exception {Number(e.NativeErrorCode)}",
        _ => $"{error.GetType().Name} 0x{error.HResult:X8}",
    };

    // Culture-invariant, so a negative code never prints a locale's minus sign.
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A user or caller cancel, which hooks never log as a failure. Provider timeouts arrive as a transport error.</summary>
    public static bool IsCancellation(Exception error) => error is OperationCanceledException;

    /// <summary>
    /// A model id for a log line: kept when it is an identifier of 1 to 80 characters from
    /// <c>A-Z a-z 0-9 . _ : / @ + -</c>, else <c>custom</c> (free text, a name with spaces, <c>~</c> or <c>\</c>); an
    /// empty one is <c>none</c>.
    /// </summary>
    public static string SafeModel(string model)
    {
        if (model.Length == 0) return "none";
        return model.Length <= 80 && model.All(IsModelCharacter) ? model : "custom";
    }

    private static bool IsModelCharacter(char c) => char.IsAsciiLetterOrDigit(c) || "._:/@+-".Contains(c);

    // The macOS case names, so both platforms' logs read the same.
    private static string ProviderSummary(ProviderError error) => error.Kind switch
    {
        ProviderErrorKind.Transport => "transport",
        ProviderErrorKind.Http => error.StatusCode is { } status ? $"httpError {Number(status)}" : "httpError",
        ProviderErrorKind.DecodingFailed => "decodingFailed",
        ProviderErrorKind.MissingOption => "missingOption",
        ProviderErrorKind.UnexpectedResponse => "unexpectedResponse",
        // Windows keeps the API's error kind only inside the message, which is never logged.
        ProviderErrorKind.Api => "apiError",
        _ => nameof(ProviderError),
    };

    // MARK: - Scrub

    /// <summary>Secret-looking names, matched anywhere in a word (<c>x-api-key</c>, <c>access_token</c>, <c>client_secret</c>).</summary>
    private const string SecretNames = "api[-_]?key|token|secret|password|key";

    // ICU's \s (macOS) is [\t\n\f\r\p{Z}]; .NET's \s adds \v and U+0085, so the class is spelled out.
    private const string Whitespace = @"\t\n\f\r\p{Z}";

    // ICU's . (macOS) stops at every line terminator; .NET's stops at \n only.
    private const string NotLineEnd = @"[^\n\v\f\r\u0085\u2028\u2029]";

    /// <summary>
    /// Redacts secrets and the user profile path, with the 8 ordered rules of the macOS <c>DiagnosticsFormat.scrub</c>
    /// (its doc comment is the source of truth): 1. URL userinfo; 2. a secret name or <c>authorization</c>, separator
    /// and quoted value; 3. <c>authorization</c> values (Basic, Bearer and Digest are kept, any other scheme word is
    /// redacted with the value); 4. unquoted secret-name values (header, query, JSON, escaped JSON, after an optional
    /// scheme word); 5. <c>Bearer</c> or <c>DeepL-Auth-Key</c> plus a value; 6. <c>sk-</c> keys; 7. Google
    /// <c>AIza</c> keys; 8. the profile folder, as whole path components, becomes <c>~</c>. Whitespace inside a rule is
    /// spaces and tabs only, so no rule reaches into the next line. Idempotent, so it runs at write time and again at
    /// export. Windows differences: character classes are spelled out in ASCII where .NET and ICU differ (a word
    /// boundary is "no ASCII letter, digit or underscore before"), and rule 8 ignores case, as Windows paths do, and
    /// takes any run of <c>\</c> and <c>/</c> as a separator (JSON-escaped and forward-slash paths).
    /// </summary>
    /// <param name="homePath">The profile folder for rule 8; null: the current user's.</param>
    public static string Scrub(string text, string? homePath = null)
    {
        var result = text;
        foreach (var (regex, replacement) in ScrubRules)
            result = regex.Replace(result, replacement);

        var home = homePath is null ? DefaultHome.Path : TrimSeparator(homePath);
        if (home.Length > 0)
        {
            var regex = home == DefaultHome.Path ? DefaultHome.Regex : HomeRegex(home);
            if (regex is not null) result = regex.Replace(result, "~");
        }
        return result;
    }

    /// <summary>How many of rules 1 to 7 compiled (all 7 unless a pattern is broken).</summary>
    public static int ScrubRuleCount => ScrubRules.Length;

    /// <summary>Rules 1 to 7, compiled once (a Regex is immutable and thread-safe). A pattern that fails to compile is skipped.</summary>
    private static readonly (Regex Regex, string Replacement)[] ScrubRules = BuildScrubRules();

    private static (Regex, string)[] BuildScrubRules()
    {
        const string separator = @"\\?[""']?[ \t]*[:=][ \t]*";
        const string openQuote = @"(?:\\?[""'])?";
        const string value = "[^" + Whitespace + @"&""'\\]+";
        (string Pattern, string Replacement, bool IgnoreCase)[] rules =
        [
            ("([a-z][a-z0-9+.-]*://)[^" + Whitespace + "/?#]+@", "${1}" + Redacted + "@", true),
            (
                "(authorization|" + SecretNames + ")(" + separator + ")"
                    + @"(?:""(?:\\" + NotLineEnd + @"|[^""\\\r\n])*""|'(?:\\" + NotLineEnd + @"|[^'\\\r\n])*')",
                "${1}${2}\"" + Redacted + "\"", true
            ),
            (
                "(authorization" + separator + openQuote + @")(?:((?:basic|bearer|digest)[ \t]+)|[a-z][a-z0-9_-]*[ \t]+)?" + value,
                "${1}${2}" + Redacted, true
            ),
            (
                "((?:" + SecretNames + ")" + separator + openQuote + @"(?:(?:bearer|basic|digest|token|deepl-auth-key)[ \t]+)?)" + value,
                "${1}" + Redacted, true
            ),
            (@"(?<![A-Za-z0-9_])((?:Bearer|DeepL-Auth-Key)[ \t]+)[^" + Whitespace + @"""']+", "${1}" + Redacted, true),
            (@"(?<![A-Za-z0-9])sk-[A-Za-z0-9_-]+|sk-(?=[A-Za-z_-]*[0-9])[A-Za-z0-9_-]{16,}", Redacted, false),
            ("AIza[A-Za-z0-9_-]{30,}", Redacted, false),
        ];
        var compiled = new List<(Regex, string)>();
        foreach (var rule in rules)
        {
            if (Compile(rule.Pattern, rule.IgnoreCase) is { } regex) compiled.Add((regex, rule.Replacement));
        }
        return [.. compiled];
    }

    /// <summary>Rule 8 for this user's profile folder, compiled once; other folders (tests) compile per call.</summary>
    private static readonly (string Path, Regex? Regex) DefaultHome = BuildDefaultHome();

    private static (string, Regex?) BuildDefaultHome()
    {
        var home = TrimSeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return (home, home.Length == 0 ? null : HomeRegex(home));
    }

    private static string TrimSeparator(string path) =>
        path.EndsWith('/') || path.EndsWith('\\') ? path[..^1] : path;

    // Any run of \ and / between components (C:\Users\ann, JSON-escaped C:\\Users\\ann, C:/Users/ann), and only whole
    // components: C:\Users\ann must not match C:\Users\anna.
    private static Regex? HomeRegex(string home)
    {
        var components = home.Split('\\', '/').Select(Regex.Escape);
        return Compile(string.Join(@"[\\/]+", components) + "(?=/|[^A-Za-z0-9._-]|$)", ignoreCase: true);
    }

    private static Regex? Compile(string pattern, bool ignoreCase)
    {
        var options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
        if (ignoreCase) options |= RegexOptions.IgnoreCase;
        try
        {
            return new Regex(pattern, options);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // MARK: - Header and report

    /// <summary>The system-info block shared by the export and the issue URL.</summary>
    public static string Header(SystemInfo info, DateTimeOffset generated) => Header(info, generated, actionLimit: null);

    /// <summary>
    /// <paramref name="actionLimit"/> keeps only the first N action lines and adds the truncation note when lines were
    /// dropped. Every free-text field goes through <see cref="Field"/>, and the whole block through <see cref="Scrub"/>.
    /// </summary>
    private static string Header(SystemInfo info, DateTimeOffset generated, int? actionLimit)
    {
        var lines = new List<string>
        {
            "PopGuy diagnostics",
            $"App: {Field(info.AppVersion)} (build {Field(info.Build)})",
            $"Platform: {Field(info.PlatformLine)} ({Field(info.Arch)})",
            $"Locale: {Field(info.Locale)}",
            Field(info.PermissionsLine),
        };

        if (info.Actions.Count == 0)
        {
            lines.Add("Actions: none");
        }
        else
        {
            lines.Add("Actions:");
            var shown = actionLimit is { } limit ? info.Actions.Take(limit).ToList() : info.Actions;
            foreach (var action in shown)
            {
                var state = action.Enabled ? "on" : "off";
                lines.Add($"  {Field(action.Name)}: {Field(action.Provider)} / {Field(action.Model)} ({state})");
            }
            if (shown.Count < info.Actions.Count) lines.Add("  " + TruncationNote);
        }

        lines.Add($"Follow-up: {(info.FollowUpProvider is { } followUp ? Field(followUp) : "none")}");
        var keys = info.KeyedProviders.Count == 0 ? "none" : string.Join(", ", info.KeyedProviders.Select(Field));
        lines.Add($"Keys saved: {keys}");
        lines.Add($"Custom actions: {info.CustomActionCount.ToString(CultureInfo.InvariantCulture)}");
        lines.Add($"Generated: {Iso8601(generated)}");
        return Scrub(string.Join("\n", lines));
    }

    /// <summary>
    /// One free-text header value made safe for a single line in a Markdown code block: control, format and
    /// line/paragraph separator characters become spaces, backticks are removed, the text is scrubbed, then cut to
    /// <see cref="HeaderFieldLimit"/> Unicode scalars. Scrubbing before the cut keeps a secret from being cut below its
    /// pattern's minimum length.
    /// </summary>
    private static string Field(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value == '`') continue;
            if (IsUnsafe(rune)) builder.Append(' ');
            else builder.Append(rune.ToString());
        }

        var kept = new StringBuilder();
        var count = 0;
        foreach (var rune in Scrub(builder.ToString()).EnumerateRunes())
        {
            if (count++ == HeaderFieldLimit) break;
            kept.Append(rune.ToString());
        }
        return kept.ToString();
    }

    private static bool IsUnsafe(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
        or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>The exported text: header, then both log files, each scrubbed.</summary>
    public static string Report(SystemInfo info, string current, string old, DateTimeOffset generated) =>
        string.Join("\n",
            Header(info, generated),
            "",
            "--- popguy.log ---",
            Section(current),
            "--- popguy.old.log ---",
            Section(old)) + "\n";

    // The newline characters of the macOS section trim (U+000A to U+000D, U+0085, U+2028, U+2029).
    private static readonly char[] NewlineCharacters = ['\n', '\v', '\f', '\r', '\u0085', '\u2028', '\u2029'];

    private static string Section(string text)
    {
        var trimmed = text.Trim(NewlineCharacters);
        return trimmed.Length == 0 ? "(none)" : Scrub(trimmed);
    }

    /// <summary>ISO 8601 in local time with its UTC offset (<c>Z</c> at zero), whole seconds: the log line style.</summary>
    public static string Iso8601(DateTimeOffset date)
    {
        var local = date.ToLocalTime();
        var stamp = local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        return local.Offset == TimeSpan.Zero ? stamp + "Z" : stamp + local.ToString("zzz", CultureInfo.InvariantCulture);
    }

    // MARK: - Issue URL

    /// <summary>
    /// A new-issue URL prefilled with a short prompt and the header. Never log lines. The percent-encoded body stays
    /// within <see cref="IssueBodyLimit"/> characters: action lines are dropped from the end when it would not.
    /// </summary>
    public static Uri IssueUrl(SystemInfo info, DateTimeOffset generated) =>
        new(IssueBaseUrl + "?body=" + CappedEncodedIssueBody(info, generated));

    // RFC 3986 unreserved characters only (A-Z a-z 0-9 - . _ ~), the macOS allowed set: & + = # in a model name
    // cannot cut the body, and non-ASCII text is escaped as UTF-8.
    private static string PercentEncoded(string text) => Uri.EscapeDataString(text);

    /// <summary>The encoded issue body with as many action lines as fit in <see cref="IssueBodyLimit"/>.</summary>
    private static string CappedEncodedIssueBody(SystemInfo info, DateTimeOffset generated)
    {
        var full = PercentEncoded(IssueBody(Header(info, generated, actionLimit: null)));
        if (full.Length <= IssueBodyLimit) return full;

        // Largest number of action lines that still fits (binary search).
        var low = 0;
        var high = info.Actions.Count - 1;
        var best = IssueBody(Header(info, generated, actionLimit: 0));
        while (low <= high)
        {
            var mid = (low + high) / 2;
            var candidate = IssueBody(Header(info, generated, actionLimit: mid));
            if (PercentEncoded(candidate).Length <= IssueBodyLimit)
            {
                best = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        // Last resort: shorten the decoded text, never the encoded one, so no %XX escape or UTF-8 sequence is cut.
        var encoded = PercentEncoded(best);
        while (encoded.Length > IssueBodyLimit && best.Length > 0)
        {
            var cut = best.Length >= 2 && char.IsSurrogatePair(best[^2], best[^1]) ? 2 : 1;
            best = best[..^cut];
            encoded = PercentEncoded(best);
        }
        return encoded;
    }

    private static string IssueBody(string header) => string.Join("\n",
        "**What happened?**",
        "",
        "",
        "**Steps to reproduce**",
        "1.",
        "",
        "Please attach the file from Settings → About → Export Logs… (it holds no selected text; please check it before posting).",
        "",
        "```",
        header,
        "```");
}
