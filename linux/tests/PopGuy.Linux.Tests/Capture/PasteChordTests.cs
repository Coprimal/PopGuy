using PopGuy.Linux.Core.Capture;
using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Tests.Capture;

public class PasteChordTests
{
    public static TheoryData<string> CtrlShiftVTerminals =>
    [
        "gnome-terminal-server", "org.gnome.Terminal", "kgx", "org.gnome.Console", "ptyxis", "org.gnome.Ptyxis",
        "konsole", "org.kde.konsole", "alacritty", "kitty", "wezterm-gui", "org.wezfurlong.wezterm", "tilix",
        "com.gexperts.Tilix", "terminator", "foot", "xfce4-terminal",
        "gnome-console", "ghostty", "com.mitchellh.ghostty", "sakura", "lxterminal", "mate-terminal",
        "qterminal", "terminology", "guake", "yakuake", "contour", "rio", "tabby", "deepin-terminal", "cool-retro-term",
        "io.elementary.terminal", "blackbox",
    ];

    public static TheoryData<string> ShiftInsertTerminals => ["st", "st-256color", "urxvt", "urxvtd", "rxvt", "rxvt-unicode"];

    [Theory]
    [MemberData(nameof(CtrlShiftVTerminals))]
    public void Terminals_ByAppId_MapToCtrlShiftV(string id)
    {
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("", id));
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("", id.ToUpperInvariant()));
        Assert.True(PasteChord.IsTerminal("", id));
    }

    [Theory]
    [MemberData(nameof(CtrlShiftVTerminals))]
    public void Terminals_ByComm_MapToCtrlShiftV(string id)
    {
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve(id, null));
        Assert.True(PasteChord.IsTerminal(id, null));
    }

    [Fact]
    public void Ptyxis_AppId_AnyCase()
    {
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("x", "org.gnome.Ptyxis"));
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("x", "ORG.GNOME.PTYXIS"));
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("x", "org.gnome.ptyxis"));
    }

    [Theory]
    [InlineData("xterm", null)]
    [InlineData("uxterm", null)]
    [InlineData("", "xterm")]
    [InlineData("", "XTerm")]
    [InlineData("", "UXTerm")]
    [InlineData("bash", "xterm\0XTerm")]
    [InlineData("bash", "xterm,XTerm")]
    [InlineData("bash", "xterm XTerm")]
    public void Xterm_MapsToShiftInsert(string comm, string? wmClass)
    {
        Assert.Equal(KeyChord.ShiftInsert, PasteChord.Resolve(comm, wmClass));
        Assert.True(PasteChord.IsTerminal(comm, wmClass));
    }

    [Fact]
    public void WmClass_MatchesInstanceAndClassParts()
    {
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("x", "foo\0Alacritty"));
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("x", "Alacritty,foo"));
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("x", "gnome-terminal-server Gnome-terminal"));
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("x", "gnome-terminal-server\0Gnome-terminal\0"));
    }

    [Fact]
    public void ClassMatch_WorksWhenCommIsUnrelated()
    {
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("python3", "kitty"));
    }

    [Fact]
    public void CommMatch_WorksWhenClassIsUnknown()
    {
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("konsole", "SomethingElse"));
    }

    [Fact]
    public void Comm_TruncatedTo15Chars_StillMatchesGnomeTerminalServer()
    {
        // The kernel truncates comm to 15 chars: "gnome-terminal-server" shows up as "gnome-terminal-".
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("gnome-terminal-", null));
    }

    [Theory]
    [InlineData("firefox", "Navigator\0firefox")]
    [InlineData("code", "code")]
    [InlineData("", "")]
    [InlineData(null, null)]
    [InlineData("gnome-terminal", null)] // not in the table and not a truncated server name
    [InlineData("xterm-like-editor", "Editor")]
    public void Unknown_MapsToCtrlV(string? comm, string? wmClass)
    {
        Assert.Equal(KeyChord.CtrlV, PasteChord.Resolve(comm, wmClass));
        Assert.False(PasteChord.IsTerminal(comm, wmClass));
    }

    [Fact]
    public void RequiresPrimaryToo_OnlyForShiftInsert()
    {
        Assert.True(PasteChord.RequiresPrimaryToo(KeyChord.ShiftInsert));
        Assert.False(PasteChord.RequiresPrimaryToo(KeyChord.CtrlShiftV));
        Assert.False(PasteChord.RequiresPrimaryToo(KeyChord.CtrlV));
    }

    [Fact]
    public void Describe_ReturnsChordAndNeedsPrimary()
    {
        Assert.Equal(new PasteChordInfo(KeyChord.ShiftInsert, true), PasteChord.Describe("xterm", null));
        Assert.Equal(new PasteChordInfo(KeyChord.CtrlShiftV, false), PasteChord.Describe("", "kitty"));
        Assert.Equal(new PasteChordInfo(KeyChord.CtrlV, false), PasteChord.Describe("code", "code"));
    }

    [Fact]
    public void CopyChord_NullForTerminals_CtrlCOtherwise()
    {
        Assert.Null(PasteChord.CopyChord(isTerminal: true));
        Assert.Equal(KeyChord.CtrlC, PasteChord.CopyChord(isTerminal: false));
    }

    [Theory]
    [MemberData(nameof(CtrlShiftVTerminals))]
    public void NoTerminal_EverGetsSyntheticCtrlC(string id)
    {
        Assert.Null(PasteChord.CopyChord(PasteChord.IsTerminal(id, id)));
        Assert.Null(PasteChord.CopyChord(PasteChord.IsTerminal(id, null)));
    }

    [Fact]
    public void Xterm_NeverGetsSyntheticCtrlC()
    {
        Assert.Null(PasteChord.CopyChord(PasteChord.IsTerminal("xterm", "XTerm")));
        Assert.Null(PasteChord.CopyChord(PasteChord.IsTerminal("uxterm", "UXTerm")));
    }

    [Fact]
    public void ResolveNeverReturnsCtrlC()
    {
        foreach (var id in new[] { "xterm", "kitty", "firefox", "", "org.gnome.Ptyxis" })
            Assert.NotEqual(KeyChord.CtrlC, PasteChord.Resolve(id, id));
    }

    [Theory]
    [MemberData(nameof(ShiftInsertTerminals))]
    public void PrimaryPasteTerminals_MapToShiftInsert(string id)
    {
        Assert.Equal(new PasteChordInfo(KeyChord.ShiftInsert, true), PasteChord.Describe(id, null));
        Assert.Equal(new PasteChordInfo(KeyChord.ShiftInsert, true), PasteChord.Describe("", id));
        Assert.True(PasteChord.IsTerminal(id, id));
    }

    [Fact]
    public void UnknownNameWithPtyChild_IsTerminal_CtrlShiftV_NoCopy()
    {
        Assert.True(PasteChord.IsTerminal("mystery-term", "MysteryTerm", hasPtyChild: true));
        Assert.Equal(new PasteChordInfo(KeyChord.CtrlShiftV, false), PasteChord.Describe("mystery-term", "MysteryTerm", hasPtyChild: true));
        Assert.Null(PasteChord.CopyChord(PasteChord.IsTerminal("mystery-term", null, hasPtyChild: true)));
    }

    [Fact]
    public void UnknownNameWithoutPtyChild_IsNotTerminal()
    {
        Assert.False(PasteChord.IsTerminal("mystery-term", "MysteryTerm", hasPtyChild: false));
        Assert.Equal(KeyChord.CtrlV, PasteChord.Resolve("mystery-term", "MysteryTerm"));
    }

    [Fact]
    public void KnownNameWins_OverPtyChild()
    {
        Assert.Equal(KeyChord.ShiftInsert, PasteChord.Resolve("xterm", null, hasPtyChild: true));
        Assert.Equal(KeyChord.CtrlShiftV, PasteChord.Resolve("kitty", null, hasPtyChild: true));
    }
}
