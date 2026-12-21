using PopGuy.Linux.Core.Capture;

namespace PopGuy.Linux.Tests.Capture;

public sealed class FallbackTargetRulesTests
{
    [Theory]
    [InlineData("xterm", "XTerm", false, "console")]
    [InlineData("gnome-terminal-", "Gnome-terminal", false, "console")]
    [InlineData("someshell-app", "Foo", true, "console")]
    [InlineData("vncviewer", "Vncviewer", false, "remoteDesktop")]
    [InlineData("virt-viewer", "Virt-viewer", false, "remoteDesktop")]
    [InlineData("virt-manager", null, false, "remoteDesktop")]
    [InlineData("qemu-system-riscv64", null, false, "remoteDesktop")]
    [InlineData("teamviewer_desktop", null, false, "remoteDesktop")]
    [InlineData("teamviewer_deskto", null, false, null)]
    [InlineData("foo", "Remmina", false, "remoteDesktop")]
    [InlineData(null, "Foo", false, "unknownProcess")]
    [InlineData("  ", "Foo", false, "unknownProcess")]
    [InlineData("gedit", "Gedit", false, null)]
    public void Unsafe_target_reason_for_plain_apps(string? comm, string? windowClass, bool hasPtyChild, string? expected) =>
        Assert.Equal(expected, FallbackTargetRules.UnsafeTargetReason(windowClass, comm, null, hasPtyChild));

    [Fact]
    public void A_comm_cut_to_15_characters_still_matches_its_full_name()
    {
        // "teamviewer_desktop" is 18 characters: the kernel keeps 15.
        Assert.Equal("remoteDesktop", FallbackTargetRules.UnsafeTargetReason(null, "teamviewer_desk", null));
        Assert.Equal("remoteDesktop", FallbackTargetRules.UnsafeTargetReason(null, "TEAMVIEWER_DESK", null));
    }

    [Theory]
    [InlineData("code", true)]
    [InlineData("Code-Insiders", true)]
    [InlineData("cursor", true)]
    [InlineData("windsurf", true)]
    [InlineData("gedit", false)]
    [InlineData(null, false)]
    public void Editor_hosts_of_integrated_terminals(string? comm, bool expected) =>
        Assert.Equal(expected, FallbackTargetRules.HostsXtermTerminals(comm));

    [Theory]
    [InlineData("xterm.js-terminal", "integratedTerminal")]
    [InlineData("terminal", "integratedTerminal")]
    [InlineData("monaco-editor", null)]
    public void An_editor_whose_focus_is_a_terminal_is_refused(string hint, string? expected) =>
        Assert.Equal(expected, FallbackTargetRules.UnsafeTargetReason("Code", "code", hint));

    [Fact]
    public void A_pty_child_under_an_editor_host_does_not_make_it_a_console() =>
        Assert.Null(FallbackTargetRules.UnsafeTargetReason("Code", "code", "monaco-editor", hasPtyChild: true));

    [Fact]
    public void Terminal_wins_over_other_reasons()
    {
        Assert.Equal("console", FallbackTargetRules.UnsafeTargetReason("XTerm", "xterm", "terminal"));
        Assert.Equal("console", FallbackTargetRules.UnsafeTargetReason("XTerm", null, null));
    }
}
