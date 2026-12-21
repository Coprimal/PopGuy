<div align="center">

<img src="assets/logo_nobg.png" width="128" alt="PopGuy logo">

# PopGuy

Select text in any app, get a floating toolbar to improve, translate or transform it with AI.

[![Download macOS](https://img.shields.io/badge/Download-macOS-black?style=for-the-badge&logo=apple)](https://github.com/Coprimal/PopGuy/releases/latest)
[![Download Windows](https://img.shields.io/badge/Download-Windows-0078D4?style=for-the-badge&logo=windows11)](https://github.com/Coprimal/PopGuy/releases/latest)
[![Download Linux](https://img.shields.io/badge/Download-Linux-FCC624?style=for-the-badge&logo=linux&logoColor=black)](https://github.com/Coprimal/PopGuy/releases/latest)
[![License: AGPL v3](https://img.shields.io/badge/License-AGPL%20v3-blue?style=for-the-badge)](LICENSE)

[Website](https://popguy.coprimal.dev) · [Demo video](https://www.youtube.com/watch?v=-ctYYSC4bWM)

</div>

![PopGuy](assets/poster.png)

## Features

- **Improve**: rewrite the selection with AI and review an inline diff before applying it. Your text never changes until you accept.
- **Translate** and **Dictionary** for the selected text.
- **Custom AI actions** with your own system prompt, plus a library of ready-made ones.
- **Plugins and PopClip extensions** (partial support for PopClip).
- **Providers**: OpenAI, Anthropic (Claude), Ollama / LM Studio (local), DeepL, Google Translate.
- **Global hotkeys**, and a Cmd+C+C chord to improve the current selection.
- **OCR** to capture text from any screen region.
- **Terminal Composer** and **Emoji picker** (both off by default).
- Menu-bar app, no Dock icon. API keys stay in the system Keychain (Windows Credential Manager on Windows, the Secret Service keyring on Linux).

## Requirements

- **macOS 13 or later**, Apple silicon and Intel. Grant **Accessibility** in System Settings > Privacy & Security to read the selection and detect Cmd+C+C.
- **Windows 11**, x64 and ARM64. Apps running as administrator are out of reach. The build is not code-signed yet, so SmartScreen warns on first run: click **More info > Run anyway**.
- **Linux**, x64 and arm64, glibc 2.35 or later (Ubuntu 22.04 and newer).
  - **X11 sessions** are fully supported.
  - **GNOME 50 on Wayland** (Ubuntu 26.04) is supported through the PopGuy GNOME Shell helper extension. The `.deb` installs it system-wide; with the AppImage, allow user extensions in GNOME.
  - **GNOME 46 on Wayland** (Ubuntu 24.04) is not supported: choose the **Ubuntu on Xorg** session at the login screen to run PopGuy there.
  - The local model (llama) on arm64 needs glibc 2.38 or later.
  - API keys are stored in the Secret Service keyring (GNOME Keyring or any libsecret provider), so one must be installed and unlocked.

## Install

Download the latest build from the [Releases page](https://github.com/Coprimal/PopGuy/releases/latest). macOS builds are signed, notarized and update themselves; on macOS you can also install with [Homebrew](https://brew.sh):

```sh
brew install --cask coprimal/tap/popguy
```

On Windows, use `PopGuy-win-<arch>-Setup.exe` (installs for your user only, updates itself) or the `Portable.zip`.

On Linux, download `PopGuy-linux-<x86_64|aarch64>.AppImage` (make it executable and run it; it updates itself from a signed feed) or `PopGuy-linux-<amd64|arm64>.deb` (`sudo apt install ./PopGuy-linux-<amd64|arm64>.deb`) from the Releases page. To install and update through apt, add the repository at https://apt.coprimal.dev/popguy/:

```sh
sudo install -d -m 0755 /etc/apt/keyrings
sudo curl -fsSL https://apt.coprimal.dev/popguy/popguy-archive-keyring.pgp -o /etc/apt/keyrings/popguy-archive-keyring.pgp
sudo curl -fsSL https://apt.coprimal.dev/popguy/popguy.sources -o /etc/apt/sources.list.d/popguy.sources
sudo apt update && sudo apt install popguy
```

The `.sources` file points at `https://apt.coprimal.dev/popguy` (suite `stable`, component `main`) and trusts the keyring above through `Signed-By`. The `.deb` updates through apt.

## Build

macOS needs Xcode 26:

```sh
open macos/PopGuy.xcodeproj
xcodebuild test -project macos/PopGuy.xcodeproj -scheme PopGuy -destination 'platform=macOS'
```

The Windows app is built on GitHub Actions only, see [windows/README.md](windows/README.md). The Linux app is built in the Linux build VMs, see [linux/README.md](linux/README.md). More in [CONTRIBUTING.md](CONTRIBUTING.md).

## License

AGPL-3.0 © [Coprimal](https://coprimal.dev), see [LICENSE](LICENSE).

## More apps from Coprimal

[FlyPad](https://flypad.coprimal.dev) · [Histq](https://histq.coprimal.dev) · [Dblore](https://dblore.coprimal.dev) · [Dotlore](https://dotlore.coprimal.dev) · [EchoDiar](https://echodiar.coprimal.dev) · [Memlore](https://memlore.app) · [Xpense](https://xpense.coprimal.dev) · [LocalChat](https://localchat.coprimal.dev) · [Coding Friend](https://cf.coprimal.dev) · [face-grouper](https://github.com/Coprimal/face-grouper) · [CmdTab](https://github.com/Coprimal/CmdTab) · [SimpleMapper](https://github.com/Coprimal/SimpleMapper) · [OpenDisplay](https://github.com/Coprimal/OpenDisplay) · [FastMoji](https://github.com/Coprimal/FastMoji) · [SegDown](https://github.com/Coprimal/SegDown) · [Quick Clear](https://github.com/Coprimal/quick-clear-chrome)
