using PopGuy.Linux.Core.Input;

namespace PopGuy.Linux.Tests.Input;

public class OwnClipboardLedgerTests
{
    [Fact]
    public void OwnWriteThenSignal_MatchesOnce()
    {
        var ledger = new OwnClipboardLedger();
        ledger.Expect(1000);
        Assert.True(ledger.TryMatchSignal(1050));
        Assert.False(ledger.TryMatchSignal(1060));
    }

    [Fact]
    public void SignalWithoutPendingWrite_Counts() => Assert.False(new OwnClipboardLedger().TryMatchSignal(1000));

    [Fact]
    public void ExpiredWrite_DoesNotSwallowTheNextCopy()
    {
        var ledger = new OwnClipboardLedger();
        ledger.Expect(1000);
        Assert.False(ledger.TryMatchSignal(1000 + OwnClipboardLedger.ExpiryMs + 1));
        Assert.Equal(0, ledger.Pending);
    }

    [Fact]
    public void ExpiredEntriesAreTrimmedOnExpect()
    {
        var ledger = new OwnClipboardLedger();
        ledger.Expect(0);
        ledger.Expect(5000);
        Assert.Equal(1, ledger.Pending);
    }

    [Fact]
    public void PendingIsCapped()
    {
        var ledger = new OwnClipboardLedger();
        for (var i = 0; i < 20; i++) ledger.Expect(1000);
        Assert.Equal(OwnClipboardLedger.MaxPending, ledger.Pending);
    }

    [Fact]
    public void TwoWrites_MatchTwoSignals()
    {
        var ledger = new OwnClipboardLedger();
        ledger.Expect(1000);
        ledger.Expect(1010);
        Assert.True(ledger.TryMatchSignal(1050));
        Assert.True(ledger.TryMatchSignal(1060));
        Assert.False(ledger.TryMatchSignal(1070));
    }
}
