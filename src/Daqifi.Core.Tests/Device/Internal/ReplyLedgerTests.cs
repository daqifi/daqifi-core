using Daqifi.Core.Communication.Producers;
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

    /// <summary>A connect behind the question about the stream still ends on its last reply, and does not wait.</summary>
    [Fact]
    public void TheQuestionAboutTheStream_IsOwedOnItsOwn()
    {
        var ledger = new ReplyLedger();
        ledger.RecordSent(ScpiMessageProducer.GetStreamState.Data);
        ledger.RecordSent(AskErrorQueue);

        Assert.True(ledger.OwesStreamState);
        Assert.Equal(0, ledger.IdentificationRepliesOwed);
        Assert.True(ledger.SettleErrorQueueReply());

        ledger.SettleStreamStateReply();
        Assert.False(ledger.OwesStreamState);
    }

    [Theory]
    [InlineData(AskErrorQueue)]
    [InlineData("SYST:ERR?")]
    [InlineData("syst:error?")]
    [InlineData(":SYSTem:ERRor?")]
    [InlineData("SYSTem:ERRor:NEXT?")]
    [InlineData(":syst:err:next?")]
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

    [Theory]
    [InlineData("SYSTem:ERRor:COUNt?")]
    [InlineData("SYST:ERR:COUN?")]
    [InlineData(":syst:err:count?")]
    [InlineData("SYSTem:ERRor:ALL?")]
    [InlineData("SYSTem:ERRor?;SYSTem:ERRor?")]
    [InlineData("SYSTem:ERRor?\r\nSYSTem:ERRor:COUNt?")]
    [InlineData("SYST:STOR:SD:ENA?")]
    [InlineData("SYSTem:STReam:INTerface?")]
    [InlineData("SYSTem:STORage:SD:INFO?")]
    [InlineData("SOURce:VOLTage:LEVel? 0")]
    [InlineData("STATus:QUEue:NEXT?")]
    [InlineData("SYSTem:STORage:SD:GET \"log.csv\"")]
    public void AnythingElseThatIsAnswered_LeavesNoReplyCertain(string other)
    {
        var ledger = new ReplyLedger();
        ledger.RecordSent(other);
        ledger.RecordSent(AskSdState);
        ledger.RecordSent(AskErrorQueue);

        Assert.False(ledger.SettleSdStateReply());
        Assert.False(ledger.SettleErrorQueueReply());
    }

    [Theory]
    [InlineData("SYSTem:SYSInfoPB?")]
    [InlineData("*IDN?")]
    [InlineData("CONFigure:CAPabilities:APIVersion?")]
    [InlineData("CONFigure:CAPabilities:JSON?")]
    [InlineData("SYSTem:STReam:START?")]
    [InlineData("SYSTem:ECHO?")]
    public void WhatCoreAsksOnItsOwn_LeavesOnlyAnErrorReplyCertain(string asked)
    {
        var ledger = new ReplyLedger();
        ledger.RecordSent(asked);
        ledger.RecordSent(AskSdState);
        ledger.RecordSent(AskErrorQueue);

        Assert.False(ledger.SettleSdStateReply());
        Assert.True(ledger.SettleErrorQueueReply());
    }

    [Fact]
    public void AReplyOnItsWayToAnUnknownMessage_LeavesNoReplyCertain()
    {
        var ledger = new ReplyLedger();
        ledger.RecordUnknown();
        ledger.RecordSent(AskSdState);
        ledger.RecordSent(AskErrorQueue);

        Assert.False(ledger.SettleSdStateReply());
        Assert.False(ledger.SettleErrorQueueReply());
    }

    [Fact]
    public void IdentificationReplies_AreOwedUntilTheyComeIn()
    {
        var ledger = new ReplyLedger();
        ledger.RecordSent("*IDN?");
        ledger.RecordSent("*idn?");
        ledger.SettleIdentificationReply();
        Assert.Equal(1, ledger.IdentificationRepliesOwed);

        ledger.SettleIdentificationReply();
        ledger.SettleIdentificationReply();
        Assert.Equal(0, ledger.IdentificationRepliesOwed);

        ledger.RecordSent("*IDN?");
        ledger.ForgetIdentificationReplies();
        Assert.Equal(0, ledger.IdentificationRepliesOwed);

        ledger.ForgetIdentificationRepliesButTheLast();
        Assert.Equal(0, ledger.IdentificationRepliesOwed);
        ledger.RecordSent("*IDN?");
        ledger.RecordSent("*IDN?");
        ledger.RecordSent("*IDN?");
        ledger.ForgetIdentificationRepliesButTheLast();
        Assert.Equal(1, ledger.IdentificationRepliesOwed);
    }
}
