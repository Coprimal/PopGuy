// FollowUpSession.swift
// PopGuy — FollowUp
//
// State of one Follow-up window: the conversation that started from a toolbar
// result, the draft instruction, pin and close-confirmation state. Owns no
// provider code: every run goes through a `FollowUpRunning` (FollowUpRunner in
// the app, a fake in tests), so the window never reads the shared toolbar view
// model or settings directly.
//
// Turn rules:
//   - The seed's result is turn 1 (its action, no typed instruction).
//   - A turn's baseline is the latest successful AI text, else the selection.
//     An action button runs on the baseline; a typed instruction is composed by
//     FollowUpTranscript with the send mode (last message or full conversation).
//   - Only successful results feed later turns: error messages and stopped
//     (partial) messages are skipped, so a stopped run never becomes the next
//     input.
//
// UNTRUSTED DATA: the selection, instructions and results are plain text.

import Foundation
import Combine

// MARK: - FollowUpMessage

/// One message of a Follow-up conversation.
// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated struct FollowUpMessage: Identifiable, Equatable, Sendable {

    nonisolated enum Role: Sendable, Equatable {
        case user
        case ai
    }

    let id: UUID
    let role: Role
    /// User: the typed instruction or the action name. AI: the result (so far,
    /// while streaming), or the error message.
    var text: String
    /// The turn's typed instruction; nil for an action-button turn.
    let instruction: String?
    /// The action that ran the turn; nil for a typed instruction.
    let actionName: String?
    /// AI: the text the turn ran on (the latest successful AI text, else the
    /// selection), for the diff view. Nil for user messages.
    let baseline: String?
    /// AI: the run failed and `text` is the error message.
    var isError: Bool
    /// AI: the run is still streaming into `text`.
    var isStreaming: Bool
    /// AI: the user stopped the run; `text` is the partial result.
    var isStopped: Bool
    /// AI: the turn rewrites its baseline (a typed instruction or a diff-capable
    /// action), so its view defaults to the diff. False for user messages.
    let isDiffCapable: Bool

    init(
        id: UUID = UUID(),
        role: Role,
        text: String,
        instruction: String? = nil,
        actionName: String? = nil,
        baseline: String? = nil,
        isError: Bool = false,
        isStreaming: Bool = false,
        isStopped: Bool = false,
        isDiffCapable: Bool = false
    ) {
        self.id = id
        self.role = role
        self.text = text
        self.instruction = instruction
        self.actionName = actionName
        self.baseline = baseline
        self.isError = isError
        self.isStreaming = isStreaming
        self.isStopped = isStopped
        self.isDiffCapable = isDiffCapable
    }

    /// True when the action `id` renders a diff against its input: Improve and
    /// Proofread, as in the toolbar (`FollowUpSeed.isDiffCapable`).
    static func isDiffCapable(actionID id: ActionIdentifier) -> Bool {
        id == .builtin(.improve) || id == .builtin(.proofread)
    }

    /// A finished, successful AI result: the only messages later turns build on.
    var isSuccessfulResult: Bool {
        role == .ai && !isError && !isStreaming && !isStopped
    }
}

// MARK: - FollowUpRunning

/// One Follow-up run request, built by the session.
// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated struct FollowUpRunRequest: Sendable, Equatable {

    nonisolated enum Kind: Sendable, Equatable {
        /// A typed instruction: `prompt` is the prompt from
        /// `FollowUpTranscript.compose`, `typed` what the user typed.
        case instruction(prompt: String, typed: String)
        /// A Follow-up action button.
        case action(ActionIdentifier)

        /// A typed instruction rewrites the text; an action does only when it
        /// is diff-capable (Improve, Proofread).
        var isDiffCapable: Bool {
            switch self {
            case .instruction: return true
            case .action(let id): return FollowUpMessage.isDiffCapable(actionID: id)
            }
        }
    }

    let kind: Kind
    /// Engine input: the baseline, or the tagged transcript in full-conversation mode.
    let input: String
    /// The text the turn runs on (latest successful AI text, else the selection):
    /// the quote-strip reference and the history turn's input.
    let baseline: String
    /// The seed's prompt-token values.
    let context: PromptContext
    /// Toolbar history record the turn appends to; nil when history is off.
    let historyRecordID: UUID?
}

/// How `FollowUpRunning.start` answered.
// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated enum FollowUpRunStart: Sendable, Equatable {
    /// The run started; `actionName` names the action button (nil for a typed
    /// instruction).
    case started(actionName: String?)
    /// The run did not start, for the given user-facing reason.
    case refused(String)
}

/// Progress of a started run.
// nonisolated: opts out of SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor (app target).
nonisolated enum FollowUpRunEvent: Sendable, Equatable {
    /// The accumulated text so far.
    case progress(String)
    /// The final result.
    case finished(String)
    /// The run failed. `preempted` is true when a toolbar local model run
    /// stopped it: the session then gives the instruction back to the draft.
    case failed(message: String, preempted: Bool)
}

/// Runs Follow-up turns for a session. The app uses `FollowUpRunner`; tests
/// drive the session with a fake.
@MainActor
protocol FollowUpRunning: AnyObject {
    /// What a typed instruction sends as its input.
    var sendMode: FollowUpSendMode { get }
    /// Provider of typed instructions; nil when no usable Follow-up model is set.
    var instructionProviderKind: ProviderKind? { get }
    /// Provider an action button runs on; nil when `id` cannot run in Follow-up.
    /// Called from view bodies: must stay cheap (no Keychain lookup).
    func providerKind(forActionID id: ActionIdentifier) -> ProviderKind?
    /// Start a run, replacing any run of this runner. `onEvent` is never called
    /// before `start` returns, and never after `stop()` or a newer `start`.
    func start(
        _ request: FollowUpRunRequest,
        onEvent: @escaping @MainActor (FollowUpRunEvent) -> Void
    ) -> FollowUpRunStart
    /// Cancel the current run; no event follows.
    func stop()
}

// MARK: - FollowUpSession

@MainActor
final class FollowUpSession: ObservableObject {

    // MARK: Types

    /// What asked the window to close.
    nonisolated enum CloseTrigger: Sendable, Equatable {
        case closeButton
        case escape
        case clickOutside
        /// A new text selection was made elsewhere.
        case newSelection
        /// A Put back into the source app finished.
        case putBack
    }

    nonisolated enum CloseState: Sendable, Equatable {
        case open
        /// The close confirmation is showing.
        case confirming
    }

    /// The user's answer to the close confirmation.
    nonisolated enum CloseChoice: Sendable, Equatable {
        case discard
        case keep
        case pin
    }

    // MARK: User-facing reasons

    static let noModelReason = "Choose a Follow-up model in Settings → Follow-up"
    static let localModelBusyReason = "Another local model run is in progress"
    static let unavailableActionReason = "This action is not available in Follow-up"

    // MARK: State

    let seed: FollowUpSeed
    @Published private(set) var messages: [FollowUpMessage]
    @Published var draft = ""
    @Published private(set) var isRunning = false
    @Published var isPinned = false
    @Published var isInputRevealed = false
    @Published private(set) var closeState: CloseState = .open

    private let runner: any FollowUpRunning
    private let mlxBusy: MLXBusyMirror
    private var busyObservation: AnyCancellable?
    /// The streaming AI message of the current run.
    private var runningMessageID: UUID?
    /// The typed instruction of the current run, given back on a pre-empt.
    private var runningInstruction: String?

    // MARK: Init

    /// `mlxBusy` defaults to the app-wide mirror; tests pass their own.
    init(seed: FollowUpSeed, runner: any FollowUpRunning, mlxBusy: MLXBusyMirror? = nil) {
        self.seed = seed
        self.runner = runner
        self.mlxBusy = mlxBusy ?? .shared
        self.messages = [FollowUpMessage(
            role: .ai,
            text: seed.firstMessage,
            actionName: seed.actionName,
            baseline: seed.selectionText,
            isDiffCapable: seed.isDiffCapable
        )]
        // Re-render disabled reasons when a local run starts or ends elsewhere.
        busyObservation = self.mlxBusy.objectWillChange.sink { [weak self] _ in
            self?.objectWillChange.send()
        }
    }

    // MARK: Turn inputs

    /// The latest successful AI text, else the selection.
    var latestResult: String {
        messages.last(where: \.isSuccessfulResult)?.text ?? seed.selectionText
    }

    /// Earlier turns for the transcript: every successful AI result, oldest first.
    private var transcriptTurns: [FollowUpTranscript.Turn] {
        messages.filter(\.isSuccessfulResult).map {
            (instruction: $0.instruction, actionName: $0.actionName, output: $0.text)
        }
    }

    // MARK: Disabled reasons

    /// Why the instruction input cannot send now; nil when it can (the caller
    /// also disables it while `isRunning`).
    var instructionDisabledReason: String? {
        guard let kind = runner.instructionProviderKind else { return Self.noModelReason }
        return localModelReason(for: kind)
    }

    /// Why the action button `id` cannot run now; nil when it can (the caller
    /// also disables it while `isRunning`).
    func disabledReason(forActionID id: ActionIdentifier) -> String? {
        guard let kind = runner.providerKind(forActionID: id) else { return Self.unavailableActionReason }
        return localModelReason(for: kind)
    }

    private func localModelReason(for kind: ProviderKind) -> String? {
        kind == .mlxLocal && mlxBusy.isReserved ? Self.localModelBusyReason : nil
    }

    // MARK: Runs

    /// Send a typed instruction. Returns true when the run started; the draft is
    /// then cleared. Blank instructions and sends during a run are ignored.
    @discardableResult
    func send(instruction: String) -> Bool {
        let typed = instruction.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !typed.isEmpty, !isRunning else { return false }
        let composed = FollowUpTranscript.compose(
            instruction: typed,
            mode: runner.sendMode,
            original: seed.selectionText,
            turns: transcriptTurns
        )
        let request = FollowUpRunRequest(
            kind: .instruction(prompt: composed.prompt, typed: typed),
            input: composed.input,
            baseline: latestResult,
            context: seed.promptContext,
            historyRecordID: seed.historyRecordID
        )
        guard begin(request, typed: typed) else { return false }
        draft = ""
        return true
    }

    /// Run the action button `id` on the latest successful AI text (else the
    /// selection). Returns true when the run started.
    @discardableResult
    func run(actionID id: ActionIdentifier) -> Bool {
        guard !isRunning else { return false }
        let baseline = latestResult
        let request = FollowUpRunRequest(
            kind: .action(id),
            input: baseline,
            baseline: baseline,
            context: seed.promptContext,
            historyRecordID: seed.historyRecordID
        )
        return begin(request, typed: nil)
    }

    /// Stop the current run; the AI message keeps its partial text.
    func stop() {
        guard isRunning else { return }
        runner.stop()
        if let index = runningMessageIndex {
            messages[index].isStreaming = false
            messages[index].isStopped = true
        }
        endRun()
    }

    /// Start `request` and append its user and streaming AI messages. A refused
    /// start changes nothing (the UI shows the disabled reason).
    private func begin(_ request: FollowUpRunRequest, typed: String?) -> Bool {
        let messageID = UUID()
        let start = runner.start(request) { [weak self] event in
            self?.handle(event, messageID: messageID)
        }
        guard case .started(let actionName) = start else { return false }
        messages.append(FollowUpMessage(
            role: .user,
            text: typed ?? actionName ?? "",
            instruction: typed,
            actionName: actionName
        ))
        messages.append(FollowUpMessage(
            id: messageID,
            role: .ai,
            text: "",
            instruction: typed,
            actionName: actionName,
            baseline: request.baseline,
            isStreaming: true,
            isDiffCapable: request.kind.isDiffCapable
        ))
        runningMessageID = messageID
        runningInstruction = typed
        isRunning = true
        return true
    }

    private func handle(_ event: FollowUpRunEvent, messageID: UUID) {
        guard messageID == runningMessageID, let index = runningMessageIndex else { return }
        switch event {
        case .progress(let text):
            messages[index].text = text
        case .finished(let text):
            messages[index].text = text
            messages[index].isStreaming = false
            endRun()
        case .failed(let message, let preempted):
            messages[index].text = message
            messages[index].isError = true
            messages[index].isStreaming = false
            // Give a pre-empted instruction back so the user can re-send it,
            // unless they have already typed something new.
            if preempted, let typed = runningInstruction,
               draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                draft = typed
            }
            endRun()
        }
    }

    private var runningMessageIndex: Int? {
        guard let runningMessageID else { return nil }
        return messages.firstIndex { $0.id == runningMessageID }
    }

    private func endRun() {
        runningMessageID = nil
        runningInstruction = nil
        isRunning = false
    }

    // MARK: Close and pin

    /// Ask to close the window. Returns true when it should close now.
    /// Pinned: only the close button closes, without confirmation; other
    /// triggers (Escape, click outside, a new selection, a finished Put back)
    /// are ignored. Unpinned: a finished Put back closes at once (the text is
    /// where it belongs); every other trigger shows the confirmation.
    func requestClose(trigger: CloseTrigger) -> Bool {
        if isPinned {
            guard trigger == .closeButton else { return false }
            stop()
            return true
        }
        if trigger == .putBack {
            stop()
            return true
        }
        closeState = .confirming
        return false
    }

    /// Answer the close confirmation. Returns true when the window should close.
    @discardableResult
    func confirm(_ choice: CloseChoice) -> Bool {
        closeState = .open
        switch choice {
        case .discard:
            stop()
            return true
        case .keep:
            return false
        case .pin:
            isPinned = true
            return false
        }
    }
}
