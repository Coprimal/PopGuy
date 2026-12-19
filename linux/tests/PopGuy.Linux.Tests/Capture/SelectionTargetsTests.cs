using PopGuy.Linux.Core.Capture;

namespace PopGuy.Linux.Tests.Capture;

public class SelectionTargetsTests
{
    [Fact]
    public void Filter_KeepsContentTargets_AndDropsMetaTargets()
    {
        string[] offered =
        [
            "TARGETS", "TIMESTAMP", "MULTIPLE", "SAVE_TARGETS", "DELETE", "INSERT_SELECTION", "INSERT_PROPERTY", "LENGTH",
            "UTF8_STRING", "text/plain;charset=utf-8", "STRING", "text/html", "image/png", "text/uri-list",
            "x-special/gnome-copied-files",
        ];

        var kept = SelectionTargets.Filter(offered);

        Assert.Equal(
            ["UTF8_STRING", "text/plain;charset=utf-8", "STRING", "text/html", "image/png", "text/uri-list", "x-special/gnome-copied-files"],
            kept);
    }

    [Fact]
    public void Filter_RemovesDuplicates_KeepsOrder_AndIsCaseSensitive()
    {
        var kept = SelectionTargets.Filter(["b", "a", "b", "A", "a"]);
        Assert.Equal(["b", "a", "A"], kept);
    }

    [Fact]
    public void Filter_MetaMatchIsExact()
    {
        Assert.Equal(["targets"], SelectionTargets.Filter(["targets", "TARGETS"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad\nname")]
    [InlineData("bad\0name")]
    [InlineData("bad\u007fname")]
    public void Filter_RejectsControlCharsAndEmpty(string name)
    {
        Assert.Empty(SelectionTargets.Filter([name, "TARGETS"]));
    }

    [Fact]
    public void Filter_RejectsNamesLongerThan256()
    {
        var ok = new string('a', 256);
        var tooLong = new string('a', 257);
        Assert.Equal([ok], SelectionTargets.Filter([tooLong, ok]));
    }

    [Fact]
    public void Filter_NullInputIsEmpty()
    {
        Assert.Empty(SelectionTargets.Filter(null!));
    }

    [Fact]
    public void SelectWithinCap_RefusesOversizeTarget_ButKeepsOthers()
    {
        var kept = SelectionTargets.SelectWithinCap(
        [
            ("UTF8_STRING", 10L),
            ("image/png", SelectionTargets.MaxTargetBytes + 1),
            ("text/html", 20L),
        ]);
        Assert.Equal(["UTF8_STRING", "text/html"], kept);
    }

    [Fact]
    public void SelectWithinCap_StopsAddingWhenTotalCapWouldBeExceeded()
    {
        var half = SelectionTargets.MaxTotalBytes / 2;
        var kept = SelectionTargets.SelectWithinCap([("a", half), ("b", half), ("c", 1L)]);
        Assert.Equal(["a", "b"], kept);
    }

    [Fact]
    public void SelectWithinCap_RejectsNegativeSizeAndMetaTargets()
    {
        var kept = SelectionTargets.SelectWithinCap([("a", -1L), ("TARGETS", 4L), ("b", 0L)]);
        Assert.Equal(["b"], kept);
    }

    [Fact]
    public void Constants_AreConsistent()
    {
        Assert.Equal(64L * 1024 * 1024, SelectionTargets.MaxTotalBytes);
        Assert.True(SelectionTargets.MaxTargetBytes <= SelectionTargets.MaxTotalBytes);
        Assert.True(SelectionTargets.IncrChunkBytes > 0);
    }

    [Fact]
    public void IncrAccumulator_CompletesOnZeroLengthChunk()
    {
        var acc = new IncrAccumulator(100);
        Assert.Equal(IncrStatus.NeedMore, acc.Append([1, 2, 3]));
        Assert.Equal(IncrStatus.NeedMore, acc.Append([4, 5]));
        Assert.False(acc.IsComplete);
        Assert.Equal(IncrStatus.Complete, acc.Append([]));
        Assert.True(acc.IsComplete);
        Assert.Equal([1, 2, 3, 4, 5], acc.ToArray());
        Assert.Equal(5, acc.Length);
    }

    [Fact]
    public void IncrAccumulator_RefusesToGrowPastCap()
    {
        var acc = new IncrAccumulator(4);
        Assert.Equal(IncrStatus.NeedMore, acc.Append([1, 2, 3, 4]));
        Assert.Equal(IncrStatus.TooLarge, acc.Append([5]));
        Assert.True(acc.IsFailed);
        Assert.Equal(4, acc.Length);
        // Terminal state: later chunks (even the terminator) do not change it.
        Assert.Equal(IncrStatus.TooLarge, acc.Append([]));
        Assert.False(acc.IsComplete);
    }

    [Fact]
    public void IncrAccumulator_ExactlyAtCapIsAccepted()
    {
        var acc = new IncrAccumulator(3);
        Assert.Equal(IncrStatus.NeedMore, acc.Append([1, 2, 3]));
        Assert.Equal(IncrStatus.Complete, acc.Append([]));
    }

    [Fact]
    public void IncrAccumulator_ToArrayThrowsUnlessComplete()
    {
        var acc = new IncrAccumulator(10);
        acc.Append([1]);
        Assert.Throws<InvalidOperationException>(() => acc.ToArray());
    }

    [Fact]
    public void IncrAccumulator_AppendAfterCompleteStaysComplete()
    {
        var acc = new IncrAccumulator(10);
        acc.Append([]);
        Assert.Equal(IncrStatus.Complete, acc.Append([9]));
        Assert.Empty(acc.ToArray());
    }

    [Fact]
    public void IncrAccumulator_DefaultCapIsPerTargetCap()
    {
        Assert.Equal(SelectionTargets.MaxTargetBytes, new IncrAccumulator().MaxBytes);
    }

    [Fact]
    public void ChunkCount_RoundsUp()
    {
        Assert.Equal(0, SelectionTargets.ChunkCount(0, 10));
        Assert.Equal(1, SelectionTargets.ChunkCount(10, 10));
        Assert.Equal(2, SelectionTargets.ChunkCount(11, 10));
    }
}
