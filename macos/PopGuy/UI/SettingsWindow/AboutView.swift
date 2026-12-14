// AboutView.swift
// PopGuy — UI/SettingsWindow
//
// Isolation: @MainActor — implicitly via SWIFT_DEFAULT_ACTOR_ISOLATION=MainActor.

import AppKit
import SwiftUI
import UniformTypeIdentifiers

struct AboutView: View {

    @ObservedObject var updater: UpdaterController
    // Read only when a Diagnostics button is clicked, so plain references.
    let settings: SettingsStore
    let accessibilityPermission: AccessibilityPermission
    let screenRecordingPermission: ScreenRecordingPermission

    /// True while "Export Logs…" builds and writes the file.
    @State private var exportingLogs = false
    @State private var showExportError = false

    // MARK: - Bundle metadata

    private var version: String {
        Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "1.0"
    }
    private var build: String? {
        Bundle.main.infoDictionary?["CFBundleVersion"] as? String
    }
    private var releaseDate: String? {
        Bundle.main.infoDictionary?["PGReleaseDate"] as? String
    }

    // MARK: - Static URLs

    private static let websiteURL     = URL(string: "https://popguy.coprimal.dev")!
    private static let authorURL      = URL(string: "https://coprimal.dev")!
    private static let emailURL       = URL(string: "mailto:contact@coprimal.dev")!
    private static let discussionsURL = URL(string: "https://github.com/Coprimal/PopGuy/discussions")!
    private static let githubURL      = URL(string: "https://github.com/Coprimal/PopGuy")!

    // MARK: - Body

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: SettingsMetrics.cardSpacing) {
                headerCard
                updatesCard
                linksCard
                diagnosticsCard
            }
            .padding(SettingsMetrics.pagePadding)
        }
    }

    // MARK: - Header card (logo + version)

    private var headerCard: some View {
        SettingsCard(title: "PopGuy") {
            HStack(spacing: 16) {
                Image(nsImage: NSApp.applicationIconImage)
                    .resizable()
                    .scaledToFit()
                    .frame(width: 64, height: 64)

                VStack(alignment: .leading, spacing: 4) {
                    Text("PopGuy")
                        .font(.title2.weight(.semibold))
                    Text(versionLine)
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    Link("github.com/Coprimal/PopGuy", destination: Self.githubURL)
                        .font(.callout)
                }
            }
        }
    }

    static func makeVersionLine(version: String, build: String?, releaseDate: String?) -> String {
        var parts = ["v\(version)"]
        if let b = build, !b.isEmpty { parts.append("(\(b))") }
        if let d = releaseDate, !d.isEmpty { parts.append("· \(d)") }
        return parts.joined(separator: " ")
    }

    private var versionLine: String {
        Self.makeVersionLine(version: version, build: build, releaseDate: releaseDate)
    }

    // MARK: - Updates card

    private var updatesCard: some View {
        SettingsCard(title: "Updates") {
            VStack(alignment: .leading, spacing: SettingsMetrics.contentSpacing) {
                LabeledContent {
                    Toggle("Automatically check for updates", isOn: $updater.automaticallyChecksForUpdates)
                        .toggleStyle(CompactSwitch())
                        .labelsHidden()
                        // Out of a Form the content sits right after the label; keep the switch in a trailing column.
                        .frame(maxWidth: .infinity, alignment: .trailing)
                } label: {
                    Text("Automatically check for updates")
                }

                HStack(spacing: 8) {
                    Button("Check for Updates\u{2026}") {
                        updater.checkForUpdates()
                    }
                    .buttonStyle(RowTextButtonStyle())
                    .disabled(!updater.canCheckForUpdates)

                    if updater.updateAvailable {
                        Label(
                            updater.pendingVersion.map { "Update available — v\($0)" } ?? "Update available",
                            systemImage: "arrow.down.circle.fill"
                        )
                        .font(.callout)
                        .foregroundStyle(.tint)
                    } else {
                        Text("You're on the latest version.")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }

                    Spacer(minLength: 0)
                }
            }
        }
    }

    // MARK: - Links card

    private var linksCard: some View {
        SettingsCard(title: "Info") {
            VStack(alignment: .leading, spacing: SettingsMetrics.contentSpacing) {
                row(label: "Author") {
                    Link("Coprimal", destination: Self.authorURL)
                }
                row(label: "Website") {
                    Link("popguy.coprimal.dev", destination: Self.websiteURL)
                }
                row(label: "Contact") {
                    Link("contact@coprimal.dev", destination: Self.emailURL)
                }
                row(label: "Discussions") {
                    Link("GitHub Discussions", destination: Self.discussionsURL)
                }
            }
        }
    }

    // MARK: - Diagnostics card

    private var diagnosticsCard: some View {
        SettingsCard(title: "Diagnostics") {
            VStack(alignment: .leading, spacing: SettingsMetrics.contentSpacing) {
                Text("Logs hold errors and app events, never your text or API keys.")
                    .font(.callout)
                    .foregroundStyle(.secondary)

                HStack(spacing: 8) {
                    Button("Export Logs\u{2026}") {
                        exportLogs()
                    }
                    .buttonStyle(RowTextButtonStyle())
                    .disabled(exportingLogs)
                    .hoverTooltip("Save the log and app details to a text file")

                    Button("Open Log Folder") {
                        openLogFolder()
                    }
                    .buttonStyle(RowTextButtonStyle())
                    .hoverTooltip("Show the log file in Finder")

                    Button("Report an Issue") {
                        reportIssue()
                    }
                    .buttonStyle(RowTextButtonStyle())
                    .hoverTooltip("Open a new GitHub issue with your app details filled in")

                    Spacer(minLength: 0)
                }
            }
        }
        .alert("Export Failed", isPresented: $showExportError) {
            Button("OK", role: .cancel) {}
        } message: {
            Text("Could not save the diagnostics file.")
        }
    }

    /// The export header from current app state; the Keychain read runs off the main actor.
    private func systemInfo() async -> SystemInfo {
        let keyed = await DiagnosticsSnapshot.keyedProviders()
        return DiagnosticsSnapshot.make(
            settings: settings,
            accessibility: accessibilityPermission,
            screenRecording: screenRecordingPermission,
            keyedProviders: keyed
        )
    }

    private func exportLogs() {
        let generated = Date()
        let panel = NSSavePanel()
        panel.title = "Export Logs"
        panel.nameFieldStringValue = "PopGuy-diagnostics-\(Self.fileStamp(generated)).txt"
        panel.allowedContentTypes = [UTType.plainText]
        panel.canCreateDirectories = true

        guard panel.runModal() == .OK, let url = panel.url else { return }
        exportingLogs = true
        Task {
            let info = await systemInfo()
            // Reading the logs and writing the file happen off the main thread.
            let saved = await Task.detached(priority: .userInitiated) {
                let logs = DiagnosticsLog.shared.contents()
                let report = DiagnosticsFormat.report(
                    info: info, current: logs.current, old: logs.old, generated: generated)
                do {
                    try Data(report.utf8).write(to: url, options: .atomic)
                    return true
                } catch {
                    return false
                }
            }.value
            exportingLogs = false
            if !saved { showExportError = true }
        }
    }

    /// Foundation file manager + AppKit workspace: reveals popguy.log, or opens
    /// the log folder when no log was written yet.
    private func openLogFolder() {
        let log = DiagnosticsLog.shared
        let fileManager = FileManager.default
        if fileManager.fileExists(atPath: log.currentLogURL.path) {
            NSWorkspace.shared.activateFileViewerSelecting([log.currentLogURL])
            return
        }
        if (try? fileManager.createDirectory(at: log.folderURL, withIntermediateDirectories: true)) != nil {
            NSWorkspace.shared.open(log.folderURL)
        } else {
            let logs = fileManager.urls(for: .libraryDirectory, in: .userDomainMask).first?
                .appendingPathComponent("Logs", isDirectory: true)
            if let logs { NSWorkspace.shared.open(logs) }
        }
    }

    private func reportIssue() {
        Task {
            let info = await systemInfo()
            NSWorkspace.shared.open(DiagnosticsFormat.issueURL(info: info, generated: Date()))
        }
    }

    /// `yyyyMMdd-HHmm` in local time, for the export file name.
    private static func fileStamp(_ date: Date) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyyMMdd-HHmm"
        return formatter.string(from: date)
    }

    @ViewBuilder
    private func row<Content: View>(label: String, @ViewBuilder content: () -> Content) -> some View {
        HStack(spacing: 8) {
            Text(label)
                .foregroundStyle(.secondary)
                .frame(width: 90, alignment: .leading)
            content()
            Spacer(minLength: 0)
        }
        .font(.callout)
    }
}

// MARK: - Preview

#Preview {
    AboutView(
        updater: UpdaterController(),
        settings: SettingsStore(
            defaults: UserDefaults(suiteName: "preview.PopGuy.AboutView") ?? .standard
        ),
        accessibilityPermission: AccessibilityPermission(),
        screenRecordingPermission: ScreenRecordingPermission()
    )
    .frame(width: 580, height: 400)
}
