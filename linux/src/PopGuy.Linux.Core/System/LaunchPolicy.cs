namespace PopGuy.Linux.Core.SystemServices;

/// <summary>
/// Which URIs the app may hand to xdg-open: http, https and mailto only. A file, custom or script scheme from untrusted
/// text must never start a program.
/// </summary>
public static class LaunchPolicy
{
    private static readonly string[] AllowedSchemes = ["http", "https", "mailto"];

    /// <summary>
    /// The absolute URI text to pass as xdg-open's single argument, or null when the URI is refused (empty, whitespace,
    /// control characters, relative, malformed, or a scheme other than http, https and mailto; the scheme is
    /// case-insensitive).
    /// </summary>
    public static string? Accept(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || uri.Any(char.IsControl)) return null;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return null;
        return AllowedSchemes.Contains(parsed.Scheme, StringComparer.OrdinalIgnoreCase) ? parsed.AbsoluteUri : null;
    }
}
