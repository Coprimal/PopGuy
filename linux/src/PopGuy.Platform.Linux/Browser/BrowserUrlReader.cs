using PopGuy.Core.Toolbar;
using PopGuy.Platform.Interop;
using PopGuy.Platform.Session;

namespace PopGuy.Platform.Browser;

/// <summary>
/// Reads the host of the source browser window's current tab (the Windows reader's rules): the address bar's text over
/// AT-SPI, found by the identifiers Firefox and Chromium give it, else the window title when the browser's title is
/// itself an address (a tab with no title); only the host leaves this class (<see cref="PresentationGate.NormalizeHost"/>),
/// never the address. The address bar's text, not the tab's URL: while the user edits it, the host is whatever they typed
/// (a search has none). Every failure is "no host", which the gate treats as not ignored. The address, host and title
/// are private and never logged.
/// </summary>
public static class BrowserUrlReader
{
    /// <summary>The read runs before the toolbar shows, so it gives up quickly (as the capture probes do).</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(300);

    private const int MaxNodes = 600;
    private const int MaxDepth = 14;

    /// <summary>The process names (comm, lowercase, as <c>ForegroundApp.Exe</c>) of the browsers the reader knows; Snap and Flatpak builds keep these names.</summary>
    private static readonly string[] Browsers =
    [
        "firefox", "firefox-esr", "chromium", "chromium-browser", "chrome", "google-chrome", "brave", "brave-browser",
        "microsoft-edge", "vivaldi", "opera",
    ];

    private static readonly string[] FirefoxExes = ["firefox", "firefox-esr"];

    /// <summary>Firefox's address field: its DOM id, which its accessibility object reports as the attribute "id".</summary>
    private const string FirefoxUrlBarId = "urlbar-input";

    /// <summary>The omnibox's class (Chromium reports its views class as the attribute "class") and its English name.</summary>
    private const string ChromiumOmniboxClass = "OmniboxViewViews";
    private const string ChromiumOmniboxName = "Address and search bar";

    /// <summary>Firefox's English names for the address field, should an attribute be missing.</summary>
    private static readonly string[] FirefoxUrlBarNames = ["Search or enter address", "Search with Google or enter address"];

    /// <summary>The browser name Chromium-based and Firefox titles end with, after a dash: "Page - Mozilla Firefox".</summary>
    private static readonly string[] TitleSuffixes =
    [
        "Mozilla Firefox", "Google Chrome", "Chromium", "Brave", "Microsoft Edge", "Vivaldi", "Opera",
    ];

    /// <summary>Whether <paramref name="exe"/> (a process name, as <c>ForegroundApp.Exe</c>) is a browser the reader knows.</summary>
    public static bool IsSupportedBrowser(string? exe) =>
        !string.IsNullOrEmpty(exe) && Browsers.Contains(Path.GetFileName(exe), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The normalized host of the current tab in <paramref name="hwnd"/> (the source's top-level window) of
    /// <paramref name="exe"/>'s browser, or null. Blocks the caller for 300 ms at most for AT-SPI: call it off the UI
    /// thread. The window-title fallback has no session branch: X11 returns the window's title, Wayland has none.
    /// </summary>
    public static string? ReadHost(nint hwnd, string? exe)
    {
        if (hwnd == 0 || !IsSupportedBrowser(exe)) return null;
        return ReadAddressBar(exe!) ?? HostFromTitle(LinuxSession.Backend.WindowTitle(hwnd));
    }

    private static string? ReadAddressBar(string exe)
    {
        var firefox = FirefoxExes.Contains(Path.GetFileName(exe), StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cts = new CancellationTokenSource(Timeout);
            var read = Task.Run(() => AtSpi.ReadAddressBarAsync((attributes, name) => IsAddressBar(firefox, attributes, name),
                MaxNodes, MaxDepth, cts.Token));
            var started = Environment.TickCount64;
            var finished = read.Wait(Timeout);
            ProbeRead(finished, Environment.TickCount64 - started);
            return finished ? PresentationGate.NormalizeHost(read.Result) : null;
        }
        catch (Exception)
        {
            // A faulted or cancelled read is "no host".
            return null;
        }
    }

    /// <summary>DEBUG-only: whether the AT-SPI read finished inside its budget, and how long the wait took (never the address).</summary>
    [System.Diagnostics.Conditional("DEBUG")]
    private static void ProbeRead(bool finished, long ms)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            PopGuy.Linux.Core.Diagnostics.ProbeLog.Write("browser", new Dictionary<string, object?>
            {
                ["event"] = "urlbar-wait", ["finished"] = finished, ["ms"] = ms,
            });
        }
        catch (Exception)
        {
            // A probe never breaks the read.
        }
    }

    private static bool IsAddressBar(bool firefox, IReadOnlyDictionary<string, string> attributes, string name)
    {
        if (firefox)
        {
            return attributes.GetValueOrDefault("id") == FirefoxUrlBarId || FirefoxUrlBarNames.Contains(name, StringComparer.Ordinal);
        }
        return attributes.GetValueOrDefault("class") == ChromiumOmniboxClass || name == ChromiumOmniboxName;
    }

    /// <summary>
    /// The host when the window's title, less the browser's name, is itself an address (a Chromium tab without a title
    /// shows its address); null for every ordinary title, which has white space.
    /// </summary>
    internal static string? HostFromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var text = title.Trim();
        foreach (var suffix in TitleSuffixes)
        {
            foreach (var dash in new[] { " - ", " \u2014 ", " \u2013 " })
            {
                if (text.EndsWith(dash + suffix, StringComparison.Ordinal)) text = text[..^(dash.Length + suffix.Length)].TrimEnd();
            }
        }
        return PresentationGate.NormalizeHost(text);
    }
}
