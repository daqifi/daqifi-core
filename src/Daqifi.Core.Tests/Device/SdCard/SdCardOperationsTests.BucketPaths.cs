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
    public async Task DownloadSdCardFileAsync_LeafNameOfABucketFile_DoesNotTakeTheBucketFilesSize()
    {
        // A GET of the bare name opens DAQiFi/only.bin, which is not on the card. The size the
        // listing gave P001/only.bin is not that file's size, so an empty reply stays an empty
        // transfer and is not reported as a downloaded empty file.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.ListingLines.Add("DAQiFi/P001/only.bin 0");
        device.Connect();
        await device.GetSdCardFilesAsync();
        using var destinationStream = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => device.DownloadSdCardFileAsync("only.bin", destinationStream));

        Assert.Null(ex.ListedSizeInBytes);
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
