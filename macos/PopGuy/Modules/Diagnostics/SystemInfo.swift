// SystemInfo.swift
// PopGuy
//
// The metadata shown at the top of a diagnostics export and in a prefilled
// GitHub issue. Holds names, versions and counts only: never key values,
// custom action titles, base URLs or any user text.

import Foundation

// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated struct SystemInfo: Sendable, Equatable {

    /// One built-in action: its provider and model, and whether it is on.
    nonisolated struct ActionLine: Sendable, Equatable {
        var name: String
        /// Provider display name (e.g. "Anthropic").
        var provider: String
        var model: String
        var enabled: Bool
    }

    var appVersion: String
    var build: String
    /// OS name and version, e.g. "macOS 26.2".
    var platformLine: String
    /// CPU architecture, e.g. "arm64".
    var arch: String
    var locale: String
    /// e.g. "Accessibility: granted · Screen Recording: not granted".
    var permissionsLine: String
    var actions: [ActionLine]
    /// Follow-up provider display name; nil when none is set.
    var followUpProvider: String?
    /// Display names of the providers that have a saved key. Never key values.
    var keyedProviders: [String]
    /// Number of custom actions (count only, never their titles).
    var customActionCount: Int
}
