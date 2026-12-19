namespace PopGuy.Linux.Core.Session;

/// <summary>The kind of desktop session PopGuy runs in, decided from the environment.</summary>
public enum SessionKind
{
    /// <summary>An X11 session.</summary>
    X11,
    /// <summary>A Wayland session on GNOME.</summary>
    GnomeWayland,
    /// <summary>A Wayland session on any other desktop.</summary>
    OtherWayland,
    /// <summary>No usable graphical session.</summary>
    Unsupported,
}

/// <summary>Detects the <see cref="SessionKind"/> from XDG_SESSION_TYPE, WAYLAND_DISPLAY, XDG_CURRENT_DESKTOP and DISPLAY.</summary>
public static class SessionDetector
{
    /// <summary>Detects from the process environment.</summary>
    public static SessionKind Detect() => Detect(Environment.GetEnvironmentVariable);

    /// <summary>Detects from <paramref name="env"/>, a lookup of environment variables (pure, for tests).</summary>
    public static SessionKind Detect(Func<string, string?> env)
    {
        var sessionType = Get(env, "XDG_SESSION_TYPE")?.ToLowerInvariant();
        var waylandDisplay = Get(env, "WAYLAND_DISPLAY");
        var display = Get(env, "DISPLAY");

        if (sessionType == "x11")
        {
            return SessionKind.X11;
        }
        if (sessionType == "wayland" || waylandDisplay is not null)
        {
            return IsGnome(Get(env, "XDG_CURRENT_DESKTOP")) ? SessionKind.GnomeWayland : SessionKind.OtherWayland;
        }
        if (sessionType is null && display is not null)
        {
            return SessionKind.X11;
        }
        return SessionKind.Unsupported;
    }

    private static string? Get(Func<string, string?> env, string name)
    {
        var value = env(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool IsGnome(string? desktops) =>
        desktops is not null
        && desktops.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(d => d.Contains("GNOME", StringComparison.OrdinalIgnoreCase));
}
