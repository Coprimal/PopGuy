namespace PopGuy.Linux.Core.Composer;

/// <summary>
/// POSIX shell quoting for a value that is written into a script or an rc file: the whole string goes inside single
/// quotes, where the shell expands nothing, and each single quote inside it is written as a closed quote, an escaped
/// quote and a reopened quote. A NUL cannot be carried by any shell word, so it is refused.
/// </summary>
public static class ShellQuote
{
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0')) throw new ArgumentException("A shell word cannot contain NUL.", nameof(value));
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }
}
