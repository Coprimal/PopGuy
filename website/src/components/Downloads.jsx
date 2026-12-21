import { useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { ButtonLink } from "./ButtonLink";
import {
  DOWNLOAD_URL,
  LINUX_APPIMAGE_ARM64,
  LINUX_APPIMAGE_X64,
  LINUX_APT_URL,
  LINUX_DEB_ARM64,
  LINUX_DEB_X64,
  WINDOWS_DOWNLOAD_ARM64,
  WINDOWS_DOWNLOAD_X64,
  WINDOWS_RELEASE_URL
} from "../constants";
import { detectLinuxArch, detectOs, detectWindowsArch } from "../platform";

const windowsSetup = { x64: WINDOWS_DOWNLOAD_X64, arm64: WINDOWS_DOWNLOAD_ARM64 };
const linuxAppImage = { x64: LINUX_APPIMAGE_X64, arm64: LINUX_APPIMAGE_ARM64 };
const linuxDeb = { x64: LINUX_DEB_X64, arm64: LINUX_DEB_ARM64 };

/**
 * The two download buttons on one line, two short notes below (systems, then the Homebrew command). The visitor's system comes first, as the primary
 * button. On a Windows PC the button takes the installer for its chip; the other builds are on the release page.
 */
export function Downloads({ tone = "default" }) {
  const os = detectOs();
  const [arch, setArch] = useState("x64");

  useEffect(() => {
    // Only a Windows or Linux PC's chip matters: a Mac's (Apple Silicon reports "arm") must not pick the ARM64 build.
    if (os !== "windows" && os !== "linux") return undefined;
    let live = true;
    (os === "linux" ? detectLinuxArch : detectWindowsArch)().then((found) => {
      if (live) setArch(found);
    });
    return () => {
      live = false;
    };
  }, [os]);

  const windowsFirst = os === "windows";
  const linuxFirst = os === "linux";

  const macButton = (
    <ButtonLink href={DOWNLOAD_URL} icon="download" variant={windowsFirst || linuxFirst ? "secondary" : "primary"} key="mac">
      Download for macOS
    </ButtonLink>
  );
  const windowsButton = (
    <ButtonLink href={windowsSetup[arch]} icon="download" variant={windowsFirst ? "primary" : "secondary"} key="windows">
      Download for Windows
    </ButtonLink>
  );
  const linuxButtons = [
    <ButtonLink href={linuxAppImage[arch]} icon="download" variant="primary" key="linux-appimage">
      Download for Linux (AppImage)
    </ButtonLink>,
    <ButtonLink href={linuxDeb[arch]} icon="download" variant="secondary" key="linux-deb">
      Download for Linux (.deb)
    </ButtonLink>
  ];
  // One short line: the systems, the Windows build's missing signature (SmartScreen warns), every other build.
  const windowsLabel = arch === "arm64" ? "Windows 11 ARM64" : "Windows 11";

  // A Linux visitor gets the Linux buttons first; for everyone else Linux is one terse line of links (x64 builds).
  const secondary = windowsFirst ? [windowsButton, macButton] : [macButton, windowsButton];
  const buttons = linuxFirst ? [...linuxButtons, ...secondary] : secondary;

  return (
    <div className={`downloads downloads--${tone}`}>
      <div className="download-buttons">{buttons}</div>
      {linuxFirst ? (
        <p className="note">
          Linux: glibc 2.35+, X11 or GNOME 50 Wayland (GNOME 46 Wayland is unsupported: pick the Ubuntu on Xorg session) ·{" "}
          <a href={LINUX_APT_URL}>apt</a> · <Link to="/docs#linux">Linux docs</Link>
        </p>
      ) : (
        <p className="note">
          Linux: <a href={LINUX_APPIMAGE_X64}>AppImage</a> · <a href={LINUX_DEB_X64}>.deb</a> ·{" "}
          <a href={LINUX_APT_URL}>apt</a> (<Link to="/docs#linux">requirements</Link>)
        </p>
      )}
      <p className="note">
        macOS 13+ · {windowsLabel}, unsigned (<Link to="/docs#windows">why</Link>) ·{" "}
        <a href={WINDOWS_RELEASE_URL}>All downloads</a>
      </p>
      <p className="note note--brew">
        macOS with Homebrew: <code>brew install --cask coprimal/tap/popguy</code>
      </p>
    </div>
  );
}
