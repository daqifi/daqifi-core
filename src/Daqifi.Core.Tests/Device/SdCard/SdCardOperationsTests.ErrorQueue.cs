using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Firmware;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// SD list, storage and delete read "no card" and refusals from the error queue as well as from
/// today's in-band text (issue #1145). Strict-SCPI firmware (daqifi-nyquist-firmware#1274) drops
/// the <c>Error !! No SD Card Detected</c> text and the <c>**ERROR</c> line, and queues
/// <c>-241 Hardware missing</c> for a missing card. Each case runs against two fakes, today's
/// texts and the queue only, and both must give the same answer.
/// </summary>
public partial class SdCardOperationsTests
{
    private const string QueueHardwareMissing = "-241,\"Hardware missing\"";
    private const string QueueExecutionError = "-200,\"Execution error\"";

    /// <summary>Today's firmware: the text, the volunteered line, and the queue reply.</summary>
    private static List<string> TodaysNoCardReply() => new()
    {
        "Error !! No SD Card Detected",
        "**ERROR: -200, \"Execution error\"",
        QueueExecutionError,
    };

    #region Storage

    [Fact]
    public async Task GetSdCardStorageAsync_QueueOnlyHardwareMissing_ThrowsNotPresentAfterTheRechecks()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        EnqueueAbsentCard(device, new List<string> { QueueHardwareMissing });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.GetSdCardStorageAsync());

        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
        Assert.Equal(QueueHardwareMissing, ex.LastScpiError);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_TextAndQueueBothSayNoCard_ThrowsNotPresentWithTheVolunteeredLine()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        EnqueueAbsentCard(device, TodaysNoCardReply());
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.GetSdCardStorageAsync());

        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
        Assert.StartsWith("**ERROR", ex.LastScpiError);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_QueueOnlyExecutionError_IsAGenericFailureNotNoCard()
    {
        // -200 alone is not "no card" (issue #1145): retried once as a transient, then reported.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { QueueExecutionError });
        device.ResponseSequence.Enqueue(new List<string> { QueueExecutionError });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => device.GetSdCardStorageAsync());

        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Equal(QueueExecutionError, ex.LastScpiError);
        Assert.Contains(QueueExecutionError, ex.Message);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_QueueOnlyUndefinedHeader_ThrowsFeatureNotSupported()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "-113,\"Undefined header\"" });
        device.ResponseSequence.Enqueue(new List<string> { "-113,\"Undefined header\"" });
        device.Connect();

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(() => device.GetSdCardStorageAsync());

        Assert.Equal(DeviceFeature.SdStorageQuery, ex.Feature);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_StaleQueueRefusalNextToFigures_ReturnsTheStorageWithoutARetry()
    {
        // The queue can hold an entry from an earlier command; figures that parse are the answer.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "1024,4096", QueueExecutionError });
        device.Connect();

        var storage = await device.GetSdCardStorageAsync();

        Assert.Equal(1024L, storage.FreeBytes);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    #endregion

    #region List

    [Fact]
    public async Task GetSdCardFilesAsync_QueueOnlyHardwareMissing_ThrowsNotPresentAfterTheRechecks()
    {
        // Before #1145 this was an empty card: no entries, no in-band error, and the terminator's
        // code was never read.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        EnqueueAbsentCard(device, new List<string> { QueueHardwareMissing });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.GetSdCardFilesAsync());

        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
        Assert.Equal(QueueHardwareMissing, ex.LastScpiError);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_QueueOnlyHardwareMissingOnMarkerFirmware_ThrowsNotPresent()
    {
        // On v3.8.0+ the same reply used to read as an unexplained missing end marker.
        var device = MarkerCapableDevice();
        EnqueueAbsentCard(device, new List<string> { QueueHardwareMissing });
        device.Connect();

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.GetSdCardFilesAsync());

        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_TextAndQueueBothSayNoCard_ThrowsNotPresentWithTheVolunteeredLine()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        EnqueueAbsentCard(device, TodaysNoCardReply());
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.GetSdCardFilesAsync());

        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
        Assert.StartsWith("**ERROR", ex.LastScpiError);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_QueueOnlyExecutionErrorWithNoEntries_IsAFailedListingNotAnEmptyCard()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { QueueExecutionError });
        device.ResponseSequence.Enqueue(new List<string> { QueueExecutionError });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => device.GetSdCardFilesAsync());

        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Equal(QueueExecutionError, ex.LastScpiError);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_StaleQueueRefusalNextToEntries_ReturnsTheEntriesWithoutARetry()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/log_20240115_103000.bin 4096", QueueExecutionError });
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Equal("log_20240115_103000.bin", Assert.Single(files).FileName);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    #endregion

    #region Delete

    [Fact]
    public async Task DeleteSdCardFileAsync_QueueOnlyHardwareMissing_ThrowsNotPresent()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { QueueHardwareMissing });
        device.ResponseSequence.Enqueue(new List<string> { QueueHardwareMissing });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.DeleteSdCardFileAsync("data.bin"));

        Assert.Equal(QueueHardwareMissing, ex.LastScpiError);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_TextAndQueueBothSayNoCard_ThrowsNotPresent()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(TodaysNoCardReply());
        device.ResponseSequence.Enqueue(TodaysNoCardReply());
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.DeleteSdCardFileAsync("data.bin"));

        Assert.StartsWith("**ERROR", ex.LastScpiError);
    }

    [Theory]
    [InlineData("data.bin")]
    [InlineData("engine test.csv")]
    public async Task DeleteSdCardFileAsync_QueueOnlyRefusalWithTheFileStillListed_ThrowsAndResendsTheDeleteOnce(string fileName)
    {
        // Before #1145 a refusal that only the queue reported read as a successful delete.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var refused = new List<string> { $"Daqifi/{fileName} 1024", "__END_OF_LIST__ OK", QueueExecutionError };
        device.ResponseSequence.Enqueue(refused);
        device.ResponseSequence.Enqueue(new List<string>(refused));
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => device.DeleteSdCardFileAsync(fileName));

        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Contains("delete operation failed", ex.Message);
        Assert.Equal(QueueExecutionError, ex.LastScpiError);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_TodaysRefusalWithTheFileStillListed_ThrowsTheSameWay()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var refused = new List<string>
        {
            "**ERROR: -200, \"Execution error\"",
            "Daqifi/data.bin 1024",
            "__END_OF_LIST__ OK",
            QueueExecutionError,
        };
        device.ResponseSequence.Enqueue(refused);
        device.ResponseSequence.Enqueue(new List<string>(refused));
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => device.DeleteSdCardFileAsync("data.bin"));

        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Contains("delete operation failed", ex.Message);
    }

    #endregion

    #region Entries an earlier command left on the queue (review on #1164)

    [Fact]
    public async Task GetSdCardFilesAsync_TwoStaleErrorsQueuedAndAnEmptyCompletedWalk_ReturnsAnEmptyCard()
    {
        // Review on #1164: a present, empty card with two -200s left by earlier commands. Each walk
        // finished, but the terminator popped an old error and the listing threw. The queue is now
        // read empty before the listing, so its reply is the listing's own.
        var device = MarkerCapableDevice();
        device.QueuedErrors.Enqueue(QueueExecutionError);
        device.QueuedErrors.Enqueue(QueueExecutionError);
        device.ResponseSequence.Enqueue(new List<string> { "__END_OF_LIST__ OK" });
        device.ResponseSequence.Enqueue(new List<string> { "__END_OF_LIST__ OK" });
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Empty(files);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
        Assert.Empty(device.QueuedErrors);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_StaleHardwareMissingQueuedAndAnEmptyCard_ReturnsAnEmptyCard()
    {
        // Pre-marker firmware gives an empty card no marker at all, so only the queue read ahead of
        // the listing keeps an old -241 from reading as "no card".
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.QueuedErrors.Enqueue(QueueHardwareMissing);
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Empty(files);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_QueueOnlyHardwareMissingWithAnEmptyQueueBefore_StillThrowsNotPresent()
    {
        // The genuine case next to the stale ones: nothing was queued, and the listing's own reply
        // is -241. Every attempt reads the queue empty first.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        EnqueueAbsentCard(device, new List<string> { QueueHardwareMissing });
        device.Connect();

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.GetSdCardFilesAsync());

        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
        Assert.Equal(AbsentCardExchanges, device.ErrorQueueReadCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_UnansweredQueueReadAndAnUnattributedHardwareMissing_ReturnsAnEmptyCard()
    {
        // The read ahead of the listing got no answer, so the queue was never proven empty and the
        // -241 may be an entry an earlier command left: it is not read as "no card".
        var device = new RetryableSdCardStreamingDevice("TestDevice") { UnansweredErrorQueueReads = 1 };
        device.ResponseSequence.Enqueue(new List<string> { QueueHardwareMissing });
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Empty(files);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_QueueRefusalNextToAnEmptyCompletedWalk_ReturnsAnEmptyCard()
    {
        // The end marker says the walk finished, which proves it ran, so the refusal in the queue
        // is not the listing's own even though the queue was read empty before it.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string> { "__END_OF_LIST__ OK", QueueExecutionError });
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Empty(files);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_StaleHardwareMissingQueued_ReturnsTheStorageWithoutARecheck()
    {
        // Review on #1164: a valid 1024/4096 reply next to an old -241 went into the no-card recheck.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.QueuedErrors.Enqueue(QueueHardwareMissing);
        device.ResponseSequence.Enqueue(new List<string> { "1024,4096" });
        device.Connect();

        var storage = await device.GetSdCardStorageAsync();

        Assert.Equal(1024L, storage.FreeBytes);
        Assert.Equal(4096L, storage.TotalBytes);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_HardwareMissingNextToFiguresThatParse_ReturnsTheStorageWithoutARecheck()
    {
        // Figures that parse are the device's answer, whatever the queue says.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "1024,4096", QueueHardwareMissing });
        device.Connect();

        var storage = await device.GetSdCardStorageAsync();

        Assert.Equal(1024L, storage.FreeBytes);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_StaleErrorQueued_DeletesOnceAndDoesNotResend()
    {
        // An old -200 popped by the delete's terminator read as the delete being refused, and the
        // DELETE went out again for a file the first one had removed.
        var device = MarkerCapableDevice();
        device.QueuedErrors.Enqueue(QueueExecutionError);
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/keep.bin 10", "__END_OF_LIST__ OK" });
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/keep.bin 10", "__END_OF_LIST__ OK" });
        device.Connect();

        await device.DeleteSdCardFileAsync("data.bin");

        Assert.Equal(1, device.ExecuteTextCommandCallCount);
        Assert.Single(device.SentMessages, m => m.Data.StartsWith("SYSTem:STORage:SD:DELete", System.StringComparison.Ordinal));
        Assert.Equal("keep.bin", Assert.Single(device.SdCardFiles).FileName);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_UnansweredQueueReadAndQueueOnlyRefusalWithTheFileStillListed_Throws()
    {
        // Review on #1164: the queue read ahead of the delete got no reply, so the terminator's
        // -200 was not attributed to the DELETE, and the delete reported success while the
        // completed listing still held data.bin.
        var device = MarkerCapableDevice();
        device.UnansweredErrorQueueReads = 1;
        device.ResponseSequence.Enqueue(new List<string>
        {
            "Daqifi/data.bin 10",
            "Daqifi/keep.bin 10",
            "__END_OF_LIST__ OK",
            QueueExecutionError,
        });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => device.DeleteSdCardFileAsync("data.bin"));

        Assert.Equal(QueueExecutionError, ex.LastScpiError);
        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_UnansweredQueueReadAndAnUnattributedErrorWithTheFileGone_Deletes()
    {
        // The same unattributed -200, but the completed listing no longer holds the file: the
        // delete happened, and the error is not held against it.
        var device = MarkerCapableDevice();
        device.UnansweredErrorQueueReads = 1;
        device.ResponseSequence.Enqueue(new List<string>
        {
            "Daqifi/keep.bin 10",
            "__END_OF_LIST__ OK",
            QueueExecutionError,
        });
        device.Connect();

        await device.DeleteSdCardFileAsync("data.bin");

        Assert.Equal("keep.bin", Assert.Single(device.SdCardFiles).FileName);
        Assert.Single(device.SentMessages, m => m.Data.StartsWith("SYSTem:STORage:SD:DELete", System.StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_UnansweredQueueReadAndAnUnattributedErrorWithAnUnmarkedListing_ThrowsAndKeepsTheCache()
    {
        // Review on #1164 (round 3): pre-marker firmware (3.7.2) cannot say its walk finished, so
        // data.bin missing from an unmarked listing does not prove the delete happened. With the
        // -200 unattributed, the delete stays unconfirmed: it throws and the cache keeps data.bin.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/data.bin 10", "Daqifi/keep.bin 10" });
        device.Connect();
        await device.GetSdCardFilesAsync();

        device.UnansweredErrorQueueReads = 1;
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/keep.bin 10", QueueExecutionError });

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => device.DeleteSdCardFileAsync("data.bin"));

        Assert.Equal(QueueExecutionError, ex.LastScpiError);
        Assert.Equal(new[] { "data.bin", "keep.bin" }, device.SdCardFiles.Select(f => f.FileName).ToArray());
    }

    #endregion

    #region Command echo (review on #1164)

    [Theory]
    [InlineData("SYSTem:STORage:SD:LIST?", "SYSTem:ERRor?")]
    [InlineData("DAQIFI> SYSTem:STORage:SD:LIST?", "DAQIFI> SYSTem:ERRor?")]
    public async Task GetSdCardFilesAsync_EchoedCommandsAndQueueOnlyHardwareMissing_ThrowsNotPresent(
        string listEcho, string errorEcho)
    {
        // Review on #1164: with echo back on after a board reset, the echoes counted as listing
        // entries, so a marker-capable board with no card reported an incomplete listing.
        var device = MarkerCapableDevice();
        EnqueueAbsentCard(device, new List<string> { listEcho, errorEcho, QueueHardwareMissing });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.GetSdCardFilesAsync());

        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
        Assert.Equal(QueueHardwareMissing, ex.LastScpiError);
    }

    [Theory]
    [InlineData("DAQIFI>")]
    [InlineData("  ")]
    public async Task GetSdCardFilesAsync_BarePromptOrBlankLineAndQueueOnlyHardwareMissing_ThrowsNotPresent(
        string line)
    {
        // Neither line is a listing entry, so neither hides the refusal in the queue.
        var device = MarkerCapableDevice();
        EnqueueAbsentCard(device, new List<string> { line, QueueHardwareMissing });
        device.Connect();

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.GetSdCardFilesAsync());

        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_EchoedCommandsAndQueueOnlyHardwareMissing_ThrowsNotPresent()
    {
        var device = MarkerCapableDevice();
        var reply = new List<string>
        {
            "SYSTem:STORage:SD:DELete \"data.bin\"",
            "SYSTem:STORage:SD:LIST?",
            "SYSTem:ERRor?",
            QueueHardwareMissing,
        };
        device.ResponseSequence.Enqueue(reply);
        device.ResponseSequence.Enqueue(new List<string>(reply));
        device.Connect();

        await Assert.ThrowsAsync<SdCardNotPresentException>(() => device.DeleteSdCardFileAsync("data.bin"));
    }

    #endregion

    #region Format (issue #991)

    /// <summary>
    /// A format's first exchange as each fake answers it. The status (<c>0,0</c>: not running) sits
    /// ahead of the queue reply only because these doubles treat a reply that ends in one as the
    /// whole answer; the format reads both by their shape wherever they sit.
    /// </summary>
    public static TheoryData<string, string[]> FormatRefusals() => new()
    {
        // Today's firmware: the text, the volunteered line, and the queue reply.
        { "no card, today's texts", new[] { "Error !! No SD Card Detected", "**ERROR: -200, \"Execution error\"", "0,0", QueueExecutionError } },
        // Strict-SCPI firmware: nothing in-band, only -241 on the queue.
        { "no card, queue only", new[] { "0,0", QueueHardwareMissing } },
        { "refused, today's texts", new[] { "**ERROR: -200, \"Execution error\"", "0,0", QueueExecutionError } },
        { "refused, queue only", new[] { "0,0", QueueExecutionError } },
    };

    [Theory]
    [MemberData(nameof(FormatRefusals))]
    public async Task FormatSdCardAsync_RefusedByTheDevice_IsReportedFromTheQueueNotFinished(string refusal, string[] reply)
    {
        // Issue #991: the format read its refusal only from the in-band texts, so on strict-SCPI
        // firmware a format refused for no card reported Finished. It now reads the queue the way
        // list, storage and delete do: drained first, then SYSTem:ERRor? right after the format.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(reply.ToList());
        device.Connect();

        var ex = await Assert.ThrowsAnyAsync<SdCardOperationException>(() => device.FormatSdCardAsync());

        if (refusal.StartsWith("no card", System.StringComparison.Ordinal))
        {
            Assert.IsType<SdCardNotPresentException>(ex);
        }
        else
        {
            Assert.IsNotType<SdCardNotPresentException>(ex);
            Assert.Contains("refused", ex.Message, System.StringComparison.Ordinal);
        }

        // The volunteered line is kept for the message while the firmware prints one; otherwise
        // the queue's reply stands in for it.
        Assert.Equal(reply.FirstOrDefault(l => l.StartsWith("**ERROR", System.StringComparison.Ordinal)) ?? reply[^1], ex.LastScpiError);

        // The queue was read empty before the format, and asked right after it.
        var sent = device.SentMessages.Select(m => m.Data).ToList();
        var format = sent.IndexOf("SYSTem:STORage:SD:FORmat");
        Assert.True(device.ErrorQueueReadCount >= 1);
        Assert.Contains("SYSTem:ERRor?", sent.Take(format));
        Assert.Equal("SYSTem:ERRor?", sent[format + 1]);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);

        // And the bus was handed back.
        Assert.Equal(new[] { "SYSTem:STORage:SD:ENAble 0", "SYSTem:COMMunicate:LAN:ENAbled 1" }, sent.TakeLast(2));
    }

    public static TheoryData<string, string[], string[]?> FormatRefusedWhileAnEarlierFormatRuns() => new()
    {
        // The earlier format is running, then done: this call's refusal is reported once it is over.
        { "running then done, queue only", new[] { "1,40", QueueExecutionError }, new[] { "2,100" } },
        { "running then done, today's texts", new[] { "**ERROR: -200, \"Execution error\"", "1,40", QueueExecutionError }, new[] { "2,100" } },
        // The earlier format has just finished: its "done" is not this call's result.
        { "already done, queue only", new[] { "2,100", QueueExecutionError }, null },
    };

    [Theory]
    [MemberData(nameof(FormatRefusedWhileAnEarlierFormatRuns))]
    public async Task FormatSdCardAsync_RefusedWhileAnEarlierFormatRuns_ReportsTheRefusalNotTheEarlierResult(
        string scenario, string[] firstReply, string[]? laterReply)
    {
        // Codex review on #1138: the device refuses a second format while one runs, and FORmat?
        // reports the earlier one. Its "running" made the queue's refusal look stale, and its
        // "done" was reported as this call's success.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(firstReply.ToList());
        if (laterReply != null)
        {
            device.ResponseSequence.Enqueue(laterReply.ToList());
        }

        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => device.FormatSdCardAsync());

        Assert.Contains("refused", ex.Message, System.StringComparison.Ordinal);
        Assert.Equal(firstReply.FirstOrDefault(l => l.StartsWith("**ERROR", System.StringComparison.Ordinal)) ?? QueueExecutionError, ex.LastScpiError);

        // The bus stayed with the card until the earlier format was over, then was handed back.
        Assert.Equal(laterReply == null ? 1 : 2, device.ExecuteTextCommandCallCount);
        Assert.Equal(new[] { "SYSTem:STORage:SD:ENAble 0", "SYSTem:COMMunicate:LAN:ENAbled 1" }, device.SentMessages.Select(m => m.Data).TakeLast(2));
        Assert.False(string.IsNullOrEmpty(scenario));
    }

    [Fact]
    public async Task FormatSdCardAsync_QueueRefusalAfterADrainThatDidNotEmptyTheQueue_IsNotPinnedOnTheFormat()
    {
        // The queue's reply belongs to the format only when the drain read it to "No error":
        // otherwise it may be an older command's entry, and a finished format is not refused for it.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.UnansweredErrorQueueReads = 1;
        device.ResponseSequence.Enqueue(new List<string> { "2,100", QueueHardwareMissing });
        device.Connect();

        await device.FormatSdCardAsync();

        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    #endregion
}
