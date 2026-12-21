using PopGuy.Core;

namespace PopGuy.Tests.Core;

[CollectionDefinition("AppPathsEnvironment", DisableParallelization = true)]
public sealed class AppPathsEnvironmentCollection;

[Collection("AppPathsEnvironment")]
public class AppPathsTests
{
    [Fact]
    public void DataRoot_places_data_and_cache_under_one_root()
    {
        var paths = AppPaths.Resolve("root");

        Assert.Equal(Path.Combine("root", "Data"), paths.DataDirectory);
        Assert.Equal(Path.Combine("root", "Cache"), paths.CacheDirectory);
    }

    [Fact]
    public void Linux_paths_follow_the_XDG_directories()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "XDG layout is Linux only.");
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/tmp/popguy-xdg/config");
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", "/tmp/popguy-xdg/data");

            var paths = AppPaths.Resolve(null);

            Assert.Equal("/tmp/popguy-xdg/config/PopGuy", paths.DataDirectory);
            Assert.Equal("/tmp/popguy-xdg/data/PopGuy", paths.CacheDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", config);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", data);
        }
    }
}
