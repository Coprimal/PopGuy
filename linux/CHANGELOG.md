# Changelog

All notable changes to PopGuy for Linux are documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). Linux shares one version and one GitHub release with macOS
and Windows: each version has a section here with the same `## [X.Y.Z] - YYYY-MM-DD` heading as `macos/CHANGELOG.md`
and `windows/CHANGELOG.md`, and `scripts/publish-release.sh` puts it in the release body under `## Linux`.

## [Unreleased]

## [1.5.7] - 2026-12-21

### Fixed
- The tray icon did not appear when PopGuy started at login before GNOME Shell's AppIndicator service was ready; PopGuy now adds it as soon as the service starts, and again after the shell restarts.
- Hovering a toolbar button showed no tooltip: Linux drew it inside the toolbar's window, which cut it off. It now shows in its own window below the button.

## [1.5.6] - 2026-12-21

### Added
- PopGuy for Linux: the first release of the native Linux app, for x86_64 and arm64 on Ubuntu 22.04 or later (glibc 2.35 or later). It has the same actions, providers and custom actions as PopGuy for macOS and Windows. Local models on arm64 need glibc 2.38 or later (Ubuntu 24.04 and later).
- Full support on X11 sessions. On GNOME 50 Wayland (Ubuntu 26.04), PopGuy needs its GNOME Shell helper extension to show the toolbar after you select text and to paste results back; onboarding offers to install it, and without it the toolbar opens from Ctrl+C+C and the hotkeys. GNOME 46 Wayland (Ubuntu 24.04) is not supported: choose the "Ubuntu on Xorg" session at login.
- Two packages: an AppImage that updates itself from a signed feed, and a .deb that updates through the apt repository at https://apt.coprimal.dev/popguy/.
- API keys are stored in the Secret Service keyring (GNOME Keyring or another libsecret provider).
