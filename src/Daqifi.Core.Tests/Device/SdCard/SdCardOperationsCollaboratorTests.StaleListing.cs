using Daqifi.Core.Device.SdCard;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

public partial class SdCardOperationsCollaboratorTests
{
    [Theory]
    [InlineData(null, "run.bin", "run.bin")] // never listed: the control
    [InlineData("run.bin", "run.bin", "run.bin")]
    // The firmware takes a name with its log directory, as the listing prints it.
    [InlineData("run.bin", "DAQiFi/run.bin", "run.bin")]
    [InlineData("RUN.BIN", "DAQiFi/run.bin", "RUN.BIN")]
    [InlineData("P001/run-1.bin", "DAQiFi/run.bin", "P001/run-1.bin")]
    // It names the parts of ".csv" with no stem.
    [InlineData("-1.csv", ".csv", "-1.csv")]
    [InlineData("P001/-1.csv", ".csv", "P001/-1.csv")]
    // Before 3.10.0 there are no manifests, so this is a log like any other.
    [InlineData("run.mfst", "run.mfst", "run.mfst")]
    public async Task DownloadSdCardFileAsync_FileRecordedAgainShorterSinceTheListing_ReturnsTheWholeFile(
        string? listed, string started, string downloaded)
    {
        // Firmware 3.9.1 and older truncates an existing file when a log starts with its name.
        var payload = Enumerable.Repeat((byte)'x', 1000).ToArray();
        var host = new FakeHost
        {
            SdCardTransferIdleTimeout = TimeSpan.FromMilliseconds(200),
            RawCaptureStreamFactory = () => ScriptedStream.Of(Concat(payload, EofMarker)),
        };
        var ops = new SdCardOperations(host);
        if (listed != null)
        {
            host.EnqueueResponse($"DAQiFi/{listed} 5000", NoErrorTerminator);
            Assert.Equal(5000, Assert.Single(await ops.GetSdCardFilesAsync()).SizeInBytes);
        }

        await ops.StartSdCardLoggingAsync(started);
        await ops.StopSdCardLoggingAsync();
        using var destination = new MemoryStream();

        var result = await ops.DownloadSdCardFileAsync(downloaded, destination);

        Assert.Equal(1000, result.SizeInBytes);
        Assert.Equal(payload, destination.ToArray());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartSdCardLoggingAsync_MakesTheListedSizesOfThatRecordingUnknown(bool refused)
    {
        // A start that fails may have emptied the file too.
        var host = refused
            ? HostThatRefusesTheStart()
            : new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        host.EnqueueResponse(
            "DAQiFi/Run.bin 1",
            "DAQiFi/run-1.bin 2",
            "DAQiFi/P001/run-2.bin 3",
            "DAQiFi/run2.bin 4",
            "DAQiFi/run.csv 5",
            NoErrorTerminator);
        var ops = new SdCardOperations(host);
        await ops.GetSdCardFilesAsync();

        var started = await Xunit.Record.ExceptionAsync(() => ops.StartSdCardLoggingAsync("run.bin"));

        Assert.Equal(refused, started is SdCardLogStartRefusedException);
        Assert.Equal(
            new (string, long?)[]
            {
                ("Run.bin", null), ("run-1.bin", null), ("P001/run-2.bin", null), ("run2.bin", 4), ("run.csv", 5),
            },
            ops.SdCardFiles.Select(f => (f.RelativePath, f.SizeInBytes)));
    }
}
