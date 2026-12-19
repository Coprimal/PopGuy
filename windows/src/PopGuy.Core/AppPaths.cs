namespace PopGuy.Core;

/// <summary>
/// Where PopGuy keeps its files. On Windows: settings and history in <see cref="DataDirectory"/>
/// (<c>%APPDATA%\PopGuy</c>), caches and models in <see cref="CacheDirectory"/> (<c>%LOCALAPPDATA%\PopGuyData</c>,
/// outside Velopack's <c>%LOCALAPPDATA%\PopGuy</c>). On Linux: <c>$XDG_CONFIG_HOME/PopGuy</c> (default
/// <c>~/.config/PopGuy</c>) and <c>$XDG_DATA_HOME/PopGuy</c> (default <c>~/.local/share/PopGuy</c>). The <c>POPGUY_DATA_ROOT</c> variable moves both under one root, as
/// <c>&lt;root&gt;\Data</c> and <c>&lt;root&gt;\Cache</c> (tests and QA). Nothing is created here.
/// </summary>
public sealed record AppPaths(string DataDirectory, string CacheDirectory)
{
    public const string DataRootVariable = "POPGUY_DATA_ROOT";

    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public string HistoryFile => Path.Combine(DataDirectory, "history.json");

    /// <summary>The emoji picker's usage history (Frequently Used), kept out of settings.json.</summary>
    public string EmojiUsageFile => Path.Combine(DataDirectory, "emoji-usage.json");

    public static AppPaths Resolve() => Resolve(Environment.GetEnvironmentVariable(DataRootVariable));

    /// <summary>The paths under <paramref name="dataRoot"/>, or the per-user folders when it is null or empty.</summary>
    public static AppPaths Resolve(string? dataRoot) => string.IsNullOrEmpty(dataRoot)
        ? new(
            Path.Combine(SpecialFolder(Environment.SpecialFolder.ApplicationData), "PopGuy"),
            Path.Combine(
                SpecialFolder(Environment.SpecialFolder.LocalApplicationData),
                OperatingSystem.IsLinux() ? "PopGuy" : "PopGuyData"))
        : new(Path.Combine(dataRoot, "Data"), Path.Combine(dataRoot, "Cache"));

    // On Linux GetFolderPath returns "" for a folder that does not exist yet (a fresh ~/.config), which would turn the
    // path relative; DoNotVerify returns the XDG path without creating it. Windows and macOS keep the default call.
    private static string SpecialFolder(Environment.SpecialFolder folder) => OperatingSystem.IsLinux()
        ? Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify)
        : Environment.GetFolderPath(folder);
}
