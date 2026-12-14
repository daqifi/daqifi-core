using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Downloads of files the firmware put in a bucket folder (issue #1174). When the log directory
/// is full, the firmware writes new files to <c>DAQiFi/P###/</c> (firmware #689) and opens a
/// file only by its path in the log directory. A download asks for that path and uses that
/// entry's listed size, never the size of a file with the same name in another folder.
/// A caller's bare file name is resolved against the last listing to the path of the one entry
/// with that name; a name two buckets hold is refused before anything is sent.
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

    [Fact]
    public async Task DownloadSdCardFileAsync_BareNameOnlyInABucket_SendsItsPathAndUsesItsListedSize()
    {
        // What daqifi-app does after a recording on a full log directory: it lists, shows the
        // FileName, and downloads by it. The device opens the file only by its path (#1174).
        // P001's entry is the only one listed as empty, so an empty reply downloading as an
        // empty file proves its size was the one used.
        var host = new FakeHost();
        host.EnqueueResponse(
            "DAQiFi/log_20261207_111438.bin 10288",
            "DAQiFi/P001/log_20261211_140808.bin 0",
            NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("LOG_20261211_140808.bin", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Equal("LOG_20261211_140808.bin", result.FileName);
        Assert.Equal(1, host.Calls.Count(c => c == "send:SYSTem:STORage:SD:GET \"P001/log_20261211_140808.bin\""));
        Assert.DoesNotContain(host.Calls, c => c.StartsWith("send:SYSTem:STORage:SD:GET \"LOG_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_BareNameAtTheTopAndInABucket_TheTopLevelFileWins()
    {
        // The bare name IS the top-level file's path, so it is sent as it is, with that file's size.
        var host = new FakeHost();
        host.EnqueueResponse(
            "DAQiFi/data.bin 0",
            "DAQiFi/P001/data.bin 4096",
            NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("data.bin", destination);

        Assert.Equal(0, result.SizeInBytes);
        Assert.Contains("send:SYSTem:STORage:SD:GET \"data.bin\"", host.Calls);
        Assert.DoesNotContain(host.Calls, c => c.Contains("P001/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_BareNameInTwoBuckets_IsRefusedBeforeAnythingIsSent()
    {
        var host = new FakeHost();
        host.EnqueueResponse(
            "DAQiFi/P001/rel21a.bin 6338",
            "DAQiFi/P002/REL21A.bin 12",
            NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();
        var callsBefore = host.Calls.Count;
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ops.DownloadSdCardFileAsync("rel21a.bin", destination));

        Assert.Equal("fileName", ex.ParamName);
        Assert.Contains("P001/rel21a.bin", ex.Message, StringComparison.Ordinal);
        Assert.Contains("P002/REL21A.bin", ex.Message, StringComparison.Ordinal);
        Assert.Equal(callsBefore, host.Calls.Count);
        Assert.Equal(0, host.RawCaptureCount);
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_NameWithAFolder_IsNotResolved()
    {
        // A path is the caller's choice: P002/only.bin is not listed, and it is not taken for
        // the listed P001/only.bin either, so it goes to the device as written.
        var host = new FakeHost();
        host.EnqueueResponse("DAQiFi/P001/only.bin 1", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(ReleasedPayload);
        using var destination = new MemoryStream();

        await ops.DownloadSdCardFileAsync("P002/only.bin", destination);

        Assert.Contains("send:SYSTem:STORage:SD:GET \"P002/only.bin\"", host.Calls);
        Assert.DoesNotContain(host.Calls, c => c.Contains("P001/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_NothingListed_SendsTheNameUnchanged()
    {
        var host = new FakeHost();
        var ops = new SdCardOperations(host);
        host.RawCaptureStreamFactory = () => ScriptedStream.Of(ReleasedPayload);
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync("only.bin", destination);

        Assert.Equal("only.bin", result.FileName);
        Assert.Contains("send:SYSTem:STORage:SD:GET \"only.bin\"", host.Calls);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_BareNameOnlyInABucket_DeletesItsPath()
    {
        var host = new FakeHost();
        host.EnqueueResponse(
            "DAQiFi/keep.bin 10",
            "DAQiFi/P001/only.bin 12",
            NoErrorTerminator);
        host.EnqueueResponse("DAQiFi/keep.bin 10", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        await ops.DeleteSdCardFileAsync("only.bin");

        Assert.Contains("send:SYSTem:STORage:SD:DELete \"P001/only.bin\"", host.Calls);
        Assert.DoesNotContain("send:SYSTem:STORage:SD:DELete \"only.bin\"", host.Calls);
        Assert.Equal("keep.bin", Assert.Single(ops.SdCardFiles).RelativePath);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_BareNameStillListedInItsBucket_IsReportedAsFailed()
    {
        // The relist is checked for the path that was deleted. Checked for the bare name it would
        // never find P001/only.bin, and a delete the device refused would pass as done.
        const string error = "**ERROR: -200,\"Execution error\"";
        var host = new FakeHost();
        host.EnqueueResponse("DAQiFi/P001/only.bin 12", NoErrorTerminator);
        host.EnqueueResponse(error, "DAQiFi/P001/only.bin 12", NoErrorTerminator);
        host.EnqueueResponse(error, "DAQiFi/P001/only.bin 12", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => ops.DeleteSdCardFileAsync("only.bin"));

        Assert.Equal(error, ex.LastScpiError);
        Assert.All(
            host.Calls.Where(c => c.StartsWith("send:SYSTem:STORage:SD:DELete", StringComparison.Ordinal)),
            c => Assert.Equal("send:SYSTem:STORage:SD:DELete \"P001/only.bin\"", c));
        Assert.Equal("P001/only.bin", Assert.Single(ops.SdCardFiles).RelativePath);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_BareNameAtTheTopAndInABucket_DeletesTheTopLevelFile()
    {
        var host = new FakeHost();
        host.EnqueueResponse(
            "DAQiFi/only.bin 5",
            "DAQiFi/P001/only.bin 12",
            NoErrorTerminator);
        host.EnqueueResponse("DAQiFi/P001/only.bin 12", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        await ops.DeleteSdCardFileAsync("only.bin");

        Assert.Contains("send:SYSTem:STORage:SD:DELete \"only.bin\"", host.Calls);
        Assert.DoesNotContain(host.Calls, c => c.Contains("DELete \"P001/", StringComparison.Ordinal));
        Assert.Equal("P001/only.bin", Assert.Single(ops.SdCardFiles).RelativePath);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_BareNameInTwoBuckets_IsRefusedBeforeAnythingIsSent()
    {
        var host = new FakeHost();
        host.EnqueueResponse(
            "DAQiFi/P001/dup.bin 12",
            "DAQiFi/P002/dup.bin 13",
            NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();
        var callsBefore = host.Calls.Count;

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ops.DeleteSdCardFileAsync("dup.bin"));

        Assert.Contains("P001/dup.bin", ex.Message, StringComparison.Ordinal);
        Assert.Contains("P002/dup.bin", ex.Message, StringComparison.Ordinal);
        Assert.Equal(callsBefore, host.Calls.Count);
        Assert.Equal(2, ops.SdCardFiles.Count);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_BareNameInTwoBucketsWithAnUnfinishedFormat_SendsNothing()
    {
        // Codex review on #1206: the refusal came after the unfinished-format check, which had
        // already sent FORmat?, SD:ENAble 0 and LAN:ENAbled 1 for a delete that never happened.
        using var cts = new CancellationTokenSource();
        var host = FormatHost();
        host.EnqueueResponse(
            "DAQiFi/P001/dup.bin 12",
            "DAQiFi/P002/dup.bin 13",
            NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        // A format the caller stopped waiting for: the card stays claimed until a later SD
        // operation sees it over.
        host.TimeProvider = new FakeTimeProvider();
        host.EnqueueResponse("1,0");
        host.AfterExchangeSetup = _ => cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ops.FormatSdCardAsync(cts.Token).WaitAsync(ParkedTestBudget));
        host.AfterExchangeSetup = null;
        host.TimeProvider = new SkippingTimeProvider();
        host.EnqueueResponse("2,100");
        var before = host.Calls.Count;

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ops.DeleteSdCardFileAsync("dup.bin"));

        Assert.Contains("P001/dup.bin", ex.Message, StringComparison.Ordinal);
        Assert.Contains("P002/dup.bin", ex.Message, StringComparison.Ordinal);
        Assert.Empty(host.Calls.Skip(before));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_AfterAReconnect_DoesNotUseTheOldConnectionsListing()
    {
        // Codex review on #1206: the board up now may not be the one that was listed, so a bare
        // name goes out as the caller gave it until this connection has been listed.
        var host = new FakeHost();
        host.EnqueueResponse("DAQiFi/P001/only.bin 12", NoErrorTerminator);
        host.EnqueueResponse("DAQiFi/P001/only.bin 12", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();
        ops.OnConnectionEnded();

        await ops.DeleteSdCardFileAsync("only.bin");

        Assert.Contains("send:SYSTem:STORage:SD:DELete \"only.bin\"", host.Calls);
        Assert.DoesNotContain(host.Calls, c => c.Contains("DELete \"P001/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_AfterAReconnect_SendsTheNameUnchangedWithNoListedSize()
    {
        // The old connection's listing gives neither the path nor the size: P001's 0 bytes would
        // have let an empty reply pass as the file.
        var host = new FakeHost();
        host.EnqueueResponse("DAQiFi/P001/only.bin 0", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();
        ops.OnConnectionEnded();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(EofMarker, EofMarker);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => ops.DownloadSdCardFileAsync("only.bin", destination));

        Assert.Null(ex.ListedSizeInBytes);
        Assert.Contains("send:SYSTem:STORage:SD:GET \"only.bin\"", host.Calls);
        Assert.DoesNotContain(host.Calls, c => c.Contains("GET \"P001/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_AListingThatEndedAfterAReconnect_IsNotUsed()
    {
        // A listing whose connection ended while it was out is the old board's card. It is not
        // cached, so it cannot resolve a name on the connection that replaced it.
        var host = new FakeHost();
        host.EnqueueResponse("DAQiFi/P001/only.bin 1", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        host.AfterExchangeSetup = _ => ops.OnConnectionEnded();
        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => ops.GetSdCardFilesAsync());
        host.AfterExchangeSetup = null;

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(ReleasedPayload);
        using var destination = new MemoryStream();

        await ops.DownloadSdCardFileAsync("only.bin", destination);

        Assert.Contains("send:SYSTem:STORage:SD:GET \"only.bin\"", host.Calls);
        Assert.DoesNotContain(host.Calls, c => c.Contains("GET \"P001/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ListedAgainAfterAReconnect_ResolvesAgainstTheNewListing()
    {
        var host = new FakeHost();
        host.EnqueueResponse("DAQiFi/P001/only.bin 1", NoErrorTerminator);
        host.EnqueueResponse("DAQiFi/P002/only.bin 1", NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();
        ops.OnConnectionEnded();
        await ops.GetSdCardFilesAsync();

        host.RawCaptureStreamFactory = () => ScriptedStream.Of(ReleasedPayload);
        using var destination = new MemoryStream();

        await ops.DownloadSdCardFileAsync("only.bin", destination);

        Assert.Contains("send:SYSTem:STORage:SD:GET \"P002/only.bin\"", host.Calls);
        Assert.DoesNotContain(host.Calls, c => c.Contains("GET \"P001/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_NothingListed_SendsTheNameUnchanged()
    {
        var host = new FakeHost();
        host.EnqueueResponse("DAQiFi/P001/only.bin 12", NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.DeleteSdCardFileAsync("only.bin");

        Assert.Contains("send:SYSTem:STORage:SD:DELete \"only.bin\"", host.Calls);
        Assert.DoesNotContain(host.Calls, c => c.Contains("DELete \"P001/", StringComparison.Ordinal));
    }
}
