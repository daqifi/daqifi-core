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

        var status = await ProbeAsync(port, stallAfterSecondRequest: ResponseTime);

        Assert.Equal(Serial, status?.DeviceSn);
        Assert.Equal(["SYSTem:SYSInfoPB?", "SYSTem:SYSInfoPB?", "*IDN?"], port.Commands);
    }

    [Fact]
    public async Task SilentPort_IsAskedThreeTimes_AndGivenUpSoonAfterTheLastReplyWasDue()
    {
        using var port = new ScriptedPort(_ => null);
        var clock = new SteppedClock();

        Assert.Null(await ProbeAsync(port, clock: clock));

        Assert.Equal(["SYSTem:SYSInfoPB?", "SYSTem:SYSInfoPB?", "*IDN?"], port.Commands);
        Assert.InRange(clock.Elapsed, ResponseTime, ResponseTime + TimeSpan.FromMilliseconds(500));
    }

    private static readonly TimeSpan ResponseTime = TimeSpan.FromMilliseconds(SerialDeviceFinder.ResponseTimeoutMs);

    /// <summary>
    /// Runs the probe on a clock that moves only once the probe has read what the board said to
    /// every request so far, so a slow runner cannot use up the probe's time.
    /// </summary>
    private static async Task<DaqifiOutMessage?> ProbeAsync(
        ScriptedPort port, TimeSpan stallAfterSecondRequest = default, SteppedClock? clock = null)
    {
        clock ??= new SteppedClock();
        var probe = SerialDeviceFinder.RequestDeviceStatusAsync(port, CancellationToken.None, clock);
        for (var waits = 1; ; waits++)
        {
            var requests = Math.Min(3, 1 + (int)(clock.Elapsed.TotalMilliseconds / SerialDeviceFinder.RetryIntervalMs));
            await WaitUntil.ThatAsync(
                () => probe.IsCompleted
                      || (clock.Waits >= waits && (port.AnswersRead >= requests || port.IsHoldingReader)),
                $"the probe to end, or to read the answer to request {requests} and wait",
                TimeSpan.FromSeconds(30));

            if (port.IsHoldingReader && (probe.IsCompleted || clock.Elapsed >= ResponseTime))
            {
                port.ReleaseReader();
                waits--;
            }
            else if (probe.IsCompleted)
            {
                return await probe;
            }
            else if (requests == 2 && stallAfterSecondRequest > TimeSpan.Zero)
            {
                clock.Advance(stallAfterSecondRequest);
                stallAfterSecondRequest = default;
            }
            else
            {
                clock.PassLastWait();
            }
        }
    }

    /// <summary>A clock that stands still until the test lets the wait that began last pass.</summary>
    private sealed class SteppedClock : FakeTimeProvider
    {
        private readonly DateTimeOffset _startedAt;
        private TimeSpan _lastWait;
        private int _waits;

        public SteppedClock() => _startedAt = GetUtcNow();

        public TimeSpan Elapsed => GetUtcNow() - _startedAt;

        public int Waits => Volatile.Read(ref _waits);

        public void PassLastWait() => Advance(_lastWait);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _lastWait = dueTime;
            Interlocked.Increment(ref _waits);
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
        private volatile bool _isHoldingReader;
        private int _answersGiven;
        private int _answersRead;

        public bool Streaming { get; init; }

        public int MaxBytesPerRead { get; init; } = int.MaxValue;

        /// <summary>Keeps the first read that has the identification from returning.</summary>
        public bool HoldsReaderWithTheIdentification { get; init; }

        public bool IsHoldingReader => _isHoldingReader;

        public string[] Commands => _commands.ToArray();

        /// <summary>
        /// How many commands the host has dealt with the answer to, silence included. It reads
        /// again only after it has handled what it read before.
        /// </summary>
        public int AnswersRead => Volatile.Read(ref _answersRead);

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
