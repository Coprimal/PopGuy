namespace PopGuy.Core.Diagnostics;

/// <summary>
/// The metadata shown at the top of a diagnostics export and in a prefilled GitHub issue (macOS: SystemInfo.swift).
/// Holds names, versions and counts only: never key values, custom action titles, base URLs or any user text.
/// </summary>
public sealed record SystemInfo
{
    /// <summary>One built-in action: its provider display name (e.g. "Anthropic") and model, and whether it is on.</summary>
    public sealed record ActionLine(string Name, string Provider, string Model, bool Enabled);

    public required string AppVersion { get; init; }

    public required string Build { get; init; }

    /// <summary>OS name and version, e.g. "Windows 11 10.0.26100".</summary>
    public required string PlatformLine { get; init; }

    /// <summary>CPU architecture, e.g. "Arm64".</summary>
    public required string Arch { get; init; }

    public required string Locale { get; init; }

    /// <summary>The platform's permissions line; on Windows "Elevated: yes" or "Elevated: no".</summary>
    public required string PermissionsLine { get; init; }

    public required IReadOnlyList<ActionLine> Actions { get; init; }

    /// <summary>Follow-up provider display name; null when none is set.</summary>
    public string? FollowUpProvider { get; init; }

    /// <summary>Display names of the providers that have a saved key. Never key values.</summary>
    public required IReadOnlyList<string> KeyedProviders { get; init; }

    /// <summary>Number of custom actions (count only, never their titles).</summary>
    public int CustomActionCount { get; init; }
}
