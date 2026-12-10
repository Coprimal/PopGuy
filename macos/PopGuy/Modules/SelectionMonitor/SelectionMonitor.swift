// SelectionMonitor.swift
// PopGuy
//
// Observes AXSelectedTextChanged notifications on the frontmost application's
// focused UI element. When the focused app changes, the AXObserver is
// re-attached to the new app's element automatically.
//
// Threading:
//   Attaching and detaching the AXObserver is cross-process Accessibility IPC
//   that a slow or hung source app can stall, so none of it runs on the main
//   thread. A private actor creates and owns the AXObserver, the element the
//   notification is registered on and the observed pid, and sets a short
//   Accessibility messaging timeout on every element before it messages it.
//   App activations (read on the main thread from NSWorkspace) go into an
//   AsyncStream that keeps only the newest command, consumed by one long-lived
//   task, so attaches run in order and the latest one wins. stop() enqueues a
//   detach on the same stream and never waits.
//
//   The observer's run-loop source is added to the main run loop (Core
//   Foundation run-loop calls are thread-safe), so the C callback still fires
//   on the main thread. Its refcon is a retained Sendable sink holding a
//   Sendable closure; the callback reads the pid locally and the closure hops
//   to the main actor to publish the signal.
//
// Manual-QA note:
//   PopGuy is an LSUIElement accessory app and may not receive
//   NSApplication.didBecomeActiveNotification reliably on return from System
//   Settings. The trust-state line in the menu is therefore best verified by
//   reopening the menu (which calls menuNeedsUpdate) rather than relying on
//   app-activation. The human tester should note this.

import AppKit
import ApplicationServices
import Combine

/// Emitted every time AXSelectedTextChanged fires on the frontmost element.
struct SelectionChangedSignal: Sendable {
    /// The PID of the application whose selection changed.
    let pid: pid_t
}

/// Observes `kAXSelectedTextChangedNotification` across all applications via
/// the Accessibility API.
///
/// Re-attaches the AXObserver when the frontmost application changes using
/// `NSWorkspace.didActivateApplicationNotification` on
/// `NSWorkspace.shared.notificationCenter` (the workspace-specific centre,
/// not `NotificationCenter.default`).
@MainActor
final class SelectionMonitor {

    // MARK: - Published output

    /// Fires whenever selected text changes in the frontmost application.
    let selectionChanged = PassthroughSubject<SelectionChangedSignal, Never>()

    // MARK: - Private state

    /// Feeds attach/detach commands to the observer actor (newest wins).
    private let commands: AsyncStream<ObserverCommand>.Continuation
    /// Owns the observer actor (and through it the callback sink) until the
    /// command stream finishes in deinit, then runs a final detach.
    private var consumer: Task<Void, Never>?
    private var activationObserver: NSObjectProtocol?
    /// True between start() and stop(). An attach requested outside that
    /// window (an activation hop still queued at stop()) is dropped, so it can
    /// never replace the detach in the newest-only command stream.
    private var isRunning = false

    // MARK: - Lifecycle

    init() {
        let (stream, continuation) = AsyncStream.makeStream(
            of: ObserverCommand.self,
            bufferingPolicy: .bufferingNewest(1)
        )
        commands = continuation

        let sink = AXObserverSink { [weak self] pid in
            Task { @MainActor [weak self] in
                self?.selectionChanged.send(SelectionChangedSignal(pid: pid))
            }
        }
        let host = AXObserverHost(sink: sink)
        // Captures only the stream and the actor, never self, so the monitor
        // can deinit and finish the stream.
        consumer = Task.detached(priority: .userInitiated) {
            for await command in stream {
                await host.handle(command)
            }
            await host.detach()
        }
    }

    deinit {
        // Ends the consumer loop, which then detaches the observer on the actor.
        commands.finish()
    }

    /// Start monitoring. Safe to call multiple times.
    func start() {
        isRunning = true
        requestAttachToFrontmostApp()

        // NSWorkspace notifications are on `NSWorkspace.shared.notificationCenter`,
        // NOT `NotificationCenter.default`. Using the default center compiles but
        // never fires for workspace events — silent failure.
        activationObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didActivateApplicationNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.requestAttachToFrontmostApp()
            }
        }
    }

    /// Stop monitoring and release the current observer. Never blocks: the
    /// detach is enqueued on the observer actor.
    func stop() {
        isRunning = false
        commands.yield(.detach)
        if let obs = activationObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(obs)
            activationObserver = nil
        }
    }

    // MARK: - Observer management

    private func requestAttachToFrontmostApp() {
        guard isRunning, let pid = NSWorkspace.shared.frontmostApplication?.processIdentifier else { return }
        commands.yield(.attach(pid))
    }
}

// MARK: - Observer actor

/// A command for the observer actor.
private nonisolated enum ObserverCommand: Sendable {
    case attach(pid_t)
    case detach
}

/// The AXObserver callback's refcon: an immutable holder of a Sendable closure.
private nonisolated final class AXObserverSink: Sendable {
    let onSelectionChanged: @Sendable (pid_t) -> Void

    init(onSelectionChanged: @escaping @Sendable (pid_t) -> Void) {
        self.onSelectionChanged = onSelectionChanged
    }
}

/// The AXObserver C callback. Fires on the main thread (the observer's source
/// is on the main run loop); reads the pid locally and hands it to the sink.
private nonisolated func selectionChangedCallback(
    _ observer: AXObserver,
    _ element: AXUIElement,
    _ notification: CFString,
    _ refcon: UnsafeMutableRawPointer?
) {
    guard let refcon else { return }
    var pid: pid_t = 0
    AXUIElementGetPid(element, &pid)
    Unmanaged<AXObserverSink>.fromOpaque(refcon).takeUnretainedValue().onSelectionChanged(pid)
}

/// Creates and owns the AXObserver, its registered element and the observed
/// pid. Every Accessibility message it sends is bounded by a messaging timeout.
private actor AXObserverHost {
    /// Seconds an Accessibility message to the source app may block.
    private let messagingTimeout: Float = 0.5
    /// Strong reference so a per-registration release is never the last one.
    private let sink: AXObserverSink

    private var observer: AXObserver?
    /// The element the notification was registered on; must be the one passed
    /// to AXObserverRemoveNotification.
    private var registeredElement: AXUIElement?
    /// Retain held for the sink while the observer is registered.
    private var registeredRefcon: Unmanaged<AXObserverSink>?
    private var currentPid: pid_t?

    init(sink: AXObserverSink) {
        self.sink = sink
    }

    func handle(_ command: ObserverCommand) {
        switch command {
        case .attach(let pid):
            attach(pid: pid)
        case .detach:
            detach()
        }
    }

    private func attach(pid: pid_t) {
        guard pid != currentPid else { return }

        detach()

        var created: AXObserver?
        guard AXObserverCreate(pid, selectionChangedCallback, &created) == .success,
              let observer = created else { return }

        // CRITICAL 2: Register on the focused element if obtainable, else fall
        // back to the app-level element. Some apps fire AXSelectedTextChanged
        // on the focused text control rather than the app root.
        // Limitation: intra-app focus changes (user moves focus to a different
        // text field within the same app) are not re-registered — the worst
        // case is a missed event from the new field until a re-attach fires.
        let appElement = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(appElement, messagingTimeout)
        let targetElement: AXUIElement
        var focusedRef: AnyObject?
        let focusErr = AXUIElementCopyAttributeValue(
            appElement,
            kAXFocusedUIElementAttribute as CFString,
            &focusedRef
        )
        if focusErr == .success,
           let focusedRef,
           CFGetTypeID(focusedRef as CFTypeRef) == AXUIElementGetTypeID() {
            targetElement = (focusedRef as CFTypeRef) as! AXUIElement
            AXUIElementSetMessagingTimeout(targetElement, messagingTimeout)
        } else {
            targetElement = appElement
        }

        let refcon = Unmanaged.passRetained(sink)

        // FIX 3: If registration on the focused element fails, retry on the
        // app-level element.  Some apps (e.g. Electron-based) report
        // .notificationUnsupported on the focused element but accept the
        // notification on the app root.
        //
        // registeredElement is the element AddNotification actually succeeded
        // on; this is what we must pass to RemoveNotification on detach.
        let registered: AXUIElement
        let obsErr = AXObserverAddNotification(
            observer,
            targetElement,
            kAXSelectedTextChangedNotification as CFString,
            refcon.toOpaque()
        )
        if obsErr == .success {
            // Registration on the focused element succeeded — preferred path.
            registered = targetElement
        } else if targetElement !== appElement {
            // Registration on the focused element failed, and it's a different
            // element from the app root — retry on the app-level element.
            AXUIElementSetMessagingTimeout(appElement, messagingTimeout)
            let retryErr = AXObserverAddNotification(
                observer,
                appElement,
                kAXSelectedTextChangedNotification as CFString,
                refcon.toOpaque()
            )
            guard retryErr == .success else {
                refcon.release()
                return
            }
            registered = appElement
        } else {
            // targetElement was already the appElement and it failed — give up.
            refcon.release()
            return
        }

        // Main run loop, so callbacks fire on the main thread.
        CFRunLoopAddSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(observer), .defaultMode)

        self.observer = observer
        registeredElement = registered
        registeredRefcon = refcon
        currentPid = pid
    }

    func detach() {
        if let observer, let element = registeredElement {
            // Remove the source first so no callback fires during teardown.
            CFRunLoopRemoveSource(
                CFRunLoopGetMain(),
                AXObserverGetRunLoopSource(observer),
                .defaultMode
            )
            AXUIElementSetMessagingTimeout(element, messagingTimeout)
            AXObserverRemoveNotification(
                observer,
                element,
                kAXSelectedTextChangedNotification as CFString
            )
        }
        registeredRefcon?.release()
        registeredRefcon = nil
        observer = nil
        registeredElement = nil
        currentPid = nil
    }
}
