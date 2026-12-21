using PopGuy.Linux.Core.SystemServices;

namespace PopGuy.Linux.Tests.SystemServices;

public class LaunchPolicyTests
{
    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("smb://host/share")]
    [InlineData("data:text/html,hi")]
    [InlineData("/relative/path")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://exa\u0001mple.com")]
    [InlineData("https://example.com/\n--help")]
    public void RefusedUris(string uri) => Assert.Null(LaunchPolicy.Accept(uri));

    [Theory]
    [InlineData("https://example.com/a?b=1", "https://example.com/a?b=1")]
    [InlineData("http://example.com/", "http://example.com/")]
    [InlineData("mailto:a@b.c", "mailto:a@b.c")]
    [InlineData("HTTPS://EXAMPLE.com/x", "https://example.com/x")]
    public void AcceptedUris(string uri, string expected) => Assert.Equal(expected, LaunchPolicy.Accept(uri));
}
