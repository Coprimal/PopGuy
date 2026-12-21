using PopGuy.Linux.Core.Update;

namespace PopGuy.Linux.Tests.Update;

// Guards the update dialog's choice for the .deb: the app tells the apt source the package installs from one the user
// turned off or removed.
public sealed class AptSourceTests
{
    private const string Source = """
        Types: deb
        URIs: https://apt.coprimal.dev/popguy
        Suites: stable
        Components: main
        Signed-By: /usr/share/keyrings/coprimal-popguy.gpg
        """;

    [Theory]
    [InlineData(Source + "\n", true)]
    [InlineData("# managed\n" + Source + "\n", true)]
    [InlineData("types: DEB\nuris: https://APT.coprimal.dev/popguy\n", true)]
    [InlineData("Types: deb-src\nURIs: https://apt.coprimal.dev/popguy\n", false)]
    [InlineData("Types: deb\nURIs: https://example.org/other\n", false)]
    [InlineData(Source + "\nEnabled: no\n", false)]
    [InlineData(Source + "\nEnabled: false\n", false)]
    [InlineData(Source + "\nEnabled: yes\n", true)]
    [InlineData("Types: deb\nURIs: https://example.org/other\n\n" + Source + "\n", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TheAppTellsAnEnabledAptSourceFromOthers(string? text, bool enabled) =>
        Assert.Equal(enabled, AptSource.IsEnabled(text));

    [Fact]
    public void AMissingSourcesFileIsNotEnabled()
    {
        Assert.Equal("/etc/apt/sources.list.d/popguy.sources", AptSource.SourcesPath);
        Assert.False(AptSource.IsEnabledAt(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void ASourcesFileIsReadFromThePassedPath()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(path, Source + "\n");
            Assert.True(AptSource.IsEnabledAt(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
