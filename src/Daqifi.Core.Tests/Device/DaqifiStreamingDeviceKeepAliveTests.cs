using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Tests.Device.SdCard;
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
        // The first keep-alive's write is held a clock slice behind its send, as a producer thread
        // running late does on a loaded CI runner (issue #1158): the gaps must hold anyway.
        var (device, wire, clock) = await ConnectedAsync(holdFirstKeepAliveWrite: true);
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
            // Measured from the send stamp the loop counts its quiet from, not from when the wire
            // saw the line: the producer thread writes it later, and the clock pump can move the
            // clock a slice on in between, so a late first write made the wire's gap read 59 s.
            var sent = device.KeepAliveSendStamps;
            Assert.True(sent.Length >= 3, $"Only {sent.Length} keep-alives were stamped.");
            for (var i = 1; i < sent.Length; i++)
            {
                var gap = clock.GetElapsedTime(sent[i - 1], sent[i]);
                Assert.True(gap >= Interval, $"Keep-alives {i} and {i + 1} went out {gap} apart.");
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
    public async Task TurnedOnInAnExclusiveOperation_ItStillWaitsForTheOperationThatRunsLater()
    {
        var (device, wire, clock) = await ConnectedAsync();
        using (device)
        {
            await device.RunExclusiveAsync(_ =>
            {
                device.ConsoleKeepAliveInterval = TimeSpan.FromSeconds(30);
                return Task.CompletedTask;
            });

            var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var other = device.RunExclusiveAsync(async _ =>
            {
                holding.SetResult();
                await release.Task;
            });
            await holding.Task;

            int sentMeanwhile;
            try
            {
                await FakeClockPump.ForAsync(clock, Interval * 3, TimeSpan.FromSeconds(5));
                sentMeanwhile = device.KeepAliveExchanges;
            }
            finally
            {
                release.SetResult();
            }

            await other;
            Assert.Equal(0, sentMeanwhile);
            await FakeClockPump.UntilAsync(clock, wire.KeepAliveNumber(1), Slice);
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
    public async Task WhatTheBoardSends_ChangesTheCountTheKeepAliveLooksAt()
    {
        var board = new SdBoardDouble { IsUsbConnection = false };
        using var device = board.ConnectDevice();
        IConsoleKeepAliveHost host = device;
        var before = host.InboundReadCount;

        board.SendSamples(value: 1, count: 1);

        await WaitUntil.ThatAsync(() => host.InboundReadCount != before, "the frame to be read");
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

    private static async Task<(KeepAliveDevice Device, Wire Wire, FakeTimeProvider Clock)> ConnectedAsync(bool holdFirstKeepAliveWrite = false)
    {
        var clock = new FakeTimeProvider();
        var wire = new Wire(clock) { HoldFirstKeepAliveWrite = holdFirstKeepAliveWrite };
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
        private readonly ConcurrentQueue<long> _keepAliveSendStamps = new();
        private int _keepAliveExchanges;

        public int KeepAliveExchanges => Volatile.Read(ref _keepAliveExchanges);

        /// <summary>
        /// The device's own send stamp (<see cref="DaqifiDevice.LastSendTimestamp"/>) for each
        /// exchange, taken on the sending thread right after the command was handed off.
        /// </summary>
        public long[] KeepAliveSendStamps => _keepAliveSendStamps.ToArray();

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
            _keepAliveSendStamps.Enqueue(LastSendTimestamp);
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

        /// <summary>
        /// Holds the write of the first keep-alive until the clock has moved on, as the device's
        /// producer thread does when it runs a slice behind the test's clock pump.
        /// </summary>
        public bool HoldFirstKeepAliveWrite { get; init; }

        private void WaitForTheClockToMove()
        {
            var at = _clock.GetTimestamp();
            var bound = System.Diagnostics.Stopwatch.StartNew();
            while (_clock.GetTimestamp() == at && bound.Elapsed < FakeClockPump.DefaultRealTimeBound)
            {
                Thread.Sleep(1);
            }
        }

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
                if (HoldFirstKeepAliveWrite && line == KeepAliveQuery && !_lines.Any(l => l.Line == KeepAliveQuery))
                {
                    WaitForTheClockToMove();
                }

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
