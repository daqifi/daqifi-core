using System.Collections.Concurrent;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Google.Protobuf;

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

        var status = await SerialDeviceFinder.RequestDeviceStatusAsync(port, CancellationToken.None);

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

        var status = await SerialDeviceFinder.RequestDeviceStatusAsync(port, CancellationToken.None);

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

        var status = await SerialDeviceFinder.RequestDeviceStatusAsync(port, CancellationToken.None);

        Assert.Equal(Serial, status?.DeviceSn);
    }

    [Fact]
    public async Task IdleBoard_IsAskedForItsStatusOnly()
    {
        using var port = new ScriptedPort(command => command == "SYSTem:SYSInfoPB?" ? Status() : Text(Identification));

        var status = await SerialDeviceFinder.RequestDeviceStatusAsync(port, CancellationToken.None);

        Assert.Equal("3.10.0", status?.DeviceFwRev);
        Assert.DoesNotContain("*IDN?", port.Commands);
    }

    [Fact]
    public async Task StatusInTheSameReadAsTheIdentification_IsPreferred()
    {
        using var port = new ScriptedPort(command =>
            command == "*IDN?" ? [.. Text(Identification), .. Status()] : null);

        var status = await SerialDeviceFinder.RequestDeviceStatusAsync(port, CancellationToken.None);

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

        Assert.Null(await SerialDeviceFinder.RequestDeviceStatusAsync(port, CancellationToken.None));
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

        public bool Streaming { get; init; }

        public int MaxBytesPerRead { get; init; } = int.MaxValue;

        public string[] Commands => _commands.ToArray();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_current.Length == 0)
            {
                if (_toHost.TryTake(out var next, 10))
                {
                    _current = next;
                }
                else if (Streaming)
                {
                    var frame = new DaqifiOutMessage { MsgTimeStamp = 1 };
                    frame.AnalogInData.Add(1234);
                    _current = Delimited(frame);
                }
                else
                {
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
