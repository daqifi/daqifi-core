using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Google.Protobuf;
using System.Collections.Concurrent;
using System.Text;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A connect to a board that is still streaming from an earlier session (issue #1096): the app
/// crashed or was killed, or the USB host let go of a board that kept its power. Driven through
/// the real connect, reader and text exchanges, with only the wire scripted.
/// </summary>
public class InitializeOnStreamingBoardTests
{
    private static DaqifiOutMessage Status() => new()
    {
        DevicePn = "Nq1",
        DeviceSn = 9090539562006014104,
        DeviceFwRev = "3.9.1",
        AnalogInPortNum = 2,
        DigitalPortNum = 2,
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task InitializeAsync_OnABoardThatIsStillStreaming_ReadsTheErrorQueueAndConnects(int staleEntries)
    {
        // Before the fix the drain opened while frames were still arriving. They held its
        // exchange open to the 5 s ceiling and buried its reply, so the drain read nothing, and
        // the setup block's own SYSTem:ERRor? then popped a stale entry and failed the connect.
        // On the bench, with an empty queue, the same thing cost 5.1 s of a 6.6 s connect.
        using var transport = new StreamingBoardTransport(staleEntries);
        using var device = new StreamingBoardDevice(transport);
        var clock = new HoldableClock();
        device.SetTimeProviderForTesting(clock);
        var framesSeenBySession = 0;
        device.StreamMessageReceived += (_, _) => Interlocked.Increment(ref framesSeenBySession);

        await device.ConnectAsync();
        transport.Board.WaitUntilFramesReachedTheHost(20);

        // The connect waits for the line to stay quiet for 100 ms after the stop. The board's
        // last frames are sent by a thread and read by the device's reader thread, and a busy
        // runner can pause either one for longer than that while frames are still on their way.
        // The connect then saw "quiet" too early, and a late frame reached the session or broke
        // a drain reply (#1139). So the device's clock stands still from before the stop until
        // the board has sent its last frame and the reader has come back for more after it: a
        // pause on the runner costs real time but no device time.
        clock.Hold();
        var initialize = device.InitializeAsync();
        var drained = await transport.Board.OldStreamDrained(TimeSpan.FromSeconds(10));
        clock.Release();
        Assert.True(drained, "the board never finished its stream: " + string.Join(" | ", transport.Board.Commands));

        await initialize;

        Assert.Equal(DeviceState.Ready, device.State);
        Assert.Equal(4, device.Channels.Count);
        Assert.Equal(0, transport.Board.StaleErrorCount);

        var commands = transport.Board.Commands;
        var stop = commands.IndexOf("SYSTem:StopStreamData");
        var firstErrorQuery = commands.IndexOf("SYSTem:ERRor?");
        Assert.True(stop >= 0 && stop < firstErrorQuery, string.Join(" | ", commands));

        // Each stale entry, the "no error" that ends the drain, and the setup block's own
        // terminator: the drain got every reply it asked for.
        Assert.Equal(staleEntries + 2, commands.Count(c => c == "SYSTem:ERRor?"));

        // The old stream's frames are not this session's data.
        Assert.Equal(0, Volatile.Read(ref framesSeenBySession));

        await device.DisconnectAsync();
    }

    /// <summary>
    /// Skips the capability-document read, which is a text exchange of its own with its own
    /// tests and would only add its timeouts here.
    /// </summary>
    private sealed class StreamingBoardDevice(IStreamTransport transport) : DaqifiDevice("Streaming Board", transport)
    {
        public override Task<CapabilityDocument?> ReadCapabilityDocumentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<CapabilityDocument?>(null);
    }

    /// <summary>
    /// The system clock, except that its timestamps can be made to stand still. Timers still run
    /// in real time, so a wait that is due while the clock is held wakes, finds no time has
    /// passed, and waits again.
    /// </summary>
    private sealed class HoldableClock : TimeProvider
    {
        private readonly object _gate = new();
        private long _heldAt = -1;
        private long _timeHeld;

        public override long TimestampFrequency => TimeProvider.System.TimestampFrequency;

        public override long GetTimestamp()
        {
            lock (_gate)
            {
                var now = _heldAt >= 0 ? _heldAt : TimeProvider.System.GetTimestamp();
                return now - _timeHeld;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => TimeProvider.System.CreateTimer(callback, state, dueTime, period);

        public void Hold()
        {
            lock (_gate)
            {
                _heldAt = TimeProvider.System.GetTimestamp();
            }
        }

        public void Release()
        {
            lock (_gate)
            {
                _timeHeld += TimeProvider.System.GetTimestamp() - _heldAt;
                _heldAt = -1;
            }
        }
    }

    private sealed class StreamingBoardTransport(int staleEntries) : IStreamTransport
    {
        private bool _isConnected;
        private bool _disposed;

        public StreamingBoardStream Board { get; } = new(staleEntries);

        public bool IsUsbConnection => false;

        public Stream Stream => _disposed ? throw new ObjectDisposedException(nameof(StreamingBoardTransport)) : Board;

        public bool IsConnected => _isConnected && !_disposed;

        public string ConnectionInfo => "Streaming board";

        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _isConnected = true;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _isConnected = false;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _isConnected = false;
            _disposed = true;
            Board.Dispose();
        }
    }

    /// <summary>
    /// The device end of the serial line on a board that is streaming when the host connects:
    /// a stream frame every few milliseconds, with no line ending, until <c>StopStreamData</c>
    /// arrives and the frames already in flight have been sent. It answers
    /// <c>SYSTem:ERRor?</c> from a queue that starts with <c>staleEntries</c> entries and
    /// <c>SYSInfoPB?</c> with a status frame.
    /// </summary>
    private sealed class StreamingBoardStream : Stream
    {
        private const int FramesInFlightAfterStop = 10;

        private readonly BlockingCollection<byte[]> _toHost = new();
        private readonly StringBuilder _fromHost = new();
        private readonly List<string> _commands = [];
        private readonly Queue<string> _staleErrors = new();
        private readonly CancellationTokenSource _shutdown = new();
        private readonly TaskCompletionSource _oldStreamDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread _streamer;
        private byte[]? _partial;
        private int _partialOffset;
        private int _framesRead;
        private int _disposed;
        private volatile bool _stopRequested;
        private volatile bool _streamEnded;

        public StreamingBoardStream(int staleEntries)
        {
            for (var i = 0; i < staleEntries; i++)
            {
                _staleErrors.Enqueue("-113,\"Undefined header\"");
            }

            _streamer = new Thread(RunStream) { IsBackground = true, Name = "Streaming board" };
            _streamer.Start();
        }

        public List<string> Commands
        {
            get
            {
                lock (_fromHost)
                {
                    return [.. _commands];
                }
            }
        }

        public int StaleErrorCount
        {
            get
            {
                lock (_fromHost)
                {
                    return _staleErrors.Count;
                }
            }
        }

        public void WaitUntilFramesReachedTheHost(int frames)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (Volatile.Read(ref _framesRead) < frames)
            {
                Assert.True(DateTime.UtcNow < deadline, "the host never read the stream");
                Thread.Sleep(5);
            }
        }

        /// <summary>
        /// Completes once the board has sent its last frame after the stop and the host has
        /// called <see cref="Read"/> again after reading it. The reader hands a read's messages
        /// on before it reads again, so by then every frame of the old stream has reached the
        /// device. Answers false if that has not happened within <paramref name="timeout"/>.
        /// </summary>
        public async Task<bool> OldStreamDrained(TimeSpan timeout)
        {
            try
            {
                await _oldStreamDrained.Task.WaitAsync(timeout).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        private void RunStream()
        {
            var sample = 0u;
            var afterStop = 0;
            while (!_shutdown.IsCancellationRequested && afterStop < FramesInFlightAfterStop)
            {
                if (_stopRequested)
                {
                    afterStop++;
                }

                var frame = new DaqifiOutMessage { MsgTimeStamp = sample++ };
                frame.AnalogInData.Add(1234);
                using var buffer = new MemoryStream();
                frame.WriteDelimitedTo(buffer);
                _toHost.Add(buffer.ToArray());
                _shutdown.Token.WaitHandle.WaitOne(5);
            }

            _streamEnded = afterStop >= FramesInFlightAfterStop;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_partial == null)
            {
                // Nothing else is sent between the stop and the error-queue drain, so an empty
                // line after the stream ended means the host has read all of it.
                if (_streamEnded && _toHost.Count == 0)
                {
                    _oldStreamDrained.TrySetResult();
                }

                if (!_toHost.TryTake(out var next, 10))
                {
                    return 0;
                }

                _partial = next;
                _partialOffset = 0;
            }

            var n = Math.Min(count, _partial.Length - _partialOffset);
            Array.Copy(_partial, _partialOffset, buffer, offset, n);
            _partialOffset += n;
            if (_partialOffset == _partial.Length)
            {
                _partial = null;
                Interlocked.Increment(ref _framesRead);
            }

            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_fromHost)
            {
                _fromHost.Append(Encoding.ASCII.GetString(buffer, offset, count));
                int newline;
                while ((newline = _fromHost.ToString().IndexOf('\n')) >= 0)
                {
                    var command = _fromHost.ToString(0, newline).Trim();
                    _fromHost.Remove(0, newline + 1);
                    _commands.Add(command);
                    if (Answer(command) is { } reply)
                    {
                        _toHost.Add(reply);
                    }
                }
            }
        }

        private byte[]? Answer(string command)
        {
            switch (command)
            {
                case "SYSTem:StopStreamData":
                    _stopRequested = true;
                    return null;
                case "SYSTem:ERRor?":
                    var entry = _staleErrors.Count > 0 ? _staleErrors.Dequeue() : "0,\"No error\"";
                    return Encoding.ASCII.GetBytes(entry + "\r\n");
                case "SYSTem:SYSInfoPB?":
                    using (var buffer = new MemoryStream())
                    {
                        Status().WriteDelimitedTo(buffer);
                        buffer.Write("\r\n"u8);
                        return buffer.ToArray();
                    }
                default:
                    return null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            // The device closes this stream when it disconnects and the transport disposes it
            // again, so only the first call stops the streamer.
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _shutdown.Cancel();
                _streamer.Join(TimeSpan.FromSeconds(15));
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
