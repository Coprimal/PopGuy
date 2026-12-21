using System.Diagnostics;
using PopGuy.Linux.Core.Update;

namespace PopGuy.Linux.Tests.Update;

// Guards the pure rules of the Linux updater: which update path a copy has, the feed URL, the names of unfinished
// downloads, the .deb's notice and the relaunch argument that makes the new copy wait for the old one.
public sealed class UpdateInstallTests
{
    [Theory]
    [InlineData(true, "/usr/lib/popguy/", InstallKind.AppImage)]
    [InlineData(true, "/tmp/.mount_ab/usr/bin/", InstallKind.AppImage)]
    [InlineData(false, "/usr/lib/popguy/", InstallKind.Deb)]
    [InlineData(false, "/usr/lib/popguy/lib/", InstallKind.Deb)]
    [InlineData(false, "/usr/lib/popguy2/", InstallKind.None)]
    [InlineData(false, "/home/me/publish/", InstallKind.None)]
    [InlineData(false, null, InstallKind.None)]
    public void TheInstallKindFollowsTheTrustedAppImageThenTheDebFolder(bool trusted, string? baseDirectory, InstallKind kind) =>
        Assert.Equal(kind, UpdateInstall.Classify(trusted, baseDirectory));

    [Fact]
    public void TheFeedIsTheReleaseFeedUnlessOverridden()
    {
        Assert.Equal("https://github.com/Coprimal/PopGuy/releases/latest/download/update-feed.json", UpdateInstall.FeedUrl(null));
        Assert.Equal(UpdateInstall.ProductionFeedUrl, UpdateInstall.FeedUrl(""));
        Assert.Equal("http://127.0.0.1:8080/feed.json", UpdateInstall.FeedUrl("http://127.0.0.1:8080/feed.json"));
        Assert.Equal(".sig", UpdateInstall.SignatureSuffix);
    }

    [Fact]
    public void AnUnfinishedDownloadIsRecognizedByItsOwnNameOnly()
    {
        var name = UpdateInstall.NewPartialName();
        Assert.True(UpdateInstall.IsPartialName(name));
        Assert.StartsWith(".PopGuy-update-", name);
        Assert.False(UpdateInstall.IsPartialName("PopGuy.AppImage"));
        Assert.False(UpdateInstall.IsPartialName(".PopGuy-update-short.part"));
        Assert.False(UpdateInstall.IsPartialName(".PopGuy-update-" + new string('G', 32) + ".part"));
        Assert.False(UpdateInstall.IsPartialName(name + "x"));
    }

    [Fact]
    public void TheDebNoticeNamesAptOnlyWhenItsSourceIsOn()
    {
        Assert.Contains("sudo apt update", UpdateInstall.DebNotice("1.9.0", aptEnabled: true));
        var link = UpdateInstall.DebNotice("1.9.0", aptEnabled: false);
        Assert.Contains("https://github.com/Coprimal/PopGuy/releases/latest", link);
        Assert.DoesNotContain("apt", link);
    }

    [Theory]
    [InlineData("PopGuy --wait-pid 4242", 4242)]
    [InlineData("PopGuy --at-login --wait-pid 4242 x", 4242)]
    [InlineData("PopGuy --wait-pid", null)]
    [InlineData("PopGuy --wait-pid abc", null)]
    [InlineData("PopGuy --wait-pid -5", null)]
    [InlineData("PopGuy --wait-pid +5", null)]
    [InlineData("PopGuy --wait-pid 1", null)]
    [InlineData("PopGuy --wait-pid 0", null)]
    [InlineData("PopGuy --wait-pid 99999999999", null)]
    [InlineData("PopGuy --wait-pid 77", null)] // the own pid
    [InlineData("PopGuy", null)]
    [InlineData("--wait-pid 4242", null)] // the program comes first
    public void ThePidToWaitForIsReadDefensively(string commandLine, int? expected) =>
        Assert.Equal(expected, UpdateInstall.ParseWaitPid(commandLine.Split(' '), ownPid: 77));

    [Fact]
    public void WaitingForAGonePidReturnsAtOnce()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Reads /proc.");
        var watch = Stopwatch.StartNew();
        Assert.True(UpdateInstall.WaitForExit(int.MaxValue, TimeSpan.FromSeconds(5)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void WaitingForARunningProcessEndsAtTheTimeout()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Reads /proc.");
        var watch = Stopwatch.StartNew();
        Assert.False(UpdateInstall.WaitForExit(Environment.ProcessId, TimeSpan.FromMilliseconds(300)));
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(250));
    }
}
