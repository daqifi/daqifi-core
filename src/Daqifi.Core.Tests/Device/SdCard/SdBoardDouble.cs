using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Google.Protobuf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// A board, as its SD state looks from the other end of the link, by the rules of firmware 3.9.1:
/// with <c>SD:ENAble</c> at 1, each start that is not a WiFi one empties the file <c>SD:FILE</c>
/// names and writes to it, and while a file is being sent <c>SD:ENAble 0</c> and a start are refused.
/// </summary>
internal sealed class SdBoardDouble : Stream, IStreamTransport
{
    /// <summary>What the last recording on the card holds.</summary>
    public const string Recording = "the last recording";

    /// <summary>What it holds once a stream start has written over it.</summary>
    public const string NewLog = "(written by a stream start)";

    /// <summary>How long a test waits for something that has to happen.</summary>
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private readonly List<string> _commands = [];
    private readonly Queue<byte> _toHost = new();
    private bool _sendingFile;
    private uint _timestamp;

    public string Card { get; set; } = Recording;
    public bool SdEnabled { get; set; }
    public bool LanEnabled { get; private set; } = true;
    public bool IsStreaming { get; set; }
    public StreamInterface Interface { get; set; } = StreamInterface.Usb;

    /// <summary>Whether the board answers when it is asked for its SD state.</summary>
    public bool AnswersSdState { get; set; } = true;

    /// <summary>Whether the file ends right after the next refusal, ahead of the next command.</summary>
    public bool EndsFileAfterRefusal { get; set; }

    /// <summary>How many commands the board has refused because it was sending a file.</summary>
    public int Refusals { get; private set; }

    public int UnreadBytes
    {
        get
        {
            lock (_gate)
            {
                return _toHost.Count;
            }
        }
    }

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_gate)
            {
                return _commands.ToList();
            }
        }
    }

    public async Task Received(string command, int times = 1)
    {
        var deadline = Environment.TickCount64 + (long)Bound.TotalMilliseconds;
        while (Commands.Count(sent => sent.StartsWith(command, StringComparison.Ordinal)) < times)
        {
            Assert.True(Environment.TickCount64 < deadline,
                $"The board did not get '{command}' {times} time(s): {string.Join(" | ", Commands)}");
            await Task.Delay(5);
        }
    }

    public void SendFileBytes(int count) => Send(new string('x', count));

    /// <summary>
    /// Sends samples of <paramref name="value"/> on the first analog input. A log file and a live
    /// stream hold the same frames.
    /// </summary>
    public void SendSamples(int value, int count)
    {
        for (var sample = 0; sample < count; sample++)
        {
            var frame = new DaqifiOutMessage { MsgTimeStamp = _timestamp += 500_000 };
            frame.AnalogInData.Add(value);
            Send(frame);
        }
    }

    public void EndFile(bool withMarker = true)
    {
        lock (_gate)
        {
            _sendingFile = false;
            if (withMarker)
            {
                Send("__END_OF_FILE__");
            }
        }
    }

    private void Send(DaqifiOutMessage message)
    {
        using var frame = new MemoryStream();
        message.WriteDelimitedTo(frame);
        Send(frame.ToArray());
    }

    private void Send(string text) => Send(Encoding.ASCII.GetBytes(text));

    private void Send(byte[] bytes)
    {
        lock (_gate)
        {
            foreach (var value in bytes)
            {
                _toHost.Enqueue(value);
            }

            Monitor.PulseAll(_gate);
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var text = Encoding.ASCII.GetString(buffer, offset, count);
        lock (_gate)
        {
            foreach (var command in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                Execute(command);
                _commands.Add(command);
            }
        }
    }

    private void Execute(string command)
    {
        var argument = command.Split(' ').Last();
        if (_sendingFile
            && (command == "SYSTem:STORage:SD:ENAble 0"
                || command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal)))
        {
            Refusals++;
            if (EndsFileAfterRefusal)
            {
                EndFile();
            }

            return;
        }

        if (command.StartsWith("SYSTem:STORage:SD:ENAble ", StringComparison.Ordinal))
        {
            SdEnabled = argument == "1";
            if (!SdEnabled && Interface is StreamInterface.SdCard or StreamInterface.All)
            {
                Interface = StreamInterface.Usb;
            }
        }
        else if (command.StartsWith("SYSTem:COMMunicate:LAN:ENAbled ", StringComparison.Ordinal))
        {
            LanEnabled = argument == "1";
        }
        else if (command.StartsWith("SYSTem:STReam:INTerface ", StringComparison.Ordinal))
        {
            Interface = (StreamInterface)int.Parse(argument, System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (command.StartsWith("SYSTem:STORage:SD:GET", StringComparison.Ordinal))
        {
            _sendingFile = true;
        }
        else if (command.StartsWith("SYSTem:StopStreamData", StringComparison.Ordinal))
        {
            IsStreaming = false;
        }
        else if (command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
        {
            IsStreaming = true;
            if (SdEnabled && Interface != StreamInterface.Wifi)
            {
                Card = NewLog;
            }
        }
        else if (command == "SYSTem:ERRor?")
        {
            Send("0,\"No error\"\r\n");
        }
        else if (command == "SYSTem:STORage:SD:ENAble?" && AnswersSdState)
        {
            Send(SdEnabled ? "1\r\n" : "0\r\n");
        }
        else if (command == "SYSTem:StreamData?")
        {
            Send(IsStreaming ? "1\r\n" : "0\r\n");
        }
        else if (command == "SYSTem:SYSInfoPB?")
        {
            Send(Status());
        }
    }

    // A firmware that Core does not ask for a capability document.
    private static DaqifiOutMessage Status() => new()
    {
        DevicePn = "Nq1",
        DeviceSn = 1234,
        DeviceFwRev = "3.4.4",
        AnalogInPortNum = 2,
        DigitalPortNum = 2,
    };

    public override bool CanTimeout => true;
    public override int ReadTimeout { get; set; } = 50;

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            if (_toHost.Count == 0)
            {
                Monitor.Wait(_gate, ReadTimeout);
            }

            var read = 0;
            while (read < count && _toHost.TryDequeue(out var value))
            {
                buffer[offset + read++] = value;
            }

            return read;
        }
    }

    // As .NET's serial stream outside Windows: the token is not looked at during a read, and a
    // read that times out returns nothing.
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<int>(cancellationToken)
            : Task.Run(() => Read(buffer, offset, count), CancellationToken.None);

    /// <summary>A device on this board, connected and initialized. Forgets the commands of that.</summary>
    public async Task<SdBoardDevice> ConnectInitializedDeviceAsync()
    {
        var device = ConnectDevice();
        await device.InitializeAsync().WaitAsync(Bound);
        lock (_gate)
        {
            _commands.Clear();
        }

        return device;
    }

    /// <summary>A device on this board, connected but not initialized.</summary>
    public SdBoardDevice ConnectDevice()
    {
        var device = new SdBoardDevice(this);
        device.Connect();
        device.SampleRateHz = 100;
        return device;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public bool IsUsbConnection { get; init; } = true;
    public Stream Stream => this;
    public bool IsConnected { get; private set; }
    public string ConnectionInfo => "Board double";
    public event EventHandler<TransportStatusEventArgs>? StatusChanged;

    public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
    {
        IsConnected = true;
        StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        Drop();
        return Task.CompletedTask;
    }

    public void Drop()
    {
        IsConnected = false;
        StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
    }
}

/// <summary>A device on an <see cref="SdBoardDouble"/>.</summary>
internal sealed class SdBoardDevice(SdBoardDouble board) : DaqifiStreamingDevice("Board", board)
{
    internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

    internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
        => Task.FromResult<IReadOnlyList<string>>(["-1"]);
}
