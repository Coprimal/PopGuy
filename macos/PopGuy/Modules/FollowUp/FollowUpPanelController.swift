// FollowUpPanelController.swift
// PopGuy — FollowUp
//
// Owns the Follow-up windows: one non-activating floating AppKit panel per
// conversation, hosting a SwiftUI FollowUpView, with its own FollowUpSession
// and FollowUpRunner. Several windows may be open at once (pinned ones stay
// until their close button).
//
// Window rules:
//   - Opens where the toolbar was, or cascaded from the last open window
//     (right and down by `cascadeOffset`), clamped to the screen's visible
//     frame; resizable within a minimum and maximum size.
//   - Made key without activating PopGuy, so the input can type while the
//     source app stays frontmost; a pinned window opened with its input hidden
//     is only ordered front (the keyboard stays with the source app).
//   - Escape (while key), a mouse-down outside the panel (AppKit global event
//     monitor) and a new selection elsewhere ask the session to close: an
//     unpinned window shows its confirmation, a pinned one ignores them.
//   - Put back pastes into the source app with synthetic Cmd+V (OutputHandler).
//     Close triggers are ignored while it runs (the paste moves focus to the
//     source app and changes its selection). Afterwards an unpinned window shows
//     its confirmation; a pinned one stays as it is.
//   - Closing removes the monitors, stops the runner (which releases a local
//     model reservation) and drops the window.
//
// UNTRUSTED DATA: the selection and results are plain text.

import AppKit
import SwiftUI

@MainActor
final class FollowUpPanelController {

    // MARK: Sizing (unzoomed card points)

    /// Card size of a new window (scaled by the toolbar zoom).
    private static let defaultCardSize = CGSize(width: 440, height: 460)
    /// Largest card size the user can resize to.
    private static let maximumCardSize = CGSize(width: 1000, height: 1200)
    /// Offset of a new window's top-left from the last open window's.
    static let cascadeOffset: CGFloat = 24

    // MARK: State

    /// Open windows by id.
    private(set) var windows: [UUID: (panel: FloatingPanel, session: FollowUpSession, runner: FollowUpRunner)] = [:]
    /// Ids of the open windows, oldest first (the last one is the cascade base).
    private var openOrder: [UUID] = []
    /// AppKit event monitor tokens of each window.
    private var monitors: [UUID: [Any]] = [:]
    /// True while a Put back runs. App-wide on purpose: the paste changes the
    /// source app's selection, which must not ask any window to close.
    private var isPuttingBack = false

    private let handler: ActionEngineHandler
    private let settings: SettingsStore
    private let outputHandler: OutputHandler

    init(handler: ActionEngineHandler, settings: SettingsStore, outputHandler: OutputHandler) {
        self.handler = handler
        self.settings = settings
        self.outputHandler = outputHandler
    }

    // MARK: Open

    /// Open a Follow-up window for `seed` where the toolbar was (`near`: the
    /// toolbar panel's frame, AppKit screen coordinates), or cascaded from the
    /// last open window. Returns its id.
    @discardableResult
    func open(seed: FollowUpSeed, pinned: Bool, inputRevealed: Bool, near toolbarFrame: CGRect) -> UUID {
        let id = UUID()
        let runner = FollowUpRunner(handler: handler)
        let session = FollowUpSession(seed: seed, runner: runner)
        session.isPinned = pinned
        session.isInputRevealed = inputRevealed

        let anchor = openOrder.last.flatMap { windows[$0]?.panel.frame }
            .map(Self.cascadeAnchor(after:)) ?? toolbarFrame
        let screenFrame = visibleFrameForSelection(anchor)
        let zoom = settings.toolbarZoom.scale
        // A window opened with its input hidden (Pin on the toolbar) starts
        // compact, about as wide as the toolbar's result, and fits its height to
        // its content once laid out (onCompactHeightChange).
        let frame = inputRevealed
            ? Self.initialFrame(near: anchor, zoom: zoom, within: screenFrame)
            : Self.compactFrame(near: anchor, toolbarWidth: toolbarFrame.width, zoom: zoom, within: screenFrame)
        let panel = FloatingPanel(contentRect: frame, styleMask: [], backing: .buffered, defer: false)
        // FloatingPanel forces a borderless mask; a Follow-up window is also
        // resizable from its edges.
        panel.styleMask.insert(.resizable)
        // Take clicks on the whole frame, the transparent shadow margin too, so
        // the edges can be grabbed for resizing.
        panel.ignoresMouseEvents = false
        let inset = 2 * FollowUpView.shadowInset
        panel.contentMinSize = Self.contentMinSize(compact: !inputRevealed)
        panel.contentMaxSize = NSSize(
            width: max(panel.contentMinSize.width, min(Self.maximumCardSize.width + inset, screenFrame.width)),
            height: max(panel.contentMinSize.height, min(Self.maximumCardSize.height + inset, screenFrame.height))
        )

        let view = FollowUpView(
            session: session,
            settings: settings,
            onClose: { [weak self] in self?.closeWindow(id) },
            onPutBack: { [weak self] text in await self?.putBack(text, windowID: id) },
            onCopy: { [weak self] text in self?.outputHandler.copy(text) },
            onRevealInput: { [weak self] in self?.revealInput(id) },
            onCompactHeightChange: { [weak self] height in self?.fitCompactWindow(id, height: height) }
        )
        // The controller owns the frame (the message list fills it), so the
        // hosting view fills the panel and sets no window size constraints.
        let hostingView = NSHostingView(rootView: view)
        hostingView.sizingOptions = []
        hostingView.autoresizingMask = [.width, .height]
        hostingView.frame = NSRect(origin: .zero, size: frame.size)
        panel.contentView = hostingView

        windows[id] = (panel: panel, session: session, runner: runner)
        openOrder.append(id)
        installMonitors(for: id)
        panel.setFrame(frame, display: false)
        // Key without activating PopGuy (non-activating panel): the source app
        // stays frontmost while the input takes the keyboard. With the input
        // hidden (Pin) there is nothing to type into: the keyboard stays with the
        // source app until the Follow-up button reveals the input.
        if inputRevealed {
            panel.makeKeyAndOrderFront(nil)
        } else {
            panel.orderFrontRegardless()
        }
        return id
    }

    /// Anchor of a window cascaded from `lastFrame`: its top-left moved right
    /// and down (AppKit y points up) by `cascadeOffset`.
    static func cascadeAnchor(after lastFrame: CGRect) -> CGRect {
        lastFrame.offsetBy(dx: cascadeOffset, dy: -cascadeOffset)
    }

    /// The window's frame: top-left at the anchor's top-left, clamped inside
    /// `screenFrame` (shrunk to fit when the screen is smaller).
    static func initialFrame(near anchor: CGRect, zoom: CGFloat, within screenFrame: CGRect) -> CGRect {
        let inset = 2 * FollowUpView.shadowInset
        let size = CGSize(
            width: max(defaultCardSize.width * zoom, FollowUpView.minimumCardSize.width) + inset,
            height: max(defaultCardSize.height * zoom, FollowUpView.minimumCardSize.height) + inset
        )
        return frame(size: size, near: anchor, within: screenFrame)
    }

    /// A compact window's first frame: the toolbar's width, between the compact
    /// minimum and the default width; a provisional height that the content's
    /// measured height replaces.
    static func compactFrame(near anchor: CGRect, toolbarWidth: CGFloat, zoom: CGFloat, within screenFrame: CGRect) -> CGRect {
        let inset = 2 * FollowUpView.shadowInset
        let minWidth = FollowUpView.minimumCompactCardWidth + inset
        let maxWidth = max(defaultCardSize.width * zoom, FollowUpView.minimumCardSize.width) + inset
        let size = CGSize(width: min(max(toolbarWidth, minWidth), maxWidth), height: 200 * zoom + inset)
        return frame(size: size, near: anchor, within: screenFrame)
    }

    /// Smallest content size: a compact window may be as short as its content.
    static func contentMinSize(compact: Bool) -> NSSize {
        let inset = 2 * FollowUpView.shadowInset
        return compact
            ? NSSize(width: FollowUpView.minimumCompactCardWidth + inset, height: 100 + inset)
            : NSSize(width: FollowUpView.minimumCardSize.width + inset, height: FollowUpView.minimumCardSize.height + inset)
    }

    private static func frame(size: CGSize, near anchor: CGRect, within screenFrame: CGRect) -> CGRect {
        let availableWidth = screenFrame.width - 2 * panelEdgeInset
        let availableHeight = screenFrame.height - 2 * panelEdgeInset
        let width = min(size.width, availableWidth)
        let height = min(size.height, availableHeight)

        let minX = screenFrame.minX + panelEdgeInset
        let maxX = screenFrame.maxX - panelEdgeInset - width
        let minY = screenFrame.minY + panelEdgeInset
        let maxY = screenFrame.maxY - panelEdgeInset - height
        let x = min(max(anchor.minX, minX), max(minX, maxX))
        let y = min(max(anchor.maxY - height, minY), max(minY, maxY))
        return CGRect(x: x, y: y, width: width, height: height)
    }

    // MARK: Compact and revealed input

    /// Fit a compact window's height to its content, keeping its top edge
    /// (moved up when the bottom would leave the screen).
    private func fitCompactWindow(_ id: UUID, height: CGFloat) {
        guard let entry = windows[id], !entry.session.isInputRevealed else { return }
        let panel = entry.panel
        let screenFrame = visibleFrameForSelection(panel.frame)
        var frame = panel.frame
        frame.size.height = min(max(height, panel.contentMinSize.height), screenFrame.height - 2 * panelEdgeInset)
        frame.origin.y = max(panel.frame.maxY - frame.height, screenFrame.minY + panelEdgeInset)
        guard abs(frame.height - panel.frame.height) > 0.5 || frame.origin.y != panel.frame.origin.y else { return }
        panel.setFrame(frame, display: true)
    }

    /// The Follow-up button revealed the input: grow the window to the full
    /// Follow-up size from its top-left, and make it key so the input can type.
    private func revealInput(_ id: UUID) {
        guard let panel = windows[id]?.panel else { return }
        panel.contentMinSize = Self.contentMinSize(compact: false)
        let screenFrame = visibleFrameForSelection(panel.frame)
        var frame = Self.initialFrame(near: panel.frame, zoom: settings.toolbarZoom.scale, within: screenFrame)
        // Keep a width the user made larger.
        if panel.frame.width > frame.width {
            frame.size.width = min(panel.frame.width, screenFrame.width - 2 * panelEdgeInset)
        }
        panel.setFrame(frame, display: true)
        panel.makeKeyAndOrderFront(nil)
    }

    // MARK: Close

    /// A new text selection was made: every unpinned window asks to close.
    /// Called by ToolbarController.
    func selectionDidChange() {
        for id in Array(windows.keys) {
            requestClose(id, trigger: .newSelection)
        }
    }

    /// Close every window (app quit).
    func closeAll() {
        for id in Array(windows.keys) {
            closeWindow(id)
        }
    }

    /// Forward a close trigger to the window's session; close when it agrees.
    /// Ignored while a Put back runs.
    private func requestClose(_ id: UUID, trigger: FollowUpSession.CloseTrigger) {
        guard !isPuttingBack, let session = windows[id]?.session else { return }
        if session.requestClose(trigger: trigger) {
            closeWindow(id)
        }
    }

    private func closeWindow(_ id: UUID) {
        removeMonitors(for: id)
        openOrder.removeAll { $0 == id }
        guard let entry = windows.removeValue(forKey: id) else { return }
        entry.session.stop()
        // Also covers a run the session no longer tracks; releases a local
        // model reservation.
        entry.runner.stop()
        // A tooltip child panel would otherwise reappear with the window:
        // ordering out does not run the SwiftUI hover teardown.
        HoverTooltipPanelPresenter.shared.hide(anchor: nil)
        let panel = entry.panel
        panel.orderOut(nil)
        // Drop the SwiftUI tree on the next tick, not inside the button action
        // that may have asked to close.
        DispatchQueue.main.async {
            panel.contentView = nil
        }
    }

    // MARK: Put back and Copy

    /// Paste `text` into the seed's source app, then let an unpinned window show
    /// its close confirmation. Nothing happens (no pasteboard write) when the
    /// source app is gone or its pid now belongs to another app.
    private func putBack(_ text: String, windowID id: UUID) async {
        guard !isPuttingBack, let seed = windows[id]?.session.seed,
              let pid = Self.pasteTargetPID(for: seed) else { return }
        isPuttingBack = true
        let result = await outputHandler.pasteIntoApp(text, pid: pid)
        isPuttingBack = false
        // The window may have closed during the paste.
        guard result == .pasted, windows[id] != nil else { return }
        requestClose(id, trigger: .putBack)
    }

    /// The seed's pid when Put back is allowed and the process is still the
    /// app the selection came from (a pid can be reused by another app).
    private static func pasteTargetPID(for seed: FollowUpSeed) -> pid_t? {
        guard seed.canPasteBack, let pid = seed.sourcePID,
              let app = NSRunningApplication(processIdentifier: pid), !app.isTerminated
        else { return nil }
        if let bundleID = seed.sourceBundleID, app.bundleIdentifier != bundleID {
            return nil
        }
        return pid
    }

    // MARK: Event monitors

    private func installMonitors(for id: UUID) {
        // Escape while this window is key. Local monitors see every PopGuy
        // window's keys, so other windows' events pass through untouched.
        let escape = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard event.keyCode == 53 else { return event }
            let windowNumber = event.windowNumber
            let handled = MainActor.assumeIsolated { () -> Bool in
                guard let self, let panel = self.windows[id]?.panel,
                      panel.isKeyWindow, windowNumber == panel.windowNumber else { return false }
                // Escape cancels an input method composition first.
                if let textView = panel.firstResponder as? NSTextView, textView.hasMarkedText() {
                    return false
                }
                self.requestClose(id, trigger: .escape)
                return true
            }
            return handled ? nil : event
        }

        // A mouse-down in another app (global monitors never see PopGuy's own
        // windows) outside this panel.
        let mouse = NSEvent.addGlobalMonitorForEvents(
            matching: [.leftMouseDown, .rightMouseDown, .otherMouseDown]
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self, let panel = self.windows[id]?.panel else { return }
                // Global monitor events have no window: read the screen location.
                if !panel.frame.contains(NSEvent.mouseLocation) {
                    self.requestClose(id, trigger: .clickOutside)
                }
            }
        }

        monitors[id] = [escape, mouse].compactMap { $0 }
    }

    private func removeMonitors(for id: UUID) {
        for token in monitors.removeValue(forKey: id) ?? [] {
            NSEvent.removeMonitor(token)
        }
    }
}
