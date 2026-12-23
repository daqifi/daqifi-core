using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Google.Protobuf;
using System.Collections.Concurrent;
using System.Text;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A connect to a board that is still streaming, where the host stops reading for a while right
/// after the stop goes out (issue #1141): a long GC pause, a descheduled reader thread on a busy
/// machine, a laptop waking up. The board's last frames are already on the line, but nothing is
/// reading them. Driven through the real connect, reader and text exchanges, with only the wire
/// scripted.
/// </summary>
public class InitializeAfterReaderStallTests
{
    /// <summary>
    /// The longest the reader stays away. Far over the connect's 100 ms quiet window, and well
    /// inside its 2 s cap on the wait, so a connect that waits the stall out still has room to see
    /// the line go quiet afterwards.
    /// </summary>
    private static readonly TimeSpan MaximumStall = TimeSpan.FromMilliseconds(600);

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
    public async Task InitializeAsync_WhenTheReaderStallsRightAfterTheStop_StillWaitsForTheLastFrames(int staleEntries)
    {
        // Before the fix the wait counted 100 ms of wall-clock time since the last frame the
        // reader handed on. A reader that stopped reading for longer than that, with the board's
        // last frames still unread, looked exactly like a quiet line: the drain went out, the old
        // frames then reached the host in front of its reply, and the connect either lost a reply,
        // left a stale entry for the setup block to fail on, or handed an old frame to the new
        // session. The stall here holds the reader until the drain's first query arrives, so on
        // the old code it ends exactly when it does the most damage.
        using var transport = new StallingBoardTransport(staleEntries);
        using var device = new StallingBoardDevice(transport);
        var framesSeenBySession = 0;
        device.StreamMessageReceived += (_, _) => Interlocked.Increment(ref framesSeenBySession);

        await device.ConnectAsync();
        transport.Board.WaitUntilFramesReachedTheHost(20);

        await device.InitializeAsync();

        Assert.True(transport.Board.Stalled, "the reader never stalled, so this test proved nothing");
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.Equal(4, device.Channels.Count);
        Assert.Equal(0, transport.Board.StaleErrorCount);

        var commands = transport.Board.Commands;
        var stop = commands.IndexOf("SYSTem:StopStreamData");
        var firstErrorQuery = commands.IndexOf("SYSTem:ERRor?");
        Assert.True(stop >= 0 && stop < firstErrorQuery, string.Join(" | ", commands));

        // The drain waited for every frame the board sent after the stop, not just for 100 ms.
        Assert.True(
            transport.Board.FramesLeftWhenFirstErrorQueryArrived == 0,
            $"the drain began with {transport.Board.FramesLeftWhenFirstErrorQueryArrived} old frames still unread");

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
    private sealed class StallingBoardDevice(IStreamTransport transport) : DaqifiDevice("Stalling Board", transport)
    {
        public override Task<CapabilityDocument?> ReadCapabilityDocumentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<CapabilityDocument?>(null);
    }

    private sealed class StallingBoardTransport(int staleEntries) : IStreamTransport
    {
        private bool _isConnected;
        private bool _disposed;

        public StallingBoardStream Board { get; } = new(staleEntries);

        public bool IsUsbConnection => false;

        public Stream Stream => _disposed ? throw new ObjectDisposedException(nameof(StallingBoardTransport)) : Board;

        public bool IsConnected => _isConnected && !_disposed;

        public string ConnectionInfo => "Stalling board";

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
    /// The device end of the serial line on a board that is streaming when the host connects.
    /// When <c>StopStreamData</c> arrives, the frames still in flight are put on the line at once,
    /// so nothing on the board's side runs late, and the host's next read stalls: it holds those
    /// frames back until the first <c>SYSTem:ERRor?</c> arrives, or for
    /// <see cref="MaximumStall"/> at most. It answers <c>SYSTem:ERRor?</c> from a queue that starts
    /// with <c>staleEntries</c> entries and <c>SYSInfoPB?</c> with a status frame.
    /// </summary>
    private sealed class StallingBoardStream : Stream
    {
        private const int FramesInFlightAfterStop = 10;

        private readonly BlockingCollection<byte[]> _toHost = new();
        private readonly StringBuilder _fromHost = new();
        private readonly List<string> _commands = [];
        private readonly Queue<string> _staleErrors = new();
        private readonly CancellationTokenSource _shutdown = new();
        private readonly ManualResetEventSlim _errorQueried = new();
        private readonly Thread _streamer;
        private byte[]? _partial;
        private int _partialOffset;
        private int _framesRead;
        private int _oldFramesUnread;
        private int _framesLeftAtFirstErrorQuery = -1;
        private int _stalled;
        private int _disposed;
        private uint _sample;
        private bool _stopRequested;

        public StallingBoardStream(int staleEntries)
        {
            for (var i = 0; i < staleEntries; i++)
            {
                _staleErrors.Enqueue("-113,\"Undefined header\"");
            }

            _streamer = new Thread(RunStream) { IsBackground = true, Name = "Stalling board" };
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

        public bool Stalled => Volatile.Read(ref _stalled) != 0;

        /// <summary>
        /// How many of the old stream's frames the host had not read yet when the drain's first
        /// <c>SYSTem:ERRor?</c> arrived; -1 if none arrived.
        /// </summary>
        public int FramesLeftWhenFirstErrorQueryArrived
        {
            get
            {
                lock (_fromHost)
                {
                    return _framesLeftAtFirstErrorQuery;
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

        private void RunStream()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                // Under the same lock the stop is handled in, so no frame can follow the ones the
                // stop puts on the line: the board's side of this test never runs late.
                lock (_fromHost)
                {
                    if (_stopRequested)
                    {
                        return;
                    }

                    SendFrame();
                }

                _shutdown.Token.WaitHandle.WaitOne(5);
            }
        }

        /// <summary>Puts one stream frame on the line. Called under the <c>_fromHost</c> lock.</summary>
        private void SendFrame()
        {
            var frame = new DaqifiOutMessage { MsgTimeStamp = _sample++ };
            frame.AnalogInData.Add(1234);
            using var buffer = new MemoryStream();
            frame.WriteDelimitedTo(buffer);
            _oldFramesUnread++;
            _toHost.Add(buffer.ToArray());
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            // The stall: the first read after the stop does not come back while the board's last
            // frames are waiting, as if the reader thread had been descheduled.
            if (Volatile.Read(ref _stalled) == 0 && StopRequested() && Interlocked.Exchange(ref _stalled, 1) == 0)
            {
                _errorQueried.Wait(MaximumStall);
            }

            if (_partial == null)
            {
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
                lock (_fromHost)
                {
                    if (_oldFramesUnread > 0)
                    {
                        _oldFramesUnread--;
                    }
                }
            }

            return n;
        }

        private bool StopRequested()
        {
            lock (_fromHost)
            {
                return _stopRequested;
            }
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

        /// <summary>Answers one command. Called under the <c>_fromHost</c> lock.</summary>
        private byte[]? Answer(string command)
        {
            switch (command)
            {
                case "SYSTem:StopStreamData":
                    if (!_stopRequested)
                    {
                        _stopRequested = true;
                        for (var i = 0; i < FramesInFlightAfterStop; i++)
                        {
                            SendFrame();
                        }
                    }

                    return null;
                case "SYSTem:ERRor?":
                    if (_framesLeftAtFirstErrorQuery < 0)
                    {
                        // Frames still unread are the old stream's, since only replies follow
                        // them. A reply sent before this one would be counted too, but nothing
                        // the host sends before the drain is answered.
                        _framesLeftAtFirstErrorQuery = _oldFramesUnread;
                        _errorQueried.Set();
                    }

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
                _errorQueried.Set();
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
