using PopGuy.Linux.Core.SystemServices;

namespace PopGuy.Linux.Tests.SystemServices;

public sealed class DesktopEntriesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("popguy-desktop-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private DesktopEntries Load(params (string File, string Content)[] files)
    {
        foreach (var (file, content) in files) File.WriteAllText(Path.Combine(_dir, file), content);
        return DesktopEntries.Load([_dir]);
    }

    [Fact]
    public void Parse_ReadsTheFieldsOfTheDesktopEntryGroup()
    {
        var entry = DesktopEntries.Parse("app", "[Desktop Entry]\nType=Application\nName=Files\nIcon=folder\nStartupWMClass=Nautilus\nExec=nautilus %U\n");
        Assert.NotNull(entry);
        Assert.Equal(("app", "Files", "folder", "Nautilus", "nautilus", false),
            (entry.FileId, entry.Name, entry.Icon, entry.StartupWmClass, entry.ExecProgram, entry.NoDisplay));
    }

    [Fact]
    public void Parse_IgnoresLocalizedKeysAndOtherGroups()
    {
        var entry = DesktopEntries.Parse("app",
            "[Desktop Entry]\nName[de]=Dateien\nType=Application\nName=Files\n[Desktop Action new]\nName=New window\nIcon=other\n");
        Assert.NotNull(entry);
        Assert.Equal("Files", entry.Name);
        Assert.Null(entry.Icon);
    }

    [Fact]
    public void Parse_UnescapesStrings() =>
        Assert.Equal("a b\\c\td\n", DesktopEntries.Parse("app", "[Desktop Entry]\nType=Application\nName=a\\sb\\\\c\\td\\n\n")!.Name);

    [Fact]
    public void Parse_ReadsNoDisplay() =>
        Assert.True(DesktopEntries.Parse("app", "[Desktop Entry]\nType=Application\nName=Helper\nNoDisplay=true\n")!.NoDisplay);

    [Theory]
    [InlineData("[Desktop Entry]\nType=Link\nName=Site\n")]
    [InlineData("[Desktop Entry]\nType=Application\nName=Gone\nHidden=true\n")]
    [InlineData("[Desktop Entry]\nType=Application\n")]
    [InlineData("Type=Application\nName=No group\n")]
    [InlineData("\0\0 garbage [[[ ===")]
    [InlineData("")]
    public void Parse_ReturnsNullForNonApplicationsAndMalformedContent(string content) =>
        Assert.Null(DesktopEntries.Parse("app", content));

    [Fact]
    public void Find_MatchesStartupWmClassIgnoringCase()
    {
        var entries = Load(("firefox.desktop", "[Desktop Entry]\nType=Application\nName=Firefox\nStartupWMClass=Navigator\nExec=firefox %u\n"));
        Assert.Equal("Firefox", entries.Find("navigator")!.Name);
    }

    [Theory]
    [InlineData("env GDK_BACKEND=x11 MOZ_ENABLE=1 /opt/myapp/bin/myapp %U", "myapp")]
    [InlineData("env MOZ_ENABLE=1 \"/opt/My App/bin/myapp\" --new-window %u", "myapp")]
    [InlineData("MOZ_ENABLE=1 /usr/bin/myapp", "myapp")]
    [InlineData("/usr/bin/myapp %F", "myapp")]
    public void Find_MatchesTheExecProgramBaseName(string exec, string process)
    {
        var entries = Load(("x.desktop", $"[Desktop Entry]\nType=Application\nName=My App\nExec={exec}\n"));
        Assert.Equal("My App", entries.Find(process)!.Name);
    }

    [Fact]
    public void Find_FallsBackToTheFileBaseName()
    {
        var entries = Load(("org.gnome.Calculator.desktop", "[Desktop Entry]\nType=Application\nName=Calculator\nExec=flatpak run org.gnome.Calculator\n"));
        Assert.Equal("Calculator", entries.Find("org.gnome.Calculator")!.Name);
        Assert.Equal("Calculator", entries.Find("calculator")!.Name);
        Assert.Null(entries.Find("other"));
    }

    [Fact]
    public void Find_MatchesAServerProcessOfTheExecProgram()
    {
        var entries = Load(("org.gnome.Terminal.desktop", "[Desktop Entry]\nType=Application\nName=Terminal\nExec=gnome-terminal\n"));
        Assert.Equal("Terminal", entries.Find("gnome-terminal-server")!.Name);
        Assert.Null(entries.Find("gnome-terminals"));
        Assert.Null(entries.Find("gnome"));
    }

    [Fact]
    public void Find_PrefersTheWmClassOverTheExecName()
    {
        var entries = Load(
            ("a.desktop", "[Desktop Entry]\nType=Application\nName=A\nExec=tool\n"),
            ("b.desktop", "[Desktop Entry]\nType=Application\nName=B\nExec=other\nStartupWMClass=tool\n"));
        Assert.Equal("B", entries.Find("tool")!.Name);
    }

    [Fact]
    public void Load_SkipsAMalformedFileWithoutThrowing()
    {
        var entries = Load(("bad.desktop", "\0\u0001 [[ no entry"), ("good.desktop", "[Desktop Entry]\nType=Application\nName=Good\n"));
        Assert.Equal(["Good"], entries.All.Select(e => e.Name));
    }

    [Fact]
    public void Load_ReadsAtMost64KiBOfAFile()
    {
        var content = "[Desktop Entry]\nType=Application\nName=Big\n#" + new string('x', 100 * 1024) + "\nIcon=late\n";
        var entry = Load(("big.desktop", content)).All.Single();
        Assert.Equal("Big", entry.Name);
        Assert.Null(entry.Icon);
    }

    [Fact]
    public void Load_AnEarlierDirectoryHidesALaterFileWithTheSameId()
    {
        var second = Directory.CreateTempSubdirectory("popguy-desktop-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(_dir, "a.desktop"), "[Desktop Entry]\nType=Application\nName=First\n");
            File.WriteAllText(Path.Combine(second, "a.desktop"), "[Desktop Entry]\nType=Application\nName=Second\n");
            Assert.Equal(["First"], DesktopEntries.Load([_dir, second, Path.Combine(_dir, "missing")]).All.Select(e => e.Name));
        }
        finally
        {
            Directory.Delete(second, true);
        }
    }

    [Fact]
    public void DefaultDirectories_FollowTheXdgVariablesAndAddTheExportDirectories()
    {
        var withVars = DesktopEntries.DefaultDirectories(k => k == "XDG_DATA_HOME" ? "/d/home" : k == "XDG_DATA_DIRS" ? "/d/one:/d/two" : null, "/h");
        Assert.Equal(["/d/home/applications", "/d/one/applications", "/d/two/applications"], withVars.Take(3));
        Assert.Contains("/var/lib/snapd/desktop/applications", withVars);
        var defaults = DesktopEntries.DefaultDirectories(_ => null, "/h");
        Assert.Equal(["/h/.local/share/applications", "/usr/local/share/applications", "/usr/share/applications"], defaults.Take(3));
        Assert.Contains("/var/lib/flatpak/exports/share/applications", defaults);
        Assert.Contains("/h/.local/share/flatpak/exports/share/applications", defaults);
    }
}
