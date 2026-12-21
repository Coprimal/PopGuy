using System.Text;
using System.Text.Json.Nodes;
using PopGuy.Core.Composer;

namespace PopGuy.Tests.Core;

// Contract: the Terminal Composer wire protocol (JSON lines shared with the macOS app and CLI) and the CLI's file
// rules. Same behaviors as macos/PopGuyTests/Unit/ComposerProtocolTests.swift; the FIFO case is macOS-only (.NET
// cannot classify a FIFO, and opening one blocks for a writer).
public sealed class ComposerProtocolTests
{
    // ASCII-only, no "/" (Swift's JSON encoder writes "\/"), shared with the macOS tests.
    public static TheoryData<string, ComposerMessage> GoldenLines => new()
    {
        { """{"type":"open","text":"Hello\nworld","fileName":"COMMIT_EDITMSG","mode":"edit"}""",
          new ComposerMessage.Open("Hello\nworld", "COMMIT_EDITMSG", "edit") },
        { """{"type":"done","text":"Fixed \"it\"","submit":true}""", new ComposerMessage.Done("Fixed \"it\"", true) },
        { """{"type":"done","text":"","submit":false}""", new ComposerMessage.Done("", false) },
        { """{"type":"cancel"}""", new ComposerMessage.Cancel() },
        { """{"type":"busy"}""", new ComposerMessage.Busy() },
        { """{"type":"written"}""", new ComposerMessage.Written() },
        { """{"type":"error","reason":"Terminal Composer is off"}""", new ComposerMessage.Error("Terminal Composer is off") },
        { """{"type":"catalog","agent":"codex","items":[{"trigger":"$","name":"cf-plan","description":"Plan a feature"}]}""",
          new ComposerMessage.Catalog("codex", [new CatalogItem("$", "cf-plan", "Plan a feature")]) },
    };

    [Theory]
    [MemberData(nameof(GoldenLines))]
    public void GoldenLinesDecodeAndRoundTripAsOneLine(string golden, ComposerMessage expected)
    {
        // Decoding accepts the line with or without its terminating newline.
        Assert.Equal(expected, ComposerMessage.DecodeLine(Encoding.UTF8.GetBytes(golden)));
        Assert.Equal(expected, ComposerMessage.DecodeLine(Encoding.UTF8.GetBytes(golden + "\n")));

        var line = ComposerMessage.EncodeLine(expected);
        Assert.Equal((byte)'\n', line[^1]);
        Assert.DoesNotContain((byte)'\n', line[..^1]);
        Assert.Equal(expected, ComposerMessage.DecodeLine(line));

        // Same wire keys and values as the golden line (key order is free).
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(golden), JsonNode.Parse(line.AsSpan(0, line.Length - 1))));
    }

    [Fact]
    public void ReadsSwiftEscapesAndWritesNonAsciiUnescaped()
    {
        Assert.Equal(new ComposerMessage.Error("a/b"), ComposerMessage.DecodeLine("""{"type":"error","reason":"a\/b"}"""u8.ToArray()));
        // A "/" catalog item: Swift may escape it as "\/", .NET writes it raw, so this line is decode-only.
        Assert.Equal(new ComposerMessage.Catalog("claude", [new CatalogItem("/", "coding-friend:cf-plan", "Plan")]),
            ComposerMessage.DecodeLine("""{"type":"catalog","agent":"claude","items":[{"trigger":"/","name":"coding-friend:cf-plan","description":"Plan"}]}"""u8.ToArray()));

        // The relaxed encoder keeps non-ASCII BMP text as UTF-8 (not "\uXXXX"), so lines stay close to the text's
        // size; an emoji is still written as an escaped surrogate pair, which decodes back.
        var message = new ComposerMessage.Done("Café 🎉", false);
        var line = ComposerMessage.EncodeLine(message);
        Assert.Contains("Café", Encoding.UTF8.GetString(line));
        Assert.Equal(message, ComposerMessage.DecodeLine(line));
    }

    [Fact]
    public void UnknownTypeAndOversizedLinesAndTextAreRejected()
    {
        var unknown = Assert.Throws<ComposerProtocolException>(
            () => ComposerMessage.DecodeLine("""{"type":"save","text":"x"}"""u8.ToArray()));
        Assert.Equal(ComposerProtocolError.Malformed, unknown.Error);

        var longLine = Enumerable.Repeat((byte)'a', ComposerMessage.MaxLineBytes + 1).ToArray();
        Assert.Equal(ComposerProtocolError.LineTooLarge,
            Assert.Throws<ComposerProtocolException>(() => ComposerMessage.DecodeLine(longLine)).Error);

        var bigText = new string('a', ComposerMessage.MaxTextBytes + 1);
        Assert.Equal(ComposerProtocolError.TextTooLarge,
            Assert.Throws<ComposerProtocolException>(() => ComposerMessage.EncodeLine(new ComposerMessage.Done(bigText, false))).Error);
        var bigLine = Encoding.UTF8.GetBytes("{\"type\":\"done\",\"submit\":false,\"text\":\"" + bigText + "\"}");
        Assert.Equal(ComposerProtocolError.TextTooLarge,
            Assert.Throws<ComposerProtocolException>(() => ComposerMessage.DecodeLine(bigLine)).Error);
    }

    [Fact]
    public void CatalogsBreakingTheCapsAreRejected()
    {
        var tooMany = new ComposerMessage.Catalog("codex",
            Enumerable.Range(0, ComposerMessage.MaxCatalogItems + 1).Select(i => new CatalogItem("$", $"skill-{i}", "")).ToArray());
        Assert.Equal(ComposerProtocolError.InvalidCatalog,
            Assert.Throws<ComposerProtocolException>(() => ComposerMessage.EncodeLine(tooMany)).Error);

        var spacedName = """{"type":"catalog","agent":"claude","items":[{"trigger":"/","name":"cf plan","description":"Plan"}]}"""u8.ToArray();
        Assert.Equal(ComposerProtocolError.InvalidCatalog,
            Assert.Throws<ComposerProtocolException>(() => ComposerMessage.DecodeLine(spacedName)).Error);
    }

    [Fact]
    public void DirectoriesOversizedAndNonUtf8FilesAreRefused()
    {
        var dir = MakeTempDir();
        try
        {
            Assert.Equal(ComposerFileError.NotRegularFile, ReadError(dir));

            var big = Path.Combine(dir, "big.txt");
            File.WriteAllBytes(big, Enumerable.Repeat((byte)'a', ComposerFileRules.MaxFileBytes + 1).ToArray());
            Assert.Equal(ComposerFileError.TooLarge, ReadError(big));

            var binary = Path.Combine(dir, "binary.txt");
            File.WriteAllBytes(binary, [0x41, 0xFF, 0xFE, 0x42]);
            Assert.Equal(ComposerFileError.InvalidUtf8, ReadError(binary));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void LfAndCrLfFilesRoundTripWithTheirTrailingNewlineAndAMissingFileIsEmpty()
    {
        var dir = MakeTempDir();
        try
        {
            var lf = Path.Combine(dir, "lf.md");
            File.WriteAllText(lf, "one\ntwo\n");
            var lfInfo = ComposerFileRules.Read(lf);
            Assert.Equal(new ComposerFileContent("one\ntwo", true, ComposerLineEnding.Lf), lfInfo);
            ComposerFileRules.Write("one\nthree", lf, lfInfo);
            Assert.Equal("one\nthree\n"u8.ToArray(), File.ReadAllBytes(lf));

            var crlf = Path.Combine(dir, "crlf.md");
            File.WriteAllText(crlf, "one\r\ntwo\r\n");
            var crlfInfo = ComposerFileRules.Read(crlf);
            Assert.Equal(new ComposerFileContent("one\ntwo", true, ComposerLineEnding.CrLf), crlfInfo);
            ComposerFileRules.Write("one\nthree", crlf, crlfInfo);
            Assert.Equal("one\r\nthree\r\n"u8.ToArray(), File.ReadAllBytes(crlf));

            // No trailing newline in the original: none is added on write.
            var bare = Path.Combine(dir, "bare.md");
            File.WriteAllText(bare, "one");
            var bareInfo = ComposerFileRules.Read(bare);
            Assert.False(bareInfo.HadTrailingNewline);
            ComposerFileRules.Write("two", bare, bareInfo);
            Assert.Equal("two"u8.ToArray(), File.ReadAllBytes(bare));

            Assert.Equal(new ComposerFileContent("", false, ComposerLineEnding.Lf),
                ComposerFileRules.Read(Path.Combine(dir, "missing.md")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void EndpointDirectoryIsCreatedPrivate()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux only");
        var runtime = MakeTempDir();
        try
        {
            var path = ComposerEndpoint.PreparePath(runtime);
            Assert.Equal(Path.Combine(runtime, "popguy", "composer.sock"), path);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.Combine(runtime, "popguy")));
            Assert.Equal(path, ComposerEndpoint.PreparePath(runtime));
        }
        finally { Directory.Delete(runtime, recursive: true); }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void EndpointRefusesSymlinkedWideAndMissingRuntimeDirectories()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux only");
        var runtime = MakeTempDir();
        try
        {
            var elsewhere = Directory.CreateDirectory(Path.Combine(runtime, "elsewhere"));
            elsewhere.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateSymbolicLink(Path.Combine(runtime, "popguy"), elsewhere.FullName);
            Assert.Equal(ComposerEndpointError.DirectoryIsSymlink,
                Assert.Throws<ComposerEndpointException>(() => ComposerEndpoint.PreparePath(runtime)).Error);

            File.Delete(Path.Combine(runtime, "popguy"));
            var wide = Directory.CreateDirectory(Path.Combine(runtime, "popguy"));
            wide.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
            Assert.Equal(ComposerEndpointError.ModeTooWide,
                Assert.Throws<ComposerEndpointException>(() => ComposerEndpoint.PreparePath(runtime)).Error);

            Assert.Equal(ComposerEndpointError.NoRuntimeDirectory,
                Assert.Throws<ComposerEndpointException>(() => ComposerEndpoint.PreparePath(null)).Error);
            Assert.Equal(ComposerEndpointError.NoRuntimeDirectory,
                Assert.Throws<ComposerEndpointException>(() => ComposerEndpoint.PreparePath("relative/dir")).Error);
        }
        finally { Directory.Delete(runtime, recursive: true); }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void EndpointPeerCheckAcceptsTheSameUser()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux only");
        var runtime = MakeTempDir();
        try
        {
            var path = ComposerEndpoint.PreparePath(runtime);
            var endPoint = new System.Net.Sockets.UnixDomainSocketEndPoint(path);
            using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            listener.Bind(endPoint);
            listener.Listen(1);
            using var client = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            client.Connect(endPoint);
            using var accepted = listener.Accept();
            Assert.True(ComposerEndpoint.PeerIsSameUser(accepted));
        }
        finally { Directory.Delete(runtime, recursive: true); }
    }

    private static ComposerFileError ReadError(string path) =>
        Assert.Throws<ComposerFileException>(() => ComposerFileRules.Read(path)).Error;

    private static string MakeTempDir() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ComposerProtocolTests-" + Guid.NewGuid())).FullName;
}
