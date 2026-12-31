using System.Text;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// An SD download on a stream that behaves as a Windows serial port: a <c>ReadAsync</c> that has
/// started ignores its token and the read timeout, and ends only when the device sends a byte
/// (issue #1220).
/// </summary>
public partial class SdCardOperationsTests
{
    /// <summary>Far longer than a working download takes; the fault waited for ever.</summary>
    private static readonly TimeSpan WindowsSerialBound = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenAsyncReadsCannotBeCancelled_CompletesAndLeavesTheNextReplyWhole()
    {
        using var transport = new WindowsSerialTransport { FileReply = "FILE-CONTENT__END_OF_FILE__" };
        using var device = new WindowsSerialDevice(transport);
        device.Connect();

        // Twice, as the second download on a connection used to be refused as busy.
        for (var download = 0; download < 2; download++)
        {
            using var destination = new MemoryStream();
            await device.DownloadSdCardFileAsync("data.bin", destination).WaitAsync(WindowsSerialBound);
            Assert.Equal("FILE-CONTENT", Encoding.ASCII.GetString(destination.ToArray()));
        }

        Assert.Equal(["REPLY-ONE", "REPLY-TWO"], await device.QueryAsync());
        Assert.Equal(WindowsSerialTransport.OperationalReadTimeoutMs, transport.Stream.ReadTimeout);
    }

    [Theory]
    [InlineData("")]
    [InlineData("PART OF THE FILE AND NO MARKER")]
    public async Task DownloadSdCardFileAsync_WhenAsyncReadsCannotBeCancelled_AStallEndsByTheIdleTimeout(string reply)
    {
        using var transport = new WindowsSerialTransport { FileReply = reply };
        using var device = new WindowsSerialDevice(transport);
        device.Connect();
        using var destination = new MemoryStream();
        var window = TimeSpan.FromMilliseconds(300);

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync(
                "data.bin", destination, null, new SdCardDownloadOptions { IdleTimeout = window }, CancellationToken.None)
                .WaitAsync(WindowsSerialBound));

        Assert.Equal(SdCardTransferStallReason.NoDataReceived, ex.Reason);
        Assert.Equal(window, ex.Timeout);
        Assert.Equal(["REPLY-ONE", "REPLY-TWO"], await device.QueryAsync());
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenAsyncReadsCannotBeCancelled_ACancellationEndsTheTransfer()
    {
        using var transport = new WindowsSerialTransport { FileReply = "PART OF THE FILE AND NO MARKER" };
        using var device = new WindowsSerialDevice(transport);
        device.Connect();
        using var destination = new MemoryStream();
        using var cancellation = new CancellationTokenSource();

        var download = device.DownloadSdCardFileAsync("data.bin", destination, null, cancellation.Token);
        await transport.FileRequested.Task.WaitAsync(WindowsSerialBound);
        await transport.Quiet.WaitAsync(WindowsSerialBound);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(WindowsSerialBound));
        Assert.Equal(["REPLY-ONE", "REPLY-TWO"], await device.QueryAsync());
    }

    [Fact]
    public async Task ReceiveAsync_WhenThePortClosesDuringABlockingRead_FailsAsALostLinkAndNotAsACancellation()
    {
        using var stream = new WindowsSerialStream(_ => { }) { ClosesDuringAQuietRead = true };
        var receiver = new SdCardFileReceiver(
            stream, zeroLengthReadMeansClosed: false, asyncReadsIgnoreCancellation: true);
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<IOException>(
            () => receiver.ReceiveAsync(destination, "data.bin").WaitAsync(WindowsSerialBound));
        Assert.True(receiver.IsTransportReadFailure(ex));
    }

    [Fact]
    public async Task ReceiveAsync_WhenThePortClosesAfterTheEndMarker_KeepsTheFile()
    {
        using var stream = new WindowsSerialStream(_ => { }) { ClosesDuringAQuietRead = true };
        var receiver = new SdCardFileReceiver(
            stream, zeroLengthReadMeansClosed: false, asyncReadsIgnoreCancellation: true);
        using var destination = new MemoryStream();
        stream.Deliver("FILE-CONTENT__END_OF_FILE__"u8.ToArray());

        var received = await receiver.ReceiveAsync(destination, "data.bin").WaitAsync(WindowsSerialBound);

        Assert.Equal("FILE-CONTENT".Length, received);
    }

    /// <summary>A USB device whose transport and message reader are the real ones.</summary>
    private sealed class WindowsSerialDevice(WindowsSerialTransport transport)
        : DaqifiStreamingDevice("TestDevice", transport)
    {
        internal override bool AsyncReadsIgnoreCancellation => true;

        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <summary>Sends a query the board answers with two lines, and returns the lines.</summary>
        public Task<IReadOnlyList<string>> QueryAsync() => ExecuteTextCommandAsync(
            () => Send(ScpiMessageProducer.GetDeviceInfo),
            responseTimeout: TimeSpan.FromSeconds(5),
            completionTimeout: TimeSpan.FromMilliseconds(250)).WaitAsync(WindowsSerialBound);
    }

    /// <summary>
    /// A port to a board that answers an SD <c>GET</c> with <see cref="FileReply"/> and a device
    /// information query with two lines.
    /// </summary>
    private sealed class WindowsSerialTransport : IStreamTransport
    {
        public const int OperationalReadTimeoutMs = 50;

        private readonly WindowsSerialStream _stream;

        public WindowsSerialTransport() => _stream = new WindowsSerialStream(Answer);

        public string FileReply { get; init; } = "";

        public TaskCompletionSource FileRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when a read waits after everything sent so far has been read.</summary>
        public Task Quiet => _stream.Quiet.Task;

        public Stream Stream => _stream;
        public bool IsUsbConnection => true;
        public bool IsConnected { get; private set; }
        public string ConnectionInfo => "Windows serial double";
        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            _stream.Close();
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
            return Task.CompletedTask;
        }

        public void Dispose() => _stream.Close();

        private void Answer(string command)
        {
            if (command.Contains(ScpiMessageProducer.GetSdFile("data.bin").Data, StringComparison.Ordinal))
            {
                _stream.Deliver(Encoding.ASCII.GetBytes(FileReply));
                FileRequested.TrySetResult();
            }
            else if (command.Contains(ScpiMessageProducer.GetStorageSdEnabled.Data, StringComparison.Ordinal))
            {
                _stream.Deliver("0\r\n"u8.ToArray());
            }
            else if (command.Contains(ScpiMessageProducer.GetDeviceInfo.Data, StringComparison.Ordinal))
            {
                _stream.Deliver("REPLY-ONE\r\nREPLY-TWO\r\n"u8.ToArray());
            }
            else if (command.Contains(ScpiMessageProducer.GetDeviceIdentity.Data, StringComparison.Ordinal))
            {
                _stream.Deliver("DAQiFi,Nq1,000000000000004D,01-02\r\n"u8.ToArray());
            }
        }
    }

    /// <summary>
    /// Reads as .NET's <c>SerialStream</c> does on Windows. <c>Read</c> obeys <c>ReadTimeout</c>.
    /// <c>ReadAsync</c> looks at its token only before it starts, then waits for a byte however
    /// long that takes, and a read that nobody awaits any more still takes the bytes that come.
    /// Closing the port aborts the read in progress with a cancellation.
    /// </summary>
    private sealed class WindowsSerialStream(Action<string> onWrite) : Stream
    {
        private readonly object _gate = new();
        private readonly Queue<byte> _received = new();
        private (TaskCompletionSource<int> Read, byte[] Buffer, int Offset, int Count)? _pending;
        private bool _closed;

        /// <summary>Completes when a read waits for a byte; a new one starts with each delivery.</summary>
        public TaskCompletionSource Quiet { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Closes the port as soon as a blocking read waits for a byte.</summary>
        public bool ClosesDuringAQuietRead { get; init; }

        public override bool CanTimeout => true;
        public override int ReadTimeout { get; set; } = WindowsSerialTransport.OperationalReadTimeoutMs;

        public void Deliver(byte[] bytes)
        {
            lock (_gate)
            {
                Quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                foreach (var value in bytes)
                {
                    _received.Enqueue(value);
                }

                if (_received.Count > 0 && _pending is { } pending)
                {
                    _pending = null;
                    pending.Read.SetResult(Take(pending.Buffer, pending.Offset, pending.Count));
                }

                Monitor.PulseAll(_gate);
            }
        }

        public override void Close()
        {
            lock (_gate)
            {
                _closed = true;
                _pending?.Read.SetCanceled();
                _pending = null;
                Monitor.PulseAll(_gate);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                var deadline = Environment.TickCount64 + ReadTimeout;
                while (_received.Count == 0)
                {
                    Quiet.TrySetResult();
                    if (ClosesDuringAQuietRead)
                    {
                        Close();
                        throw new OperationCanceledException();
                    }

                    var left = deadline - Environment.TickCount64;
                    if (left <= 0)
                    {
                        throw new TimeoutException();
                    }

                    Monitor.Wait(_gate, (int)left);
                    if (_closed)
                    {
                        throw new OperationCanceledException();
                    }
                }

                return Take(buffer, offset, count);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_received.Count > 0)
                {
                    return Task.FromResult(Take(buffer, offset, count));
                }

                var read = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending = (read, buffer, offset, count);
                Quiet.TrySetResult();
                return read.Task;
            }
        }

        private int Take(byte[] buffer, int offset, int count)
        {
            var taken = Math.Min(count, _received.Count);
            for (var i = 0; i < taken; i++)
            {
                buffer[offset + i] = _received.Dequeue();
            }

            return taken;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            onWrite(Encoding.ASCII.GetString(buffer, offset, count));

        public override bool CanRead => !_closed;
        public override bool CanSeek => false;
        public override bool CanWrite => !_closed;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
