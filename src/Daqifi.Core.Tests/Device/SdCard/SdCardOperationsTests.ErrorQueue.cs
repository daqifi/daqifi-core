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

    [Fact]
    public async Task DeleteSdCardFileAsync_QueueOnlyRefusalWithTheFileStillListed_ThrowsAndResendsTheDeleteOnce()
    {
        // Before #1145 a refusal that only the queue reported read as a successful delete.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var refused = new List<string> { "Daqifi/data.bin 1024", "__END_OF_LIST__ OK", QueueExecutionError };
        device.ResponseSequence.Enqueue(refused);
        device.ResponseSequence.Enqueue(new List<string>(refused));
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(() => device.DeleteSdCardFileAsync("data.bin"));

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
}
