// DiagnosticsFormat.swift
// PopGuy
//
// Pure text formatting for the diagnostics log: error summaries, scrubbing,
// the system-info header, the exported report and the prefilled issue URL.
// Nothing here reads files or app state. Output is metadata only: an error is
// reduced to its case, HTTP status or error domain + code, never its message,
// description or response body.

import Foundation

// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated enum DiagnosticsFormat {

    /// Cap on the percent-encoded issue body (GitHub rejects URLs near 8 KB).
    static let issueBodyLimit = 6_000
    /// Cap on each free-text header field, in Unicode scalars.
    static let headerFieldLimit = 80
    private static let asciiAlphanumerics =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
    static let truncationNote = "(truncated, see the exported log)"
    private static let issueBaseURL = "https://github.com/Coprimal/PopGuy/issues/new"

    // MARK: - Error summary

    /// A short, content-free description of an error: case name, HTTP status,
    /// error domain + code, or the type name. Never a message or a body.
    static func errorSummary(_ error: Error) -> String {
        switch error {
        case let error as ProviderError:
            return providerSummary(error)
        case let error as MLXHelperError:
            return mlxSummary(error)
        case let error as ScreenshotError:
            switch error {
            case .displayNotFound: return "displayNotFound"
            case .captureFailed: return "captureFailed"
            }
        case let error as PopClipReadError:
            switch error {
            case .configNotFound: return "configNotFound"
            case .unsupportedFormat: return "unsupportedFormat"
            case .tooLarge: return "tooLarge"
            case .malformed: return "malformed"
            }
        case let error as DictionaryLookupError:
            // Case name only: `network` and `decoding` carry free text.
            switch error {
            case .notFound: return "DictionaryLookupError notFound"
            case .network: return "DictionaryLookupError network"
            case .rateLimited: return "DictionaryLookupError rateLimited"
            case .decoding: return "DictionaryLookupError decoding"
            }
        case is CancellationError:
            return "cancelled"
        case let error as any CustomNSError:
            // URLError, CocoaError, POSIXError...: domain + code only. The
            // user info (which can hold a failing URL with a key) is dropped.
            return "\(type(of: error).errorDomain) \(error.errorCode)"
        default:
            // A real Foundation error object (not a bridged Swift error).
            if type(of: error) is NSError.Type {
                let nsError = error as NSError
                return "\(nsError.domain) \(nsError.code)"
            }
            return String(describing: type(of: error))
        }
    }

    /// A user or system cancel (Swift concurrency or URLSession), which hooks
    /// never log as a failure.
    static func isCancellation(_ error: Error) -> Bool {
        error is CancellationError || (error as? URLError)?.code == .cancelled
    }

    /// A model id for a log line: kept when it is an identifier of 1 to 80
    /// characters from `A-Z a-z 0-9 . _ : / @ + -`, else `custom` (free text,
    /// or a name with spaces or `~`); an empty one is `none`. An absolute path
    /// made only of those characters is kept; the log's scrub still turns the
    /// home folder into `~`.
    static func safeModel(_ model: String) -> String {
        if model.isEmpty { return "none" }
        let allowed = CharacterSet(charactersIn: asciiAlphanumerics + "._:/@+-")
        let scalars = model.unicodeScalars
        guard scalars.count <= 80, scalars.allSatisfy({ allowed.contains($0) }) else { return "custom" }
        return model
    }

    private static func providerSummary(_ error: ProviderError) -> String {
        switch error {
        case .transport: return "transport"
        case .httpError(let statusCode, _): return "httpError \(statusCode)"
        case .decodingFailed: return "decodingFailed"
        case .missingOption: return "missingOption"
        case .unexpectedResponse: return "unexpectedResponse"
        case .apiError(let kind, _): return "apiError \(sanitizedKind(kind))"
        }
    }

    private static func mlxSummary(_ error: MLXHelperError) -> String {
        switch error {
        case .unsupported: return "unsupported"
        case .helperNotFound: return "helperNotFound"
        case .launchFailed: return "launchFailed"
        case .ipcError: return "ipcError"
        case .processExited: return "processExited"
        case .startupTimeout: return "startupTimeout"
        }
    }

    /// The API's error kind is an identifier such as "overloaded_error"; keep
    /// identifier characters only and cap its length so no message slips in.
    private static func sanitizedKind(_ kind: String) -> String {
        let allowed = CharacterSet(charactersIn: asciiAlphanumerics + "_.-")
        let kept = String(kind.unicodeScalars.filter { allowed.contains($0) }.prefix(40))
        return kept.isEmpty ? "unknown" : kept
    }

    // MARK: - Scrub

    private static let redacted = "<redacted>"

    /// Secret-looking names. Matched anywhere in a word, so `x-api-key`,
    /// `access_token` and `client_secret` are covered.
    private static let secretNames = "api[-_]?key|token|secret|password|key"

    /// Redaction rules, applied in this order (Windows mirrors them byte for byte).
    /// Letters match case-insensitively unless noted. "Name" is `authorization`
    /// or one of `secretNames`; "separator" is an optional `\`, an optional quote,
    /// then `:` or `=`; "value" is a run of characters other than whitespace,
    /// `&`, `"`, `'` and `\`. Whitespace inside a rule is spaces and tabs only,
    /// so no rule reaches into the next line.
    /// 1. URL userinfo: `scheme://` up to the last `@` before any whitespace,
    ///    `/`, `?` or `#` becomes `scheme://<redacted>@`.
    /// 2. Name, separator, then a quoted value (`\` escapes allowed inside):
    ///    the text between the quotes is redacted (`key="a b"`,
    ///    `"api_key":"v"`); single quotes become double quotes.
    /// 3. `authorization`, separator, an optional `\` and quote, then a value:
    ///    a `Basic`, `Bearer` or `Digest` scheme plus spaces or tabs is kept and
    ///    the value after it is redacted; any other scheme word (an ASCII letter,
    ///    then `[a-z0-9_-]` characters, then spaces or tabs) is redacted with the
    ///    value (`Authorization: Token v`, `Authorization: DeepL-Auth-Key v`).
    /// 4. One of `secretNames`, separator, an optional `\` and quote, an optional
    ///    `Bearer`, `Basic`, `Digest`, `Token` or `DeepL-Auth-Key` scheme plus
    ///    spaces or tabs (kept), then a value: the value is redacted
    ///    (`x-api-key: v`, `token=v&q=1`, `token: Bearer v`, a quoted value cut
    ///    before its closing quote).
    /// 5. `Bearer` or `DeepL-Auth-Key` at a word boundary, then spaces or tabs:
    ///    the scheme word and the spaces are kept, and the run of characters
    ///    other than whitespace, `"` and `'` after them is redacted.
    /// 6. `sk-` keys (case-sensitive): `sk-` plus `[A-Za-z0-9_-]` characters when
    ///    no ASCII letter or digit comes just before it, or anywhere `sk-` plus
    ///    16 or more of them that include at least one digit `[0-9]`.
    /// 7. Google keys (case-sensitive): `AIza` plus 30 or more `[A-Za-z0-9_-]`.
    /// 8. The home folder path (case-sensitive), as whole path components,
    ///    becomes `~`.
    /// Idempotent, so it can run at write time and again at export.
    static func scrub(_ text: String, homePath: String = NSHomeDirectory()) -> String {
        var result = text
        for rule in scrubRules {
            result = replace(rule.regex, in: result, with: rule.template)
        }

        let home = homePath.hasSuffix("/") ? String(homePath.dropLast()) : homePath
        if !home.isEmpty {
            let regex = home == defaultHome.path ? defaultHome.regex : homeRegex(home)
            if let regex {
                result = replace(regex, in: result, with: "~")
            }
        }
        return result
    }

    /// Rules 1 to 7, compiled once (an NSRegularExpression is immutable and safe
    /// to share across threads). A pattern that fails to compile is skipped.
    private static let scrubRules: [(regex: NSRegularExpression, template: String)] = {
        let separator = #"\\?["']?[ \t]*[:=][ \t]*"#
        let openQuote = #"(?:\\?["'])?"#
        let value = #"[^\s&"'\\]+"#
        let rules: [(pattern: String, template: String, caseInsensitive: Bool)] = [
            (#"([a-z][a-z0-9+.-]*://)[^\s/?#]+@"#, "$1" + redacted + "@", true),
            (
                "(authorization|\(secretNames))(" + separator + ")"
                    + #"(?:"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*')"#,
                "$1$2\"" + redacted + "\"", true
            ),
            (
                "(authorization" + separator + openQuote + ")(?:((?:basic|bearer|digest)[ \\t]+)|[a-z][a-z0-9_-]*[ \\t]+)?" + value,
                "$1$2" + redacted, true
            ),
            (
                "((?:\(secretNames))" + separator + openQuote
                    + "(?:(?:bearer|basic|digest|token|deepl-auth-key)[ \\t]+)?)" + value,
                "$1" + redacted, true
            ),
            (#"\b((?:Bearer|DeepL-Auth-Key)[ \t]+)[^\s"']+"#, "$1" + redacted, true),
            (
                #"(?<![A-Za-z0-9])sk-[A-Za-z0-9_-]+|sk-(?=[A-Za-z_-]*[0-9])[A-Za-z0-9_-]{16,}"#,
                redacted, false
            ),
            (#"AIza[A-Za-z0-9_-]{30,}"#, redacted, false),
        ]
        return rules.compactMap { rule in
            compile(rule.pattern, caseInsensitive: rule.caseInsensitive).map { ($0, rule.template) }
        }
    }()

    /// How many of rules 1 to 7 compiled (all 7 unless a pattern is broken).
    static var scrubRuleCount: Int { scrubRules.count }

    /// Rule 8 for this user's home folder, compiled once; other homes (tests)
    /// compile per call.
    private static let defaultHome: (path: String, regex: NSRegularExpression?) = {
        let home = NSHomeDirectory()
        let path = home.hasSuffix("/") ? String(home.dropLast()) : home
        return (path, path.isEmpty ? nil : homeRegex(path))
    }()

    private static func homeRegex(_ home: String) -> NSRegularExpression? {
        // Only whole path components: "/Users/ann" must not match "/Users/anna".
        compile(NSRegularExpression.escapedPattern(for: home) + #"(?=/|[^A-Za-z0-9._-]|$)"#, caseInsensitive: false)
    }

    private static func compile(_ pattern: String, caseInsensitive: Bool) -> NSRegularExpression? {
        try? NSRegularExpression(pattern: pattern, options: caseInsensitive ? [.caseInsensitive] : [])
    }

    private static func replace(_ regex: NSRegularExpression, in text: String, with template: String) -> String {
        let range = NSRange(text.startIndex..., in: text)
        return regex.stringByReplacingMatches(in: text, range: range, withTemplate: template)
    }

    // MARK: - Header and report

    /// The system-info block shared by the export and the issue URL.
    static func header(_ info: SystemInfo, generated: Date) -> String {
        header(info, generated: generated, actionLimit: nil)
    }

    /// `actionLimit` keeps only the first N action lines and adds the
    /// truncation note when lines were dropped. Every free-text field goes
    /// through `field`, and the whole block through `scrub`.
    private static func header(_ info: SystemInfo, generated: Date, actionLimit: Int?) -> String {
        var lines = [
            "PopGuy diagnostics",
            "App: \(field(info.appVersion)) (build \(field(info.build)))",
            "Platform: \(field(info.platformLine)) (\(field(info.arch)))",
            "Locale: \(field(info.locale))",
            field(info.permissionsLine),
        ]

        if info.actions.isEmpty {
            lines.append("Actions: none")
        } else {
            lines.append("Actions:")
            let shown = actionLimit.map { Array(info.actions.prefix($0)) } ?? info.actions
            for action in shown {
                let state = action.enabled ? "on" : "off"
                lines.append("  \(field(action.name)): \(field(action.provider)) / \(field(action.model)) (\(state))")
            }
            if shown.count < info.actions.count {
                lines.append("  " + truncationNote)
            }
        }

        lines.append("Follow-up: \(info.followUpProvider.map(field) ?? "none")")
        let keys = info.keyedProviders.isEmpty ? "none" : info.keyedProviders.map(field).joined(separator: ", ")
        lines.append("Keys saved: \(keys)")
        lines.append("Custom actions: \(info.customActionCount)")
        lines.append("Generated: \(iso8601(generated))")
        return scrub(lines.joined(separator: "\n"))
    }

    /// One free-text header value made safe for a single line in a Markdown
    /// code block: control and line-separator characters (Unicode Cc, Cf, Zl,
    /// Zp) become spaces, backticks are removed, the text is scrubbed, then cut
    /// to `headerFieldLimit` Unicode scalars. Scrubbing before the cut keeps a
    /// secret from being cut below its pattern's minimum length.
    private static func field(_ value: String) -> String {
        let unsafe = CharacterSet.controlCharacters.union(.newlines)
        var scalars = String.UnicodeScalarView()
        for scalar in value.unicodeScalars where scalar != "`" {
            scalars.append(unsafe.contains(scalar) ? " " : scalar)
        }
        let scrubbed = scrub(String(scalars))
        return String(String.UnicodeScalarView(scrubbed.unicodeScalars.prefix(headerFieldLimit)))
    }

    /// The exported text: header, then both log files, each scrubbed.
    static func report(info: SystemInfo, current: String, old: String, generated: Date) -> String {
        [
            header(info, generated: generated),
            "",
            "--- popguy.log ---",
            section(current),
            "--- popguy.old.log ---",
            section(old),
        ].joined(separator: "\n") + "\n"
    }

    private static func section(_ text: String) -> String {
        let trimmed = text.trimmingCharacters(in: .newlines)
        return trimmed.isEmpty ? "(none)" : scrub(trimmed)
    }

    /// ISO 8601 in local time with its UTC offset, the same style as log lines.
    static func iso8601(_ date: Date) -> String {
        iso8601Lock.lock()
        defer { iso8601Lock.unlock() }
        // Re-read the zone on every call, so a time zone change shows in the next line.
        let zone = TimeZone.current
        if iso8601Formatter.timeZone != zone {
            iso8601Formatter.timeZone = zone
        }
        return iso8601Formatter.string(from: date)
    }

    /// One cached formatter; `iso8601Lock` guards every use, since setting its
    /// time zone is a mutation.
    private static let iso8601Lock = NSLock()
    nonisolated(unsafe) private static let iso8601Formatter = ISO8601DateFormatter()

    // MARK: - Issue URL

    /// A new-issue URL prefilled with a short prompt and the header. Never log
    /// lines. The percent-encoded body stays within `issueBodyLimit` characters:
    /// action lines are dropped from the end when it would not.
    static func issueURL(info: SystemInfo, generated: Date) -> URL {
        let encoded = cappedEncodedIssueBody(info, generated: generated)
        return URL(string: issueBaseURL + "?body=" + encoded)
            ?? URL(string: issueBaseURL)!
    }

    /// Strict ASCII set: `&`, `+`, `=` and `#` in a model name must not cut the
    /// body, and non-ASCII text must be escaped for older URL parsing.
    private static func percentEncoded(_ text: String) -> String {
        let allowed = CharacterSet(charactersIn: asciiAlphanumerics + "-._~")
        return text.addingPercentEncoding(withAllowedCharacters: allowed) ?? ""
    }

    /// The encoded issue body with as many action lines as fit in `issueBodyLimit`.
    private static func cappedEncodedIssueBody(_ info: SystemInfo, generated: Date) -> String {
        let full = percentEncoded(issueBody(header(info, generated: generated, actionLimit: nil)))
        if full.count <= issueBodyLimit { return full }

        // Largest number of action lines that still fits (binary search).
        var low = 0
        var high = info.actions.count - 1
        var best = issueBody(header(info, generated: generated, actionLimit: 0))
        while low <= high {
            let mid = (low + high) / 2
            let candidate = issueBody(header(info, generated: generated, actionLimit: mid))
            if percentEncoded(candidate).count <= issueBodyLimit {
                best = candidate
                low = mid + 1
            } else {
                high = mid - 1
            }
        }
        // Last resort: shorten the decoded text, never the encoded one, so no
        // `%XX` escape or UTF-8 sequence is cut.
        var encoded = percentEncoded(best)
        while encoded.count > issueBodyLimit, !best.isEmpty {
            best.removeLast()
            encoded = percentEncoded(best)
        }
        return encoded
    }

    private static func issueBody(_ header: String) -> String {
        """
        **What happened?**


        **Steps to reproduce**
        1.

        Please attach the file from Settings → About → Export Logs… (it holds no selected text; please check it before posting).

        ```
        \(header)
        ```
        """
    }
}
