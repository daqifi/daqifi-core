using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Internal;
using Google.Protobuf;
using System.Text;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// Framing tests built from fixtures shaped like raw bytes captured off an Nq1 running
/// firmware 3.7.2 over USB CDC (issue #268). Each fixture reproduces the frame sizes and
/// framing the real capture had, and the byte counts asserted below are the measured ones.
/// </summary>
public class DeviceWireParserBenchCaptureTests
{
    private static byte[] Delimited(DaqifiOutMessage message)
    {
        using var stream = new MemoryStream();
        message.WriteDelimitedTo(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// A SYSTem:SYSInfoPB? reply: device identity, network configuration and per-channel
    /// calibration. Sized and populated so the delimited frame matches the capture: a
    /// two-byte "C8 04" varint prefix plus a 584-byte body.
    /// </summary>
    internal static DaqifiOutMessage BuildStatusMessage()
    {
        var status = new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            DeviceHwRev = "1.0",
            DeviceFwRev = "3.7.2",
            DeviceSn = 1234567,
            DevicePort = 9760,
            MacAddr = ByteString.CopyFrom(new byte[] { 0x00, 0x1E, 0xC0, 0x11, 0x22, 0x33 }),
            IpAddr = ByteString.CopyFrom(new byte[] { 192, 168, 1, 42 }),
            NetMask = ByteString.CopyFrom(new byte[] { 255, 255, 255, 0 }),
            Gateway = ByteString.CopyFrom(new byte[] { 192, 168, 1, 1 }),
            HostName = "DAQiFi",
            Ssid = "bench-n",
            SsidStrength = 72,
            WifiSecurityMode = 3,
            WifiInfMode = 1,
            TimestampFreq = 50000,
            AnalogInPortNum = 16,
            AnalogInPortNumPriv = 2,
            AnalogInPortType = ByteString.CopyFrom(new byte[] { 0x00, 0x00 }),
            AnalogInPortRse = ByteString.CopyFrom(new byte[] { 0xFF, 0xFF }),
            AnalogInPortEnabled = ByteString.CopyFrom(new byte[] { 0x01, 0x00 }),
            AnalogInRes = 16,
            AnalogInResPriv = 12,
            DigitalPortNum = 16,
            DigitalPortType = ByteString.CopyFrom(new byte[] { 0x00, 0x00 }),
            DigitalPortDir = ByteString.CopyFrom(new byte[] { 0x00, 0x00 }),
            AnalogOutPortNum = 0,
            AnalogOutRes = 12,
            IpAddrV6 = ByteString.CopyFrom(new byte[] { 0xFE, 0x80, 0, 0, 0, 0, 0, 0, 0x02, 0x1E, 0xC0, 0xFF, 0xFE, 0x11, 0x22, 0x33 }),
            GatewayV6 = ByteString.CopyFrom(new byte[] { 0xFE, 0x80, 0, 0, 0, 0, 0, 0, 0x02, 0x1E, 0xC0, 0xFF, 0xFE, 0x11, 0x22, 0x01 }),
            PrimaryDnsV6 = ByteString.CopyFrom(new byte[] { 0xFE, 0x80, 0, 0, 0, 0, 0, 0, 0x02, 0x1E, 0xC0, 0xFF, 0xFE, 0x11, 0x22, 0x02 }),
            SecondaryDnsV6 = ByteString.CopyFrom(new byte[] { 0xFE, 0x80, 0, 0, 0, 0, 0, 0, 0x02, 0x1E, 0xC0, 0xFF, 0xFE, 0x11, 0x22, 0x03 }),
            Eui64 = ByteString.CopyFrom(new byte[] { 0x02, 0x1E, 0xC0, 0xFF, 0xFE, 0x11, 0x22, 0x33 }),
            SubPreLengthV6 = ByteString.CopyFrom(new byte[] { 64 }),
            PwrStatus = 3,
            BattStatus = 92,
            TempStatus = 31,
            DeviceStatus = 1,
        };

        for (var channel = 0; channel < 16; channel++)
        {
            status.AnalogInCalM.Add(1.0f);
            status.AnalogInCalB.Add(0.0f);
            status.AnalogInIntScaleM.Add(10.0f);
            status.AnalogInPortAvRange.Add(10.0f);
        }

        // Private-channel calibration. The counts are what bring the encoded body to the
        // captured 584 bytes at the captured printable/null mix.
        for (var i = 0; i < 4; i++)
        {
            status.AnalogInPortAvRangePriv.Add(0.0f);
        }

        for (var i = 0; i < 15; i++)
        {
            status.AnalogInCalMPriv.Add(1.0f);
        }

        return status;
    }

    /// <summary>
    /// The status reply exactly as it comes off the wire: the length-delimited protobuf
    /// frame followed by the ASCII CRLF the device appends to its binary reply.
    /// </summary>
    private static byte[] BuildStatusReplyCapture() =>
        Delimited(BuildStatusMessage()).Concat(Encoding.ASCII.GetBytes("\r\n")).ToArray();

    /// <summary>
    /// A stream of one analog channel at 10 Hz: 10-byte frames whose every byte is either
    /// a varint continuation byte or a small value, so the buffer contains no null bytes
    /// and no printable ASCII whatsoever.
    /// </summary>
    private static byte[] BuildSingleChannelStreamCapture()
    {
        var capture = new List<byte>();
        for (uint sample = 0; sample < 15; sample++)
        {
            var frame = new DaqifiOutMessage { MsgTimeStamp = 100_000u + sample * 5_000u };
            frame.AnalogInData.Add(20_000 + (int)sample * 37);
            capture.AddRange(Delimited(frame));
        }

        return capture.ToArray();
    }

    /// <summary>
    /// A stream of four analog channels at 100 Hz over ~3 s: 11-byte frames in which
    /// channels resting near zero encode as null bytes, giving the capture's 16.6% null
    /// and 8.3% printable mix.
    /// </summary>
    private static byte[] BuildFourChannelStreamCapture()
    {
        var capture = new List<byte>();
        for (uint sample = 0; sample < 260; sample++)
        {
            var frame = new DaqifiOutMessage { MsgTimeStamp = 600_000u + sample * 500u };
            frame.AnalogInData.Add(0);
            frame.AnalogInData.Add(1 + (int)(sample % 3));
            frame.AnalogInData.Add(sample % 6 == 0 ? 2 : 0);
            frame.AnalogInData.Add(-1 - (int)(sample % 2));
            capture.AddRange(Delimited(frame));
        }

        return capture.ToArray();
    }

    private static List<DaqifiOutMessage> ParseFrames(byte[] capture, out int consumedBytes) =>
        new DeviceWireParser().ParseMessages(capture, out consumedBytes)
            .Select(m => Assert.IsType<DaqifiOutMessage>(m.Data.Frame))
            .ToList();

    [Fact]
    public void StatusReplyCapture_TerminatedWithCrlf_ComesOutWhole()
    {
        // The device terminates its *binary* SYSTem:SYSInfoPB? reply with an ASCII CRLF.
        var capture = BuildStatusReplyCapture();

        // 2-byte varint prefix + 584-byte body + CRLF, as captured.
        Assert.Equal(588, capture.Length);
        Assert.Equal(new byte[] { 0xC8, 0x04 }, capture.Take(2));
        Assert.Equal(new byte[] { 0x0D, 0x0A }, capture.Skip(586));

        var frames = ParseFrames(capture, out var consumedBytes);

        Assert.Equal(BuildStatusMessage(), Assert.Single(frames));

        // The frame is consumed, and so is the CRLF that ends it: left for the next read, it
        // was taken for a frame length when stream frames followed it (#1080).
        Assert.Equal(588, consumedBytes);
    }

    [Fact]
    public void SingleChannelStreamCapture_FramesEverySample()
    {
        var capture = BuildSingleChannelStreamCapture();
        Assert.Equal(150, capture.Length);

        var frames = ParseFrames(capture, out var consumedBytes);

        Assert.Equal(150, consumedBytes);
        Assert.Equal(
            Enumerable.Range(0, 15).Select(i => 100_000u + (uint)i * 5_000u),
            frames.Select(f => f.MsgTimeStamp));
    }

    [Fact]
    public void FourChannelStreamCapture_FramesEverySample()
    {
        var capture = BuildFourChannelStreamCapture();
        Assert.Equal(11 * 260, capture.Length);

        var frames = ParseFrames(capture, out var consumedBytes);

        Assert.Equal(capture.Length, consumedBytes);
        Assert.Equal(260, frames.Count);
        Assert.All(frames, f => Assert.Equal(4, f.AnalogInData.Count));
    }

    [Fact]
    public void EchoedCommandAheadOfStatusFrame_IsSkipped()
    {
        // With echo on, the device puts the ASCII command in front of its binary reply and
        // a "DAQIFI>" prompt behind it.
        var capture = Encoding.ASCII.GetBytes("SYSTem:SYSInfoPB?\r\n")
            .Concat(BuildStatusReplyCapture())
            .Concat(Encoding.ASCII.GetBytes("DAQIFI>"))
            .ToArray();

        var frames = ParseFrames(capture, out _);

        Assert.Equal(BuildStatusMessage(), Assert.Single(frames));
    }

    [Theory]
    [InlineData(
        "HeapTotal=75000\r\nHeapFree=7544\r\nStackTotal=8192\r\nStackFree=6120\r\n",
        "HeapTotal=75000", "HeapFree=7544", "StackTotal=8192", "StackFree=6120")] // SYSTem:INFO? style
    [InlineData("**ERROR: -113, \"Undefined header\"\r\n", "**ERROR: -113, \"Undefined header\"")]
    [InlineData("0\r\n", "0")]                               // SYSTem:STReam:FORmat?
    [InlineData("0,\"No error\"\r\n", "0,\"No error\"")]     // drained error queue
    public void ScpiReplyCapture_WithACapture_ComesOutAsItsLines(string reply, params string[] expected)
    {
        var parser = new DeviceWireParser { Capture = new TextReplyCapture(_ => { }) };
        var capture = Encoding.ASCII.GetBytes(reply);

        var lines = parser.ParseMessages(capture, out var consumedBytes).Select(m => m.Data.Line).ToList();

        Assert.Equal(expected, lines);
        Assert.Equal(capture.Length, consumedBytes);
    }
}
