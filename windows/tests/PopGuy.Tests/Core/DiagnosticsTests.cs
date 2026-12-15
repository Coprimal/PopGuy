using System.ComponentModel;
using System.Net;
using PopGuy.Core.Diagnostics;
using PopGuy.Core.Dictionaries;
using PopGuy.Core.Providers;

namespace PopGuy.Tests.Core;

// Contract: the diagnostics log and export, shared with macOS (DiagnosticsTests.swift). Error summaries and scrubbing
// never leak bodies, keys or the user profile path; the export keeps its section order; the issue URL holds only the
// header; the file log rotates, caps and scrubs; the session marker reports a run that did not end. Temp folders only.
public sealed class DiagnosticsTests : IDisposable
{
    private static readonly DateTimeOffset Generated = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "DiagnosticsTests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static SystemInfo MakeInfo(int actionCount = 2) => new()
    {
        AppVersion = "1.5.2",
        Build = "123",
        PlatformLine = "Windows 11 10.0.26100",
        Arch = "Arm64",
        Locale = "en-US",
        PermissionsLine = "Elevated: no",
        Actions = Enumerable.Range(0, actionCount)
            .Select(i => new SystemInfo.ActionLine(i == 0 ? "Improve" : $"Action {i}", "Anthropic", $"claude-model-{i}", i % 2 == 0))
            .ToList(),
        FollowUpProvider = "OpenAI",
        KeyedProviders = ["OpenAI", "Anthropic"],
        CustomActionCount = 4,
    };

    // MARK: - (a) Security

    [Fact]
    public void ErrorSummaryKeepsKindAndStatusNeverTheMessage()
    {
        var http = DiagnosticsFormat.ErrorSummary(ProviderError.Http(401, "secret body text"));
        Assert.Equal("httpError 401", http);

        // In-stream API errors carry no kind property on Windows: the case name only, never the message.
        Assert.Equal("apiError", DiagnosticsFormat.ErrorSummary(ProviderError.Api("overloaded?key=SECRET", "sk-secret-message")));
        Assert.Equal("transport", DiagnosticsFormat.ErrorSummary(ProviderError.Transport("https://x.test/?key=SECRET")));

        var request = DiagnosticsFormat.ErrorSummary(new HttpRequestException(
            HttpRequestError.ConnectionError, "failed for https://translation.googleapis.com/v2?key=SECRET", null,
            HttpStatusCode.BadGateway));
        Assert.Equal("HttpRequestException ConnectionError 502", request);

        // Case name only: the network case carries free text.
        Assert.Equal(
            "DictionaryLookupException Network",
            DiagnosticsFormat.ErrorSummary(DictionaryLookupException.Network("failed for https://host.test/?key=SECRET")));

        Assert.Equal("Win32Exception 5", DiagnosticsFormat.ErrorSummary(new Win32Exception(5, "SECRET")));

        Assert.Equal("cancelled", DiagnosticsFormat.ErrorSummary(new TaskCanceledException("SECRET")));
        Assert.True(DiagnosticsFormat.IsCancellation(new OperationCanceledException()));
        Assert.False(DiagnosticsFormat.IsCancellation(ProviderError.Transport("The request timed out.")));

        var other = DiagnosticsFormat.ErrorSummary(new InvalidOperationException($"Bearer abc sk-proj-SECRET {Home}"));
        Assert.Equal("InvalidOperationException 0x80131509", other);
    }

    [Fact]
    public void SafeModelKeepsModelIdsAndReducesAnythingElseToCustom()
    {
        Assert.Equal("gpt-4o-mini", DiagnosticsFormat.SafeModel("gpt-4o-mini"));
        Assert.Equal("llama3.1:8b", DiagnosticsFormat.SafeModel("llama3.1:8b"));
        Assert.Equal("mlx-community/Qwen2.5-1.5B", DiagnosticsFormat.SafeModel("mlx-community/Qwen2.5-1.5B"));
        Assert.Equal("custom", DiagnosticsFormat.SafeModel("~/x y"));
        Assert.Equal("custom", DiagnosticsFormat.SafeModel("my private model"));
        Assert.Equal("custom", DiagnosticsFormat.SafeModel(@"C:\models\a.gguf"));
        Assert.Equal("custom", DiagnosticsFormat.SafeModel(new string('a', 200)));
        Assert.Equal("none", DiagnosticsFormat.SafeModel(""));
    }

    [Fact]
    public void EveryScrubRulePatternCompiles() =>
        // Rules 1 to 7 of Scrub: a pattern that failed to compile would weaken scrubbing.
        Assert.Equal(7, DiagnosticsFormat.ScrubRuleCount);

    /// <summary>One secret format per row: the input, and the secret part that must disappear (the macOS rows).</summary>
    private static readonly (string Input, string Secret)[] SecretRows =
    [
        ("send x-api-key: XAPISECRET1 to host", "XAPISECRET1"),
        ("send x-goog-api-key: GOOGSECRET2", "GOOGSECRET2"),
        ("header Authorization: Basic dXNlcjpwYXNzMw== sent", "dXNlcjpwYXNzMw"),
        ("header authorization: RAWAUTHSECRET4", "RAWAUTHSECRET4"),
        ("google key AIzaSyA1234567890abcdefghijklmnopqrstu used", "AIzaSyA1234567890abcdefghijklmnopqrstu"),
        ("url ?token=TOKSECRET5&q=1", "TOKSECRET5"),
        ("url ?access_token=ACCSECRET6", "ACCSECRET6"),
        ("secret=SECSECRET7", "SECSECRET7"),
        ("password=PWSECRET8", "PWSECRET8"),
        ("api-key=APIKSECRET9", "APIKSECRET9"),
        ("""body {"api_key":"JSONSECRET10","x":1}""", "JSONSECRET10"),
        ("config key: KEYSECRET11", "KEYSECRET11"),
        ("url https://user:URLPASS12@host.test/path", "URLPASS12"),
        ("Bearer abc:def%2FBEARSECRET13", "BEARSECRET13"),
        ("id api_sk-proj-SKSECRET14abcdefgh", "SKSECRET14"),
        ("""key="QUOTED SECRET15" next""", "SECRET15"),
        ("""key="QUOTED SECRET15" next""", "QUOTED"),
        ("header Authorization: Token AUTHTOKSECRET16", "AUTHTOKSECRET16"),
        ("""cut body {"api_key":"CUTSECRET17""", "CUTSECRET17"),
        ("""body {"password":"ab\"cdESCSECRET18"}""", "ESCSECRET18"),
        ("url https://user:p@ssUSERSECRET19@host.test/", "USERSECRET19"),
        ("""error {\"api_key\":\"NESTEDSECRET20\"}""", "NESTEDSECRET20"),
        ("header Authorization: DeepL-Auth-Key DEEPLSECRET21:fx sent", "DEEPLSECRET21"),
        ("header DeepL-Auth-Key DEEPLSECRET22:fx sent", "DEEPLSECRET22"),
        ("form authorization=DeepL-Auth-Key DEEPLSECRET23:fx", "DEEPLSECRET23"),
        ("header token: Bearer TOKBEARSECRET24 sent", "TOKBEARSECRET24"),
        ("header api_key: Bearer APIBEARSECRET25", "APIBEARSECRET25"),
        ("header api-key: Basic APIBASICSECRET26 sent", "APIBASICSECRET26"),
        ("id prefixsk-BRANCHSECRET27abcdefgh", "BRANCHSECRET27"),
    ];

    public static TheoryData<string, string> SecretFormats()
    {
        var data = new TheoryData<string, string>();
        foreach (var (input, secret) in SecretRows)
            data.Add(input, secret);
        return data;
    }

    [Theory]
    [MemberData(nameof(SecretFormats))]
    public void ScrubRedactsEachSecretFormatIdempotently(string input, string secret)
    {
        var scrubbed = DiagnosticsFormat.Scrub(input, homePath: @"C:\Users\tester");

        Assert.DoesNotContain(secret, scrubbed);
        Assert.Contains("<redacted>", scrubbed);
        Assert.Equal(scrubbed, DiagnosticsFormat.Scrub(scrubbed, homePath: @"C:\Users\tester"));
    }

    [Fact]
    public void ReportScrubsEverySecretFormatInLegacyLines()
    {
        var legacy = string.Join("\n", SecretRows.Select(row => $"2026-12-14T10:00:00+01:00 provider: {row.Input}"));

        var report = DiagnosticsFormat.Report(MakeInfo(), legacy, "", Generated);

        foreach (var (_, secret) in SecretRows)
            Assert.DoesNotContain(secret, report);
        Assert.Contains("Authorization: Basic <redacted>", report);
        Assert.Contains("https://<redacted>@host.test/path", report);
        Assert.Contains("DeepL-Auth-Key <redacted> sent", report);
        Assert.Contains("token: Bearer <redacted> sent", report);
    }

    [Fact]
    public void ScrubKeepsOrdinaryHyphenatedWordsThatContainSk()
    {
        const string text = "error disk-space-exhausted-on-volume during risk-assessment-pipeline-x";
        Assert.Equal(text, DiagnosticsFormat.Scrub(text, homePath: @"C:\Users\tester"));
    }

    [Fact]
    public void ScrubTurnsTheUserProfileIntoATildeAsWholeComponentsOnly()
    {
        // Any case, JSON-escaped backslashes and forward slashes, as Windows paths show up in logs.
        var scrubbed = DiagnosticsFormat.Scrub(
            @"open C:\Users\ann\AppData and c:\users\ann\x, {""p"":""C:\\Users\\ann\\y""} C:/Users/ann/z, keep C:\Users\anna",
            @"C:\Users\ann\");
        Assert.Equal(@"open ~\AppData and ~\x, {""p"":""~\\y""} ~/z, keep C:\Users\anna", scrubbed);
    }

    [Fact]
    public void ReportScrubsTokensKeyValuesAndTheProfilePathFromLegacyLines()
    {
        // A legacy ToolbarController.Watch-style line: the failed task's exception message with an HTTP body.
        var legacy = "2026-12-14 10:00:00.000 +01:00 speak: failed, ProviderError HTTP 401: "
            + """{"error":{"message":"Incorrect API key provided: sk-proj-abcdef0123456789"}} """
            + "Authorization: Bearer abc123 token sk-ant-xyz789 url https://x.test/v2?key=SECRET&q=1 "
            + $"path {Home}{Path.DirectorySeparatorChar}AppData";

        var report = DiagnosticsFormat.Report(MakeInfo(), legacy, legacy, Generated);

        Assert.DoesNotContain("abc123", report);
        Assert.DoesNotContain("sk-proj-abcdef0123456789", report);
        Assert.DoesNotContain("xyz789", report);
        Assert.DoesNotContain("SECRET", report);
        Assert.DoesNotContain(Home + Path.DirectorySeparatorChar, report);
        // The line is still there, with the secrets replaced.
        Assert.Contains("Bearer <redacted>", report);
        Assert.Contains("key=<redacted>&q=1", report);
        Assert.Contains($"~{Path.DirectorySeparatorChar}AppData", report);
    }

    [Fact]
    public void HeaderFieldsAreSanitizedAndScrubbedInTheExportAndTheIssueBody()
    {
        var info = MakeInfo(actionCount: 4);
        // One hazard per field, so the length cap cannot hide a scrub miss.
        info = info with
        {
            Actions =
            [
                info.Actions[0] with { Model = Home + Path.DirectorySeparatorChar + "models" },
                info.Actions[1] with { Model = "line1\nline2\r\u2028line3" },
                info.Actions[2] with { Model = "```\nbreakout" },
                info.Actions[3] with { Model = "sk-proj-HEADERSECRET1234567890" },
            ],
            FollowUpProvider = "Open`AI",
            KeyedProviders = [new string('p', 200)],
        };

        var header = DiagnosticsFormat.Header(info, Generated);
        Assert.Equal(14, header.Split('\n').Length);
        Assert.Contains($"~{Path.DirectorySeparatorChar}models", header);
        Assert.Contains("Follow-up: OpenAI", header);
        Assert.Contains("Keys saved: " + new string('p', 80) + "\n", header);

        var report = DiagnosticsFormat.Report(info, "", "", Generated);
        var body = DecodedBody(DiagnosticsFormat.IssueUrl(info, Generated));
        foreach (var text in new[] { report, body })
        {
            Assert.DoesNotContain(Home + Path.DirectorySeparatorChar, text);
            Assert.DoesNotContain("HEADERSECRET", text);
            Assert.DoesNotContain("line1\n", text);
            Assert.DoesNotContain("\u2028", text);
            Assert.DoesNotContain("Open`AI", text);
        }
        Assert.DoesNotContain("`", report);
        // The body template's own fences only: one opening, one closing.
        Assert.Equal(3, body.Split("```").Length);
    }

    // MARK: - (b) Export order and header layout

    [Fact]
    public void ReportIsHeaderThenCurrentThenOldAndEmptyFilesShowNone()
    {
        var info = MakeInfo();
        var header = DiagnosticsFormat.Header(info, Generated);

        var report = DiagnosticsFormat.Report(info, "CURRENT-LINE\n", "OLD-LINE", Generated);

        Assert.StartsWith(header + "\n\n--- popguy.log ---\nCURRENT-LINE\n--- popguy.old.log ---\nOLD-LINE\n", report);
        Assert.EndsWith("OLD-LINE\n", report);

        var empty = DiagnosticsFormat.Report(info, "", "\r\n", Generated);
        Assert.EndsWith("--- popguy.log ---\n(none)\n--- popguy.old.log ---\n(none)\n", empty);
    }

    [Fact]
    public void HeaderFollowsTheSharedReportFormat()
    {
        var lines = DiagnosticsFormat.Header(MakeInfo(), Generated).Split('\n');

        Assert.Equal(
            [
                "PopGuy diagnostics",
                "App: 1.5.2 (build 123)",
                "Platform: Windows 11 10.0.26100 (Arm64)",
                "Locale: en-US",
                "Elevated: no",
                "Actions:",
                "  Improve: Anthropic / claude-model-0 (on)",
                "  Action 1: Anthropic / claude-model-1 (off)",
                "Follow-up: OpenAI",
                "Keys saved: OpenAI, Anthropic",
                "Custom actions: 4",
                "Generated: " + DiagnosticsFormat.Iso8601(Generated),
            ],
            lines);
    }

    [Fact]
    public void Iso8601IsLocalTimeWithItsOffsetAndNoFraction()
    {
        var text = DiagnosticsFormat.Iso8601(Generated.AddMilliseconds(250));

        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(Z|[+-]\d{2}:\d{2})$", text);
        Assert.Equal(Generated, DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
    }

    // MARK: - (c) Issue URL

    [Fact]
    public void IssueUrlBodyHoldsTheHeaderAndNoLogLineCappedAt6000()
    {
        var info = MakeInfo();
        var url = DiagnosticsFormat.IssueUrl(info, Generated);
        Assert.StartsWith("https://github.com/Coprimal/PopGuy/issues/new?body=", url.AbsoluteUri);

        var body = DecodedBody(url);
        Assert.Contains(DiagnosticsFormat.Header(info, Generated), body);
        Assert.DoesNotContain("--- popguy.log ---", body);
        Assert.DoesNotContain("--- popguy.old.log ---", body);

        var huge = MakeInfo(actionCount: 2_000);
        var hugeUrl = DiagnosticsFormat.IssueUrl(huge, Generated);
        var hugeBody = DecodedBody(hugeUrl);
        // The cap is on the percent-encoded body, so the whole URL stays short.
        Assert.True(hugeUrl.AbsoluteUri.Length <= 6_100, $"URL length {hugeUrl.AbsoluteUri.Length}");
        Assert.True(hugeBody.Length <= 6_000);
        Assert.Contains("(truncated, see the exported log)", hugeBody);
        Assert.Contains("PopGuy diagnostics", hugeBody);
        Assert.Contains("Custom actions: 4", hugeBody);
    }

    // MARK: - (d) File log

    [Fact]
    public void LogRotatesPastTheCapIntoOneOldFileAndScrubsLines()
    {
        // A folder that does not exist yet: the log creates it on the first write.
        using var log = new AppLog(Path.Combine(_root, "Logs"), maxBytes: 300);

        // Each line is about 60 bytes, so 20 lines rotate several times.
        for (var i = 0; i < 20; i++)
            log.Write("test", $"line-{i} padding padding");
        log.Write("provider: failed url https://x.test/v2?key=SECRET&q=1\nsecond line");

        Assert.Equal(["popguy.log", "popguy.old.log"], Directory.GetFiles(log.FolderPath).Select(Path.GetFileName).Order());
        var (current, old) = log.ReadContents();
        Assert.EndsWith(" provider: failed url https://x.test/v2?key=<redacted>&q=1 second line\n", current);
        Assert.DoesNotContain("SECRET", current);
        Assert.DoesNotContain("SECRET", old);
        Assert.NotEmpty(old);
        Assert.DoesNotContain("line-0 ", old);
        Assert.True(new FileInfo(log.CurrentLogPath).Length <= 300);
    }

    [Fact]
    public void LogSkipsWritesInsteadOfGrowingPastTheCapWhenRotationFails()
    {
        // A read-only folder blocks the rename and the delete but not appending to the open file. Unix modes only.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes only: Windows locks files differently.");
        if (OperatingSystem.IsWindows()) return; // for the platform analyzer; SkipWhen already skipped
        var folder = Path.Combine(_root, "Logs");
        using var log = new AppLog(folder, maxBytes: 300);
        for (var i = 0; i < 3; i++)
            log.Write("test", $"line-{i} padding padding");
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            for (var i = 3; i < 20; i++)
                log.Write("test", $"line-{i} padding padding");
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }

        Assert.False(File.Exists(log.OldLogPath));
        Assert.True(new FileInfo(log.CurrentLogPath).Length <= 300);
    }

    [Fact]
    public void LogRecreatesADeletedFileAndWritesNothingAfterDispose()
    {
        var log = new AppLog(_root);
        log.Write("test", "first");
        File.Delete(log.CurrentLogPath);
        log.Write("test", "second");

        Assert.EndsWith(" test: second\n", log.ReadContents().Current);
        Assert.DoesNotContain("first", log.ReadContents().Current);

        log.Dispose();
        log.Write("test", "after dispose");
        Assert.DoesNotContain("after dispose", File.ReadAllText(log.CurrentLogPath));
    }

    [Fact]
    public void LogCapsAMessageAt2000CharactersAndSanitizesTheCategory()
    {
        using var log = new AppLog(_root);

        log.Write("app", new string('a', 5_000));
        log.Write("bad\ncat: x", "ok");

        var lines = log.ReadContents().Current.Split('\n');
        Assert.Equal(3, lines.Length);
        var message = lines[0][(lines[0].IndexOf(" app: ", StringComparison.Ordinal) + " app: ".Length)..];
        Assert.True(message.Length <= 2_001);
        Assert.EndsWith("…", message);
        Assert.EndsWith(" bad-cat--x: ok", lines[1]);

        // A Google key straddling the cut is redacted whole, never left as a prefix.
        log.Write("app", string.Concat(Enumerable.Repeat("b ", 995)) + "AIzaSTRADDLESECRET0123456789abcdefghij");
        var last = log.ReadContents().Current.TrimEnd('\n').Split('\n')[^1];
        Assert.DoesNotContain("AIza", last);
        Assert.DoesNotContain("STRADDLE", last);
    }

    // MARK: - (e) Session marker

    [Fact]
    public void SessionMarkerReportsThePreviousStartOnlyWhenTheLastRunDidNotEnd()
    {
        var marker = new SessionMarker(Path.Combine(_root, "Cache", "session.running"));

        Assert.Null(marker.Begin(Generated));
        Assert.Equal(Generated, marker.Begin(Generated.AddSeconds(60)));
        marker.End();
        Assert.Null(marker.Begin(Generated.AddSeconds(120)));
    }

    private static string DecodedBody(Uri url)
    {
        const string prefix = "?body=";
        Assert.StartsWith(prefix, url.Query);
        return Uri.UnescapeDataString(url.Query[prefix.Length..]);
    }
}
