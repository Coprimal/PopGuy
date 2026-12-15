// AXReadWorker.swift
// PopGuy
//
// Runs blocking Accessibility reads on a dedicated Dispatch queue so a slow
// or hung source app can never freeze the main thread.

import Foundation

/// Outcome of one `AXReadWorker.read` call.
nonisolated enum AXRead<T: Sendable>: Sendable {
    /// The job ran and returned before the caller's deadline.
    case value(T)
    /// The deadline passed first: either the job was still running (its late
    /// result is dropped) or it was still waiting and never ran.
    case timedOut
    /// A newer request for the same pid replaced this one while it was
    /// waiting, this request found the pid's pending slot held by a
    /// higher-priority one, or the calling Task was cancelled. The job never
    /// ran, or its result is dropped.
    case superseded
}

/// How much a waiting `AXReadWorker` request is worth to the user. A new
/// request for a busy pid takes the pending slot only when its priority is at
/// least the waiting one's; otherwise the new request gives up.
nonisolated enum AXReadPriority: Int, Sendable, Comparable {
    /// A low-value re-check (the toolbar's selection-cleared probe).
    case background
    /// A selection-pipeline probe or capture.
    case pipeline
    /// An explicit user trigger (the Cmd+C+C chord or an action hotkey).
    case explicit

    static func < (lhs: AXReadPriority, rhs: AXReadPriority) -> Bool {
        lhs.rawValue < rhs.rawValue
    }
}

/// Runs synchronous Accessibility jobs (AX IPC to another process) off the
/// main thread, with a caller deadline and per-pid single-flight.
///
/// Why a Dispatch queue and not the Swift concurrency cooperative pool: an
/// AX call blocks its thread until the target app answers, which can take
/// seconds when that app is busy or hung. Blocking work on the cooperative
/// pool would hold one of its few threads and starve every other Task.
/// The worker therefore hops explicitly onto its own concurrent Dispatch
/// queue; it never relies on a nonisolated async function to leave the main
/// actor (with approachable concurrency those run on the caller's actor).
///
/// Rules:
/// - At most one job runs per pid. A request for a busy pid takes that pid's
///   single pending slot when its priority is at least the waiting
///   request's: the replaced request resolves `.superseded` at once (latest
///   wins among equals). A lower-priority request never takes an occupied
///   slot: it resolves `.superseded` at once and the pending request is
///   kept. With an empty slot any request queues normally.
/// - The deadline is measured from the call. A pending request whose
///   deadline passes resolves `.timedOut` and its job never runs. A running
///   job cannot be interrupted (a blocked AX call is not cancellable): its
///   caller resolves `.timedOut`, but the pid stays busy until the job
///   really returns, then the pending job (if any) starts. This bounds the
///   threads one hung app can hold to one.
/// - Requests for different pids run concurrently.
/// - If the calling Task is cancelled while waiting, the call resolves
///   `.superseded`.
/// - Every caller is resumed exactly once. All bookkeeping lives on the main
///   actor (no locks); job results hop back to the main actor.
///
/// The main thread never waits synchronously on the queue (no sync dispatch,
/// no semaphores).
///
/// A job for PopGuy's own pid (its Settings or Composer window in front) runs
/// at once on the main actor, never on the queue: AppKit answers AX calls to
/// its own process in-process, on the calling thread, and may call @MainActor
/// code there (reading the status menu's children runs its delegate's
/// menuNeedsUpdate), which traps off the main thread (GitHub issue #19).
/// That read is no IPC, so it cannot hang on another app.
@MainActor
final class AXReadWorker {
    static let shared = AXReadWorker()

    private enum Abandon {
        case timedOut
        case superseded
    }

    /// One unresolved request. Type-erased so requests of any result type
    /// share the per-pid bookkeeping.
    private struct Entry {
        let pid: pid_t
        let deadline: ContinuousClock.Instant
        let priority: AXReadPriority
        /// Hands the job to the queue. Called at most once.
        let start: () -> Void
        /// Resumes the caller with `.timedOut` or `.superseded`.
        let abandon: (Abandon) -> Void
        var timer: Task<Void, Never>?
    }

    private let queue = DispatchQueue(
        label: "PopGuy.AXRead",
        qos: .userInitiated,
        attributes: .concurrent
    )

    /// Requests whose caller has not been resumed yet, by request id.
    private var live: [UInt64: Entry] = [:]
    /// Pids with a job running on the queue (resolved or not).
    private var inFlight: Set<pid_t> = []
    /// The single waiting request per busy pid.
    private var pending: [pid_t: UInt64] = [:]
    private var nextID: UInt64 = 0

    init() {}

    /// Runs `job` on the worker queue (PopGuy's own pid: at once on the main
    /// actor, see the type's doc) and returns its result, unless the
    /// deadline passes first (`.timedOut`), a newer request for the same pid
    /// replaces this one while it waits (`.superseded`), or the calling Task
    /// is cancelled (`.superseded`).
    ///
    /// `priority` decides who keeps the pid's pending slot: this request
    /// replaces a waiting one of the same or lower priority, and resolves
    /// `.superseded` at once when the waiting one has a higher priority (so a
    /// background re-check never costs a user's capture its read).
    func read<T: Sendable>(
        pid: pid_t,
        deadline: Duration,
        priority: AXReadPriority = .pipeline,
        _ job: @escaping @Sendable () -> T
    ) async -> AXRead<T> {
        if Task.isCancelled { return .superseded }
        if pid == ProcessInfo.processInfo.processIdentifier { return .value(job()) }
        let id = nextID
        nextID &+= 1
        let due = ContinuousClock.now.advanced(by: deadline)

        return await withTaskCancellationHandler {
            await withCheckedContinuation { (continuation: CheckedContinuation<AXRead<T>, Never>) in
                let start = { [queue] in
                    queue.async {
                        let value = job()
                        Task { @MainActor in
                            if self.claim(id) != nil {
                                continuation.resume(returning: .value(value))
                            }
                            self.jobReturned(pid: pid)
                        }
                    }
                }
                let abandon = { (reason: Abandon) in
                    switch reason {
                    case .timedOut: continuation.resume(returning: .timedOut)
                    case .superseded: continuation.resume(returning: .superseded)
                    }
                }
                submit(
                    id: id,
                    entry: Entry(pid: pid, deadline: due, priority: priority, start: start, abandon: abandon)
                )
            }
        } onCancel: {
            Task { @MainActor [weak self] in
                self?.resolve(id, as: .superseded)
            }
        }
    }

    // MARK: - Bookkeeping (main actor)

    private func submit(id: UInt64, entry: Entry) {
        // A request never replaces a waiting one of higher priority: it gives
        // up before any bookkeeping (no timer, no live entry).
        if let waitingID = pending[entry.pid],
           let waiting = live[waitingID],
           waiting.priority > entry.priority {
            entry.abandon(.superseded)
            return
        }
        var entry = entry
        let due = entry.deadline
        entry.timer = Task { [weak self] in
            try? await Task.sleep(until: due, clock: .continuous)
            guard !Task.isCancelled else { return }
            self?.resolve(id, as: .timedOut)
        }
        live[id] = entry

        if inFlight.contains(entry.pid) {
            if let replaced = pending.updateValue(id, forKey: entry.pid),
               let old = claim(replaced) {
                old.abandon(.superseded)
            }
        } else {
            inFlight.insert(entry.pid)
            entry.start()
        }
    }

    /// Removes a still-unresolved request and stops its timer. Returns nil if
    /// the caller was already resumed, so every caller resumes exactly once.
    private func claim(_ id: UInt64) -> Entry? {
        guard let entry = live.removeValue(forKey: id) else { return nil }
        entry.timer?.cancel()
        return entry
    }

    /// Resolves a request early (deadline or cancellation). A pending request
    /// leaves its slot and never runs; a running one keeps its pid busy.
    private func resolve(_ id: UInt64, as reason: Abandon) {
        guard let entry = claim(id) else { return }
        if pending[entry.pid] == id {
            pending[entry.pid] = nil
        }
        entry.abandon(reason)
    }

    /// Called on main when a job really returned: frees the pid and starts
    /// its pending request, unless that one's deadline already passed.
    private func jobReturned(pid: pid_t) {
        inFlight.remove(pid)
        guard let nextID = pending.removeValue(forKey: pid),
              let next = live[nextID] else { return }
        if ContinuousClock.now >= next.deadline {
            resolve(nextID, as: .timedOut)
            return
        }
        inFlight.insert(pid)
        next.start()
    }
}
