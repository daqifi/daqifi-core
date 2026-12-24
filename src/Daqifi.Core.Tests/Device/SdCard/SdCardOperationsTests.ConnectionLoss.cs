using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Microsoft.Extensions.Time.Testing;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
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
    /// margin is for a contended CI runner, and is still a quarter of the budget above.
    /// </summary>
    private static readonly TimeSpan ConnectionLossBound = TimeSpan.FromSeconds(15);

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
            Assert.True(sw.Elapsed < UnderTheTeardownWait,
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
    public async Task DownloadSdCardFileAsync_WhenTheConnectionClosesRightAfterTheEndOfFileMarker_KeepsTheFile()
    {
        // The whole file and its marker arrived; the link then dropped while the receiver was
        // confirming that nothing follows the marker, and the read failed. A closing link answers
        // that question, so the file is complete: the drop must not throw it away.
        var transport = new DiscardingTransport();
        var device = new DropAfterFirstReadDevice(transport, "ABCD__END_OF_FILE__");
        // This clock never moves, so a slow machine cannot use up the grace before the read fails.
        device.SetTimeProviderForTesting(new FakeTimeProvider());
        device.Connect();
        using var destination = new MemoryStream();

        var result = await device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(device.Dropped, "the transport never reported the drop, so the test proves nothing.");
        Assert.Equal(DeviceState.Lost, device.State);
        Assert.Equal(4, result.SizeInBytes);
        Assert.Equal("ABCD"u8.ToArray(), destination.ToArray());
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheConnectionIsLostAndTheReadFailsBeforeTheEndOfFileMarker_FailsAsTransportClosed()
    {
        // Part of a file arrived, the transport reported the drop, and the pending read failed
        // 75 ms later, inside the grace the download gives its worker. The read's failure is the
        // link's loss: the caller gets the typed error, with what arrived, not a bare IOException.
        var transport = new DiscardingTransport();
        var device = new DropAfterFirstReadDevice(transport, "ABCDEFGH", failDelay: TimeSpan.FromMilliseconds(75));
        // This clock never moves, so a slow machine cannot use up the grace before the read fails.
        device.SetTimeProviderForTesting(new FakeTimeProvider());
        device.Connect();
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(device.Dropped, "the transport never reported the drop, so the test proves nothing.");
        Assert.Equal(DeviceState.Lost, device.State);
        Assert.Equal(SdCardTransferStallReason.TransportClosed, ex.Reason);
        Assert.Equal("data.bin", ex.FileName);
        Assert.Null(ex.Timeout);
        Assert.Same(device.ReadFailure, ex.InnerException);
        Assert.Equal(destination.Length, ex.BytesReceived);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenAReadFailsBeforeTheEndOfFileMarkerAndNoDropIsReported_FailsAsTransportClosed()
    {
        // The same failed read without the transport's report, as when the port fails before the
        // drop is noticed: the answer does not depend on which of the two came first.
        var transport = new DiscardingTransport();
        var device = new DropAfterFirstReadDevice(transport, "ABCDEFGH", reportDrop: false);
        device.Connect();
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.False(device.Dropped);
        Assert.Equal(SdCardTransferStallReason.TransportClosed, ex.Reason);
        Assert.Equal("data.bin", ex.FileName);
        Assert.Same(device.ReadFailure, ex.InnerException);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheDestinationWriteFailsAsTheConnectionIsLost_PropagatesTheWriteFailure()
    {
        // The connection dropped, but what ended the transfer is the caller's own destination
        // failing. That failure is theirs to see unchanged, not relabelled a lost connection.
        var transport = new DiscardingTransport();
        var device = new DropAfterFirstReadDevice(transport, new string('A', 256), failDelay: TimeSpan.FromSeconds(30));
        device.Connect();
        var writeFailure = new IOException("The disk is full.");
        using var destination = new FailingWriteStream(() =>
        {
            transport.SimulateDrop();
            return writeFailure;
        });

        var ex = await Assert.ThrowsAsync<IOException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Same(writeFailure, ex);
        Assert.Equal(DeviceState.Lost, device.State);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheBoardReconnectsAfterTheDefensiveStop_SendsNothingToTheReplacement()
    {
        // Owner review on #1135: the connection ends and a board comes back right after the
        // download's defensive stream stop, before the download watches for a drop. The
        // replacement has a file of the same name with other contents. The download used to send
        // its GET there and hand the caller the other board's file as a success.
        var transport = new DiscardingTransport();
        var device = new ReconnectingDownloadDevice(transport, "OTHER BOARD__END_OF_FILE__");
        device.Connect();
        device.OnNextSend = device.Reconnect;
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(device.WasReplaced, "the board never reconnected, so the test proves nothing.");
        Assert.Equal(DeviceState.Connected, device.State);
        Assert.Contains(device.SentBeforeReconnect, command => command.Contains("StopStreamData", StringComparison.Ordinal));
        Assert.Equal(SdCardTransferStallReason.TransportClosed, ex.Reason);
        Assert.Equal("data.bin", ex.FileName);
        Assert.Equal(0, ex.BytesReceived);
        Assert.Equal(0, destination.Length);
        Assert.Equal(0, device.CapturesOnReplacement);
        Assert.Empty(device.SentToReplacementSnapshot());
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheBoardReconnectsAfterTheDefensiveStop_DoesNotResumeTheStreamOnTheReplacement()
    {
        // The stream the download paused belonged to the board that went away. The board that
        // replaced it was never asked to stream, so the download's restore must not start it.
        var transport = new DiscardingTransport();
        var device = new ReconnectingDownloadDevice(transport, "OTHER BOARD__END_OF_FILE__");
        device.Connect();
        device.StartStreaming();
        Assert.True(device.IsStreaming);
        device.OnNextSend = device.Reconnect;
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(device.WasReplaced, "the board never reconnected, so the test proves nothing.");
        Assert.False(device.IsStreaming);
        Assert.Empty(device.SentToReplacementSnapshot());
    }

    [Theory]
    [InlineData(1)] // after StopStreamData
    [InlineData(2)] // after LAN:ENAbled 0, inside the bus switch
    [InlineData(3)] // after SD:ENAble 1
    [InlineData(4)] // after the GET
    [InlineData(5)] // after SD:ENAble 0, inside the restore
    [InlineData(6)] // after LAN:ENAbled 1, before the stream restart
    [InlineData(7)] // after StartStreamData
    public async Task DownloadSdCardFileAsync_WhenTheBoardReconnectsAfterAnyOfItsCommands_SendsNothingMoreToTheReplacement(int reconnectAfterSend)
    {
        // Owner review on #1135, second round: a reconnect one command later than the defensive
        // stop still reached the replacement. After LAN disable it got SD:ENAble 1, and after SD
        // disable it got LAN:ENAbled 1 and StartStreamData. So the reconnect is swept across
        // every command a streaming USB download sends.
        var transport = new DiscardingTransport();
        var device = new ReconnectingDownloadDevice(transport, "OTHER BOARD__END_OF_FILE__");
        device.Connect();
        device.StartStreaming();
        Assert.True(device.IsStreaming);
        device.ReconnectAfterSends = reconnectAfterSend;
        using var destination = new MemoryStream();

        Exception? failure = null;
        try
        {
            await device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        Assert.True(device.WasReplaced, $"the download sent fewer than {reconnectAfterSend} commands, so the test proves nothing.");
        Assert.Empty(device.SentToReplacementSnapshot());
        Assert.Equal(0, device.CapturesOnReplacement);
        Assert.False(device.IsStreaming);

        var written = Encoding.ASCII.GetString(destination.ToArray());
        if (reconnectAfterSend < 4)
        {
            // Lost before the GET: nothing of the file, and the lost-connection error.
            var lost = Assert.IsType<SdCardTransferStalledException>(failure);
            Assert.Equal(SdCardTransferStallReason.TransportClosed, lost.Reason);
            Assert.Equal(0, lost.BytesReceived);
            Assert.Equal(string.Empty, written);
        }
        else if (reconnectAfterSend > 4)
        {
            // Lost after the whole file arrived: the caller keeps it.
            Assert.Null(failure);
            Assert.Equal("ORIGINAL", written);
        }
        else
        {
            // Lost right after the GET: the original board's file or the lost-connection error,
            // never the other board's file.
            if (failure != null)
            {
                var lost = Assert.IsType<SdCardTransferStalledException>(failure);
                Assert.Equal(SdCardTransferStallReason.TransportClosed, lost.Reason);
            }

            Assert.DoesNotContain("OTHER", written, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheBoardReconnectsBetweenTheTwoEchoCommands_SendsTheReplacementNoQuery()
    {
        // Owner review on #1135, third round: the device's own echo exchange sends echo-off and
        // then the echo query. A reconnect after the first used to send the query to the
        // replacement. Runs the production exchange, not a canned answer.
        var transport = new DiscardingTransport();
        var device = new ReconnectingDownloadDevice(transport, "OTHER BOARD__END_OF_FILE__")
        {
            UseProductionEchoExchange = true,
        };
        device.Connect();
        device.ReconnectAfterSends = 2; // StopStreamData, then SYSTem:ECHO -1
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(device.WasReplaced, "the board never reconnected, so the test proves nothing.");
        Assert.Contains(device.SentBeforeReconnect, command => command.StartsWith("SYSTem:ECHO -1", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(SdCardTransferStallReason.TransportClosed, ex.Reason);
        Assert.Equal(0, ex.BytesReceived);
        Assert.Equal(0, destination.Length);
        Assert.Empty(device.SentToReplacementSnapshot());
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheBoardReconnectsBetweenTwoErrorQueueQueries_SendsTheReplacementNoQuery()
    {
        // Owner review on #1135: on firmware v3.9.0+ the download reads the error queue to empty
        // ahead of the GET, one SYSTem:ERRor? at a time, inside the device's own drain loop. A
        // stale entry makes it ask twice. A reconnect after the first query must stop the drain
        // before the second one reaches the replacement board, through the real drain loop.
        var device = new ReconnectingErrorQueueDevice();
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            FirmwareVersion = "3.9.0",
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.QueuedErrors.Enqueue("-200,\"Execution error\"");
        device.Connect();
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(device.WasReplaced, "the drain never queried the error queue, so the test proves nothing.");
        Assert.Equal(DeviceState.Connected, device.State);
        Assert.Equal(SdCardTransferStallReason.TransportClosed, ex.Reason);
        Assert.Equal("data.bin", ex.FileName);
        Assert.Equal(0, ex.BytesReceived);
        Assert.Equal(0, destination.Length);
        Assert.Empty(device.SentToReplacement);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTheLinkDropsAsTheCaptureStarts_FailsAsTransportClosedWithTheFileName()
    {
        // Owner review on #1135: a link that dropped after the capture began and before the bus
        // switch's first write surfaced as a bare DeviceNotConnectedException, losing the file
        // name and byte count a caller handling TransportClosed relies on.
        var transport = new DiscardingTransport();
        var device = new ReconnectingDownloadDevice(transport, "OTHER BOARD__END_OF_FILE__");
        device.Connect();
        device.DropAtCaptureEntry = true;
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.False(device.IsConnected);
        Assert.Equal(SdCardTransferStallReason.TransportClosed, ex.Reason);
        Assert.Equal("data.bin", ex.FileName);
        Assert.Equal(0, ex.BytesReceived);
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WithAnIdleTimeoutOption_FailsAfterThatWindow()
    {
        // #1102: the idle timeout is the caller's to set. The device's own window is far longer
        // than the bound, so only the option can end the transfer in time.
        var device = new SilentWifiDownloadDevice("TestDevice") { IdleTimeoutOverride = TimeSpan.FromSeconds(60) };
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.1" });
        device.Connect();
        using var destination = new MemoryStream();
        var window = TimeSpan.FromMilliseconds(300);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => WithoutTheFailureGraceAsync(device, () => device.DownloadSdCardFileAsync(
                "data.bin", destination, null, new SdCardDownloadOptions { IdleTimeout = window }, CancellationToken.None)));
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
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.1" });
        device.Connect();
        var window = TimeSpan.FromMilliseconds(300);

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => WithoutTheFailureGraceAsync(device, () => device.DownloadSdCardFileAsync(
                "data.bin", null, new SdCardDownloadOptions { IdleTimeout = window }, CancellationToken.None)));

        Assert.Equal(SdCardTransferStallReason.NoDataReceived, ex.Reason);
        Assert.Equal(window, ex.Timeout);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WithOptionsThatLeaveTheIdleTimeoutUnset_UsesTheDevicesWindow()
    {
        var device = new SilentWifiDownloadDevice("TestDevice") { IdleTimeoutOverride = TimeSpan.FromMilliseconds(200) };
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.1" });
        device.Connect();
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => WithoutTheFailureGraceAsync(device, () => device.DownloadSdCardFileAsync(
                "data.bin", destination, null, new SdCardDownloadOptions(), CancellationToken.None)));

        Assert.Equal(TimeSpan.FromMilliseconds(200), ex.Timeout);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WithNullOptions_Throws()
    {
        var device = new SilentWifiDownloadDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.1" });
        device.Connect();
        using var destination = new MemoryStream();

        var stream = await Assert.ThrowsAsync<ArgumentNullException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination, null, null!, CancellationToken.None));
        Assert.Equal("options", stream.ParamName);

        var tempFile = await Assert.ThrowsAsync<ArgumentNullException>(
            () => device.DownloadSdCardFileAsync("data.bin", (IProgress<SdCardTransferProgress>?)null, null!, CancellationToken.None));
        Assert.Equal("options", tempFile.ParamName);
    }

    /// <summary>
    /// A USB device on a real transport that sends a four-byte file and its end-of-file marker,
    /// then, on the read that confirms nothing follows the marker, reports the link dropped and
    /// fails the read a moment later, as a port that goes away does.
    /// </summary>
    /// <summary>
    /// A device whose download reads <c>firstRead</c> and then fails its next read with
    /// <see cref="ReadFailure"/>, after reporting the drop to its transport (unless
    /// <c>reportDrop</c> is off) and waiting <c>failDelay</c> (100 ms by default).
    /// </summary>
    private sealed class DropAfterFirstReadDevice(
        DiscardingTransport transport,
        string firstRead,
        bool reportDrop = true,
        TimeSpan? failDelay = null) : DaqifiStreamingDevice("TestDevice", transport)
    {
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;

        public override bool IsUsbConnection => true;

        /// <summary>Whether the second read got as far as reporting the drop.</summary>
        public bool Dropped { get; private set; }

        /// <summary>The exception the second read fails with.</summary>
        public IOException ReadFailure { get; } = new("The port was closed.");

        public override void Send<T>(IOutboundMessage<T> message)
        {
        }

        protected override async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            using var stream = new DropAfterFirstReadStream(
                Encoding.ASCII.GetBytes(firstRead),
                () =>
                {
                    if (reportDrop)
                    {
                        Dropped = true;
                        transport.SimulateDrop();
                    }
                },
                failDelay ?? TimeSpan.FromMilliseconds(100),
                ReadFailure);
            await rawAction(stream, cancellationToken);
        }

        private sealed class DropAfterFirstReadStream(byte[] firstRead, Action drop, TimeSpan failDelay, IOException failure) : Stream
        {
            private int _reads;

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
                if (_reads++ == 0)
                {
                    firstRead.CopyTo(buffer, offset);
                    return firstRead.Length;
                }

                // The drop is reported first and the read fails after it, so the download sees
                // the loss while the read is still pending.
                drop();
                await Task.Delay(failDelay, CancellationToken.None);
                throw failure;
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    /// <summary>
    /// A USB device on a real transport that can disconnect and reconnect from inside a send, as a
    /// board replaced mid-call does. It records what was sent to each connection, and a capture on
    /// the replacement returns <c>replacementReply</c>, the other board's file.
    /// </summary>
    private sealed class ReconnectingDownloadDevice(DiscardingTransport transport, string replacementReply)
        : DaqifiStreamingDevice("TestDevice", transport)
    {
        private readonly List<string> _sentToReplacement = new();
        private int _capturesOnReplacement;

        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => UseProductionEchoExchange
                ? base.TurnDeviceEchoOffAsync(cancellationToken, beforeEachSend)
                : Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;

        public override bool IsUsbConnection => true;

        /// <summary>Runs the device's own echo-off exchange, both sends, instead of a canned answer.</summary>
        public bool UseProductionEchoExchange { get; set; }

        /// <summary>Drops the link (no reconnect) as the next raw capture starts, before its first write.</summary>
        public bool DropAtCaptureEntry { get; set; }

        /// <summary>Run inside the next send, after it is recorded.</summary>
        public Action? OnNextSend { get; set; }

        /// <summary>Whether <see cref="Reconnect"/> ran.</summary>
        public bool WasReplaced { get; private set; }

        /// <summary>Commands sent on the original connection.</summary>
        public List<string> SentBeforeReconnect { get; } = new();

        /// <summary>Raw captures (file transfers) started on the replacement.</summary>
        public int CapturesOnReplacement => Volatile.Read(ref _capturesOnReplacement);

        /// <summary>Ends the connection and opens a new one, as a board unplugged and replaced does.</summary>
        public void Reconnect()
        {
            Disconnect();
            Connect();
            WasReplaced = true;
        }

        /// <summary>Commands sent on the replacement connection.</summary>
        public IReadOnlyList<string> SentToReplacementSnapshot()
        {
            lock (_sentToReplacement)
            {
                return _sentToReplacement.ToList();
            }
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                if (WasReplaced)
                {
                    lock (_sentToReplacement)
                    {
                        _sentToReplacement.Add(stringMessage.Data);
                    }
                }
                else
                {
                    SentBeforeReconnect.Add(stringMessage.Data);
                }
            }

            var onSend = OnNextSend;
            OnNextSend = null;
            onSend?.Invoke();

            if (!WasReplaced && ReconnectAfterSends > 0 && ++_sendsSinceArmed == ReconnectAfterSends)
            {
                Reconnect();
            }
        }

        private int _sendsSinceArmed;

        /// <summary>When positive, reconnects inside the send that is this many after it was set.</summary>
        public int ReconnectAfterSends { get; set; }

        protected override async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            if (WasReplaced)
            {
                Interlocked.Increment(ref _capturesOnReplacement);
            }

            if (DropAtCaptureEntry)
            {
                DropAtCaptureEntry = false;
                Disconnect();
            }

            using var stream = new MemoryStream(Encoding.ASCII.GetBytes(WasReplaced ? replacementReply : "ORIGINAL__END_OF_FILE__"));
            await rawAction(stream, cancellationToken);
        }
    }

    /// <summary>
    /// A download device with the real error-queue drain whose board is replaced inside the first
    /// <c>SYSTem:ERRor?</c> it is sent. It records every command sent to the replacement.
    /// </summary>
    private sealed class ReconnectingErrorQueueDevice : TestableRetryDownloadDevice
    {
        /// <summary>Whether the board was replaced.</summary>
        public bool WasReplaced { get; private set; }

        /// <summary>Commands sent on the replacement connection.</summary>
        public List<string> SentToReplacement { get; } = new();

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (WasReplaced && message is IOutboundMessage<string> replacementMessage)
            {
                SentToReplacement.Add(replacementMessage.Data);
            }

            base.Send(message);

            if (!WasReplaced
                && message is IOutboundMessage<string> stringMessage
                && stringMessage.Data == ScpiMessageProducer.GetSystemError.Data)
            {
                Disconnect();
                Connect();
                WasReplaced = true;
            }
        }
    }

    /// <summary>A destination whose every write fails with the exception <c>onWrite</c> returns.</summary>
    private sealed class FailingWriteStream(Func<Exception> onWrite) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw onWrite();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromException(onWrite());

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(onWrite());
    }
}
