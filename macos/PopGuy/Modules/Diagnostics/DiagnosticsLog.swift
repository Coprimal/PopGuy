// DiagnosticsLog.swift
// PopGuy
//
// The append-only diagnostics file log: ~/Library/Logs/PopGuy/popguy.log, rotated
// to popguy.old.log at 1 MB. One event = one line,
// `<ISO 8601 local time with offset> <category>: <scrubbed message>`.
// Callers pass metadata only (states, counts, error summaries), never selected
// text or keys; every message is scrubbed again and then cut to `messageLimit`
// characters before it is written, and the category keeps `[a-z0-9_-]` only.
//
// Writes are synchronous (no Task hop), so `log` is safe to call from app
// termination. Nothing here throws: a folder or file that cannot be created or
// written makes the call a silent no-op.

import Foundation

/// Thread safety: every mutable stored property is read and written only while
/// holding `lock` (an NSLock), which is the invariant behind `@unchecked Sendable`,
/// the same pattern as `RegexCache` in CustomAction.swift.
nonisolated final class DiagnosticsLog: @unchecked Sendable {

    /// Disabled in the unit-test host, so tests that reach the hooks never write
    /// the developer's real log; tests use their own `init(directory:)` logs.
    static let shared = DiagnosticsLog(
        directory: defaultDirectory,
        isEnabled: ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] == nil
    )

    /// False makes `log` a no-op.
    let isEnabled: Bool
    let folderURL: URL
    let currentLogURL: URL
    let oldLogURL: URL

    /// Cap on one line's message, in characters, after scrubbing.
    static let messageLimit = 2_000
    private static let categoryCharacters = CharacterSet(charactersIn: "abcdefghijklmnopqrstuvwxyz0123456789_-")

    private let maxBytes: Int
    private let lock = NSLock()
    /// Opened lazily on the first write; nil while closed or when it cannot be opened.
    private var handle: FileHandle?
    /// Size of `popguy.log` in bytes while `handle` is open.
    private var bytes = 0

    init(directory: URL, maxBytes: Int = 1_048_576, isEnabled: Bool = true) {
        self.isEnabled = isEnabled
        folderURL = directory
        currentLogURL = directory.appendingPathComponent("popguy.log")
        oldLogURL = directory.appendingPathComponent("popguy.old.log")
        self.maxBytes = maxBytes
    }

    deinit {
        try? handle?.close()
    }

    private static var defaultDirectory: URL {
        let library = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library")
        return library.appendingPathComponent("Logs/PopGuy", isDirectory: true)
    }

    // MARK: - Writing

    /// Appends one line. Newlines inside `message` become spaces, a message
    /// longer than `messageLimit` characters is cut and ends with `…`, and any
    /// category character outside `[a-z0-9_-]` becomes `-`.
    func log(_ category: String, _ message: String) {
        guard isEnabled else { return }
        // One line first, then scrub: scrub rules never cross a line break, so a
        // secret split across lines is caught once it is joined. Scrub before the
        // final cut, so a secret straddling the cut is redacted whole; the
        // pre-cap (4x the limit) only bounds the regex work on huge messages, and
        // anything it drops lies past the final cut anyway.
        let joined = message.components(separatedBy: .newlines).joined(separator: " ")
        var oneLine = DiagnosticsFormat.scrub(String(joined.prefix(Self.messageLimit * 4)))
        if oneLine.count > Self.messageLimit {
            oneLine = String(oneLine.prefix(Self.messageLimit)) + "…"
        }
        let line = "\(DiagnosticsFormat.iso8601(Date())) \(Self.sanitizedCategory(category)): \(oneLine)\n"
        let data = Data(line.utf8)

        lock.lock()
        defer { lock.unlock() }

        // The file was deleted under the open handle (for example from the
        // Finder): drop the handle so the write below recreates popguy.log.
        if handle != nil, !FileManager.default.fileExists(atPath: currentLogURL.path) {
            close()
        }
        // Rotate before the write, so the newest line always lands in the fresh
        // popguy.log. An empty file is never rotated, even for an oversized line.
        guard openIfNeeded() != nil else { return }
        if bytes > 0, bytes + data.count > maxBytes {
            rotate()
        }
        guard let handle = openIfNeeded() else { return }
        do {
            try handle.write(contentsOf: data)
            bytes += data.count
        } catch {
            // Drop the handle; the next call reopens (and re-measures) the file.
            close()
        }
    }

    private static func sanitizedCategory(_ category: String) -> String {
        var scalars = String.UnicodeScalarView()
        for scalar in category.unicodeScalars {
            scalars.append(categoryCharacters.contains(scalar) ? scalar : "-")
        }
        return String(scalars)
    }

    // MARK: - Reading

    /// Both files' text; an empty string for a missing file. Reads from disk, so
    /// callers run it off the main thread.
    func contents() -> (current: String, old: String) {
        lock.lock()
        defer { lock.unlock() }
        return (Self.read(currentLogURL), Self.read(oldLogURL))
    }

    private static func read(_ url: URL) -> String {
        guard let data = try? Data(contentsOf: url) else { return "" }
        return String(decoding: data, as: UTF8.self)
    }

    // MARK: - Lock-held helpers

    /// Opens popguy.log for appending, creating the folder and the file when
    /// missing, and rotates first when the existing file is already over the cap.
    private func openIfNeeded() -> FileHandle? {
        if let handle { return handle }
        let fileManager = FileManager.default
        do {
            try fileManager.createDirectory(at: folderURL, withIntermediateDirectories: true)
        } catch {
            return nil
        }

        if let size = Self.fileSize(currentLogURL), size >= maxBytes {
            moveCurrentToOld()
        }
        if !fileManager.fileExists(atPath: currentLogURL.path) {
            guard fileManager.createFile(atPath: currentLogURL.path, contents: nil) else { return nil }
        }
        guard let opened = try? FileHandle(forWritingTo: currentLogURL) else { return nil }
        guard let end = try? opened.seekToEnd() else {
            try? opened.close()
            return nil
        }
        handle = opened
        bytes = Int(end)
        return opened
    }

    private func rotate() {
        close()
        moveCurrentToOld()
    }

    /// popguy.log becomes popguy.old.log, replacing the previous old file.
    private func moveCurrentToOld() {
        let fileManager = FileManager.default
        try? fileManager.removeItem(at: oldLogURL)
        do {
            try fileManager.moveItem(at: currentLogURL, to: oldLogURL)
        } catch {
            // Never keep growing a file that cannot be rotated.
            try? fileManager.removeItem(at: currentLogURL)
        }
    }

    private func close() {
        try? handle?.close()
        handle = nil
        bytes = 0
    }

    private static func fileSize(_ url: URL) -> Int? {
        let attributes = try? FileManager.default.attributesOfItem(atPath: url.path)
        return (attributes?[.size] as? NSNumber)?.intValue
    }
}
