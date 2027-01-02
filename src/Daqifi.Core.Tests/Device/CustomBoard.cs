using Daqifi.Core.Communication.Messages;
using Google.Protobuf;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A board that DAQiFi built for one customer, in software on a TCP port of this computer. It is not a
/// Nyquist and differs from all of them, and says so itself, as ADR 0004 asks.
/// </summary>
/// <remarks>
/// 20 analog inputs, two kinds of converter, a pressure sensor behind AI19, 8 digital pins of which 1 and
/// 2 do PWM, two analog outputs, and no SD card.
/// </remarks>
internal sealed class CustomBoard : IAsyncDisposable
{
    public const string PartNumber = "PumpRig1";

    /// <summary>The one code count in the status: the finer converter's.</summary>
    private const int FineCounts = 1 << 24;
    private const int CoarseCounts = 1 << 12;
    private const int InputCount = 20;
    private const int CoarseInput = 0;
    private const int PressureInput = 19;
    private const int PinCount = 8;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _disposing = new();
    private readonly List<string> _commands = [];
    private readonly Task _serving;
    private uint _enabled;

    private readonly string _document;
    private readonly int _pinCount;

    /// <param name="pwmPins">The pins that do PWM, or <c>null</c> for 1 and 2.</param>
    /// <param name="pinCount">The number of digital pins.</param>
    public CustomBoard(int[]? pwmPins = null, int pinCount = PinCount)
    {
        _pinCount = pinCount;
        _document = DocumentWith(pwmPins ?? [1, 2], pinCount);
        _listener.Start();
        _serving = ServeAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_commands)
            {
                return _commands.ToList();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _disposing.CancelAsync();
        _listener.Stop();
        await _serving;
        _disposing.Dispose();
    }

    private async Task ServeAsync()
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync(_disposing.Token);
            var link = client.GetStream();
            using var reader = new StreamReader(link, Encoding.ASCII);
            while (await reader.ReadLineAsync(_disposing.Token) is { } line)
            {
                var command = line.Trim();
                lock (_commands)
                {
                    _commands.Add(command);
                }

                if (Reply(command) is { } reply)
                {
                    await link.WriteAsync(reply, _disposing.Token);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The test is over, or it closed the connection.
        }
    }

    private byte[]? Reply(string command)
    {
        var parts = command.Split(' ', 2);
        switch (parts[0])
        {
            case "SYSTem:SYSInfoPB?":
                return Framed(Status());
            case "ENAble:VOLTage:DC":
                _enabled = uint.Parse(parts[1], CultureInfo.InvariantCulture);
                return null;
            case "SYSTem:StartStreamData":
                return Enumerable.Range(0, 20).SelectMany(frame => Framed(Frame((uint)frame))).ToArray();
            default:
                var text = command switch
                {
                    "*IDN?" => $"DAQiFi,{PartNumber},000000000000004D,3.10.1",
                    "SYSTem:StreamData?" => "0",
                    "SYSTem:ECHO?" => "-1",
                    "SYSTem:ERRor?" => "0,\"No error\"",
                    "CONFigure:CAPabilities:APIVersion?" => "2",
                    "CONFigure:CAPabilities:JSON?" => _document,
                    "SYSTem:STReam:START?" => "100",
                    _ when command.StartsWith("PWM:CHannel:ENable? ", StringComparison.Ordinal) => "0",
                    _ => null,
                };
                return text is null ? null : Encoding.ASCII.GetBytes(text + "\r\n");
        }
    }

    private static byte[] Framed(DaqifiOutMessage message)
    {
        using var bytes = new MemoryStream();
        message.WriteDelimitedTo(bytes);
        return bytes.ToArray();
    }

    private DaqifiOutMessage Status()
    {
        var status = new DaqifiOutMessage
        {
            DevicePn = PartNumber,
            DeviceSn = 77,
            DeviceFwRev = "3.10.1",
            DeviceHwRev = "1.0.0",
            TimestampFreq = 50_000_000,
            AnalogInPortNum = InputCount,
            AnalogInRes = FineCounts,
            DigitalPortNum = (uint)_pinCount,
        };
        for (var input = 0; input < InputCount; input++)
        {
            status.AnalogInCalM.Add(1f);
            status.AnalogInCalB.Add(0f);
            status.AnalogInPortRange.Add(5f);

            // One code count for the whole board: the coarse converter's ratio goes here.
            status.AnalogInIntScaleM.Add(input == CoarseInput ? FineCounts / CoarseCounts : 1f);
        }

        return status;
    }

    /// <summary>2.5 V on every input.</summary>
    private DaqifiOutMessage Frame(uint number)
    {
        var frame = new DaqifiOutMessage { MsgTimeStamp = 1 + (number * 500_000) };
        for (var input = 0; input < InputCount; input++)
        {
            if ((_enabled >> input & 1) != 0)
            {
                frame.AnalogInData.Add((input == CoarseInput ? CoarseCounts : FineCounts) / 2);
            }
        }

        return frame;
    }

    public static string Document { get; } = DocumentWith([1, 2], PinCount);

    private static string DocumentWith(int[] pwmPins, int pinCount) =>
        """{"schema_version":2,"identity":{"vendor":"DAQiFi","model":"Custom","product_name":"Pump rig","variant":"PumpRig1","firmware_rev":"3.10.1"},"channels":["""
        + string.Join(',', Enumerable.Range(0, InputCount).Select(Input)
            .Concat(Enumerable.Range(0, 2).Select(output =>
                $$"""{"id":{{output}},"kind":"analog-output","name":"Valve {{output + 1}}","unit":"V","resolution_bits":12,"ranges":[{"min":0,"max":5}]}"""))
            .Concat(Enumerable.Range(0, pinCount).Select(pin =>
                $$$"""{"id":{{{pin}}},"kind":"digital-io","features":{{{{(pwmPins.Contains(pin) ? "\"pwm\":{\"min_freq_hz\":6,\"max_freq_hz\":50000}" : "")}}}}}""")))
        + """],"streaming":{"sample_rate_range_hz":{"min":1,"max":5000}},"storage":{"sd_supported":false},"transports":{"usb":{"supported":true},"wifi":{"supported":true}}}""";

    private static string Input(int input) =>
        $$"""{"id":{{input}},"kind":"analog-input","signal_type":"voltage","unit":"V","resolution_bits":{{(input == CoarseInput ? 12 : 24)}},"ranges":[{"min":0,"max":5}]{{(input == PressureInput ? ",\"name\":\"Pump pressure\",\"sensor\":{\"quantity\":\"pressure\",\"unit\":\"psi\",\"slope\":25,\"intercept\":-12.5}" : "")}}}""";
}
