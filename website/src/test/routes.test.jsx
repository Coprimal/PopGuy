import { act, fireEvent, render, screen, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it } from "vitest";
import { AppRoutes } from "../App";

const pages = [
  ["/", "A guy pops up from your selected text with magic."],
  ["/actions", "Actions"],
  ["/docs", "Docs"],
  ["/privacy", "Privacy"]
];

// The home page shows the downloads twice (hero and closing call to action): the contracts are checked in the hero.
const hero = () => within(screen.getByRole("heading", { level: 1 }).closest("section"));

function renderAt(path) {
  render(
    <MemoryRouter initialEntries={[path]}>
      <AppRoutes />
    </MemoryRouter>
  );
}

describe("website routes", () => {
  it.each(pages)("renders %s", (path, heading) => {
    renderAt(path);

    expect(
      screen.getByRole("heading", { name: heading, level: 1 })
    ).toBeInTheDocument();
  });

  it("renders the docs table of contents with the seven main sections", () => {
    renderAt("/docs");

    const docsNavigation = screen.getByRole("navigation", {
      name: "Documentation"
    });
    const links = within(docsNavigation).getAllByRole("link");

    expect(links.map((link) => link.textContent)).toEqual([
      "Installation",
      "Windows",
      "Linux",
      "Action Types",
      "Create an Action",
      "Create a Plugin",
      "PopClip Extensions"
    ]);
    expect(links[3]).toHaveAttribute("href", "#action-types");
    expect(
      links.filter((link) => link.getAttribute("aria-current") === "true")
    ).toHaveLength(1);
  });

  it("renders backticked docs text as inline code", () => {
    renderAt("/docs");

    const codes = screen.getAllByText("$POPGUY_TEXT", { selector: "code" });
    expect(codes.length).toBeGreaterThan(0);
    expect(screen.queryByText(/`/)).not.toBeInTheDocument();
  });

  it("shows the macOS and Windows downloads on the home page without a Pro checkout", () => {
    renderAt("/");

    expect(hero().getByRole("link", { name: /Download for macOS/ })).toHaveAttribute(
      "href",
      "https://github.com/Coprimal/PopGuy/releases/latest"
    );
    // A public download contract: the Latest release (macOS and Windows share it) holds the Velopack Setup.exe. jsdom
    // is not a Windows PC, so the button takes x64; every other build is on the release page.
    expect(hero().getByRole("link", { name: /Download for Windows/ })).toHaveAttribute(
      "href",
      "https://github.com/Coprimal/PopGuy/releases/latest/download/PopGuy-win-x64-Setup.exe"
    );
    expect(hero().getByRole("link", { name: "All downloads" })).toHaveAttribute(
      "href",
      "https://github.com/Coprimal/PopGuy/releases/latest"
    );
    expect(hero().getByText(/unsigned/)).toBeInTheDocument();
    expect(
      screen.queryByText(["Get", "Pro"].join(" "))
    ).not.toBeInTheDocument();
    expect(screen.queryByText("$10")).not.toBeInTheDocument();
  });

  it("explains the Composer in its own section, outside the feature grid", () => {
    renderAt("/");

    const section = screen.getByRole("heading", { name: /real editor/, level: 2 }).closest("section");
    // One animation with its own captions: no step list beside it that looks clickable.
    expect(within(section).queryAllByRole("listitem")).toHaveLength(0);
    // The typed text explains each step; under the windows there are only the shortcuts, as keycaps.
    const legend = section.querySelector(".cdemo-legend");
    const keys = [...legend.querySelectorAll("kbd")].map((key) => key.textContent).join("");
    expect(legend.textContent).toBe(keys);
    expect(screen.queryByRole("heading", { name: "Composer", level: 3 })).not.toBeInTheDocument();
  });

  it("puts the Windows download first for a Windows visitor", () => {
    const userAgent = Object.getOwnPropertyDescriptor(window.navigator, "userAgent");
    Object.defineProperty(window.navigator, "userAgent", {
      configurable: true,
      value: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36"
    });
    try {
      renderAt("/");

      const downloads = hero().getAllByRole("link", { name: /^Download for/ });
      expect(downloads.map((link) => link.getAttribute("aria-label"))).toEqual(["Download for Windows", "Download for macOS", "Download for Linux"]);
      expect(downloads[0]).toHaveClass("button--primary");
    } finally {
      if (userAgent) Object.defineProperty(window.navigator, "userAgent", userAgent);
      else delete window.navigator.userAgent;
    }
  });

  it("keeps the x64 Windows installer on a Mac whose chip is Arm", async () => {
    const userAgent = Object.getOwnPropertyDescriptor(window.navigator, "userAgent");
    Object.defineProperty(window.navigator, "userAgent", {
      configurable: true,
      value: "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0"
    });
    Object.defineProperty(window.navigator, "userAgentData", {
      configurable: true,
      value: { getHighEntropyValues: async () => ({ architecture: "arm" }) }
    });
    try {
      renderAt("/");
      // Let the chip detection settle (an async hint read, then a state update).
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 0));
      });

      expect(hero().getByRole("link", { name: /Download for macOS/ })).toHaveClass("button--primary");
      expect(hero().getByRole("link", { name: /Download for Windows/ }).getAttribute("href")).toMatch(
        /PopGuy-win-x64-Setup\.exe$/
      );
    } finally {
      if (userAgent) Object.defineProperty(window.navigator, "userAgent", userAgent);
      else delete window.navigator.userAgent;
      delete window.navigator.userAgentData;
    }
  });

  it("shows the Linux downloads for a Linux visitor, without a beta label", async () => {
    const userAgent = Object.getOwnPropertyDescriptor(window.navigator, "userAgent");
    Object.defineProperty(window.navigator, "userAgent", {
      configurable: true,
      value: "Mozilla/5.0 (X11; Linux aarch64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36"
    });
    try {
      renderAt("/");
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 0));
      });

      const downloads = hero().getAllByRole("link", { name: /^Download for/ });
      expect(downloads.map((link) => link.getAttribute("aria-label"))).toEqual([
        "Download for Linux",
        "Download for macOS",
        "Download for Windows"
      ]);
      expect(downloads[0]).toHaveClass("button--primary");
      expect(downloads[0]).toHaveAttribute(
        "href",
        "https://github.com/Coprimal/PopGuy/releases/latest/download/PopGuy-linux-aarch64.AppImage"
      );
      expect(hero().getByRole("link", { name: ".deb" })).toHaveAttribute(
        "href",
        "https://github.com/Coprimal/PopGuy/releases/latest/download/PopGuy-linux-arm64.deb"
      );
      expect(hero().getByRole("link", { name: "apt" })).toHaveAttribute("href", "https://apt.coprimal.dev/popguy/");
      expect(hero().getByText(/glibc 2\.35\+/)).toBeInTheDocument();
      expect(hero().queryByText(/beta|preview/i)).not.toBeInTheDocument();
    } finally {
      if (userAgent) Object.defineProperty(window.navigator, "userAgent", userAgent);
      else delete window.navigator.userAgent;
    }
  });

  it("shows the Linux download as a third button, x64 by default, for other visitors", () => {
    // jsdom puts the host OS in its user agent, so a Linux CI runner would look like a Linux visitor.
    const userAgent = Object.getOwnPropertyDescriptor(window.navigator, "userAgent");
    Object.defineProperty(window.navigator, "userAgent", {
      configurable: true,
      value: "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36"
    });
    try {
      renderAt("/");

      const downloads = hero().getAllByRole("link", { name: /^Download for/ });
      expect(downloads.map((link) => link.getAttribute("aria-label"))).toEqual([
        "Download for macOS",
        "Download for Windows",
        "Download for Linux"
      ]);
      expect(downloads[0]).toHaveClass("button--primary");
      expect(downloads[2]).toHaveClass("button--secondary");
      expect(downloads[2]).toHaveAttribute(
        "href",
        "https://github.com/Coprimal/PopGuy/releases/latest/download/PopGuy-linux-x86_64.AppImage"
      );
      expect(hero().getByRole("link", { name: ".deb" })).toHaveAttribute(
        "href",
        "https://github.com/Coprimal/PopGuy/releases/latest/download/PopGuy-linux-amd64.deb"
      );
    } finally {
      if (userAgent) Object.defineProperty(window.navigator, "userAgent", userAgent);
      else delete window.navigator.userAgent;
    }
  });

  it("lists the Linux builds on the docs page", () => {
    renderAt("/docs");

    const hrefs = screen.getAllByRole("link").map((link) => link.getAttribute("href"));
    for (const asset of [
      "PopGuy-linux-x86_64.AppImage",
      "PopGuy-linux-aarch64.AppImage",
      "PopGuy-linux-amd64.deb",
      "PopGuy-linux-arm64.deb"
    ]) {
      expect(hrefs).toContain(`https://github.com/Coprimal/PopGuy/releases/latest/download/${asset}`);
    }
    expect(hrefs).toContain("https://apt.coprimal.dev/popguy/");
  });

  it("lists the portable Windows builds on the docs page", () => {
    renderAt("/docs");

    const portable = screen
      .getAllByRole("link")
      .map((link) => link.getAttribute("href"))
      .filter((href) => href?.endsWith("-Portable.zip"));
    expect(portable).toEqual([
      "https://github.com/Coprimal/PopGuy/releases/latest/download/PopGuy-win-x64-Portable.zip",
      "https://github.com/Coprimal/PopGuy/releases/latest/download/PopGuy-win-arm64-Portable.zip"
    ]);
  });

  it("links the AGPLv3 license and GitHub releases in the footer", () => {
    renderAt("/");
    const footer = within(screen.getByRole("contentinfo"));

    expect(footer.getByRole("link", { name: "AGPLv3" })).toHaveAttribute(
      "href",
      "https://github.com/Coprimal/PopGuy/blob/main/LICENSE"
    );
    expect(footer.getByRole("link", { name: "Changelog" })).toHaveAttribute(
      "href",
      "https://github.com/Coprimal/PopGuy/releases"
    );
    expect(footer.getByRole("link", { name: "Privacy" })).toHaveAttribute(
      "href",
      "/privacy"
    );
  });

  it("filters the action library with search", () => {
    renderAt("/actions");

    fireEvent.change(screen.getByRole("searchbox", { name: "Search actions" }), {
      target: { value: "apple maps" }
    });

    expect(
      screen.getByText("Open the selected place in Apple Maps.", { exact: false })
    ).toBeInTheDocument();
    expect(
      screen.queryByText("Search the selection with Google.", { exact: false })
    ).not.toBeInTheDocument();
  });

  it("adds a canonical link for the current page", () => {
    renderAt("/docs");

    const canonical = document.querySelectorAll('link[rel="canonical"]');
    expect(canonical).toHaveLength(1);
    expect(canonical[0]).toHaveAttribute("href", "https://popguy.coprimal.dev/docs");
    canonical[0].remove();
  });

  it("toggles the color theme from the header", () => {
    renderAt("/");

    document.documentElement.dataset.theme = "light";
    fireEvent.click(screen.getByRole("button", { name: "Switch to dark theme" }));

    expect(document.documentElement.dataset.theme).toBe("dark");
    expect(
      screen.getByRole("button", { name: "Switch to light theme" })
    ).toBeInTheDocument();
  });
});
