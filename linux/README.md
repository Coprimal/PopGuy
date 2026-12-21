# PopGuy for Linux

The Linux port of PopGuy: an Uno Platform head (Skia desktop, X11 host, `net10.0-desktop`) written in C# only, which compiles the Windows app's WinUI sources, for x64 and arm64. Supported: X11 sessions, and GNOME 50 on Wayland (Ubuntu 26.04) through the PopGuy GNOME Shell helper. GNOME 46 on Wayland (Ubuntu 24.04) is not supported: use the "Ubuntu on Xorg" session at login. It needs glibc 2.35 or later; the local model (llama) on arm64 needs glibc 2.38. The Windows port is described in [windows/README.md](../windows/README.md), the macOS app in [CONTRIBUTING.md](../CONTRIBUTING.md).

The version is not set here: `linux/Directory.Build.props` reads `<Version>` from `windows/src/PopGuy.App/PopGuy.App.csproj`, so macOS, Windows and Linux share one version.

## Layout

```
linux/
  Directory.Build.props      shared properties; reads the version from the Windows app csproj
  Directory.Packages.props   central NuGet versions (imports the Windows ones)
  global.json                .NET SDK 10.0.402, Uno.Sdk 7.0.22
  PopGuy.Linux.slnx          solution
  src/PopGuy.Linux.App/      the Uno head: compiles the Windows App's sources; Twins/ holds the Linux versions of
                             Windows-only code (Composer, Debug probes, UpdateService); Shims/ the small compatibility layer
  src/PopGuy.Linux.Core/     Linux logic without UI: capture, composer, OCR, session, shell, update feed, windowing
  src/PopGuy.Platform.Linux/ platform services: X11 and AT-SPI capture, input, output, browser URL, speech, OCR, windowing
  gnome-extension/           the PopGuy GNOME Shell helper (popguy-helper@coprimal.dev), see below
  packaging/                 AppRun, .desktop, AppStream metainfo and the .deb files (control, apt source, keyring)
  tests/PopGuy.Linux.Tests/  xUnit tests of the Linux projects
  tools/                     FeedSigner, used by sign-feed.sh
  scripts/
    buildvm.sh               build, test, publish, smoke and package in the Linux build VMs
    copyin.sh                the copy-in file selection (deny filter for secrets), sourced by buildvm.sh
    buildvm.test.sh          fixture test of copyin.sh (no VM)
    sign-feed.sh             signs the AppImage update feed on the release Mac
    vm-deploy.sh             copy a build into a Linux test VM and launch it
    vmlock.sh                the shared Linux VM lock
```

Only the source sync (`copyin.sh`) goes through the deny filter. The smoke and spike copy-ins take user-chosen build output or spike sources under the SSD `OUT` folder as they are and do not go through it, so secrets must never be placed there.

## Sharing the Windows sources

The Uno head compiles the Windows app's XAML and code-behind. Shared XAML is never edited for Linux. A platform difference goes in one of two places: a twin under `src/PopGuy.Linux.App/Twins` (a Linux file that replaces a Windows-only one and keeps the names the shared code calls), or, in shared code-behind, an `#if HAS_UNO` branch (the Linux head defines `HAS_UNO`). With `HAS_UNO` off, the shared `windows/` files must stay byte-identical to the original; the gate checks it with `unifdef`.

## Prerequisites

- The external SSD `/Volumes/Thi2TB`. Build output, caches, VM disks and the VM registry live on it, never on the internal disk.
- VMPal with these Linux VMs, always named by role:
  - `build-arm64`: the arm64 build VM (Ubuntu 22.04, glibc 2.35).
  - `build-amd64`: the amd64 build VM (same image through Rosetta; slower, used at gates and releases).
  - `test`: the GUI test VM (Wayland, GNOME 50).
  - `test-x11`: the GUI test VM on Ubuntu with an Xorg session.
- The registry `/Volumes/Thi2TB/vmpal-build/linux-vms.conf` maps each role to a VM id (lines `build-arm64=<id>`, `build-amd64=<id>`, `test=<id>`, `test-x11=<id>`). The scripts read it; set `POPGUY_LINUX_VMS_CONF` to use another file.
- Never use OrbStack: builds that cannot run on the Mac go only into the VMPal build VMs.

## One Linux VM at a time, and the lock

Only one Linux VM runs at a time, across all projects. Every `buildvm.sh` and `vm-deploy.sh` run takes the lock `~/.vmpal-locks/linux.lock` through `vmlock.sh`:

```sh
POPGUY_SESSION=<session> linux/scripts/vmlock.sh acquire "<purpose>"
POPGUY_SESSION=<session> linux/scripts/vmlock.sh status
POPGUY_SESSION=<session> linux/scripts/vmlock.sh release   # stops the VMs this session started
```

- `POPGUY_SESSION` is required (exit 2 without it).
- Exit 75: the lock is held by someone else. Wait and retry; never take it over.
- Exit 76: a Linux VM is running with no lock. Ask who owns it.
- Never run two `buildvm.sh` invocations in parallel under the same `POPGUY_SESSION`: `switch` would stop the other run's VM.
- `buildvm.sh` releases the lock on exit only when it created it. `vm-deploy.sh` never releases it, so the VM stays up for the test: run `vmlock.sh release` when you are done.

## buildvm.sh

```sh
POPGUY_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> <mode> [--ref <sha|tag>]
```

| Mode | What it does |
| --- | --- |
| `setup` | Installs the apt packages and the .NET SDK in the VM (idempotent). No sync. |
| `sync` | Copies this checkout into `/build/PopGuy/src`. |
| `baseline` | Sync, run the Windows tests with no exclusions, save the failing test names to `logs/baseline-<arch>.txt`. Exits 0 when the tests ran. |
| `gate` | Sync, build `PopGuy.Linux.slnx` with `-warnaserror`, run the Windows tests (minus the known Linux failures) and every `linux/tests/*/*.csproj`. |
| `publish [--debug]` | Sync, self-contained publish of the app, copied back to `publish/<rid>`. `--debug` builds the Debug configuration, which turns the probes on (see Probes and debug flags). |
| `smoke [<dir\|.AppImage>]` | Runs the app with `--smoke` under xvfb. With no argument it uses the VM's own publish folder; otherwise a publish folder or an AppImage on this Mac. |
| `clean` | Empties the VM's build output, keeps caches and SDK, prints the size before and after. No sync. |
| `spike <dir>` | Builds a spike folder in the VM and copies its output back. |
| `package [--debug] [--version x.y.z]` | Sync, publish and build the AppImage (`PopGuy-linux-<x86_64\|aarch64>.AppImage`) and the .deb (`PopGuy-linux-<amd64\|arm64>.deb`) for that VM's architecture, with `SHA256SUMS-linux.txt`, copied to `release/`. `--debug` or `--version` marks a test build. |

`--ref <sha|tag>` (any mode that syncs) copies the files of that commit (`git archive`) instead of the working tree.

`POPGUY_GATE_TIMEOUT` (seconds, default 1800) caps a VM command; a timeout exits 124.

## Outputs

Everything comes back to `/Volumes/Thi2TB/vmpal-build/PopGuy/`:

- `publish/<rid>/`: published apps (`linux-arm64`, `linux-x64`).
- `release/`: release packages (AppImage, .deb, `SHA256SUMS-linux.txt`).
- `spikes/`: spike sources and their `out/` folders.
- `logs/`: gate, baseline and smoke logs.
- `tools/`: helper tools.

## Build cache (.NET and NuGet in the build VMs, on the SSD)

Nothing is built on the Mac for Linux. In each build VM the .NET SDK, the NuGet cache and the build artifacts live under `/build/PopGuy/`, and the VM disks themselves are on the SSD, so none of it touches the internal disk. Builds and tests run as the non-root `builder` account (`vmpal exec` runs as root, which only does apt and directory setup), so permission tests behave as they do for a user.

Sources are copied in from the Mac (tracked and unignored files, no `node_modules`, no dotenv files), never cloned in the VM. Secrets never enter a VM.

To free space:

```sh
POPGUY_SESSION=<session> linux/scripts/buildvm.sh arm64 clean
POPGUY_SESSION=<session> linux/scripts/buildvm.sh amd64 clean
```

`clean` removes `artifacts/` and `publish/` and keeps the SDK and NuGet cache. After a milestone or release, run it and compare the before and after sizes it prints.

## vm-deploy.sh and the GUI test flow

```sh
POPGUY_SESSION=<session> linux/scripts/vm-deploy.sh --vm <test|test-x11> <dir|.AppImage|.deb> [--launch] [--env NAME=VALUE]... [-- <app args>]
```

- `--vm` picks the registry role: `test` (Wayland, GNOME 50) or `test-x11` (Xorg).
- A folder or AppImage is zipped on the Mac, copied into the VM's `~/Downloads/PopGuy-<name>/` and unzipped; older `PopGuy-*` zips and folders there are deleted first. A `.deb` is only copied (install it by hand with `sudo apt install ./<file>.deb`).
- `--launch` stops a previous run, waits until no PopGuy process is left, runs the app as the transient user unit `popguy-test`, and prints its journal tail.
- Each `--env NAME=VALUE` is passed to the app; values are printed, so never pass a secret. Words after `--` go to the app.
- It never touches `~/Downloads/PopGuyQA` (the test fixtures folder) and never builds in the test VM.

Flow:

1. `buildvm.sh arm64 publish --debug`: it prints the publish folder.
2. `vm-deploy.sh --vm <role> <that folder> --launch [-- <app args>]`.
3. Read the probe files in the VM: Debug builds write `~/.config/PopGuy/Probes/<area>-<date>.jsonl` (or `<XDG_CONFIG_HOME>/PopGuy/Probes/`). Fields are lengths, ids, booleans and timings, never selected text. Delete the files afterwards. See Probes and debug flags.
4. Take a screenshot (`vmpal_screenshot`) only when a probe cannot express the check.
5. `vmlock.sh release` stops the VMs and frees the lock.

The test VMs stay stock: GUI smoke tests of builds made in the build VMs, nothing else.

## Packaging

`buildvm.sh <arch> package` builds both packages in the build VM of that architecture, so they link against glibc 2.35:

- The AppImage runs through `packaging/AppRun`, which also serves `--popguy-edit` (the `$VISUAL` command of the terminal composer). It bundles tesseract for OCR and checks for updates itself.
- The .deb depends on the system libraries it needs (libsecret, AT-SPI, GStreamer, espeak-ng, tesseract and others) and installs the GNOME helper as a system extension. It also installs `/etc/apt/sources.list.d/popguy.sources` and the keyring `/etc/apt/keyrings/popguy-archive-keyring.pgp` (from `packaging/deb`), so apt keeps it updated.
- The version is the shared one. `--debug` and `--version` produce test packages that are never published.

Secrets are stored in the Secret Service keyring (GNOME Keyring or another libsecret provider).

## Release leg

Linux ships in the same `vX.Y.Z` release as macOS and Windows. The packages from `buildvm.sh package` (both architectures) go to the GitHub release as `PopGuy-linux-<x86_64|aarch64>.AppImage` and `PopGuy-linux-<amd64|arm64>.deb`, and the .debs also go to the apt repository at https://apt.coprimal.dev/popguy/.

- **Feed:** AppImages update from `linux/update-feed.json`, signed with an Ed25519 key. `linux/scripts/sign-feed.sh` writes `update-feed.json.sig` on the release Mac, reading the private key from the login Keychain into the one signing process only. `sign-feed.sh --preflight` checks the setup before a release without the key. The app verifies the signature against the public key built into it; a missing or bad signature means no update.
- **apt:** the repository is signed with the shared Coprimal apt key, and `apt update && apt install popguy` upgrades the .deb. The .deb and AppImage never update each other.
- The release steps are in the maintainer release notes, not here.

## GNOME helper

Wayland hides mouse button edges, the focused window, the selected text and the copy and paste keys from other apps. The extension `gnome-extension/popguy-helper@coprimal.dev` (GNOME Shell 50) gives PopGuy these over a private socket that only the running app can use.

- With the .deb it is installed system-wide and enabled for every user.
- With the AppImage, GNOME must allow user extensions; the app installs the helper into the user's extensions and asks you to log out and in once.
- Without the helper on Wayland, the global shortcuts still work (through the GlobalShortcuts portal), but PopGuy cannot see the selection or the pointer, so the toolbar does not appear on a selection. X11 sessions need no helper. GNOME 46 on Wayland is not supported.

## Probes and debug flags

Debug builds (`buildvm.sh <arch> publish --debug`) carry QA harnesses on the command line. They write JSON lines to `~/.config/PopGuy/Probes/<area>-<date>.jsonl` (or under `XDG_CONFIG_HOME`); selected text, keys and URLs are never written. Release builds do not contain them. The flags:

- `--dump-ui-text`: walks the wizard, every Settings page and the toolbar, writes their static UI strings to the `uitext` log and exits. Used to check wording.
- `--selftest-toolbar`: shows a canned toolbar result.
- `--open-settings`: opens Settings at start, skipping the first-launch wizard.
- `--seed-settings`, `--seed-action`, `--import-key`: set up QA settings, actions and keys.
- `--hotkey-probe`, `--probe-apps`, `--probe-paste`, `--probe-ocr-rect`: platform probes.
- `--helper-selftest` (with `--allow-user-extensions` for user-installed helpers) and `--fake-shell-version`: test the GNOME helper path.
- `--spike`: runs a spike harness.

`--smoke` exists in every build: the app starts, checks that it can run, and exits. `buildvm.sh smoke` runs it under xvfb on a publish folder or an AppImage.
