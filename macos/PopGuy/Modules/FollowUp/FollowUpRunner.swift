// FollowUpRunner.swift
// PopGuy — FollowUp
//
// Runs the turns of one Follow-up window through the shared ActionEngine. Each
// window has its own runner (own Task and generation counter), so windows and
// the toolbar never cancel each other's runs, except through the local MLX
// helper, which is single-flight (see MLXBusyMirror).
//
// Plans (settings, Keychain key, base URL, CLI path) are resolved on the
// MainActor by ActionEngineHandler; the stream itself runs in the nonisolated
// ActionEngine. A typed instruction travels as ActionEngine's literal prompt, so
// it is never prompt-token expanded.
//
// Local-model gate: a run on `.mlxLocal` reserves the busy mirror synchronously
// in `start`, before any await, and refuses when it is reserved. The toolbar
// reserves it unconditionally; when a toolbar local run pre-empts this run, the
// helper fails it and this runner reports "Stopped: another local model run
// started" (the session gives the instruction back to the draft).
//
// UNTRUSTED DATA: inputs, instructions and provider output are plain text.

import Foundation

@MainActor
final class FollowUpRunner: FollowUpRunning {

    static let preemptedMessage = "Stopped: another local model run started"

    private let handler: ActionEngineHandler
    private let mlxBusy: MLXBusyMirror
    private var task: Task<Void, Never>?
    /// Bumped by every `start` and `stop`; a run whose generation is stale
    /// sends no more events.
    private var generation = 0
    /// Local-model reservation of the current run, if it runs on `.mlxLocal`.
    private var localModelToken: MLXBusyMirror.Token?

    /// `mlxBusy` defaults to the app-wide mirror.
    init(handler: ActionEngineHandler, mlxBusy: MLXBusyMirror? = nil) {
        self.handler = handler
        self.mlxBusy = mlxBusy ?? .shared
    }

    deinit {
        // The run's own defer releases its local-model reservation.
        task?.cancel()
    }

    // MARK: FollowUpRunning

    var sendMode: FollowUpSendMode { handler.followUpSendMode }

    var instructionProviderKind: ProviderKind? { handler.followUpInstructionProviderKind }

    func providerKind(forActionID id: ActionIdentifier) -> ProviderKind? {
        handler.followUpProviderKind(for: id)
    }

    func start(
        _ request: FollowUpRunRequest,
        onEvent: @escaping @MainActor (FollowUpRunEvent) -> Void
    ) -> FollowUpRunStart {
        let plan: FollowUpRunPlan
        let typed: String?
        switch request.kind {
        case .instruction(let prompt, let instruction):
            guard let resolved = handler.followUpInstructionPlan(prompt: prompt, context: request.context) else {
                return .refused(FollowUpSession.noModelReason)
            }
            plan = resolved
            typed = instruction
        case .action(let id):
            guard let resolved = handler.followUpPlan(for: id, context: request.context) else {
                return .refused(FollowUpSession.unavailableActionReason)
            }
            plan = resolved
            typed = nil
        }

        stop()

        // Reserve before the first await so two windows cannot both pass the check.
        let token: MLXBusyMirror.Token?
        if plan.config.providerKind == .mlxLocal {
            guard let reserved = mlxBusy.reserveIfFree() else {
                return .refused(FollowUpSession.localModelBusyReason)
            }
            token = reserved
        } else {
            token = nil
        }
        localModelToken = token

        generation += 1
        let myGen = generation
        let engine = handler.engine
        let handler = handler
        let mlxBusy = mlxBusy

        task = Task { @MainActor [weak self] in
            defer { if let token { mlxBusy.release(token) } }
            do {
                let stream = try await engine.dispatch(
                    action: plan.action,
                    input: request.input,
                    config: plan.config,
                    apiKey: plan.apiKey,
                    baseURLOverride: plan.baseURL,
                    executablePathOverride: plan.executablePath,
                    preserveFormatting: plan.preserveFormatting,
                    globalPrompt: plan.globalPrompt,
                    promptContext: plan.promptContext,
                    literalPrompt: plan.literalInstruction
                )
                var accumulated = ""
                for try await chunk in stream {
                    guard self?.generation == myGen else { return }
                    accumulated += chunk
                    onEvent(.progress(accumulated))
                }
                guard self?.generation == myGen else { return }
                let output = ActionEngine.stripWrappingQuotes(from: accumulated, input: request.baseline)
                Self.record(output: output, errorMessage: nil, typed: typed, plan: plan,
                            request: request, handler: handler)
                onEvent(.finished(output))
            } catch {
                guard self?.generation == myGen else { return }
                // Only the toolbar replaces a held reservation, so a lost token
                // means a toolbar local run pre-empted this one. The helper's
                // error then arrives raw (mid-stream) or wrapped by the provider
                // (during launch); the token check covers both and tells a
                // pre-empt from a real helper crash.
                let preempted = token.map { !mlxBusy.isHeld(by: $0) } ?? false
                // A pre-empt is a supersede, not a failure: not logged.
                if !preempted, !DiagnosticsFormat.isCancellation(error) {
                    DiagnosticsLog.shared.log(
                        "followup",
                        "request failed, provider=\(plan.config.providerKind.rawValue) model=\(DiagnosticsFormat.safeModel(plan.config.model)), "
                            + DiagnosticsFormat.errorSummary(error)
                    )
                }
                let message = preempted ? Self.preemptedMessage : error.localizedDescription
                Self.record(output: "", errorMessage: message, typed: typed, plan: plan,
                            request: request, handler: handler)
                onEvent(.failed(message: message, preempted: preempted))
            }
        }
        return .started(actionName: plan.historyActionName)
    }

    func stop() {
        generation += 1
        task?.cancel()
        task = nil
        // Free the helper for other windows at once; the cancelled stream tears
        // the helper request down, and the run's late release is then a no-op.
        if let localModelToken { mlxBusy.release(localModelToken) }
        localModelToken = nil
    }

    // MARK: History

    /// Append the finished turn to the toolbar record, when there is one.
    private static func record(
        output: String,
        errorMessage: String?,
        typed: String?,
        plan: FollowUpRunPlan,
        request: FollowUpRunRequest,
        handler: ActionEngineHandler
    ) {
        guard let recordID = request.historyRecordID else { return }
        handler.recordFollowUpTurn(FollowUpTurnRecord(
            instruction: typed,
            actionName: plan.historyActionName,
            input: request.baseline,
            output: output,
            providerKind: plan.config.providerKind,
            model: plan.config.model,
            success: errorMessage == nil,
            errorMessage: errorMessage,
            timestamp: Date()
        ), to: recordID)
    }
}
