// ChordClipboardLedgerTests.swift
// PopGuyTests
//
// Unit tests for `ChordClipboardLedger`: who restores the user's pre-chord
// clipboard when Cmd+C+C chords overlap. Pure logic, no pasteboard: snapshots
// are told apart by their `changeCount`.

import Testing
@testable import PopGuy

@Suite("ChordClipboardLedger")
@MainActor
struct ChordClipboardLedgerTests {

    private func snapshot(_ changeCount: Int) -> PasteboardSnapshot {
        PasteboardSnapshot(changeCount: changeCount, items: [])
    }

    @Test("A single chord restores its snapshot exactly once")
    func singleChordRestoresOnce() {
        let ledger = ChordClipboardLedger()
        let token = ledger.begin(snapshot(1))
        #expect(ledger.claimRestore(token)?.changeCount == 1)
        #expect(ledger.claimRestore(token) == nil)
    }

    @Test("Overlapping chords: only the newest restores, and it restores the oldest snapshot")
    func overlappingChordsRestoreOldestOnce() {
        let ledger = ChordClipboardLedger()
        let first = ledger.begin(snapshot(1))
        let second = ledger.begin(snapshot(2))
        #expect(ledger.claimRestore(first) == nil)
        #expect(ledger.claimRestore(second)?.changeCount == 1)
        #expect(ledger.claimRestore(second) == nil)
    }

    @Test("After a restore, a new chord owns its own snapshot")
    func newChordAfterRestoreOwnsItsSnapshot() {
        let ledger = ChordClipboardLedger()
        let first = ledger.begin(snapshot(1))
        #expect(ledger.claimRestore(first)?.changeCount == 1)
        let next = ledger.begin(snapshot(3))
        #expect(ledger.claimRestore(next)?.changeCount == 3)
    }

    @Test("A trigger without a snapshot never takes over the pending restore")
    func nilSnapshotLeavesOwnershipUnchanged() {
        let ledger = ChordClipboardLedger()
        let owner = ledger.begin(snapshot(1))
        let noSnapshot = ledger.begin(nil)
        #expect(noSnapshot == nil)
        #expect(ledger.claimRestore(noSnapshot) == nil)
        #expect(ledger.claimRestore(owner)?.changeCount == 1)
    }
}
