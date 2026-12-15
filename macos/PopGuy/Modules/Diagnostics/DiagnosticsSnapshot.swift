// DiagnosticsSnapshot.swift
// PopGuy
//
// Collects the SystemInfo header of a diagnostics export from the running app:
// app and OS versions, permission state, built-in action providers, and which
// providers have a saved key. Reads names, versions and counts only: never key
// values, the Custom provider base URL, custom action titles or any user text.

import Foundation

@MainActor
enum DiagnosticsSnapshot {

    /// Builds the header from current app state. Cheap and synchronous; the
    /// saved-key set comes from `keyedProviders()`, which reads the Keychain.
    static func make(
        settings: SettingsStore,
        accessibility: AccessibilityPermission,
        screenRecording: ScreenRecordingPermission,
        keyedProviders: Set<ProviderKind>
    ) -> SystemInfo {
        let info = Bundle.main.infoDictionary
        let os = ProcessInfo.processInfo.operatingSystemVersion
        return SystemInfo(
            appVersion: info?["CFBundleShortVersionString"] as? String ?? "unknown",
            build: info?["CFBundleVersion"] as? String ?? "unknown",
            platformLine: "macOS \(os.majorVersion).\(os.minorVersion).\(os.patchVersion)",
            arch: processArch,
            locale: Locale.current.identifier,
            // Published state only: never asks the OS for a permission prompt.
            permissionsLine: "Accessibility: \(state(accessibility.isTrusted))"
                + " · Screen Recording: \(state(screenRecording.isGranted))",
            actions: [
                line("Improve", settings.improveConfig, settings.improveEnabled),
                line("Shorten", settings.shortenConfig, settings.shortenEnabled),
                line("Proofread", settings.proofreadConfig, settings.proofreadEnabled),
                line("Translate", settings.translateConfig, settings.translateEnabled),
                line("Prompt", settings.promptConfig, settings.promptEnabled),
            ],
            followUpProvider: settings.followUpProviderKind?.displayName,
            keyedProviders: keyedProviders.map(\.displayName).sorted(),
            customActionCount: settings.customActions.count
        )
    }

    /// The providers that have a saved key (presence only). Reads the Keychain
    /// on a detached task, off the main actor, like provider adoption does.
    static func keyedProviders() async -> Set<ProviderKind> {
        await Task.detached(priority: .userInitiated) {
            // Only keyedKinds is read: the base URL and local models do not affect it.
            ProviderAdoption.readiness(
                keychain: KeychainManager(), customBaseURL: "", installedLocalModelIDs: []
            ).keyedKinds
        }.value
    }

    private static func line(_ name: String, _ config: ActionConfig, _ enabled: Bool) -> SystemInfo.ActionLine {
        SystemInfo.ActionLine(
            name: name, provider: config.providerKind.displayName, model: config.model, enabled: enabled)
    }

    private static func state(_ granted: Bool) -> String {
        granted ? "granted" : "not granted"
    }

    /// The architecture this process runs as (a universal build reports the
    /// slice that was launched).
    static var processArch: String {
        #if arch(arm64)
        "arm64"
        #elseif arch(x86_64)
        "x86_64"
        #else
        "unknown"
        #endif
    }
}
