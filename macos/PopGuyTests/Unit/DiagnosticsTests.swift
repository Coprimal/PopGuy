// DiagnosticsTests.swift
// PopGuyTests
//
// Unit tests for the diagnostics formatting layer (DiagnosticsFormat):
// error summaries and scrubbing never leak bodies, keys or the home path,
// the export keeps its section order, and the issue URL holds only the header.
// Also the file log (DiagnosticsLog) rotation and the abnormal-exit marker
// (SessionMarker), in temporary folders only.

import Foundation
import Testing
@testable import PopGuy

@Suite("Diagnostics")
struct DiagnosticsTests {

    private static let generated = Date(timeIntervalSince1970: 1_800_000_000)

    private static func makeInfo(actionCount: Int = 2) -> SystemInfo {
        let actions = (0..<actionCount).map { index in
            SystemInfo.ActionLine(
                name: index == 0 ? "Improve" : "Action \(index)",
                provider: "Anthropic",
                model: "claude-model-\(index)",
                enabled: index % 2 == 0
            )
        }
        return SystemInfo(
            appVersion: "1.5.2",
            build: "123",
            platformLine: "macOS 26.2",
            arch: "arm64",
            locale: "en_US",
            permissionsLine: "Accessibility: granted · Screen Recording: not granted",
            actions: actions,
            followUpProvider: "OpenAI",
            keyedProviders: ["OpenAI", "Anthropic"],
            customActionCount: 4
        )
    }

    // MARK: - (a) Security

    @Test("errorSummary keeps the HTTP status and URL error code, never the body or the URL key")
    func errorSummaryNeverLeaksBodyOrKey() {
        let http = DiagnosticsFormat.errorSummary(
            ProviderError.httpError(statusCode: 401, body: "secret body text")
        )
        #expect(http == "httpError 401")
        #expect(!http.contains("secret body text"))

        let failingURL = URL(string: "https://translation.googleapis.com/v2?key=SECRET")!
        let urlError = URLError(.timedOut, userInfo: [
            NSURLErrorFailingURLErrorKey: failingURL,
            NSURLErrorFailingURLStringErrorKey: failingURL.absoluteString,
        ])
        let url = DiagnosticsFormat.errorSummary(urlError)
        #expect(url == "\(NSURLErrorDomain) \(URLError.Code.timedOut.rawValue)")
        #expect(!url.contains("SECRET"))

        // URLSession failures can also arrive as plain NSError objects.
        let nsError: Error = NSError(domain: NSURLErrorDomain, code: NSURLErrorTimedOut, userInfo: [
            NSURLErrorFailingURLStringErrorKey: failingURL.absoluteString,
            NSLocalizedDescriptionKey: "failed for \(failingURL.absoluteString)",
        ])
        #expect(DiagnosticsFormat.errorSummary(nsError) == "\(NSURLErrorDomain) \(NSURLErrorTimedOut)")

        // In-stream API errors keep only an identifier-safe kind, never the message.
        let api = DiagnosticsFormat.errorSummary(
            ProviderError.apiError("overloaded error?key=SECRET", "message sk-secret-message-text")
        )
        #expect(api == "apiError overloadederrorkeySECRET")
        #expect(!api.contains("message"))
        #expect(!api.contains(" error"))
        #expect(!api.contains("?"))
        #expect(!api.contains("="))

        // Dictionary errors keep their case name only, never the associated text.
        let dictionary = DiagnosticsFormat.errorSummary(
            DictionaryLookupError.network(underlying: "failed for https://host.test/?key=SECRET")
        )
        #expect(dictionary == "DictionaryLookupError network")
        #expect(!dictionary.contains("SECRET"))

        // A real NSError from another framework reports its own domain + code.
        let avError: Error = NSError(domain: "AVFoundationErrorDomain", code: -11800, userInfo: [
            NSLocalizedDescriptionKey: "secret",
        ])
        #expect(DiagnosticsFormat.errorSummary(avError) == "AVFoundationErrorDomain -11800")
    }

    @Test("safeModel keeps model ids and reduces anything else to custom")
    func safeModelKeepsOnlyIdentifiers() {
        #expect(DiagnosticsFormat.safeModel("gpt-4o-mini") == "gpt-4o-mini")
        #expect(DiagnosticsFormat.safeModel("llama3.1:8b") == "llama3.1:8b")
        #expect(DiagnosticsFormat.safeModel("mlx-community/Qwen2.5-1.5B") == "mlx-community/Qwen2.5-1.5B")
        #expect(DiagnosticsFormat.safeModel("~/x y") == "custom")
        #expect(DiagnosticsFormat.safeModel("my private model") == "custom")
        #expect(DiagnosticsFormat.safeModel(String(repeating: "a", count: 200)) == "custom")
        #expect(DiagnosticsFormat.safeModel("") == "none")
    }

    @Test("every scrub rule pattern compiles")
    func scrubRulesAllCompile() {
        // Rules 1 to 7 of `scrub`: a pattern that fails to compile is skipped
        // silently, which would weaken scrubbing.
        #expect(DiagnosticsFormat.scrubRuleCount == 7)
    }

    /// One secret format per row: the input, and the secret part that must disappear.
    private static let secretFormats: [(input: String, secret: String)] = [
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
        (#"body {"api_key":"JSONSECRET10","x":1}"#, "JSONSECRET10"),
        ("config key: KEYSECRET11", "KEYSECRET11"),
        ("url https://user:URLPASS12@host.test/path", "URLPASS12"),
        ("Bearer abc:def%2FBEARSECRET13", "BEARSECRET13"),
        ("id api_sk-proj-SKSECRET14abcdefgh", "SKSECRET14"),
        (#"key="QUOTED SECRET15" next"#, "SECRET15"),
        (#"key="QUOTED SECRET15" next"#, "QUOTED"),
        ("header Authorization: Token AUTHTOKSECRET16", "AUTHTOKSECRET16"),
        (#"cut body {"api_key":"CUTSECRET17"#, "CUTSECRET17"),
        (#"body {"password":"ab\"cdESCSECRET18"}"#, "ESCSECRET18"),
        ("url https://user:p@ssUSERSECRET19@host.test/", "USERSECRET19"),
        (#"error {\"api_key\":\"NESTEDSECRET20\"}"#, "NESTEDSECRET20"),
        ("header Authorization: DeepL-Auth-Key DEEPLSECRET21:fx sent", "DEEPLSECRET21"),
        ("header DeepL-Auth-Key DEEPLSECRET22:fx sent", "DEEPLSECRET22"),
        ("form authorization=DeepL-Auth-Key DEEPLSECRET23:fx", "DEEPLSECRET23"),
        ("header token: Bearer TOKBEARSECRET24 sent", "TOKBEARSECRET24"),
        ("header api_key: Bearer APIBEARSECRET25", "APIBEARSECRET25"),
        ("header api-key: Basic APIBASICSECRET26 sent", "APIBASICSECRET26"),
        ("id prefixsk-BRANCHSECRET27abcdefgh", "BRANCHSECRET27"),
    ]

    @Test("scrub redacts header, query, JSON, userinfo and bare-key secret formats, idempotently")
    func scrubCoversSecretFormats() {
        for row in Self.secretFormats {
            let scrubbed = DiagnosticsFormat.scrub(row.input, homePath: "/Users/tester")
            #expect(!scrubbed.contains(row.secret), "\(row.input) -> \(scrubbed)")
            #expect(scrubbed.contains("<redacted>"), "\(row.input) -> \(scrubbed)")
            #expect(DiagnosticsFormat.scrub(scrubbed, homePath: "/Users/tester") == scrubbed)
        }

        // The same formats as legacy log lines in an export.
        let legacy = Self.secretFormats.map { "2026-12-14T10:00:00+01:00 provider: \($0.input)" }
            .joined(separator: "\n")
        let report = DiagnosticsFormat.report(
            info: Self.makeInfo(), current: legacy, old: "", generated: Self.generated
        )
        for row in Self.secretFormats {
            #expect(!report.contains(row.secret), "report leaks \(row.secret)")
        }
        #expect(report.contains("Authorization: Basic <redacted>"))
        #expect(report.contains("https://<redacted>@host.test/path"))
        #expect(report.contains("DeepL-Auth-Key <redacted> sent"))
        #expect(report.contains("token: Bearer <redacted> sent"))
    }

    @Test("scrub keeps ordinary hyphenated words that contain sk-")
    func scrubKeepsHyphenatedWords() {
        let text = "error disk-space-exhausted-on-volume during risk-assessment-pipeline-x"
        #expect(DiagnosticsFormat.scrub(text, homePath: "/Users/tester") == text)
    }

    @Test("header fields are sanitized and scrubbed in the export and the issue body")
    func headerSanitizesFreeText() throws {
        let home = NSHomeDirectory()
        var info = Self.makeInfo(actionCount: 4)
        // One hazard per field, so the length cap cannot hide a scrub miss.
        info.actions[0].model = home + "/models/local-model"
        info.actions[1].model = "line1\nline2\r\u{2028}line3"
        info.actions[2].model = "```\nbreakout"
        info.actions[3].model = "sk-proj-HEADERSECRET1234567890"
        info.followUpProvider = "Open`AI"
        info.keyedProviders = [String(repeating: "p", count: 200)]

        let header = DiagnosticsFormat.header(info, generated: Self.generated)
        #expect(header.components(separatedBy: "\n").count == 14)
        #expect(header.contains("~/models/local-model"))
        #expect(header.contains("Follow-up: OpenAI"))
        #expect(header.contains("Keys saved: " + String(repeating: "p", count: 80) + "\n"))

        let report = DiagnosticsFormat.report(info: info, current: "", old: "", generated: Self.generated)
        let body = try #require(Self.decodedBody(DiagnosticsFormat.issueURL(info: info, generated: Self.generated)))
        for text in [report, body] {
            #expect(!text.contains(home + "/"))
            #expect(!text.contains("HEADERSECRET"))
            #expect(!text.contains("line1\n"))
            #expect(!text.contains("\u{2028}"))
            #expect(!text.contains("Open`AI"))
        }
        #expect(!report.contains("`"))
        // The body template's own fences only: one opening, one closing.
        #expect(body.components(separatedBy: "```").count == 3)
    }

    @Test("report scrubs tokens, key= values and the home path from legacy log lines")
    func reportScrubsLegacyLines() {
        let home = NSHomeDirectory()
        let legacy = "2026-12-14T10:00:00+01:00 provider: failed Authorization: Bearer abc123 "
            + "token sk-ant-xyz789 url https://x.test/v2?key=SECRET&q=1 path \(home)/Library/Logs/PopGuy"

        let report = DiagnosticsFormat.report(
            info: Self.makeInfo(),
            current: legacy,
            old: legacy,
            generated: Self.generated
        )

        #expect(!report.contains("abc123"))
        #expect(!report.contains("sk-ant-xyz789"))
        #expect(!report.contains("xyz789"))
        #expect(!report.contains("SECRET"))
        #expect(!report.contains(home + "/"))
        // Positive checks: the line is still there, with the secrets replaced.
        #expect(report.contains("Bearer <redacted>"))
        #expect(report.contains("key=<redacted>&q=1"))
        #expect(report.contains("~/Library/Logs/PopGuy"))
    }

    // MARK: - (b) Export order

    @Test("report is header, popguy.log section, then popguy.old.log section; empty files show (none)")
    func reportOrder() {
        let info = Self.makeInfo()
        let header = DiagnosticsFormat.header(info, generated: Self.generated)
        let report = DiagnosticsFormat.report(
            info: info,
            current: "CURRENT-LINE",
            old: "OLD-LINE",
            generated: Self.generated
        )

        #expect(report.hasPrefix(header + "\n\n--- popguy.log ---\n"))
        let currentMarker = report.range(of: "--- popguy.log ---")!
        let current = report.range(of: "CURRENT-LINE")!
        let oldMarker = report.range(of: "--- popguy.old.log ---")!
        let old = report.range(of: "OLD-LINE")!
        #expect(currentMarker.upperBound <= current.lowerBound)
        #expect(current.upperBound <= oldMarker.lowerBound)
        #expect(oldMarker.upperBound <= old.lowerBound)

        let empty = DiagnosticsFormat.report(info: info, current: "", old: "", generated: Self.generated)
        #expect(empty.hasSuffix("--- popguy.log ---\n(none)\n--- popguy.old.log ---\n(none)\n"))
    }

    @Test("header follows the shared report format")
    func headerLayout() {
        let header = DiagnosticsFormat.header(Self.makeInfo(), generated: Self.generated)
        let lines = header.components(separatedBy: "\n")

        #expect(Array(lines.prefix(10)) == [
            "PopGuy diagnostics",
            "App: 1.5.2 (build 123)",
            "Platform: macOS 26.2 (arm64)",
            "Locale: en_US",
            "Accessibility: granted · Screen Recording: not granted",
            "Actions:",
            "  Improve: Anthropic / claude-model-0 (on)",
            "  Action 1: Anthropic / claude-model-1 (off)",
            "Follow-up: OpenAI",
            "Keys saved: OpenAI, Anthropic",
        ])
        #expect(lines[10] == "Custom actions: 4")
        #expect(lines[11] == "Generated: " + DiagnosticsFormat.iso8601(Self.generated))
        #expect(lines.count == 12)
    }

    // MARK: - (c) Issue URL

    @Test("issue URL body holds the header and no log line, capped at 6,000 characters")
    func issueURLBody() throws {
        let info = Self.makeInfo()
        let url = DiagnosticsFormat.issueURL(info: info, generated: Self.generated)
        #expect(url.absoluteString.hasPrefix("https://github.com/Coprimal/PopGuy/issues/new?body="))

        let body = try #require(Self.decodedBody(url))
        #expect(body.contains(DiagnosticsFormat.header(info, generated: Self.generated)))
        #expect(!body.contains("--- popguy.log ---"))
        #expect(!body.contains("--- popguy.old.log ---"))

        let huge = Self.makeInfo(actionCount: 2_000)
        let hugeURL = DiagnosticsFormat.issueURL(info: huge, generated: Self.generated)
        let hugeBody = try #require(Self.decodedBody(hugeURL))
        // The cap is on the percent-encoded body, so the whole URL stays short.
        #expect(hugeURL.absoluteString.count <= 6_100)
        #expect(hugeBody.count <= 6_000)
        #expect(hugeBody.contains("(truncated, see the exported log)"))
        #expect(hugeBody.contains("PopGuy diagnostics"))
        #expect(hugeBody.contains("Custom actions: 4"))
    }

    // MARK: - (d) Log rotation

    @Test("log rotates past the cap: one popguy.old.log, the fresh popguy.log holds the newest line, lines are scrubbed")
    func logRotation() throws {
        let directory = Self.makeTempDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        // A folder that does not exist yet: the log creates it on the first write.
        let log = DiagnosticsLog(directory: directory.appendingPathComponent("Logs"), maxBytes: 300)

        // Each line is about 60 bytes, so 20 lines rotate several times.
        for index in 0..<20 {
            log.log("test", "line-\(index) padding padding")
        }
        log.log("provider", "failed url https://x.test/v2?key=SECRET&q=1\nsecond line")

        let names = try FileManager.default.contentsOfDirectory(atPath: log.folderURL.path).sorted()
        #expect(names == ["popguy.log", "popguy.old.log"])

        let (current, old) = log.contents()
        #expect(current.hasSuffix(" provider: failed url https://x.test/v2?key=<redacted>&q=1 second line\n"))
        #expect(!current.contains("SECRET"))
        #expect(!old.contains("SECRET"))
        #expect(!old.isEmpty)
        #expect(!old.contains("line-0 "))
        #expect(current.utf8.count <= 300)
    }

    @Test("a deleted popguy.log is recreated: the next line lands in a new popguy.log")
    func logReopensDeletedFile() throws {
        let directory = Self.makeTempDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let log = DiagnosticsLog(directory: directory)

        log.log("test", "first")
        try FileManager.default.removeItem(at: log.currentLogURL)
        log.log("test", "second")

        let (current, _) = log.contents()
        #expect(current.hasSuffix(" test: second\n"))
        #expect(!current.contains("first"))
    }

    @Test("log caps a message at 2,000 characters and sanitizes the category")
    func logCapsMessageAndSanitizesCategory() throws {
        let directory = Self.makeTempDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let log = DiagnosticsLog(directory: directory)

        log.log("app", String(repeating: "a", count: 5_000))
        log.log("bad\ncat: x", "ok")

        let lines = log.contents().current.split(separator: "\n", omittingEmptySubsequences: false)
        #expect(lines.count == 3)
        let message = try #require(lines[0].range(of: " app: ").map { lines[0][$0.upperBound...] })
        #expect(message.count <= 2_001)
        #expect(message.hasSuffix("…"))
        #expect(lines[1].hasSuffix(" bad-cat--x: ok"))

        // A Google key straddling the cut is redacted whole, never left as a prefix.
        let straddling = String(repeating: "b ", count: 995) + "AIzaSTRADDLESECRET0123456789abcdefghij"
        log.log("app", straddling)
        let last = log.contents().current.split(separator: "\n").last.map(String.init) ?? ""
        #expect(!last.contains("AIza"))
        #expect(!last.contains("STRADDLE"))
    }

    @Test("the shared log is disabled in the unit-test host, and a disabled log writes nothing")
    func sharedLogDisabledInTestHost() {
        // Never calls DiagnosticsLog.shared.log: on a build without the guard
        // that would write the developer's real log file.
        #expect(DiagnosticsLog.shared.isEnabled == false)

        let directory = Self.makeTempDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let log = DiagnosticsLog(directory: directory, isEnabled: false)
        log.log("test", "never written")
        #expect(!FileManager.default.fileExists(atPath: log.currentLogURL.path))
    }

    // MARK: - (e) Session marker

    @Test("session marker reports the previous start time only when the last run did not end")
    func sessionMarker() {
        let directory = Self.makeTempDirectory()
        defer { try? FileManager.default.removeItem(at: directory) }
        let marker = SessionMarker(url: directory.appendingPathComponent("PopGuy/session.running"))
        let first = Date(timeIntervalSince1970: 1_800_000_000)

        #expect(marker.begin(now: first) == nil)
        #expect(marker.begin(now: first.addingTimeInterval(60)) == first)
        marker.end()
        #expect(marker.begin(now: first.addingTimeInterval(120)) == nil)
    }

    private static func makeTempDirectory() -> URL {
        FileManager.default.temporaryDirectory
            .appendingPathComponent("DiagnosticsTests-" + UUID().uuidString, isDirectory: true)
    }

    private static func decodedBody(_ url: URL) -> String? {
        URLComponents(url: url, resolvingAgainstBaseURL: false)?
            .queryItems?
            .first { $0.name == "body" }?
            .value
    }
}
