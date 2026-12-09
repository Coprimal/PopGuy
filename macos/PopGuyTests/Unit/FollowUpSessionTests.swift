// FollowUpSessionTests.swift
// PopGuyTests
//
// FollowUpSession driven by a fake FollowUpRunning: which text an action button
// runs on, how a failed run is shown, the close/pin rules, and the MLX busy
// mirror that keeps two local model runs from pre-empting each other.

import Foundation
import Testing
@testable import PopGuy

// MARK: - FakeFollowUpRunner

/// Records each request; the test delivers events after `start` returns, as
/// the real runner does (the session ignores events for a message it has not
/// appended yet).
@MainActor
private final class FakeFollowUpRunner: FollowUpRunning {
    var sendMode: FollowUpSendMode = .lastMessage
    var instructionProviderKind: ProviderKind? = .anthropic
    var actionProviderKind: ProviderKind? = .anthropic

    private(set) var requests: [FollowUpRunRequest] = []
    private var onEvent: (@MainActor (FollowUpRunEvent) -> Void)?

    func providerKind(forActionID id: ActionIdentifier) -> ProviderKind? { actionProviderKind }

    func start(
        _ request: FollowUpRunRequest,
        onEvent: @escaping @MainActor (FollowUpRunEvent) -> Void
    ) -> FollowUpRunStart {
        requests.append(request)
        self.onEvent = onEvent
        if case .action = request.kind { return .started(actionName: "Shorten") }
        return .started(actionName: nil)
    }

    func stop() { onEvent = nil }

    func emit(_ event: FollowUpRunEvent) { onEvent?(event) }
}

// MARK: - FollowUpSessionTests

@Suite("FollowUpSession")
@MainActor
struct FollowUpSessionTests {

    private let seed = FollowUpSeed(
        selectionText: "the selection",
        firstMessage: "first result",
        actionName: "Improve",
        isDiffCapable: true,
        sourceBundleID: "com.example.app",
        sourceAppName: "Example",
        sourcePID: nil,
        canPasteBack: false,
        promptContext: .empty,
        historyRecordID: nil
    )

    private func makeSession(_ runner: FakeFollowUpRunner, mlxBusy: MLXBusyMirror = MLXBusyMirror()) -> FollowUpSession {
        FollowUpSession(seed: seed, runner: runner, mlxBusy: mlxBusy)
    }

    @Test("an action button runs on the last AI response, as input and baseline")
    func actionButtonUsesLastResponse() throws {
        let runner = FakeFollowUpRunner()
        let session = makeSession(runner)

        #expect(session.run(actionID: .builtin(.shorten)))
        runner.emit(.finished("second result"))
        #expect(session.run(actionID: .builtin(.shorten)))

        let request = try #require(runner.requests.last)
        #expect(request.input == "second result")
        #expect(request.baseline == "second result")
        #expect(session.messages.last?.baseline == "second result")
    }

    @Test("a failed run adds an error message and keeps the earlier ones")
    func failedRunAddsErrorMessage() throws {
        let runner = FakeFollowUpRunner()
        let session = makeSession(runner)
        session.run(actionID: .builtin(.shorten))
        runner.emit(.finished("second result"))

        #expect(session.send(instruction: "make it formal"))
        runner.emit(.failed(message: "Request failed", preempted: false))

        #expect(session.messages.map(\.text) == [
            "first result", "Shorten", "second result", "make it formal", "Request failed",
        ])
        let last = try #require(session.messages.last)
        #expect(last.isError)
        #expect(!session.isRunning)
        // The error never becomes the next turn's input.
        #expect(session.latestResult == "second result")
    }

    @Test("unpinned close asks first; pinned X closes directly and other triggers are ignored")
    func closeRules() {
        let session = makeSession(FakeFollowUpRunner())

        #expect(!session.requestClose(trigger: .escape))
        #expect(session.closeState == .confirming)
        #expect(!session.confirm(.keep))
        #expect(session.closeState == .open)

        session.isPinned = true
        #expect(!session.requestClose(trigger: .clickOutside))
        #expect(session.closeState == .open)
        #expect(session.requestClose(trigger: .closeButton))
        #expect(session.closeState == .open)
    }

    @Test("a finished Put back closes an unpinned window at once and leaves a pinned one open")
    func putBackCloseRules() {
        let session = makeSession(FakeFollowUpRunner())
        #expect(session.requestClose(trigger: .putBack))
        #expect(session.closeState == .open)

        let pinned = makeSession(FakeFollowUpRunner())
        pinned.isPinned = true
        #expect(!pinned.requestClose(trigger: .putBack))
        #expect(pinned.closeState == .open)
    }

    @Test("MLX busy mirror: a window reservation is refused while another run holds it")
    func mlxSecondReservationRefused() {
        let mirror = MLXBusyMirror()
        let runner = FakeFollowUpRunner()
        runner.actionProviderKind = .mlxLocal
        let session = makeSession(runner, mlxBusy: mirror)

        let toolbar = mirror.reserve()
        #expect(mirror.reserveIfFree() == nil)
        #expect(session.disabledReason(forActionID: .builtin(.shorten)) == FollowUpSession.localModelBusyReason)

        mirror.release(toolbar)
        #expect(mirror.reserveIfFree() != nil)
    }

    @Test("MLX busy mirror: releasing a stale token leaves the current reservation in place")
    func mlxStaleReleaseIsNoOp() {
        let mirror = MLXBusyMirror()
        let preempted = mirror.reserve()
        let current = mirror.reserve()

        mirror.release(preempted)
        #expect(mirror.isReserved)
        #expect(mirror.isHeld(by: current))

        mirror.release(current)
        #expect(!mirror.isReserved)
    }
}
