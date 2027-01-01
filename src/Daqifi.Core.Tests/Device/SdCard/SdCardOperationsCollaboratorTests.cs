using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Tests.TestSupport;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Unit tests that drive <see cref="SdCardOperations"/> directly through its
/// <see cref="IDeviceOperationHost"/> seam, rather than through the
/// <see cref="DaqifiStreamingDevice"/> facade it was extracted from (#344, slice 4 of #464).
/// </summary>
/// <remarks>
/// <para>
/// <c>SdCardOperationsTests</c> already covers what each SD command puts on the wire and what the
/// device hands back, driven end-to-end through a testable <see cref="DaqifiStreamingDevice"/>
/// subclass. That file is deliberately untouched: it is the evidence that the extraction changed
/// nothing observable, and re-testing the same ground here would only duplicate it.
/// </para>
/// <para>
/// What a direct test adds is everything the facade's real text-exchange engine hides. Through the
/// facade an exchange is a black box, so these are invisible: how many exchanges an operation
/// actually performs (the retry budget, and which failures are deliberately <em>not</em> retried);
/// that the shared-SPI-bus switch is handed to the exchange as its <c>prepareAsync</c> phase and the
/// restore as its <c>finalizeAsync</c> phase rather than run inline around it (#407); that a device
/// which drops mid-exchange gets no restore written at it; that the listing asks for the longer
/// completion window; and, on the download path, that the single-download gate refuses a second
/// reader and that an abandoned transfer skips the LAN restore because its worker still owns the
/// transport (#399/#401).
/// </para>
/// <para>
/// The fake host below throws <see cref="NotSupportedException"/> for every member outside this
/// block's remit, so a change that reaches for the channels lock or the metadata fails loudly
/// instead of passing quietly. The error-queue drain is in its remit since #959: a download that
/// comes back empty on firmware v3.9.0+ reads the device's queued reason through it. The channel
/// snapshot is in it since #1100: an SD log start records the channel set and sets the digital
/// port enable from it.
/// </para>
/// </remarks>
public partial class SdCardOperationsCollaboratorTests
{
    private static readonly byte[] EofMarker = Encoding.ASCII.GetBytes("__END_OF_FILE__");

    /// <summary>What <see cref="ParkedStream"/> delivers once the test releases it: one byte of file
    /// data followed by the EOF marker, so the held-open transfer completes as a normal download.</summary>
    private static readonly byte[] ReleasedPayload = Concat(new byte[] { 0x2A }, EofMarker);

    /// <summary>
    /// Upper bound for the tests that park a transfer on a stream which ignores cancellation.
    /// The bound is only there so a regression that never returns fails the one test instead of
    /// hanging the run — it is not a performance assertion, so it is deliberately far above what
    /// these paths take.
    /// </summary>
    /// <remarks>
    /// Nothing under it takes real time: the hard deadline the abandon test asserts runs on a
    /// stepped clock, and the rest (the entry signal, the gate's non-blocking answer, the release)
    /// are immediate. 10 s keeps the feedback on an actual regression to seconds rather than a
    /// minute.
    /// </remarks>
    private static readonly TimeSpan ParkedTestBudget = TimeSpan.FromSeconds(10);

    private const string DisableLan = "SYSTem:COMMunicate:LAN:ENAbled 0";
    private const string EnableLan = "SYSTem:COMMunicate:LAN:ENAbled 1";
    private const string EnableSd = "SYSTem:STORage:SD:ENAble 1";
    private const string DisableSd = "SYSTem:STORage:SD:ENAble 0";
    private const string ListFiles = "SYSTem:STORage:SD:LIST?";
    private const string SystemError = "SYSTem:ERRor?";
    private const string StopStreaming = "SYSTem:StopStreamData";
    private const string SetProtobufFormat = "SYSTem:STReam:FORmat 0";
    private const string FormatCard = "SYSTem:STORage:SD:FORmat";
    private const string StreamToUsb = "SYSTem:STReam:INTerface 0";

    /// <summary>
    /// What <c>EndLoggingSession</c> sends over USB: every part of the bus mode back to its
    /// default. Also the cleanup a start sequence that stops part-way must send (#941).
    /// </summary>
    private static readonly string[] StopSequence =
    {
        "send:" + StopStreaming,
        "send:" + SetProtobufFormat,
        "send:" + DisableSd,
        "send:" + StreamToUsb,
        "send:" + EnableLan,
    };

    private const string NoErrorTerminator = "0,\"No error\"";

    /// <summary>
    /// Exchanges an SD query makes against a card that is really absent: the first answer and
    /// the three rechecks a "no card" answer gets before it is believed (#896).
    /// </summary>
    private const int AbsentCardExchanges = 4;

    #region Interface handover

    [Fact]
    public void PrepareSdInterface_OverUsb_DropsLanBeforeTakingTheBus()
    {
        var host = new FakeHost { IsUsbConnection = true };
        var ops = new SdCardOperations(host);

        ops.PrepareSdInterface();

        Assert.Equal(new[] { "send:" + DisableLan, "send:" + EnableSd }, host.Calls);
    }

    [Fact]
    public void PrepareSdInterface_OverWifi_LeavesLanUp()
    {
        // #598/#599: the SD reply routes back over the very TCP link that asked for it, so the LAN
        // interface must survive the handover. Only the SD subsystem is enabled.
        var host = new FakeHost { IsUsbConnection = false };
        var ops = new SdCardOperations(host);

        ops.PrepareSdInterface();

        Assert.Equal(new[] { "send:" + EnableSd }, host.Calls);
    }

    [Fact]
    public void PrepareWifiInterface_OverUsb_ReleasesTheBusAndBringsLanBack()
    {
        var host = new FakeHost { IsUsbConnection = true };
        var ops = new SdCardOperations(host);

        ops.PrepareWifiInterface();

        Assert.Equal(new[] { "send:" + DisableSd, "send:" + EnableLan }, host.Calls);
    }

    [Fact]
    public void PrepareWifiInterface_OverWifi_DoesNotReEnableLan()
    {
        // LAN was never disabled over WiFi, and LAN:ENAbled 1 re-initializes the WiFi module —
        // which would drop the link this command arrived on.
        var host = new FakeHost { IsUsbConnection = false };
        var ops = new SdCardOperations(host);

        ops.PrepareWifiInterface();

        Assert.Equal(new[] { "send:" + DisableSd }, host.Calls);
    }

    [Fact]
    public void PrepareSdInterface_WhenDisconnected_ThrowsWithoutSending()
    {
        var host = new FakeHost { IsConnected = false };
        var ops = new SdCardOperations(host);

        Assert.Throws<DeviceNotConnectedException>(() => ops.PrepareSdInterface());
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void PrepareWifiInterface_WhenDisconnected_ThrowsWithoutSending()
    {
        var host = new FakeHost { IsConnected = false };
        var ops = new SdCardOperations(host);

        Assert.Throws<DeviceNotConnectedException>(() => ops.PrepareWifiInterface());
        Assert.Empty(host.Calls);
    }

    #endregion

    #region GetSdCardFilesAsync

    [Fact]
    public async Task GetSdCardFilesAsync_RunsTheBusSwitchAndRestoreInsideTheExchange()
    {
        // The whole point of passing these as prepare/finalize phases rather than running them
        // around the call (#407): a competing exchange must not be able to interleave between the
        // switch and the LIST, nor between the LIST and the restore. Through the facade the
        // exchange is opaque; here the phase boundaries are visible.
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/log_20240115_103000.bin 512", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.GetSdCardFilesAsync();

        Assert.Equal(
            new[]
            {
                "send:" + StopStreaming,
                // The error queue is read empty in the same exclusive block, so the queue
                // reply ending the exchange is its own (#1145).
                "exclusive:begin",
                "drain",
                "exchange:begin",
                "send:" + DisableLan,
                "send:" + EnableSd,
                "send:" + ListFiles,
                "send:" + SystemError,
                "send:" + DisableSd,
                "send:" + EnableLan,
                "exchange:end",
                "exclusive:end",
                // Outside the exchange, and read-only: whether this firmware emits an
                // end-of-listing marker decides how much the reply can be trusted, not what
                // was sent (#887).
                "supports:" + DeviceFeature.SdListingEndMarker,
            },
            host.Calls);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenALogStartsDuringTheQuestionForOtherClients_LeavesTheLogRunning()
    {
        var host = new FakeHost();
        host.OnStreamOwnerAsked = () => host.StartSdCardLogStream(100);
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.GetSdCardFilesAsync());

        Assert.True(host.IsLoggingToSdCard);
        Assert.DoesNotContain("send:" + StopStreaming, host.Calls);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_AsksForTheLongerCompletionWindow()
    {
        // The terminator can trail the last listing line by more than the 250ms default while the
        // firmware walks the directory tree, so the listing widens the inactivity window to 1s.
        // Only a direct test sees the arguments the exchange was opened with.
        var host = new FakeHost();
        host.EnqueueResponse(NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.GetSdCardFilesAsync();

        Assert.Equal(TimeSpan.FromSeconds(3), Assert.Single(host.ResponseTimeouts));
        Assert.Equal(TimeSpan.FromSeconds(1), Assert.Single(host.CompletionTimeouts));
    }

    [Fact]
    public async Task GetSdCardFilesAsync_EmptyDirectoryWithTerminator_ReturnsEmptyRatherThanThrowing()
    {
        // The terminator is what makes "the card really is empty" distinguishable from "the reply
        // was lost" (#396).
        var host = new FakeHost();
        host.EnqueueResponse(NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Empty(files);
        Assert.Equal(1, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_NoTerminator_RetriesExactlyOnceThenReportsIncomplete()
    {
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/a.bin 10");
        host.EnqueueResponse("Daqifi/a.bin 10");
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<SdCardListIncompleteException>(() => ops.GetSdCardFilesAsync());

        Assert.Equal(2, host.ExchangeCount);
        Assert.Contains("Daqifi/a.bin 10", ex.RawDeviceResponse);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_TerminatorArrivesOnTheRetry_Succeeds()
    {
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/a.bin 10");
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Equal(2, host.ExchangeCount);
        Assert.Equal("a.bin", Assert.Single(files).FileName);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_TransientScpiError_RetriesEvenThoughTheReplyWasComplete()
    {
        // A terminated response that still carries a SCPI error is the interface-switch timing case
        // the retry exists for: complete, but not trustworthy.
        var host = new FakeHost();
        host.EnqueueResponse("**ERROR: -200,\"Execution error\"", NoErrorTerminator);
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Equal(2, host.ExchangeCount);
        Assert.Equal("a.bin", Assert.Single(files).FileName);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_EveryAttemptHandsTheBusBackBeforeTheRetryDelay()
    {
        // The prepare/finalize pairing is per exchange, not per call, so the gap between attempts —
        // which is outside the exchange lock — is never one in which the device sits switched to
        // the card.
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/a.bin 10");
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.GetSdCardFilesAsync();

        Assert.Equal(2, host.Calls.Count(c => c == "send:" + EnableSd));
        Assert.Equal(2, host.Calls.Count(c => c == "send:" + DisableSd));
    }

    [Fact]
    public async Task GetSdCardFilesAsync_StaleTerminatorAheadOfTheListing_SplitsAtTheLastOne()
    {
        // A terminator reply left behind by a previous, timed-out exchange can lead this response.
        // Splitting at the FIRST match would discard the listing that follows and report an empty
        // card — the exact failure the terminator exists to prevent.
        var host = new FakeHost();
        host.EnqueueResponse(NoErrorTerminator, "Daqifi/a.bin 10", "Daqifi/b.bin 20", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Equal(new[] { "a.bin", "b.bin" }, files.Select(f => f.FileName));
    }

    [Fact]
    public async Task GetSdCardFilesAsync_TerminatorShapedLineInsideTheListing_IsNotTreatedAsAFile()
    {
        // No firmware listing entry can be shaped like an error-queue reply — entries are always
        // "<path> <size>" — so a match inside the listing is another stale reply, not content.
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/a.bin 10", "-200,\"Execution error\"", "Daqifi/b.bin 20", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Equal(new[] { "a.bin", "b.bin" }, files.Select(f => f.FileName));
    }

    [Fact]
    public async Task GetSdCardFilesAsync_DeviceDropsMidExchange_SkipsTheLanRestore()
    {
        // Nothing to restore once the link is gone: the sends would only throw
        // DeviceNotConnectedException over the top of whatever actually failed.
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        host.AfterExchangeSetup = _ => host.IsConnected = false;
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Single(files);
        Assert.DoesNotContain("send:" + DisableSd, host.Calls);
        Assert.DoesNotContain("send:" + EnableLan, host.Calls);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_NoSdCard_ThrowsNotPresent()
    {
        var host = new FakeHost();
        host.EnqueueAbsentCardResponse("No SD Card Detected", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => ops.GetSdCardFilesAsync());
        Assert.Equal(AbsentCardExchanges, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_UnreadableDirectory_ThrowsFilesystemException()
    {
        var host = new FakeHost();
        host.EnqueueResponse("Failed to open directory", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardFilesystemException>(() => ops.GetSdCardFilesAsync());
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenDisconnected_ThrowsBeforeStoppingTheStream()
    {
        var host = new FakeHost { IsConnected = false };
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => ops.GetSdCardFilesAsync());
        Assert.Empty(host.Calls);
        Assert.Equal(0, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_OverWifiWithoutTheFeature_ThrowsBeforeTouchingTheWire()
    {
        var host = new FakeHost
        {
            IsUsbConnection = false,
            UnsupportedFeature = DeviceFeature.SdFileTransferOverWifi,
        };
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(() => ops.GetSdCardFilesAsync());

        Assert.Equal(DeviceFeature.SdFileTransferOverWifi, ex.Feature);
        Assert.Equal(new[] { "ensure:" + DeviceFeature.SdFileTransferOverWifi }, host.Calls);
        Assert.Equal(0, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_OverUsb_NeverConsultsTheWifiFeatureGate()
    {
        // Over USB the operation is available on every SD-capable firmware; asking the gate would
        // make a USB listing fail on firmware that predates SD-over-WiFi for no reason.
        var host = new FakeHost { IsUsbConnection = true };
        host.EnqueueResponse(NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.GetSdCardFilesAsync();

        Assert.DoesNotContain(host.Calls, c => c.StartsWith("ensure:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WasStreaming_ResumesStreamingAfterTheLanRestore()
    {
        // #533: a live StreamSamplesAsync consumer must not go silent forever just because
        // something else asked the device to list its SD card.
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse(NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.GetSdCardFilesAsync();

        Assert.True(host.IsStreaming);
        Assert.Equal(1, host.StartStreamingCallCount);
        // Restored after the exchange (and its finalize-phase LAN restore) has fully closed —
        // not from inside it — the same way this whole method's try/finally sits outside the
        // exchange it wraps.
        Assert.Equal("send:SYSTem:StartStreamData 100", host.Calls[^1]);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WasNotStreaming_LeavesStreamingOff()
    {
        var host = new FakeHost { IsStreaming = false };
        host.EnqueueResponse(NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.GetSdCardFilesAsync();

        Assert.False(host.IsStreaming);
        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WasStreaming_RestoresEvenWhenTheListingIsIncomplete()
    {
        // The stream must come back whether the SD operation it interrupted succeeded or not —
        // the live consumer has no idea the SD operation happened at all, let alone how it ended.
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse("Daqifi/a.bin 10");
        host.EnqueueResponse("Daqifi/a.bin 10");
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardListIncompleteException>(() => ops.GetSdCardFilesAsync());

        Assert.Equal(1, host.StartStreamingCallCount);
        Assert.True(host.IsStreaming);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WasStreaming_RestoresOnceEvenAcrossARetry()
    {
        // The restore is a property of the whole operation, not of each attempt inside it — firing
        // it per-attempt would flip streaming on and off mid-retry.
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse("Daqifi/a.bin 10");
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.GetSdCardFilesAsync();

        Assert.Equal(2, host.ExchangeCount);
        Assert.Equal(1, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WasStreamingButDeviceDropsMidExchange_SkipsTheStreamingRestoreToo()
    {
        // Same reasoning as the LAN restore this mirrors: nothing to resume once the link is gone.
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        host.AfterExchangeSetup = _ => host.IsConnected = false;
        var ops = new SdCardOperations(host);

        await ops.GetSdCardFilesAsync();

        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_ALogWhoseStopWasNeverSent_IsStillRunning()
    {
        // A stop held back behind another operation releases the card, and gives it back when it
        // is dropped instead of sent: the device is still recording.
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("test.bin");
        await ops.StopSdCardLoggingAsync();
        host.StartSdCardLogStream(100);

        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.GetSdCardFilesAsync());
    }

    [Fact]
    public async Task GetSdCardFilesAsync_ResumeFailure_DoesNotMaskTheListingResult()
    {
        // Qodo review (#566): the resume runs in a finally, so a device that drops between the
        // IsConnected check and the resume send must not turn a listing that already succeeded
        // into a failure the caller never asked about, and must not report a stream that never
        // came back.
        var host = new FakeHost { IsStreaming = true, ThrowOnStartStreaming = true };
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Equal("a.bin", Assert.Single(files).FileName);
        Assert.Equal(1, host.StartStreamingCallCount);
        Assert.False(host.IsStreaming);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_ResumeFailure_DoesNotMaskTheOriginalException()
    {
        var host = new FakeHost { IsStreaming = true, ThrowOnStartStreaming = true };
        host.EnqueueResponse("Daqifi/a.bin 10");
        host.EnqueueResponse("Daqifi/a.bin 10");
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<SdCardListIncompleteException>(() => ops.GetSdCardFilesAsync());

        Assert.Contains("Daqifi/a.bin 10", ex.RawDeviceResponse);
        Assert.Equal(1, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_NoDirectoryOnTheCard_ReturnsNoFilesInOneExchange()
    {
        // #730: a new card has no log directory, and that is an empty card. The
        // listing returns no files instead of raising. One exchange, because the
        // answer is final -- there is nothing transient to retry.
        var host = new FakeHost();
        host.EnqueueResponse("[Error:5]Failed to open directory [DAQiFi]", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.NotNull(files);
        Assert.Empty(files);
        Assert.Empty(ops.SdCardFiles);
        Assert.Equal(1, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_NoCardAtAll_StillThrowsEvenWithANotFoundLine()
    {
        // A missing card outranks a missing directory, and the order is the same one
        // the error classifier already applies. An absent card is a fault and must not
        // read as an empty card (#730).
        var host = new FakeHost();
        host.EnqueueAbsentCardResponse(
            "Error !! No SD Card Detected",
            "[Error:5]Failed to open directory [DAQiFi]",
            NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => ops.GetSdCardFilesAsync());
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhileLogging_ThrowsBusyAndSendsNothing()
    {
        // #851 (a): the listing had no busy guard, so it stopped the stream, sent SD:ENAble 0 --
        // which the firmware treats as a release of the write session -- and then restarted
        // streaming to a card it was no longer writing to. The recording was over and
        // IsLoggingToSdCard still said true. A listing is a read, so it must leave the session
        // alone, and refusing is the only way to do that: the firmware answers SD:LIST? with -200
        // while the SD manager is busy, and both branches of its SD:ENAble handler set the manager
        // mode to NONE, so no command order lists safely during a session.
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("session.bin");
        var callsBeforeTheListing = host.Calls;

        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.GetSdCardFilesAsync());

        // Asserted on the ordered call list rather than on the exception alone: the defect was
        // what the method sent, so the proof is that it appended nothing at all.
        Assert.Equal(callsBeforeTheListing, host.Calls);
        Assert.Equal(0, host.ExchangeCount);
        Assert.True(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_AfterTheSessionStops_ListsNormally()
    {
        // The other half of the guard: refusing during a session must not outlive it.
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("session.bin");
        await ops.StopSdCardLoggingAsync();
        host.EnqueueResponse("Daqifi/session.bin 512", NoErrorTerminator);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Equal("session.bin", Assert.Single(files).FileName);
    }

    #endregion

    #region GetSdCardStorageAsync

    [Fact]
    public async Task GetSdCardStorageAsync_CardReallyAbsent_ThrowsNotPresentAfterTheRechecks()
    {
        // A card that is not there answers "no card" every time, so the rechecks change nothing
        // but the time it takes to say so.
        var host = new FakeHost();
        host.EnqueueAbsentCardResponse("**ERROR: -200,\"Execution error\"", "No SD Card Detected");
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => ops.GetSdCardStorageAsync());

        Assert.Equal(AbsentCardExchanges, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_StaleNoCardAnswer_RechecksAndReturnsTheStorage()
    {
        // #896: the first SD query after a connect can get the firmware's stale card-detect poll.
        // The firmware starts a fresh poll as it answers, so the recheck sees the card.
        var host = new FakeHost();
        host.EnqueueResponse("Error !! No SD Card Detected", "**ERROR: -200,\"Execution error\"");
        host.EnqueueResponse("1000,2000");
        var ops = new SdCardOperations(host);

        var storage = await ops.GetSdCardStorageAsync();

        Assert.Equal(1000L, storage.FreeBytes);
        Assert.Equal(2000L, storage.TotalBytes);
        Assert.Equal(2, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_StaleNoCardAnswer_WaitsTheRecheckDelayBeforeAskingAgain()
    {
        // 100 ms (the transient retry) is too soon for a detect poll that backs off to 5 s; the
        // recheck has its own delay, and the second query must not go out before it has passed.
        var clock = new FakeTimeProvider();
        var host = new FakeHost
        {
            TimeProvider = clock,
            SdInterfaceSettleDelay = TimeSpan.Zero,
            SdNoCardRecheckDelay = TimeSpan.FromSeconds(1),
        };
        host.EnqueueResponse("Error !! No SD Card Detected", "**ERROR: -200,\"Execution error\"");
        host.EnqueueResponse("1000,2000");
        var ops = new SdCardOperations(host);

        var query = ops.GetSdCardStorageAsync();
        Assert.False(query.IsCompleted);
        Assert.Equal(1, host.ExchangeCount);

        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(query.IsCompleted);
        Assert.Equal(1, host.ExchangeCount);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        var storage = await query.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1000L, storage.FreeBytes);
        Assert.Equal(2, host.ExchangeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleNoCardAnswer_UntilTheNextFiveSecondPoll_IsOutlastedByTheRechecks(bool storage)
    {
        // Firmware before v3.9.0 does not start a fresh card-detect poll when it answers "no
        // card", and its poll backs off to once every 5 s. A card inserted just after a negative
        // poll is reported missing until the next one, so the rechecks must span more than 5 s.
        var clock = new FakeTimeProvider();
        var start = clock.GetUtcNow();
        var host = new FakeHost
        {
            TimeProvider = clock,
            SdInterfaceSettleDelay = TimeSpan.Zero,
            SdNoCardRecheckDelay = TimeSpan.FromSeconds(1),
        };
        host.Responder = () => clock.GetUtcNow() - start < TimeSpan.FromSeconds(5)
            ? new[] { "Error !! No SD Card Detected", "**ERROR: -200,\"Execution error\"", NoErrorTerminator }
            : storage
                ? new[] { "1000,2000" }
                : new[] { "Daqifi/a.bin 10", NoErrorTerminator };
        var ops = new SdCardOperations(host);

        Task query = storage ? ops.GetSdCardStorageAsync() : ops.GetSdCardFilesAsync();

        // Pumped rather than advanced in a tight loop: each recheck schedules its next delay on a
        // continuation, and an Advance that runs before that continuation has registered the
        // delay moves the clock past nothing, leaving the query waiting on time that never comes.
        await FakeClockPump.UntilAsync(clock, query, TimeSpan.FromSeconds(1), "the rechecks never outlasted the stale answer");

        await query;
        Assert.True(clock.GetUtcNow() - start >= TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task GetSdCardFilesAsync_StaleNoCardAnswer_RechecksAndReturnsTheListing()
    {
        // #896, listing path: a stale "no card" must not reach the caller as a missing card when
        // the next answer lists the files.
        var host = new FakeHost();
        host.EnqueueResponse("Error !! No SD Card Detected", "**ERROR: -200,\"Execution error\"", NoErrorTerminator);
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Equal(new[] { "a.bin" }, files.Select(f => f.FileName));
        Assert.Equal(2, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_StaleNoCardThenTransientError_StillGetsItsTransientRetry()
    {
        // The two schedules are counted apart: a recheck that lands on a -200 still gets the
        // ordinary transient retry rather than surfacing the error.
        var host = new FakeHost();
        host.EnqueueResponse("Error !! No SD Card Detected", NoErrorTerminator);
        host.EnqueueResponse("**ERROR: -200,\"Execution error\"", NoErrorTerminator);
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Single(files);
        Assert.Equal(3, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_UnparseableResponse_ThrowsOperationExceptionWithoutRetrying()
    {
        // Garbage with no SCPI error in it is not the transient case, so it must not spend a retry.
        var host = new FakeHost();
        host.EnqueueResponse("not a space report");
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => ops.GetSdCardStorageAsync());

        Assert.Equal(1, host.ExchangeCount);
        Assert.Null(ex.LastScpiError);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WhileLogging_ThrowsBusy()
    {
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("busy.bin");

        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.GetSdCardStorageAsync());
        Assert.Equal(0, host.ExchangeCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WasStreaming_ResumesStreamingAfterTheLanRestore()
    {
        // #533: the storage query is one of the bench-reproduced culprits — it must not leave a
        // concurrent live capture stalled.
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse("1000,2000");
        var ops = new SdCardOperations(host);

        await ops.GetSdCardStorageAsync();

        Assert.True(host.IsStreaming);
        Assert.Equal(1, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WasNotStreaming_LeavesStreamingOff()
    {
        var host = new FakeHost { IsStreaming = false };
        host.EnqueueResponse("1000,2000");
        var ops = new SdCardOperations(host);

        await ops.GetSdCardStorageAsync();

        Assert.False(host.IsStreaming);
        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WasStreaming_RestoresOnceEvenAcrossARetry()
    {
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse("**ERROR: -200,\"Execution error\"");
        host.EnqueueResponse("1000,2000");
        var ops = new SdCardOperations(host);

        await ops.GetSdCardStorageAsync();

        Assert.Equal(2, host.ExchangeCount);
        Assert.Equal(1, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WasStreaming_RestoresEvenWhenTheResponseIsUnparseable()
    {
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse("not a space report");
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardOperationException>(() => ops.GetSdCardStorageAsync());

        Assert.Equal(1, host.StartStreamingCallCount);
    }

    #endregion

    #region CheckSdCardSpaceAsync

    [Fact]
    public async Task CheckSdCardSpaceAsync_NearlyFull_RaisesTheWarningAndStillReturns()
    {
        // Advisory only: the warning fires but the caller is never blocked.
        var host = new FakeHost();
        host.EnqueueResponse("1024,2097152000");
        var ops = new SdCardOperations(host);

        var result = await ops.CheckSdCardSpaceAsync();

        Assert.True(result.IsNearlyFull);
        var warning = Assert.Single(host.LowSpaceWarnings);
        Assert.Same(result, warning.Result);
    }

    [Fact]
    public async Task CheckSdCardSpaceAsync_AmpleSpace_RaisesNothing()
    {
        var host = new FakeHost();
        host.EnqueueResponse("2000000000,2097152000");
        var ops = new SdCardOperations(host);

        var result = await ops.CheckSdCardSpaceAsync();

        Assert.False(result.ShouldWarn);
        Assert.Empty(host.LowSpaceWarnings);
    }

    #endregion

    #region SetSdCardMinimumFreeSpaceAsync

    private const string MinFreeQuery = "SYSTem:STORage:SD:MINFree?";

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_SetsAndReadsTheFloorBackInOneExchange()
    {
        var host = new FakeHost();
        host.EnqueueResponse("52428800");
        var ops = new SdCardOperations(host);

        await ops.SetSdCardMinimumFreeSpaceAsync(52_428_800);

        // No bus switch and no stop: it is a config write, and the stop is device-wide.
        Assert.Equal(
            new[]
            {
                "exchange:begin",
                "send:SYSTem:STORage:SD:MINFree 52428800",
                "send:" + MinFreeQuery,
                "exchange:end",
            },
            host.Calls);
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_ConfirmsTheLargestValue()
    {
        var host = new FakeHost();
        host.EnqueueResponse("9223372036854775807");

        await new SdCardOperations(host).SetSdCardMinimumFreeSpaceAsync(long.MaxValue);
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_AnErrorLineBesideTheRightFloor_IsNotItsOwn()
    {
        // The stop that pauses a live stream can be answered inside this exchange.
        var host = new FakeHost();
        host.EnqueueResponse("**ERROR: -200, \"Execution error\"", "1024");

        await new SdCardOperations(host).SetSdCardMinimumFreeSpaceAsync(1024);
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_NoAnswer_Throws()
    {
        var host = new FakeHost();
        host.EnqueueResponse();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => new SdCardOperations(host).SetSdCardMinimumFreeSpaceAsync(1024));

        Assert.Contains("did not answer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_ADifferentFloor_Throws()
    {
        var host = new FakeHost();
        host.EnqueueResponse("0");

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => new SdCardOperations(host).SetSdCardMinimumFreeSpaceAsync(1024));

        Assert.Contains("reports 0", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_Refused_CarriesTheScpiError()
    {
        const string refusal = "**ERROR: -113, \"Undefined header\"";
        var host = new FakeHost();
        host.EnqueueResponse(refusal, refusal);

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => new SdCardOperations(host).SetSdCardMinimumFreeSpaceAsync(1024));

        Assert.Equal(refusal, ex.LastScpiError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SetSdCardMinimumFreeSpaceAsync_ALiveStream_IsPausedAndResumed(bool confirmed)
    {
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse(confirmed ? "1024" : "0");
        var ops = new SdCardOperations(host);

        if (confirmed)
        {
            await ops.SetSdCardMinimumFreeSpaceAsync(1024);
        }
        else
        {
            await Assert.ThrowsAsync<SdCardOperationException>(() => ops.SetSdCardMinimumFreeSpaceAsync(1024));
        }

        var calls = host.Calls;
        Assert.Equal("send:SYSTem:StopStreamData", calls[0]);
        Assert.Equal("exchange:begin", calls[1]);
        Assert.Equal(1, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_DuringALog_DoesNotStopIt()
    {
        var host = new FakeHost { TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("session.bin");
        var before = host.Calls.Count;
        host.EnqueueResponse("1024");

        await ops.SetSdCardMinimumFreeSpaceAsync(1024);

        Assert.DoesNotContain("send:SYSTem:StopStreamData", host.Calls.Skip(before));
        Assert.True(host.IsLoggingToSdCard);
        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_WhileALogIsStarting_DoesNotStopIt()
    {
        // The stream flag still describes the live stream the start is replacing, so it alone
        // would have this call send a stop into the middle of the start sequence.
        var clock = new FakeTimeProvider();
        var host = new FakeHost { IsStreaming = true, TimeProvider = clock };
        var ops = new SdCardOperations(host);
        using var cts = new CancellationTokenSource();
        var start = ops.StartSdCardLoggingAsync("session.bin", cancellationToken: cts.Token);
        host.EnqueueResponse("1024");

        // The start stops the live stream itself before it reads the error queue (#1086); what
        // matters is that this call adds no stop of its own.
        var sentByStart = host.Calls.Count;
        await ops.SetSdCardMinimumFreeSpaceAsync(1024);

        Assert.DoesNotContain("send:SYSTem:StopStreamData", host.Calls.Skip(sentByStart));

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_NegativeOnADisconnectedDevice_ReportsTheArgument()
    {
        // Argument validation deliberately precedes the connection check, so misuse surfaces the
        // same exception type regardless of connection state. Which check wins is invisible unless
        // both would fire.
        var host = new FakeHost { IsConnected = false };
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ops.SetSdCardMinimumFreeSpaceAsync(-1));
        Assert.Equal("bytes", ex.ParamName);
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_Disconnected_Throws()
    {
        var host = new FakeHost { IsConnected = false };
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => ops.SetSdCardMinimumFreeSpaceAsync(1024));
        Assert.Empty(host.Calls);
    }

    #endregion

    #region Logging sessions

    [Fact]
    public async Task StartSdCardLoggingAsync_OverWifi_RefusesRatherThanCuttingTheLink()
    {
        var host = new FakeHost { IsUsbConnection = false };
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardRequiresUsbException>(() => ops.StartSdCardLoggingAsync());
        Assert.Empty(host.Calls);
    }

    [Theory]
    [InlineData(SdCardLogFormat.Protobuf, ".bin")]
    [InlineData(SdCardLogFormat.Json, ".json")]
    [InlineData(SdCardLogFormat.Csv, ".csv")]
    public async Task StartSdCardLoggingAsync_AutoNamesWithTheFormatsExtension(
        SdCardLogFormat format, string expectedExtension)
    {
        var host = new FakeHost();
        var ops = new SdCardOperations(host);

        var session = await ops.StartSdCardLoggingAsync(format: format);

        Assert.Equal(format, session.Format);
        Assert.StartsWith("log_", session.FileName, StringComparison.Ordinal);
        Assert.EndsWith(expectedExtension, session.FileName, StringComparison.Ordinal);
        Assert.Contains("send:SYSTem:STORage:SD:FILE \"" + session.FileName + "\"", host.Calls);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("th-TH")] // Buddhist calendar: 2026 is the year 2569
    [InlineData("fa-IR")] // Persian calendar: the month and the day differ too
    public async Task StartSdCardLoggingAsync_AutoNamesWithTheSameDateInEveryCulture(string culture)
    {
        var host = new FakeHost { TimeProvider = new FixedDateTimeProvider() };
        var ops = new SdCardOperations(host);

        var originalCulture = CultureInfo.CurrentCulture;
        string fileName;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            fileName = (await ops.StartSdCardLoggingAsync().WaitAsync(TimeSpan.FromSeconds(15))).FileName;
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        Assert.Equal("log_20261223_101010.bin", fileName);
        Assert.Equal(
            new DateTime(2026, 12, 23, 10, 10, 10),
            SdCardFileListParser.TryParseDateFromLogFileName(fileName));
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_LeavesTheEnabledChannelsAlone()
    {
        var host = new FakeHost { SampleRateHz = 250 };
        var ops = new SdCardOperations(host);

        await ops.StartSdCardLoggingAsync("data.bin");

        Assert.DoesNotContain(host.Calls, c => c.StartsWith("send:ENAble:VOLTage:DC", StringComparison.Ordinal));
        Assert.Contains("send:SYSTem:StartStreamData 250", host.Calls);
        Assert.True(host.IsStreaming);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_SendsTheRateLeftByTheInheritedRateCheck()
    {
        // #960 review: a rate inherited from a faster USB stream is checked against the SD
        // configuration once, before the start, and the start carries whatever the check left.
        var host = new FakeHost { SampleRateHz = 10000, InheritedRateLoweredTo = 7900 };
        var ops = new SdCardOperations(host);

        await ops.StartSdCardLoggingAsync("data.bin");

        Assert.Equal(new[] { 10000 }, host.InheritedRateChecks);
        Assert.Contains("send:SYSTem:StartStreamData 7900", host.Calls);
        Assert.DoesNotContain("send:SYSTem:StartStreamData 10000", host.Calls);
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_OverWifi_DoesNotReEnableLan()
    {
        // #327: a session that logged over USB, disconnected, and came back over WiFi could
        // otherwise call this and cut itself off — LAN:ENAbled 1 re-initializes the WiFi module.
        var host = new FakeHost { IsUsbConnection = false };
        var ops = new SdCardOperations(host);

        await ops.StopSdCardLoggingAsync();

        // The format restore applies on every transport — the firmware's encoding is global —
        // so it is here too, while LAN:ENAbled 1 is not.
        Assert.Equal(
            new[] { "send:" + StopStreaming, "send:" + SetProtobufFormat, "send:" + DisableSd },
            host.Calls);
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_WhenTheStopFails_LeavesTheSessionRunning()
    {
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("data.bin");
        host.ThrowOnSend = (StopStreaming, new IOException("gone"));

        await Assert.ThrowsAsync<IOException>(() => ops.StopSdCardLoggingAsync());

        Assert.True(host.IsLoggingToSdCard);
        Assert.True(host.IsStreaming);
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_WhenALaterCommandFails_TheSessionHasStillEnded()
    {
        // The stop went out, and the firmware closes the log on the stop itself. Calling
        // StopSdCardLoggingAsync again still sends the whole sequence.
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("data.bin");
        host.ThrowOnSend = (DisableSd, new IOException("gone"));

        await Assert.ThrowsAsync<IOException>(() => ops.StopSdCardLoggingAsync());

        Assert.False(host.IsLoggingToSdCard);
        Assert.False(host.IsStreaming);
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_ClearsTheBusyState()
    {
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("data.bin");
        Assert.True(host.IsLoggingToSdCard);

        await ops.StopSdCardLoggingAsync();

        Assert.False(host.IsLoggingToSdCard);
    }

    [Theory]
    [InlineData(SdCardLogFormat.Json)]
    [InlineData(SdCardLogFormat.Csv)]
    [InlineData(SdCardLogFormat.Protobuf)]
    public async Task StopSdCardLoggingAsync_RestoresTheProtobufStreamFormat(SdCardLogFormat format)
    {
        // #851 (b): the start sets SYSTem:STReam:FORmat to the log format and the firmware keeps
        // one encoding for every interface, so a stop that did not set it back left live
        // streaming emitting JSON or CSV text that the protobuf consumer drops. The restore runs
        // for every format, Protobuf included, because the flag the library holds is the format
        // it asked for, not the format the device is in.
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("data." + format, format: format);
        var callsBeforeTheStop = host.Calls;

        await ops.StopSdCardLoggingAsync();

        Assert.Equal(
            callsBeforeTheStop.Concat(new[]
            {
                "send:" + StopStreaming,
                "send:" + SetProtobufFormat,
                "send:" + DisableSd,
                "send:SYSTem:STReam:INTerface 0",
                "send:" + EnableLan,
            }),
            host.Calls);
        Assert.False(host.IsStreaming);
    }

    #endregion

    #region DeleteSdCardFileAsync

    [Fact]
    public async Task DeleteSdCardFileAsync_DeletesThenRelistsInTheSameExchange()
    {
        var host = new FakeHost();
        // The delete refresh now carries the same transport terminator the read
        // path uses, so the canned reply must too -- it is what proves the
        // exchange finished rather than being cut short.
        host.EnqueueResponse("Daqifi/keep.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.DeleteSdCardFileAsync("gone.bin");

        Assert.Equal(
            new[]
            {
                "send:" + StopStreaming,
                // The error queue is read empty in the same exclusive block, so the queue
                // reply ending the exchange is its own (#1145).
                "exclusive:begin",
                "drain",
                "exchange:begin",
                "send:" + DisableLan,
                "send:" + EnableSd,
                "send:SYSTem:STORage:SD:DELete \"gone.bin\"",
                "send:" + ListFiles,
                "send:" + SystemError,
                "send:" + DisableSd,
                "send:" + EnableLan,
                "exchange:end",
                "exclusive:end",
                // Outside the exchange, and read-only, exactly as on the read path: the
                // relist is judged by the same verdict, so it asks the same question
                // about the end-of-listing marker (#942).
                "supports:" + DeviceFeature.SdListingEndMarker,
            },
            host.Calls);
        Assert.Equal("keep.bin", Assert.Single(ops.SdCardFiles).FileName);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_RelistRetryError_IsNotBlamedOnTheDelete()
    {
        // The delete SUCCEEDED -- its exchange came back with no error at all,
        // just an unterminated listing. The relist-only retry then hits a
        // transient bus error of its own. That error belongs to a LIST that
        // never carried a DELETE, so it must not be reported as "the delete
        // operation failed"; the honest answer is that the listing failed,
        // in the words the read path uses for the same reply (#942: one
        // verdict for both paths, so this is no longer reported as an
        // incomplete listing while the read path called it a list error).
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/keep.bin 10");                         // no terminator
        host.EnqueueResponse("**ERROR: -200,\"Execution error\"", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => ops.DeleteSdCardFileAsync("gone.bin"));

        Assert.DoesNotContain("delete operation failed", ex.Message);
        Assert.Contains("list operation failed", ex.Message);
        Assert.Empty(ops.SdCardFiles);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WhileLogging_ThrowsBusy()
    {
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("busy.bin");

        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.DeleteSdCardFileAsync("gone.bin"));
        Assert.Equal(0, host.ExchangeCount);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WasStreaming_ResumesStreamingAfterTheLanRestore()
    {
        // #533
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse("Daqifi/keep.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.DeleteSdCardFileAsync("gone.bin");

        Assert.True(host.IsStreaming);
        Assert.Equal(1, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WasNotStreaming_LeavesStreamingOff()
    {
        var host = new FakeHost { IsStreaming = false };
        host.EnqueueResponse("Daqifi/keep.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.DeleteSdCardFileAsync("gone.bin");

        Assert.False(host.IsStreaming);
        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_RelistFindsNoDirectory_StillThrowsDirectoryNotFound()
    {
        // #730 changes the READ path only. The delete keeps the exception, because the
        // two calls ask the device different questions. A listing asks "what is on the
        // card?", and "no directory" answers it: nothing. A delete asks "is the file I
        // named gone?", and it answers that from the relist in the same exchange. A
        // directory that disappeared between the DELETE and the LIST leaves that
        // question open, so the delete reports it instead of writing an empty list it
        // never confirmed into the cache.
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/keep.bin 10", NoErrorTerminator);
        host.EnqueueResponse("[Error:5]Failed to open directory [DAQiFi]", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        var ex = await Assert.ThrowsAsync<SdCardDirectoryNotFoundException>(
            () => ops.DeleteSdCardFileAsync("gone.bin"));

        Assert.Equal("DAQiFi", ex.DirectoryPath);
        // The cache still holds what the last trusted listing saw.
        Assert.Equal("keep.bin", Assert.Single(ops.SdCardFiles).FileName);
    }

    [Theory]
    [InlineData("[Error:5]Failed to open directory /Daqifi")]
    [InlineData("[Error:5]Failed to open directory []")]
    public async Task DeleteSdCardFileAsync_NotFoundLineNamesNoDirectory_LeavesTheDirectoryPathNull(string line)
    {
        // The older phrasing has no bracketed path: the only brackets are the error prefix's, and
        // "Error:5" is not a directory.
        var host = new FakeHost();
        host.EnqueueResponse(line, NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<SdCardDirectoryNotFoundException>(
            () => ops.DeleteSdCardFileAsync("gone.bin"));

        Assert.Null(ex.DirectoryPath);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WasStreaming_RestoresEvenWhenTheDeleteFails()
    {
        var host = new FakeHost { IsStreaming = true };
        host.EnqueueResponse("**ERROR: -200,\"Execution error\"", NoErrorTerminator);
        host.EnqueueResponse("**ERROR: -200,\"Execution error\"", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardOperationException>(() => ops.DeleteSdCardFileAsync("gone.bin"));

        Assert.Equal(1, host.StartStreamingCallCount);
    }

    #endregion

    #region Start sequence cleanup and gating (#941)

    /// <summary>
    /// The start sequence on a device with digital channels: seven commands (the analog mask is
    /// the sixth and the digital port enable the seventh, #1100), each followed by a cancellable spacing delay, then the start itself.
    /// </summary>
    private const int SpacedStartCommands = 7;

    /// <summary>A host whose device has described one analog and one digital channel, both off.</summary>
    private static FakeHost HostWithChannels()
    {
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        host.Channels.Add(new AnalogChannel(0));
        host.Channels.Add(new DigitalChannel(0));
        return host;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task StartSdCardLoggingAsync_CanceledAfterEachCommand_SendsTheStopSequenceAndThrows(
        int commandsBeforeCancel)
    {
        // #941: the spacing delay after each command is where a cancellation lands. Whatever
        // had been sent by then stayed sent — LAN off, SD storage on, the stream possibly routed
        // to the card in a text format — while Core reported an idle device.
        using var cts = new CancellationTokenSource();
        var sent = 0;
        var host = HostWithChannels();
        host.AfterSend = _ =>
        {
            if (++sent == commandsBeforeCancel)
            {
                cts.Cancel();
            }
        };
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ops.StartSdCardLoggingAsync("data.csv", format: SdCardLogFormat.Csv, cts.Token));

        // The drain that empties the error queue comes before the first command (#1086).
        var calls = host.Calls;
        Assert.Equal("drain", calls[0]);
        Assert.Equal(1 + commandsBeforeCancel + StopSequence.Length, calls.Count);
        Assert.Equal(StopSequence, calls.Skip(1 + commandsBeforeCancel));
        Assert.DoesNotContain(calls, c => c.StartsWith("send:SYSTem:StartStreamData", StringComparison.Ordinal));
        Assert.False(host.IsLoggingToSdCard);
        Assert.False(host.IsStreaming);
    }

    [Fact]
    public async Task StartSequence_HasTheNumberOfSpacedCommandsTheCancellationTheoryCovers()
    {
        // Keeps the theory above honest: if a command is added to the sequence, the theory must
        // gain a case for cancelling after it. The three drains, one of them ahead of the start, are not sends.
        var host = HostWithChannels();
        var ops = new SdCardOperations(host);

        await ops.StartSdCardLoggingAsync("data.bin");

        var calls = host.Calls;
        Assert.Equal(SpacedStartCommands + 1, calls.Count(c => c.StartsWith("send:", StringComparison.Ordinal)));
        Assert.Equal(SpacedStartCommands + 4, calls.Count);
    }

    [Theory]
    [InlineData(DisableLan)]
    [InlineData(EnableSd)]
    [InlineData("SYSTem:STReam:INTerface 2")]
    [InlineData("SYSTem:STReam:FORmat 1")]
    [InlineData("SYSTem:StartStreamData 100")]
    public async Task StartSdCardLoggingAsync_SendFails_SendsTheStopSequenceAndThrowsTheOriginal(
        string failingCommand)
    {
        var failure = new IOException("the write failed");
        var host = new FakeHost
        {
            IsUsbConnection = true,
            TimeProvider = new NoWaitTimeProvider(),
            ThrowOnSend = (failingCommand, failure),
        };
        var ops = new SdCardOperations(host);

        var thrown = await Assert.ThrowsAsync<IOException>(
            () => ops.StartSdCardLoggingAsync("data.json", format: SdCardLogFormat.Json));

        Assert.Same(failure, thrown);
        var calls = host.Calls;
        Assert.Equal(StopSequence, calls.Skip(calls.Count - StopSequence.Length));
        Assert.False(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_SendFailsAndSoDoesTheCleanup_ThrowsTheOriginal()
    {
        // The link is what failed, so the stop sequence cannot go out either. The caller must
        // still see the start's own exception, and the card must not stay refused afterwards.
        var failure = new IOException("the link is gone");
        var host = new FakeHost
        {
            TimeProvider = new NoWaitTimeProvider(),
            SdInterfaceSettleDelay = TimeSpan.Zero,
        };
        host.AfterSend = _ => host.ThrowOnEverySend = failure;
        var ops = new SdCardOperations(host);

        var thrown = await Assert.ThrowsAsync<IOException>(
            () => ops.StartSdCardLoggingAsync("data.bin"));

        Assert.Same(failure, thrown);
        Assert.Equal(new[] { "drain", "send:" + DisableLan }, host.Calls);

        host.AfterSend = null;
        host.ThrowOnEverySend = null;
        host.EnqueueResponse(NoErrorTerminator);
        await ops.GetSdCardFilesAsync();
    }

    [Fact]
    public async Task SdOperations_DuringTheStartSequence_AreRefusedAsBusy()
    {
        // #941: IsLoggingToSdCard only turns true after the last command, so a list, delete,
        // format or download used to be admitted mid-sequence — and each ends by switching SD
        // storage off and the LAN back on, under a start that then reported success.
        using var cts = new CancellationTokenSource();
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new FakeTimeProvider() };
        var ops = new SdCardOperations(host);

        // The clock never moves, so the start parks in the spacing delay after its first command.
        var start = ops.StartSdCardLoggingAsync("data.bin", cancellationToken: cts.Token);
        Assert.False(start.IsCompleted);
        Assert.False(host.IsLoggingToSdCard);
        var sentByStart = host.Calls;
        Assert.Equal(new[] { "drain", "send:" + DisableLan }, sentByStart);

        // Bounded, because an operation that is wrongly admitted parks on the same stopped
        // clock: the bound turns that regression into a failure rather than a hung run.
        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.GetSdCardFilesAsync().WaitAsync(ParkedTestBudget));
        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.GetSdCardStorageAsync().WaitAsync(ParkedTestBudget));
        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.DeleteSdCardFileAsync("old.bin").WaitAsync(ParkedTestBudget));
        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget));
        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.DownloadSdCardFileAsync("old.bin", new MemoryStream()).WaitAsync(ParkedTestBudget));

        // Refused before anything went out — no stop, no bus switch.
        Assert.Equal(sentByStart, host.Calls);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_DuringTheStartSequence_IsRefusedAndLeavesTheStartAlone()
    {
        // The stop wrote its bus mode without checking it: mid-start, IsLoggingToSdCard was still
        // false, so the stop ended in LanActive and list/delete/download/format were admitted
        // again under a start that kept sending commands (a hole in #941's guarantee).
        var clock = new FakeTimeProvider();
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = clock };
        var ops = new SdCardOperations(host);

        // The clock has not moved, so the start parks in the spacing delay after its first command.
        var start = ops.StartSdCardLoggingAsync("data.bin");
        Assert.False(start.IsCompleted);
        var sentByStart = host.Calls;

        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.StopSdCardLoggingAsync().WaitAsync(ParkedTestBudget));

        // Refused before anything went out, and the bus is still the start's.
        Assert.Equal(sentByStart, host.Calls);
        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.GetSdCardFilesAsync().WaitAsync(ParkedTestBudget));

        // The start runs on to a recording that still holds the bus.
        for (var i = 0; i < 1000 && !start.IsCompleted; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }

        var session = await start.WaitAsync(ParkedTestBudget);
        Assert.Equal("data.bin", session.FileName);
        Assert.True(host.IsLoggingToSdCard);
        Assert.DoesNotContain("send:" + StopStreaming, host.Calls);
        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.GetSdCardFilesAsync().WaitAsync(ParkedTestBudget));

        // Once it is recording, a stop is admitted and ends it.
        await ops.StopSdCardLoggingAsync();
        Assert.False(host.IsLoggingToSdCard);
        Assert.Contains("send:" + StopStreaming, host.Calls);
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_DuringAnotherStop_IsRefusedAndKeepsTheBusUntilTheFirstEnds()
    {
        // A stop claimed LogEnding even from LogEnding, so two stops ran the sequence at once and
        // the first to finish released the bus: a new start was admitted while the other stop
        // still had storage-off and USB-routing commands to send under it.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("first.bin");

        // The first stop is held at its first command while the overlapping callers run.
        Exception? overlappingStop = null;
        Task? startDuringStop = null;
        Task? listDuringStop = null;
        var gated = false;
        host.AfterSend = data =>
        {
            if (gated || data != StopStreaming)
            {
                return;
            }

            gated = true;
            try
            {
                ops.StopSdCardLoggingAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                overlappingStop = ex;
            }

            startDuringStop = ops.StartSdCardLoggingAsync("second.bin");
            listDuringStop = ops.GetSdCardFilesAsync();
        };

        await ops.StopSdCardLoggingAsync();

        Assert.True(gated);
        Assert.IsType<SdCardBusyException>(overlappingStop);
        await Assert.ThrowsAsync<SdCardBusyException>(() => startDuringStop!.WaitAsync(ParkedTestBudget));
        await Assert.ThrowsAsync<SdCardBusyException>(() => listDuringStop!.WaitAsync(ParkedTestBudget));

        // One stop sequence went out, and nothing of the refused start.
        Assert.Single(host.Calls, c => c == "send:" + StopStreaming);
        Assert.DoesNotContain(host.Calls, c => c.Contains("second.bin", StringComparison.Ordinal));
        Assert.False(host.IsLoggingToSdCard);

        // Once the first stop has finished, the bus is free for the next log.
        host.AfterSend = null;
        var next = await ops.StartSdCardLoggingAsync("third.bin");
        Assert.Equal("third.bin", next.FileName);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_DuringAnotherStart_IsRefusedAndLeavesTheFirstAlone()
    {
        // The start did not go through its own gate: a second start was admitted mid-sequence,
        // and when it was cancelled its cleanup sent the stop sequence under the first.
        var clock = new FakeTimeProvider();
        var host = new FakeHost { TimeProvider = clock };
        var ops = new SdCardOperations(host);
        var first = ops.StartSdCardLoggingAsync("first.bin");
        Assert.False(first.IsCompleted);
        var sentByFirst = host.Calls;

        using var cancelled = new CancellationTokenSource();
        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.StartSdCardLoggingAsync("second.bin", cancellationToken: cancelled.Token)
                .WaitAsync(ParkedTestBudget));

        // Refused before anything went out: no command of its own, and no stop sequence.
        Assert.Equal(sentByFirst, host.Calls);

        // The first start runs on to a recording.
        // Each step waits for the continuation to register its next delay before the clock moves.
        for (var i = 0; i < 1000 && !first.IsCompleted; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5);
        }

        var session = await first.WaitAsync(ParkedTestBudget);
        Assert.Equal("first.bin", session.FileName);
        Assert.True(host.IsLoggingToSdCard);
        Assert.DoesNotContain("send:" + StopStreaming, host.Calls);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_WhileRecording_IsRefusedAndLeavesTheRecordingAlone()
    {
        var host = new FakeHost { TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("first.bin");
        var sentByFirst = host.Calls;

        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.StartSdCardLoggingAsync("second.bin"));

        Assert.Equal(sentByFirst, host.Calls);
        Assert.True(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_AfterTheLogWasStopped_StartsAgain()
    {
        var host = new FakeHost { TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("first.bin");
        await ops.StopSdCardLoggingAsync();

        await ops.StartSdCardLoggingAsync("second.bin");

        Assert.True(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_AfterTheLogWasEndedByARawStop_StartsAgain()
    {
        var host = new FakeHost { TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("first.bin");
        host.IsStreaming = false;

        await ops.StartSdCardLoggingAsync("second.bin");

        Assert.True(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_CanceledWithALiveStreamRunning_ResumesTheStream()
    {
        // The cleanup is the stop sequence, and its StopStreamData also silences a live USB
        // stream that was running before the start. Its consumer must not go quiet for good.
        using var cts = new CancellationTokenSource();
        var host = new FakeHost { IsStreaming = true, TimeProvider = new NoWaitTimeProvider() };
        host.AfterSend = data =>
        {
            if (data == DisableLan)
            {
                cts.Cancel();
            }
        };
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ops.StartSdCardLoggingAsync("data.bin", cancellationToken: cts.Token));

        // The start stops the live stream itself before it reads the error queue (#1086).
        Assert.Equal(
            new[] { "send:" + StopStreaming, "drain", "send:" + DisableLan }
                .Concat(StopSequence)
                .Append("send:SYSTem:StartStreamData 100"),
            host.Calls);
        Assert.Equal(1, host.StartStreamingCallCount);
        Assert.True(host.IsStreaming);
        Assert.False(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_SendFailsWithALiveStreamRunning_ResumesAndThrowsTheOriginal()
    {
        var failure = new IOException("the write failed");
        var host = new FakeHost
        {
            IsStreaming = true,
            TimeProvider = new NoWaitTimeProvider(),
            ThrowOnSend = (EnableSd, failure),
        };
        var ops = new SdCardOperations(host);

        var thrown = await Assert.ThrowsAsync<IOException>(() => ops.StartSdCardLoggingAsync("data.bin"));

        Assert.Same(failure, thrown);
        Assert.Equal(1, host.StartStreamingCallCount);
        Assert.True(host.IsStreaming);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_CanceledWithNoStreamRunning_StartsNone()
    {
        using var cts = new CancellationTokenSource();
        var host = new FakeHost { IsStreaming = false, TimeProvider = new NoWaitTimeProvider() };
        host.AfterSend = data =>
        {
            if (data == DisableLan)
            {
                cts.Cancel();
            }
        };
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ops.StartSdCardLoggingAsync("data.bin", cancellationToken: cts.Token));

        Assert.Equal(0, host.StartStreamingCallCount);
        Assert.False(host.IsStreaming);
    }

    [Fact]
    public async Task SdOperations_AfterACanceledStart_AreAdmittedAgain()
    {
        using var cts = new CancellationTokenSource();
        var host = new FakeHost { TimeProvider = new NoWaitTimeProvider() };
        host.AfterSend = data =>
        {
            if (data == EnableSd)
            {
                cts.Cancel();
            }
        };
        var ops = new SdCardOperations(host);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ops.StartSdCardLoggingAsync("data.bin", cancellationToken: cts.Token));
        host.AfterSend = null;

        host.EnqueueResponse(NoErrorTerminator);
        await ops.GetSdCardFilesAsync();
    }

    [Fact]
    public async Task SdOperations_AfterALogEndedByARawStop_AreAdmittedAgain()
    {
        // A recording can end without EndLoggingSession: re-initialization and a raw
        // StopStreamData end the stream session directly. The bus record must follow the
        // session rather than refuse the card for the rest of the connection.
        var host = new FakeHost { TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("data.bin");
        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.GetSdCardFilesAsync());

        host.IsStreaming = false;

        host.EnqueueResponse(NoErrorTerminator);
        await ops.GetSdCardFilesAsync();
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_StopCannotBeSent_LeavesTheCardWithTheLog()
    {
        var host = new FakeHost { TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("data.bin");
        host.ThrowOnSend = (StopStreaming, new IOException("the write failed"));

        await Assert.ThrowsAsync<IOException>(() => ops.StopSdCardLoggingAsync());

        Assert.True(host.IsLoggingToSdCard);
        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.GetSdCardFilesAsync());
    }

    /// <summary>
    /// A clock whose timers are due at once, so the fixed 100 ms spacing between the start
    /// sequence's commands costs a test nothing while a cancelled token still stops the delay.
    /// </summary>
    private sealed class NoWaitTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }

    /// <summary>
    /// A clock at 2026-12-23 10:10:10 in a zone of its own (UTC), whose waits end at once.
    /// </summary>
    private sealed class FixedDateTimeProvider : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => new(2026, 12, 23, 10, 10, 10, TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }

    #endregion

    #region FormatSdCardAsync

    private const string FormatStatusQuery = "SYSTem:STORage:SD:FORmat?";

    /// <summary>The bus hand-back after a format over USB: SD storage off, then the LAN on.</summary>
    private static readonly string[] FormatHandBack = { "send:" + DisableSd, "send:" + EnableLan };

    /// <summary>
    /// A host for the format tests: no settle wait, and a clock on which each poll delay passes
    /// at once while still counting toward the format's time limit.
    /// </summary>
    private static FakeHost FormatHost(bool usb = true) => new()
    {
        IsUsbConnection = usb,
        SdInterfaceSettleDelay = TimeSpan.Zero,
        TimeProvider = new SkippingTimeProvider(),
    };

    [Fact]
    public async Task FormatSdCardAsync_OverUsb_DropsLanFirst_WaitsForTheFormat_ThenHandsTheBusBack()
    {
        // #941: the format used to return straight after the command with SD storage left on and
        // the LAN never dropped. The device refuses SD:ENAble 0 while it formats, so the hand-back
        // waits for FORmat? to stop answering "running".
        var host = FormatHost();
        host.EnqueueResponse("1,0");
        host.EnqueueResponse("1,40");
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);

        await ops.FormatSdCardAsync();

        Assert.Equal(
            new[]
            {
                "send:" + StopStreaming,
                // The queue read empty first, in the same exclusive block, so the SYSTem:ERRor?
                // after the format pops the format's own verdict (#991).
                "exclusive:begin",
                "drain",
                "exchange:begin",
                "send:" + DisableLan,
                "send:" + EnableSd,
                "send:" + FormatCard,
                "send:" + SystemError,
                "send:" + FormatStatusQuery,
                "exchange:end",
                "exclusive:end",
                "exchange:begin",
                "send:" + FormatStatusQuery,
                "exchange:end",
                "exchange:begin",
                "send:" + FormatStatusQuery,
                "exchange:end",
                "send:" + DisableSd,
                "send:" + EnableLan,
            },
            host.Calls);
    }

    [Fact]
    public async Task FormatSdCardAsync_OverWifi_LeavesTheLanAlone()
    {
        // The SD reply routes over the TCP link itself, so the LAN is neither dropped nor
        // re-enabled (#598/#599); only SD storage is switched.
        var host = FormatHost(usb: false);
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);

        await ops.FormatSdCardAsync();

        Assert.DoesNotContain("send:" + DisableLan, host.Calls);
        Assert.DoesNotContain("send:" + EnableLan, host.Calls);
        Assert.Equal("send:" + DisableSd, host.Calls[^1]);
    }

    [Fact]
    public async Task FormatSdCardAsync_PollsOnThroughRepliesWithNoStatus()
    {
        // The device can be slow to answer while it formats: a reply with no status is not an
        // answer, and handing the bus back then would only be refused.
        var host = FormatHost();
        host.EnqueueResponse("1,0");
        host.EnqueueResponse();
        host.EnqueueResponse();
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);

        await ops.FormatSdCardAsync();

        Assert.Equal(4, host.ExchangeCount);
        Assert.Equal(FormatHandBack, host.Calls.TakeLast(2));
    }

    [Fact]
    public async Task FormatSdCardAsync_IdleAfterRunning_IsTakenAsFinished()
    {
        // The device clears a finished status once it has been read, so idle after running is a
        // format whose result something else already read.
        var host = FormatHost();
        host.EnqueueResponse("1,0");
        host.EnqueueResponse("0,0");
        var ops = new SdCardOperations(host);

        await ops.FormatSdCardAsync();

        Assert.Equal(2, host.ExchangeCount);
        Assert.Equal(FormatHandBack, host.Calls.TakeLast(2));
    }

    [Fact]
    public async Task FormatSdCardAsync_DeviceReportsTheFormatFailed_ThrowsAfterHandingTheBusBack()
    {
        var host = FormatHost();
        host.EnqueueResponse("1,0");
        host.EnqueueResponse("-1,0");
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => ops.FormatSdCardAsync());

        Assert.Contains("failed", ex.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "-1,0" }, ex.RawDeviceResponse);
        Assert.Equal(FormatHandBack, host.Calls.TakeLast(2));
    }

    [Fact]
    public async Task FormatSdCardAsync_NoCard_ThrowsNotPresentAfterHandingTheBusBack()
    {
        var host = FormatHost();
        host.EnqueueResponse("Error !! No SD Card Detected", "**ERROR: -200, \"Execution error\"", "0,0");
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => ops.FormatSdCardAsync());

        Assert.Equal(1, host.ExchangeCount);
        Assert.Equal(FormatHandBack, host.Calls.TakeLast(2));
    }

    [Fact]
    public async Task FormatSdCardAsync_DeviceRefusesTheFormat_ThrowsWithTheRefusal()
    {
        // Busy, or SD storage not on: the device pushes -200 and nothing starts.
        var host = FormatHost();
        host.EnqueueResponse("**ERROR: -200, \"Execution error\"", "0,0");
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => ops.FormatSdCardAsync());

        Assert.IsNotType<SdCardNotPresentException>(ex);
        Assert.Equal("**ERROR: -200, \"Execution error\"", ex.LastScpiError);
        Assert.Equal(1, host.ExchangeCount);
        Assert.Equal(FormatHandBack, host.Calls.TakeLast(2));
    }

    [Fact]
    public async Task FormatSdCardAsync_DeviceDoesNotKnowTheStatusQuery_HandsTheBusBackWithoutWaiting()
    {
        // Firmware without FORmat? (all supported firmware has it, v3.5.0+) answers -113. There
        // is nothing to wait on, so the hand-back goes out best effort.
        var host = FormatHost();
        host.EnqueueResponse("**ERROR: -113, \"Undefined header\"");
        var ops = new SdCardOperations(host);

        await ops.FormatSdCardAsync();

        Assert.Equal(1, host.ExchangeCount);
        Assert.Equal(FormatHandBack, host.Calls.TakeLast(2));
    }

    /// <summary>The single status query a later SD operation sends for a format left unfinished.</summary>
    private static readonly string[] FormatStatusCheck = { "exchange:begin", "send:" + FormatStatusQuery, "exchange:end" };

    [Fact]
    public async Task FormatSdCardAsync_StillRunningAtTheTimeLimit_ThrowsAndKeepsTheCardUntilTheFormatIsOver()
    {
        // Owner review on #1138: at the limit the format is not known to be done. Reporting
        // success, handing the bus back (refused while formatting) and restarting the stream
        // would let acquisition start on a card that is still formatting.
        var host = FormatHost();
        host.IsStreaming = true;
        host.Responder = () => new[] { "1,50" };
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<TimeoutException>(() => ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget));

        // A poll every 500 ms for two minutes, after the exchange that sent the format.
        Assert.Equal(1 + 240, host.ExchangeCount);
        Assert.DoesNotContain("send:" + DisableSd, host.Calls);
        Assert.False(host.IsStreaming);
        Assert.Equal(0, host.StartStreamingCallCount);

        // Still formatting: a list asks once and is refused without touching the bus.
        var before = host.Calls.Count;
        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.GetSdCardFilesAsync());
        Assert.Equal(FormatStatusCheck, host.Calls.Skip(before));
        Assert.False(host.IsStreaming);

        // Over: the next list hands the bus back, then resumes the stream, then lists.
        host.Responder = null;
        host.EnqueueResponse("2,100");
        host.EnqueueResponse(NoErrorTerminator);
        before = host.Calls.Count;
        await ops.GetSdCardFilesAsync();
        Assert.Equal(
            FormatStatusCheck.Concat(new[] { "send:" + DisableSd, "send:" + EnableLan, "send:SYSTem:StartStreamData 100" }),
            host.Calls.Skip(before).Take(6));
        Assert.True(host.IsStreaming);
    }

    [Fact]
    public async Task FormatSdCardAsync_CancelledWhileTheFormatRuns_KeepsTheCardAndTheStreamStoppedUntilTheFormatIsOver()
    {
        // The format goes on without the caller, and the device would refuse SD:ENAble 0 until
        // it is done. A stream restarted now would run while the card formats (owner review on
        // #1138), so the card stays claimed until a later SD operation sees the format over.
        using var cts = new CancellationTokenSource();
        var host = FormatHost();
        host.IsStreaming = true;
        host.TimeProvider = new FakeTimeProvider();
        host.EnqueueResponse("1,0");
        host.AfterExchangeSetup = _ => cts.Cancel();
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ops.FormatSdCardAsync(cts.Token).WaitAsync(ParkedTestBudget));

        Assert.Equal(new[] { "exchange:end", "exclusive:end" }, host.Calls.TakeLast(2));
        Assert.DoesNotContain("send:" + DisableSd, host.Calls);
        Assert.False(host.IsStreaming);
        Assert.Equal(0, host.StartStreamingCallCount);

        host.AfterExchangeSetup = null;
        var before = host.Calls.Count;
        host.EnqueueResponse("1,70");
        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.DeleteSdCardFileAsync("a.bin"));
        Assert.Equal(FormatStatusCheck, host.Calls.Skip(before));
        Assert.False(host.IsStreaming);

        host.TimeProvider = new SkippingTimeProvider();
        host.EnqueueResponse("2,100");
        before = host.Calls.Count;
        await ops.StartSdCardLoggingAsync("after-format.bin").WaitAsync(ParkedTestBudget);
        Assert.Equal(
            FormatStatusCheck.Concat(new[] { "send:" + DisableSd, "send:" + EnableLan, "send:SYSTem:StartStreamData 100" }),
            host.Calls.Skip(before).Take(6));
        Assert.True(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task FormatSdCardAsync_HoldsTheCardBetweenPolls_OtherSdOperationsAreRefusedWithoutBusCommands()
    {
        // Owner review on #1138: the text-exchange lock is free during the poll delay, and a list
        // that got in there sent SD:ENAble 0 and LAN 1 under the running format.
        var clock = new FakeTimeProvider();
        var host = FormatHost();
        host.TimeProvider = clock;
        host.EnqueueResponse("1,0");
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);

        var format = ops.FormatSdCardAsync();
        Assert.False(format.IsCompleted);
        var before = host.Calls.Count;

        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.GetSdCardFilesAsync());
        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.DeleteSdCardFileAsync("a.bin"));
        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.GetSdCardStorageAsync());
        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.StartSdCardLoggingAsync("a.bin"));
        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.FormatSdCardAsync());
        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.StopSdCardLoggingAsync());
        Assert.Equal(before, host.Calls.Count);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        await format.WaitAsync(ParkedTestBudget);

        Assert.Equal(2, host.ExchangeCount);
        Assert.Equal(FormatHandBack, host.Calls.TakeLast(2));
    }

    [Fact]
    public async Task FormatSdCardAsync_StartedWhileAListWaitsOutANoCardRecheck_IsRefusedAndTheListSendsNoBusCommandsUnderIt()
    {
        // Owner review on #1138, the other start order: a list already past its guard, waiting
        // out a "no card" recheck, let a format in, and its retry then sent LIST, SD:ENAble 0 and
        // LAN 1 under the running format. The format now refuses while the list is in flight.
        var clock = new FakeTimeProvider();
        var host = FormatHost();
        host.TimeProvider = clock;
        host.IsStreaming = true;
        host.SdNoCardRecheckDelay = TimeSpan.FromSeconds(1);
        host.EnqueueResponse("Error !! No SD Card Detected", "**ERROR: -200,\"Execution error\"", NoErrorTerminator);
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var list = ops.GetSdCardFilesAsync();
        Assert.False(list.IsCompleted);
        var before = host.Calls.Count;

        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget));
        Assert.Equal(before, host.Calls.Count);

        clock.Advance(TimeSpan.FromSeconds(1));
        var files = await list.WaitAsync(ParkedTestBudget);

        Assert.Equal(new[] { "a.bin" }, files.Select(f => f.FileName));
        Assert.DoesNotContain("send:" + FormatCard, host.Calls);
        Assert.True(host.IsStreaming);

        // The list is over, so the card is free for a format again.
        host.EnqueueResponse("2,100");
        await ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget);
        Assert.Contains("send:" + FormatCard, host.Calls);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("storage")]
    public async Task ALogStartedWhileACardQueryWaitsOutANoCardRecheck_IsNotEndedByTheNextQuery(string operation)
    {
        // Between two of its exchanges a list or storage query does not hold the device lock, so a log
        // can start there. The next exchange switches SD storage on and off again, and firmware before
        // 3.10.0 ends the recording on that, with no error.
        var clock = new FakeTimeProvider();
        var host = FormatHost();
        host.TimeProvider = clock;
        host.SdNoCardRecheckDelay = TimeSpan.FromMinutes(1);
        host.EnqueueResponse("Error !! No SD Card Detected", "**ERROR: -200,\"Execution error\"", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var query = RunFileOperationAsync(ops, operation);
        Assert.False(query.IsCompleted);

        await StartLogAsync(ops, clock);
        Assert.False(query.IsCompleted);
        var before = host.Calls.Count;

        clock.Advance(TimeSpan.FromMinutes(1));
        var failure = await Xunit.Record.ExceptionAsync(() => query.WaitAsync(ParkedTestBudget));

        Assert.DoesNotContain(host.Calls.Skip(before), call => call.StartsWith("send:", StringComparison.Ordinal));
        Assert.IsType<SdCardBusyException>(failure);
        Assert.True(host.IsLoggingToSdCard);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("storage")]
    [InlineData("delete")]
    [InlineData("download")]
    public async Task ALogStartedWhileAFileOperationWaitsForTheDevice_IsNotEndedByThatOperation(string operation)
    {
        // The operation passed its guard and then waited for the device behind a log start.
        var clock = new FakeTimeProvider();
        var host = FormatHost();
        host.TimeProvider = clock;
        var ops = new SdCardOperations(host);
        var callsUpToTheLog = 0;
        host.BeforeExclusive = async () =>
        {
            host.BeforeExclusive = null;
            await StartLogAsync(ops, clock);
            callsUpToTheLog = host.Calls.Count;
        };

        var failure = await Xunit.Record.ExceptionAsync(
            () => RunFileOperationAsync(ops, operation).WaitAsync(ParkedTestBudget));

        Assert.NotEqual(0, callsUpToTheLog);
        Assert.DoesNotContain(host.Calls.Skip(callsUpToTheLog), call => call.StartsWith("send:", StringComparison.Ordinal));
        Assert.IsType<SdCardBusyException>(failure);
        Assert.True(host.IsLoggingToSdCard);
    }

    /// <summary>Starts a log, with the clock moved on only as far as the start itself waits.</summary>
    private static async Task StartLogAsync(SdCardOperations ops, FakeTimeProvider clock)
    {
        var start = ops.StartSdCardLoggingAsync("a.bin");
        for (var step = 0; step < 500 && !start.IsCompleted; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1);
        }

        await start.WaitAsync(ParkedTestBudget);
    }

    private static Task RunFileOperationAsync(SdCardOperations ops, string operation) => operation switch
    {
        "list" => ops.GetSdCardFilesAsync(),
        "storage" => ops.GetSdCardStorageAsync(),
        "delete" => ops.DeleteSdCardFileAsync("b.bin"),
        "download" => ops.DownloadSdCardFileAsync("b.bin", new MemoryStream()),
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
    };

    [Fact]
    public async Task FormatSdCardAsync_ConnectionReplacedWhileTheFormatRuns_DoesNotResumeTheStreamOnTheNewConnection()
    {
        // Owner review on #1138: a stream the format paused belongs to the connection it was
        // paused on. A drop and reconnect while the format polls leaves the new connection idle.
        var host = FormatHost();
        host.IsStreaming = true;
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);
        host.AfterExchangeSetup = _ => ops.OnConnectionEnded();

        // The reply came after the reconnect, so it is not this format's result either.
        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget));

        Assert.DoesNotContain("send:" + DisableSd, host.Calls);
        Assert.Equal(0, host.StartStreamingCallCount);
        Assert.False(host.IsStreaming);
    }

    [Fact]
    public async Task FormatSdCardAsync_ReplacementBoardAnswersIdleAfterTheFirstReportedRunning_EndsAsDisconnectedWithNoCleanupOnIt()
    {
        // Owner review on #1138: the original board said running, the connection was replaced
        // during the poll delay, and the replacement's idle was taken as success, with SD disable
        // and LAN enable sent to the replacement board.
        var host = FormatHost();
        host.IsStreaming = true;
        host.EnqueueResponse("1,25");
        host.EnqueueResponse("0,0");
        var ops = new SdCardOperations(host);
        host.AfterExchangeSetup = index =>
        {
            // Exchange 2 is the first poll: the reconnect lands while it is out, so its idle
            // reply is the replacement board's.
            if (index == 2)
            {
                ops.OnConnectionEnded();
            }
        };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget));

        Assert.DoesNotContain("send:" + DisableSd, host.Calls);
        Assert.DoesNotContain("send:" + EnableLan, host.Calls);
        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task FormatSdCardAsync_ConnectionReplacedDuringThePollDelay_SendsNoStatusQueryToTheReplacement()
    {
        var clock = new FakeTimeProvider();
        var host = FormatHost();
        host.TimeProvider = clock;
        host.EnqueueResponse("1,25");
        var ops = new SdCardOperations(host);

        var format = ops.FormatSdCardAsync();
        Assert.False(format.IsCompleted);
        ops.OnConnectionEnded();
        clock.Advance(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => format.WaitAsync(ParkedTestBudget));

        Assert.Equal(1, host.ExchangeCount);
        Assert.DoesNotContain("send:" + DisableSd, host.Calls);
    }

    [Fact]
    public async Task FormatSdCardAsync_ConnectionReplacedAfterTheDefensiveStop_SendsTheReplacementNoBusSwitchAndNoFormat()
    {
        // Owner review on #1138: a disconnect and reconnect straight after the defensive
        // StopStreamData handed the replacement board LAN disable, SD enable, FORmat and FORmat?,
        // erasing a card the caller never chose.
        var host = FormatHost();
        host.IsStreaming = true;
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);
        host.AfterSend = command =>
        {
            if (command == StopStreaming)
            {
                host.AfterSend = null;
                ops.OnConnectionEnded();
            }
        };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget));

        var afterStop = host.Calls.SkipWhile(c => c != "send:" + StopStreaming).Skip(1).ToList();
        Assert.DoesNotContain("send:" + DisableLan, afterStop);
        Assert.DoesNotContain("send:" + EnableSd, afterStop);
        Assert.DoesNotContain("send:" + FormatCard, afterStop);
        Assert.DoesNotContain("send:" + FormatStatusQuery, afterStop);
        Assert.DoesNotContain("send:" + DisableSd, afterStop);
        Assert.DoesNotContain("send:" + EnableLan, afterStop);
        Assert.Equal(0, host.StartStreamingCallCount);

        // Nothing was formatted, so the card is not left claimed: a format on the new connection
        // goes ahead.
        await ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget);
        Assert.Contains("send:" + FormatCard, host.Calls);
    }

    [Fact]
    public async Task FormatSdCardAsync_ConnectionReplacedDuringTheBusSettleWait_SendsNoFormatToTheReplacement()
    {
        // The same review, one step later: the bus switch went to the original board, then the
        // connection was replaced while the card settled. The FORmat must not follow on the
        // replacement, and neither must a hand-back.
        var host = FormatHost();
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);
        host.AfterSend = command =>
        {
            if (command == EnableSd)
            {
                host.AfterSend = null;
                ops.OnConnectionEnded();
            }
        };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget));

        Assert.DoesNotContain("send:" + FormatCard, host.Calls);
        Assert.DoesNotContain("send:" + FormatStatusQuery, host.Calls);
        Assert.DoesNotContain("send:" + DisableSd, host.Calls);
        Assert.DoesNotContain("send:" + EnableLan, host.Calls);
    }

    [Fact]
    public async Task FormatSdCardAsync_ConnectionReplacedAfterTheFirstHandBackWrite_SendsTheReplacementNothingMoreAndLeavesItIdle()
    {
        // Owner review on #1138: a format that had paused a live stream finished, and the
        // connection was replaced straight after the hand-back's SD:ENAble 0. The replacement got
        // LAN:ENAbled 1 and StartStreamData, and started streaming nobody asked for.
        var host = FormatHost();
        host.IsStreaming = true;
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);
        host.AfterSend = command =>
        {
            if (command == DisableSd)
            {
                host.AfterSend = null;
                ops.OnConnectionEnded();
            }
        };

        await ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget);

        Assert.Equal("send:" + DisableSd, host.Calls[^1]);
        Assert.Equal(0, host.StartStreamingCallCount);
        Assert.False(host.IsStreaming);

        // The record is released: the card is free for the next operation.
        host.EnqueueResponse("2,100");
        await ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget);
    }

    [Fact]
    public async Task FormatSdCardAsync_UnfinishedFormatSeenOver_ConnectionReplacedAfterTheFirstHandBackWrite_SendsNothingMore()
    {
        // The same hand-back, run by the later SD operation that finds a cancelled format over.
        using var cts = new CancellationTokenSource();
        var host = FormatHost();
        host.IsStreaming = true;
        host.TimeProvider = new FakeTimeProvider();
        host.EnqueueResponse("1,0");
        host.AfterExchangeSetup = _ => cts.Cancel();
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ops.FormatSdCardAsync(cts.Token).WaitAsync(ParkedTestBudget));

        host.AfterExchangeSetup = null;
        host.TimeProvider = new SkippingTimeProvider();
        host.EnqueueResponse("2,100");
        host.EnqueueResponse("Daqifi/a.bin 10", NoErrorTerminator);
        host.AfterSend = command =>
        {
            if (command == DisableSd)
            {
                host.AfterSend = null;
                ops.OnConnectionEnded();
            }
        };
        var before = host.Calls.Count;

        // The list is bound to the connection it started on (#1151), so it ends too, sending nothing.
        await Assert.ThrowsAsync<DeviceNotConnectedException>(
            () => ops.GetSdCardFilesAsync().WaitAsync(ParkedTestBudget));

        var handBack = host.Calls.Skip(before).ToList();
        Assert.Contains("send:" + DisableSd, handBack);
        Assert.DoesNotContain("send:" + EnableLan, handBack);
        Assert.DoesNotContain("send:" + StopStreaming, handBack);
        Assert.Equal(0, host.StartStreamingCallCount);
        Assert.False(host.IsStreaming);
    }

    [Fact]
    public async Task FormatSdCardAsync_RetryAfterCancel_ConnectionReplacedDuringTheUnfinishedFormatCheck_SendsTheReplacementNoHandBack()
    {
        // Owner review on #1138: a retry after a cancelled format asked FORmat?, the connection
        // was replaced while it was out, and the original board's "2,100" was taken as the answer:
        // SD:ENAble 0 and LAN:ENAbled 1 went to the replacement before the retry was refused.
        using var cts = new CancellationTokenSource();
        var host = FormatHost();
        host.IsStreaming = true;
        host.TimeProvider = new FakeTimeProvider();
        host.EnqueueResponse("1,0");
        host.AfterExchangeSetup = _ => cts.Cancel();
        var ops = new SdCardOperations(host);
        ops.OnBoardIdentified("1001");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ops.FormatSdCardAsync(cts.Token).WaitAsync(ParkedTestBudget));

        // The reconnect is to the same board (serial 1001); its status check stays once it reports.
        host.TimeProvider = new SkippingTimeProvider();
        host.AfterExchangeSetup = _ =>
        {
            host.AfterExchangeSetup = null;
            ops.OnConnectionEnded();
        };
        host.EnqueueResponse("2,100");
        var before = host.Calls.Count;

        await Assert.ThrowsAsync<SdCardBusyException>(() => ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget));

        Assert.Equal(FormatStatusCheck, host.Calls.Skip(before));
        Assert.Equal(0, host.StartStreamingCallCount);
        Assert.False(host.IsStreaming);

        // The same board reports its serial on the new connection.
        ops.OnBoardIdentified("1001");

        // The card stays claimed until the board now up is asked; its answer then hands the bus
        // back on this connection, and the stream paused on the old one stays stopped. The second
        // reply is the new format's own.
        host.EnqueueResponse("2,100");
        host.EnqueueResponse("2,100");
        before = host.Calls.Count;
        await ops.FormatSdCardAsync().WaitAsync(ParkedTestBudget);
        Assert.Equal(
            FormatStatusCheck.Concat(FormatHandBack),
            host.Calls.Skip(before).Take(FormatStatusCheck.Length + FormatHandBack.Length));
        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task FormatSdCardAsync_RefusalAndIdleStatusInSeparateReplies_ThrowsWithTheRefusal()
    {
        // Owner review on #1138: the status that proves the format never started can arrive a
        // reply after the -200, and the format used to be reported as done.
        var host = FormatHost();
        host.EnqueueResponse("**ERROR: -200, \"Execution error\"");
        host.EnqueueResponse("0,0");
        var ops = new SdCardOperations(host);

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => ops.FormatSdCardAsync());

        Assert.IsNotType<SdCardNotPresentException>(ex);
        Assert.Equal("**ERROR: -200, \"Execution error\"", ex.LastScpiError);
        Assert.Equal(2, host.ExchangeCount);
        Assert.Equal(FormatHandBack, host.Calls.TakeLast(2));
    }

    [Fact]
    public async Task FormatSdCardAsync_PollFailsWhileConnected_KeepsTheCardUntilTheFormatIsOver()
    {
        // A poll that throws is no more a "format over" than a timeout is.
        var clock = new FakeTimeProvider();
        var host = FormatHost();
        host.TimeProvider = clock;
        host.EnqueueResponse("1,0");
        var ops = new SdCardOperations(host);

        var format = ops.FormatSdCardAsync();
        host.Responder = () => throw new IOException("read failed");
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAsync<IOException>(() => format.WaitAsync(ParkedTestBudget));

        Assert.DoesNotContain("send:" + DisableSd, host.Calls);
        host.Responder = null;
        host.EnqueueResponse("0,0");
        host.EnqueueResponse(NoErrorTerminator);
        await ops.GetSdCardFilesAsync();
        Assert.Contains("send:" + DisableSd, host.Calls);
    }

    [Fact]
    public async Task FormatSdCardAsync_CancelledBeforeTheFormatIsSent_HandsTheBusBack()
    {
        // Cancelled in the settle wait after the bus switch: nothing is formatting, so the bus
        // goes back as for any other SD operation.
        using var cts = new CancellationTokenSource();
        var host = FormatHost();
        host.SdInterfaceSettleDelay = TimeSpan.FromMilliseconds(100);
        host.TimeProvider = new FakeTimeProvider();
        host.AfterSend = data =>
        {
            if (data == EnableSd)
            {
                cts.Cancel();
            }
        };
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ops.FormatSdCardAsync(cts.Token).WaitAsync(ParkedTestBudget));

        Assert.DoesNotContain("send:" + FormatCard, host.Calls);
        Assert.Equal(FormatHandBack, host.Calls.TakeLast(2));
    }

    [Fact]
    public async Task FormatSdCardAsync_HandsTheBusBack_SoLaterSdOperationsRun()
    {
        // After the hand-back the bus record is back with the LAN: a list still runs, and so
        // does a log start.
        var host = FormatHost();
        var ops = new SdCardOperations(host);
        host.EnqueueResponse("2,100");
        await ops.FormatSdCardAsync();

        host.EnqueueResponse(NoErrorTerminator);
        await ops.GetSdCardFilesAsync();
        host.EnqueueResponse("2,100");
        await ops.FormatSdCardAsync();
        await ops.StartSdCardLoggingAsync("after-format.bin");

        Assert.True(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task FormatSdCardAsync_WasStreaming_ResumesStreamingAfterTheHandBack()
    {
        // #533
        var host = FormatHost();
        host.IsStreaming = true;
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);

        await ops.FormatSdCardAsync();

        Assert.True(host.IsStreaming);
        Assert.Equal(1, host.StartStreamingCallCount);
        Assert.Equal(
            new[] { "send:" + DisableSd, "send:" + EnableLan, "send:SYSTem:StartStreamData 100" },
            host.Calls.TakeLast(3));
    }

    [Fact]
    public async Task FormatSdCardAsync_WasNotStreaming_LeavesStreamingOff()
    {
        var host = FormatHost();
        host.IsStreaming = false;
        host.EnqueueResponse("2,100");
        var ops = new SdCardOperations(host);

        await ops.FormatSdCardAsync();

        Assert.False(host.IsStreaming);
        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task FormatSdCardAsync_WasStreaming_RestoresEvenWhenTheFormatCommandThrows()
    {
        // Qodo review (#566): the restore must not be reachable only from the success path — a
        // device that drops mid-command must not leave a live stream that was active before this
        // call silenced for good.
        var host = FormatHost();
        host.IsStreaming = true;
        host.ThrowOnSend = (FormatCard, new DeviceNotConnectedException());
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => ops.FormatSdCardAsync());

        Assert.Equal(1, host.StartStreamingCallCount);
    }

    /// <summary>
    /// A clock whose timers fire at once but move its time forward by their due time, so a wait
    /// that is paced by delays and bounded by elapsed time runs to its limit without spending it.
    /// </summary>
    private sealed class SkippingTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero)
            {
                Interlocked.Add(ref _ticks, dueTime.Ticks);
            }

            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    #endregion

    #region DownloadSdCardFileAsync

    [Fact]
    public async Task DownloadSdCardFileAsync_WasStreaming_ResumesStreamingAfterTheLanRestore()
    {
        // #533
        var payload = new byte[] { 1, 2, 3 };
        var host = new FakeHost
        {
            IsStreaming = true,
            RawCaptureStreamFactory = () => ScriptedStream.Of(Concat(payload, EofMarker)),
        };
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await ops.DownloadSdCardFileAsync("data.bin", destination);

        Assert.True(host.IsStreaming);
        Assert.Equal(1, host.StartStreamingCallCount);
        Assert.Equal("send:SYSTem:StartStreamData 100", host.Calls[^1]);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WasNotStreaming_LeavesStreamingOff()
    {
        var payload = new byte[] { 1, 2, 3 };
        var host = new FakeHost
        {
            IsStreaming = false,
            RawCaptureStreamFactory = () => ScriptedStream.Of(Concat(payload, EofMarker)),
        };
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await ops.DownloadSdCardFileAsync("data.bin", destination);

        Assert.False(host.IsStreaming);
        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ListedEmptyFileAnsweredWithoutAMarker_ReportsAnEmptyDownload()
    {
        // #888: the bench device answered a 0-byte log with reply framing and no terminator, and
        // the download failed with a transfer stall telling the user to power-cycle healthy
        // hardware. It is a completed, empty download instead — a zero-byte result the caller can
        // tell apart from a broken transfer, which still throws — and it spends no extra GET.
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/empty.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () =>
            ScriptedStream.Of(Encoding.ASCII.GetBytes("SYSTem:STORage:SD:GET \"empty.bin\"\r\nDAQIFI> "));
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("empty.bin", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Empty(destination.ToArray());
        Assert.Equal(1, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"empty.bin\""));
    }

    private static readonly byte[] NoCardReply =
        Encoding.ASCII.GetBytes("\r\nError !! No SD Card Detected\r\n**ERROR: -200, \"Execution error\"\r\n");

    [Fact]
    public async Task DownloadSdCardFileAsync_DeviceAnswersNoCardThenSendsTheFile_ReturnsTheFile()
    {
        // #1077: the device answers "No SD Card Detected" for a card that is there, for a moment.
        // A listing asks again (#896); a download now does too, and the answer never reaches the
        // caller's stream.
        var payload = Encoding.ASCII.GetBytes("real log bytes");
        var host = new FakeHost
        {
            RawCaptureStreamFactory = () => ScriptedStream.Of(NoCardReply, Quiet, Concat(payload, EofMarker)),
        };
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("log.bin", destination);

        Assert.Equal(payload.Length, result.SizeInBytes);
        Assert.Equal(payload, destination.ToArray());
        Assert.Equal(2, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"log.bin\""));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadSdCardFileAsync_TurnsEchoOffBeforeAnythingElseIsSent(bool readsOpenFailure)
    {
        // #1083: with echo on, every command the download sends was repeated into the raw capture
        // ahead of the file. Echo goes off first, on both firmware paths, and only once.
        var payload = Encoding.ASCII.GetBytes("real log bytes");
        var host = new FakeHost
        {
            RawCaptureStreamFactory = () => ScriptedStream.Of(NoCardReply, Quiet, Concat(payload, EofMarker)),
        };
        if (readsOpenFailure)
        {
            host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        }

        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await ops.DownloadSdCardFileAsync("log.bin", destination);

        // Before the error-queue read and the capture, and so before every SD command; only the
        // defensive stream stop, which no download reads a reply to, goes out ahead of it.
        var calls = host.Calls.ToList();
        var echoOff = calls.IndexOf("echo-off");
        var trace = string.Join(" | ", calls);
        Assert.True(calls.Count(c => c == "echo-off") == 1, trace);
        Assert.True(echoOff >= 0 && echoOff < calls.IndexOf("rawcapture"), trace);
        Assert.True(!readsOpenFailure || echoOff < calls.IndexOf("drain"), trace);
        Assert.DoesNotContain(calls.Take(echoOff), c => c.StartsWith("send:SYSTem:STORage", StringComparison.Ordinal) || c.StartsWith("send:SYSTem:COMM", StringComparison.Ordinal));
        Assert.Equal(payload, destination.ToArray());

        // Review on #1084: echo-off and the capture are one operation on both paths, so no other
        // caller's echo-on can land between them.
        var begin = calls.IndexOf("exclusive:begin");
        Assert.True(begin >= 0 && begin < echoOff && calls.IndexOf("exclusive:end") > calls.IndexOf("rawcapture"), trace);
    }

    public static TheoryData<string, IReadOnlyList<string>[]> EchoNotConfirmedFirst => new()
    {
        // The reviewer's case: the disable write failed, the query still went out, echo is on.
        { "query says on", [["1"], ["-1"]] },
        { "query says 0 (also echoes)", [["0"], ["-1"]] },
        { "no answer", [[], ["-1"]] },
    };

    [Theory]
    [MemberData(nameof(EchoNotConfirmedFirst))]
    public async Task DownloadSdCardFileAsync_EchoNotConfirmedOff_AsksAgainBeforeTheCapture(string why, IReadOnlyList<string>[] answers)
    {
        // Review on #1084: the echo query's answer decides whether the capture may start.
        _ = why;
        var payload = Encoding.ASCII.GetBytes("payload");
        var host = new FakeHost { RawCaptureStreamFactory = () => ScriptedStream.Of(Concat(payload, EofMarker)) };
        foreach (var answer in answers)
        {
            host.EchoOffReplies.Enqueue(() => answer);
        }

        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await ops.DownloadSdCardFileAsync("log.bin", destination);

        Assert.Equal(2, host.Calls.Count(c => c == "echo-off"));
        Assert.Equal(payload, destination.ToArray());
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EchoExchangeFails_AsksAgain()
    {
        var payload = Encoding.ASCII.GetBytes("payload");
        var host = new FakeHost { RawCaptureStreamFactory = () => ScriptedStream.Of(Concat(payload, EofMarker)) };
        host.EchoOffReplies.Enqueue(() => throw new TimeoutException("write timed out"));
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await ops.DownloadSdCardFileAsync("log.bin", destination);

        Assert.Equal(2, host.Calls.Count(c => c == "echo-off"));
        Assert.Equal(payload, destination.ToArray());
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EchoNeverConfirmedOff_FailsWithoutTouchingTheDestination()
    {
        // Review on #1084: rather than report success with command text in the file, the download
        // fails before it sends anything it would read a file back from.
        var host = new FakeHost { RawCaptureStreamFactory = () => ScriptedStream.Of(Concat(Encoding.ASCII.GetBytes("payload"), EofMarker)) };
        for (var i = 0; i < 3; i++)
        {
            host.EchoOffReplies.Enqueue(() => ["1"]);
        }

        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => ops.DownloadSdCardFileAsync("log.bin", destination));

        Assert.Equal("SYSTem:ECHO -1", ex.Command);
        Assert.Contains("echo on", ex.Message, StringComparison.Ordinal);
        Assert.Equal(3, host.Calls.Count(c => c == "echo-off"));
        Assert.Empty(destination.ToArray());
        Assert.DoesNotContain(host.Calls, c => c.StartsWith("send:SYSTem:STORage:SD:GET", StringComparison.Ordinal));

        // Review on #1084: the download never switched the bus, so it has nothing to switch back.
        Assert.DoesNotContain(host.Calls, c => c.StartsWith("send:SYSTem:STORage:SD:ENAble", StringComparison.Ordinal)
            || c.StartsWith("send:SYSTem:COMMunicate:LAN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EchoNeverAnswered_SaysItWasNotConfirmed()
    {
        // Review on #1084: silence is not a refusal. The message says what this step asked about.
        var host = new FakeHost { RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker) };
        for (var i = 0; i < 3; i++)
        {
            host.EchoOffReplies.Enqueue(() => []);
        }

        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => ops.DownloadSdCardFileAsync("log.bin", destination));

        Assert.Contains("did not confirm 'SYSTem:ECHO -1'", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("error queue", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_TransportClosedDuringTheEchoCheck_ReportsTheClosedTransport()
    {
        // Review on #1084: a caller that reconnects on a closed transport must see that, not an
        // echo-command failure after three pointless retries.
        var host = new FakeHost { RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker) };
        host.EchoOffReplies.Enqueue(() => throw new TransportNotConnectedException("port closed"));
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<TransportNotConnectedException>(() => ops.DownloadSdCardFileAsync("log.bin", destination));

        Assert.Equal(1, host.Calls.Count(c => c == "echo-off"));
    }

    [Theory]
    [InlineData(new[] { "-1" }, true)]
    [InlineData(new[] { "DAQIFI> -1" }, true)]
    [InlineData(new[] { "SYSTem:ECHO -1", "DAQIFI> -1" }, true)]
    [InlineData(new[] { "SYSTem:ECHO -1" }, false)]
    [InlineData(new[] { "1" }, false)]
    [InlineData(new[] { "0" }, false)]
    [InlineData(new[] { "-1", "1" }, false)]
    [InlineData(new string[0], false)]
    public void EchoIsOff_ReadsTheLastSettingInTheAnswer(string[] answer, bool off)
        => Assert.Equal(off, SdCardOperations.EchoIsOff(answer));

    [Fact]
    public async Task DownloadSdCardFileAsync_NoCardThenTheFile_ProgressCountsOnlyTheFile()
    {
        // Review on #1078: the no-card answer held for classification was reported as 48 file
        // bytes, then progress went back to 14. Progress counts the file only, and never goes back.
        var payload = Encoding.ASCII.GetBytes("real log bytes");
        var host = new FakeHost
        {
            RawCaptureStreamFactory = () => ScriptedStream.Of(NoCardReply, Quiet, Concat(payload, EofMarker)),
        };
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();
        var reported = new List<long>();

        await ops.DownloadSdCardFileAsync("log.bin", destination, new InlineProgress(p => reported.Add(p.BytesReceived)));

        Assert.All(reported, bytes => Assert.InRange(bytes, 0, payload.Length));
        Assert.Equal(reported.OrderBy(b => b), reported);
        Assert.Equal(payload.Length, reported[^1]);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EchoedNoCardThenTheFile_NonSeekableDestinationHoldsOnlyTheFile()
    {
        // Review on #1078 (P1): the retry writes into the same stream, which cannot be rewound, so
        // the attempt that got the no-card answer must have written nothing to it.
        var name = new string('n', 183) + ".bin";
        var echoed = Concat(Encoding.ASCII.GetBytes($"DAQIFI> SYSTem:STORage:SD:GET \"{name}\"\r\n"), NoCardReply);
        var payload = Encoding.ASCII.GetBytes("real log bytes");
        var host = new FakeHost
        {
            RawCaptureStreamFactory = () => new OneByteReads(ScriptedStream.Of(echoed, Quiet, Concat(payload, EofMarker))),
        };
        var ops = new SdCardOperations(host);
        using var destination = new AppendOnlyStream();

        await ops.DownloadSdCardFileAsync(name, destination);

        Assert.Equal(payload, destination.Written.ToArray());
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_DeviceKeepsAnsweringNoCard_ThrowsNotPresentAfterThreeRechecks()
    {
        var host = new FakeHost
        {
            RawCaptureStreamFactory = () => ScriptedStream.Of(NoCardReply, Quiet, NoCardReply, Quiet, NoCardReply, Quiet, NoCardReply, Quiet, NoCardReply, Quiet),
        };
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => ops.DownloadSdCardFileAsync("log.bin", destination));

        Assert.Empty(destination.ToArray());
        Assert.Equal(4, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"log.bin\""));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_TwoListedFilesShareAName_TreatsTheSizeAsUnknown()
    {
        // The listing keeps only the leaf name, so the same name can arrive from two directories.
        // An over-confident size there would wave through the very failure the empty-transfer guard
        // exists to catch, so the size resolves to "unknown" and the 0-byte transfer is retried.
        var host = new FakeHost();
        host.EnqueueResponse("Daqifi/dup.bin 0", "Logs/dup.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker, EofMarker);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => ops.DownloadSdCardFileAsync("dup.bin", destination));

        Assert.Equal(2, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"dup.bin\""));
    }

    // ---- #959: an empty SD:GET on firmware v3.9.0+ reads the reason off the error queue ----

    /// <summary>
    /// A host on firmware v3.9.0+ whose download comes back as one bare EOF marker per GET
    /// attempt. Each GET leaves <paramref name="errorQueuedByGet"/> on the error queue (null:
    /// nothing), and <paramref name="staleErrors"/> are already queued before the download.
    /// </summary>
    private static FakeHost HostWithEmptyGetOnV390(string? errorQueuedByGet, params string[] staleErrors)
    {
        var host = new FakeHost
        {
            RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker, EofMarker),
        };
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.ErrorQueuedByGet.Add(errorQueuedByGet);
        host.QueuedErrors.AddRange(staleErrors);
        return host;
    }

    /// <summary>
    /// Asserts the download held the device from its first error-queue read to its last, and
    /// that every GET went out with the queue just read empty, by SYSTem:ERRor? and not by
    /// <c>*CLS</c>, which would also reset the status registers.
    /// </summary>
    private static void AssertEveryGetFollowsAnEmptyQueue(FakeHost host, string fileName)
    {
        var calls = host.Calls.ToList();
        var trace = string.Join(" | ", calls);
        var get = $"send:SYSTem:STORage:SD:GET \"{fileName}\"";
        var getIndexes = Enumerable.Range(0, calls.Count).Where(i => calls[i] == get).ToList();
        Assert.NotEmpty(getIndexes);

        // The download's own exclusive block: a listing ahead of it has one of its own (#1145).
        var begin = calls.LastIndexOf("exclusive:begin", getIndexes[0]);
        var end = calls.IndexOf("exclusive:end", begin);
        Assert.True(begin >= 0 && begin < calls.IndexOf("drain", begin) && calls.LastIndexOf("drain") < end, trace);

        var previous = begin;
        foreach (var i in getIndexes)
        {
            Assert.True(calls.Skip(previous + 1).Take(i - previous - 1).Contains("drain"), trace);
            previous = i;
        }

        Assert.DoesNotContain(calls, c => c.Contains("*CLS", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-256, "-256,\"File name not found\"")]
    [InlineData(-257, "-257,\"File name error\"")]
    public async Task DownloadSdCardFileAsync_EmptyGetOnV390_DeviceReportsABadName_ThrowsSdCardFileNotFoundException(
        int code, string queuedError)
    {
        // The bug: a file that is not on the card came back as SdCardEmptyTransferException,
        // telling the user to retry or power-cycle. Firmware v3.9.0 queues why the open failed.
        var host = HostWithEmptyGetOnV390(queuedError);
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardFileNotFoundException>(
            () => ops.DownloadSdCardFileAsync("missing.bin", destination));

        Assert.Equal("missing.bin", ex.FileName);
        Assert.Equal(code, ex.ScpiErrorCode);
        Assert.Equal(queuedError, ex.LastScpiError);
        Assert.Contains("missing.bin", ex.Message, StringComparison.Ordinal);
        Assert.Empty(destination.ToArray());

        // Only the final attempt's entry: the read ahead of the retry took the first one.
        Assert.Equal(new[] { queuedError }, ex.RawDeviceResponse);
        AssertEveryGetFollowsAnEmptyQueue(host, "missing.bin");

        // Read before the GET, before the retry, and after the last GET.
        var calls = host.Calls.ToList();
        Assert.Equal(3, calls.Count(c => c == "drain"));
        Assert.True(
            calls.LastIndexOf("drain") > calls.LastIndexOf("send:SYSTem:STORage:SD:GET \"missing.bin\""),
            string.Join(" | ", calls));

        // Drained to empty, not read once: a full firmware queue holds 17 entries, and two left
        // over make the next connect fail (#898).
        Assert.All(host.DrainCaps, cap => Assert.True(cap >= 18, $"drain cap {cap}"));
        Assert.Empty(host.QueuedErrors);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EmptyGetOnV390_DeviceReportsMassStorage_ThrowsSdCardFilesystemException()
    {
        // -250 means the storage, not the name, is the problem (unmounted, denied, no handles).
        var host = HostWithEmptyGetOnV390("-250,\"Mass storage error\"");
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        // ThrowsAsync matches the exact type, so this also proves it is not reported as a
        // missing file.
        var ex = await Assert.ThrowsAsync<SdCardFilesystemException>(
            () => ops.DownloadSdCardFileAsync("data.bin", destination));

        Assert.Equal("-250,\"Mass storage error\"", ex.LastScpiError);
        Assert.Equal("-250,\"Mass storage error\"", ex.DeviceMessage);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EmptyGetOnV390_DeviceReportsNothing_KeepsSdCardEmptyTransferException()
    {
        // No queued reason means the file opened and the SD subsystem sent nothing: the #264
        // condition the empty-transfer exception has always described.
        var host = HostWithEmptyGetOnV390(null);
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => ops.DownloadSdCardFileAsync("data.bin", destination));

        Assert.Equal("data.bin", ex.FileName);
        Assert.Equal(3, host.Calls.Count(c => c == "drain"));
        Assert.Equal(2, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"data.bin\""));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EmptyGetBelowV390_DoesNotReadTheErrorQueue()
    {
        // Older firmware queues nothing for an open failure, so the queue cannot answer and the
        // download puts exactly the same SD commands on the wire as before, in one capture. (It
        // now runs as one operation with its echo-off step, #1083.)
        var host = HostWithEmptyGetOnV390("-256,\"File name not found\"");
        host.SupportedFeatures.Clear();
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => ops.DownloadSdCardFileAsync("missing.bin", destination));

        Assert.DoesNotContain("drain", host.Calls);
        Assert.Equal(1, host.RawCaptureCount);
        Assert.Equal(2, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"missing.bin\""));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EmptyGetOnV390_AnotherCallersQueueReadAtTheCaptureBoundary_DoesNotTakeTheGetsError()
    {
        // Review on #967: a raw capture lets go of the device when it ends. Another caller's
        // SYSTem:ERRor? run at that point would pop the GET's -256 before the download read it,
        // and the missing file would be reported as an empty transfer again.
        var host = HostWithEmptyGetOnV390("-256,\"File name not found\"");
        var taken = new List<string>();
        host.AfterRawCapture = () => host.RunAsAnotherCaller("SYSTem:ERRor?", () =>
        {
            taken.AddRange(host.QueuedErrors);
            host.QueuedErrors.Clear();
        });
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardFileNotFoundException>(
            () => ops.DownloadSdCardFileAsync("missing.bin", destination));

        Assert.Equal(-256, ex.ScpiErrorCode);
        Assert.Empty(taken);
        var calls = host.Calls.ToList();
        Assert.True(calls.IndexOf("other:SYSTem:ERRor?") > calls.IndexOf("exclusive:end"), string.Join(" | ", calls));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ListedEmptyFileOnV390_AnotherCallersFailingCommandAtTheCaptureBoundary_IsNotBlamedOnTheGet()
    {
        // The other half of the same gap: another caller's command that fails there queues an
        // error of its own, which the download's read would then blame on its GET.
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.EnqueueResponse("Daqifi/empty.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker);
        host.AfterRawCapture = () => host.RunAsAnotherCaller(
            "failing command", () => host.QueuedErrors.Add("-250,\"Mass storage error\""));
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("empty.bin", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Equal(new[] { "-250,\"Mass storage error\"" }, host.QueuedErrors);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ListedEmptyFileOnV390_StaleFileErrorQueued_ReportsAnEmptyDownload()
    {
        // Review on #967: a legitimately empty file queues nothing, so a -256 an earlier command
        // left behind must not be blamed on it. The read ahead of the GET takes it off the queue.
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.EnqueueResponse("Daqifi/empty.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker);
        host.QueuedErrors.Add("-256,\"File name not found\"");
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("empty.bin", destination);

        Assert.Equal(0, result.SizeInBytes);
        AssertEveryGetFollowsAnEmptyQueue(host, "empty.bin");
        Assert.Empty(host.QueuedErrors);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EmptyGetOnV390_StaleEntriesQueued_OnlyThisGetsErrorCounts()
    {
        // Stale entries, including an open failure from some earlier command, are read off the
        // queue before the GET, so the exception carries only what this GET left behind.
        var host = HostWithEmptyGetOnV390(
            "-256,\"File name not found\"",
            "-200,\"Execution error\"",
            "-250,\"Mass storage error\"");
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardFileNotFoundException>(
            () => ops.DownloadSdCardFileAsync("missing.bin", destination));

        Assert.Equal(-256, ex.ScpiErrorCode);
        Assert.Equal(new[] { "-256,\"File name not found\"" }, ex.RawDeviceResponse);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EmptyGetOnV390_FirstAttemptsErrorIsNotBlamedOnTheRetry()
    {
        // The first GET hit a transient -250; the retry opened the file and still sent nothing.
        // The answer is about the retry, so the first attempt's error must not decide it.
        var host = HostWithEmptyGetOnV390("-250,\"Mass storage error\"");
        host.ErrorQueuedByGet.Add(null);
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => ops.DownloadSdCardFileAsync("data.bin", destination));

        AssertEveryGetFollowsAnEmptyQueue(host, "data.bin");
        Assert.Empty(host.QueuedErrors);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_EmptyGetOnV390_ErrorQueueReadFails_KeepsSdCardEmptyTransferException()
    {
        // The read is best effort: if it fails, the download's own answer still stands, rather
        // than a failure from a query the caller never asked for.
        var host = HostWithEmptyGetOnV390(null);
        host.ThrowOnDrain = new TimeoutException("no reply");
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => ops.DownloadSdCardFileAsync("data.bin", destination));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ListedEmptyFileOnV390_ReadBeforeTheGetStopsEarly_StaleErrorIsNotBlamedOnTheGet()
    {
        // Review on #967: the read ahead of the GET can stop on a missing reply without reaching
        // "No error", leaving an older -256 queued. The read after the GET then finds it, but
        // it is not this GET's, so the legitimately empty file still downloads as empty.
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.EnqueueResponse("Daqifi/empty.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        // The listing reads the queue too (#1145); only the download's reads are counted.
        var listingDrains = host.Calls.Count(c => c == "drain");
        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker);
        host.QueuedErrors.Add("-256,\"File name not found\"");
        host.DrainsThatStopEarly.Add(listingDrains + 1);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("empty.bin", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Equal(2, host.Calls.Count(c => c == "drain") - listingDrains);

        // The read after the GET still ran, so the stale entry is not left to trip the next
        // connect (#898).
        Assert.Empty(host.QueuedErrors);
    }

    [Theory]
    [InlineData(1, typeof(SdCardFileNotFoundException))]
    [InlineData(2, typeof(SdCardEmptyTransferException))]
    public async Task DownloadSdCardFileAsync_EmptyGetOnV390_OnlyTheLastAttemptsBoundaryDecides(
        int drainThatStopsEarly, Type expected)
    {
        // Each attempt gets its own boundary. If the read ahead of the first GET stops early but
        // the read ahead of the retry reaches "No error", the retry's -256 is still its own. If
        // the read ahead of the retry stops early, the first attempt's -256 may still be queued,
        // so the final read cannot be pinned on the retry and the empty transfer stands.
        var host = HostWithEmptyGetOnV390("-256,\"File name not found\"");
        host.DrainsThatStopEarly.Add(drainThatStopsEarly);
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAnyAsync<SdCardOperationException>(
            () => ops.DownloadSdCardFileAsync("missing.bin", destination));

        Assert.IsType(expected, ex);
        Assert.Equal(3, host.Calls.Count(c => c == "drain"));
        Assert.Empty(host.QueuedErrors);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ListedEmptyFileOnV390_DeviceReportsFileNotFound_ThrowsSdCardFileNotFoundException()
    {
        // A file listed at 0 bytes and deleted since gives the same bare EOF marker as the empty
        // file the listing promised. On v3.9.0 the queue tells them apart.
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.EnqueueResponse("Daqifi/empty.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker);
        host.ErrorQueuedByGet.Add("-256,\"File name not found\"");
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardFileNotFoundException>(
            () => ops.DownloadSdCardFileAsync("empty.bin", destination));

        Assert.Equal("empty.bin", ex.FileName);
        Assert.Equal(1, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"empty.bin\""));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ListedEmptyFileOnV390_NothingQueued_ReportsAnEmptyDownload()
    {
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.EnqueueResponse("Daqifi/empty.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        // The listing reads the queue too (#1145); only the download's reads are counted.
        var listingDrains = host.Calls.Count(c => c == "drain");
        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("empty.bin", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Equal(2, host.Calls.Count(c => c == "drain") - listingDrains);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_FileWithContentOnV390_ReadsTheErrorQueueOnlyBeforeTheGet()
    {
        // Only an empty reply can hide an open failure; a download that delivered content pays
        // only the read that empties the queue ahead of its GET.
        var payload = new byte[] { 1, 2, 3 };
        var host = new FakeHost
        {
            RawCaptureStreamFactory = () => ScriptedStream.Of(Concat(payload, EofMarker)),
        };
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("data.bin", destination);

        Assert.Equal(payload.Length, result.SizeInBytes);
        var calls = host.Calls.ToList();
        Assert.Equal(1, calls.Count(c => c == "drain"));
        Assert.True(calls.IndexOf("drain") < calls.IndexOf("send:SYSTem:STORage:SD:GET \"data.bin\""), string.Join(" | ", calls));
    }

    // ---- #1171: no card read off the error queue when the device sends nothing ----

    private const string HardwareMissing = "-241,\"Hardware missing\"";

    /// <summary>
    /// A v3.9.0+ host whose device has no card for the first <paramref name="noCardGets"/> GETs
    /// and then sends <paramref name="payload"/>. Today's firmware says so in the reply
    /// ("No SD Card Detected" and its <c>-200</c>); strict-SCPI firmware
    /// (daqifi-nyquist-firmware#1274) sends nothing at all and queues <c>-241</c>.
    /// </summary>
    private static FakeHost HostWithNoCardOnV390(bool queueOnly, int noCardGets, byte[]? payload)
    {
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        var file = payload == null ? Quiet : Concat(payload, EofMarker);
        if (queueOnly)
        {
            // One capture per GET: each recheck is a capture of its own, after a queue read.
            var captures = 0;
            host.RawCaptureStreamFactory = () => captures++ < noCardGets ? ScriptedStream.Of() : ScriptedStream.Of(file);
            for (var i = 0; i < noCardGets; i++)
            {
                host.ErrorQueuedByGet.Add(HardwareMissing);
            }

            host.ErrorQueuedByGet.Add(null);
        }
        else
        {
            // The in-band answer is rechecked inside the one capture (#1077).
            var segments = Enumerable.Range(0, noCardGets).SelectMany(_ => new[] { NoCardReply, Quiet }).Append(file).ToArray();
            host.RawCaptureStreamFactory = () => ScriptedStream.Of(segments);
            for (var i = 0; i < noCardGets; i++)
            {
                host.ErrorQueuedByGet.Add(PoppedNoCard);
            }

            host.ErrorQueuedByGet.Add(null);
        }

        return host;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadSdCardFileAsync_NoCardOnEveryAttemptOnV390_ThrowsNotPresentAfterTheRechecks(bool queueOnly)
    {
        // The bug: with the device sending nothing and queuing -241, the download waited out its
        // idle window and reported a stalled transfer, and the no-card rechecks never ran.
        var host = HostWithNoCardOnV390(queueOnly, noCardGets: 5, payload: null);
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => ops.DownloadSdCardFileAsync("log.bin", destination));

        Assert.Empty(destination.ToArray());
        Assert.Equal(4, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"log.bin\""));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadSdCardFileAsync_NoCardOnTheFirstAttemptOnV390_ThenDownloadsTheFile(bool queueOnly)
    {
        var payload = Encoding.ASCII.GetBytes("real log bytes");
        var host = HostWithNoCardOnV390(queueOnly, noCardGets: 1, payload);
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("log.bin", destination);

        Assert.Equal(payload.Length, result.SizeInBytes);
        Assert.Equal(payload, destination.ToArray());
        Assert.Equal(2, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"log.bin\""));
        if (queueOnly)
        {
            // The recheck's GET went out on a queue read empty, so the -241 the first left was
            // not its answer.
            AssertEveryGetFollowsAnEmptyQueue(host, "log.bin");
            Assert.Empty(host.QueuedErrors);
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_NoCardOverTcpOnV390_IsReadOffTheQueueOnceTheIdleWindowEndsTheSilence()
    {
        // Over TCP silence never reads as zero bytes, so only the idle window ends it. The queue
        // then says why, and the recheck downloads the file.
        var payload = Encoding.ASCII.GetBytes("real log bytes");
        var host = new FakeHost
        {
            IsUsbConnection = false,
            SdCardTransferIdleTimeout = TimeSpan.FromMilliseconds(100),
        };
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        var captures = 0;
        host.RawCaptureStreamFactory = () => captures++ == 0
            ? new TimedSegmentsStream((Timeout.InfiniteTimeSpan, []))
            : new TimedSegmentsStream((TimeSpan.Zero, Concat(payload, EofMarker)));
        host.ErrorQueuedByGet.Add(HardwareMissing);
        host.ErrorQueuedByGet.Add(null);
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("log.bin", destination).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(payload, destination.ToArray());
        Assert.Equal(payload.Length, result.SizeInBytes);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_SilentGetOnV390WithNothingQueued_StillReportsTheStall()
    {
        // Silence the queue does not explain is the stall it always was.
        var host = HostWithNoCardOnV390(queueOnly: true, noCardGets: 1, payload: null);
        host.ErrorQueuedByGet.Clear();
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(() => ops.DownloadSdCardFileAsync("log.bin", destination));

        Assert.Equal(SdCardTransferStallReason.NoDataReceived, ex.Reason);
        Assert.Equal(1, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"log.bin\""));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_SilentGetOnV390_ReadBeforeTheGetStoppedEarly_DoesNotBlameAnOlderMinus241OnIt()
    {
        // The queue read ahead of the GET lost its reply, so a -241 found afterwards may be an
        // earlier command's: the stall stands, as #959's boundary rule has it.
        var host = HostWithNoCardOnV390(queueOnly: true, noCardGets: 1, payload: null);
        host.DrainsThatStopEarly.Add(1);
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardTransferStalledException>(() => ops.DownloadSdCardFileAsync("log.bin", destination));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadSdCardFileAsync_ListedEmptyFileOnV390_DeviceReportsNoCard_ThrowsNotPresent(bool silent)
    {
        // A marker-only (or silent) reply with -241 queued is no card too, not an empty file.
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.EnqueueResponse("Daqifi/empty.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => silent ? ScriptedStream.Of() : ScriptedStream.Of(EofMarker);
        host.ErrorQueuedByGet.Add(HardwareMissing);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(() => ops.DownloadSdCardFileAsync("empty.bin", destination));

        Assert.Equal(HardwareMissing, ex.LastScpiError);

        // After the same rechecks every other no-card answer gets (Codex review on #1173).
        Assert.Equal(4, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"empty.bin\""));
        Assert.Empty(destination.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadSdCardFileAsync_ListedEmptyFileOnV390_NoCardOnceThenTheMarker_DownloadsTheEmptyFile(bool silent)
    {
        // Codex review on #1173: a stale card-detect answer on the first GET of a file listed as
        // empty is rechecked like any other no-card answer, so the second GET's bare marker
        // completes the legitimate empty download.
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.EnqueueResponse("Daqifi/empty.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        var captures = 0;
        host.RawCaptureStreamFactory = () => captures++ == 0 && silent ? ScriptedStream.Of() : ScriptedStream.Of(EofMarker);
        host.ErrorQueuedByGet.Add(HardwareMissing);
        host.ErrorQueuedByGet.Add(null);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("empty.bin", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Empty(destination.ToArray());
        Assert.Equal(2, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"empty.bin\""));
        Assert.Empty(host.QueuedErrors);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_OverTcpOnV390_AReplyStartingLateButInsideTheCallersIdleWindow_Downloads()
    {
        // Codex review on #1173: with the caller allowing 10 s of silence and nothing queued, a
        // reply whose first byte comes at 3.6 s is a healthy slow start. Silence alone does not
        // end the transfer before the caller's window does.
        var payload = Encoding.ASCII.GetBytes("real log bytes");
        var host = new FakeHost { IsUsbConnection = false };
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.RawCaptureStreamFactory = () => new TimedSegmentsStream((TimeSpan.FromSeconds(3.6), Concat(payload, EofMarker)));
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync(
            "log.bin", destination, null, new SdCardDownloadOptions { IdleTimeout = TimeSpan.FromSeconds(10) }, CancellationToken.None);

        Assert.Equal(payload, destination.ToArray());
        Assert.Equal(payload.Length, result.SizeInBytes);
        Assert.Equal(1, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"log.bin\""));
    }

    [Fact]
    public void ClassifySdGetOpenFailure_HardwareMissing_IsNoCard()
    {
        var failure = SdCardOperations.ClassifySdGetOpenFailure("log.bin", new[] { HardwareMissing });

        var notPresent = Assert.IsType<SdCardNotPresentException>(failure);
        Assert.Equal(HardwareMissing, notPresent.LastScpiError);
    }

    /// <summary>
    /// A stream that hands out each segment after its delay, honoring the token while it waits,
    /// as a socket does; <see cref="Timeout.InfiniteTimeSpan"/> waits until cancelled. Once the
    /// segments run out it reads as nothing, at once.
    /// </summary>
    private sealed class TimedSegmentsStream(params (TimeSpan Delay, byte[] Bytes)[] segments) : Stream
    {
        private int _next;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_next >= segments.Length)
            {
                return 0;
            }

            var (delay, bytes) = segments[_next++];
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            Buffer.BlockCopy(bytes, 0, buffer, offset, bytes.Length);
            return bytes.Length;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ReadErrorOverTcp_KeepsTheConnection()
    {
        // The device's own answer, before the listed size, and nothing comes after it.
        var host = new FakeHost { IsUsbConnection = false };
        host.EnqueueResponse("Daqifi/log.bin 9000", NoErrorTerminator);
        host.RawCaptureStreamFactory = () => new TimedSegmentsStream(
            (TimeSpan.Zero, Encoding.ASCII.GetBytes("first half__TRANSFER_ERROR__")),
            (Timeout.InfiniteTimeSpan, []));
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        await Assert.ThrowsAsync<SdCardTransferErrorException>(
            () => ops.DownloadSdCardFileAsync("log.bin", new MemoryStream()).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.DoesNotContain("closelink", host.Calls);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_OverTcpOnV390_APauseAfterTheReplyHasStartedIsNotCut()
    {
        // A pause after the reply has started is the ordinary inactivity window's to judge.
        var host = new FakeHost
        {
            IsUsbConnection = false,
            SdCardTransferIdleTimeout = TimeSpan.FromSeconds(30),
        };
        host.SupportedFeatures.Add(DeviceFeature.SdGetOpenFailureError);
        host.RawCaptureStreamFactory = () => new TimedSegmentsStream(
            (TimeSpan.Zero, Encoding.ASCII.GetBytes("first half ")),
            (TimeSpan.FromMilliseconds(300), Concat(Encoding.ASCII.GetBytes("second half"), EofMarker)));
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await ops.DownloadSdCardFileAsync("log.bin", destination);

        Assert.Equal("first half second half", Encoding.ASCII.GetString(destination.ToArray()));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhileAnotherIsParkedOnTheTransport_RefusesInsteadOfSharingIt()
    {
        // #399: a second reader on a stream an abandoned transfer still holds is the framing
        // corruption the device already refuses to risk elsewhere. Only reachable directly — the
        // facade offers no way to hold a download open.
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost
        {
            RawCaptureStreamFactory = () => new ParkedStream(entered, release.Task),
        };
        var ops = new SdCardOperations(host);
        using var firstDestination = new MemoryStream();
        using var secondDestination = new MemoryStream();

        var first = ops.DownloadSdCardFileAsync("data.bin", firstDestination);
        try
        {
            await entered.Task.WaitAsync(ParkedTestBudget);

            // Bounded: the gate is supposed to answer immediately (it never blocks — it either
            // takes the semaphore or reports the state). A regression that made it wait instead
            // must fail this test, not hang the run.
            var ex = await Assert.ThrowsAsync<SdCardBusyException>(
                () => ops.DownloadSdCardFileAsync("other.bin", secondDestination).WaitAsync(ParkedTestBudget));

            Assert.Contains("still in flight", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("send:SYSTem:STORage:SD:GET \"other.bin\"", host.Calls);
        }
        finally
        {
            release.TrySetResult(true);
            await first.WaitAsync(ParkedTestBudget);
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_OnTheShippingBudget_IsAbandonedAtItsHardDeadline()
    {
        // #399/#401: an abandoned worker is still alive and still owns the transport, so writing the
        // LAN restore at it would put SCPI onto a link a transfer is still reading. The caller is
        // told to reconnect; that re-establishes the interface anyway.
        //
        // Asserted on the budget the library actually ships — thirty minutes, plus the five-second
        // grace HardDeadlineFor adds — on a stepped clock (issue #637). This used to have a twin
        // on a two-second real-time budget, a compromise between "long enough that the settle
        // delay cannot slip past the deadline on a loaded runner" and "short enough to sit in a
        // unit-test suite" that had already lost once on macOS CI. On a clock nobody but this
        // test can move, neither pressure exists: the deadline cannot beat the settle delay,
        // because the settle delay is on the same clock and this test decides when each of them
        // elapses.
        var clock = new FakeTimeProvider();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost
        {
            IsStreaming = true,
            TimeProvider = clock,
            SdCardDownloadTimeout = TimeSpan.FromMinutes(30),
            RawCaptureStreamFactory = () => new ParkedStream(entered, release.Task, new byte[256]),
        };
        var ops = new SdCardOperations(host);
        var reported = 0L;

        // Deliberately not disposed: the worker is still running when the call returns and may
        // still touch this stream. A MemoryStream needs no disposal, and disposing it here would
        // only manufacture a race.
        var destination = new MemoryStream();

        using var guard = new CancellationTokenSource(ParkedTestBudget);

        var download = ops.DownloadSdCardFileAsync(
            "data.bin", destination, new InlineProgress(p => reported = p.BytesReceived));

        try
        {
            // Phase one: walk the clock forward in slices the size of the SD interface settle
            // delay, until the transfer has sent its GET and parked in the read. Slices rather
            // than one jump, because jumping the whole budget here would abandon the transfer
            // before it ever reached the wire.
            await FakeClockPump.UntilAsync(
                clock,
                entered.Task,
                TimeSpan.FromMilliseconds(100),
                "the transfer never reached its parked read, so it never got as far as the wire.",
                ParkedTestBudget);

            Assert.Contains("send:SYSTem:STORage:SD:GET \"data.bin\"", host.Calls);

            // Phase two: the transfer is in flight and ignoring its token. Step past the hard
            // deadline — thirty minutes and five seconds of device time — in one jump.
            await FakeClockPump.UntilAsync(
                clock,
                download,
                TimeSpan.FromMinutes(31),
                "the hard deadline never fired, so the transfer was never abandoned.",
                ParkedTestBudget);

            var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(() => download.WaitAsync(guard.Token));
            Assert.Equal(SdCardTransferStallReason.TransferTimeout, ex.Reason);
            Assert.Equal("data.bin", ex.FileName);
            Assert.Equal(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(5), ex.Timeout);
            Assert.True(reported > 0, "the caller's own progress reporter saw nothing.");
            Assert.Equal(reported, ex.BytesReceived);
            Assert.Contains("abandoned", ex.Message, StringComparison.Ordinal);
            Assert.Contains("reconnect", ex.Message, StringComparison.Ordinal);

            // Abandoned, not cleaned up after: the worker still owns the transport, so none of the
            // restore writes may go out (#399/#401/#533).
            Assert.DoesNotContain("send:" + DisableSd, host.Calls);
            Assert.DoesNotContain("send:" + EnableLan, host.Calls);
            Assert.Equal(0, host.StartStreamingCallCount);
        }
        finally
        {
            release.TrySetResult(true);
            _ = download.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_DataStillArrivesAfterTheBudget_GetsTheWholeFile()
    {
        // A log of some hundred megabytes takes more than the 30 minutes of the budget. While its
        // bytes keep arriving nothing is stuck, so neither of the two limits may end the transfer.
        var clock = new FakeTimeProvider();
        var stream = new OneChunkAMinuteStream(clock, chunks: 90);
        var host = new FakeHost
        {
            TimeProvider = clock,
            SdInterfaceSettleDelay = TimeSpan.Zero,
            SdCardDownloadTimeout = TimeSpan.FromMinutes(30),
            RawCaptureStreamFactory = () => stream,
        };
        using var destination = new MemoryStream();

        var result = await new SdCardOperations(host)
            .DownloadSdCardFileAsync("data.bin", destination)
            .WaitAsync(ParkedTestBudget);

        Assert.Equal(90 * OneChunkAMinuteStream.ChunkSize, result.SizeInBytes);
        Assert.Equal(result.SizeInBytes, destination.Length);
        Assert.True(result.Duration >= TimeSpan.FromMinutes(90));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ALateStart_LeavesTheFullBudgetForTheGapsBetweenBytes()
    {
        // Codex review on #1336: 20 minutes pass before the read, so 10 are left for the first bytes.
        // Once those are here, a gap of 15 minutes is inside the budget again.
        var clock = new FakeTimeProvider();
        var stream = new OneChunkAMinuteStream(clock, chunks: 4, laterGap: TimeSpan.FromMinutes(15));
        var host = new FakeHost
        {
            TimeProvider = clock,
            SdInterfaceSettleDelay = TimeSpan.Zero,
            SdCardDownloadTimeout = TimeSpan.FromMinutes(30),
            RawCaptureStreamFactory = () => stream,
            AfterSend = command =>
            {
                if (command.StartsWith("SYSTem:STORage:SD:GET", StringComparison.Ordinal))
                {
                    clock.Advance(TimeSpan.FromMinutes(20));
                }
            },
        };
        using var destination = new MemoryStream();

        var result = await new SdCardOperations(host)
            .DownloadSdCardFileAsync("data.bin", destination)
            .WaitAsync(ParkedTestBudget);

        Assert.Equal(4 * OneChunkAMinuteStream.ChunkSize, result.SizeInBytes);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_StuckAfterTheBudget_IsAbandonedOneDeadlineAfterItsLastBytes()
    {
        // The other side of the test above: bytes that arrived earlier give a stuck transfer one
        // more deadline, and not more.
        var clock = new FakeTimeProvider();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new OneChunkAMinuteStream(clock, chunks: 90, new ParkedStream(entered, release.Task));
        var host = new FakeHost
        {
            TimeProvider = clock,
            SdInterfaceSettleDelay = TimeSpan.Zero,
            SdCardDownloadTimeout = TimeSpan.FromMinutes(30),
            RawCaptureStreamFactory = () => stream,
        };

        // Not disposed, as in the test above this pair: the worker outlives the call.
        var download = new SdCardOperations(host).DownloadSdCardFileAsync("data.bin", new MemoryStream());

        try
        {
            await Task.WhenAny(entered.Task, download).WaitAsync(ParkedTestBudget);
            clock.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(5));

            var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
                () => download.WaitAsync(ParkedTestBudget));
            Assert.Equal(SdCardTransferStallReason.TransferTimeout, ex.Reason);
            Assert.Equal(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(5), ex.Timeout);
            Assert.True(ex.BytesReceived > 89 * OneChunkAMinuteStream.ChunkSize, $"{ex.BytesReceived} bytes");
        }
        finally
        {
            release.TrySetResult(true);
            _ = download.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_OverWifiWithoutTheFeature_ThrowsBeforeTouchingTheWire()
    {
        var host = new FakeHost
        {
            IsUsbConnection = false,
            UnsupportedFeature = DeviceFeature.SdFileTransferOverWifi,
        };
        var ops = new SdCardOperations(host);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => ops.DownloadSdCardFileAsync("data.bin", destination));

        Assert.Equal(0, host.RawCaptureCount);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_NullDestination_Throws()
    {
        var host = new FakeHost();
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => ops.DownloadSdCardFileAsync("data.bin", (Stream)null!));
        Assert.Equal(0, host.RawCaptureCount);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhileLogging_ThrowsBusy()
    {
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        await ops.StartSdCardLoggingAsync("busy.bin");
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardBusyException>(
            () => ops.DownloadSdCardFileAsync("data.bin", destination));
        Assert.Equal(0, host.RawCaptureCount);
    }

    #endregion

    private static byte[] Concat(byte[] first, byte[] second)
    {
        var combined = new byte[first.Length + second.Length];
        Buffer.BlockCopy(first, 0, combined, 0, first.Length);
        Buffer.BlockCopy(second, 0, combined, first.Length, second.Length);
        return combined;
    }

    /// <summary>
    /// A read-only stream that hands back one scripted segment per read, so a test can script what
    /// each successive <c>SYSTem:STORage:SD:GET</c> sees. A single <see cref="MemoryStream"/> cannot:
    /// the receiver reads greedily, so it would swallow a later segment into the same read.
    /// </summary>
    /// <summary>Hands out one byte per read from an inner stream.</summary>
    private sealed class OneByteReads(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(1, count));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, Math.Min(1, count), cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A write-only, non-seekable destination that records what reached it.</summary>
    private sealed class AppendOnlyStream : Stream
    {
        public MemoryStream Written { get; } = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Written.Write(buffer, offset, count);
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Written.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// A script segment that reads as nothing: the device going quiet, as it does after answering
    /// "No SD Card Detected" until it is asked again. Serial reports that as a zero-length read.
    /// </summary>
    private static readonly byte[] Quiet = [];

    private sealed class ScriptedStream : Stream
    {
        private readonly IReadOnlyList<byte[]> _segments;
        private int _segmentIndex;
        private int _offsetInSegment;

        private ScriptedStream(IReadOnlyList<byte[]> segments) => _segments = segments;

        public static ScriptedStream Of(params byte[][] segments) => new(segments);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_segmentIndex >= _segments.Count)
            {
                return 0;
            }

            var segment = _segments[_segmentIndex];
            var length = Math.Min(count, segment.Length - _offsetInSegment);
            Buffer.BlockCopy(segment, _offsetInSegment, buffer, offset, length);

            // A caller whose buffer is smaller than the segment gets the rest on its next read
            // rather than losing the tail, which would make a fixture quietly mean something else.
            _offsetInSegment += length;
            if (_offsetInSegment >= segment.Length)
            {
                _segmentIndex++;
                _offsetInSegment = 0;
            }

            return length;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer, offset, count));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A stream whose first read parks until the test releases it, deliberately ignoring the
    /// cancellation token — the software stand-in for a worker stuck in native serial I/O that no
    /// token can interrupt, which is the case the download's hard deadline exists to bound. Once
    /// released it delivers one byte and the EOF marker, so a transfer that was merely held open
    /// (rather than abandoned) still finishes cleanly instead of unwinding as a stall.
    /// </summary>
    private sealed class ParkedStream : Stream
    {
        private readonly TaskCompletionSource<bool> _entered;
        private readonly Task _release;
        private byte[]? _beforeParking;
        private bool _delivered;

        /// <param name="entered">Set when a read parks.</param>
        /// <param name="release">What the parked read waits for.</param>
        /// <param name="beforeParking">Bytes the first read delivers, so it is the second that parks.</param>
        public ParkedStream(TaskCompletionSource<bool> entered, Task release, byte[]? beforeParking = null)
        {
            _entered = entered;
            _release = release;
            _beforeParking = beforeParking;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_beforeParking is { } first)
            {
                _beforeParking = null;
                Buffer.BlockCopy(first, 0, buffer, offset, first.Length);
                return first.Length;
            }

            _entered.TrySetResult(true);
            await _release.ConfigureAwait(false);

            if (_delivered)
            {
                return 0;
            }

            _delivered = true;
            var length = Math.Min(count, ReleasedPayload.Length);
            Buffer.BlockCopy(ReleasedPayload, 0, buffer, offset, length);
            return length;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A file that arrives in one chunk for each minute of <paramref name="clock"/>, which the reads
    /// themselves advance, and then the end-of-file marker or the reads of <paramref name="afterwards"/>.
    /// Each chunk after the first takes <paramref name="laterGap"/> instead, when there is one.
    /// </summary>
    private sealed class OneChunkAMinuteStream(
        FakeTimeProvider clock, int chunks, Stream? afterwards = null, TimeSpan? laterGap = null) : MemoryStream
    {
        public const int ChunkSize = 1000;

        private readonly Stream _afterwards =
            afterwards ?? new MemoryStream(Encoding.ASCII.GetBytes("__END_OF_FILE__"));

        private int _read;

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_read == chunks)
            {
                return _afterwards.ReadAsync(buffer, offset, count, cancellationToken);
            }

            clock.Advance(_read++ > 0 && laterGap is { } gap ? gap : TimeSpan.FromMinutes(1));
            cancellationToken.ThrowIfCancellationRequested();
            buffer.AsSpan(offset, ChunkSize).Fill((byte)'x');
            return Task.FromResult(ChunkSize);
        }
    }

    /// <summary>Reports inline, unlike <see cref="Progress{T}"/>, which posts to the thread pool.</summary>
    private sealed class InlineProgress(Action<SdCardTransferProgress> handler) : IProgress<SdCardTransferProgress>
    {
        public void Report(SdCardTransferProgress value) => handler(value);
    }

    /// <summary>
    /// An <see cref="ISdCardOperationHost"/> that records, in order, everything the SD block is
    /// allowed to do to a device: send a command, open a text exchange, run a raw capture, consult
    /// the firmware feature gate, and raise the low-space warning. Everything else throws, so a
    /// change that reaches further fails loudly.
    /// </summary>
    /// <remarks>
    /// The exchange reproduces the real engine's phase order — prepare, then the setup action, then
    /// finalize in a <c>finally</c> once the exchange has started — because several of the tests
    /// above assert exactly that ordering. The call log is guarded by a lock because a download
    /// records its sends from the worker thread the transfer runs on while the calling test is
    /// still reading them; the exchange bookkeeping needs no guard, since a text exchange only ever
    /// runs on the test's own flow.
    /// </remarks>
    private sealed class FakeHost : ISdCardOperationHost
    {
        private readonly List<string> _calls = new();
        private readonly Queue<IReadOnlyList<string>> _responses = new();

        public IReadOnlyList<string> Calls
        {
            get { lock (_calls) { return _calls.ToArray(); } }
        }

        public int ExchangeCount { get; private set; }
        public int RawCaptureCount { get; private set; }

        public bool IsConnected { get; set; } = true;
        public bool IsUsbConnection { get; set; } = true;
        public bool AsyncReadsIgnoreCancellation => false;
        public int SampleRateHz { get; set; } = 100;

        private bool _isStreaming;

        /// <summary>Clearing it ends a logging session too, as the device's one session value does.</summary>
        public bool IsStreaming
        {
            get => _isStreaming;
            set
            {
                _isStreaming = value;
                IsLoggingToSdCard = IsLoggingToSdCard && value;
            }
        }

        public bool IsLoggingToSdCard { get; private set; }

        public bool SendStreamStop()
        {
            var wasStreaming = IsStreaming;
            Send(ScpiMessageProducer.StopStreaming);
            IsStreaming = false;
            return wasStreaming;
        }

        /// <summary>Runs while an operation asks whose stream the device runs.</summary>
        public Action? OnStreamOwnerAsked { get; set; }

        public Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
        {
            OnStreamOwnerAsked?.Invoke();
            return Task.FromResult(DeviceStreamOwner.ThisConnection);
        }

        public Task<SdCardLogFate> AskWhatBecameOfTheLogAsync(CancellationToken cancellationToken) =>
            Task.FromResult(SdCardLogFate.Unknown);

        public Task<string?> AskBoardSerialNumberAsync(CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);

        public bool SamplesCameDuringTheLog => false;

        public void EndSdCardLogWithoutStop() => IsStreaming = false;

        public void StartSdCardLogStream(int rateHz)
        {
            Send(ScpiMessageProducer.StartStreaming(rateHz));
            IsStreaming = true;
            IsLoggingToSdCard = true;
        }

        /// <summary>
        /// The rate <see cref="LowerInheritedStreamingFrequencyAsync"/> lowers
        /// <see cref="SampleRateHz"/> to, standing in for an inherited rate the device's
        /// current cap is below; <c>null</c> leaves the rate alone, as a chosen rate is.
        /// </summary>
        public int? InheritedRateLoweredTo { get; set; }

        /// <summary>The value of <see cref="SampleRateHz"/> when the rate was checked.</summary>
        public List<int> InheritedRateChecks { get; } = new();

        public Task LowerInheritedStreamingFrequencyAsync(CancellationToken cancellationToken)
        {
            InheritedRateChecks.Add(SampleRateHz);
            if (InheritedRateLoweredTo is { } lowered)
            {
                SampleRateHz = lowered;
            }

            return Task.CompletedTask;
        }

        /// <summary>Number of times <see cref="StartStreaming"/> was called, for tests that only
        /// care that a restore happened without pinning the exact position in <see cref="Calls"/>.</summary>
        public int StartStreamingCallCount { get; private set; }

        public TimeSpan SdCardDownloadTimeout { get; set; } = TimeSpan.FromMinutes(30);
        public TimeSpan SdCardTransferIdleTimeout { get; set; } = TimeSpan.FromSeconds(20);

        /// <summary>
        /// The SPI-bus settle period the SD operations wait out. Kept at production's 100ms here,
        /// unlike the device-level doubles that zero it: these tests own the settle behavior and
        /// step <see cref="TimeProvider"/> through it rather than spending it.
        /// </summary>
        public TimeSpan SdInterfaceSettleDelay { get; set; } = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// Zero by default, so a test of a missing card does not wait out the real rechecks; the
        /// tests of the recheck schedule set it and step <see cref="TimeProvider"/> through it.
        /// </summary>
        public TimeSpan SdNoCardRecheckDelay { get; set; } = TimeSpan.Zero;

        /// <summary>
        /// The clock the SD operations read (issue #637). Settable so a test can hand them a
        /// <c>FakeTimeProvider</c> and step one of the budgets above forward rather than spend it.
        /// </summary>
        public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        /// <summary>The one feature <see cref="EnsureSupported"/> refuses; null means everything is supported.</summary>
        public DeviceFeature? UnsupportedFeature { get; set; }

        /// <summary>
        /// Features <see cref="Supports"/> answers yes to. Nearly empty by default, which is what a
        /// real device reports for every version-gated feature until it has told us its
        /// firmware version — so a test that does not care about a gate gets the pre-gate
        /// behaviour rather than silently opting in to the newest one. The exception is the
        /// firmware's own protection of a file, without which each log start lists the card first.
        /// </summary>
        public HashSet<DeviceFeature> SupportedFeatures { get; } = [DeviceFeature.SdLogOverwriteProtection];

        public List<LowSdSpaceWarningEventArgs> LowSpaceWarnings { get; } = new();

        /// <summary>The response timeout each exchange asked for, in order.</summary>
        public List<TimeSpan?> ResponseTimeouts { get; } = new();

        /// <summary>The completion timeout each exchange asked for, in order.</summary>
        public List<TimeSpan?> CompletionTimeouts { get; } = new();

        /// <summary>
        /// Runs after the setup action of the nth exchange (1-based) and before its response is
        /// handed back, so a test can change device state at that exact point.
        /// </summary>
        public Action<int>? AfterExchangeSetup { get; set; }

        /// <summary>Supplies the stream a raw capture reads from. Defaults to an immediately-closed stream.</summary>
        public Func<Stream>? RawCaptureStreamFactory { get; set; }

        /// <summary>When set, <see cref="Send{T}"/> throws this the first time it is called with a
        /// message whose data equals this value — simulating a command that fails outright rather
        /// than one that gets a reply, e.g. a device that drops mid-command.</summary>
        public (string Data, Exception Exception)? ThrowOnSend { get; set; }

        /// <summary>When true, <see cref="StartStreaming"/> throws instead of recording a call —
        /// simulating a resume attempt that fails, e.g. the device dropped after the
        /// <see cref="IsConnected"/> check that gates it.</summary>
        public bool ThrowOnStartStreaming { get; set; }

        /// <summary>
        /// When set, answers every exchange in place of the queue, so a reply can depend on the
        /// time on <see cref="TimeProvider"/> rather than on how many exchanges came before it.
        /// </summary>
        public Func<IReadOnlyList<string>>? Responder { get; set; }

        public void EnqueueResponse(params string[] lines)
        {
            lock (_responses) { _responses.Enqueue(lines); }
        }

        /// <summary>
        /// Queues the same reply for the first query and each of its "no card" rechecks, as a
        /// device with no card fitted gives it every time it is asked.
        /// </summary>
        public void EnqueueAbsentCardResponse(params string[] lines)
        {
            for (var i = 0; i < AbsentCardExchanges; i++)
            {
                EnqueueResponse(lines);
            }
        }

        /// <summary>What each echo-off exchange answers, in turn; echo off once they run out.</summary>
        public Queue<Func<IReadOnlyList<string>>> EchoOffReplies { get; } = new();

        public Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
        {
            beforeEachSend?.Invoke();
            Record("echo-off");
            return Task.FromResult(EchoOffReplies.TryDequeue(out var reply) ? reply() : (IReadOnlyList<string>)["-1"]);
        }

        private void Record(string call)
        {
            lock (_calls) { _calls.Add(call); }
        }

        /// <summary>When set, every <see cref="Send{T}"/> throws it — a link that has gone.</summary>
        public Exception? ThrowOnEverySend { get; set; }

        /// <summary>Runs after each command has been recorded as sent, with the command's text.</summary>
        public Action<string>? AfterSend { get; set; }

        public void Send<T>(IOutboundMessage<T> message)
        {
            if (ThrowOnEverySend != null)
            {
                throw ThrowOnEverySend;
            }

            if (ThrowOnSend is { } throwOn && Equals(message.Data, throwOn.Data))
            {
                ThrowOnSend = null;
                throw throwOn.Exception;
            }

            Record("send:" + message.Data);
            ModelErrorQueue(message.Data?.ToString() ?? string.Empty);
            AfterSend?.Invoke(message.Data?.ToString() ?? string.Empty);
        }

        /// <summary>
        /// The error each <c>SD:GET</c> leaves queued, by attempt (the last entry repeats); null
        /// means that attempt queued nothing. The real device queues it at the next command it
        /// receives, which on the v3.9.0 path is always the drain, so adding it at the GET is the
        /// same thing.
        /// </summary>
        public List<string?> ErrorQueuedByGet { get; } = new();

        private int _getsSent;

        private void ModelErrorQueue(string command)
        {
            if (command.StartsWith("SYSTem:STORage:SD:GET ", StringComparison.Ordinal) && ErrorQueuedByGet.Count > 0)
            {
                var queued = ErrorQueuedByGet[Math.Min(_getsSent, ErrorQueuedByGet.Count - 1)];
                _getsSent++;
                if (queued != null)
                {
                    QueuedErrors.Add(queued);
                }
            }
        }

        public bool Supports(DeviceFeature feature)
        {
            // Asked before every log start, and sends nothing: not part of the order these tests check.
            if (feature != DeviceFeature.SdLogOverwriteProtection)
            {
                Record("supports:" + feature);
            }

            return UnsupportedFeature != feature && SupportedFeatures.Contains(feature);
        }

        public void EnsureSupported(DeviceFeature feature)
        {
            Record("ensure:" + feature);
            if (UnsupportedFeature == feature)
            {
                throw new FeatureNotSupportedException(feature);
            }
        }

        public FeatureNotSupportedException CreateFeatureNotSupportedException(DeviceFeature feature, IReadOnlyList<string> rawDeviceResponse)
            => new(feature, null, null, null, rawDeviceResponse);

        public Task CloseUnusableLinkAsync(string reason)
        {
            Record("closelink");
            return Task.CompletedTask;
        }

        public void RaiseLowSdSpaceWarning(LowSdSpaceWarningEventArgs e)
        {
            Record("lowspace");
            LowSpaceWarnings.Add(e);
        }

        public async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            var index = ++ExchangeCount;
            ResponseTimeouts.Add(responseTimeout);
            CompletionTimeouts.Add(completionTimeout);
            Record("exchange:begin");

            try
            {
                if (prepareAsync != null)
                {
                    await prepareAsync(cancellationToken).ConfigureAwait(false);
                }

                setupAction();
                AfterExchangeSetup?.Invoke(index);

                if (Responder != null)
                {
                    return Responder();
                }

                lock (_responses)
                {
                    return _responses.Count > 0 ? _responses.Dequeue() : Array.Empty<string>();
                }
            }
            finally
            {
                if (finalizeAsync != null)
                {
                    await finalizeAsync().ConfigureAwait(false);
                }

                Record("exchange:end");
            }
        }

        public async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            RawCaptureCount++;
            Record("rawcapture");

            var stream = RawCaptureStreamFactory?.Invoke() ?? new MemoryStream();
            try
            {
                await rawAction(stream, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                AfterRawCapture?.Invoke();
            }
        }

        /// <summary>
        /// Runs once each raw capture has finished, however it finished: the point where the real
        /// capture lets go of the device lock, and where another caller's waiting command would
        /// run next.
        /// </summary>
        public Action? AfterRawCapture { get; set; }

        /// <summary>
        /// Runs ahead of each exclusive block, standing in for the caller that had the device lock
        /// while this one waited for it.
        /// </summary>
        public Func<Task>? BeforeExclusive { get; set; }

        private int _exclusiveDepth;
        private readonly List<Action> _heldForOtherCallers = new();

        /// <summary>
        /// Models the device lock: records where the block starts and ends, and holds back any
        /// <see cref="RunAsAnotherCaller"/> command until it ends, as the real lock makes another
        /// caller wait.
        /// </summary>
        public async Task RunExclusiveAsync(
            Func<CancellationToken, Task> operation,
            CancellationToken cancellationToken = default)
        {
            if (BeforeExclusive != null)
            {
                await BeforeExclusive().ConfigureAwait(false);
            }

            Record("exclusive:begin");
            _exclusiveDepth++;
            try
            {
                await operation(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _exclusiveDepth--;
                Record("exclusive:end");
                if (_exclusiveDepth == 0)
                {
                    var held = _heldForOtherCallers.ToArray();
                    _heldForOtherCallers.Clear();
                    foreach (var command in held)
                    {
                        command();
                    }
                }
            }
        }

        /// <summary>
        /// Another caller's command: it runs now, or, while an exclusive block is in progress,
        /// once that block ends. Recorded as <c>other:</c> + <paramref name="name"/> when it runs.
        /// </summary>
        public void RunAsAnotherCaller(string name, Action command)
        {
            void Run()
            {
                Record("other:" + name);
                command();
            }

            if (_exclusiveDepth > 0)
            {
                _heldForOtherCallers.Add(Run);
            }
            else
            {
                Run();
            }
        }

        // Outside the SD block's remit — reaching for any of these is a regression, not a refinement.
        public DeviceMetadata Metadata => throw new NotSupportedException();

        public void UpdateMetadata(Func<DeviceMetadata, DeviceMetadata> change) => throw new NotSupportedException();
        public long ChannelStateVersion => throw new NotSupportedException();
        public void StopStreaming() => throw new NotSupportedException();

        public void StartStreaming()
        {
            StartStreamingCallCount++;

            if (ThrowOnStartStreaming)
            {
                // As DaqifiStreamingDevice.StartStreaming does, this leaves no session recorded.
                throw new InvalidOperationException("Simulated StartStreaming failure.");
            }

            Record("send:SYSTem:StartStreamData " + SampleRateHz);
            IsStreaming = true;
        }
        public void Disconnect() => throw new NotSupportedException();

        /// <summary>
        /// The device's channels, as <see cref="SnapshotChannels"/> hands them out. The SD log start
        /// reads them for the channel set it records and the digital port enable it sends (#1100).
        /// Empty by default: a device that has not described its channels yet.
        /// </summary>
        public List<IChannel> Channels { get; } = new();

        public IReadOnlyList<IChannel> SnapshotChannels() => Channels.ToArray();

        public void SendEnabledAnalogChannels()
        {
            var analog = Channels.Where(channel => channel.Type == ChannelType.Analog).ToArray();
            if (analog.Length > 0)
            {
                Send(ScpiMessageProducer.EnableAdcChannels(
                    analog.Where(channel => channel.IsEnabled).Aggregate(0u, (mask, channel) => mask | (1u << channel.ChannelNumber))));
            }
        }
        public void WithChannelsLock(Action action) => throw new NotSupportedException();

        /// <summary>
        /// What the device's SCPI error queue holds, oldest first.
        /// <see cref="DrainErrorQueueUntilEmptyAsync"/> hands it all back and empties it, as the
        /// real drain does when it reads to "No error".
        /// </summary>
        public List<string> QueuedErrors { get; } = new();

        /// <summary>When set, <see cref="DrainErrorQueueUntilEmptyAsync"/> fails with it instead of reading.</summary>
        public Exception? ThrowOnDrain { get; set; }

        /// <summary>
        /// The drains (1-based, in order) whose first reply goes missing: they read nothing,
        /// leave the queue as it was, and report that they did not reach "No error".
        /// </summary>
        public HashSet<int> DrainsThatStopEarly { get; } = new();

        /// <summary>
        /// The drains (1-based, in order) the device answers but whose reply is lost: the device
        /// takes everything off the queue, and the drain reads nothing and reports that it did not
        /// reach "No error".
        /// </summary>
        public HashSet<int> DrainsThatEmptyTheQueueAndLoseTheReply { get; } = new();

        /// <summary>The read cap each drain asked for, in order.</summary>
        public List<int> DrainCaps { get; } = new();

        /// <summary>The wait for the first reply each drain asked for, in order.</summary>
        public List<TimeSpan?> DrainFirstResponseTimeouts { get; } = new();

        public Task<ErrorQueueDrainResult> DrainErrorQueueUntilEmptyAsync(
            int maxIterations,
            TimeSpan? firstResponseTimeout,
            CancellationToken cancellationToken = default,
            Action? beforeEachQuery = null)
        {
            beforeEachQuery?.Invoke();
            Record("drain");
            DrainCaps.Add(maxIterations);
            DrainFirstResponseTimeouts.Add(firstResponseTimeout);

            if (ThrowOnDrain != null)
            {
                return Task.FromException<ErrorQueueDrainResult>(ThrowOnDrain);
            }

            if (DrainsThatStopEarly.Contains(DrainCaps.Count))
            {
                return Task.FromResult(new ErrorQueueDrainResult(Array.Empty<string>(), ReachedEmpty: false));
            }

            if (DrainsThatEmptyTheQueueAndLoseTheReply.Contains(DrainCaps.Count))
            {
                QueuedErrors.Clear();
                return Task.FromResult(new ErrorQueueDrainResult(Array.Empty<string>(), ReachedEmpty: false));
            }

            var drained = QueuedErrors.ToArray();
            QueuedErrors.Clear();
            return Task.FromResult(new ErrorQueueDrainResult(drained, ReachedEmpty: true));
        }

        /// <summary>The SD block drains through <see cref="DrainErrorQueueUntilEmptyAsync"/>, which says whether it reached "No error".</summary>
        public Task<IReadOnlyList<string>> DrainErrorQueueAsync(
            int maxIterations = 256,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void RaiseStreamFrameDiscarded(StreamFrameDiscardedEventArgs e) => throw new NotSupportedException();
        public void RaiseGapDetected(TimestampGapEventArgs e) => throw new NotSupportedException();
        public void RaiseRawStreamFrame(DaqifiOutMessage message) => throw new NotSupportedException();
        public Action? PrepareStreamDecodeFailure(Exception error) => throw new NotSupportedException();
    }
}
