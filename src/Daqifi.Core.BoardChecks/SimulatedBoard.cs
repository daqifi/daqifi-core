using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Google.Protobuf;

namespace Daqifi.Core.BoardChecks;

/// <summary>
/// A Nyquist 1 in software on a TCP port of this computer, to try the checks and the nightly run without a board. It
/// knows the commands that the checks need, has an SD card with a recording of somebody, <c>nightly.bin</c>, and has DIO0 wired to AI0 and DIO3 to DIO4.
/// </summary>
/// <remarks>
/// Faults: <c>lose</c> leaves out one frame of a thousand, <c>slow</c> waits before each answer, <c>cut-wire</c> has no
/// wires, and <c>deaf</c> stops to answer when a stream of 16 inputs starts, until it gets <c>SYSTem:REBoot</c>.
/// </remarks>
internal sealed class SimulatedBoard(string? fault)
{
    public const string Identity = "DAQiFi,Nq1,0000000000003039,3.10.1";
    private const uint ClockHz = 50_000_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, MemoryStream> _card = new() { ["nightly.bin"] = new MemoryStream("a recording of somebody"u8.ToArray()) };
    private Stream? _link;
    private Stopwatch? _stream;
    private int _rateHz;
    private long _sent;
    private uint _startedAt;
    private uint _inputs;
    private uint _outputs;
    private uint _levels;
    private bool _hasDigital;
    private bool _isDeaf;
    private bool _cardIsOn;
    private string _interface = "1";
    private string _logName = "";

    public static async Task ServeAsync(int port, string? fault)
    {
        if (fault is not (null or "lose" or "slow" or "deaf" or "cut-wire"))
        {
            throw new ArgumentException($"there is no fault '{fault}'");
        }

        var board = new SimulatedBoard(fault);
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"a simulated board is at 127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        await using var sending = new Timer(_ => board.SendDue(), null, 5, 5);
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync();
            client.NoDelay = true;
            try
            {
                await board.TalkAsync(client.GetStream());
            }
            catch (IOException)
            {
                // The other side is gone. A board on USB streams on, and so does this one.
            }
        }
    }

    private async Task TalkAsync(NetworkStream link)
    {
        lock (_gate)
        {
            _link = link;
        }

        using var lines = new StreamReader(link, Encoding.ASCII, leaveOpen: true);
        while (await lines.ReadLineAsync() is { } line)
        {
            if (fault == "slow" && line.Contains('?'))
            {
                await Task.Delay(200);
            }

            lock (_gate)
            {
                // Several commands can be in one line, and their answers then are too.
                var answers = line.Trim().Split(";:").Select(Answer).ToArray();
                if (!_isDeaf && answers.Any(a => a is not null))
                {
                    Send(Encoding.ASCII.GetBytes(string.Join(';', answers.Where(a => a is not null)) + "\r\n"));
                }
            }
        }
    }

    private string? Answer(string command)
    {
        var parts = command.Split(' ', 2);
        var value = parts.Length == 2 ? parts[1] : "";
        switch (parts[0].TrimStart(':').ToUpperInvariant())
        {
            case "*IDN?": return Identity;
            case "SYSTEM:ERROR?": return "0,\"No error\"";
            case "SYSTEM:ERROR:COUNT?": return "0";
            case "SYSTEM:ECHO?": return "-1";
            case "SYSTEM:POWER:STATE?": return "1";
            case "SYSTEM:STREAMDATA?" or "SYST:STREAMDATA?": return _stream is null ? "0" : "1";
            case "SYSTEM:STREAM:INTERFACE?" or "SYST:STR:INT?": return _interface;
            case "SYSTEM:STORAGE:SD:ENABLE?" or "SYST:STOR:SD:ENA?": return _cardIsOn ? "1" : "0";
            case "SYSTEM:COMMUNICATE:LAN:ADDRESS?": return "127.0.0.1";
            case "SYSTEM:STORAGE:SD:SPACE?": return "1000000000,2000000000";
            case "SYSTEM:SYSINFOPB?": Send(Framed(Status())); return null;
            case "CONFIGURE:CAPABILITIES:APIVERSION?": return "1";
            case "CONFIGURE:CAPABILITIES:JSON?":
                // As on firmware 3.10.0: 7,719 Hz with one input, and 3,519 Hz with all.
                var most = _inputs == 0 ? 0 : 3519 + (16 - BitOperations.PopCount(_inputs)) * 280;
                return "{\"schema_version\":1,\"streaming\":{\"current_max_rate_hz\":" + most + "}}";
            case "SYSTEM:STREAM:INTERFACE": _interface = value; return null;
            case "SYSTEM:STORAGE:SD:ENABLE": _cardIsOn = value == "1"; return null;
            case "SYSTEM:STORAGE:SD:FILE": _logName = FileName(value); return null;
            case "SYSTEM:STORAGE:SD:DELETE": _card.Remove(FileName(value)); return null;
            case "SYSTEM:STORAGE:SD:LIST?":
                return string.Concat(_card.Select(f => $"Daqifi/{f.Key} {f.Value.Length}\r\n")) + "__END_OF_LIST__ OK";
            case "SYSTEM:STORAGE:SD:GET":
                Send(_card.TryGetValue(FileName(value), out var file) ? file.ToArray() : []);
                Send("__END_OF_FILE__"u8.ToArray());
                return null;
            case "ENABLE:VOLTAGE:DC": _inputs = uint.Parse(value, CultureInfo.InvariantCulture); return null;
            case "DIO:PORT:ENABLE": _hasDigital = value == "1"; return null;
            case "DIO:PORT:DIRECTION": Set(ref _outputs, value); return null;
            case "DIO:PORT:DIRECTION?": return _outputs.ToString(CultureInfo.InvariantCulture);
            case "DIO:PORT:STATE": Set(ref _levels, value); return null;
            case "SYSTEM:STARTSTREAMDATA":
                _rateHz = int.Parse(value, CultureInfo.InvariantCulture);
                _sent = 0;
                _stream = Stopwatch.StartNew();
                _startedAt = unchecked((uint)(Stopwatch.GetTimestamp() / (Stopwatch.Frequency / (double)ClockHz)));
                _isDeaf = fault == "deaf" && _inputs == 0xFFFF;
                if (_cardIsOn)
                {
                    _card[_logName] = new MemoryStream();
                    Status().WriteDelimitedTo(_card[_logName]);
                }

                return null;
            case "SYSTEM:STOPSTREAMDATA" when !_isDeaf: _stream = null; return null;
            case "SYSTEM:REBOOT": (_stream, _isDeaf, _cardIsOn, _outputs) = (null, false, false, 0); return null;
            default: return null;
        }
    }

    private void SendDue()
    {
        lock (_gate)
        {
            if (_stream is null)
            {
                return;
            }

            using var frames = new MemoryStream();
            for (var due = (long)(_stream.Elapsed.TotalSeconds * _rateHz); _sent < due; _sent++)
            {
                if (fault != "lose" || _sent % 1000 != 999)
                {
                    Frame(unchecked(_startedAt + (uint)(_sent * (ClockHz / _rateHz)))).WriteDelimitedTo(frames);
                }
            }

            if (_cardIsOn)
            {
                _card[_logName].Write(frames.ToArray());
            }
            else if (!_isDeaf && frames.Length > 0)
            {
                Send(frames.ToArray());
            }
        }
    }

    private DaqifiOutMessage Frame(uint clock)
    {
        var levels = _levels & _outputs;
        if (fault != "cut-wire")
        {
            levels |= (levels >> 3 & 1) << 4;
        }

        var frame = new DaqifiOutMessage { MsgTimeStamp = clock };
        for (var input = 0; input < 16; input++)
        {
            if ((_inputs >> input & 1) != 0)
            {
                // 3.3 V of 5 V on the wire, and 0 V on everything else.
                frame.AnalogInData.Add(input == 0 && fault != "cut-wire" && (levels & 1) != 0 ? 2703 : 0);
            }
        }

        if (_hasDigital)
        {
            frame.DigitalData = ByteString.CopyFrom((byte)levels, (byte)(levels >> 8));
        }

        return frame;
    }

    private static DaqifiOutMessage Status()
    {
        var status = new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            DeviceFwRev = "3.10.1",
            DeviceSn = 0x3039,
            TimestampFreq = ClockHz,
            AnalogInPortNum = 16,
            AnalogInRes = 4095,
            DigitalPortNum = 16,
        };
        status.AnalogInCalM.AddRange(Enumerable.Repeat(1f, 16));
        status.AnalogInCalB.AddRange(Enumerable.Repeat(0f, 16));
        status.AnalogInPortRange.AddRange(Enumerable.Repeat(5f, 16));
        status.AnalogInIntScaleM.AddRange(Enumerable.Repeat(1f, 16));
        return status;
    }

    private static string FileName(string value) => value.Split(',')[0].Trim('"').Split('/')[^1];

    private static void Set(ref uint lines, string value)
    {
        if (value.Split(',') is [var line, var on] && int.TryParse(line, out var number))
        {
            lines = on.Trim() == "1" ? lines | 1u << number : lines & ~(1u << number);
        }
    }

    private static byte[] Framed(DaqifiOutMessage message)
    {
        using var bytes = new MemoryStream();
        message.WriteDelimitedTo(bytes);
        return bytes.ToArray();
    }

    private void Send(byte[] bytes)
    {
        try
        {
            _link?.Write(bytes);
        }
        catch (IOException)
        {
            _link = null;
        }
        catch (ObjectDisposedException)
        {
            _link = null;
        }
    }
}
