// AXReadWorkerTests.swift
// PopGuyTests
//
// Core contract of AXReadWorker: the caller deadline, at most one job per
// pid, latest-wins for the pending slot (by priority), and cancellation.
// Jobs block on a semaphore the test releases; no AX calls are made.

import Testing
import Foundation
import os
@testable import PopGuy

@Suite("AXReadWorker")
@MainActor
struct AXReadWorkerTests {

    @Test("hung job times out; same pid waits, latest wins; other pid runs")
    func hungJobDeadlineSingleFlightLatestWins() async throws {
        let worker = AXReadWorker()
        let hang = DispatchSemaphore(value: 0)
        defer { hang.signal() }
        let hungStarted = OSAllocatedUnfairLock(initialState: false)
        let secondRan = OSAllocatedUnfairLock(initialState: false)
        let thirdRan = OSAllocatedUnfairLock(initialState: false)

        // 1. A job for pid 1 that hangs until the test releases it.
        let first = Task {
            let start = ContinuousClock.now
            let result = await worker.read(pid: 1, deadline: .milliseconds(200)) {
                hungStarted.withLock { $0 = true }
                hang.wait()
                return 1
            }
            return (result, ContinuousClock.now - start)
        }
        try await waitUntil { hungStarted.withLock { $0 } }

        // 2. and 3. Same pid while it hangs: both wait; the third replaces
        // the second. Tasks created in order from the main actor register in
        // order.
        let second = Task {
            await worker.read(pid: 1, deadline: .seconds(5)) {
                secondRan.withLock { $0 = true }
                return 2
            }
        }
        let third = Task {
            await worker.read(pid: 1, deadline: .seconds(5)) {
                thirdRan.withLock { $0 = true }
                return 3
            }
        }

        // 4. Another pid runs at once, off the main thread.
        let other = await worker.read(pid: 2, deadline: .seconds(1)) {
            Thread.isMainThread
        }
        guard case .value(let ranOnMain) = other else {
            Issue.record("other pid: expected .value, got \(other)")
            return
        }
        #expect(ranOnMain == false)
        #expect(secondRan.withLock { $0 } == false)

        guard case .superseded = await second.value else {
            Issue.record("second request should be superseded")
            return
        }

        let (firstResult, elapsed) = await first.value
        guard case .timedOut = firstResult else {
            Issue.record("hung job: expected .timedOut, got \(firstResult)")
            return
        }
        #expect(elapsed >= .milliseconds(150))
        #expect(elapsed < .seconds(1))
        // The pid stays busy while the hung job still runs.
        #expect(thirdRan.withLock { $0 } == false)

        // Release the hung job: the pending third job now runs.
        hang.signal()
        let thirdResult = await third.value
        guard case .value(let three) = thirdResult else {
            Issue.record("third request: expected .value, got \(thirdResult)")
            return
        }
        #expect(three == 3)
        #expect(thirdRan.withLock { $0 } == true)
        #expect(secondRan.withLock { $0 } == false)
    }

    @Test("the pending slot goes to the higher priority; equal or higher displaces")
    func priorityDecidesPendingSlot() async throws {
        let worker = AXReadWorker()
        let hang = DispatchSemaphore(value: 0)
        defer { hang.signal() }
        let hungStarted = OSAllocatedUnfairLock(initialState: false)
        let pipelineRan = OSAllocatedUnfairLock(initialState: false)
        let backgroundRan = OSAllocatedUnfairLock(initialState: false)
        let lateRan = OSAllocatedUnfairLock(initialState: false)

        // A hung job holds pid 1, and a pipeline request takes its pending slot.
        let first = Task {
            await worker.read(pid: 1, deadline: .seconds(2)) {
                hungStarted.withLock { $0 = true }
                hang.wait()
                return 1
            }
        }
        try await waitUntil { hungStarted.withLock { $0 } }
        let pipeline = Task {
            await worker.read(pid: 1, deadline: .seconds(2), priority: .pipeline) {
                pipelineRan.withLock { $0 = true }
                return 2
            }
        }
        // Let the pending request register before the next one.
        try await Task.sleep(for: .milliseconds(20))

        // 1. A background request gives up at once; a short deadline makes an
        // ignored priority fail as .timedOut instead of stalling.
        let background = await worker.read(pid: 1, deadline: .milliseconds(300), priority: .background) {
            backgroundRan.withLock { $0 = true }
            return 3
        }
        guard case .superseded = background else {
            Issue.record("background request: expected .superseded, got \(background)")
            return
        }

        // 2. An explicit request displaces the pending pipeline one.
        let explicit = Task {
            await worker.read(pid: 1, deadline: .seconds(2), priority: .explicit) { 4 }
        }
        let pipelineResult = await pipeline.value
        guard case .superseded = pipelineResult else {
            Issue.record("pending pipeline request: expected .superseded, got \(pipelineResult)")
            return
        }

        // 3. A pipeline request never displaces the pending explicit one.
        let late = await worker.read(pid: 1, deadline: .milliseconds(300), priority: .pipeline) {
            lateRan.withLock { $0 = true }
            return 5
        }
        guard case .superseded = late else {
            Issue.record("late pipeline request: expected .superseded, got \(late)")
            return
        }

        hang.signal()
        let explicitResult = await explicit.value
        guard case .value(let four) = explicitResult else {
            Issue.record("explicit request: expected .value, got \(explicitResult)")
            return
        }
        #expect(four == 4)
        _ = await first.value
        #expect(pipelineRan.withLock { $0 } == false)
        #expect(backgroundRan.withLock { $0 } == false)
        #expect(lateRan.withLock { $0 } == false)
    }

    @Test("a cancelled waiting request resolves .superseded and never runs")
    func cancelledPendingRequestNeverRuns() async throws {
        let worker = AXReadWorker()
        let hang = DispatchSemaphore(value: 0)
        defer { hang.signal() }
        let hungStarted = OSAllocatedUnfairLock(initialState: false)
        let waitingRan = OSAllocatedUnfairLock(initialState: false)

        let first = Task {
            await worker.read(pid: 1, deadline: .seconds(2)) {
                hungStarted.withLock { $0 = true }
                hang.wait()
                return 1
            }
        }
        try await waitUntil { hungStarted.withLock { $0 } }
        let waiting = Task {
            await worker.read(pid: 1, deadline: .seconds(5)) {
                waitingRan.withLock { $0 = true }
                return 2
            }
        }
        // Let it take the pending slot, then cancel it.
        try await Task.sleep(for: .milliseconds(20))
        waiting.cancel()
        let waitingResult = await waiting.value
        guard case .superseded = waitingResult else {
            Issue.record("cancelled request: expected .superseded, got \(waitingResult)")
            return
        }

        // Free the pid. A fresh read runs only after anything still queued for
        // the pid, so once it returns the cancelled job would have run.
        hang.signal()
        _ = await first.value
        let fresh = await worker.read(pid: 1, deadline: .seconds(1)) { 3 }
        guard case .value(let three) = fresh else {
            Issue.record("fresh request: expected .value, got \(fresh)")
            return
        }
        #expect(three == 3)
        #expect(waitingRan.withLock { $0 } == false)
    }

    @Test("normal job returns its value")
    func normalJobReturnsValue() async {
        let worker = AXReadWorker()
        let result = await worker.read(pid: 42, deadline: .seconds(1)) { "hello" }
        guard case .value(let text) = result else {
            Issue.record("expected .value, got \(result)")
            return
        }
        #expect(text == "hello")
    }

    /// AppKit answers AX calls to PopGuy's own process on the calling thread
    /// and may call @MainActor delegates (the status menu's menuNeedsUpdate),
    /// so a read of PopGuy's own pid must run on the main thread (GitHub issue #19).
    @Test("a read of PopGuy's own pid runs its job on the main thread")
    func ownPidReadRunsOnMainThread() async {
        let worker = AXReadWorker()
        let result = await worker.read(pid: ProcessInfo.processInfo.processIdentifier, deadline: .seconds(1)) {
            Thread.isMainThread
        }
        guard case .value(let ranOnMain) = result else {
            Issue.record("expected .value, got \(result)")
            return
        }
        #expect(ranOnMain)
    }

    // MARK: - Helpers

    /// Polls `condition` on the main actor until it holds (1 s cap).
    private func waitUntil(_ condition: () -> Bool) async throws {
        let limit = ContinuousClock.now + .seconds(1)
        while !condition() {
            guard ContinuousClock.now < limit else {
                Issue.record("condition not met within 1 s")
                return
            }
            try await Task.sleep(for: .milliseconds(5))
        }
    }
}
