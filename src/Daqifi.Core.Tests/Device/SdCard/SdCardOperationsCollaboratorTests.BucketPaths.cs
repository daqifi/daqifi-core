using Daqifi.Core.Device.SdCard;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Downloads of files the firmware put in a bucket folder (issue #1174). When the log directory
/// is full, the firmware writes new files to <c>DAQiFi/P###/</c> (firmware #689) and opens a
/// file only by its path in the log directory. A download asks for that path and uses that
/// entry's listed size, never the size of a file with the same name in another folder.
/// </summary>
public partial class SdCardOperationsCollaboratorTests
{
    [Fact]
    public async Task DownloadSdCardFileAsync_BucketFile_SendsItsPathAndUsesItsOwnListedSize()
    {
        // Three files share one name: one at the top and one in each bucket. Only P001's is
        // empty, so an empty reply is a legitimate empty file only if the download used P001's
        // size and not another entry's.
        var host = new FakeHost();
        host.EnqueueResponse(
            "DAQiFi/dup.bin 50",
            "DAQiFi/P001/dup.bin 0",
            "DAQiFi/P002/dup.bin 100",
            NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("P001/dup.bin", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Equal("P001/dup.bin", result.FileName);
        Assert.Equal(1, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"P001/dup.bin\""));
        Assert.DoesNotContain(host.Calls, c => c == "send:SYSTem:STORage:SD:GET \"dup.bin\"");
    }

    [Fact]
    public async Task GetSdCardFilesAsync_MixedListing_KeepsEachFilesPathInTheLogDirectory()
    {
        var host = new FakeHost();
        host.EnqueueResponse(
            "DAQiFi/log_20261207_111438.bin 10288",
            "DAQiFi/P001/log_20261208_211934.bin 6338",
            "DAQiFi/P001/rel21a.bin 6338",
            "DAQiFi/P002/rel21a.bin 12",
            NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var files = await ops.GetSdCardFilesAsync();

        Assert.Equal(
            new[] { "log_20261207_111438.bin", "P001/log_20261208_211934.bin", "P001/rel21a.bin", "P002/rel21a.bin" },
            files.Select(f => f.RelativePath));
        Assert.Equal(
            new[] { "log_20261207_111438.bin", "log_20261208_211934.bin", "rel21a.bin", "rel21a.bin" },
            files.Select(f => f.FileName));
        Assert.Equal(files.Select(f => f.RelativePath), ops.SdCardFiles.Select(f => f.RelativePath));
    }
}
