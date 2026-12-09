// FollowUpView.swift
// PopGuy — FollowUp
//
// SwiftUI content of one Follow-up window (hosted in a floating AppKit panel
// by FollowUpPanelController). Renders a FollowUpSession: the selected-text
// header, the conversation (user bubbles, AI messages with a per-message
// Diff/Text toggle), the instruction input, the Follow-up action buttons, the
// Put back / Copy footer and the close confirmation.
//
// The view owns no window logic: closing, Put back and Copy go through the
// controller's closures. Colors are semantic and the card reuses the toolbar's
// chrome, so the window follows the app theme (the panel inherits the
// application appearance).
//
// UNTRUSTED DATA: the selection, instructions and results are plain text;
// results are rendered as Markdown only through MarkdownResultView when
// "Preserve formatting" is on, never as markup otherwise.

import AppKit
import SwiftUI

struct FollowUpView: View {

    @ObservedObject var session: FollowUpSession
    /// Read for the Follow-up action buttons, custom action icons and titles,
    /// "Preserve formatting", the result font size and the toolbar zoom.
    @ObservedObject var settings: SettingsStore

    /// The window should close now (the session already agreed).
    let onClose: () -> Void
    /// Paste the text into the source app; returns when the paste is done.
    let onPutBack: (String) async -> Void
    /// Write the text to the pasteboard.
    let onCopy: (String) -> Void
    /// Make the window key so the revealed input can type (the panel is
    /// non-activating and a button click may leave it non-key).
    let onRevealInput: () -> Void

    // MARK: Layout constants (unzoomed points)

    /// Transparent space around the card so its shadow can draw (the panel has
    /// no window shadow, like the toolbar).
    static let shadowInset: CGFloat = 12
    /// Smallest card size that keeps the input and footer usable.
    static let minimumCardSize = CGSize(width: 360, height: 320)

    /// Longest selection shown in full in the header's tooltip (as the toolbar).
    private static let selectedTextTooltipLimit = 600

    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    @FocusState private var inputFocused: Bool
    /// Diff (true) or Text (false) the user picked per AI message; messages
    /// without an entry use the default (see `showsDiff`).
    @State private var diffChoices: [UUID: Bool] = [:]
    /// Diff of (baseline, text) per finished AI message, computed once.
    @State private var diffCache: [UUID: [DiffSegment]] = [:]
    /// Message whose Copy button was just used (brief checkmark).
    @State private var copiedMessageID: UUID?
    /// The footer Copy button was just used.
    @State private var footerCopyConfirmed = false
    @State private var isPuttingBack = false
    /// Action button that started the current run (shows its spinner).
    @State private var runningActionID: ActionIdentifier?

    // MARK: Metrics

    private var zoom: CGFloat { settings.toolbarZoom.scale }
    private var metrics: ToolbarMetrics { ToolbarMetrics(zoom: zoom) }
    private var fontScale: CGFloat { settings.zoomIncludesFontSize ? zoom : 1 }
    private func z(_ v: CGFloat) -> CGFloat { v * zoom }

    private func chromeFont(_ style: NSFont.TextStyle) -> Font {
        .system(size: NSFont.preferredFont(forTextStyle: style).pointSize * zoom)
    }

    private func chromeNSFont(_ style: NSFont.TextStyle) -> NSFont {
        NSFont.systemFont(ofSize: NSFont.preferredFont(forTextStyle: style).pointSize * zoom)
    }

    private var footerButtonFont: Font { .system(size: NSFont.smallSystemFontSize * zoom) }
    private var footerButtonHeight: CGFloat { NSFont.smallSystemFontSize * zoom * 2 }
    private var sectionPadding: CGFloat { z(12) }
    private var messagePadding: CGFloat { z(10) }
    private var cardRadius: CGFloat { metrics.cardRadius * 1.2 }

    // MARK: Body

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
                .padding(sectionPadding)
            Divider()
            messageList
            if session.closeState == .confirming {
                Divider()
                confirmationStrip
            }
            Divider()
            bottomArea
                .padding(sectionPadding)
        }
        .frame(
            minWidth: Self.minimumCardSize.width,
            maxWidth: .infinity,
            minHeight: Self.minimumCardSize.height,
            maxHeight: .infinity,
            alignment: .top
        )
        .modifier(ToolbarCardBackground(cornerRadius: cardRadius))
        .padding(Self.shadowInset)
        .onAppear {
            updateDiffCache()
            // The panel is made key in the same event; focus on the next tick.
            DispatchQueue.main.async { inputFocused = true }
        }
        .onChange(of: finishedMessageIDs) { _ in updateDiffCache() }
        .onChange(of: session.isRunning) { running in
            if !running { runningActionID = nil }
        }
    }

    // MARK: Header

    /// The selected text (always shown, whatever "Show selected text" says),
    /// with the window chrome (Pin, X).
    private var header: some View {
        HStack(alignment: .top, spacing: z(8)) {
            selectedTextHeader
            pinButton
            closeButton
        }
    }

    private var selectedTextHeader: some View {
        let text = session.seed.selectionText
        let tooltip = text.count > Self.selectedTextTooltipLimit
            ? String(text.prefix(Self.selectedTextTooltipLimit)) + "…"
            : text
        return SelectedTextHeader(text: text, zoom: fontScale)
            .fixedSize(horizontal: false, vertical: true)
            .hoverTooltip(tooltip)
    }

    /// Pins or unpins the window. Pinning goes through the confirmation's Pin
    /// choice so a showing confirmation closes too; unpinning brings back the
    /// close confirmation for every close trigger.
    private var pinButton: some View {
        let pinned = session.isPinned
        return Button {
            if pinned {
                session.isPinned = false
            } else {
                session.confirm(.pin)
            }
        } label: {
            Image(systemName: pinned ? "pin.fill" : "pin")
                .font(footerButtonFont)
        }
        .buttonStyle(PanelButtonStyle(height: footerButtonHeight, iconOnly: true))
        .hoverTooltip(pinned ? "Unpin" : "Pin")
        .accessibilityLabel(pinned ? "Unpin" : "Pin")
    }

    private var closeButton: some View {
        Button {
            if session.requestClose(trigger: .closeButton) { onClose() }
        } label: {
            Image(systemName: "xmark")
                .font(footerButtonFont.weight(.semibold))
        }
        .buttonStyle(PanelButtonStyle(height: footerButtonHeight, iconOnly: true))
        .hoverTooltip("Close")
        .accessibilityLabel("Close")
    }

    // MARK: Message list

    private var messageList: some View {
        GeometryReader { geo in
            ScrollViewReader { proxy in
                ScrollView(.vertical) {
                    VStack(alignment: .leading, spacing: z(12)) {
                        ForEach(session.messages) { message in
                            messageRow(message, listWidth: geo.size.width)
                                .id(message.id)
                        }
                        Color.clear
                            .frame(height: 1)
                            .id(Self.bottomAnchorID)
                    }
                    .padding(sectionPadding)
                }
                .onAppear {
                    DispatchQueue.main.async { proxy.scrollTo(Self.bottomAnchorID, anchor: .bottom) }
                }
                .onChange(of: session.messages.count) { _ in
                    withAnimation(reduceMotion ? nil : .easeOut(duration: 0.2)) {
                        proxy.scrollTo(Self.bottomAnchorID, anchor: .bottom)
                    }
                }
                // Follow the streaming text without animating every chunk.
                .onChange(of: session.messages.last?.text) { _ in
                    proxy.scrollTo(Self.bottomAnchorID, anchor: .bottom)
                }
                // A finished message can grow when it swaps to its diff or to
                // Markdown; scroll once that view has its height.
                .onChange(of: diffCache.count) { _ in
                    DispatchQueue.main.async { proxy.scrollTo(Self.bottomAnchorID, anchor: .bottom) }
                }
                .onChange(of: session.isRunning) { running in
                    guard !running else { return }
                    DispatchQueue.main.async { proxy.scrollTo(Self.bottomAnchorID, anchor: .bottom) }
                }
            }
        }
        .frame(maxHeight: .infinity)
    }

    private static let bottomAnchorID = "followUpBottom"

    @ViewBuilder
    private func messageRow(_ message: FollowUpMessage, listWidth: CGFloat) -> some View {
        switch message.role {
        case .user:
            userMessage(message)
        case .ai:
            aiMessage(message, listWidth: listWidth)
        }
    }

    /// A right-aligned bubble with the instruction or the action name.
    private func userMessage(_ message: FollowUpMessage) -> some View {
        HStack(alignment: .top, spacing: z(6)) {
            Spacer(minLength: z(40))
            copyMessageButton(message)
            Text(message.text)
                .font(settings.resultFontSize.font(scale: fontScale))
                .textSelection(.enabled)
                .fixedSize(horizontal: false, vertical: true)
                .multilineTextAlignment(.leading)
                .padding(.horizontal, messagePadding)
                .padding(.vertical, z(6))
                .background(
                    RoundedRectangle(cornerRadius: metrics.cardRadius, style: .continuous)
                        .fill(Color.accentColor.opacity(0.15))
                )
        }
        .frame(maxWidth: .infinity, alignment: .trailing)
    }

    private func aiMessage(_ message: FollowUpMessage, listWidth: CGFloat) -> some View {
        VStack(alignment: .leading, spacing: z(8)) {
            HStack(spacing: z(8)) {
                if diffSegments(for: message) != nil {
                    FollowUpDiffTextToggle(
                        showsDiff: diffBinding(for: message),
                        zoom: zoom,
                        font: footerButtonFont,
                        height: footerButtonHeight
                    )
                } else if message.isStreaming {
                    ProgressView()
                        .progressViewStyle(.circular)
                        .controlSize(.small)
                        .scaleEffect(0.7)
                        .frame(height: footerButtonHeight)
                }
                Spacer(minLength: 0)
                if !message.isStreaming {
                    copyMessageButton(message)
                }
            }
            aiMessageBody(message, listWidth: listWidth)
            if message.isStopped {
                Text("Stopped")
                    .font(chromeFont(.caption1))
                    .foregroundStyle(.secondary)
            }
        }
        .padding(messagePadding)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            RoundedRectangle(cornerRadius: metrics.cardRadius, style: .continuous)
                .fill(Color.primary.opacity(0.04))
        )
    }

    @ViewBuilder
    private func aiMessageBody(_ message: FollowUpMessage, listWidth: CGFloat) -> some View {
        if message.isError {
            HStack(alignment: .top, spacing: z(6)) {
                Image(systemName: "exclamationmark.triangle")
                    .font(chromeFont(.caption1))
                    .foregroundStyle(.red)
                SelectableToolbarErrorText(
                    message: message.text,
                    font: chromeNSFont(.caption1),
                    textColor: .systemRed
                )
                .frame(maxWidth: .infinity, alignment: .leading)
                .layoutPriority(1)
            }
        } else if message.isStreaming && message.text.isEmpty {
            Text("Working…")
                .font(chromeFont(.callout))
                .foregroundStyle(.secondary)
        } else if message.isStreaming || message.isStopped {
            // Partial output stays plain text: incomplete Markdown is unsafe to parse.
            plainText(message.text)
        } else if let segments = diffSegments(for: message), showsDiff(message) {
            DiffView(
                segments: segments,
                font: settings.resultFontSize.nsFont(scale: fontScale)
            )
            // The AppKit-backed diff needs an explicit width to wrap.
            .frame(width: max(0, listWidth - 2 * sectionPadding - 2 * messagePadding), alignment: .topLeading)
        } else if settings.preserveFormatting {
            MarkdownResultView(source: message.text, font: settings.resultFontSize.font(scale: fontScale))
                .textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)
        } else {
            plainText(message.text)
        }
    }

    private func plainText(_ text: String) -> some View {
        Text(text)
            .font(settings.resultFontSize.font(scale: fontScale))
            .textSelection(.enabled)
            .lineLimit(nil)
            .fixedSize(horizontal: false, vertical: true)
            .multilineTextAlignment(.leading)
            .frame(maxWidth: .infinity, alignment: .leading)
    }

    /// Copies the message's raw text: the Markdown source of an AI result, the
    /// instruction or action name of a user message.
    private func copyMessageButton(_ message: FollowUpMessage) -> some View {
        let confirmed = copiedMessageID == message.id
        return Button {
            onCopy(message.text)
            copiedMessageID = message.id
            Task { @MainActor in
                try? await Task.sleep(for: .milliseconds(500))
                if copiedMessageID == message.id { copiedMessageID = nil }
            }
        } label: {
            copyIcon(confirmed: confirmed)
        }
        .buttonStyle(PanelButtonStyle(height: footerButtonHeight, iconOnly: true))
        .disabled(message.text.isEmpty)
        .hoverTooltip("Copy as Markdown")
        .accessibilityLabel("Copy as Markdown")
    }

    private func copyIcon(confirmed: Bool) -> some View {
        ZStack {
            Image(systemName: "doc.on.doc")
                .font(footerButtonFont)
                .opacity(confirmed ? 0 : 1)
            Image(systemName: "checkmark")
                .font(footerButtonFont)
                .opacity(confirmed ? 1 : 0)
        }
        .animation(.easeInOut(duration: 0.15), value: confirmed)
    }

    // MARK: Diff state

    /// Ids of finished, successful AI messages: the only ones with a diff.
    private var finishedMessageIDs: [UUID] {
        session.messages.filter(\.isSuccessfulResult).map(\.id)
    }

    /// Computes the diff of each newly finished message once (never in `body`:
    /// the list re-renders on every streamed chunk).
    private func updateDiffCache() {
        var cache = diffCache
        let seedMessageID = session.messages.first?.id
        for message in session.messages where message.isSuccessfulResult && cache[message.id] == nil {
            guard let baseline = message.baseline else { continue }
            // The seed result offers a diff only when its action does (Improve,
            // Proofread), as in the toolbar: skip the diff work otherwise.
            if message.id == seedMessageID, !session.seed.isDiffCapable { continue }
            cache[message.id] = DiffAlgorithm.diff(original: baseline, improved: message.text)
        }
        if cache != diffCache { diffCache = cache }
    }

    /// The message's diff when it has one worth showing: a finished result that
    /// differs from its baseline (see `updateDiffCache` for the seed result).
    private func diffSegments(for message: FollowUpMessage) -> [DiffSegment]? {
        guard message.isSuccessfulResult, let segments = diffCache[message.id],
              segments.contains(where: { $0.kind != .equal }) else { return nil }
        return segments
    }

    private var lastAIMessageID: UUID? {
        session.messages.last(where: { $0.role == .ai })?.id
    }

    /// The user's choice, else Diff only for the last AI message of a turn that
    /// rewrites the text (a typed instruction or a diff-capable action).
    private func showsDiff(_ message: FollowUpMessage) -> Bool {
        diffChoices[message.id] ?? (message.id == lastAIMessageID && message.isDiffCapable)
    }

    private func diffBinding(for message: FollowUpMessage) -> Binding<Bool> {
        Binding(
            get: { showsDiff(message) },
            set: { diffChoices[message.id] = $0 }
        )
    }

    // MARK: Close confirmation

    private var confirmationStrip: some View {
        HStack(spacing: z(8)) {
            Text("Close this follow-up?")
                .font(chromeFont(.callout).weight(.medium))
            Spacer(minLength: z(8))
            Button {
                if session.confirm(.discard) { onClose() }
            } label: {
                Text("Discard").font(footerButtonFont)
            }
            .buttonStyle(PanelButtonStyle(height: footerButtonHeight))
            Button {
                session.confirm(.keep)
            } label: {
                Text("Keep").font(footerButtonFont)
            }
            .buttonStyle(PanelButtonStyle(height: footerButtonHeight, prominent: true))
            Button {
                session.confirm(.pin)
            } label: {
                Label("Pin", systemImage: "pin").font(footerButtonFont)
            }
            .buttonStyle(PanelButtonStyle(height: footerButtonHeight))
        }
        .padding(.horizontal, sectionPadding)
        .padding(.vertical, z(8))
        .background(Color.accentColor.opacity(0.08))
    }

    // MARK: Bottom area

    /// The input and action buttons, or (a pinned result whose input is still
    /// hidden) the Follow-up button that reveals them, absent when Follow-up is
    /// off in Settings. Copy / Put back always show.
    private var bottomArea: some View {
        VStack(alignment: .leading, spacing: z(8)) {
            if session.isInputRevealed {
                inputRow
                if !actionIDs.isEmpty {
                    actionButtons
                }
            } else if settings.followUpEnabled {
                revealInputButton
            }
            footer
        }
    }

    private var revealInputButton: some View {
        Button {
            session.isInputRevealed = true
            onRevealInput()
            // The input appears in this update; focus it on the next tick.
            DispatchQueue.main.async { inputFocused = true }
        } label: {
            Label("Follow-up", systemImage: "bubble.left.and.bubble.right")
                .font(footerButtonFont)
        }
        .buttonStyle(PanelButtonStyle(height: footerButtonHeight))
    }

    /// Multi-line instruction input: Return sends, Shift+Return adds a line.
    private var inputRow: some View {
        HStack(alignment: .bottom, spacing: z(8)) {
            TextField("Ask for a change (e.g. more formal)", text: $session.draft, axis: .vertical)
                .textFieldStyle(.roundedBorder)
                .font(.system(size: NSFont.systemFontSize * zoom))
                .lineLimit(1...4)
                .focused($inputFocused)
                .onSubmit(sendDraft)
                .background(ShiftReturnNewlineHandler())
            if session.isRunning {
                Button(action: { session.stop() }) {
                    Image(systemName: "stop.fill").font(footerButtonFont)
                }
                .buttonStyle(PanelButtonStyle(height: footerButtonHeight, iconOnly: true))
                .hoverTooltip("Stop")
                .accessibilityLabel("Stop")
            } else {
                let reason = session.instructionDisabledReason
                Button(action: sendDraft) {
                    Image(systemName: "arrow.up").font(footerButtonFont.weight(.semibold))
                }
                .buttonStyle(PanelButtonStyle(height: footerButtonHeight, iconOnly: true, prominent: true))
                .disabled(reason != nil || isDraftBlank)
                .hoverTooltip(reason ?? "Send")
                .accessibilityLabel("Send")
            }
        }
    }

    private var isDraftBlank: Bool {
        session.draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    /// Sends the draft (Return or the Send button). Running state is checked
    /// first: during this window's own local run the reason says another run
    /// is in progress.
    private func sendDraft() {
        guard !session.isRunning, session.instructionDisabledReason == nil else { return }
        if session.send(instruction: session.draft) {
            runningActionID = nil
        }
        // Submitting can end editing; keep typing in the field.
        DispatchQueue.main.async { inputFocused = true }
    }

    /// The Follow-up action buttons (at most `SettingsStore.followUpActionLimit`).
    private var actionIDs: [ActionIdentifier] {
        Array(settings.effectiveFollowUpActionIDs.prefix(SettingsStore.followUpActionLimit))
    }

    private var actionButtons: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: metrics.groupSpacing) {
                ForEach(actionIDs, id: \.self) { id in
                    actionButton(for: id)
                }
            }
        }
    }

    @ViewBuilder
    private func actionButton(for id: ActionIdentifier) -> some View {
        if let display = actionDisplay(for: id) {
            let reason = session.isRunning ? nil : session.disabledReason(forActionID: id)
            ToolbarActionButton(
                icon: display.icon,
                label: display.label,
                isRunning: session.isRunning && runningActionID == id,
                isDisabled: session.isRunning || reason != nil,
                zoom: zoom,
                controlHeight: metrics.controlHeight,
                controlRadius: metrics.controlRadius,
                action: {
                    if session.run(actionID: id) { runningActionID = id }
                }
            )
            .hoverTooltip(reason ?? "")
        }
    }

    /// Icon and label of a Follow-up action button, as the toolbar shows them
    /// (custom actions use their own icon and title). Nil for an action that no
    /// longer exists or never appears in Follow-up.
    private func actionDisplay(for id: ActionIdentifier) -> (icon: ActionIcon, label: String)? {
        switch id {
        case .builtin(.improve):   return (.sfSymbol("wand.and.stars"), "Improve")
        case .builtin(.shorten):   return (.sfSymbol("text.badge.minus"), "Shorten")
        case .builtin(.proofread): return (.sfSymbol("checkmark.bubble"), "Proofread")
        case .builtin(.translate): return (.sfSymbol("character.bubble"), "Translate")
        case .builtin(.prompt), .speak, .dictionary:
            return nil
        case .custom(let uuid):
            return settings.customActions.first(where: { $0.id == uuid }).map { ($0.icon, $0.title) }
        }
    }

    /// Copy and Put back act on the last AI response.
    private var footer: some View {
        HStack(spacing: z(8)) {
            Button {
                onCopy(session.latestResult)
                footerCopyConfirmed = true
                Task { @MainActor in
                    try? await Task.sleep(for: .milliseconds(500))
                    footerCopyConfirmed = false
                }
            } label: {
                copyIcon(confirmed: footerCopyConfirmed)
            }
            .buttonStyle(PanelButtonStyle(height: footerButtonHeight, iconOnly: true))
            .hoverTooltip("Copy")
            .accessibilityLabel("Copy")

            if session.seed.canPasteBack {
                Button {
                    putBack()
                } label: {
                    Label("Put back", systemImage: "arrow.uturn.backward.circle")
                        .font(footerButtonFont)
                }
                .buttonStyle(PanelButtonStyle(height: footerButtonHeight, prominent: true))
                .disabled(isPuttingBack)
                .hoverTooltip("Put back into \(session.seed.sourceAppName ?? "the app")")
            }
            Spacer(minLength: 0)
        }
    }

    private func putBack() {
        guard !isPuttingBack else { return }
        isPuttingBack = true
        let text = session.latestResult
        Task { @MainActor in
            await onPutBack(text)
            isPuttingBack = false
        }
    }
}

// MARK: - FollowUpDiffTextToggle

/// The toolbar's Diff/Text capsule track (same metrics and sliding accent
/// thumb), bound to one message's choice. The toolbar's toggle reads its shared
/// view model, so it cannot be reused here directly.
private struct FollowUpDiffTextToggle: View {
    @Binding var showsDiff: Bool
    let zoom: CGFloat
    let font: Font
    let height: CGFloat

    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    /// Where the thumb sits (true = under Text). Follows `showsDiff` in its own
    /// animated transaction, so the body's height change does not animate.
    @State private var thumbOnText = false

    private var tabWidth: CGFloat { 44 * zoom }

    var body: some View {
        HStack(spacing: 0) {
            tab("Diff", diff: true)
            tab("Text", diff: false)
        }
        .background(alignment: .leading) {
            Capsule()
                .fill(Color.accentColor)
                .frame(width: tabWidth)
                .offset(x: thumbOnText ? tabWidth : 0)
        }
        .onAppear { thumbOnText = !showsDiff }
        .onChange(of: showsDiff) { diff in
            DispatchQueue.main.async {
                withAnimation(reduceMotion ? nil : .spring(response: 0.3, dampingFraction: 0.85)) {
                    thumbOnText = !diff
                }
            }
        }
        .padding(2 * zoom)
        .background(Capsule().fill(Color.primary.opacity(0.1)))
        .fixedSize()
    }

    private func tab(_ title: String, diff: Bool) -> some View {
        let isSelected = showsDiff == diff
        return Button {
            showsDiff = diff
        } label: {
            Text(title)
                .font(font)
                .lineLimit(1)
                .foregroundStyle(isSelected ? AnyShapeStyle(Color.white) : AnyShapeStyle(.primary))
                .frame(width: tabWidth, height: height - 4 * zoom)
                .contentShape(Capsule())
        }
        .buttonStyle(.plain)
    }
}

// MARK: - ShiftReturnNewlineHandler

/// Makes Shift+Return insert a new line in the window's instruction field
/// (Return alone submits). A SwiftUI vertical text field on macOS 13 has no
/// key-press API, so an AppKit local key monitor, scoped to this view's
/// window, sends the field editor its "insert newline" command instead.
private struct ShiftReturnNewlineHandler: NSViewRepresentable {
    func makeNSView(context: Context) -> MonitorView { MonitorView() }

    func updateNSView(_ nsView: MonitorView, context: Context) {}

    static func dismantleNSView(_ nsView: MonitorView, coordinator: ()) {
        nsView.removeMonitor()
    }

    final class MonitorView: NSView {
        private var monitor: Any?

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            removeMonitor()
            guard window != nil else { return }
            monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                // `self?.handle(event) ?? event` would turn the swallowing nil back into the event.
                guard let self else { return event }
                return self.handle(event)
            }
        }

        func removeMonitor() {
            if let monitor { NSEvent.removeMonitor(monitor) }
            monitor = nil
        }

        /// Return (main or keypad) with only Shift held, typed into an editable
        /// text view of this window: insert a line break and swallow the event.
        private func handle(_ event: NSEvent) -> NSEvent? {
            let returnKeyCodes: Set<UInt16> = [36, 76]
            guard let window, event.window === window,
                  returnKeyCodes.contains(event.keyCode),
                  event.modifierFlags.intersection([.shift, .control, .option, .command]) == .shift,
                  let textView = window.firstResponder as? NSTextView,
                  textView.isEditable, !textView.hasMarkedText()
            else { return event }
            textView.insertNewlineIgnoringFieldEditor(nil)
            return nil
        }
    }
}
