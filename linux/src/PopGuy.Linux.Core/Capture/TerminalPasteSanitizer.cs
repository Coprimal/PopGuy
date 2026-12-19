using System.Text;

namespace PopGuy.Linux.Core.Capture;

/// <summary>
/// Makes text safe to paste into a terminal ("pastejacking"): a terminal runs a pasted newline as Enter, and an ESC can end
/// a bracketed paste early (ESC[201~) so the rest is typed as commands. Pure.
/// </summary>
public static class TerminalPasteSanitizer
{
    /// <summary>
    /// Drops every C0 control character (ESC included) and C1 control character and DEL, except TAB; CR and LF (any run,
    /// mixed) become one space. Everything else, Unicode text and emoji included, is kept unchanged.
    /// </summary>
    public static string Sanitize(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = new StringBuilder(text.Length);
        var pendingBreak = false;
        foreach (var c in text)
        {
            if (c is '\r' or '\n')
            {
                pendingBreak = true;
                continue;
            }
            if (c != '\t' && (c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0x9F))) continue;
            if (pendingBreak && result.Length > 0 && result[^1] != ' ') result.Append(' ');
            pendingBreak = false;
            result.Append(c);
        }
        return result.ToString();
    }
}
