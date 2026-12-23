using Daqifi.Core.Device.Internal;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>Which reply counts as the answer to the last question (issue #1263).</summary>
public class ReplyLedgerTests
{
    private const string AskErrorQueue = "SYSTem:ERRor?";
    private const string AskSdState = "SYSTem:STORage:SD:ENAble?";

    [Fact]
    public void AReplyNobodyAskedFor_IsNotTheLastOneOwed()
    {
        var ledger = new ReplyLedger();
        ledger.RecordSent("SYSTem:STORage:SD:ENAble 0");

        Assert.False(ledger.SettleErrorQueueReply());
        Assert.False(ledger.SettleSdStateReply());
    }

    [Theory]
    [InlineData(AskErrorQueue)]
    [InlineData("syst:err?")]
    public void AnEarlierErrorQuestion_HasToBeAnsweredToo(string earlier)
    {
        var ledger = new ReplyLedger();
        ledger.RecordSent(earlier);
        ledger.RecordSent(AskErrorQueue);

        Assert.False(ledger.SettleErrorQueueReply());
        Assert.True(ledger.SettleErrorQueueReply());
    }

    [Fact]
    public void AnEarlierSdQuestion_HasToBeAnsweredToo()
    {
        var ledger = new ReplyLedger();
        ledger.RecordSent(AskSdState);
        ledger.RecordSent(AskSdState);

        Assert.False(ledger.SettleSdStateReply());
        Assert.True(ledger.SettleSdStateReply());
    }

    [Fact]
    public void AnyOtherQuestion_MakesABareNumberAmbiguousButNotAnErrorReply()
    {
        var ledger = new ReplyLedger();
        ledger.RecordSent("SYSTem:STReam:INTerface?");
        ledger.RecordSent(AskSdState);
        ledger.RecordSent(AskErrorQueue);

        Assert.False(ledger.SettleSdStateReply());
        Assert.True(ledger.SettleErrorQueueReply());
    }
}
