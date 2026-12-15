// UpdaterController.swift
// PopGuy
//
// Observable controller that owns the Sparkle updater lifecycle and surfaces
// lightweight published state for the UI to react to.
//
// GentleUpdaterDriverDelegate implements the SPUStandardUserDriverDelegate
// gentle-reminder contract: while the menu bar item exists, scheduled
// (background) updates badge its icon instead of showing Sparkle's alert;
// user-initiated updates are handled entirely by Sparkle's standard UI.
// DiagnosticsUpdaterDelegate only logs aborted update cycles to the
// diagnostics file log.
//
// Strict concurrency:
//   UpdaterController is @MainActor. SPUStandardUpdaterController is also
//   @MainActor (NS_SWIFT_UI_ACTOR). GentleUpdaterDriverDelegate is
//   nonisolated so its Obj-C callbacks are accepted without actor mismatch;
//   any mutation of UpdaterController state hops back to the main actor via
//   Task { @MainActor in … }; the one synchronous read uses
//   MainActor.assumeIsolated (Sparkle calls the delegate on the main thread).
//   SUAppcastItem is NS_SWIFT_SENDABLE so it can cross actor boundaries
//   without suppression.

import Combine
import Sparkle

// MARK: - UpdaterController

@MainActor
final class UpdaterController: ObservableObject {

    // MARK: - Published state

    @Published private(set) var updateAvailable: Bool = false
    /// Only ever set via `markUpdateAvailable` (which sanitizes) or cleared via `clearUpdate`;
    /// the `private(set)` enforces that the sanitization invariant holds — never assign a raw appcast string here.
    @Published private(set) var pendingVersion: String? = nil
    @Published private(set) var canCheckForUpdates: Bool = false

    /// Set once the menu bar item exists to show the update badge. While false, a scheduled
    /// check's update shows Sparkle's own alert instead.
    var menuBarShowsUpdateBadge = false

    /// Mirrors Sparkle's NSUserDefaults-backed automatic-check preference as a
    /// published value so a SwiftUI Toggle can bind to it directly. `didSet` writes
    /// the change back to Sparkle (which persists it); initialized from Sparkle's
    /// current value in `init` (didSet does not fire for the initial in-init assignment).
    @Published var automaticallyChecksForUpdates: Bool = false {
        didSet {
            updaterController.updater.automaticallyChecksForUpdates = automaticallyChecksForUpdates
        }
    }

    // MARK: - Private

    private let updaterController: SPUStandardUpdaterController
    private let driverDelegate = GentleUpdaterDriverDelegate()
    /// Held strongly here: Sparkle keeps its updater delegate weak.
    private let updaterDelegate = DiagnosticsUpdaterDelegate()

    // MARK: - Init

    init() {
        updaterController = SPUStandardUpdaterController(
            startingUpdater: false,
            updaterDelegate: updaterDelegate,
            userDriverDelegate: driverDelegate
        )

        driverDelegate.controller = self

        updaterController.updater
            .publisher(for: \.canCheckForUpdates)
            .receive(on: DispatchQueue.main)
            .assign(to: &$canCheckForUpdates)

        // Sync the stored mirror from Sparkle's persisted value. didSet does not
        // fire for assignments during init, so this is a plain assignment that
        // does NOT write back to Sparkle — it only initializes the published state.
        automaticallyChecksForUpdates = updaterController.updater.automaticallyChecksForUpdates
    }

    // MARK: - Lifecycle

    func start() {
        updaterController.startUpdater()
        // Do NOT set automaticallyChecksForUpdates here — that would clobber the
        // user's saved preference every launch. The SUEnableAutomaticChecks key
        // in Info.plist defaults it to true for first-run; Sparkle persists changes.
    }

    // MARK: - User actions

    /// Triggers a user-initiated check; Sparkle shows its own standard UI.
    func checkForUpdates() {
        updaterController.checkForUpdates(nil)
    }

    // MARK: - Internal callbacks (called from GentleUpdaterDriverDelegate)

    func markUpdateAvailable(_ item: SUAppcastItem) {
        updateAvailable = true
        // displayVersionString is appcast-controlled (untrusted input) — sanitize before publishing.
        pendingVersion = Self.sanitizedVersion(item.displayVersionString)
    }

    /// Sanitizes an appcast-supplied version string before surfacing it in UI.
    /// Allows only explicit ASCII letters (A-Z a-z), ASCII digits (0-9), and the
    /// punctuation common in version strings (`.`, `-`, `+`, space). Using an
    /// explicit character set (not CharacterSet.alphanumerics) blocks homograph
    /// and bidi characters. Trims whitespace and caps length at 32 characters.
    nonisolated static func sanitizedVersion(_ raw: String?) -> String? {
        guard let raw else { return nil }
        let allowed = CharacterSet(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-+ ")
        let filtered = raw.unicodeScalars
            .filter { allowed.contains($0) }
            .map { Character($0) }
        let trimmed = String(filtered).trimmingCharacters(in: .whitespaces)
        guard !trimmed.isEmpty else { return nil }
        return String(trimmed.prefix(32))
    }

    func clearUpdate() {
        updateAvailable = false
        pendingVersion = nil
    }
}

// MARK: - DiagnosticsUpdaterDelegate

/// Sparkle updater delegate that only writes failed update cycles to the
/// diagnostics log (error domain + code, never the message or the feed URL).
/// Sparkle's updater delegate protocol is main-actor isolated, hence @MainActor.
@MainActor
final class DiagnosticsUpdaterDelegate: NSObject, SPUUpdaterDelegate {

    /// Sparkle reports "no update found" and a user cancel of the install
    /// authorization through this callback too; neither is a failure.
    func updater(_ updater: SPUUpdater, didAbortWithError error: Error) {
        let nsError = error as NSError
        if nsError.domain == SUSparkleErrorDomain,
           nsError.code == Int(SUError.noUpdateError.rawValue)
            || nsError.code == Int(SUError.installationCanceledError.rawValue) {
            return
        }
        DiagnosticsLog.shared.log("update", "check failed, \(DiagnosticsFormat.errorSummary(error))")
    }
}

// MARK: - GentleUpdaterDriverDelegate

/// Nonisolated so that Sparkle's Obj-C callbacks satisfy the protocol without
/// a MainActor requirement. State mutations are dispatched to the main actor.
nonisolated final class GentleUpdaterDriverDelegate: NSObject, SPUStandardUserDriverDelegate {

    weak var controller: UpdaterController?

    // MARK: - Gentle reminder support

    var supportsGentleScheduledUpdateReminders: Bool { true }

    /// Sparkle shows its own alert only when no menu bar item can show the
    /// badge. No side effects.
    func standardUserDriverShouldHandleShowingScheduledUpdate(
        _ update: SUAppcastItem,
        andInImmediateFocus immediateFocus: Bool
    ) -> Bool {
        let controller = controller
        return MainActor.assumeIsolated { controller?.menuBarShowsUpdateBadge != true }
    }

    /// When Sparkle defers to us (`handleShowingUpdate == false`), light up
    /// custom UI. When Sparkle handles it directly, do nothing.
    func standardUserDriverWillHandleShowingUpdate(
        _ handleShowingUpdate: Bool,
        forUpdate update: SUAppcastItem,
        state: SPUUserUpdateState
    ) {
        guard !handleShowingUpdate else { return }
        Task { @MainActor [controller] in
            controller?.markUpdateAvailable(update)
        }
    }

    /// Sparkle's update session is ending — clear any custom UI badge.
    func standardUserDriverWillFinishUpdateSession() {
        Task { @MainActor [controller] in
            controller?.clearUpdate()
        }
    }
}
