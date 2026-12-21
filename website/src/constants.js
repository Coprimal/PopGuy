export const SITE_URL = "https://popguy.coprimal.dev";
export const GITHUB_URL = "https://github.com/Coprimal/PopGuy";
export const RELEASES_URL = `${GITHUB_URL}/releases`;
export const DOWNLOAD_URL = `${RELEASES_URL}/latest`;

// PopGuy for Windows: the Latest release (one vX.Y.Z release for macOS and Windows) holds one Setup.exe and one
// Portable.zip per architecture, named by Velopack (vpk pack --channel win-<arch>).
// Written out in full, so the built site holds each link as one literal.
export const WINDOWS_RELEASE_URL = `${RELEASES_URL}/latest`;
export const WINDOWS_DOWNLOAD_X64 = `${RELEASES_URL}/latest/download/PopGuy-win-x64-Setup.exe`;
export const WINDOWS_DOWNLOAD_ARM64 = `${RELEASES_URL}/latest/download/PopGuy-win-arm64-Setup.exe`;
export const WINDOWS_PORTABLE_X64 = `${RELEASES_URL}/latest/download/PopGuy-win-x64-Portable.zip`;
export const WINDOWS_PORTABLE_ARM64 = `${RELEASES_URL}/latest/download/PopGuy-win-arm64-Portable.zip`;


// PopGuy for Linux: the same Latest release holds one AppImage and one .deb per architecture. The apt source serves
// the same .deb with updates through the system's package manager.
export const LINUX_APT_URL = "https://apt.coprimal.dev/popguy/";
export const LINUX_APPIMAGE_X64 = `${RELEASES_URL}/latest/download/PopGuy-linux-x86_64.AppImage`;
export const LINUX_APPIMAGE_ARM64 = `${RELEASES_URL}/latest/download/PopGuy-linux-aarch64.AppImage`;
export const LINUX_DEB_X64 = `${RELEASES_URL}/latest/download/PopGuy-linux-amd64.deb`;
export const LINUX_DEB_ARM64 = `${RELEASES_URL}/latest/download/PopGuy-linux-arm64.deb`;
