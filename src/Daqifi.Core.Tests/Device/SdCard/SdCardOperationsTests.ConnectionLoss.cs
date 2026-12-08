using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// An SD download whose connection ends fails at once, and its idle timeout is the caller's to
/// set (#1102).
/// </summary>
public partial class SdCardOperationsTests
{
    /// <summary>
    /// Far longer than any bound below, so a download that waits for its budget instead of
    /// noticing the drop fails the elapsed-time assertion rather than passing by luck.
    /// </summary>
    private static readonly TimeSpan ConnectionLossTestBudget = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How soon a download must fail once its connection is gone. The signal is immediate; the
    /// margin is for a contended CI runner, and is still a twelfth of the budget above.
    /// </summary>
    private static readonly TimeSpan ConnectionLossBound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheConnectionIsLostMidTransfer_FailsAtOnceAsTransportClosed()
    {
        // #1102: the transfer is parked in a read, the transport reports the drop, and the device
        // goes Lost. The download used to notice only when a read returned empty or a timeout
        // expired; here neither ever happens, so before the fix this waited out the whole budget.
        var transport = new DiscardingTransport();
        var device = new ParkedDownloadDevice(ParkMode.Asynchronous, ConnectionLossTestBudget, transport);
        device.Connect();
        using var destination = new MemoryStream();

        try
        {
            var download = device.DownloadSdCardFileAsync("data.bin", destination);
            Assert.True(device.Parked.Wait(TimeSpan.FromSeconds(30)), "the transfer never reached the park.");

            var sw = Stopwatch.StartNew();
            transport.SimulateDrop();
            var winner = await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(30)));
            sw.Stop();

            Assert.Same(download, winner);
            var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(() => download);
            Assert.Equal(SdCardTransferStallReason.TransportClosed, ex.Reason);
            Assert.Equal("data.bin", ex.FileName);
            Assert.Null(ex.Timeout);
            Assert.Contains("connection", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(sw.Elapsed < ConnectionLossBound,
                $"the download took {sw.ElapsedMilliseconds} ms to fail after the connection was lost.");
            Assert.Equal(DeviceState.Lost, device.State);
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheConnectionIsLostMidTransfer_AbandonsTheWorkerSoADisconnectDoesNotWaitForIt()
    {
        // The worker is abandoned as on a timeout, so the #1097 teardown does not sit out its
        // courtesy wait behind a read on a connection that is already gone. The transport close
        // is what frees the read, as a closed port does.
        ParkedDownloadDevice? device = null;
        var transport = new DiscardingTransport(onDisconnect: () => device?.Release());
        device = new ParkedDownloadDevice(ParkMode.Asynchronous, ConnectionLossTestBudget, transport);
        device.Connect();
        using var destination = new MemoryStream();
        var parkedDevice = device;

        try
        {
            var download = parkedDevice.DownloadSdCardFileAsync("data.bin", destination);
            Assert.True(parkedDevice.Parked.Wait(TimeSpan.FromSeconds(30)), "the transfer never reached the park.");
            transport.SimulateDrop();

            var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
                () => download.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(SdCardTransferStallReason.TransportClosed, ex.Reason);

            var sw = Stopwatch.StartNew();
            var disconnect = Task.Factory.StartNew(
                parkedDevice.Disconnect, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var winner = await Task.WhenAny(disconnect, Task.Delay(TimeSpan.FromSeconds(30)));
            sw.Stop();

            Assert.Same(disconnect, winner);
            await disconnect;
            Assert.True(sw.Elapsed < ConnectionLossBound,
                $"Disconnect took {sw.ElapsedMilliseconds} ms behind a download whose connection was lost.");
            Assert.Equal(DeviceState.Disconnected, parkedDevice.State);
        }
        finally
        {
            parkedDevice.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheConnectionIsLostBeforeTheTransferStarts_FailsAtOnceAsTransportClosed()
    {
        // The drop lands after the entry check and before the download watches for one: inside
        // its pre-flight stream stop. Nothing raises it again later, so the download has to look
        // at the connection itself once it starts watching.
        var transport = new DiscardingTransport();
        var device = new ParkedDownloadDevice(ParkMode.Asynchronous, ConnectionLossTestBudget, transport);
        device.Connect();
        device.OnNextSend = transport.SimulateDrop;
        using var destination = new MemoryStream();

        try
        {
            var sw = Stopwatch.StartNew();
            var download = device.DownloadSdCardFileAsync("data.bin", destination);
            var winner = await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(30)));
            sw.Stop();

            Assert.Same(download, winner);
            Assert.Equal(DeviceState.Lost, device.State);
            var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(() => download);
            Assert.Equal(SdCardTransferStallReason.TransportClosed, ex.Reason);
            Assert.True(sw.Elapsed < ConnectionLossBound,
                $"the download took {sw.ElapsedMilliseconds} ms to fail on a connection lost before it started.");
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheConnectionIsLostAndTheCallerCancelled_ReportsCancellation()
    {
        // The same precedence as a timeout: a caller who asked to stop gets their own answer.
        var transport = new DiscardingTransport();
        var device = new ParkedDownloadDevice(ParkMode.Asynchronous, ConnectionLossTestBudget, transport);
        device.Connect();
        using var destination = new MemoryStream();
        using var cts = new CancellationTokenSource();

        try
        {
            var download = device.DownloadSdCardFileAsync("data.bin", destination, null, cts.Token);
            Assert.True(device.Parked.Wait(TimeSpan.FromSeconds(30)), "the transfer never reached the park.");
            cts.Cancel();
            transport.SimulateDrop();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WithAnIdleTimeoutOption_FailsAfterThatWindow()
    {
        // #1102: the idle timeout is the caller's to set. The device's own window is far longer
        // than the bound, so only the option can end the transfer in time.
        var device = new SilentWifiDownloadDevice("TestDevice") { IdleTimeoutOverride = TimeSpan.FromSeconds(60) };
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.7.2" });
        device.Connect();
        using var destination = new MemoryStream();
        var window = TimeSpan.FromMilliseconds(300);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync(
                "data.bin", destination, null, new SdCardDownloadOptions { IdleTimeout = window }, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30)));
        sw.Stop();

        Assert.Equal(SdCardTransferStallReason.NoDataReceived, ex.Reason);
        Assert.Equal(window, ex.Timeout);
        Assert.True(sw.Elapsed >= window - TimeSpan.FromMilliseconds(50),
            $"the download failed after {sw.ElapsedMilliseconds} ms, before its {window.TotalMilliseconds} ms window.");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10),
            $"the download took {sw.ElapsedMilliseconds} ms to fail with a {window.TotalMilliseconds} ms window.");
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ToATemporaryFile_WithAnIdleTimeoutOption_FailsAfterThatWindow()
    {
        var device = new SilentWifiDownloadDevice("TestDevice") { IdleTimeoutOverride = TimeSpan.FromSeconds(60) };
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.7.2" });
        device.Connect();
        var window = TimeSpan.FromMilliseconds(300);

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync(
                "data.bin", null, new SdCardDownloadOptions { IdleTimeout = window }, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(SdCardTransferStallReason.NoDataReceived, ex.Reason);
        Assert.Equal(window, ex.Timeout);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WithOptionsThatLeaveTheIdleTimeoutUnset_UsesTheDevicesWindow()
    {
        var device = new SilentWifiDownloadDevice("TestDevice") { IdleTimeoutOverride = TimeSpan.FromMilliseconds(200) };
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.7.2" });
        device.Connect();
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination, null, new SdCardDownloadOptions(), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(TimeSpan.FromMilliseconds(200), ex.Timeout);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WithNullOptions_Throws()
    {
        var device = new SilentWifiDownloadDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.7.2" });
        device.Connect();
        using var destination = new MemoryStream();

        var stream = await Assert.ThrowsAsync<ArgumentNullException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination, null, null!, CancellationToken.None));
        Assert.Equal("options", stream.ParamName);

        var tempFile = await Assert.ThrowsAsync<ArgumentNullException>(
            () => device.DownloadSdCardFileAsync("data.bin", (IProgress<SdCardTransferProgress>?)null, null!, CancellationToken.None));
        Assert.Equal("options", tempFile.ParamName);
    }
}
