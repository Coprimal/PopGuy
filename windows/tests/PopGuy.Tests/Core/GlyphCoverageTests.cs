using System.Globalization;
using System.Text.RegularExpressions;

namespace PopGuy.Tests.Core;

// Contract: every icon-font code point the app draws (U+E000–U+F8FF in windows/src, as a C# \u escape, a XAML &#x
// entity or a raw character) exists in both Segoe Fluent Icons and Segoe MDL2 Assets. A PC without Segoe Fluent Icons
// (Windows 10) draws the icons with MDL2, and a code point missing there shows as an empty box.
public sealed partial class GlyphCoverageTests
{
    private const int FirstPrivateUse = 0xE000;
    private const int LastPrivateUse = 0xF8FF;

    [GeneratedRegex(@"\\u([0-9A-Fa-f]{4})")]
    private static partial Regex Escape();

    [GeneratedRegex(@"&#x([0-9A-Fa-f]+);", RegexOptions.IgnoreCase)]
    private static partial Regex Entity();

    [Fact]
    public void EveryGlyphExistsInMdl2AndFluent()
    {
        var known = KnownCodePoints();
        var used = UsedCodePoints();
        Assert.NotEmpty(known);
        Assert.NotEmpty(used);

        var missing = used.Where(u => !known.Contains(u.CodePoint))
            .Select(u => $"{u.Location} U+{u.CodePoint:X4}").Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "Not in Segoe MDL2 Assets (glyphs-mdl2-and-fluent.txt):\n" + string.Join("\n", missing));
    }

    /// <summary>The fixture's code points: one "XXXX Name" per line, "#" lines are comments.</summary>
    private static HashSet<int> KnownCodePoints()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "glyphs-mdl2-and-fluent.txt");
        return File.ReadLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => int.Parse(l.Split(' ')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToHashSet();
    }

    private static List<(string Location, int CodePoint)> UsedCodePoints()
    {
        var src = SourceRoot();
        var used = new List<(string, int)>();
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, file);
            var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(s => s is "obj" or "bin")) continue;
            if (!file.EndsWith(".cs", StringComparison.Ordinal) && !file.EndsWith(".xaml", StringComparison.Ordinal)) continue;

            var lineNumber = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNumber++;
                var location = $"{relative.Replace('\\', '/')}:{lineNumber}";
                var codePoints = Escape().Matches(line).Concat(Entity().Matches(line))
                    .Select(m => int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                    .Concat(line.Select(c => (int)c));
                used.AddRange(codePoints.Where(cp => cp is >= FirstPrivateUse and <= LastPrivateUse).Select(cp => (location, cp)));
            }
        }
        return used;
    }

    /// <summary>windows/src in the source tree (the repo on the Mac, C:\Build\PopGuy\src in the Windows VM).</summary>
    private static string SourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "windows", "PopGuy.slnx")))
                return Path.Combine(dir.FullName, "windows", "src");
        }
        throw new DirectoryNotFoundException("Repository root (windows/PopGuy.slnx) not found.");
    }
}
