using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// The console keep-alive on a real <see cref="DaqifiStreamingDevice"/> (issue #1105): the firmware
/// closes a TCP console that receives nothing for 300 s, so a quiet session sends a cheap query,
/// and only while it is quiet, up and not streaming.
/// </summary>
/// <remarks>
/// The device runs its real send path onto a recording wire, on a fake clock. Only the text
/// exchange is stubbed, so the query goes out through Send as it does on a board and nothing has to
/// script a reply.
/// </remarks>
public class DaqifiStreamingDeviceKeepAliveTests
{
    private const string KeepAliveQuery = "SYSTem:ERRor:COUNt?";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(1);

    #region Defaults and validation

    [Fact]
    public void ATcpDevice_KeepsTheConsoleAliveByDefault()
    {
        using var device = new DaqifiStreamingDevice("WiFi", new TcpStreamTransport(IPAddress.Loopback, 9760));

        Assert.Equal(TimeSpan.FromSeconds(60), device.ConsoleKeepAliveInterval);
    }

    [Fact]
    public void ASerialDevice_SendsNoKeepAliveByDefault()
    {
        using var device = new DaqifiStreamingDevice("USB", new SerialStreamTransport("COM-keep-alive-test"));

        Assert.Equal(TimeSpan.Zero, device.ConsoleKeepAliveInterval);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData((long)int.MaxValue + 1)]
    public void ConsoleKeepAliveInterval_OutOfRange_Throws(long milliseconds)
    {
        using var device = new KeepAliveDevice(new Wire());
        var before = device.ConsoleKeepAliveInterval;

        var error = Assert.Throws<ArgumentOutOfRangeException>(
            () => device.ConsoleKeepAliveInterval = TimeSpan.FromMilliseconds(milliseconds));

        Assert.Equal("value", error.ParamName);
        Assert.Equal(before, device.ConsoleKeepAliveInterval);
    }

    [Fact]
    public void ConsoleKeepAliveInterval_TakesZeroAndTheLongestDelay()
    {
        using var device = new KeepAliveDevice(new Wire());

        device.ConsoleKeepAliveInterval = TimeSpan.FromMilliseconds(int.MaxValue);
        Assert.Equal(TimeSpan.FromMilliseconds(int.MaxValue), device.ConsoleKeepAliveInterval);

        device.ConsoleKeepAliveInterval = TimeSpan.Zero;
        Assert.Equal(TimeSpan.Zero, device.ConsoleKeepAliveInterval);
    }

    #endregion

    [Fact]
    public async Task AQuietSession_SendsTheKeepAliveQueryAfterTheInterval()
    {
        var (device, wire, clock) = await ConnectedAsync();
        using (device)
        {
            var advanced = await FakeClockPump.UntilAsync(clock, wire.KeepAliveNumber(1), Slice);

            Assert.True(advanced >= Interval, $"The keep-alive went out after {advanced}, before {Interval} of quiet.");
            Assert.Equal(1, device.KeepAliveExchanges);
        }
    }

    [Fact]
    public async Task ACommandFromTheCaller_PushesTheKeepAliveBack()
    {
        var (device, wire, clock) = await ConnectedAsync();
        using (device)
        {
            await FakeClockPump.ForAsync(clock, TimeSpan.FromSeconds(50), Slice);
            device.Send(new ScpiMessage("*IDN?"));
            await wire.LineNumber("*IDN?", 1).WaitAsync(FakeClockPump.DefaultRealTimeBound);
            var sentAt = wire.Elapsed;

            await FakeClockPump.UntilAsync(clock, wire.KeepAliveNumber(1), Slice);

            var keepAliveAt = wire.KeepAlives.Single();
            Assert.True(
                keepAliveAt - sentAt >= Interval,
                $"The keep-alive went out {keepAliveAt - sentAt} after the caller's command, inside the {Interval} interval.");
        }
    }

    [Fact]
    public async Task AStreamingSession_SendsNoKeepAlive()
    {
        var (device, wire, clock) = await ConnectedAsync();
        using (device)
        {
            device.StartStreaming();
            Assert.True(device.IsStreaming);

            await FakeClockPump.ForAsync(clock, Interval * 10, TimeSpan.FromSeconds(5));

            Assert.True(device.ConsoleKeepAlive.IsRunning);
            Assert.Empty(wire.KeepAlives);
        }
    }

    [Fact]
    public async Task Disconnect_StopsTheKeepAlive()
    {
        var (device, wire, clock) = await ConnectedAsync();
        using (device)
        {
            var loop = device.ConsoleKeepAlive.Loop;

            await device.DisconnectAsync();

            Assert.False(device.ConsoleKeepAlive.IsRunning);
            await loop.WaitAsync(FakeClockPump.DefaultRealTimeBound);
            await FakeClockPump.ForAsync(clock, Interval * 3, TimeSpan.FromSeconds(5));
            Assert.Empty(wire.KeepAlives);
        }
    }

    [Fact]
    public async Task Dispose_StopsTheKeepAlive()
    {
        var (device, _, _) = await ConnectedAsync();
        var loop = device.ConsoleKeepAlive.Loop;

        device.Dispose();

        Assert.False(device.ConsoleKeepAlive.IsRunning);
        await loop.WaitAsync(FakeClockPump.DefaultRealTimeBound);
    }

    [Fact]
    public async Task ALostConnection_StopsTheKeepAlive_AndAReconnectRunsExactlyOne()
    {
        var (device, wire, clock) = await ConnectedAsync();
        using (device)
        {
            var first = device.ConsoleKeepAlive.Loop;

            wire.SimulateDrop();

            Assert.Equal(DeviceState.Lost, device.State);
            Assert.False(device.ConsoleKeepAlive.IsRunning);
            await first.WaitAsync(FakeClockPump.DefaultRealTimeBound);

            await device.ConnectAsync();

            Assert.True(device.ConsoleKeepAlive.IsRunning);
            Assert.NotSame(first, device.ConsoleKeepAlive.Loop);

            await FakeClockPump.UntilAsync(clock, wire.KeepAliveNumber(3), Slice);

            // Two loops — one left over from the lost session — would both send at every due point.
            var sent = wire.KeepAlives.ToArray();
            for (var i = 1; i < sent.Length; i++)
            {
                Assert.True(sent[i] - sent[i - 1] >= Interval, $"Keep-alives {i} and {i + 1} went out {sent[i] - sent[i - 1]} apart.");
            }
        }
    }

    [Fact]
    public async Task TurningItOffOnALiveSession_StopsIt_AndTurningItOnStartsIt()
    {
        var (device, wire, clock) = await ConnectedAsync();
        using (device)
        {
            device.ConsoleKeepAliveInterval = TimeSpan.Zero;

            Assert.False(device.ConsoleKeepAlive.IsRunning);
            await FakeClockPump.ForAsync(clock, Interval * 3, TimeSpan.FromSeconds(5));
            Assert.Empty(wire.KeepAlives);

            device.ConsoleKeepAliveInterval = TimeSpan.FromSeconds(10);

            Assert.True(device.ConsoleKeepAlive.IsRunning);
            var advanced = await FakeClockPump.UntilAsync(clock, wire.KeepAliveNumber(1), Slice);
            Assert.True(advanced < Interval, $"The keep-alive took {advanced}; the new 10 s interval was not applied.");
        }
    }

    [Fact]
    public async Task AnUnresponsiveConsole_OnATransportWithNoConsoleTimeout_LeavesTheSessionUp()
    {
        var (device, _, _) = await ConnectedAsync();
        using (device)
        {
            ((Daqifi.Core.Device.Internal.IConsoleKeepAliveHost)device).ReportUnresponsive(2, new object());

            Assert.Equal(DeviceState.Connected, device.State);
            Assert.True(device.ConsoleKeepAlive.IsRunning);
        }
    }

    [Fact]
    public async Task OnAnUnconnectedDevice_SettingTheIntervalStartsNothing()
    {
        using var device = new KeepAliveDevice(new Wire());

        device.ConsoleKeepAliveInterval = Interval;

        Assert.False(device.ConsoleKeepAlive.IsRunning);

        await device.ConnectAsync();
        Assert.True(device.ConsoleKeepAlive.IsRunning);
        await device.DisconnectAsync();
    }

    private static async Task<(KeepAliveDevice Device, Wire Wire, FakeTimeProvider Clock)> ConnectedAsync()
    {
        var clock = new FakeTimeProvider();
        var wire = new Wire(clock);
        var device = new KeepAliveDevice(wire);
        device.SetTimeProviderForTesting(clock);
        device.ConsoleKeepAliveInterval = Interval;

        await device.ConnectAsync();
        Assert.True(device.ConsoleKeepAlive.IsRunning);

        return (device, wire, clock);
    }

    /// <summary>A streaming device whose text exchange sends its commands and answers "0".</summary>
    private sealed class KeepAliveDevice(Wire wire) : DaqifiStreamingDevice("Keep-alive", wire)
    {
        private int _keepAliveExchanges;

        public int KeepAliveExchanges => Volatile.Read(ref _keepAliveExchanges);

        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            setupAction();
            Interlocked.Increment(ref _keepAliveExchanges);
            return Task.FromResult<IReadOnlyList<string>>(["0"]);
        }
    }

    /// <summary>Records every line written to it, with the fake time it was written at.</summary>
    private sealed class Wire : Stream, IStreamTransport
    {
        private readonly TimeProvider _clock;
        private readonly long _start;
        private readonly ConcurrentQueue<(string Line, TimeSpan At)> _lines = new();
        private readonly ConcurrentDictionary<(string Line, int Number), TaskCompletionSource> _waiters = new();

        public Wire(TimeProvider? clock = null)
        {
            _clock = clock ?? TimeProvider.System;
            _start = _clock.GetTimestamp();
        }

        public TimeSpan Elapsed => _clock.GetElapsedTime(_start);

        public TimeSpan[] KeepAlives => _lines.Where(l => l.Line == KeepAliveQuery).Select(l => l.At).ToArray();

        public Task KeepAliveNumber(int number) => LineNumber(KeepAliveQuery, number);

        public Task LineNumber(string line, int number)
        {
            var waiter = _waiters.GetOrAdd((line, number), _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (_lines.Count(l => l.Line == line) >= number)
            {
                waiter.TrySetResult();
            }

            return waiter.Task;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            var text = Encoding.ASCII.GetString(buffer, offset, count);
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                _lines.Enqueue((line, Elapsed));
                var seen = _lines.Count(l => l.Line == line);
                foreach (var ((waitedLine, number), waiter) in _waiters)
                {
                    if (waitedLine == line && number <= seen)
                    {
                        waiter.TrySetResult();
                    }
                }
            }
        }

        public void SimulateDrop()
        {
            IsConnected = false;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(
                false, ConnectionInfo, new TransportNotConnectedException("the device went away")));
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public bool IsUsbConnection => false;

        public Stream Stream => this;

        public bool IsConnected { get; private set; }

        public string ConnectionInfo => "Keep-alive wire";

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
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
            return Task.CompletedTask;
        }
    }
}
