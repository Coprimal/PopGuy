using PopGuy.Linux.Core.SystemServices;

namespace PopGuy.Linux.Tests.SystemServices;

public class AppImageTrustTests
{
    [Fact]
    public void IsUnderAppDir_TrueInside() =>
        Assert.True(AppImageTrust.IsUnderAppDir("/tmp/.mount_PopGuyab/usr/bin/PopGuy", "/tmp/.mount_PopGuyab"));

    [Fact]
    public void IsUnderAppDir_FalseOutside()
    {
        Assert.False(AppImageTrust.IsUnderAppDir("/usr/bin/PopGuy", "/tmp/.mount_PopGuyab"));
        // A sibling that only shares the prefix, and a path that climbs out with "..", are outside.
        Assert.False(AppImageTrust.IsUnderAppDir("/tmp/.mount_PopGuyabc/PopGuy", "/tmp/.mount_PopGuyab"));
        Assert.False(AppImageTrust.IsUnderAppDir("/tmp/.mount_PopGuyab/../evil", "/tmp/.mount_PopGuyab"));
        Assert.False(AppImageTrust.IsUnderAppDir(null, "/tmp/.mount_PopGuyab"));
        Assert.False(AppImageTrust.IsUnderAppDir("/tmp/x/PopGuy", ""));
    }

    [Fact]
    public void IsOwnedRegularFile_FalseForRootOwnedFile()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "statx owner check is Linux-only");
        Assert.False(AppImageTrust.IsOwnedRegularFile("/usr/bin/env"));
    }

    [Fact]
    public void IsOwnedRegularFile_TrueForOwnTempFile()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "statx owner check is Linux-only");
        var path = Path.Combine(Path.GetTempPath(), $"popguy-trust-{Guid.NewGuid():N}");
        File.WriteAllText(path, "x");
        try
        {
            Assert.True(AppImageTrust.IsOwnedRegularFile(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void IsOwnedRegularFile_FalseForSymlinkAndMissingFile()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "statx owner check is Linux-only");
        var dir = Directory.CreateTempSubdirectory("popguy-trust-");
        try
        {
            var target = Path.Combine(dir.FullName, "target");
            var link = Path.Combine(dir.FullName, "link");
            File.WriteAllText(target, "x");
            File.CreateSymbolicLink(link, target);
            Assert.False(AppImageTrust.IsOwnedRegularFile(link));
            Assert.False(AppImageTrust.IsOwnedRegularFile(Path.Combine(dir.FullName, "missing")));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
