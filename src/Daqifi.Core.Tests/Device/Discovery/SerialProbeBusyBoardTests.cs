using System.Collections.Concurrent;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;

namespace Daqifi.Core.Tests.Device.Discovery;

/// <summary>
/// The serial probe against a board that refuses the status request because it streams or records,
/// as firmware 3.10.0 does (issue #1232).
/// </summary>
public class SerialProbeBusyBoardTests
{
    // All 16 hex digits are 0-9, so reading the serial as decimal would give another board.
    private const string SerialHex = "1234567890123456";
    private const ulong Serial = 0x1234567890123456;
    private const string Refusal = "**ERROR: -221, \"Settings conflict\"\r\n";
    private const string Identification = $"DAQiFi,Nq1,{SerialHex},01-02\r\n";

    [Fact]
    public async Task BoardThatRecordsToSd_IsListedWithModelAndSerial()
    {
        using var port = new ScriptedPort(command => command switch
        {
            "SYSTem:SYSInfoPB?" => Text(Refusal),
            "*IDN?" => Text(Identification),
            _ => null
        });

        var status = await ProbeAsync(port);

        Assert.NotNull(status);
        var info = SerialDeviceFinder.BuildDeviceInfo(status, "COM7", locationKey: null);
        Assert.Equal("Nq1", info.Name);
        Assert.Equal("Nq1", info.PartNumber);
        Assert.Equal(DeviceType.Nyquist1, info.Type);
        Assert.Equal(Serial.ToString(), info.SerialNumber);
        Assert.Equal(string.Empty, info.FirmwareVersion);
        Assert.Null(info.HostName);
        Assert.Null(info.FriendlyName);
        AssertOnlyQueries(port);
    }

    [Fact]
    public async Task BoardThatStreamsOnThisPort_IsListed_WhenTheReplyComesBetweenItsFramesInPieces()
    {
        // The firmware does not report the refusal on the connection that carries the stream.
        using var port = new ScriptedPort(command => command == "*IDN?" ? Text(Identification) : null)
        {
            Streaming = true,
            MaxBytesPerRead = 5
        };

        var status = await ProbeAsync(port);

        Assert.Equal(Serial, status?.DeviceSn);
        Assert.Equal("Nq1", status?.DevicePn);
        AssertOnlyQueries(port);
    }

    [Fact]
    public async Task BoardWithEchoOn_IsListed()
    {
        using var port = new ScriptedPort(command => command == "*IDN?"
            ? Text("*IDN?\r\n" + Identification + "\r\nDAQIFI> ")
            : Text(command + "\r\n" + Refusal + "\r\nDAQIFI> "));

        var status = await ProbeAsync(port);

        Assert.Equal(Serial, status?.DeviceSn);
    }

    [Fact]
    public async Task IdleBoard_IsAskedForItsStatusOnly()
    {
        using var port = new ScriptedPort(command => command == "SYSTem:SYSInfoPB?" ? Status() : Text(Identification));

        var status = await ProbeAsync(port);

        Assert.Equal("3.10.0", status?.DeviceFwRev);
        Assert.DoesNotContain("*IDN?", port.Commands);
    }

    [Fact]
    public async Task StatusInTheSameReadAsTheIdentification_IsPreferred()
    {
        using var port = new ScriptedPort(command =>
            command == "*IDN?" ? [.. Text(Identification), .. Status()] : null);

        var status = await ProbeAsync(port);

        Assert.Equal("3.10.0", status?.DeviceFwRev);
    }

    [Theory]
    [InlineData("DAQiFi,Nq1,1234567890123456")] // cut before the comma: the serial may be incomplete
    [InlineData("DAQiFi,Nq1,12345678,01-02\r\n")]
    [InlineData("DAQiFi,Nq?,0,01-02\r\n")] // what the firmware says before it knows its board
    [InlineData("ACME,Nq1,1234567890123456,01-02\r\n")]
    public async Task ReplyThatDoesNotNameABoard_IsNotADevice(string reply)
    {
        using var port = new ScriptedPort(command => command == "*IDN?" ? Text(reply) : null);

        Assert.Null(await ProbeAsync(port));
    }

    [Fact]
    public async Task ReplyThatArrivedInTime_IsTaken_WhenTheComputerReadsItLate()
    {
        // Issue #1287: the board has answered, and the reader thread is held until the time is up.
        using var port = new ScriptedPort(command => command == "*IDN?" ? Text(Identification) : null)
        {
            HoldsReaderWithTheIdentification = true
        };

        var status = await ProbeAsync(port);

        Assert.Equal(Serial, status?.DeviceSn);
    }

    [Fact]
    public async Task ComputerThatStallsBetweenTwoRequests_StillAsksForTheIdentification()
    {
        // Issue #1287: the time for all three requests passes at once after the second.
        using var port = new ScriptedPort(command => command == "*IDN?" ? Text(Identification) : null);

        var status = await new ProbeRun(port) { StallAtSecondRequest = ResponseTime }.ToEndAsync();

        Assert.Equal(Serial, status?.DeviceSn);
        Assert.Equal(["SYSTem:SYSInfoPB?", "SYSTem:SYSInfoPB?", "*IDN?"], port.Commands);
    }

    [Fact]
    public async Task SilentPort_IsAskedThreeTimes_AndGivenUpSoonAfterTheLastReplyWasDue()
    {
        using var port = new ScriptedPort(_ => null);
        var run = new ProbeRun(port);

        Assert.Null(await run.ToEndAsync());

        Assert.Equal(["SYSTem:SYSInfoPB?", "SYSTem:SYSInfoPB?", "*IDN?"], port.Commands);
        Assert.InRange(run.Clock.Elapsed, ResponseTime, ResponseTime + TimeSpan.FromMilliseconds(600));
    }

    [Theory]
    [InlineData(1, 290)]
    [InlineData(2, 290)]
    [InlineData(3, 390)]
    public async Task RequestThatIsWrittenLate_StillGetsItsWholeReplyTime(int request, int replyAfterMs)
    {
        // The probe's own thread runs on time, but the one that writes to the port is held.
        using var port = new ScriptedPort(_ => null) { HeldWrite = request };
        var run = new ProbeRun(port);
        await run.PassUntilAsync(() => port.IsHoldingWriter);
        var heldAt = run.Clock.Elapsed;
        await run.PassUntilAsync(() => run.Clock.Elapsed - heldAt >= TimeSpan.FromMilliseconds(500));
        port.ReleaseWriter();
        await WaitUntil.ThatAsync(() => port.AnswersRead >= request, "the request to be written", Bound);

        // Only now does the time for the reply begin.
        await run.PassUntilAsync(() => run.Clock.IsWaitedOn(RetryInterval));
        run.Clock.Advance(TimeSpan.FromMilliseconds(replyAfterMs));
        port.Deliver(Text(Identification));

        var status = await run.Probe.WaitAsync(Bound);
        Assert.Equal(Serial, status?.DeviceSn);
        Assert.Equal(request, port.Commands.Length);
    }

    [Fact]
    public async Task PortThatTakesNoData_IsGivenUpWithoutWaitingForReplies()
    {
        using var port = new ScriptedPort(_ => null) { HeldWrite = 1 };
        var run = new ProbeRun(port);

        Assert.Null(await run.ToEndAsync());

        // The limit for the writes and the last look, and no reply time.
        Assert.InRange(run.Clock.Elapsed, TimeSpan.FromMilliseconds(700), TimeSpan.FromMilliseconds(1300));
        Assert.Empty(port.Commands);
        port.ReleaseWriter();
    }

    [Fact]
    public async Task BoardThatStaysBusy_IsAskedForItsStatusOnlyOnceInAWhile()
    {
        // Issue #1209: each refused request costs the board two lines of its error log.
        using var finder = new SerialDeviceFinder();
        var clock = new SteppedClock();
        var isBusy = true;

        Assert.Equal(["SYSTem:SYSInfoPB?", "SYSTem:SYSInfoPB?", "*IDN?"], await PassAsync());

        clock.Advance(SerialDeviceFinder.BusyBoardStatusInterval / 2);
        Assert.Equal(["*IDN?"], await PassAsync());

        clock.Advance(SerialDeviceFinder.BusyBoardStatusInterval / 2);
        Assert.Equal(["SYSTem:SYSInfoPB?", "SYSTem:SYSInfoPB?", "*IDN?"], await PassAsync());

        // Idle again: the whole status after the interval, and from then on in every pass.
        isBusy = false;
        clock.Advance(SerialDeviceFinder.BusyBoardStatusInterval);
        Assert.Equal(["SYSTem:SYSInfoPB?"], await PassAsync());
        Assert.Equal(["SYSTem:SYSInfoPB?"], await PassAsync());

        async Task<string[]> PassAsync()
        {
            using var port = new ScriptedPort(command => command switch
            {
                "*IDN?" => Text(Identification),
                _ => isBusy ? Text(Refusal) : Status()
            });
            Assert.NotNull(await new ProbeRun(port, finder, clock).ToEndAsync());
            return port.Commands;
        }
    }

    [Fact]
    public async Task AnotherBoardOnThePortOfABusyOne_IsAskedForItsStatusInTheNextPass()
    {
        using var finder = new SerialDeviceFinder();
        using var busy = new ScriptedPort(command => command == "*IDN?" ? Text(Identification) : Text(Refusal));
        using var other = new ScriptedPort(command => command == "*IDN?" ? Text("DAQiFi,Nq1,0000000000000042,01-02\r\n") : Status());

        var clock = new SteppedClock();
        await new ProbeRun(busy, finder, clock).ToEndAsync();
        await new ProbeRun(other, finder, clock).ToEndAsync();
        Assert.Equal(["*IDN?"], other.Commands);

        using var otherAgain = new ScriptedPort(_ => Status());
        await new ProbeRun(otherAgain, finder, clock).ToEndAsync();
        Assert.Equal(["SYSTem:SYSInfoPB?"], otherAgain.Commands);
    }

    [Fact]
    public async Task IdentityFirst_WithNoAnswerToIt_StillAsksForTheStatus()
    {
        using var port = new ScriptedPort(command => command == "*IDN?" ? null : Status());

        using var finder = new SerialDeviceFinder();
        using var busy = new ScriptedPort(command => command == "*IDN?" ? Text(Identification) : Text(Refusal));
        var clock = new SteppedClock();
        await new ProbeRun(busy, finder, clock).ToEndAsync();

        Assert.NotNull(await new ProbeRun(port, finder, clock).ToEndAsync());

        Assert.Equal(["*IDN?", "SYSTem:SYSInfoPB?"], port.Commands);
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(SerialDeviceFinder.RetryIntervalMs);

    private static readonly TimeSpan ResponseTime = TimeSpan.FromMilliseconds(SerialDeviceFinder.ResponseTimeoutMs);

    private static Task<DaqifiOutMessage?> ProbeAsync(ScriptedPort port) => new ProbeRun(port).ToEndAsync();

    /// <summary>
    /// A probe on a clock that moves only once every request so far has been written and the
    /// probe has read what the board said to it, so a slow runner cannot use up the time. That
    /// includes the time for the writes: it does not pass while the writer is only slow.
    /// </summary>
    private sealed class ProbeRun
    {
        private readonly ScriptedPort _port;
        private int _requests = 1;

        public ProbeRun(ScriptedPort port)
        {
            _port = port;
            Clock = new SteppedClock();
            Probe = SerialDeviceFinder.RequestDeviceStatusAsync(port, CancellationToken.None, Clock);
        }

        /// <summary>One more probe of COM7 by a finder that remembers the ones before.</summary>
        public ProbeRun(ScriptedPort port, SerialDeviceFinder finder, SteppedClock clock)
        {
            _port = port;
            Clock = clock;
            Clock.Restart();
            Probe = finder.IdentifyBoardAsync("COM7", port, CancellationToken.None, clock);
        }

        public SteppedClock Clock { get; }

        public Task<DaqifiOutMessage?> Probe { get; }

        /// <summary>How much later than they were due the waits at the second request end.</summary>
        public TimeSpan StallAtSecondRequest { get; init; }

        public async Task<DaqifiOutMessage?> ToEndAsync()
        {
            await PassAsync(() => false);
            return await Probe;
        }

        public async Task PassUntilAsync(Func<bool> condition)
        {
            await PassAsync(condition);
            Assert.False(Probe.IsCompleted, "The probe ended too early.");
        }

        /// <summary>
        /// Lets the probe's waits pass one after the other until <paramref name="condition"/>
        /// holds or the probe has ended.
        /// </summary>
        private async Task PassAsync(Func<bool> condition)
        {
            while (true)
            {
                await WaitUntil.ThatAsync(
                    () => Probe.IsCompleted
                          || (Clock.IsWaitedOn(TimeSpan.Zero)
                              && (_port.IsHoldingWriter
                                  || (_port.WriterIsDone
                                      && (_port.AnswersRead >= _requests || _port.IsHoldingReader)))),
                    $"the probe to end, or to read the answer to request {_requests} and wait",
                    Bound);

                if (_port.IsHoldingReader && (Probe.IsCompleted || Clock.Elapsed >= ResponseTime))
                {
                    _port.ReleaseReader();
                    continue;
                }

                if (Probe.IsCompleted || condition())
                {
                    return;
                }

                if (Clock.IsWaitedOn(RetryInterval))
                {
                    _requests = Math.Min(3, _requests + 1);
                }

                Clock.PassLastWait(_port.Commands.Length == 2 ? StallAtSecondRequest : TimeSpan.Zero);
            }
        }
    }

    /// <summary>A clock that stands still until the test lets the wait that began last pass.</summary>
    private sealed class SteppedClock : FakeTimeProvider
    {
        private readonly Lock _gate = new();
        private DateTimeOffset _startedAt;
        private TimeSpan? _wait;

        public SteppedClock() => _startedAt = GetUtcNow();

        public TimeSpan Elapsed => GetUtcNow() - _startedAt;

        /// <summary>Forgets the waits of a probe that has ended, for the next one.</summary>
        public void Restart()
        {
            lock (_gate)
            {
                _startedAt = GetUtcNow();
                _wait = null;
            }
        }

        /// <summary>Whether a wait of at least <paramref name="length"/> has begun and not been let pass.</summary>
        public bool IsWaitedOn(TimeSpan length)
        {
            lock (_gate)
            {
                return _wait >= length;
            }
        }

        /// <param name="stall">How much later than it was due the wait ends.</param>
        public void PassLastWait(TimeSpan stall = default)
        {
            TimeSpan wait;
            lock (_gate)
            {
                wait = _wait ?? throw new InvalidOperationException("Nothing waits.");
                _wait = null;
            }

            Advance(wait + stall);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            lock (_gate)
            {
                _wait = dueTime;
            }

            return timer;
        }
    }

    private static void AssertOnlyQueries(ScriptedPort port) =>
        Assert.All(port.Commands, command => Assert.Contains(command, new[] { "SYSTem:SYSInfoPB?", "*IDN?" }));

    private static byte[] Text(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Status() => Delimited(new DaqifiOutMessage
    {
        DevicePn = "Nq1",
        DeviceSn = Serial,
        DeviceFwRev = "3.10.0",
        AnalogInPortNum = 16
    });

    private static byte[] Delimited(DaqifiOutMessage message)
    {
        using var buffer = new MemoryStream();
        message.WriteDelimitedTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>An open serial port whose board answers each command with what the script gives.</summary>
    private sealed class ScriptedPort(Func<string, byte[]?> answer) : Stream
    {
        private readonly BlockingCollection<byte[]> _toHost = new();
        private readonly ConcurrentQueue<string> _commands = new();
        private byte[] _current = [];
        private readonly ManualResetEventSlim _readerReleased = new();
        private readonly ManualResetEventSlim _writerReleased = new();
        private volatile bool _isHoldingReader;
        private volatile bool _isHoldingWriter;
        private volatile Thread? _writer;
        private int _answersGiven;
        private int _answersRead;

        public bool Streaming { get; init; }

        public int MaxBytesPerRead { get; init; } = int.MaxValue;

        /// <summary>Keeps the first read that has the identification from returning.</summary>
        public bool HoldsReaderWithTheIdentification { get; init; }

        public bool IsHoldingReader => _isHoldingReader;

        /// <summary>Which write, counted from 1, does not return until it is released.</summary>
        public int HeldWrite { get; init; }

        public bool IsHoldingWriter => _isHoldingWriter;

        /// <summary>
        /// Whether the host's writer is done with what it wrote, and not merely back from
        /// <see cref="Write"/>: its thread then blocks until there is more to write.
        /// </summary>
        public bool WriterIsDone => _writer?.ThreadState.HasFlag(ThreadState.WaitSleepJoin) == true;

        public string[] Commands => _commands.ToArray();

        /// <summary>
        /// How many commands the host has dealt with the answer to, silence included. It reads
        /// again only after it has handled what it read before.
        /// </summary>
        public int AnswersRead => Volatile.Read(ref _answersRead);

        public void Deliver(byte[] data) => _toHost.Add(data);

        public void ReleaseWriter()
        {
            _isHoldingWriter = false;
            _writerReleased.Set();
        }

        public void ReleaseReader()
        {
            _isHoldingReader = false;
            _readerReleased.Set();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_current.Length == 0)
            {
                var answersGiven = Volatile.Read(ref _answersGiven);
                if (_toHost.TryTake(out var next, 10))
                {
                    _current = next;
                    if (HoldsReaderWithTheIdentification)
                    {
                        _isHoldingReader = true;
                        _readerReleased.Wait(TimeSpan.FromSeconds(30));
                    }
                }
                else if (Streaming)
                {
                    Volatile.Write(ref _answersRead, answersGiven);
                    var frame = new DaqifiOutMessage { MsgTimeStamp = 1 };
                    frame.AnalogInData.Add(1234);
                    _current = Delimited(frame);
                }
                else
                {
                    Volatile.Write(ref _answersRead, answersGiven);
                    throw new TimeoutException();
                }
            }

            var n = Math.Min(Math.Min(count, MaxBytesPerRead), _current.Length);
            _current.AsSpan(0, n).CopyTo(buffer.AsSpan(offset));
            _current = _current[n..];
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _writer = Thread.CurrentThread;
            if (_commands.Count + 1 == HeldWrite)
            {
                _isHoldingWriter = true;
                _writerReleased.Wait(Bound);
            }

            var command = Encoding.ASCII.GetString(buffer, offset, count).Trim();
            _commands.Enqueue(command);
            if (answer(command) is { } reply)
            {
                _toHost.Add(reply);
            }

            Interlocked.Increment(ref _answersGiven);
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
