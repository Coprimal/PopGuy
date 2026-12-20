using System.Text;

namespace PopGuy.Linux.Core.SystemServices;

/// <summary>
/// Encodes an executable path as the value of a .desktop file's <c>Exec=</c> key (Desktop Entry Specification). The path
/// is always double-quoted; inside the quotes <c>"</c>, <c>`</c>, <c>$</c> and <c>\</c> take a backslash (Exec quoting),
/// a literal <c>%</c> is written <c>%%</c> (field codes), and the file's string escaping then doubles every backslash,
/// so the file holds <c>\\"</c>, <c>\\`</c>, <c>\\$</c> and <c>\\\\</c>. Shared by the single-instance registration and
/// the autostart entry.
/// </summary>
public static class DesktopExec
{
    /// <exception cref="ArgumentException">The path is empty or holds a control character (it cannot sit in one line).</exception>
    public static string Quote(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Any(char.IsControl))
            throw new ArgumentException("The path is empty or holds a control character.", nameof(path));
        var sb = new StringBuilder(path.Length + 8).Append('"');
        foreach (var c in path)
        {
            switch (c)
            {
                case '%':
                    sb.Append("%%");
                    break;
                case '"' or '`' or '$' or '\\':
                    // Exec quoting (one backslash), then string escaping (every backslash doubled).
                    sb.Append("\\\\").Append(c == '\\' ? "\\\\" : c.ToString());
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
