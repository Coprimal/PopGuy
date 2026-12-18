// TextCaptureEngine.swift
// PopGuy
//
// Primary text-capture path: reads selected text from the focused AXUIElement.
//
// Strict-concurrency design:
//   TextCaptureEngine is nonisolated and stateless: its probe and capture are
//   meant to run off the main thread, on AXReadWorker's Dispatch queue, so a
//   slow or hung source app never blocks the UI. Its results are Sendable
//   value types (text, pid, editability, rect) holding no AXUIElement; the
//   main actor rebuilds a SourceElementRef from the pid. Every Accessibility
//   call is bounded by a per-element messaging timeout, and each probe or
//   capture by one wall-clock operation budget (AXBudget) checked before each
//   call: when it runs out before the answer is known the result is
//   `.timedOut`; once the text or the selection is known, the remaining
//   best-effort reads are skipped instead.

import AppKit
import ApplicationServices
import os

// MARK: - Result types

/// A reference to the AXUIElement that was the source of the selection.
/// Used in Phase 2 for paste-back into the originating element.
///
/// Isolation: @MainActor — AXUIElement crosses no actor boundaries.
@MainActor
struct SourceElementRef {
    let element: AXUIElement

    /// True when `element` is an editable text input (text field/area). Drives
    /// whether the toolbar shows "Paste back" — paste-back only lands in editable
    /// targets, so it is hidden for read-only sources (web articles, PDFs,
    /// readers). Defaults to false (read-only) when editability is unknown.
    var isEditable: Bool = false
}

/// Contextual data returned by the cheap O(1) probe when a selection is
/// confirmed present. Carries just enough to anchor the toolbar without
/// reading the selected text.
///
/// Isolation: a Sendable value (no AXUIElement), produced off the main thread.
nonisolated struct SelectionProbe: Sendable {
    /// Pid of the focused element where the selection was detected.
    let pid: pid_t
    /// Bounding rect of the selection in screen coordinates, if available.
    /// May be nil (e.g. virtual-scrolled Monaco). Toolbar falls back to
    /// mouse-pointer anchoring when nil.
    let screenRect: CGRect?
}

/// Result from the cheap O(1) probe — decided without reading the selected
/// text (`kAXSelectedTextAttribute`/`AXStringForTextMarkerRange`).
nonisolated enum ProbeResult: Sendable {
    /// Selection confirmed present (length > 0 or non-empty bounds).
    case present(SelectionProbe)
    /// Selection confirmed absent (length == 0, read succeeded).
    case absent
    /// Attribute unavailable or read failed — fall back to existing eager
    /// captureSelection so apps that can't be probed still work.
    case inconclusive
    /// The probe's operation budget ran out before an answer, or the app did
    /// not answer the first read. Callers treat it as "no capture": no ⌘C
    /// fallback, toolbar unchanged.
    case timedOut
}

/// The payload returned by TextCaptureEngine for a successful selection read.
///
/// Isolation: a Sendable value (no AXUIElement), produced off the main thread.
/// The main actor rebuilds a `SourceElementRef` from `pid` for paste-back.
nonisolated struct CapturedSelection: Sendable {
    /// Plain text of the selection. Never empty when capture succeeds.
    let text: String

    /// Pid of the element that holds the selection (the paste-back target).
    let pid: pid_t

    /// True when the source element is an editable text input (drives
    /// "Paste back"). False when unknown.
    let isEditable: Bool

    /// Bounding rect of the selection in screen coordinates, if available.
    /// Used by FloatingToolbar (Phase 2) to position the panel near the text.
    let screenRect: CGRect?
}

// MARK: - Capture result

/// Result distinguishing "captured text" from "AX succeeded but empty" from
/// "AX attribute unavailable" from "out of time". The distinction is important
/// because only the "unavailable" case should trigger clipboard fallback.
nonisolated enum CaptureResult: Sendable {
    /// AX read succeeded and returned non-empty text.
    case captured(CapturedSelection)
    /// AX read succeeded but the selection is absent or empty — no fallback.
    case emptySelection
    /// AX attribute was unavailable (err != .success) — try clipboard fallback.
    case unavailable
    /// The capture's operation budget (or the tree descent's deadline) ran out,
    /// or the app did not answer a focused-element read (hung app).
    /// Never triggers the clipboard fallback: a ⌘C queued to a stalled app
    /// could land after the clipboard restore.
    case timedOut
}

// MARK: - Operation budget

/// One wall-clock budget for a whole probe or capture, checked before each
/// Accessibility call. Per-element messaging timeouts bound one call, but a
/// capture makes many (an ancestor walk alone can make two dozen), so the
/// budget bounds their sum. Monotonic (system uptime).
nonisolated struct AXBudget: Sendable {
    /// Thrown by `check()` once the deadline has passed.
    nonisolated struct Expired: Error {}

    /// Monotonic deadline (`ProcessInfo.systemUptime` seconds).
    let deadline: TimeInterval

    init(seconds: TimeInterval) {
        deadline = ProcessInfo.processInfo.systemUptime + seconds
    }

    private init(deadline: TimeInterval) {
        self.deadline = deadline
    }

    var expired: Bool {
        ProcessInfo.processInfo.systemUptime >= deadline
    }

    /// Throws `Expired` when the deadline has passed. Call before each AX call.
    func check() throws {
        if expired { throw Expired() }
    }

    /// A sub-budget ending `seconds` from now, or at this budget's deadline
    /// when that comes first.
    func capped(at seconds: TimeInterval) -> AXBudget {
        AXBudget(deadline: min(deadline, ProcessInfo.processInfo.systemUptime + seconds))
    }
}

// MARK: - Engine

/// Reads selected text from the focused AXUIElement via the Accessibility API.
///
/// This is the primary capture path. When it returns `.unavailable`, the
/// caller should fall back to `ClipboardFallback`. When it returns
/// `.emptySelection`, no fallback should be attempted — the user has no
/// active selection and clipboard fallback would be misleading. `.timedOut`
/// means "no capture": no fallback either.
///
/// Nonisolated and stateless: callable from any thread (meant for
/// AXReadWorker's queue). Every AX call is bounded by a messaging timeout and
/// by the operation budget (`probeBudgetSeconds` / `captureBudgetSeconds`).
nonisolated struct TextCaptureEngine: Sendable {

    /// Operation budget (seconds) for one `probeSelection`. The probe runs on
    /// every selection gesture, so it stays short; past it the probe returns
    /// `.timedOut`.
    static let probeBudgetSeconds: TimeInterval = 0.5

    /// Operation budget (seconds) for one `captureSelection`, including the
    /// Electron wake walk and the tree descent. Past it the capture returns
    /// `.timedOut`.
    static let captureBudgetSeconds: TimeInterval = 2.0

    // MARK: - Public interface

    /// Attempt to read the current selection from the focused element.
    ///
    /// Returns:
    ///   - `.captured` when AX succeeds and returns non-empty text.
    ///   - `.emptySelection` when AX succeeds but selection is empty/whitespace.
    ///   - `.unavailable` when AX fails (no focus, attribute absent, not trusted).
    ///
    /// `allowsDescent` gates the AX tree descent (see `descendingSelectionCapture`)
    /// used when the focused element exposes no selection. Explicit triggers
    /// (chord, hotkey) keep the default `true`; the selection pipeline passes
    /// `true` only for a deliberate mouse gesture (drag or double-click), because
    /// a descent on every passive selection-changed notification blocked the
    /// main thread for seconds in large trees (Mail). Even when allowed, the
    /// descent gives up (`.timedOut`) after `descendDeadline`.
    ///
    /// Returns `.timedOut` when `captureBudgetSeconds` runs out before the text
    /// is read, or when the app does not answer a focused-element read (see
    /// `focusedElement`). Once the text is read, an expired budget only drops
    /// the best-effort extras (see `makeCapturedSelection`).
    func captureSelection(from pid: pid_t, allowsDescent: Bool = true) -> CaptureResult {
        let budget = AXBudget(seconds: Self.captureBudgetSeconds)
        do {
            return try captureSelection(from: pid, allowsDescent: allowsDescent, budget: budget)
        } catch {
            return .timedOut
        }
    }

    private func captureSelection(from pid: pid_t, allowsDescent: Bool, budget: AXBudget) throws -> CaptureResult {
        let appElement = AXUIElementCreateApplication(pid)
        // Bound the app element's own reads (the focused-element read below, the
        // wake-flag writes and the Electron walk). A messaging timeout is
        // per-element and does not propagate.
        AXUIElementSetMessagingTimeout(appElement, Self.axMessagingTimeout)

        // Electron/Chromium apps (VSCode, Chrome, Slack…) keep their
        // accessibility tree dormant and expose web-content selection via the
        // private text-marker API, not AXSelectedText. Gate on a curated
        // bundle-ID allowlist so native apps are never woken (the wake flags are
        // a persistent side-effect — see usesEnhancedCapture).
        let bundleID = NSRunningApplication(processIdentifier: pid)?.bundleIdentifier
        let usesEnhanced = bundleID.map(Self.usesEnhancedCapture(bundleID:)) ?? false

        // Primary path: native AXSelectedText on the focused element. Covers
        // NSTextView-backed apps (TextEdit, Notes, native fields).
        if let focused = try focusedElement(in: appElement, budget: budget, hungAppTimesOut: true) {
            // A messaging timeout set on one AXUIElement does NOT propagate to
            // other (even equal) elements, so bound the focused element's own
            // reads here — otherwise a hung app blocks the calling thread.
            AXUIElementSetMessagingTimeout(focused, Self.axMessagingTimeout)
            var rawValue: AnyObject?
            try budget.check()
            let nativeReadOK = AXUIElementCopyAttributeValue(focused, kAXSelectedTextAttribute as CFString, &rawValue) == .success
            if nativeReadOK {
                let text = rawValue as? String ?? ""
                if !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    return .captured(makeCapturedSelection(text: text, focused: focused, pid: pid, budget: budget))
                }
            }

            // Native read empty or unavailable. Before giving up, try the WebKit
            // text-marker API on the focused element / enclosing AXWebArea WITHOUT
            // waking the AX tree. Native WebKit apps (Safari, Mail, Preview, Help,
            // and other WKWebView hosts) render page text whose selection lives in
            // AXSelectedTextMarkerRange — NOT kAXSelectedTextAttribute, which is
            // empty/unsupported for rendered content. This is a harmless,
            // side-effect-free read, so — unlike the wake flags — it is NOT gated
            // on the Electron allowlist. It is the fix for "toolbar never appears
            // on normal Safari/Mail page text" and mirrors how PopClip and similar
            // tools read web selections (A11y first, no clipboard).
            if !usesEnhanced, let result = try markerCapture(focused: focused, pid: pid, budget: budget) {
                return result
            }

            // Focused element exposes no selection. Some native apps (Apple Books
            // and other readers) keep focus on a container (AXGroup) while the
            // actual selection lives on AXStaticText leaves deeper in the tree,
            // exposed via kAXSelectedTextAttribute (NOT the text-marker API and NOT
            // on an ancestor of the focused element). Descend the tree to collect
            // it — pure AX, no clipboard, mirroring how PopClip reads such apps.
            // Only when the caller allows it (explicit trigger or deliberate mouse
            // gesture), and bounded by a wall-clock deadline.
            if !usesEnhanced, allowsDescent, let result = try descendingSelectionCapture(appElement: appElement, pid: pid, budget: budget) {
                return result
            }

            // Native read succeeded but empty AND no marker selection: a genuine
            // "no selection" for a non-allowlisted app. Return .emptySelection so
            // explicit-trigger paths (chord/hotkey) do not fire a needless
            // synthetic ⌘C. When the native read itself FAILED (nativeReadOK ==
            // false, e.g. a web area that doesn't support kAXSelectedTextAttribute),
            // fall through to .unavailable so the ⌘C fallback can still run.
            if nativeReadOK, !usesEnhanced {
                return .emptySelection
            }
        }

        // Enhanced path: woken AX + text-marker read for allowlisted apps.
        if usesEnhanced, let result = try enhancedCapture(in: appElement, pid: pid, budget: budget) {
            return result
        }

        return .unavailable
    }

    /// Maximum AX nodes visited while descending to collect a selection — caps the
    /// cost of walking a large tree (Books needs ~400).
    private static let descendNodeBudget = 2000

    /// Maximum descent depth (Books exposes the selection around depth 9).
    private static let descendMaxDepth = 30

    /// Wall-clock limit (seconds) for one descent, a sub-deadline inside the
    /// capture budget. The node budget alone does not bound time: each node
    /// costs two synchronous AX reads, and in Mail a full walk took 10-20 s.
    /// Past this deadline the capture returns `.timedOut`.
    private static let descendDeadline: TimeInterval = 0.5

    /// Mutable state shared across one descent: remaining node budget and the
    /// descent's time budget (the earlier of `descendDeadline` and the capture
    /// budget).
    private nonisolated struct DescentWalk {
        var nodes: Int
        let time: AXBudget
    }

    #if DEBUG
    private static let selectionLog = Logger(subsystem: Bundle.main.bundleIdentifier ?? "PopGuy", category: "selection")
    #endif

    /// Collect a selection by descending the app's AX tree when the focused element
    /// exposes none. Some native apps (Apple Books and other readers) keep focus on
    /// a container (AXGroup) while the actual selection lives on AXStaticText leaves
    /// deeper in the tree, exposed via `kAXSelectedTextAttribute` — not the
    /// text-marker API, and not on an ancestor of the focused element. Returns
    /// `.captured` with the joined selection, or `nil` when no element reports one.
    ///
    /// Pure AX, no clipboard. Bounded by `descendNodeBudget`, `descendMaxDepth`, a
    /// per-element messaging timeout and the `descendDeadline` sub-deadline of the
    /// capture budget, checked before each AX read (so one walk overruns it by at
    /// most one read). When the deadline is hit the descent throws (the capture
    /// returns `.timedOut`), never the partial selection collected so far. Callers
    /// run it only for explicit triggers or deliberate mouse gestures (see
    /// `captureSelection`). Anchors to the mouse pointer (`screenRect: nil`) —
    /// these apps expose no usable selection rect.
    private func descendingSelectionCapture(appElement: AXUIElement, pid: pid_t, budget: AXBudget) throws -> CaptureResult? {
        var pieces: [String] = []
        #if DEBUG
        let start = ProcessInfo.processInfo.systemUptime
        #endif
        var walk = DescentWalk(nodes: Self.descendNodeBudget, time: budget.capped(at: Self.descendDeadline))
        var timedOut = false
        do {
            try collectSelectedText(from: appElement, depth: 0, walk: &walk, into: &pieces)
        } catch {
            timedOut = true
        }
        #if DEBUG
        let elapsedMs = Int((ProcessInfo.processInfo.systemUptime - start) * 1000)
        let visited = Self.descendNodeBudget - walk.nodes
        let deadlineHit = timedOut
        Self.selectionLog.debug("AX descent: \(elapsedMs, privacy: .public) ms, \(visited, privacy: .public) nodes, deadline hit: \(deadlineHit, privacy: .public)")
        #endif
        if timedOut { throw AXBudget.Expired() }
        let text = Self.assembleSelectedText(pieces)
        guard !text.isEmpty else { return nil }
        return .captured(CapturedSelection(
            text: text,
            pid: pid,
            isEditable: false,
            screenRect: nil
        ))
    }

    /// DFS pre-order (document order) collection of `kAXSelectedTextAttribute`.
    /// When an element reports a non-empty selection its subtree is PRUNED — so a
    /// container that exposes the whole selection wins in one read, and a parent +
    /// its descendants are never double-counted. Otherwise descend into children.
    /// Throws `AXBudget.Expired` once the walk's time budget has passed.
    private func collectSelectedText(from element: AXUIElement, depth: Int, walk: inout DescentWalk, into pieces: inout [String]) throws {
        guard depth < Self.descendMaxDepth, walk.nodes > 0 else { return }
        try walk.time.check()
        walk.nodes -= 1
        AXUIElementSetMessagingTimeout(element, Self.axMessagingTimeout)

        var selRaw: AnyObject?
        if AXUIElementCopyAttributeValue(element, kAXSelectedTextAttribute as CFString, &selRaw) == .success,
           let sel = selRaw as? String,
           !sel.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            pieces.append(sel)
            return  // prune — this element's selection already covers its subtree
        }

        var childrenRaw: AnyObject?
        try walk.time.check()
        guard AXUIElementCopyAttributeValue(element, kAXChildrenAttribute as CFString, &childrenRaw) == .success,
              let children = childrenRaw as? [AXUIElement] else { return }
        for child in children {
            guard walk.nodes > 0 else { return }
            try collectSelectedText(from: child, depth: depth + 1, walk: &walk, into: &pieces)
        }
    }

    /// Join per-element selected-text fragments into one string: trim each, drop
    /// empties, join with a single space. Pure/testable — nonisolated so unit tests
    /// need no main-actor hop.
    nonisolated static func assembleSelectedText(_ pieces: [String]) -> String {
        pieces
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
            .joined(separator: " ")
    }

    // MARK: - Cheap O(1) probe

    /// Checks for a selection without reading the selected text — safe to call
    /// on every left mouse-up.
    ///
    /// Primary path (native + Cursor/VSCode): `kAXSelectedTextRangeAttribute` on
    /// the focused element returns a CFRange. Length > 0 → `.present`; length ==
    /// 0 → `.absent`. Bounded by `axMessagingTimeout` — no string read.
    ///
    /// Electron fallback (allowlisted bundle ID only, when the primary read
    /// fails): sets wake flags (fire-and-forget, NO touchDescendants), reads
    /// `AXSelectedTextMarkerRange` on the focused element / enclosing AXWebArea,
    /// and uses `AXBoundsForTextMarkerRange` rect-width as the presence proxy.
    ///
    /// Returns `.inconclusive` when the attributes are unavailable — callers
    /// fall back to the existing eager `captureSelection` so no app regresses.
    ///
    /// NEVER reads `kAXSelectedTextAttribute` or `AXStringForTextMarkerRange` —
    /// those are O(size) and defeat the purpose of this probe.
    ///
    /// Returns `.timedOut` when `probeBudgetSeconds` runs out before the
    /// answer is known, or when the app does not answer the focused-element
    /// read (see `focusedElement`). Once the selected range confirms a
    /// selection, an expired budget only drops the optional rect.
    func probeSelection(from pid: pid_t) -> ProbeResult {
        let budget = AXBudget(seconds: Self.probeBudgetSeconds)
        do {
            return try probeSelection(from: pid, budget: budget)
        } catch {
            return .timedOut
        }
    }

    private func probeSelection(from pid: pid_t, budget: AXBudget) throws -> ProbeResult {
        let appElement = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(appElement, Self.axMessagingTimeout)

        // Resolve the focused element — no selection without one.
        guard let focused = try focusedElement(in: appElement, budget: budget, hungAppTimesOut: true) else {
            return .inconclusive
        }
        AXUIElementSetMessagingTimeout(focused, Self.axMessagingTimeout)
        let focusedPID = Self.pid(of: focused, fallback: pid)

        // --- Primary probe: kAXSelectedTextRangeAttribute (CFRange) ---
        // Works for native NSTextView apps AND Cursor/VSCode (returns a non-zero
        // length for real selections without needing to wake the AX tree).
        var rangeRaw: AnyObject?
        try budget.check()
        let rangeErr = AXUIElementCopyAttributeValue(
            focused,
            kAXSelectedTextRangeAttribute as CFString,
            &rangeRaw
        )

        if rangeErr == .success, let rangeRaw {
            // Guard CF type before casting — mirror selectionScreenRect pattern.
            if CFGetTypeID(rangeRaw as CFTypeRef) == AXValueGetTypeID() {
                let axVal = (rangeRaw as CFTypeRef) as! AXValue
                var cfRange = CFRange()
                if AXValueGetValue(axVal, .cfRange, &cfRange) {
                    if Self.isNonEmptyRange(cfRange) {
                        // Reuse the already-obtained range AXValue for the
                        // bounds call (avoids a second round-trip). The answer
                        // is known here, so the rect is best-effort: nil when
                        // the budget ran out, instead of the whole probe
                        // becoming `.timedOut`.
                        let rect = try? boundsForRange(rangeRaw: rangeRaw, on: focused, budget: budget)
                        return .present(SelectionProbe(
                            pid: focusedPID,
                            screenRect: rect
                        ))
                    } else {
                        // Attribute read succeeded and length == 0: no selection.
                        return .absent
                    }
                }
            }
            // AXValue type-check failed — treat as inconclusive.
            return .inconclusive
        }

        // Primary read failed (attribute absent or err). For non-allowlisted
        // apps this is truly inconclusive; for Electron apps try the marker path.
        let bundleID = NSRunningApplication(processIdentifier: pid)?.bundleIdentifier
        guard bundleID.map(Self.usesEnhancedCapture(bundleID:)) ?? false else {
            return .inconclusive
        }

        // --- Electron fallback: AXSelectedTextMarkerRange rect-width probe ---
        // Set wake flags (fire-and-forget). Explicitly do NOT run touchDescendants
        // here — that O(≤1 s) walk is what makes the probe expensive. The probe
        // must stay cheap; any probe cost is paid on every click.
        try setWakeFlags(on: appElement, budget: budget)

        // Try focused element first, then the enclosing AXWebArea.
        var markerSources = [focused]
        if let webArea = try enclosingWebArea(of: focused, budget: budget), webArea != focused {
            AXUIElementSetMessagingTimeout(webArea, Self.axMessagingTimeout)
            markerSources.append(webArea)
        }
        for source in markerSources {
            if let rect = try markerSelectionBounds(of: source, budget: budget) {
                // Non-nil, non-zero rect ≡ non-empty selection.
                if Self.isNonEmptyRect(rect) {
                    return .present(SelectionProbe(
                        pid: focusedPID,
                        screenRect: rect
                    ))
                } else {
                    // Marker range returned but bounds are empty → absent.
                    return .absent
                }
            }
        }
        // Marker read failed or returned nil on all sources → inconclusive.
        return .inconclusive
    }

    // MARK: - Probe helpers (internal static — unit-testable without a live AX tree)

    /// Returns true when the CFRange has a positive length (non-empty selection).
    /// Pure value computation — nonisolated so unit tests can call it without
    /// hopping to the main actor.
    nonisolated static func isNonEmptyRange(_ range: CFRange) -> Bool {
        range.length > 0
    }

    /// Returns true when the rect has a positive width (used as the O(1) marker
    /// presence proxy — avoids decoding AXTextMarker endpoints).
    /// Pure value computation — nonisolated so unit tests can call it without
    /// hopping to the main actor.
    nonisolated static func isNonEmptyRect(_ rect: CGRect) -> Bool {
        rect.width > 0
    }

    /// Reads `AXBoundsForTextMarkerRange` for the given element's marker range.
    /// Returns nil on any error or type-check failure. Never reads the text string.
    private func markerSelectionBounds(of element: AXUIElement, budget: AXBudget) throws -> CGRect? {
        var markerRangeRaw: AnyObject?
        try budget.check()
        guard AXUIElementCopyAttributeValue(
            element,
            AXAttr.selectedTextMarkerRange as CFString,
            &markerRangeRaw
        ) == .success, let markerRangeRaw else { return nil }

        var boundsRaw: AnyObject?
        try budget.check()
        guard AXUIElementCopyParameterizedAttributeValue(
            element,
            AXAttr.boundsForTextMarkerRange as CFString,
            markerRangeRaw as CFTypeRef,
            &boundsRaw
        ) == .success, let boundsRaw else { return nil }

        guard CFGetTypeID(boundsRaw as CFTypeRef) == AXValueGetTypeID() else { return nil }
        let axVal = (boundsRaw as CFTypeRef) as! AXValue
        var rect = CGRect.zero
        guard AXValueGetValue(axVal, .cgRect, &rect) else { return nil }
        return rect
    }

    /// Reads `kAXBoundsForRangeParameterizedAttribute` for the given range AXValue.
    /// Mirrors `selectionScreenRect` but accepts an already-obtained rangeRaw so
    /// the probe doesn't need a second round-trip to re-read the range.
    private func boundsForRange(rangeRaw: AnyObject, on element: AXUIElement, budget: AXBudget) throws -> CGRect? {
        var boundsRaw: AnyObject?
        try budget.check()
        let boundsErr = AXUIElementCopyParameterizedAttributeValue(
            element,
            kAXBoundsForRangeParameterizedAttribute as CFString,
            rangeRaw as CFTypeRef,
            &boundsRaw
        )
        guard boundsErr == .success, let boundsRaw else { return nil }
        guard CFGetTypeID(boundsRaw as CFTypeRef) == AXValueGetTypeID() else { return nil }
        let axVal = (boundsRaw as CFTypeRef) as! AXValue
        var rect = CGRect.zero
        guard AXValueGetValue(axVal, .cgRect, &rect) else { return nil }
        return rect
    }

    // MARK: - Capture paths

    /// Woken-AX + text-marker read for Electron/Chromium apps. Sets the wake
    /// flags (fire-and-forget), forces the AX tree to materialize, re-fetches
    /// the focused element, reads native AXSelectedText, then the WebKit
    /// text-marker API (on the focused element and its enclosing AXWebArea).
    ///
    /// Returns `.captured` on a non-empty read, or `nil` when nothing readable
    /// — including a readable-but-empty marker. Returning `nil` (not
    /// `.emptySelection`) lets the caller fall through to the clipboard
    /// fallback — but ONLY for the Monaco editors in `clipboardFallbackBundleIDs`
    /// (VSCode/Cursor), whose web-based editor renders a *virtual* selection the
    /// AX text-marker API does not surface, so AX reads empty even when text is
    /// selected. Browsers and other enhanced apps are marker-readable and are
    /// excluded from that gate (see `clipboardFallbackBundleIDs`). When there is
    /// genuinely no selection the fallback copies nothing and shows no toolbar, so
    /// over-reaching to `.unavailable` is harmless.
    private func enhancedCapture(in appElement: AXUIElement, pid: pid_t, budget: AXBudget) throws -> CaptureResult? {
        // Bound the app element's AX IPC round-trips (touchDescendants reads
        // children off it). A timeout on one element does NOT propagate to
        // others, so the focused element below is bounded separately.
        AXUIElementSetMessagingTimeout(appElement, Self.axMessagingTimeout)

        // Wake Chromium's accessibility tree. AXManualAccessibility is the
        // Electron flag; AXEnhancedUserInterface is required for Chrome. Both
        // are private and may be unsupported on some versions — fire-and-forget.
        try setWakeFlags(on: appElement, budget: budget)

        // Tree construction is asynchronous; touching descendants forces it to
        // materialize before we re-fetch the focused element and read. Bounded
        // by depth, a total-node budget, AND a wall-clock sub-deadline so a huge
        // or slow tree can't eat the whole capture budget.
        var nodes = Self.touchNodeBudget
        try touchDescendants(
            of: appElement,
            depth: 4,
            nodes: &nodes,
            walkTime: budget.capped(at: Self.touchDeadlineSeconds),
            budget: budget
        )

        // Same hung-app rule as the first read: a refetch the app does not
        // answer is `.timedOut`, not "no focus" (which would end as
        // `.unavailable` and start the ⌘C fallback against a hung app).
        guard let focused = try focusedElement(in: appElement, budget: budget, hungAppTimesOut: true) else { return nil }
        AXUIElementSetMessagingTimeout(focused, Self.axMessagingTimeout)

        // Native field inside the woken app (e.g. the Chrome omnibox). An empty
        // read here does NOT conclude — a web-area selection lives in the
        // text-marker range, tried next.
        var rawValue: AnyObject?
        try budget.check()
        if AXUIElementCopyAttributeValue(focused, kAXSelectedTextAttribute as CFString, &rawValue) == .success {
            let text = rawValue as? String ?? ""
            if !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                return .captured(makeCapturedSelection(text: text, focused: focused, pid: pid, budget: budget))
            }
        }

        // Web content: text-marker API on the focused element / enclosing AXWebArea.
        return try markerCapture(focused: focused, pid: pid, budget: budget)
    }

    /// Set the two Chromium/Electron wake flags on the app element
    /// (fire-and-forget; bounded by the app element's messaging timeout).
    private func setWakeFlags(on appElement: AXUIElement, budget: AXBudget) throws {
        try budget.check()
        AXUIElementSetAttributeValue(appElement, AXAttr.manualAccessibility as CFString, kCFBooleanTrue)
        try budget.check()
        AXUIElementSetAttributeValue(appElement, AXAttr.enhancedUserInterface as CFString, kCFBooleanTrue)
    }

    /// Read a web-content selection via the WebKit text-marker API on the focused
    /// element and its enclosing AXWebArea. Returns `.captured` on a non-empty
    /// read, or `nil` when no marker selection is exposed.
    ///
    /// Sets NO wake flags and runs NO `touchDescendants` walk — a plain marker
    /// read is harmless and side-effect-free, so it is safe to call directly on
    /// native WebKit apps (Safari, Mail, …) as well as from the woken Electron
    /// path. The selection lives on the AXWebArea — which is `focused` for a
    /// plain web page, or an ancestor of a focused hidden textarea in editor apps
    /// — so try the focused element first, then the enclosing area.
    private func markerCapture(focused: AXUIElement, pid: pid_t, budget: AXBudget) throws -> CaptureResult? {
        // `enclosingWebArea` bounds the IPC of every ancestor it walks (including
        // the returned web area), so the marker reads below are already timeout-safe
        // even on the ungated native path.
        var markerSources = [focused]
        if let webArea = try enclosingWebArea(of: focused, budget: budget), webArea != focused {
            markerSources.append(webArea)
        }
        for source in markerSources {
            if let markerText = try selectedTextViaMarker(of: source, budget: budget),
               !markerText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                return .captured(makeCapturedSelection(text: markerText, focused: focused, pid: pid, budget: budget))
            }
        }
        return nil
    }

    /// Walk up the AX parent chain to the enclosing AXWebArea (or return the
    /// element itself when it is already one). The web-content selection lives
    /// on the AXWebArea, even when a descendant textarea holds focus.
    private func enclosingWebArea(of element: AXUIElement, budget: AXBudget) throws -> AXUIElement? {
        var current = element
        for _ in 0 ..< 12 {
            // Bound EACH node's AX IPC before reading it. A messaging timeout is
            // per-element and does NOT propagate, so the up-to-12 ancestors walked
            // here are otherwise read at the multi-second system default. This walk
            // now runs ungated for native apps (Safari/Mail/…), so an unbounded
            // ancestor read could block for seconds on a hung WebKit host.
            AXUIElementSetMessagingTimeout(current, Self.axMessagingTimeout)
            var roleValue: AnyObject?
            try budget.check()
            if AXUIElementCopyAttributeValue(current, kAXRoleAttribute as CFString, &roleValue) == .success,
               (roleValue as? String) == "AXWebArea" {
                return current
            }
            var parentValue: AnyObject?
            try budget.check()
            guard AXUIElementCopyAttributeValue(current, kAXParentAttribute as CFString, &parentValue) == .success,
                  let parentValue,
                  CFGetTypeID(parentValue as CFTypeRef) == AXUIElementGetTypeID() else { return nil }
            current = unsafeDowncast(parentValue as CFTypeRef, to: AXUIElement.self)
        }
        return nil
    }

    /// Assemble a CapturedSelection from a focused element and its selected
    /// text. The screen rect is best-effort — commonly nil for web content, and
    /// the toolbar positions at the mouse when the rect is nil. The pid is the
    /// focused element's own (the paste-back target), or `pid` when unreadable.
    ///
    /// The text is already read, so the budget no longer decides the outcome:
    /// once it has run out, the editable check and the rect read are skipped
    /// (their budget checks throw before any AX call) and fall back to
    /// `isEditable: false` and `screenRect: nil` instead of throwing the
    /// captured text away as `.timedOut`.
    private func makeCapturedSelection(text: String, focused: AXUIElement, pid: pid_t, budget: AXBudget) -> CapturedSelection {
        CapturedSelection(
            text: text,
            pid: Self.pid(of: focused, fallback: pid),
            isEditable: (try? isElementEditable(focused, budget: budget)) ?? false,
            screenRect: try? selectionScreenRect(of: focused, budget: budget)
        )
    }

    /// The pid of `element` (a local read, no IPC), or `fallback` when it fails.
    private static func pid(of element: AXUIElement, fallback: pid_t) -> pid_t {
        var elementPID: pid_t = 0
        guard AXUIElementGetPid(element, &elementPID) == .success, elementPID > 0 else { return fallback }
        return elementPID
    }

    /// AX roles that identify an editable text input.
    private static let editableRoles: Set<String> = [
        kAXTextFieldRole as String,
        kAXTextAreaRole as String,
        kAXComboBoxRole as String,
    ]

    /// Whether `element` is an editable text input. Editable web pages focus the
    /// AXWebArea (read-only here) while editor apps focus a hidden AXTextArea, so
    /// checking the focused element discriminates "inside an input" correctly.
    /// `focused` already has a messaging timeout set by the caller.
    private func isElementEditable(_ element: AXUIElement, budget: AXBudget) throws -> Bool {
        // Primary: can the value be written? Editable fields report
        // kAXValueAttribute as settable; read-only content does not.
        var settable: DarwinBoolean = false
        try budget.check()
        if AXUIElementIsAttributeSettable(element, kAXValueAttribute as CFString, &settable) == .success,
           settable.boolValue {
            return true
        }
        // Fallback: role-based for inputs that don't report settable.
        var roleValue: AnyObject?
        try budget.check()
        guard AXUIElementCopyAttributeValue(element, kAXRoleAttribute as CFString, &roleValue) == .success,
              let role = roleValue as? String else { return false }
        return Self.editableRoles.contains(role)
    }

    // MARK: - AX helpers

    /// The app's focused element, or nil when it cannot be read.
    ///
    /// `hungAppTimesOut`: set on every focused-element read of a probe or
    /// capture (the first read, and the Electron refetch). An
    /// Accessibility messaging timeout surfaces as `cannotComplete`. Only when
    /// the read itself took at least `hungReadMinimumSeconds` (close to the
    /// messaging timeout) does it mean the app is not answering: it then throws
    /// `AXBudget.Expired` (the probe or capture returns `.timedOut`) instead of
    /// reporting "no focus", which would map to `.inconclusive` /
    /// `.unavailable` and could start the ⌘C fallback against a hung app. A
    /// `cannotComplete` returned well before the messaging timeout, and other
    /// errors, keep returning nil.
    private func focusedElement(in appElement: AXUIElement, budget: AXBudget, hungAppTimesOut: Bool = false) throws -> AXUIElement? {
        var value: AnyObject?
        try budget.check()
        let readStart = ProcessInfo.processInfo.systemUptime
        let err = AXUIElementCopyAttributeValue(
            appElement,
            kAXFocusedUIElementAttribute as CFString,
            &value
        )
        if hungAppTimesOut, err == .cannotComplete,
           ProcessInfo.processInfo.systemUptime - readStart >= Self.hungReadMinimumSeconds {
            throw AXBudget.Expired()
        }
        guard err == .success, let value else { return nil }
        // Guard the CF type before casting to avoid a trap on untrusted AX data.
        guard CFGetTypeID(value as CFTypeRef) == AXUIElementGetTypeID() else { return nil }
        return unsafeDowncast(value as CFTypeRef, to: AXUIElement.self)
    }

    /// Returns the bounding rect of the selected text range in screen coordinates.
    /// Uses kAXBoundsForRangeParameterizedAttribute with the selected range.
    private func selectionScreenRect(of element: AXUIElement, budget: AXBudget) throws -> CGRect? {
        // Read the selected text range.
        var rangeValue: AnyObject?
        try budget.check()
        let rangeErr = AXUIElementCopyAttributeValue(
            element,
            kAXSelectedTextRangeAttribute as CFString,
            &rangeValue
        )
        guard rangeErr == .success, let rangeValue else { return nil }

        // Ask for the bounding rect of that range.
        var boundsValue: AnyObject?
        try budget.check()
        let boundsErr = AXUIElementCopyParameterizedAttributeValue(
            element,
            kAXBoundsForRangeParameterizedAttribute as CFString,
            rangeValue,
            &boundsValue
        )
        guard boundsErr == .success, let boundsValue else { return nil }

        var rect = CGRect.zero
        // Guard the CF type before casting to avoid a trap on untrusted AX data.
        guard CFGetTypeID(boundsValue as CFTypeRef) == AXValueGetTypeID() else { return nil }
        let axValue = (boundsValue as CFTypeRef) as! AXValue
        guard AXValueGetValue(axValue, .cgRect, &rect) else { return nil }
        return rect
    }

    // MARK: - Enhanced (Electron/Chromium) helpers

    /// Private/undocumented AX attribute names used to wake and read web content.
    private nonisolated enum AXAttr {
        static let manualAccessibility = "AXManualAccessibility"
        static let enhancedUserInterface = "AXEnhancedUserInterface"
        static let selectedTextMarkerRange = "AXSelectedTextMarkerRange"
        static let stringForTextMarkerRange = "AXStringForTextMarkerRange"
        static let boundsForTextMarkerRange = "AXBoundsForTextMarkerRange"
    }

    /// Bundle IDs of Electron/Chromium apps whose web content needs the AX tree
    /// woken and read via the text-marker API. Hardcoded (not user-facing);
    /// extend in code as new apps are confirmed. Non-private so a unit test can
    /// assert set-equality against the expected list (catches additive drift).
    static let enhancedCaptureBundleIDs: Set<String> = [
        // VSCode + forks
        "com.microsoft.VSCode",
        "com.microsoft.VSCodeInsiders",
        "com.visualstudio.code.oss",       // VSCodium
        "com.todesktop.230313mzl4w4u92",   // Cursor
        // Chromium browsers
        "com.google.Chrome",
        "com.google.Chrome.beta",
        "com.google.Chrome.dev",
        "com.google.Chrome.canary",
        "com.microsoft.edgemac",           // Edge
        "com.brave.Browser",
        "company.thebrowser.Browser",      // Arc
        // Electron apps
        "com.tinyspeck.slackmacgap",       // Slack
        "com.hnc.Discord",
        "com.hnc.DiscordCanary",
        "com.hnc.DiscordPTB",
        "md.obsidian",
        "notion.id",
        "com.figma.Desktop",
    ]

    /// Whether the app with this bundle ID uses the enhanced (woken-AX +
    /// text-marker) capture path instead of the plain AXSelectedText path.
    /// Non-private so the matcher contract can be unit-tested directly.
    static func usesEnhancedCapture(bundleID: String) -> Bool {
        enhancedCaptureBundleIDs.contains(bundleID)
    }

    /// Whether the app with this PID uses the enhanced capture path.
    /// Resolves the bundle ID via NSRunningApplication and delegates to
    /// `usesEnhancedCapture(bundleID:)`. Returns false when the PID is unknown.
    /// Non-private so SelectionPipeline can call it without duplicating the lookup.
    static func usesEnhancedCapture(pid: pid_t) -> Bool {
        guard let bundleID = NSRunningApplication(processIdentifier: pid)?.bundleIdentifier else {
            return false
        }
        return usesEnhancedCapture(bundleID: bundleID)
    }

    /// Bundle IDs of editor apps whose web-based editor (Monaco) renders a
    /// *virtual* text selection that the AX text-marker API does not surface — a
    /// synthetic ⌘C is the ONLY way to read a large drag-selection there.
    ///
    /// This is a STRICT SUBSET of `enhancedCaptureBundleIDs`. The other enhanced
    /// apps — browsers (Chrome/Brave/Edge/Arc), Slack, Discord, Notion, Figma —
    /// expose their selections through the marker API and never need ⌘C. Firing a
    /// synthetic ⌘C at them on a non-text drag (e.g. moving a Chrome window by its
    /// tab bar) makes the host emit a system beep with nothing to copy, so they
    /// are deliberately EXCLUDED from the clipboard-fallback gate. Web selections
    /// in those apps are still captured via the marker path; only the speculative
    /// drag-end ⌘C is withheld.
    static let clipboardFallbackBundleIDs: Set<String> = [
        "com.microsoft.VSCode",
        "com.microsoft.VSCodeInsiders",
        "com.visualstudio.code.oss",       // VSCodium
        "com.todesktop.230313mzl4w4u92",   // Cursor
    ]

    /// Whether the app with this bundle ID needs the synthetic-⌘C clipboard
    /// fallback for drag-selections AX cannot read (Monaco editors only — see
    /// `clipboardFallbackBundleIDs`). Non-private so the subset contract can be
    /// unit-tested directly.
    static func usesClipboardFallback(bundleID: String) -> Bool {
        clipboardFallbackBundleIDs.contains(bundleID)
    }

    /// Whether the app with this PID needs the synthetic-⌘C clipboard fallback.
    /// Resolves the bundle ID via NSRunningApplication and delegates to
    /// `usesClipboardFallback(bundleID:)`. Returns false when the PID is unknown.
    static func usesClipboardFallback(pid: pid_t) -> Bool {
        guard let bundleID = NSRunningApplication(processIdentifier: pid)?.bundleIdentifier else {
            return false
        }
        return usesClipboardFallback(bundleID: bundleID)
    }

    /// Bundle IDs of apps whose read-only text never exposes its selection to AX,
    /// so a synthetic ⌘C is the ONLY way to read it — on a drag AND on a
    /// double-click (a word). WeChat (Qt): a chat bubble is an AXStaticText whose
    /// AXSelectedTextRange stays (0,0) and AXSelectedText has no value while text is
    /// selected, and it refuses both wake flags, so it is NOT an enhanced app. Its
    /// compose box is AX-readable and never reaches the fallback (issue #20).
    ///
    /// Disjoint from `clipboardFallbackBundleIDs`: Monaco editors get no
    /// double-click ⌘C (an empty selection there copies the whole line). A capture
    /// made this way is read-only (no Replace, never "editable only").
    static let copyOnlySelectionBundleIDs: Set<String> = [
        "com.tencent.xinWeChat",           // WeChat
    ]

    /// Whether the app with this bundle ID exposes its selection only through ⌘C
    /// (see `copyOnlySelectionBundleIDs`). Non-private so it can be unit-tested.
    static func usesCopyOnlySelection(bundleID: String) -> Bool {
        copyOnlySelectionBundleIDs.contains(bundleID)
    }

    /// Whether the app with this PID exposes its selection only through ⌘C.
    /// Returns false when the PID is unknown.
    static func usesCopyOnlySelection(pid: pid_t) -> Bool {
        guard let bundleID = NSRunningApplication(processIdentifier: pid)?.bundleIdentifier else {
            return false
        }
        return usesCopyOnlySelection(bundleID: bundleID)
    }

    /// Upper bound on AXChildren reads during `touchDescendants` — caps the
    /// cost of waking a large (e.g. VSCode) accessibility tree.
    private static let touchNodeBudget = 200

    /// Wall-clock ceiling (seconds) for the whole `touchDescendants` walk, a
    /// sub-deadline inside the capture budget, so a slow tree can't eat it all
    /// even within the node budget.
    private static let touchDeadlineSeconds: TimeInterval = 1.0

    /// Per-element AX messaging timeout (seconds). Bounds each synchronous AX
    /// IPC so a hung app can't block the calling thread for long.
    private static let axMessagingTimeout: Float = 0.5

    /// Minimum duration (seconds) of a `cannotComplete` first read for it to
    /// count as the messaging timeout firing (a hung app), not an instant
    /// refusal. Just under `axMessagingTimeout`.
    private static let hungReadMinimumSeconds: TimeInterval = 0.4

    /// Read web-content selection via the WebKit text-marker API:
    /// AXSelectedTextMarkerRange → AXStringForTextMarkerRange. Returns nil when
    /// the element does not expose a text-marker selection.
    private func selectedTextViaMarker(of element: AXUIElement, budget: AXBudget) throws -> String? {
        var rangeValue: AnyObject?
        try budget.check()
        guard AXUIElementCopyAttributeValue(
            element,
            AXAttr.selectedTextMarkerRange as CFString,
            &rangeValue
        ) == .success, let rangeValue else { return nil }

        var stringValue: AnyObject?
        try budget.check()
        guard AXUIElementCopyParameterizedAttributeValue(
            element,
            AXAttr.stringForTextMarkerRange as CFString,
            rangeValue as CFTypeRef,
            &stringValue
        ) == .success else { return nil }

        return stringValue as? String
    }

    /// Recursively read AXChildren to a bounded depth, forcing a dormant
    /// Chromium accessibility tree to materialize after the wake flags are set.
    /// Bounded three ways so a large/slow tree cannot stall the capture:
    /// `depth`, a total-node budget `nodes` (breadth is otherwise unbounded),
    /// and the `walkTime` sub-deadline. Hitting any of them just ends the walk;
    /// only the capture `budget` running out throws (the capture times out).
    private func touchDescendants(of element: AXUIElement, depth: Int, nodes: inout Int, walkTime: AXBudget, budget: AXBudget) throws {
        guard depth > 0, nodes > 0, !walkTime.expired else { return }
        var value: AnyObject?
        try budget.check()
        guard AXUIElementCopyAttributeValue(
            element,
            kAXChildrenAttribute as CFString,
            &value
        ) == .success, let children = value as? [AXUIElement] else { return }
        for child in children {
            guard nodes > 0, !walkTime.expired else { return }
            nodes -= 1
            // Bound the child's own reads: a messaging timeout does not propagate.
            AXUIElementSetMessagingTimeout(child, Self.axMessagingTimeout)
            try touchDescendants(of: child, depth: depth - 1, nodes: &nodes, walkTime: walkTime, budget: budget)
        }
    }

}
