using System.Globalization;

namespace PopGuy.Linux.Core.Ocr;

/// <summary>
/// Parses the TSV that <c>tesseract ... tsv</c> prints (level, page, block, par, line, word, left, top, width, height,
/// conf, text) into plain text. Pure. UNTRUSTED DATA: the text is never logged.
/// </summary>
public static class TesseractTsv
{
    private const int WordLevel = 5;

    /// <summary>
    /// The words (level 5, conf not -1, non-blank) of one block/paragraph/line joined with spaces, the lines ordered by
    /// their bottom edge then left edge (the Windows and macOS order) and joined with "\n", trimmed. Empty when no words.
    /// </summary>
    public static string Parse(string tsv)
    {
        var lines = new Dictionary<(int Block, int Par, int Line), LineAcc>();
        foreach (var row in tsv.Split('\n'))
        {
            var cols = row.TrimEnd('\r').Split('\t');
            if (cols.Length < 12 || !int.TryParse(cols[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var level) || level != WordLevel)
                continue;
            if (!double.TryParse(cols[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var conf) || conf < 0) continue;
            var text = string.Join('\t', cols[11..]).Trim();
            if (text.Length == 0) continue;
            if (!TryInt(cols[2], out var block) || !TryInt(cols[3], out var par) || !TryInt(cols[4], out var line)
                || !TryInt(cols[6], out var left) || !TryInt(cols[7], out var top) || !TryInt(cols[9], out var height)) continue;
            var key = (block, par, line);
            if (!lines.TryGetValue(key, out var acc)) lines[key] = acc = new LineAcc(left, top + height);
            acc.Words.Add(text);
            acc.Left = Math.Min(acc.Left, left);
            acc.Bottom = Math.Max(acc.Bottom, top + height);
        }
        return string.Join('\n', lines.Values.OrderBy(l => l.Bottom).ThenBy(l => l.Left).Select(l => string.Join(' ', l.Words))).Trim();
    }

    private static bool TryInt(string s, out int value) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private sealed class LineAcc(int left, int bottom)
    {
        public int Left = left;
        public int Bottom = bottom;
        public List<string> Words { get; } = [];
    }
}
