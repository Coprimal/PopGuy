// SessionMarker.swift
// PopGuy
//
// The abnormal-exit marker: ~/Library/Application Support/PopGuy/session.running
// holds the start time of the running session. It is written at launch and
// deleted on a normal quit, so a marker found at the next launch means the
// previous run crashed or was killed. Nothing here throws.

import Foundation

nonisolated struct SessionMarker: Sendable {

    static let defaultURL: URL = {
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return support.appendingPathComponent("PopGuy/session.running")
    }()

    let url: URL

    init(url: URL = SessionMarker.defaultURL) {
        self.url = url
    }

    /// Returns the previous run's start time when its marker was left behind
    /// (nil after a clean exit), then records `now` as this run's start time.
    /// A marker whose text cannot be read or parsed still counts as left behind:
    /// its modification date is returned instead, or `Date.distantPast` when
    /// even that is unavailable (start time unknown).
    func begin(now: Date) -> Date? {
        let previous = leftBehindStart()
        let folder = url.deletingLastPathComponent()
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try? Data(DiagnosticsFormat.iso8601(now).utf8).write(to: url, options: .atomic)
        return previous
    }

    /// Deletes the marker (normal quit).
    func end() {
        try? FileManager.default.removeItem(at: url)
    }

    private func leftBehindStart() -> Date? {
        let fileManager = FileManager.default
        guard fileManager.fileExists(atPath: url.path) else { return nil }
        if let data = try? Data(contentsOf: url) {
            let text = String(decoding: data, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
            if let date = ISO8601DateFormatter().date(from: text) {
                return date
            }
        }
        let attributes = try? fileManager.attributesOfItem(atPath: url.path)
        return (attributes?[.modificationDate] as? Date) ?? .distantPast
    }
}
