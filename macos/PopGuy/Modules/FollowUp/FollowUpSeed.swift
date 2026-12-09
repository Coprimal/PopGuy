// FollowUpSeed.swift
// PopGuy — FollowUp
//
// The immutable snapshot a toolbar result hands to a Follow-up window. The
// window owns its own state from then on; the shared toolbar view model is
// never read again, so a new selection cannot change an open window.
//
// Sendable value type: holds the source app's pid (resolved with the
// Accessibility API when the seed is built), never the Accessibility element.
//
// UNTRUSTED DATA: the selection and the result are plain text.

import Foundation

// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated struct FollowUpSeed: Sendable, Equatable {
    /// The text the user selected.
    let selectionText: String
    /// The first AI message: exactly what the toolbar's Copy button copies.
    let firstMessage: String
    /// Name of the action that produced the result (as recorded in history).
    let actionName: String
    /// True when that action renders a diff against the selection (Improve, Proofread).
    let isDiffCapable: Bool
    /// Bundle id of the app the selection came from.
    let sourceBundleID: String?
    /// Display name of that app, or nil when unknown.
    let sourceAppName: String?
    /// Process id of that app; nil when the source element is unknown (no Put back).
    let sourcePID: pid_t?
    /// True when the result can be pasted back into the source (an editable
    /// element of a known process), as the toolbar's Paste back.
    let canPasteBack: Bool
    /// Prompt-token values of the toolbar run; `language` is the toolbar's
    /// Translate picker language.
    let promptContext: PromptContext
    /// History record of the toolbar run that Follow-up turns append to; nil
    /// when history is off.
    let historyRecordID: UUID?
}
