# PopGuy for Windows

The Windows port of PopGuy: C# on .NET 10 with WinUI 3 (Windows App SDK), for Windows 11 (22000+) on x64 and ARM64. The macOS app lives in [`../macos`](../macos); both read and write the same custom-action JSON.

## Layout

| Path | What |
|---|---|
| `PopGuy.slnx` | The solution. |
| `global.json` | Pins the .NET 10 SDK (`10.0.100`, `latestFeature`). |
| `Directory.Build.props` | Shared settings: nullable on, warnings are errors. |
| `Directory.Packages.props` | Central package versions. |
| `src/PopGuy.Core` | `net10.0`, no Windows APIs: settings, actions and the action engine, providers, scripts, plugins and the action library, Speak and dictionaries, history, the update release selector. Builds and tests on macOS. |
| `src/PopGuy.Platform` | `net10.0-windows10.0.26100.0`, AnyCPU: Win32 / UI Automation / clipboard / input through CsWin32. CsWin32-generated types are `internal`; App uses Platform's public wrappers. |
| `src/PopGuy.LocalLLM` | `net10.0`: local models through LLamaSharp (llama.cpp CPU backend): the GGUF catalog, the downloader and the provider. |
| `src/PopGuy.App` | The WinUI 3 app (assembly `PopGuy`, root namespace `PopGuy`, so App code uses `namespace PopGuy.<Folder>`). |
| `tests/PopGuy.Tests` | xUnit v3 tests for Core and LocalLLM. |
| `tests/PopGuy.Platform.Tests` | xUnit v3 tests for Platform (Windows only: run on CI, or in the Windows VM with `scripts/vm-build.sh -Test`). |
| `CHANGELOG.md` | The Windows release notes (Keep a Changelog), one section per shared version; `../scripts/publish-release.sh` puts it in the release body. |
| `scripts/vm-build.sh` | Builds (and with `-Test` tests) the App in the Windows VM from this checkout; see Local build in the Windows VM. |
| `scripts/vm-build.ps1` | The in-VM half of `vm-build.sh`: mirrors the sources onto `C:\Build\PopGuy\src`, publishes, checks the app folder, runs the tests. |
| `scripts/vm-install.ps1` | Installs a CI build (`-Folder`) or a release installer (`-Setup`) in the QA VM. |
| `scripts/fetch-release.sh` | Waits for a tag's `windows-release.yml` run and downloads and checks its packages (`../scripts/ship.sh` runs it; see Releasing). |
| `scripts/install-notes.md` | How to install, and why SmartScreen warns, appended to every release's notes. |
| `scripts/serve-update.sh` | Serves a local update feed to the QA VM (update tests only). |
| `tools/make-icon.py` | Regenerates `src/PopGuy.App/Assets/PopGuy.ico`. |

Project graph: `App → Platform → Core`, `App → LocalLLM`, `Tests → Core, LocalLLM`, `Platform.Tests → Platform`.

## Linux port

The Linux port ([../linux](../linux/README.md)) reuses the Core and LocalLLM projects and compiles this App's XAML and code-behind in an Uno head. Windows-only code has a Linux twin under `../linux/src/PopGuy.Linux.App/Twins`. In shared code-behind, a Linux difference sits behind `#if HAS_UNO`, and shared XAML is never edited for Linux. With `HAS_UNO` off these files must stay byte-identical to what Windows builds, so keep Windows changes in Core, Platform and App as usual and check that the Linux gate still passes.

## Prerequisites and local checks (macOS)

The Windows app builds only on Windows: on GitHub Actions (see CI) or in the Windows VM (see Local build in the Windows VM). On a Mac you can run the Core and LocalLLM tests and type-check Platform with the .NET 10 SDK installed in `~/.dotnet`:

```sh
~/.dotnet/dotnet test windows/tests/PopGuy.Tests/PopGuy.Tests.csproj
cd windows && ~/.dotnet/dotnet build src/PopGuy.Platform/PopGuy.Platform.csproj -p:EnableWindowsTargeting=true
```

The App project (WinUI XAML compiler) does not build on macOS.

## Cross-platform action fixtures

`tests/PopGuy.Tests/Fixtures/` holds one export from each app; each side's tests read the other side's file through its import path:

- `macos-exported-actions.json`: written by the Swift suite `CrossPlatformActionsFixtureTests` (`macos/PopGuyTests/Unit/CrossPlatformActionsFixtureTests.swift`), read by `CustomActionJsonTests`.
- Linux shares this action JSON and uses the macOS fixture shape (the Linux app reads the Core import path), so it needs no fixture of its own.
- `windows-exported-actions.json`: written by `CustomActionJsonTests.WriteWindowsExportedActionsFixture`, read by the Swift suite.

The writers run only with `POPGUY_WRITE_FIXTURES=1`. Regenerate both on the Mac after changing the action format, then run both suites without the variable:

```sh
POPGUY_WRITE_FIXTURES=1 ~/.dotnet/dotnet test windows/tests/PopGuy.Tests/PopGuy.Tests.csproj
TEST_RUNNER_POPGUY_WRITE_FIXTURES=1 xcodebuild -project macos/PopGuy.xcodeproj -scheme PopGuy \
  -destination 'platform=macOS' -skipMacroValidation test \
  -only-testing:PopGuyTests/CrossPlatformActionsFixtureTests
```

Regenerate on macOS, not Windows, so the files keep LF line endings.

## CI

`.github/workflows/windows.yml` runs on pull requests that touch `windows/` or the workflow, and by hand (`workflow_dispatch`), not on pushes: day-to-day builds and tests run in the Windows VM (`windows/scripts/vm-build.sh`), and CI is the check on real x64 hardware before a milestone or a release:

- `test` (windows-latest, x64) and `test-arm64` (windows-11-arm): `dotnet test` of `tests/PopGuy.Tests`, both without the native llama.cpp tests (`native-smoke` runs those).
- `test-platform` (windows-latest): `dotnet test` of `tests/PopGuy.Platform.Tests` (Platform's Windows-only tests).
- `native-smoke` (windows-latest and windows-11-arm): loads a small GGUF model through LLamaSharp and streams an answer (the model is cached by its SHA-256).
- `package` (matrix `x64`, `arm64`): `dotnet publish` of the App (Debug, self-contained, version `0.0.<run number>`), then checks the PE machine type (the llama.cpp natives too), the PRI resources and the embedded manifest's WinRT activatable classes. Uploads the artifact `PopGuy-win-<arch>`.

`.github/workflows/windows-release.yml` runs on `v*` tags (the shared macOS + Windows release that `../scripts/ship.sh` pushes) and on every `windows-v*` tag (QA builds use `windows-v*-dev` ones): a Release publish per architecture, packed by Velopack (`vpk pack`, with the VC++ runtime as a framework the installer adds) into `PopGuy-win-<arch>-Setup.exe`, `PopGuy-win-<arch>-Portable.zip`, `PopGuy-<version>-win-<arch>-full.nupkg` and the feed `releases.win-<arch>.json`. A tag with `-dev` builds with `UPDATE_URL_OVERRIDE`, so that build reads its update feed from `POPGUY_UPDATE_URL` (QA only; never publish a `-dev` release).

Download a build:

```sh
gh run list --branch windows --limit 5
gh run download <run id> -n PopGuy-win-arm64 -D ~/Downloads/PopGuy-win/<run id>
```

## Local build in the Windows VM

Instead of waiting for CI, the maintainer builds and tests the App in the Windows VM (Windows 11, ARM64) with `scripts/vm-build.sh`, run on the Mac. This README names the VM only by its role: its VMPal name is in the maintainer's global CLAUDE.md ("The VMs") and is the script's default; `POPGUY_WIN_VM=<name>` overrides it. The VM needs the .NET SDK 10.0.402 (the version `windows.yml` pins) installed machine-wide.

```sh
windows/scripts/vm-build.sh                                 # Debug app, arm64
windows/scripts/vm-build.sh -Arch x64                       # x64 cross-build (runs emulated)
windows/scripts/vm-build.sh -Arch both -Test                # both apps, then the tests
windows/scripts/vm-build.sh -NoApp -Test                    # tests only
windows/scripts/vm-build.sh -Configuration Release
POPGUY_LOCK_SESSION=<session> windows/scripts/vm-build.sh -Launch   # build, then start the app in the VM
```

The script takes the lock, checks that the VM is ready (starting it when it is stopped or suspended), mirrors `windows/` plus the `macos/` files the Windows projects link (emoji data, example plugins) to `~/Downloads/PopGuyBuild-src` (the VM's `Z:\Downloads\PopGuyBuild-src`), keeping timestamps so MSBuild stays incremental, then runs `scripts/vm-build.ps1` in the VM. `-Test` runs `PopGuy.Tests` (without the NativeLLM category) and `PopGuy.Platform.Tests`. `-Launch` stops any running PopGuy in the VM and starts the new build (arm64 for `-Arch both`).

Folders in the VM (everything on `C:`, never on `Z:`):

| Path | What |
|---|---|
| `C:\Build\PopGuy\src` | The sources, mirrored from `Z:\Downloads\PopGuyBuild-src` with `robocopy /MIR` (never a clone); `bin` and `obj` live here. |
| `C:\Build\PopGuy\nuget` | The NuGet package cache (`NUGET_PACKAGES`). |
| `C:\Build\PopGuy\app\<arch>` | The published app: unpackaged and self-contained, `popguy-edit.exe` in `bin\`, checked like CI's `package` job. |
| `C:\Build\PopGuy\.lock` | Held while a PopGuy build runs, so a second one is refused; a run also refuses to start while another project's build runs in the VM. |

**Lock contract.** The VM is shared with other sessions and projects, so every run holds the Windows lock `~/.vmpal-locks/windows.lock` on the Mac:

- Standalone (no `POPGUY_LOCK_SESSION`): the lock must be absent. The script takes it and, on exit, stops the VM if it started it and removes the lock.
- Orchestrated (`POPGUY_LOCK_SESSION=<session>`): the caller already holds the lock (`project=PopGuy`, `session=<session>`). The script reuses it, never deletes it and never stops the VM; it only appends `started_vm=` when it starts the VM. `-Launch` needs this mode, because the launched app keeps the VM in use after the script ends.

**Exit status:**

- `0`: success.
- `75`: the Windows VM is not available now (the lock is held by someone else, an agent or a mask is on the VM, or another build runs in it). Wait and re-run; never take the lock over.
- `3`: lock contract misuse (`-Launch` without `POPGUY_LOCK_SESSION`, `POPGUY_LOCK_SESSION` set but no lock file, or the lock held by another PopGuy session).
- `2`: `-Launch` together with `-NoApp`.
- Anything else: a build or test failure, or a hard not-ready case (the VM's volume not mounted, the VM missing, VMPal not running).

## VM testing

QA runs in the Windows VM (Windows 11, ARM64). The only builds in it are the ones `scripts/vm-build.sh` runs (see above): never clone the repository or build by hand there. The Mac's `~/Downloads` is `Z:\Downloads` there.

A local build starts with `vm-build.sh -Launch`. A CI build or a release installer goes through `vm-install.ps1`:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File Z:\Downloads\PopGuy-win\<run id>\vm-install.ps1 -Folder Z:\Downloads\PopGuy-win\<run id> -Launch
```

`vm-install.ps1` copies the app to `C:\PopGuyQA\builds\<run id>`, unblocks it and, with `-Launch`, starts it through `explorer.exe` (the VM tool kills child processes when its command returns). Arguments for the app need `-Wait`. Test fixtures live in `C:\PopGuyQA`. See the script's help for every parameter.

DEBUG builds accept harness arguments instead of the usual tray start; they write to `%APPDATA%\PopGuy\Probes` and never write selected text, only its length (API keys never):

- `--spike <seconds>`: resident run of global input, clipboard cache, hotkey, chord and the test toolbar; logs `spike-<ts>.jsonl`.
- `--probe-uia <delaySeconds>`: one UI Automation read of the focused selection into `probe-uia-<ts>.json`.
- `--import-key <provider|tts:raw> <path>`: saves the key in a UTF-8 text file to Credential Manager, then exits (QA key files).
- `--seed-settings <provider> <model> [baseUrl] [--on-select] [--double-click <action>]`: maps the built-in actions to that provider and model, optionally turns on Show on Text Selection and the double-click trigger, then exits.
- `--selftest-toolbar`: starts as usual and shows the toolbar with a canned result.

Every DEBUG launch also writes `hello.json` (process architecture, OS, version) and logs Speak to `speak-<ts>.jsonl`.

Update tests: push two temporary `windows-v0.0.9xx-dev` tags (deleting each after its run), install the older one's `Setup.exe` with `vm-install.ps1 -Setup`, serve the newer one's packages with `scripts/serve-update.sh <folder>` and start PopGuy with `POPGUY_UPDATE_URL=http://<Mac address>:8765`.

## Releasing

macOS and Windows ship as one version and one GitHub release (`vX.Y.Z`, Latest); `/cf-ship` runs these steps (`.coding-friend/skills/cf-ship-custom/SKILL.md`).

1. `../scripts/bump-version.sh X.Y.Z` sets `<Version>` in `src/PopGuy.App/PopGuy.App.csproj` and the macOS version together. Add a `## [X.Y.Z] - YYYY-MM-DD` section to `CHANGELOG.md` and the same one to `../macos/CHANGELOG.md` (a platform without changes gets "No changes on <platform>; this version ships with the <other> update."), commit them as `release: vX.Y.Z` and push `main`.
2. Run `../scripts/ship.sh` on the Mac: it pushes the tag `vX.Y.Z` first, so `windows-release.yml` builds both architectures while the Mac builds and notarizes macOS, then `scripts/fetch-release.sh` waits for that run and downloads and checks both architectures' Setup.exe, Portable.zip, full nupkg and feed, and `../scripts/publish-release.sh --windows` creates the release as a draft (both changelog sections plus `scripts/install-notes.md`), uploads the macOS and Windows files and publishes it as Latest.
3. Installed copies find the release within a day (or at once with Check for Updates): the update check reads the published releases that carry a `releases.win-<arch>.json` feed. Installs of `windows-v0.1.0` (before the shared version) do not update by themselves; reinstall once.

## Constraints

- **Unpackaged, self-contained:** `WindowsPackageType=None`, `SelfContained` and `WindowsAppSDKSelfContained`. Distribution is a direct download (Velopack's Setup.exe, per user, no administrator rights) with Velopack updates, unsigned. Velopack installs into `%LOCALAPPDATA%\PopGuy`; PopGuy's own data lives in `%APPDATA%\PopGuy` (settings, history) and `%LOCALAPPDATA%\PopGuyData` (log, models), which an uninstall keeps.
- **Terminal Composer CLI:** `popguy-edit.exe` lives in `%LOCALAPPDATA%\PopGuy\current\bin\` (CI publishes it into a `bin` subfolder beside `PopGuy.exe`). Settings → Composer → Install adds that `bin` folder to the user PATH; open a new terminal afterwards.
- **Windows App SDK component packages** (Base, Foundation, WinUI, InteractiveExperiences, DWrite) with central versions, not the metapackage.
- **No trimming and no Native AOT in the App:** CsWin32's classic COM interop breaks under both. `popguy-edit.exe` is the one trimmed single-file binary: it references neither CsWin32 nor `PopGuy.Platform`.
- **CsWin32:** generated types stay `internal`. List enum types in `NativeMethods.txt`, never enum members. APIs whose signature differs per architecture (`Shell_NotifyIcon`, `SHGetFileInfo`, `*Ptr` functions) are hand-declared, because Platform is AnyCPU.
- **API keys** go only in Windows Credential Manager, never in settings files.
- **Clipboard:** a synthetic copy (Ctrl+Insert) is used only when UI Automation can't read the selection and the target allows it; the user's clipboard is always restored.
- **Fluent UI:** English-only strings; WinUI default controls, `{ThemeResource}` brushes and the type ramp, Segoe Fluent Icons, no hex colours in views. Settings and Onboarding use the solid base background of Windows 11 apps (no Mica, which tints with the wallpaper), the toolbar DesktopAcrylic. Light/Dark and accent follow Windows. Tooltips only through the custom fast hover tooltip, never `ToolTipService`'s default delay; controls that attach default tooltips by themselves (AppBarButton, CommandBar, compact NavigationView) are not used or have them removed.

## Toolbar host

Decided by the Phase 3 spike gate (VM QA, 2026-10-25): the toolbar is a **WinUI 3 window** made non-activating; the XAML Islands host was not needed.

- Window styles `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST`; every HWND of the window is subclassed to answer `MA_NOACTIVATE`; buttons have `AllowFocusOnInteraction=False`; the foreground window is handed back if it moves. Clicking the toolbar never takes focus from the app the text came from.
- Text input (the Prompt box) uses an activation region that answers `MA_ACTIVATE` plus `SetForegroundWindow`, and hands focus back on Escape or when input ends.
- The backdrop is a `DesktopAcrylicController` kept always active: a window that never activates would otherwise show the inactive fallback colour instead of acrylic.

## Build cache

The machine's shared Cargo target dir and Xcode DerivedData don't apply here. .NET builds into each project's `bin/` and `obj/` (gitignored). NuGet packages are cached in `~/.nuget/packages` (on Windows CI `%USERPROFILE%\.nuget\packages`, in the Windows VM `C:\Build\PopGuy\nuget`). There is no repo `nuget.config`; packages come from nuget.org.
