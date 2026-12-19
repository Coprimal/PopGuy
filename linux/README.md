# PopGuy for Linux

The Linux port of PopGuy, in progress: an Uno Platform head (Skia desktop, X11 host, `net10.0-desktop`) written in C# only, which compiles the Windows app's WinUI sources, for x64 and arm64. Targets are X11 sessions and GNOME 50 on Wayland. The Windows port is described in [windows/README.md](../windows/README.md), the macOS app in [CONTRIBUTING.md](../CONTRIBUTING.md).

The version is not set here: `linux/Directory.Build.props` reads `<Version>` from `windows/src/PopGuy.App/PopGuy.App.csproj`, so macOS, Windows and Linux share one version.

## Layout

What exists now:

```
linux/
  Directory.Build.props      shared properties; reads the version from the Windows app csproj
  Directory.Packages.props   central NuGet versions (imports the Windows ones)
  global.json                .NET SDK 10.0.402, Uno.Sdk 7.0.22
  PopGuy.Linux.slnx          solution
  src/PopGuy.Linux.App/      the Uno head (a hello window with a --smoke mode for now)
  scripts/
    buildvm.sh               build, test, publish and smoke in the Linux build VMs
    copyin.sh                the copy-in file selection (deny filter for secrets), sourced by buildvm.sh
    buildvm.test.sh          fixture test of copyin.sh (no VM)
    vm-deploy.sh             copy a build into a Linux test VM and launch it
    vmlock.sh                the shared Linux VM lock
```

Only the source sync (`copyin.sh`) goes through the deny filter. The smoke and spike copy-ins take user-chosen build output or spike sources under the SSD `OUT` folder as they are and do not go through it, so secrets must never be placed there.

Planned for later phases (not in the tree yet): `src/PopGuy.Platform.Linux` (platform services), the Core twins (Linux versions of Windows platform code), `tests/`, a GNOME Shell extension (`gnome-extension/`), and packaging (AppImage and .deb).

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
| `publish [--debug]` | Sync, self-contained publish of the app, copied back to `publish/<rid>`. `--debug` builds the Debug configuration (probes on once the probe harness exists; planned, arrives in Phase 7+). |
| `smoke [<dir\|.AppImage>]` | Runs the app with `--smoke` under xvfb. With no argument it uses the VM's own publish folder; otherwise a publish folder or an AppImage on this Mac. |
| `clean` | Empties the VM's build output, keeps caches and SDK, prints the size before and after. No sync. |
| `spike <dir>` | Builds a spike folder in the VM and copies its output back. |
| `package` | Not implemented until phase 20. |

`--ref <sha|tag>` (any mode that syncs) copies the files of that commit (`git archive`) instead of the working tree.

`POPGUY_GATE_TIMEOUT` (seconds, default 1800) caps a VM command; a timeout exits 124.

## Outputs

Everything comes back to `/Volumes/Thi2TB/vmpal-build/PopGuy/`:

- `publish/<rid>/`: published apps (`linux-arm64`, `linux-x64`).
- `release/`: release packages (from phase 20).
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
3. Read the probe files in the VM (the probe harness is planned, arrives in Phase 7+; nothing writes probes yet): Debug builds will write `~/.config/PopGuy/Probes/<area>-<date>.jsonl` (or `<XDG_CONFIG_HOME>/PopGuy/Probes/`). Fields are lengths, ids, booleans and timings, never selected text. Delete the files afterwards.
4. Take a screenshot (`vmpal_screenshot`) only when a probe cannot express the check.
5. `vmlock.sh release` stops the VMs and frees the lock.

The test VMs stay stock: GUI smoke tests of builds made in the build VMs, nothing else.
