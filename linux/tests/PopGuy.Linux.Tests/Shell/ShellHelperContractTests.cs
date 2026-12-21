using System.Text;
using PopGuy.Linux.Core.Shell;

namespace PopGuy.Linux.Tests.Shell;

// Guards the wire contract with the GNOME Shell helper extension. Every line from either side is untrusted input:
// decoding never throws, the helper key allowlist is exactly three chords, and an oversize line never reaches a decoder.
public sealed class ShellHelperContractTests
{
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private static ShellHelperMessage Parse(string line) => ShellHelperContract.Parse(B(line));

    private static ShellRequestParse ParseRequest(string line) => ShellHelperContract.ParseRequest(B(line));

    [Theory]
    [InlineData(ShellKey.CtrlC, "ctrl+c")]
    [InlineData(ShellKey.CtrlV, "ctrl+v")]
    [InlineData(ShellKey.CtrlShiftV, "ctrl+shift+v")]
    public void TheThreeAllowedKeysEncodeAndRoundTrip(ShellKey key, string name)
    {
        var line = ShellHelperContract.Request(7, key);
        Assert.Equal($$"""{"id":7,"method":"SendKeys","key":"{{name}}"}""" + "\n", line);
        var parsed = Assert.IsType<ShellRequest>(ParseRequest(line));
        Assert.Equal(new ShellRequest(7, ShellHelperMethod.SendKeys, key), parsed);
    }

    [Fact]
    public void TheKeyEnumHasExactlyThreeValues() =>
        Assert.Equal(["CtrlC", "CtrlShiftV", "CtrlV"], Enum.GetNames<ShellKey>().Order().ToArray());

    [Theory]
    [InlineData("return")]
    [InlineData("Return")]
    [InlineData("ctrl+x")]
    [InlineData("ctrl+a")]
    [InlineData("alt+tab")]
    [InlineData("")]
    [InlineData("Ctrl+C")]
    [InlineData("CTRL+SHIFT+V")]
    [InlineData("ctrl+shift+c")]
    [InlineData("ctrl+c ")]
    [InlineData(" ctrl+c")]
    [InlineData("ctrl+shift+v+x")]
    [InlineData("shift+ctrl+v")]
    public void AChordOutsideTheThreeIsNeverAccepted(string name)
    {
        Assert.False(ShellHelperContract.TryParseKey(name, out _));
        var rejected = Assert.IsType<ShellRequestRejected>(ParseRequest($$"""{"id":1,"method":"SendKeys","key":{{System.Text.Json.JsonSerializer.Serialize(name)}}}"""));
        Assert.Equal(ShellHelperError.KeyNotAllowed, rejected.Error);
        Assert.Equal(1L, rejected.Id);
    }

    [Theory]
    [InlineData("""{"id":1,"method":"SendKeys"}""")]
    [InlineData("""{"id":1,"method":"SendKeys","key":null}""")]
    [InlineData("""{"id":1,"method":"SendKeys","key":3}""")]
    [InlineData("""{"id":1,"method":"SendKeys","key":["ctrl+c"]}""")]
    [InlineData("""{"id":1,"method":"SendKeys","key":"ctrl+c\r\n"}""")]
    [InlineData("""{"id":1,"method":"SendKeys","key":"ctrl+c\n"}""")]
    public void AMissingOrNonStringOrCrlfTerminatedKeyIsRejected(string line)
    {
        var rejected = Assert.IsType<ShellRequestRejected>(ParseRequest(line));
        Assert.Equal(ShellHelperError.KeyNotAllowed, rejected.Error);
    }

    [Fact]
    public void TextAndOtherFieldsNeverSurviveIntoARequest()
    {
        var req = Assert.IsType<ShellRequest>(ParseRequest("""{"id":2,"method":"SendKeys","key":"ctrl+v","text":"rm -rf"}"""));
        Assert.Equal(new ShellRequest(2, ShellHelperMethod.SendKeys, ShellKey.CtrlV), req);
    }

    [Fact]
    public void KeylessRequestsEncodeAndDecode()
    {
        Assert.Equal("""{"id":1,"method":"GetPointer"}""" + "\n", ShellHelperContract.Request(1, ShellHelperMethod.GetPointer));
        Assert.Equal("""{"id":2,"method":"GetFocusedWindow"}""" + "\n", ShellHelperContract.Request(2, ShellHelperMethod.GetFocusedWindow));
        Assert.Equal("""{"id":3,"method":"ReadPrimary"}""" + "\n", ShellHelperContract.Request(3, ShellHelperMethod.ReadPrimary));
        Assert.Equal(new ShellRequest(3, ShellHelperMethod.ReadPrimary, null),
            ParseRequest("""{"id":3,"method":"ReadPrimary"}"""));
    }

    [Fact]
    public void RequestRejectsSendKeysWithoutAKey() =>
        Assert.Throws<ArgumentException>(() => ShellHelperContract.Request(1, ShellHelperMethod.SendKeys));

    [Theory]
    [InlineData("""{"id":4,"method":"Screenshot"}""", ShellHelperError.UnknownMethod)]
    [InlineData("""{"id":4,"method":"getpointer"}""", ShellHelperError.UnknownMethod)]
    [InlineData("""{"id":4,"method":"ListWindows"}""", ShellHelperError.UnknownMethod)]
    [InlineData("""{"id":4,"method":""}""", ShellHelperError.UnknownMethod)]
    [InlineData("""{"id":4,"method":7}""", ShellHelperError.BadRequest)]
    [InlineData("""{"id":4}""", ShellHelperError.BadRequest)]
    [InlineData("""{"method":"GetPointer"}""", ShellHelperError.BadRequest)]
    [InlineData("""{"id":"x","method":"GetPointer"}""", ShellHelperError.BadRequest)]
    [InlineData("not json", ShellHelperError.BadRequest)]
    [InlineData("[]", ShellHelperError.BadRequest)]
    [InlineData("", ShellHelperError.BadRequest)]
    public void UnknownRequestsAndMalformedLinesAreRejectedWithoutThrowing(string line, ShellHelperError expected)
    {
        var rejected = Assert.IsType<ShellRequestRejected>(ParseRequest(line));
        Assert.Equal(expected, rejected.Error);
    }

    [Fact]
    public void AnUnknownMethodKeepsItsIdForTheErrorReply()
    {
        var rejected = Assert.IsType<ShellRequestRejected>(ParseRequest("""{"id":4,"method":"Screenshot"}"""));
        Assert.Equal(4L, rejected.Id);
        Assert.Equal("""{"id":4,"error":"UnknownMethod"}""" + "\n", ShellHelperContract.ErrorLine(rejected.Id, rejected.Error));
        Assert.Equal("""{"id":null,"error":"BadRequest"}""" + "\n", ShellHelperContract.ErrorLine(null, ShellHelperError.BadRequest));
    }

    [Fact]
    public void ErrorLinesDecode()
    {
        Assert.Equal(new ShellErrorReply(5, ShellHelperError.KeyNotAllowed), Parse("""{"id":5,"error":"KeyNotAllowed"}"""));
        Assert.Equal(new ShellErrorReply(null, ShellHelperError.AccessDenied), Parse("""{"error":"AccessDenied"}"""));
        Assert.Equal(new ShellErrorReply(5, ShellHelperError.Unknown), Parse("""{"id":5,"error":"Brand New"}"""));
    }

    [Fact]
    public void TheHelloCarriesTheVersion()
    {
        Assert.Equal(1, ShellHelperContract.ProtocolVersion);
        Assert.Equal(new ShellHello(1, 1000), Parse("""{"hello":"PopGuy helper","version":1,"t":1000,"later":"field"}"""));
        Assert.Equal("""{"hello":"PopGuy helper","version":1,"t":1000}""" + "\n", ShellHelperContract.HelloLine(1000));
        Assert.IsType<ShellParseFailure>(Parse("""{"hello":"PopGuy helper","t":1000}"""));
    }

    [Fact]
    public void ThePointerAndFocusedWindowRepliesDecode()
    {
        Assert.Equal(new ShellPointerReply(1, new ShellPointer(839, 120, 0), 10),
            Parse("""{"id":1,"result":{"x":839,"y":120,"monitor":0},"t":10}"""));
        Assert.Equal(new ShellFocusedWindowReply(2, new ShellWindow(77, 6483, "firefox_firefox"), 11),
            Parse("""{"id":2,"result":{"window":{"id":77,"pid":6483,"wmClass":"firefox_firefox"}},"t":11}"""));
        Assert.Equal(new ShellFocusedWindowReply(2, null, 11),
            Parse("""{"id":2,"result":{"window":null},"t":11}"""));
    }

    [Fact]
    public void AReadPrimaryReplyCarriesTextOrTooLargeButNeverBoth()
    {
        Assert.Equal(new ShellReadPrimaryReply(3, "hello \"x\"\n", false, 12),
            Parse("""{"id":3,"result":{"text":"hello \"x\"\n"},"t":12}"""));
        Assert.Equal(new ShellReadPrimaryReply(3, "", false, 12), Parse("""{"id":3,"result":{"text":""},"t":12}"""));
        Assert.Equal(new ShellReadPrimaryReply(3, null, true, 12), Parse("""{"id":3,"result":{"tooLarge":true},"t":12}"""));
        // both, or tooLarge=false without text: not a valid shape (an empty result is the SendKeys success reply)
        Assert.IsType<ShellParseFailure>(Parse("""{"id":3,"result":{"tooLarge":true,"text":"x"},"t":12}"""));
        Assert.IsType<ShellParseFailure>(Parse("""{"id":3,"result":{"tooLarge":false},"t":12}"""));
    }

    [Fact]
    public void TheReadPrimaryReplyEncodersMatchTheShape()
    {
        Assert.Equal("""{"id":3,"result":{"tooLarge":true},"t":12}""" + "\n", ShellHelperContract.PrimaryTooLargeLine(3, 12));
        Assert.Equal("""{"id":3,"result":{"text":"a\"b\n"},"t":12}""" + "\n", ShellHelperContract.PrimaryTextLine(3, "a\"b\n", 12));
        // text above the cap is never emitted: the helper must answer tooLarge instead
        var big = new string('x', ShellHelperContract.MaxPrimaryTextBytes + 1);
        Assert.Equal(ShellHelperContract.PrimaryTooLargeLine(3, 12), ShellHelperContract.PrimaryReplyLine(3, big, 12));
        Assert.Equal(ShellHelperContract.PrimaryTextLine(3, "ok", 12), ShellHelperContract.PrimaryReplyLine(3, "ok", 12));
    }

    [Fact]
    public void TheWorstCaseCappedTextStillFitsOneLine()
    {
        // every byte a control character escapes to 6 bytes (\u00XX)
        var text = new string('\u0001', ShellHelperContract.MaxPrimaryTextBytes);
        var line = ShellHelperContract.PrimaryReplyLine(1, text, long.MaxValue);
        Assert.StartsWith("""{"id":1,"result":{"text":""", line);
        Assert.True(Encoding.UTF8.GetByteCount(line) - 1 <= ShellHelperContract.MaxLineBytes);
    }

    [Theory]
    [InlineData("left", ShellButton.Left)]
    [InlineData("right", ShellButton.Right)]
    [InlineData("middle", ShellButton.Middle)]
    public void ButtonSignalsDecode(string name, ShellButton button)
    {
        Assert.Equal(new ShellButtonPressed(button, 5, 6, 100),
            Parse($$"""{"signal":"ButtonPressed","button":"{{name}}","x":5,"y":6,"t":100}"""));
        Assert.Equal(new ShellButtonReleased(button, 5, 6, 101),
            Parse($$"""{"signal":"ButtonReleased","button":"{{name}}","x":5,"y":6,"t":101}"""));
    }

    [Fact]
    public void OwnerAndFocusSignalsDecode()
    {
        Assert.Equal(new ShellPrimaryOwnerChanged(true, true, 5),
            Parse("""{"signal":"PrimaryOwnerChanged","hasOwner":true,"buttonDown":true,"t":5}"""));
        Assert.Equal(new ShellClipboardOwnerChanged(false, false, 6),
            Parse("""{"signal":"ClipboardOwnerChanged","hasOwner":false,"buttonDown":false,"t":6}"""));
        Assert.Equal(new ShellFocusChanged(new ShellWindow(9, 10, "org.gnome.Ptyxis"), 7),
            Parse("""{"signal":"FocusChanged","window":{"id":9,"pid":10,"wmClass":"org.gnome.Ptyxis"},"t":7}"""));
        Assert.Equal(new ShellFocusChanged(null, 8), Parse("""{"signal":"FocusChanged","window":null,"t":8}"""));
    }

    [Theory]
    [InlineData("""{"signal":"Nope","t":1}""")]
    [InlineData("""{"signal":"ButtonPressed","button":"back","x":1,"y":1,"t":1}""")]
    [InlineData("""{"signal":"ButtonPressed","button":"left","x":"1","y":1,"t":1}""")]
    [InlineData("""{"signal":3}""")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("")]
    public void MalformedOrUnknownHelperLinesAreParseFailuresNotExceptions(string line) =>
        Assert.IsType<ShellParseFailure>(Parse(line));

    [Fact]
    public void AWindowWmClassIsSanitizedAndCapped()
    {
        var cls = "a\\u001b[31mb" + new string('z', 1000);
        var reply = Assert.IsType<ShellFocusedWindowReply>(Parse(
            "{\"id\":1,\"result\":{\"window\":{\"id\":1,\"pid\":2,\"wmClass\":\"" + cls + "\"}},\"t\":1}"));
        Assert.Equal(ShellHelperContract.MaxWmClassLength, reply.Window!.WmClass.Length);
        Assert.DoesNotContain('\u001b', reply.Window.WmClass);
    }

    [Fact]
    public void ALineOverTheCapIsAParseFailure() =>
        Assert.IsType<ShellParseFailure>(ShellHelperContract.Parse(new byte[ShellHelperContract.MaxLineBytes + 1]));

    [Fact]
    public void TheNamesSharedWithTheExtensionAreFixed()
    {
        Assert.Equal(65536, ShellHelperContract.MaxLineBytes);
        Assert.Equal("GetPointer", ShellHelperContract.MethodName(ShellHelperMethod.GetPointer));
        Assert.Equal("GetFocusedWindow", ShellHelperContract.MethodName(ShellHelperMethod.GetFocusedWindow));
        Assert.Equal("ReadPrimary", ShellHelperContract.MethodName(ShellHelperMethod.ReadPrimary));
        Assert.Equal("SendKeys", ShellHelperContract.MethodName(ShellHelperMethod.SendKeys));
        Assert.Equal(["ButtonPressed", "ButtonReleased", "PrimaryOwnerChanged", "ClipboardOwnerChanged", "FocusChanged"],
            ShellHelperContract.SignalNames);
        Assert.Equal(["ctrl+c", "ctrl+v", "ctrl+shift+v"], ShellHelperContract.KeyNames);
    }

    // ---- framer ----

    private static List<string> Lines(IEnumerable<byte[]> lines) => lines.Select(l => Encoding.UTF8.GetString(l)).ToList();

    [Fact]
    public void FramerSplitsLinesAndSkipsEmptyOnes()
    {
        var f = new ShellLineFramer();
        Assert.Equal(["a", "b"], Lines(f.Push(B("a\nb\n\n"))));
        Assert.Equal(0, f.DroppedLines);
    }

    [Fact]
    public void FramerAssemblesALineArrivingInOneByteChunks()
    {
        var f = new ShellLineFramer();
        var got = new List<string>();
        foreach (var b in B("""{"id":1,"method":"GetPointer"}""" + "\n" + "second\n"))
            got.AddRange(Lines(f.Push([b])));
        Assert.Equal(["""{"id":1,"method":"GetPointer"}""", "second"], got);
    }

    [Fact]
    public void FramerHoldsAPartialLineUntilItsNewline()
    {
        var f = new ShellLineFramer();
        Assert.Empty(f.Push(B("par")));
        Assert.Equal(["partial"], Lines(f.Push(B("tial\n"))));
    }

    [Fact]
    public void FramerKeepsACrBeforeTheNewlineAndTheDecoderStillRejectsItInAKey()
    {
        var f = new ShellLineFramer();
        var line = Assert.Single(f.Push(B("""{"id":1,"method":"SendKeys","key":"ctrl+c\r"}""" + "\r\n")));
        Assert.Equal((byte)'\r', line[^1]);
        // a raw CR is not a valid JSON string char; and the JSON-escaped one is not part of an allowed key name
        Assert.IsType<ShellRequestRejected>(ShellHelperContract.ParseRequest(line));
        Assert.False(ShellHelperContract.TryParseKey("ctrl+c\r", out _));
    }

    [Fact]
    public void FramerAcceptsALineOfExactlyTheCapAndDropsOneByteMore()
    {
        var f = new ShellLineFramer();
        var exact = new string('a', ShellHelperContract.MaxLineBytes);
        Assert.Equal([exact], Lines(f.Push(B(exact + "\n"))));
        Assert.Empty(f.Push(B(exact + "a\n")));
        Assert.Equal(1, f.DroppedLines);
    }

    [Fact]
    public void FramerDropsAnOversizeLineAloneAndResumes()
    {
        var f = new ShellLineFramer();
        var big = new string('x', ShellHelperContract.MaxLineBytes * 3);
        var got = new List<string>();
        got.AddRange(Lines(f.Push(B(big))));
        got.AddRange(Lines(f.Push(B(big))));
        Assert.Empty(got);
        got.AddRange(Lines(f.Push(B("tail\nnext\n"))));
        Assert.Equal(["next"], got);
        Assert.Equal(1, f.DroppedLines);
    }

    [Fact]
    public void FramerDropsAnOversizeLineBetweenTwoGoodLinesAndBothStillDecode()
    {
        var f = new ShellLineFramer();
        var good1 = """{"id":1,"method":"GetPointer"}""";
        var good2 = """{"id":2,"method":"ReadPrimary"}""";
        var stream = B(good1 + "\n" + new string('y', ShellHelperContract.MaxLineBytes + 10) + "\n" + good2 + "\n");
        var got = new List<byte[]>();
        // an awkward chunk size that splits the oversize line and the newlines
        for (var i = 0; i < stream.Length; i += 4099) got.AddRange(f.Push(stream.AsSpan(i, Math.Min(4099, stream.Length - i))));
        Assert.Equal(2, got.Count);
        Assert.Equal(new ShellRequest(1, ShellHelperMethod.GetPointer, null), ShellHelperContract.ParseRequest(got[0]));
        Assert.Equal(new ShellRequest(2, ShellHelperMethod.ReadPrimary, null), ShellHelperContract.ParseRequest(got[1]));
        Assert.Equal(1, f.DroppedLines);
    }

    [Fact]
    public void SendKeysSuccessReplyDecodes()
    {
        Assert.Equal(new ShellSendKeysReply(5, 99), Parse("""{"id":5,"result":{},"t":99}"""));
        Assert.IsType<ShellParseFailure>(Parse("""{"id":5,"result":{"x":1},"t":99}"""));
    }

    [Fact]
    public void FramerBuffersNeverGrowPastTheCap()
    {
        var f = new ShellLineFramer();
        for (var i = 0; i < 50; i++) f.Push(new byte[ShellHelperContract.MaxLineBytes]);
        Assert.True(f.BufferedBytes <= ShellHelperContract.MaxLineBytes);
    }
}
