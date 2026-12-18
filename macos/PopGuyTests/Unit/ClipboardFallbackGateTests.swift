// ClipboardFallbackGateTests.swift
// PopGuyTests
//
// Unit tests for the pure `shouldAttemptClipboardFallback(...)` helper in
// SelectionEvent.swift. No AppKit, no AX, no pasteboard — pure value logic.
// These tests run headlessly without a running UI environment.

import Testing
import AppKit
import CoreGraphics
@testable import PopGuy

@Suite("shouldAttemptClipboardFallback()")
@MainActor
struct ClipboardFallbackGateTests {

    // Release point for a real drag — non-nil satisfies the drag check.
    let dragPoint = CGPoint(x: 400, y: 300)

    // MARK: - Gate passes (all three conditions met)

    @Test("real drag in allowlisted editor on mouse-up path: gate passes")
    func realDragInAllowlistedEditor() {
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: true,
            mouseReleasePoint: dragPoint,
            usesClipboardFallback: true
        ) == true)
        // Clipboard hygiene: a cancelled capture never runs ⌘C, even when the
        // drag gate would pass.
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: true,
            mouseReleasePoint: dragPoint,
            usesClipboardFallback: true,
            captureCancelled: true
        ) == false)
    }

    // MARK: - Copy-only apps (WeChat, issue #20)

    @Test("copy-only app: a drag or a double-click copies, a bare click or the keyboard never")
    func copyOnlySelectionApp() {
        // Drag.
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: true, mouseReleasePoint: dragPoint, usesClipboardFallback: false,
            usesCopyOnlySelection: true
        ) == true)
        // Double-click (its release point may be nil).
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: true, mouseReleasePoint: nil, usesClipboardFallback: false,
            isDoubleClick: true, usesCopyOnlySelection: true
        ) == true)
        // Bare click.
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: true, mouseReleasePoint: nil, usesClipboardFallback: false,
            usesCopyOnlySelection: true
        ) == false)
        // Passive AX-notification / keyboard path.
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: false, mouseReleasePoint: dragPoint, usesClipboardFallback: false,
            isDoubleClick: true, usesCopyOnlySelection: true
        ) == false)
        // Cancelled.
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: true, mouseReleasePoint: nil, usesClipboardFallback: false,
            isDoubleClick: true, usesCopyOnlySelection: true, captureCancelled: true
        ) == false)
    }

    @Test("Monaco editor: a double-click never copies (an empty selection copies the line)")
    func monacoDoubleClickNeverCopies() {
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: true, mouseReleasePoint: nil, usesClipboardFallback: true,
            isDoubleClick: true
        ) == false)
    }

    // MARK: - Gate fails when any single condition is missing

    @Test("not from mouse-up (keyboard/chord path): gate fails")
    func notFromMouseUp() {
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: false,
            mouseReleasePoint: dragPoint,
            usesClipboardFallback: true
        ) == false)
    }

    @Test("bare click (mouseReleasePoint nil): gate fails")
    func bareClick() {
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: true,
            mouseReleasePoint: nil,
            usesClipboardFallback: true
        ) == false)
    }

    @Test("non-allowlisted app: gate fails")
    func nonAllowlistedApp() {
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: true,
            mouseReleasePoint: dragPoint,
            usesClipboardFallback: false
        ) == false)
    }

    // MARK: - All conditions false

    @Test("all conditions false: gate fails")
    func allFalse() {
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: false,
            mouseReleasePoint: nil,
            usesClipboardFallback: false
        ) == false)
    }

    // MARK: - Keyboard select-all in a browser

    @Test("keyboard select-all in a browser: gate passes; plain keyboard selection or non-browser: gate fails")
    func keyboardSelectAllInBrowser() {
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: false,
            mouseReleasePoint: nil,
            usesClipboardFallback: false,
            isKeyboardSelectAll: true,
            isBrowser: true
        ) == true)
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: false,
            mouseReleasePoint: nil,
            usesClipboardFallback: false,
            isKeyboardSelectAll: false,
            isBrowser: true
        ) == false)
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: false,
            mouseReleasePoint: nil,
            usesClipboardFallback: false,
            isKeyboardSelectAll: true,
            isBrowser: false
        ) == false)
    }

    // MARK: - Select-all copy: the user's own Command+C / Command+X

    @Test("Command+C and Command+X are the user's copy keys, on any layout")
    func userCopyKeys() {
        #expect(isUserCopyKey(characters: "c", flags: .command))
        #expect(isUserCopyKey(characters: "C", flags: .command))
        #expect(isUserCopyKey(characters: "x", flags: .command))
    }

    @Test("Command+A, plain C, and Command with other modifiers are not the user's copy keys")
    func notUserCopyKeys() {
        #expect(!isUserCopyKey(characters: "a", flags: .command))
        #expect(!isUserCopyKey(characters: "c", flags: []))
        #expect(!isUserCopyKey(characters: "c", flags: [.command, .shift]))
        #expect(!isUserCopyKey(characters: "c", flags: [.command, .option]))
        #expect(!isUserCopyKey(characters: nil, flags: .command))
    }

    // MARK: - Select-all copy: restore skip

    @Test(
        "restore is skipped only when the user's copy key was seen AND the pasteboard changed after our read",
        arguments: [
            (keyCountChanged: true, changeCountAtRead: 5, changeCountNow: 6, keeps: true),
            // Key count changed (e.g. our own ⌘C miscounted) but nothing wrote
            // the board after our read → restore.
            (keyCountChanged: true, changeCountAtRead: 5, changeCountNow: 5, keeps: false),
            (keyCountChanged: false, changeCountAtRead: 5, changeCountNow: 6, keeps: false),
        ]
    )
    func restoreSkipRule(row: (keyCountChanged: Bool, changeCountAtRead: Int, changeCountNow: Int, keeps: Bool)) {
        #expect(shouldKeepUserCopy(
            keyCountChanged: row.keyCountChanged,
            changeCountAtRead: row.changeCountAtRead,
            changeCountNow: row.changeCountNow
        ) == row.keeps)
    }

    // MARK: - Select-all copy: Ignored Domains

    @Test("Ignored Domains off: copy allowed, the host is never read")
    func ignoredDomainsOffNeverReadsHost() {
        var reads = 0
        #expect(selectAllCopyPassesIgnoredDomains(
            enabled: false,
            hasDomains: true,
            readHost: { reads += 1; return "bank.example" },
            isIgnoredDomain: { _ in true }
        ))
        #expect(reads == 0)
    }

    @Test("Ignored Domains on with an empty list: copy allowed, the host is never read")
    func ignoredDomainsEmptyNeverReadsHost() {
        var reads = 0
        #expect(selectAllCopyPassesIgnoredDomains(
            enabled: true,
            hasDomains: false,
            readHost: { reads += 1; return "bank.example" },
            isIgnoredDomain: { _ in true }
        ))
        #expect(reads == 0)
    }

    @Test("Ignored Domains on: an ignored host refuses the copy, another host allows it")
    func ignoredDomainsMatch() {
        #expect(!selectAllCopyPassesIgnoredDomains(
            enabled: true,
            hasDomains: true,
            readHost: { "bank.example" },
            isIgnoredDomain: { $0 == "bank.example" }
        ))
        #expect(selectAllCopyPassesIgnoredDomains(
            enabled: true,
            hasDomains: true,
            readHost: { "news.example" },
            isIgnoredDomain: { $0 == "bank.example" }
        ))
    }

    @Test("Ignored Domains on: an unreadable host refuses the copy")
    func ignoredDomainsUnreadableHost() {
        #expect(!selectAllCopyPassesIgnoredDomains(
            enabled: true,
            hasDomains: true,
            readHost: { nil },
            isIgnoredDomain: { _ in false }
        ))
    }

    // MARK: - Interaction with keyboard-selection path

    @Test("keyboard selection (fromMouseUp=false, release point non-nil): gate fails — not a mouse-up path")
    func keyboardSelectionWithReleasePoint() {
        // Even if somehow a release point is present, the keyboard path must not fire.
        #expect(shouldAttemptClipboardFallback(
            fromMouseUp: false,
            mouseReleasePoint: dragPoint,
            usesClipboardFallback: true
        ) == false)
    }
}
