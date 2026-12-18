// SelectionEvent.swift
// PopGuy
//
// Combines SelectionMonitor's signal + TextCaptureEngine into a single
// published stream of SelectionEvents.
//
// This is Phase 2's subscription point: FloatingToolbar subscribes to
// SelectionPipeline.events to know when and where to appear.
//
// Strict-concurrency design:
//   SelectionEvent is @MainActor-confined (not Sendable across actors).
//   Both the producer (SelectionPipeline) and the consumer (FloatingToolbar,
//   Phase 2) run on @MainActor, so cross-actor transfer is never needed.
//   The AsyncStream continuation is stored on @MainActor and called only
//   from @MainActor contexts — no data race.
//   TextCaptureEngine is nonisolated and stateless and returns Sendable
//   snapshots (pid, text, editability, rect); the pipeline awaits each probe
//   and capture through AXReadWorker (its own queue, never the main thread)
//   and rebuilds the event's SourceElementRef from the pid on the main actor.
//   Each probe or capture is bounded by per-element messaging timeouts, an
//   operation budget and a worker deadline; a timed-out or superseded one
//   emits nothing.
//
// Buffer policy:
//   The stream uses .bufferingNewest(1): if the consumer is slow and a new
//   selection arrives, only the latest is kept. This is correct for the
//   "show toolbar at latest selection" semantics and prevents unbounded
//   retention of AX elements when no consumer is attached yet (Phase 1).

import AppKit
import ApplicationServices
import Carbon
import Combine
import os

// MARK: - Gesture anchor helper

/// Derives the panel-anchoring inputs from the last mouse gesture. Pure/testable.
/// AppKit Y-up: dragging downward on screen means upLocation.y <= downLocation.y.
///
/// All derived values are computed from a snapshot taken at schedule time, not
/// after the debounce sleep, so new mouse events during the 80ms window cannot
/// corrupt the geometry (Problem B), and a cancelling reschedule recomputes from
/// already-consumed state so a keyboard selection after a double-click yields
/// mouseReleasePoint=nil, isDoubleClick=false (Problem A).
func gestureAnchor(
    downLocation: CGPoint,
    upLocation: CGPoint,
    upTime: Date,
    clickCount: Int,
    now: Date,
    recencyWindow: TimeInterval,
    dragThreshold: CGFloat
) -> (mouseReleasePoint: CGPoint?, grewDownward: Bool?, isDoubleClick: Bool) {
    let recentMouseUp = now.timeIntervalSince(upTime) < recencyWindow
    let isDoubleClick = clickCount == 2 && recentMouseUp
    let dragDistance = hypot(upLocation.x - downLocation.x, upLocation.y - downLocation.y)
    let isDrag = dragDistance >= dragThreshold
    let mouseDriven = recentMouseUp && (isDrag || isDoubleClick)
    let mouseReleasePoint: CGPoint? = mouseDriven ? upLocation : nil
    // Only a real drag has a meaningful direction; a double-click has none (nil → below default).
    let grewDownward: Bool? = (mouseDriven && isDrag) ? (upLocation.y <= downLocation.y) : nil
    return (mouseReleasePoint, grewDownward, isDoubleClick)
}

// MARK: - Finding 1: anchor merge

/// Merges a freshly computed gesture anchor (from zeroed state) with a
/// carry-forward pending anchor (from the same gesture's previous schedule).
/// The richer value wins for each field: a true/non-nil from either source
/// survives the merge. Pure/testable — called by `scheduleCapture`.
///
/// This preserves the double-click tag (and release point / drag direction)
/// when a double-click's own AX notification rescheduled within the 80ms
/// debounce window, causing `scheduleCapture` to recompute from zeroed state.
func mergeGestureAnchor(
    fresh: (mouseReleasePoint: CGPoint?, grewDownward: Bool?, isDoubleClick: Bool),
    pending: (mouseReleasePoint: CGPoint?, grewDownward: Bool?, isDoubleClick: Bool)
) -> (mouseReleasePoint: CGPoint?, grewDownward: Bool?, isDoubleClick: Bool) {
    (
        mouseReleasePoint: fresh.mouseReleasePoint ?? pending.mouseReleasePoint,
        grewDownward: fresh.grewDownward ?? pending.grewDownward,
        isDoubleClick: fresh.isDoubleClick || pending.isDoubleClick
    )
}

// MARK: - Finding 2: inconclusive-skip guard

/// Returns true when the expensive `captureSelection` fallback should be
/// SKIPPED for an `.inconclusive` probe result. Only skips on the mouse-up
/// path when no selection gesture is evident (no drag, no double-click).
/// Pure/testable — called by `captureAndEmit`.
///
/// - Parameters:
///   - fromMouseUp: whether this capture was triggered by a left mouse-up.
///   - mouseReleasePoint: non-nil when a drag of ≥ `dragThreshold` occurred.
///   - isDoubleClick: whether the triggering gesture was a double-click.
///
/// Returns `true` (skip) only when: fromMouseUp AND no release point AND not
/// a double-click — i.e. a bare click on the mouse-up path.
func shouldSkipInconclusiveFallback(
    fromMouseUp: Bool,
    mouseReleasePoint: CGPoint?,
    isDoubleClick: Bool
) -> Bool {
    fromMouseUp && mouseReleasePoint == nil && !isDoubleClick
}

// MARK: - AX tree descent gate

/// Returns true when `captureSelection` may descend the app's AX tree to find
/// a selection the focused element does not expose (Apple Books and similar
/// readers). Only a deliberate mouse gesture qualifies: a mouse-up after a drag
/// or a double-click — the same criterion the `.absent` branch uses. The passive
/// AX-notification / keyboard path is excluded: it fires on every
/// selection-changed notification, and a descent there blocked the main thread
/// for 10-20 s at a time in Mail (each notification started another full walk).
/// Pure/testable — called by `captureAndEmit`.
///
/// - Parameters:
///   - fromMouseUp: whether this capture was triggered by a left mouse-up.
///   - mouseReleasePoint: non-nil when a drag of ≥ `dragThreshold` occurred.
///   - isDoubleClick: whether the triggering gesture was a double-click.
func shouldAllowDescendingCapture(
    fromMouseUp: Bool,
    mouseReleasePoint: CGPoint?,
    isDoubleClick: Bool
) -> Bool {
    fromMouseUp && (mouseReleasePoint != nil || isDoubleClick)
}

// MARK: - Phase 3: ⌘C clipboard fallback gate

/// Returns true when the ⌘C clipboard fallback should be attempted for an
/// AX-absent result from a Monaco-editor app. ALL three conditions must hold
/// to preserve the no-phantom-⌘C invariant on bare clicks, caret moves, and
/// keyboard selections. The one keyboard exception is a select-all (Command+A)
/// in a web browser: Chromium's AX read of a fresh whole-page selection often
/// comes back empty, and a select-all on a page nearly always has text to copy.
///
/// - Parameters:
///   - fromMouseUp: whether this capture was triggered by a left mouse-up.
///   - mouseReleasePoint: non-nil when a real drag of ≥ dragThreshold occurred.
///   - usesClipboardFallback: true ONLY when the source app is in the narrow
///     `clipboardFallbackBundleIDs` set (VSCode/Cursor — Monaco editors whose
///     virtual selection AX cannot read). Browsers and other marker-readable
///     enhanced apps are deliberately excluded: a speculative ⌘C on a non-text
///     drag (e.g. moving a Chrome window by its tab bar) makes the host beep with
///     nothing to copy.
///   - isDoubleClick: the triggering gesture was a double-click (a word).
///   - usesCopyOnlySelection: the source app never exposes its selection to AX
///     (`copyOnlySelectionBundleIDs`: WeChat), so a drag OR a double-click
///     there reads it with ⌘C (issue #20).
///   - isKeyboardSelectAll: the capture comes from a keyboard Command+A.
///   - isBrowser: the source app is a web browser (`BrowserURLReader` list).
///   - captureCancelled: the capture's Task was cancelled (a newer selection
///     signal replaced it). A cancelled capture never starts a ⌘C: a late
///     synthetic copy could land after the user moved on.
///
/// Returns `true` only when: the capture is not cancelled, AND either
/// mouse-up-driven AND a real drag (not a bare click) AND the source app hides
/// its large selections from AX; or mouse-up-driven AND a double-click in an
/// app that hides every selection from AX; or, on the keyboard path, a
/// select-all in a browser.
/// Pure/testable — called by `captureAndEmit`.
func shouldAttemptClipboardFallback(
    fromMouseUp: Bool,
    mouseReleasePoint: CGPoint?,
    usesClipboardFallback: Bool,
    isDoubleClick: Bool = false,
    usesCopyOnlySelection: Bool = false,
    isKeyboardSelectAll: Bool = false,
    isBrowser: Bool = false,
    captureCancelled: Bool = false
) -> Bool {
    guard !captureCancelled else { return false }
    return (fromMouseUp && mouseReleasePoint != nil && (usesClipboardFallback || usesCopyOnlySelection))
        || (fromMouseUp && isDoubleClick && usesCopyOnlySelection)
        || (!fromMouseUp && isKeyboardSelectAll && isBrowser)
}

// MARK: - Frontmost app unchanged during a capture

/// Whether the frontmost app is still the one recorded (`recorded`, read on
/// the main actor right before the capture's first await) once an await of
/// that capture is done: false only when the user switched apps meanwhile.
/// Checked before a synthetic ⌘C (never post it after the user switched away)
/// and before a captured selection is shown (never show text once the user
/// moved to another app).
///
/// It compares the frontmost app with itself over time, never with the
/// captured pid: a non-activating panel of another app (a launcher), a drag
/// whose notification pid is not the frontmost app, or an AX element whose pid
/// differs from the workspace's frontmost app all capture legitimately. No
/// frontmost app at both reads (nil, nil) counts as unchanged.
///
/// PopGuy becoming frontmost also counts as unchanged: its own windows
/// (Settings, the Terminal Composer) activate PopGuy, and a capture may
/// legitimately run or finish while one of them is in front.
func isFrontmostAppUnchanged(since recorded: pid_t?) -> Bool {
    let frontmost = NSWorkspace.shared.frontmostApplication?.processIdentifier
    return frontmost == recorded || frontmost == ProcessInfo.processInfo.processIdentifier
}

#if DEBUG
// MARK: - DEBUG capture timing

/// DEBUG-only timing of one capture, from its trigger (mouse-up, AX signal,
/// chord, hotkey) to its emit or exit, written as one `capture-timing` line on
/// the unified log. Never logs the selected text. Times are monotonic uptime.
struct CaptureTiming {
    static func now() -> TimeInterval { ProcessInfo.processInfo.systemUptime }

    let start: TimeInterval
    private var stepStart: TimeInterval = 0
    private var probeMs: Int?
    private var captureMs: Int?

    init(start: TimeInterval = CaptureTiming.now()) {
        self.start = start
    }

    mutating func beginStep() { stepStart = Self.now() }
    mutating func endProbe() { probeMs = Self.ms(since: stepStart) }
    mutating func endCapture() { captureMs = Self.ms(since: stepStart) }

    func log(to logger: Logger, trigger: String, outcome: String) {
        let probe = probeMs.map(String.init) ?? "-"
        let capture = captureMs.map(String.init) ?? "-"
        let total = Self.ms(since: start)
        logger.debug(
            "capture-timing trigger=\(trigger, privacy: .public) probe_ms=\(probe, privacy: .public) capture_ms=\(capture, privacy: .public) total_ms=\(total, privacy: .public) outcome=\(outcome, privacy: .public)"
        )
    }

    private static func ms(since time: TimeInterval) -> Int {
        Int(((now() - time) * 1000).rounded())
    }
}
#endif

// MARK: - Keyboard selection gestures

/// Key codes of the navigation keys that select text with Shift held: the
/// arrows, Home, End, Page Up and Page Down.
nonisolated private let selectionNavigationKeyCodes: Set<UInt16> = [115, 116, 119, 121, 123, 124, 125, 126]

/// Whether `keyCode` is an arrow, Home, End, Page Up or Page Down. Pure/testable.
nonisolated func isSelectionNavigationKey(keyCode: UInt16) -> Bool {
    selectionNavigationKeyCodes.contains(keyCode)
}

/// Whether a key press makes or extends a text selection: Shift with a
/// navigation key (Option or Command optional, for words and lines), or
/// Command+A. Control never counts (Control+Shift+arrows belong to the system).
/// `characters` is the key's characters ignoring modifiers, so Command+A is
/// recognized on any keyboard layout. Pure/testable — the Windows port's
/// `SelectionGesture.IsKeyboardSelection` is the twin.
nonisolated func isKeyboardSelectionKey(keyCode: UInt16, characters: String?, flags: NSEvent.ModifierFlags) -> Bool {
    if isSelectionNavigationKey(keyCode: keyCode) {
        let modifiers = flags.intersection([.shift, .control, .option, .command])
        return modifiers.contains(.shift) && !modifiers.contains(.control)
    }
    return isKeyboardSelectAllKey(characters: characters, flags: flags)
}

/// Whether a key press is Command+A (select all), on any keyboard layout:
/// `characters` is the key's characters ignoring modifiers. Pure/testable.
nonisolated func isKeyboardSelectAllKey(characters: String?, flags: NSEvent.ModifierFlags) -> Bool {
    flags.intersection([.shift, .control, .option, .command]) == .command
        && characters?.lowercased() == "a"
}

/// Whether a key press is the user's own Command+C or Command+X, on any
/// keyboard layout. A browser select-all copy that sees one must not restore
/// the pasteboard over it. Pure/testable.
nonisolated func isUserCopyKey(characters: String?, flags: NSEvent.ModifierFlags) -> Bool {
    guard flags.intersection([.shift, .control, .option, .command]) == .command else { return false }
    let key = characters?.lowercased()
    return key == "c" || key == "x"
}

/// Ignored Domains gate for a browser select-all ⌘C: with the feature on and
/// a non-empty list, the copy runs only when the tab's host can be read and is
/// not ignored. `readHost` runs only in that case (it sends an Apple Event);
/// `isIgnoredDomain` is the shared matcher (`SettingsStore.isIgnoredDomain`).
/// Pure/testable.
func selectAllCopyPassesIgnoredDomains(
    enabled: Bool,
    hasDomains: Bool,
    readHost: () -> String?,
    isIgnoredDomain: (String) -> Bool
) -> Bool {
    guard enabled, hasDomains else { return true }
    guard let host = readHost() else { return false }
    return !isIgnoredDomain(host)
}

// MARK: - Event type

/// A fully-resolved selection event: text, source element, and screen position.
///
/// Isolation: @MainActor — AXUIElement (inside SourceElementRef) is not
/// Sendable, and both producer and consumer live on the main actor. Confining
/// this type to @MainActor is the correct choice; marking it @unchecked
/// Sendable would be unsound here.
@MainActor
struct SelectionEvent {
    /// The selected text. Non-empty.
    let text: String

    /// Reference to the AXUIElement for paste-back in Phase 2.
    let sourceElement: SourceElementRef

    /// Bounding rect of the selection in screen coordinates.
    /// Used by FloatingToolbar to position the panel near the selection.
    /// Nil when the Accessibility API cannot determine it.
    let screenRect: CGRect?

    /// True when this selection originated from a double-click (single word).
    /// Read by the double-click trigger gate in ToolbarController. Explicit
    /// triggers (chord, hotkey) leave this false — they bypass the trigger gate.
    let isDoubleClick: Bool

    /// AppKit screen coords of the mouse-release point when the selection ended
    /// with a left-mouse release; nil for keyboard/chord-invoked selections.
    let mouseReleasePoint: CGPoint?

    /// True when the selection was made by dragging the mouse downward on screen
    /// (panel goes below the pointer); false when dragged upward (panel goes
    /// above); nil for keyboard/chord selections, double-clicks (no drag direction),
    /// or any case where physical drag evidence is absent.
    ///
    /// AppKit is Y-up: "downward on screen" means the release Y is <= the press Y.
    let selectionGrewDownward: Bool?

    /// True when this capture's cheap selection probe returned `.present`: a
    /// later "no selection" probe of the same app can then be trusted. False
    /// for every other probe result. Explicit triggers (chord, hotkey) set it
    /// from the probe their on-demand job runs right after the capture.
    let selectionProbeConfirmed: Bool

    init(text: String, sourceElement: SourceElementRef, screenRect: CGRect?, isDoubleClick: Bool = false, mouseReleasePoint: CGPoint? = nil, selectionGrewDownward: Bool? = nil, selectionProbeConfirmed: Bool = false) {
        self.text = text
        self.sourceElement = sourceElement
        self.screenRect = screenRect
        self.isDoubleClick = isDoubleClick
        self.mouseReleasePoint = mouseReleasePoint
        self.selectionGrewDownward = selectionGrewDownward
        self.selectionProbeConfirmed = selectionProbeConfirmed
    }
}

// MARK: - Pipeline

/// Wires together SelectionMonitor + TextCaptureEngine and vends a stream of
/// `SelectionEvent` values.
///
/// AppDelegate retains one instance and calls `start()` once AX is trusted.
@MainActor
final class SelectionPipeline {

    /// Async stream of selection events. Subscribers iterate with `for await`.
    let events: AsyncStream<SelectionEvent>

    // MARK: - Private

    private let continuation: AsyncStream<SelectionEvent>.Continuation
    private let monitor = SelectionMonitor()
    private let engine = TextCaptureEngine()

    /// Clipboard-based fallback capture for drag-selections that AX cannot read
    /// (e.g. large Monaco selections in Cursor/VSCode where probeSelection returns
    /// `.absent` with length=0). Reuses the same implementation that
    /// ToolbarController uses for its hotkey/chord path.
    private let fallback = ClipboardFallback()
    private var cancellables = Set<AnyCancellable>()

    /// Whether a keyboard select-all in a browser may use the ⌘C fallback right
    /// now (set by the app: "show toolbar on selection" on, not "editable only",
    /// app not ignored). Takes the source bundle ID. Defaults to false, so the
    /// pipeline never copies for a select-all whose toolbar would not show.
    var allowsSelectAllCopy: @MainActor (String) -> Bool = { _ in false }

    /// True while a browser select-all ⌘C is running: a second Command+A
    /// (double press, key repeat) must not start an overlapping copy, which
    /// would read the first copy's restore as its "selection".
    private var selectAllCopyInFlight = false

    /// Count of the user's own Command+C/X presses (never PopGuy's tagged
    /// synthetic ⌘C), and its value at the last Command+A. A select-all copy
    /// that sees the count move past its mark skips the copy; before its
    /// pasteboard restore the count only counts together with a board change
    /// after PopGuy's read (`shouldKeepUserCopy`).
    private var userCopyKeyCount = 0
    private var selectAllCopyKeyMark = 0

    /// Bumped by every `scheduleCapture`; each capture keeps the value it
    /// started with.
    private var captureGeneration = 0

    /// Highest generation whose capture emitted an event. A capture's result
    /// (AX or ⌘C) is stale (not emitted) only when a newer capture already
    /// emitted: a newer signal that emitted nothing (e.g. a second Command+A
    /// refused as busy) must not leave both captures without a toolbar.
    private var lastEmittedGeneration = 0

    /// Keyboard select-all branch log (never the selected text).
    private static let selectionLog = Logger(subsystem: Bundle.main.bundleIdentifier ?? "PopGuy", category: "selection")

    #if DEBUG
    /// Trigger time handed from the debounce Task to `captureAndEmit`, which
    /// reads it before its first suspension.
    private var debugCaptureStart: TimeInterval = 0
    /// Generation whose ⌘C fallback last emitted an event (capture-timing only).
    private var debugClipboardEmittedGeneration: Int?
    /// Generation whose ⌘C result was last dropped as stale (capture-timing only).
    private var debugClipboardStaleGeneration: Int?
    #endif

    // Debounce: coalesce rapid AX notifications (e.g. dragging to extend a
    // selection fires many events) into one read.
    private var debounceTask: Task<Void, Never>?
    private static let debounceDelay: UInt64 = 80_000_000 // 80 ms

    // Gesture capture serialization: the capture awaits the AX worker, so an
    // app's selection-changed notification (sent right after a drag, a
    // double-click or a select-all) can arrive while a gesture capture is in
    // flight. Cancelling it would replace it with a passive signal capture (no
    // release point, no double-click flag, no tree descent, no ⌘C fallback).
    // Instead the signal waits here (latest pid, select-all OR'd) and replays
    // through `handleSignal` when that capture ends, as it did when the capture
    // ran synchronously on the main actor. `gestureCaptureGeneration` is the
    // generation of the gesture capture past its debounce, nil otherwise. A
    // new `scheduleCapture` (a new mouse-up, or the replay) clears both: the
    // latest user gesture wins.
    // Internal (not private) so a unit test can mark a capture in flight and
    // check the stash without a live AX app (like the pending anchor below).
    var gestureCaptureGeneration: Int?
    var pendingSignalAfterCapture: (pid: pid_t, isKeyboardSelectAll: Bool)?

    // Mouse-up deferral: while the user is dragging to select (left button held),
    // defer emission until the button is released so the toolbar appears only at
    // the end of the selection, not mid-drag. `pendingPid` holds the latest
    // signal's pid until mouse-up consumes it. Keyboard selections (Shift+Arrow,
    // Cmd+A) never set the button bit, so they skip this path and emit via the
    // normal debounce.
    private var pendingPid: pid_t?
    private var mouseUpMonitor: Any?

    // Double-click tagging: click count + timestamp of the most recent left
    // mouse-up. A double-click (clickCount == 2) selects a single word, firing
    // kAXSelectedTextChangedNotification just like a drag, so the deferral path
    // already captures it — we only need to know it was a double-click. We
    // correlate by recency rather than strict ordering because the AX
    // notification may arrive just after mouse-up (the deferral path misses it).
    private var lastMouseUpClickCount = 0
    private var lastMouseUpTime: Date = .distantPast
    private var lastMouseUpLocation: CGPoint = .zero
    private static let doubleClickWindow: TimeInterval = 0.6

    // Pending anchor carry-forward: when a double-click's AX notification fires
    // within the 80ms debounce window and reschedules, `scheduleCapture` recomputes
    // the anchor from already-zeroed state and would downgrade `isDoubleClick` to
    // false (Finding 1 race). These fields carry the pending-task's anchor so a
    // rescheduling within the same gesture inherits the correct values. They are
    // cleared when the debounce task completes normally (after the sleep), NOT when
    // cancelled — so a cancel+reschedule within the same gesture sees them.
    // They are also cleared at the TOP of handleMouseUp (every new mouse-up),
    // so a triple-click's third mouse-up resets the stale double-click tag before
    // recomputing. The double-click rescue path (handleSignal) does NOT clear them,
    // so the double-click sequence is unaffected.
    // A subsequent unrelated gesture (post-emit) recomputes from clean state
    // (lastMouseUpTime = .distantPast → recency guard fails → both false/nil).
    // Internal (not private) so the sequence test in PopGuyTests can assert state
    // after handleMouseUp → handleSignal without needing a fake engine.
    var pendingIsDoubleClick = false
    var pendingMouseReleasePoint: CGPoint? = nil
    var pendingGrewDownward: Bool? = nil
    // Same carry-forward for a keyboard select-all: the browser's own AX
    // notification for the new selection reschedules within the 80 ms window
    // and must not drop the select-all flag.
    var pendingIsKeyboardSelectAll = false

    // Mouse-down tracking: capture the press location so we can compute the
    // drag direction (down vs. up) when the mouse is released. Stored on the
    // main actor; both down and up monitors dispatch to @MainActor before writing.
    private var mouseDownMonitor: Any?
    private var lastMouseDownLocation: CGPoint = .zero

    // Keyboard selection: a selection key (Shift+arrow, Command+A, …) schedules a
    // capture on its own, like every mouse-up does, so a keyboard-only selection
    // never depends on kAXSelectedTextChangedNotification (registered once per app
    // activation on the focused element, and often not delivered after focus moves
    // inside the app or in Chromium/Electron apps).
    private var keyDownMonitor: Any?

    // Minimum pointer travel (points) to count as a deliberate drag vs. a bare click.
    private static let dragThreshold: CGFloat = 3

    // MARK: - Lifecycle

    init() {
        var cont: AsyncStream<SelectionEvent>.Continuation!
        // .bufferingNewest(1): only the latest selection event is buffered.
        // Prevents unbounded AX element retention when no consumer is attached.
        events = AsyncStream(SelectionEvent.self, bufferingPolicy: .bufferingNewest(1)) { cont = $0 }
        continuation = cont
    }

    /// Start observing. Safe to call once; subsequent calls are no-ops.
    func start() {
        // Idempotency guard: a second start() would double-subscribe the sink
        // and overwrite monitor tokens, leaking the first global monitor tokens.
        // mouseDownMonitor and mouseUpMonitor are always added/removed in lock-step,
        // so guarding on mouseUpMonitor == nil is sufficient for both.
        guard mouseUpMonitor == nil else { return }

        monitor.selectionChanged
            .sink { [weak self] signal in
                Task { @MainActor [weak self] in
                    self?.handleSignal(signal)
                }
            }
            .store(in: &cancellables)

        // Observe global left mouse-down to record the press location. This is
        // used together with the mouse-up location to compute the drag direction
        // (selectionGrewDownward) for pointer-anchored panel positioning.
        mouseDownMonitor = NSEvent.addGlobalMonitorForEvents(matching: .leftMouseDown) { [weak self] _ in
            // Capture synchronously before the Task hop so the location reflects
            // the exact moment of press (same rationale as mouse-up).
            let location = NSEvent.mouseLocation
            Task { @MainActor [weak self] in self?.recordMouseDown(location: location) }
        }

        // Observe global left mouse-up to flush a selection deferred during a
        // drag and to record the release location / click count.
        mouseUpMonitor = NSEvent.addGlobalMonitorForEvents(matching: .leftMouseUp) { [weak self] event in
            // Capture both values synchronously, before the Task hop, so they
            // reflect the exact moment of release (not a drifted live read).
            let clickCount = event.clickCount
            let location = NSEvent.mouseLocation
            Task { @MainActor [weak self] in
                self?.handleMouseUp(clickCount: clickCount, location: location)
            }
        }

        // Observe global key presses (other apps only) for keyboard selections.
        // Routed through handleSignal, so the drag deferral, the 80 ms debounce
        // (key repeats capture once) and fromMouseUp: false all apply: a keyboard
        // selection never gets the synthetic ⌘C fallback, except a select-all
        // (Command+A) in a browser whose AX read comes back empty.
        keyDownMonitor = NSEvent.addGlobalMonitorForEvents(matching: .keyDown) { [weak self] event in
            let characters = event.charactersIgnoringModifiers
            let flags = event.modifierFlags
            // Record the user's own copy keys synchronously (global monitors run
            // on the main thread): a select-all copy reads them right before its
            // pasteboard restore, where a Task hop could arrive too late.
            let isSynthetic = event.cgEvent?.getIntegerValueField(.eventSourceUserData)
                == ClipboardFallback.syntheticEventTag
            if !isSynthetic {
                if isUserCopyKey(characters: characters, flags: flags) {
                    MainActor.assumeIsolated { self?.userCopyKeyCount += 1 }
                } else if isKeyboardSelectAllKey(characters: characters, flags: flags) {
                    MainActor.assumeIsolated {
                        guard let self else { return }
                        self.selectAllCopyKeyMark = self.userCopyKeyCount
                    }
                }
            }
            guard isKeyboardSelectionKey(
                keyCode: event.keyCode,
                characters: characters,
                flags: flags
            ) else { return }
            let isSelectAll = !isSelectionNavigationKey(keyCode: event.keyCode)
                && isKeyboardSelectAllKey(characters: characters, flags: flags)
            Task { @MainActor [weak self] in
                guard let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier else { return }
                self?.handleSignal(SelectionChangedSignal(pid: pid), isKeyboardSelectAll: isSelectAll)
            }
        }

        monitor.start()
    }

    /// Stop observing and finish the event stream.
    /// Terminal: the AsyncStream continuation is finished and this instance is not restartable.
    func stop() {
        monitor.stop()
        cancellables.removeAll()
        debounceTask?.cancel()
        if let token = mouseDownMonitor {
            NSEvent.removeMonitor(token)
            mouseDownMonitor = nil
        }
        if let token = mouseUpMonitor {
            NSEvent.removeMonitor(token)
            mouseUpMonitor = nil
        }
        if let token = keyDownMonitor {
            NSEvent.removeMonitor(token)
            keyDownMonitor = nil
        }
        pendingPid = nil
        pendingIsDoubleClick = false
        pendingMouseReleasePoint = nil
        pendingGrewDownward = nil
        pendingIsKeyboardSelectAll = false
        gestureCaptureGeneration = nil
        pendingSignalAfterCapture = nil
        continuation.finish()
    }

    // MARK: - Signal handling

    // Internal (not private) so the sequence test can call handleSignal/handleMouseUp
    // directly and assert `pendingIsDoubleClick` state without needing a fake engine.
    func handleSignal(_ signal: SelectionChangedSignal, isKeyboardSelectAll: Bool = false) {
        // A gesture capture is in flight: never cancel it; replay this signal
        // once it ends (see `gestureCaptureGeneration`).
        if gestureCaptureGeneration != nil {
            pendingSignalAfterCapture = (
                pid: signal.pid,
                isKeyboardSelectAll: isKeyboardSelectAll
                    || (pendingSignalAfterCapture?.isKeyboardSelectAll ?? false)
            )
            return
        }
        // While the left mouse button is held, the user is still dragging to
        // select. Defer the capture until release: stash the pid and let
        // handleMouseUp() flush it. Bit 0 of pressedMouseButtons is the left
        // button. This is read synchronously, so there is no race with a flag.
        if NSEvent.pressedMouseButtons & 0x1 != 0 {
            debounceTask?.cancel()
            pendingPid = signal.pid
            return
        }
        // Mouse is up: any deferred pid is stale (this is a fresh, finished
        // selection — keyboard or post-release). Clear it and capture now.
        pendingPid = nil
        scheduleCapture(pid: signal.pid, isKeyboardSelectAll: isKeyboardSelectAll)
    }

    /// Record the mouse-down location for drag-direction computation.
    private func recordMouseDown(location: CGPoint) {
        lastMouseDownLocation = location
    }

    /// Left mouse button released — attempt capture on every left mouse-up, not
    /// only when a notification already set `pendingPid`.
    ///
    /// The cheap `probeSelection` in `captureAndEmit` filters out bare clicks
    /// (no selection), so driving capture on every mouse-up is safe and is the
    /// fix for large Cursor/Monaco selections where
    /// `kAXSelectedTextChangedNotification` never fires.
    func handleMouseUp(clickCount: Int, location: CGPoint) {
        // A new mouse-up starts a new gesture. Clear the pending anchor so the
        // incoming click count (e.g. triple-click) does not inherit a stale
        // double-click tag left by the previous handleMouseUp. The double-click
        // rescue arrives via handleSignal, which does NOT clear pending — so the
        // double-click sequence (up2 → AX notification) is unaffected.
        pendingIsDoubleClick = false
        pendingMouseReleasePoint = nil
        pendingGrewDownward = nil
        pendingIsKeyboardSelectAll = false

        // Record for double-click tagging and release-point anchoring (read by
        // captureAndEmit), regardless of whether a capture was deferred — a
        // double-click's AX notification may arrive just after this mouse-up.
        lastMouseUpClickCount = clickCount
        lastMouseUpTime = Date()
        lastMouseUpLocation = location

        // Use the notification-supplied pid when available (it may differ from
        // the frontmost app if the user fast-switched apps during a drag).
        // Fall back to the frontmost application so every mouse-up can trigger
        // capture even when the AX notification was never delivered (the core
        // fix for large Monaco selections).
        let pid = pendingPid ?? NSWorkspace.shared.frontmostApplication?.processIdentifier
        pendingPid = nil

        guard let pid else { return }
        scheduleCapture(pid: pid, fromMouseUp: true)
    }

    /// Debounce rapid notifications, then capture and emit.
    ///
    /// Snapshot + consume: gesture state is read synchronously at schedule time
    /// (before the debounce sleep) and the mutable fields are immediately consumed
    /// (reset). This fixes two races:
    ///   • Problem A (original): a cancelling reschedule from a keyboard AX signal
    ///     arriving AFTER the debounce task already emitted recomputes from clean
    ///     state, so a keyboard capture after a double-click correctly yields
    ///     mouseReleasePoint=nil, isDoubleClick=false.
    ///   • Problem A2 (Finding 1): a cancelling reschedule from the double-click's
    ///     own AX notification (within the 80ms window) must NOT downgrade the
    ///     anchor. The pending anchor fields (`pendingIsDoubleClick`,
    ///     `pendingMouseReleasePoint`, `pendingGrewDownward`) carry the in-flight
    ///     anchor across rescheduling, OR'd against the freshly computed anchor so
    ///     the best evidence wins. They are cleared only when the debounce task
    ///     completes (after the sleep) — not in the cancel path — so a
    ///     cancel+reschedule within the same gesture always sees them.
    ///   • Problem B: a new mouse-down during the 80ms debounce window cannot
    ///     corrupt the snapshot because it was taken synchronously before the sleep.
    ///
    /// `fromMouseUp` is forwarded to `captureAndEmit` for diagnostic logging
    /// that distinguishes the mouse-up-driven path from the passive AX-notification
    /// path. It is also used by Finding 2's `.inconclusive` guard.
    private func scheduleCapture(pid: pid_t, fromMouseUp: Bool = false, isKeyboardSelectAll: Bool = false) {
        #if DEBUG
        let triggerUptime = CaptureTiming.now()
        #endif
        // Take a synchronous snapshot of gesture state NOW (before creating the Task)
        // so the values are frozen at schedule time, not read after the debounce sleep.
        let fresh = gestureAnchor(
            downLocation: lastMouseDownLocation,
            upLocation: lastMouseUpLocation,
            upTime: lastMouseUpTime,
            clickCount: lastMouseUpClickCount,
            now: Date(),
            recencyWindow: Self.doubleClickWindow,
            dragThreshold: Self.dragThreshold
        )
        // Consume the click-count and timestamp so a subsequent scheduleCapture
        // (e.g. from a keyboard AX signal within the window) recomputes from clean
        // state. The locations are intentionally NOT reset — the recency guard
        // (upTime → .distantPast) makes them irrelevant for the next computation.
        lastMouseUpClickCount = 0
        lastMouseUpTime = .distantPast

        // Finding 1 — merge with pending anchor (in-flight task carry-forward).
        // If a pending anchor already carries a double-click or a release point
        // (from the same gesture's mouse-up schedule that is being cancelled right
        // now), preserve the richer value. The pending fields come from the task
        // being cancelled and are already frozen; the fresh values come from the
        // current recomputation against zeroed state (which would downgrade them).
        let merged = mergeGestureAnchor(
            fresh: (fresh.mouseReleasePoint, fresh.grewDownward, fresh.isDoubleClick),
            pending: (pendingMouseReleasePoint, pendingGrewDownward, pendingIsDoubleClick)
        )
        let mergedIsDoubleClick = merged.isDoubleClick
        let mergedMouseReleasePoint = merged.mouseReleasePoint
        let mergedGrewDownward = merged.grewDownward

        // Update the pending anchor to reflect the merge so the next cancelling
        // reschedule (within this gesture) also has the correct values.
        pendingIsDoubleClick = mergedIsDoubleClick
        pendingMouseReleasePoint = mergedMouseReleasePoint
        pendingGrewDownward = mergedGrewDownward
        let mergedIsKeyboardSelectAll = !fromMouseUp && (isKeyboardSelectAll || pendingIsKeyboardSelectAll)
        pendingIsKeyboardSelectAll = mergedIsKeyboardSelectAll
        captureGeneration &+= 1
        let generation = captureGeneration
        // A gesture capture: a mouse-up, or a signal that inherited a drag or
        // double-click anchor in the debounce window, or a keyboard select-all.
        let isGestureCapture = fromMouseUp
            || mergedMouseReleasePoint != nil
            || mergedIsDoubleClick
            || mergedIsKeyboardSelectAll

        // This capture replaces any in-flight one, and covers a waiting signal.
        gestureCaptureGeneration = nil
        pendingSignalAfterCapture = nil
        debounceTask?.cancel()
        debounceTask = Task { @MainActor in
            do {
                try await Task.sleep(nanoseconds: SelectionPipeline.debounceDelay)
            } catch {
                // Task was cancelled (new signal arrived within window).
                // Do NOT clear the pending anchor here — the replacing schedule
                // needs it to survive the cancel. See Finding 1 note above.
                return
            }
            // Task completed normally: clear the pending anchor before emitting
            // so an unrelated gesture later recomputes from clean state (Problem A).
            self.pendingIsDoubleClick = false
            self.pendingMouseReleasePoint = nil
            self.pendingGrewDownward = nil
            self.pendingIsKeyboardSelectAll = false
            if isGestureCapture { self.gestureCaptureGeneration = generation }
            #if DEBUG
            self.debugCaptureStart = triggerUptime
            #endif
            await self.captureAndEmit(
                pid: pid,
                mouseReleasePoint: mergedMouseReleasePoint,
                grewDownward: mergedGrewDownward,
                isDoubleClick: mergedIsDoubleClick,
                fromMouseUp: fromMouseUp,
                isKeyboardSelectAll: mergedIsKeyboardSelectAll
            )
            // Still the in-flight gesture capture (not replaced): release the
            // slot first, then replay a signal that arrived meanwhile.
            guard isGestureCapture, self.gestureCaptureGeneration == generation else { return }
            self.gestureCaptureGeneration = nil
            if let signal = self.pendingSignalAfterCapture {
                self.pendingSignalAfterCapture = nil
                self.handleSignal(
                    SelectionChangedSignal(pid: signal.pid),
                    isKeyboardSelectAll: signal.isKeyboardSelectAll
                )
            }
        }
    }

    /// Capture the selection for `pid` and emit a `SelectionEvent`.
    ///
    /// All gesture-derived values (`mouseReleasePoint`, `grewDownward`,
    /// `isDoubleClick`) are precomputed at schedule time from physical evidence
    /// (drag distance + recency). This function does not read any `lastMouse*`
    /// state and does not perform any resets — those happen in `scheduleCapture`.
    ///
    /// `fromMouseUp` is used by:
    ///   - Finding 2's `.inconclusive` guard (skip expensive fallback on bare clicks).
    ///   - Phase 3's ⌘C fallback gate (only attempt on the mouse-up path).
    ///   - The AX tree descent gate (`shouldAllowDescendingCapture`).
    ///
    /// Phase 3 — ⌘C fallback for AX-absent drag-selections:
    ///   When the probe returns `.absent` (or the subsequent captureSelection
    ///   returns `.emptySelection`) for a Monaco editor (VSCode/Cursor — the narrow
    ///   `clipboardFallbackBundleIDs` set, NOT every enhanced app) AND a real drag
    ///   just ended (mouseReleasePoint != nil), the function falls back to a
    ///   synthetic ⌘C via `ClipboardFallback`.
    ///   This is the fix for large Monaco selections where AX returns length=0
    ///   even though text is selected. See `shouldAttemptClipboardFallback` for
    ///   the gate logic.
    ///
    ///   The function is `async`: the probe and the capture are awaited through
    ///   `AXReadWorker` (AX IPC runs on its queue, never on the main thread), and
    ///   the ⌘C fallback awaits its pasteboard poll. Everything the worker jobs
    ///   need from the main actor (allowlist flags, gesture flags) is resolved
    ///   before the first await; the jobs only call the engine.
    ///
    ///   A worker or engine `.timedOut` / `.superseded` stops the capture: no
    ///   event, no ⌘C. A result is dropped as stale when a newer capture already
    ///   emitted or when the user switched apps since the capture started
    ///   (`isFrontmostAppUnchanged`, against the frontmost pid recorded
    ///   before the first await). A cancelled capture still emits its AX
    ///   result but never starts the ⌘C fallback.
    private func captureAndEmit(
        pid: pid_t,
        mouseReleasePoint: CGPoint?,
        grewDownward: Bool?,
        isDoubleClick: Bool,
        fromMouseUp: Bool = false,
        isKeyboardSelectAll: Bool = false
    ) async {
        #if DEBUG
        var timing = CaptureTiming(start: debugCaptureStart)
        var timingOutcome = "absent"
        defer {
            timing.log(to: Self.selectionLog, trigger: fromMouseUp ? "mouseUp" : "signal", outcome: timingOutcome)
        }
        #endif
        // A keyboard select-all in a browser: AX read first; the ⌘C fallback runs
        // only when the read yields nothing (see `shouldAttemptClipboardFallback`).
        let isBrowser = isKeyboardSelectAll && Self.isBrowser(pid: pid)
        // Read before any suspension: this capture's generation (a newer capture
        // that emits makes its result stale) and the user-copy mark of the last
        // Command+A.
        let generation = captureGeneration
        let copyKeyMark = selectAllCopyKeyMark
        // The frontmost app as this capture starts: after each await, a
        // different one means the user switched apps and the result is stale.
        let frontmostAtStart = NSWorkspace.shared.frontmostApplication?.processIdentifier
        // Main-actor inputs resolved before the worker hop; the jobs capture only
        // Sendable values (the stateless engine, the pid, the descent flag).
        let usesClipboardFallback = TextCaptureEngine.usesClipboardFallback(pid: pid)
        let usesCopyOnlySelection = TextCaptureEngine.usesCopyOnlySelection(pid: pid)
        let usesEnhancedCapture = TextCaptureEngine.usesEnhancedCapture(pid: pid)
        // The AX tree descent runs only for a deliberate mouse gesture, never on
        // the passive AX-notification / keyboard path.
        let allowsDescent = shouldAllowDescendingCapture(
            fromMouseUp: fromMouseUp,
            mouseReleasePoint: mouseReleasePoint,
            isDoubleClick: isDoubleClick
        )
        let engine = self.engine

        // --- Cheap probe: gate expensive work without reading the text ---
        // .absent    → confirmed no selection per AX; return immediately for most
        //              apps. For Monaco editors (VSCode/Cursor) on a real
        //              drag-end, AX returns length=0 even when text IS selected
        //              (proven root cause: large Monaco selection). Apply the Phase 3
        //              ⌘C gate below before returning.
        // .present   → proceed to the full capture + emit below.
        //              NOTE: the capture re-reads the AX attributes (the probe
        //              result is intentionally not threaded through here).
        // .inconclusive → fall through only when a real selection gesture likely
        //              occurred (drag, double-click, or keyboard/AX path). Skip for
        //              bare clicks on mouse-up-driven paths so Electron apps don't
        //              pay the touchDescendants (≤1 s) cost on every bare click
        //              (Finding 2). Criteria: not a mouse-up OR there is a release
        //              point (drag) OR it is a double-click. Passive AX-notification
        //              path (fromMouseUp=false) always falls through, but without
        //              the AX tree descent (see `shouldAllowDescendingCapture`).
        // .timedOut  → the app did not answer in time (engine budget or worker
        //              deadline): stop, no ⌘C.
        #if DEBUG
        timing.beginStep()
        #endif
        let probeRead = await AXReadWorker.shared.read(pid: pid, deadline: Self.probeWorkerDeadline) {
            engine.probeSelection(from: pid)
        }
        #if DEBUG
        timing.endProbe()
        #endif
        let probeResult: ProbeResult
        switch probeRead {
        case .value(let result): probeResult = result
        case .timedOut: probeResult = .timedOut
        case .superseded:
            // A newer request for this app replaced this one, or this capture's
            // Task was cancelled: the newer capture owns the result.
            #if DEBUG
            timingOutcome = "superseded"
            #endif
            if isKeyboardSelectAll {
                logSelectAll(browser: isBrowser, probe: "superseded", ax: "skipped", copy: "no", chars: 0)
            }
            return
        }
        let probe: String
        switch probeResult {
        case .absent: probe = "absent"
        case .present: probe = "present"
        case .inconclusive: probe = "inconclusive"
        case .timedOut: probe = "timedOut"
        }
        var probeConfirmed = false
        switch probeResult {
        case .timedOut:
            // The source app did not answer within the probe budget: no capture,
            // no ⌘C fallback (a ⌘C queued to a stalled app could land after the
            // clipboard restore).
            #if DEBUG
            timingOutcome = "timedOut"
            #endif
            logCaptureFailure("timed out (probe)", pid: pid)
            if isKeyboardSelectAll {
                logSelectAll(browser: isBrowser, probe: probe, ax: "skipped", copy: "no", chars: 0)
            }
            return
        case .absent:
            // Phase 3: before giving up, check whether this is a drag-end in a
            // Monaco editor (VSCode/Cursor) — if so, AX may just be reporting
            // length=0 for a large selection that it cannot expose. Attempt ⌘C capture.
            // Same for a drag or double-click in WeChat, whose chat text reports
            // (0,0) for every selection (issue #20).
            if shouldAttemptClipboardFallback(
                fromMouseUp: fromMouseUp,
                mouseReleasePoint: mouseReleasePoint,
                usesClipboardFallback: usesClipboardFallback,
                isDoubleClick: isDoubleClick,
                usesCopyOnlySelection: usesCopyOnlySelection,
                captureCancelled: Task.isCancelled
            ) {
                await captureAndEmitViaClipboard(
                    pid: pid,
                    mouseReleasePoint: mouseReleasePoint,
                    grewDownward: grewDownward,
                    isDoubleClick: isDoubleClick,
                    isEditable: !usesCopyOnlySelection,
                    generation: generation,
                    frontmostAtStart: frontmostAtStart,
                    logsEmptyResult: false
                )
                #if DEBUG
                timingOutcome = debugClipboardOutcome(generation: generation, fallback: timingOutcome)
                #endif
                return
            }
            // A browser select-all: Chromium's probe of a fresh whole-page
            // selection can report .absent transiently — read before giving up.
            if isKeyboardSelectAll && isBrowser { break }
            // Some readers (Apple Books) report .absent on the focused container
            // even though the selection lives on descendant AXStaticText elements.
            // On a deliberate selection gesture (drag or double-click) in a
            // non-enhanced app, descend the tree via captureSelection before
            // giving up (the descent has a wall-clock deadline). Bare clicks and
            // the passive AX-notification path still return here, preserving the
            // cheap-probe optimization (no descend on every click).
            guard fromMouseUp,
                  mouseReleasePoint != nil || isDoubleClick,
                  !usesEnhancedCapture else {
                if isKeyboardSelectAll {
                    logSelectAll(browser: isBrowser, probe: probe, ax: "skipped", copy: "no", chars: 0)
                }
                return
            }
            // Fall through to captureSelection below (descending capture).
        case .present:
            probeConfirmed = true
        case .inconclusive:
            // Finding 2 — skip the expensive captureSelection fallback for bare
            // clicks in the mouse-up-driven path. A bare click produces
            // fromMouseUp=true + mouseReleasePoint=nil + isDoubleClick=false.
            // A drag produces mouseReleasePoint != nil (distance ≥ dragThreshold).
            // A double-click produces isDoubleClick=true.
            // Keyboard/AX path has fromMouseUp=false — always falls through, but
            // captureSelection then skips the AX tree descent (see above).
            if shouldSkipInconclusiveFallback(
                fromMouseUp: fromMouseUp,
                mouseReleasePoint: mouseReleasePoint,
                isDoubleClick: isDoubleClick
            ) {
                return
            }
        }

        #if DEBUG
        timing.beginStep()
        #endif
        let captureRead = await AXReadWorker.shared.read(pid: pid, deadline: Self.captureWorkerDeadline) {
            engine.captureSelection(from: pid, allowsDescent: allowsDescent)
        }
        #if DEBUG
        timing.endCapture()
        #endif
        let captureResult: CaptureResult
        switch captureRead {
        case .value(let result): captureResult = result
        case .timedOut: captureResult = .timedOut
        case .superseded:
            #if DEBUG
            timingOutcome = "superseded"
            #endif
            if isKeyboardSelectAll {
                logSelectAll(browser: isBrowser, probe: probe, ax: "superseded", copy: "no", chars: 0)
            }
            return
        }
        switch captureResult {
        case .timedOut:
            // Out of capture budget (or the tree descent's deadline, or the
            // worker deadline): no capture, no ⌘C fallback.
            #if DEBUG
            timingOutcome = "timedOut"
            #endif
            logCaptureFailure("timed out (read)", pid: pid)
            if isKeyboardSelectAll {
                logSelectAll(browser: isBrowser, probe: probe, ax: "timedOut", copy: "no", chars: 0)
            }
        case .captured(let selection):
            // A newer capture already emitted (it owns the toolbar now), or the
            // user switched apps meanwhile: never show this result.
            guard lastEmittedGeneration <= generation, isFrontmostAppUnchanged(since: frontmostAtStart) else {
                #if DEBUG
                timingOutcome = "stale"
                #endif
                if isKeyboardSelectAll {
                    logSelectAll(browser: isBrowser, probe: probe, ax: "captured", copy: "stale", chars: selection.text.count)
                }
                return
            }
            let event = SelectionEvent(
                text: selection.text,
                sourceElement: SourceElementRef(
                    element: AXUIElementCreateApplication(selection.pid),
                    isEditable: selection.isEditable
                ),
                screenRect: selection.screenRect,
                isDoubleClick: isDoubleClick,
                mouseReleasePoint: mouseReleasePoint,
                selectionGrewDownward: grewDownward,
                selectionProbeConfirmed: probeConfirmed
            )
            if isKeyboardSelectAll {
                logSelectAll(browser: isBrowser, probe: probe, ax: "captured", copy: "no", chars: selection.text.count)
            }
            lastEmittedGeneration = max(lastEmittedGeneration, generation)
            continuation.yield(event)
            #if DEBUG
            timingOutcome = "emitted"
            #endif

        case .emptySelection, .unavailable:
            // AX returned no usable selection text:
            //   • .emptySelection — AX API is accessible but the selection is absent or empty.
            //   • .unavailable   — AX cannot read the attribute at all (e.g. WKWebView/Electron
            //                      web content where kAXSelectedTextAttribute is unsupported).
            //
            // In both cases, for allowlisted Electron/Chromium editors on a real drag-end,
            // AX may legitimately return nothing even when text IS selected (large Monaco
            // selection where AX exposes length=0, or an unsupported attribute). Attempt the
            // restore-safe ⌘C fallback when the gate passes.
            //
            // The gate (shouldAttemptClipboardFallback) requires ALL of:
            //   1. fromMouseUp=true  — passive AX-notification path (fromMouseUp=false) is
            //      excluded: it fires on every click, caret move, and keystroke, so a
            //      speculative ⌘C there would make the host emit NSBeep and flash the Edit menu
            //      (the "phantom ⌘C" beep).
            //   2. mouseReleasePoint != nil — bare clicks are excluded (no drag, no selection).
            //   3. usesClipboardFallback=true — only Monaco editors (VSCode/Cursor) are
            //      included; or usesCopyOnlySelection=true (WeChat, issue #20),
            //      where a double-click also passes and the copy is read-only. Browsers and other marker-readable enhanced apps are excluded:
            //      a speculative ⌘C on a non-text drag (e.g. moving a Chrome window by its
            //      tab bar) makes the host beep with nothing to copy.
            //   And the capture is not cancelled: a newer signal replaced it, and a
            //   late synthetic ⌘C could land after the user moved on.
            // Only a real drag-end in a Monaco editor passes all three, a drag-end
            // or a double-click in WeChat (read-only capture) — or, on
            // the keyboard path, a select-all (Command+A) in a browser, which
            // nearly always has page text to copy. Its capture is read-only
            // (see below).
            var axResult = "empty"
            if case .unavailable = captureResult { axResult = "unavailable" }
            #if DEBUG
            timingOutcome = axResult
            #endif
            guard shouldAttemptClipboardFallback(
                fromMouseUp: fromMouseUp,
                mouseReleasePoint: mouseReleasePoint,
                usesClipboardFallback: usesClipboardFallback,
                isDoubleClick: isDoubleClick,
                usesCopyOnlySelection: usesCopyOnlySelection,
                isKeyboardSelectAll: isKeyboardSelectAll,
                isBrowser: isBrowser,
                captureCancelled: Task.isCancelled
            ) else {
                if isKeyboardSelectAll {
                    logSelectAll(browser: isBrowser, probe: probe, ax: axResult, copy: "no", chars: 0)
                }
                return
            }
            guard isKeyboardSelectAll else {
                await captureAndEmitViaClipboard(
                    pid: pid,
                    mouseReleasePoint: mouseReleasePoint,
                    grewDownward: grewDownward,
                    isDoubleClick: isDoubleClick,
                    isEditable: !usesCopyOnlySelection,
                    generation: generation,
                    frontmostAtStart: frontmostAtStart,
                    selectionProbeConfirmed: probeConfirmed
                )
                #if DEBUG
                timingOutcome = debugClipboardOutcome(generation: generation, fallback: timingOutcome)
                #endif
                return
            }
            // Browser select-all: only when its toolbar would show, and never in
            // a password field (system Secure Input, or an AX secure text field).
            guard let bundleID = NSRunningApplication(processIdentifier: pid)?.bundleIdentifier,
                  allowsSelectAllCopy(bundleID) else {
                logSelectAll(browser: isBrowser, probe: probe, ax: axResult, copy: "off", chars: 0)
                return
            }
            guard !selectAllCopyInFlight else {
                logSelectAll(browser: isBrowser, probe: probe, ax: axResult, copy: "busy", chars: 0)
                return
            }
            selectAllCopyInFlight = true
            defer { selectAllCopyInFlight = false }
            let secure = IsSecureEventInputEnabled()
                ? true
                : await Task.detached(priority: .userInitiated) {
                    EmojiCaretLocator.focusedIsSecure(pid: pid)
                }.value
            guard !secure else {
                logSelectAll(browser: isBrowser, probe: probe, ax: axResult, copy: "refused", chars: 0)
                return
            }
            // The user pressed Command+C/X since the Command+A: their own copy
            // is on its way to the pasteboard — no synthetic ⌘C over it.
            guard userCopyKeyCount == copyKeyMark else {
                logSelectAll(browser: isBrowser, probe: probe, ax: axResult, copy: "user", chars: 0)
                return
            }
            // Cancelled during the secure-input check (a newer signal replaced
            // this capture): never start the ⌘C. Checked here, not inside the
            // copy's own Task below, which is never cancelled.
            guard !Task.isCancelled else {
                logSelectAll(browser: isBrowser, probe: probe, ax: axResult, copy: "cancelled", chars: 0)
                return
            }
            // Not editable: a browser page is read-only unless AX said otherwise,
            // and AX said nothing here — Replace and "editable only" stay correct.
            // Run in its own Task: a new selection signal cancels this debounce
            // task, and a cancelled poll would restore the pasteboard before a
            // slow whole-page copy lands, leaving that copy on the user's clipboard.
            // The generation check replaces that cancellation: a result is stale
            // (not emitted; its pasteboard restore still runs) only when a newer
            // capture already emitted.
            let outcome = await Task { @MainActor in
                await self.captureAndEmitViaClipboard(
                    pid: pid,
                    mouseReleasePoint: mouseReleasePoint,
                    grewDownward: grewDownward,
                    isDoubleClick: isDoubleClick,
                    isEditable: false,
                    generation: generation,
                    frontmostAtStart: frontmostAtStart,
                    selectAllCopyKeyMark: copyKeyMark,
                    selectionProbeConfirmed: probeConfirmed
                )
            }.value
            #if DEBUG
            timingOutcome = debugClipboardOutcome(generation: generation, fallback: timingOutcome)
            #endif
            logSelectAll(browser: isBrowser, probe: probe, ax: axResult, copy: outcome.copy, chars: outcome.chars)
        }
    }

    /// Whether the app with this PID is a web browser (the `BrowserURLReader`
    /// list, also used for `{{domain}}` and Ignored Domains).
    private static func isBrowser(pid: pid_t) -> Bool {
        guard let bundleID = NSRunningApplication(processIdentifier: pid)?.bundleIdentifier else {
            return false
        }
        return BrowserURLReader.isSupportedBrowser(bundleID: bundleID)
    }

    /// Worker deadlines: the engine's own budget plus 0.5 s of slack for the
    /// queue hop and a job that overruns its budget by one AX call.
    private static let probeWorkerDeadline: Duration = .seconds(TextCaptureEngine.probeBudgetSeconds + 0.5)
    private static let captureWorkerDeadline: Duration = .seconds(TextCaptureEngine.captureBudgetSeconds + 0.5)

    #if DEBUG
    /// Capture-timing outcome after a ⌘C fallback: `clipboard` when it emitted,
    /// `stale` when a newer capture had already emitted or the user switched
    /// apps meanwhile, else `fallback`.
    private func debugClipboardOutcome(generation: Int, fallback: String) -> String {
        if debugClipboardEmittedGeneration == generation { return "clipboard" }
        if debugClipboardStaleGeneration == generation { return "stale" }
        return fallback
    }
    #endif

    /// Diagnostics line for a capture that failed: what failed and the source
    /// app's bundle id only, never the selected text.
    private func logCaptureFailure(_ failure: String, pid: pid_t) {
        let app = NSRunningApplication(processIdentifier: pid)?.bundleIdentifier ?? "unknown"
        DiagnosticsLog.shared.log("capture", "\(failure), app=\(app)")
    }

    /// One line per keyboard select-all capture: which branch ran and how many
    /// characters came back — never the text itself.
    private func logSelectAll(browser: Bool, probe: String, ax: String, copy: String, chars: Int) {
        Self.selectionLog.notice(
            "keyboard select-all: browser=\(browser ? "yes" : "no", privacy: .public) probe=\(probe, privacy: .public) ax=\(ax, privacy: .public) copy=\(copy, privacy: .public) chars=\(chars, privacy: .public)"
        )
    }

    /// Attempt text capture via a synthetic ⌘C and emit a SelectionEvent when
    /// something non-empty lands on the pasteboard.
    ///
    /// Called only from `captureAndEmit` when `shouldAttemptClipboardFallback`
    /// returns true — i.e. a real mouse drag just ended in an allowlisted editor,
    /// or a keyboard select-all happened in a browser, whose AX read returned no
    /// selection.
    ///
    /// Clipboard hygiene is handled by `ClipboardFallback.capture`: it saves the
    /// current pasteboard, posts ⌘C, polls for the changeCount to advance, reads
    /// the string, then IMMEDIATELY restores the original contents. PopGuy never
    /// leaves a synthetic ⌘C copy behind.
    ///
    /// Positioning: emits `screenRect: nil` so the toolbar anchors to the mouse
    /// pointer via `mouseReleasePoint` (ToolbarController.show already handles nil rect).
    ///
    /// `isEditable`: true for the Monaco editors (paste-back lands in the editor),
    /// false for a browser select-all (a web page is read-only).
    ///
    /// `generation`: this capture's generation, recorded in
    /// `lastEmittedGeneration` when the event is emitted. The result is dropped
    /// as stale (not emitted; the pasteboard restore still runs) when a newer
    /// capture already emitted.
    ///
    /// `frontmostAtStart`: the frontmost pid `captureAndEmit` recorded before
    /// its first await. The ⌘C is not posted at all, and the result is dropped,
    /// when the frontmost app changed since then (`isFrontmostAppUnchanged`).
    ///
    /// `selectAllCopyKeyMark` (browser select-all only; nil keeps the Monaco
    /// path as it was): the user-copy mark of its Command+A. A user
    /// Command+C/X counted since then, together with a pasteboard change after
    /// PopGuy's read, keeps the user's copy (no restore; `shouldKeepUserCopy`).
    ///
    /// `selectionProbeConfirmed`: this capture's probe returned `.present`.
    ///
    /// `logsEmptyResult`: an empty copy is logged as a failed capture. False
    /// when the probe already reported no selection (a Monaco drag), where an
    /// empty copy is the expected result.
    /// Returns the captured text's character count (0 when nothing was copied)
    /// and the select-all log value: ran, busy (refused: another ⌘C capture
    /// was running), kept (restore skipped for the user's copy), stale (not
    /// emitted, or no ⌘C because the user switched apps), or kept-stale.
    @discardableResult
    private func captureAndEmitViaClipboard(
        pid: pid_t,
        mouseReleasePoint: CGPoint?,
        grewDownward: Bool?,
        isDoubleClick: Bool,
        isEditable: Bool = true,
        generation: Int,
        frontmostAtStart: pid_t?,
        selectAllCopyKeyMark: Int? = nil,
        selectionProbeConfirmed: Bool = false,
        logsEmptyResult: Bool = true
    ) async -> (chars: Int, copy: String) {
        // Never post ⌘C once the user switched apps during the AX awaits.
        guard isFrontmostAppUnchanged(since: frontmostAtStart) else {
            #if DEBUG
            debugClipboardStaleGeneration = generation
            #endif
            return (0, "stale")
        }
        var keptUserCopy = false
        // Read right before the call (no suspension in between): a capture
        // already running makes this one return nil without copying.
        let refusedBusy = ClipboardFallback.isCapturing
        let captured = await fallback.capture(from: pid, keepsUserCopy: { changeCountAtRead, changeCountNow in
            guard let selectAllCopyKeyMark else { return false }
            keptUserCopy = shouldKeepUserCopy(
                keyCountChanged: self.userCopyKeyCount != selectAllCopyKeyMark,
                changeCountAtRead: changeCountAtRead,
                changeCountNow: changeCountNow
            )
            return keptUserCopy
        })
        let copy = refusedBusy ? "busy" : (keptUserCopy ? "kept" : "ran")
        guard let text = captured,
              !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        else {
            // Nothing useful copied (scroll-drag with no selection, or the
            // pasteboard did not change). No toolbar. A refused (busy) or
            // cancelled capture is not a failed copy, nor is an empty copy
            // after a probe that found no selection.
            if logsEmptyResult, !refusedBusy, !Task.isCancelled {
                logCaptureFailure("copy fallback failed", pid: pid)
            }
            return (0, copy)
        }
        if lastEmittedGeneration > generation || !isFrontmostAppUnchanged(since: frontmostAtStart) {
            // A newer capture emitted during the copy (it owns the toolbar
            // now), or the user switched apps meanwhile: never show this result.
            #if DEBUG
            debugClipboardStaleGeneration = generation
            #endif
            return (text.count, keptUserCopy ? "kept-stale" : "stale")
        }

        // AX gave no rect for this selection — anchor to the mouse pointer.
        let sourceElement = SourceElementRef(element: AXUIElementCreateApplication(pid), isEditable: isEditable)
        let event = SelectionEvent(
            text: text,
            sourceElement: sourceElement,
            screenRect: nil,
            isDoubleClick: isDoubleClick,
            mouseReleasePoint: mouseReleasePoint,
            selectionGrewDownward: grewDownward,
            selectionProbeConfirmed: selectionProbeConfirmed
        )
        lastEmittedGeneration = max(lastEmittedGeneration, generation)
        continuation.yield(event)
        #if DEBUG
        debugClipboardEmittedGeneration = generation
        #endif
        return (text.count, copy)
    }
}
