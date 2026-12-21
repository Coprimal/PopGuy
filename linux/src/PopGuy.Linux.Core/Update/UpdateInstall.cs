using System.Globalization;
using PopGuy.Linux.Core.SystemServices;

namespace PopGuy.Linux.Core.Update;

/// <summary>How this copy of PopGuy got onto the machine, so which update path it has.</summary>
public enum InstallKind
{
    /// <summary>A publish folder or anything else: no update path.</summary>
    None,

    /// <summary>A trusted AppImage (<see cref="AppImageTrust"/>): the file is replaced in place.</summary>
    AppImage,

    /// <summary>The .deb: apt updates it, the app only reads the feed.</summary>
    Deb,
}

/// <summary>The pure rules of the Linux updater: install kind, feed URLs, partial-file names, notices, relaunch arguments.</summary>
public static class UpdateInstall
{
    /// <summary>The release feed; its signature is at the same URL plus <see cref="SignatureSuffix"/>.</summary>
    public const string ProductionFeedUrl = "https://github.com/Coprimal/PopGuy/releases/latest/download/update-feed.json";

    public const string SignatureSuffix = ".sig";

    /// <summary>Where the .deb installs the app.</summary>
    public const string DebFolder = "/usr/lib/popguy/";

    /// <summary>The argument a relaunched copy starts with: the pid of the copy it replaces.</summary>
    public const string WaitPidArgument = "--wait-pid";

    private const string PartialPrefix = ".PopGuy-update-";
    private const string PartialSuffix = ".part";

    /// <summary>The update path of this process: a trusted AppImage first, then the .deb's folder, else none.</summary>
    /// <param name="appImageTrusted"><see cref="AppImageTrust.IsTrusted"/> of the environment.</param>
    /// <param name="baseDirectory"><c>AppContext.BaseDirectory</c>.</param>
    public static InstallKind Classify(bool appImageTrusted, string? baseDirectory)
    {
        if (appImageTrusted) return InstallKind.AppImage;
        return baseDirectory?.StartsWith(DebFolder, StringComparison.Ordinal) == true ? InstallKind.Deb : InstallKind.None;
    }

    /// <summary>The feed URL: <paramref name="overrideUrl"/> (a DEBUG build's test server) when it is not empty.</summary>
    public static string FeedUrl(string? overrideUrl) => string.IsNullOrEmpty(overrideUrl) ? ProductionFeedUrl : overrideUrl;

    /// <summary>A name for an unfinished download next to the AppImage.</summary>
    public static string NewPartialName() => $"{PartialPrefix}{Guid.NewGuid():N}{PartialSuffix}";

    /// <summary>Whether <paramref name="fileName"/> is a name <see cref="NewPartialName"/> makes (a crash left it).</summary>
    public static bool IsPartialName(string fileName) =>
        fileName.Length == PartialPrefix.Length + 32 + PartialSuffix.Length
        && fileName.StartsWith(PartialPrefix, StringComparison.Ordinal)
        && fileName.EndsWith(PartialSuffix, StringComparison.Ordinal)
        && fileName.Skip(PartialPrefix.Length).Take(32).All(c => char.IsAsciiHexDigitLower(c));

    /// <summary>The About card's line for a .deb with a newer version: apt when its source is on, else the download page.</summary>
    public static string DebNotice(string version, bool aptEnabled) => aptEnabled
        ? $"PopGuy {version} is available. Update through apt: sudo apt update && sudo apt upgrade popguy"
        : $"PopGuy {version} is available. Download it from https://github.com/Coprimal/PopGuy/releases/latest";

    /// <summary>
    /// The pid after <c>--wait-pid</c> in <paramref name="args"/> (the full command line, program first), or null when it
    /// is missing, not a number, 1 or below, or <paramref name="ownPid"/>.
    /// </summary>
    public static int? ParseWaitPid(IReadOnlyList<string> args, int ownPid)
    {
        var at = -1;
        for (var i = 1; i < args.Count; i++)
            if (args[i] == WaitPidArgument) { at = i; break; }
        if (at < 0 || at + 1 >= args.Count) return null;
        if (!int.TryParse(args[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return null;
        return pid <= 1 || pid == ownPid ? null : pid;
    }

    /// <summary>
    /// Waits until process <paramref name="pid"/> is gone, at most <paramref name="timeout"/> (the relaunched copy claims
    /// the single-instance name only after the old one released it). Linux only; false when it still ran at the end.
    /// </summary>
    public static bool WaitForExit(int pid, TimeSpan timeout)
    {
        if (!OperatingSystem.IsLinux()) return true;
        var path = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}";
        var until = DateTime.UtcNow + timeout;
        while (Directory.Exists(path))
        {
            if (DateTime.UtcNow >= until) return false;
            Thread.Sleep(50);
        }
        return true;
    }
}
