using Daqifi.Core.Device.SdCard;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Deletes of files the firmware put in a bucket folder (issue #1174). The delete confirms its
/// result from the listing that comes back with it, and a file with the same name in another
/// bucket is a different file: it must not count as the deleted file still being there.
/// </summary>
public partial class SdCardOperationsTests
{
    [Fact]
    public async Task DeleteSdCardFileAsync_RefusedBareNameOfBucketFile_ReportsItsPath()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        const string error = "**ERROR: -200,\"Execution error\"";
        device.CannedTextResponse = new List<string>
        {
            error,
            "DAQiFi/P001/only.bin 12",
            "__END_OF_LIST__ OK",
        };
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.DeleteSdCardFileAsync("ONLY.bin"));

        Assert.Equal(error, ex.LastScpiError);
        Assert.Contains("P001/only.bin", ex.Message);
        Assert.Empty(device.SdCardFiles);
        Assert.DoesNotContain(device.SentMessages, m => m.Data.Contains("P001/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_UnattributedRefusalOfBareName_ReportsBothBucketPaths()
    {
        var device = MarkerCapableDevice();
        device.UnansweredErrorQueueReads = 1;
        device.ResponseSequence.Enqueue(new List<string>
        {
            "DAQiFi/P001/only.bin 12",
            "DAQiFi/P002/ONLY.bin 13",
            "__END_OF_LIST__ OK",
            QueueExecutionError,
        });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.DeleteSdCardFileAsync("only.bin"));

        Assert.Equal(QueueExecutionError, ex.LastScpiError);
        Assert.Contains("P001/only.bin", ex.Message);
        Assert.Contains("P002/ONLY.bin", ex.Message);
        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_AcceptedTopLevelDelete_LeavesSameNamedBucketFileListed()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "DAQiFi/P001/only.bin 12",
            "__END_OF_LIST__ OK",
        };
        device.Connect();

        await device.DeleteSdCardFileAsync("only.bin");

        Assert.Equal("P001/only.bin", Assert.Single(device.SdCardFiles).RelativePath);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_BucketFile_ASameNamedFileInAnotherBucketDoesNotCountAsStillThere()
    {
        // The error line has no origin, so the listing decides. P001/dup.bin is not in it;
        // P002/dup.bin is, and it is a different file.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
            "DAQiFi/dup.bin 7",
            "DAQiFi/P002/dup.bin 12",
            "__END_OF_LIST__ OK",
        };
        device.Connect();

        await device.DeleteSdCardFileAsync("P001/dup.bin");

        Assert.Contains(
            "SYSTem:STORage:SD:DELete \"P001/dup.bin\"",
            device.SentMessages.Select(m => m.Data));
        Assert.Equal(
            new[] { "dup.bin", "P002/dup.bin" },
            device.SdCardFiles.Select(f => f.RelativePath));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_BucketFileStillListed_Throws()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
            "DAQiFi/P001/dup.bin 12",
            "DAQiFi/P002/dup.bin 12",
            "__END_OF_LIST__ OK",
        };
        device.Connect();

        await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.DeleteSdCardFileAsync("P001/dup.bin"));

        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_LeafNameOfABucketFile_DownloadsTheBucketFileWithItsSize()
    {
        // Before the bare name was resolved, a GET of it opened DAQiFi/only.bin, which is not on
        // the card, and the bucket file's size was rightly not used for it. Now the one listed
        // entry with that name is asked for by its path, so its size is the right one, and an
        // empty reply is the empty file it is listed as.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.ListingLines.Add("DAQiFi/P001/only.bin 0");
        device.Connect();
        await device.GetSdCardFilesAsync();
        using var destinationStream = new MemoryStream();

        var result = await device.DownloadSdCardFileAsync("only.bin", destinationStream);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Contains("SYSTem:STORage:SD:GET \"P001/only.bin\"", device.SentMessages.Select(m => m.Data));
        Assert.DoesNotContain("SYSTem:STORage:SD:GET \"only.bin\"", device.SentMessages.Select(m => m.Data));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_SameNameInABucket_UsesTheTopLevelFilesOwnSize()
    {
        // Before #1174 the two entries had the same name, so the size was ambiguous and an empty
        // top-level file could not download as empty.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.ListingLines.Add("DAQiFi/data.bin 0");
        device.ListingLines.Add("DAQiFi/P001/data.bin 4096");
        device.Connect();
        await device.GetSdCardFilesAsync();
        using var destinationStream = new MemoryStream();

        var result = await device.DownloadSdCardFileAsync("data.bin", destinationStream);

        Assert.Equal(0, result.SizeInBytes);
    }
}
