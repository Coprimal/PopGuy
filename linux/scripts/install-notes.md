### Installing on Linux

PopGuy for Linux needs Ubuntu 22.04 or later (glibc 2.35 or later), on x86_64 or arm64. Local models on arm64 need
glibc 2.38 or later (Ubuntu 24.04 and later).

- **AppImage:** `PopGuy-linux-x86_64.AppImage` for most PCs, `PopGuy-linux-aarch64.AppImage` for Arm PCs. Make it
  executable and run it; it updates itself from a signed feed:

  ```sh
  chmod +x PopGuy-linux-x86_64.AppImage
  ./PopGuy-linux-x86_64.AppImage
  ```

- **.deb:** `PopGuy-linux-amd64.deb` or `PopGuy-linux-arm64.deb`, installed with
  `sudo apt install ./PopGuy-linux-<amd64|arm64>.deb`. To install and update through apt, add the repository at
  https://apt.coprimal.dev/popguy/:

  ```sh
  sudo install -d -m 0755 /etc/apt/keyrings
  sudo curl -fsSL https://apt.coprimal.dev/popguy/popguy-archive-keyring.pgp -o /etc/apt/keyrings/popguy-archive-keyring.pgp
  sudo curl -fsSL https://apt.coprimal.dev/popguy/popguy.sources -o /etc/apt/sources.list.d/popguy.sources
  sudo apt update && sudo apt install popguy
  ```

- **Wayland:** on GNOME 50 Wayland, PopGuy needs its GNOME Shell helper extension to show the toolbar after you select
  text and to paste results back; onboarding offers to install it. Without it, open the toolbar with Ctrl+C+C or a
  hotkey. GNOME 46 Wayland (Ubuntu 24.04) is not supported: choose the "Ubuntu on Xorg" session at login. X11 sessions
  need no helper.
