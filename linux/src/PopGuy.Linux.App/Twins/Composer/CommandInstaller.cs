namespace PopGuy.Composer;

internal enum CommandInstallStatus
{
    NotInstalled,
    Installed,
}

// Linux twin of windows/src/PopGuy.App/Composer/CommandInstaller.cs (user PATH in the registry: Windows-only).
// Same public API. LINUX-STUB: 16.3 (the ~/.local/bin link replaces this body).
internal static class CommandInstaller
{
    /// <summary>The folder with popguy-edit: the "bin" folder next to the running binary.</summary>
    public static string Entry { get; } = Path.Combine(AppContext.BaseDirectory, "bin");

    public static CommandInstallStatus Status => CommandInstallStatus.NotInstalled;

    /// <summary>Not installed yet: false.</summary>
    public static bool Install() => false;

    /// <summary>Nothing of ours is installed: it is gone, true.</summary>
    public static bool Remove() => true;

    /// <summary>Tells other processes that the user environment changed: nothing to tell yet.</summary>
    internal static void BroadcastEnvironmentChange()
    {
    }
}
