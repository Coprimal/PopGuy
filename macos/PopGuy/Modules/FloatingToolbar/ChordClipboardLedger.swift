// ChordClipboardLedger.swift
// PopGuy
//
// Who restores the user's pre-chord clipboard when Cmd+C+C chords overlap.
//
// Each chord snapshots the clipboard on its arming Cmd+C. A second chord that
// fires while the first is still capturing, or inside the first one's restore
// delay, snapshots a board that already holds the first chord's copy of the
// selection. Restoring that newer snapshot last would leave the selection on
// the clipboard and lose the user's original contents.
//
// The ledger keeps the OLDEST snapshot that is not restored yet and makes the
// newest chord its owner. Only the owner restores it, exactly once; a chord
// superseded by a newer snapshot-holding chord restores nothing.

import Foundation

@MainActor
final class ChordClipboardLedger {

    /// Identifies one chord's claim on the pending snapshot.
    struct Token: Equatable {
        fileprivate let id: Int
    }

    /// The oldest pre-chord snapshot not yet written back.
    private var pending: PasteboardSnapshot?
    /// The id of the chord that restores `pending`, if any.
    private var ownerID: Int?
    private var nextID = 0

    /// Registers a chord's pre-chord snapshot and makes the chord the owner.
    ///
    /// When a snapshot is already pending (an earlier chord is still in
    /// flight or in its restore delay), the older snapshot is kept and the
    /// new one dropped: the new one was taken after the earlier chord's copy.
    ///
    /// A nil snapshot (a trigger that never touched the clipboard, such as
    /// the chord replacement shortcut) returns nil and changes nothing, so
    /// it can never take ownership away from a snapshot-holding chord: that
    /// chord still restores at its exit, even when the nil trigger cancels it.
    func begin(_ snapshot: PasteboardSnapshot?) -> Token? {
        guard let snapshot else { return nil }
        nextID &+= 1
        if pending == nil { pending = snapshot }
        ownerID = nextID
        return Token(id: nextID)
    }

    /// Returns the pending snapshot and clears the slot when `token` still
    /// owns it; nil otherwise (no token, a newer chord owns it, or it was
    /// already restored). The caller writes the result to the pasteboard
    /// with no suspension in between.
    func claimRestore(_ token: Token?) -> PasteboardSnapshot? {
        guard let token, token.id == ownerID else { return nil }
        let snapshot = pending
        pending = nil
        ownerID = nil
        return snapshot
    }
}
