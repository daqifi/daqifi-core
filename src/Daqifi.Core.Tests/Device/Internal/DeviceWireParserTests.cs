using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Internal;
using Google.Protobuf;
using System.Text;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// Coverage for the parser behind the device's one reader (issue #900): it must frame protobuf
/// exactly as <see cref="ProtobufMessageParser"/> does, frame reply lines exactly as the separate
/// text reader did, and tag every line with the exchange it was framed for.
/// </summary>
public class DeviceWireParserTests
{
    private static DaqifiOutMessage Status(string pn = "Nq1") => new()
    {
        DevicePn = pn,
        DeviceFwRev = "3.8.0",
        AnalogInPortNum = 16,
        DigitalPortNum = 16,
    };

    private static byte[] Delimited(params DaqifiOutMessage[] messages)
    {
        using var buffer = new MemoryStream();
        foreach (var message in messages)
        {
            message.WriteDelimitedTo(buffer);
        }

        return buffer.ToArray();
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    [Fact]
    public void WithoutACapture_FramesProtobuf()
    {
        var parser = new DeviceWireParser();
        var data = Delimited(Status("A"), Status("B"));

        var messages = parser.ParseMessages(data, out var consumed).Select(m => m.Data).ToList();

        Assert.Equal(data.Length, consumed);
        Assert.Equal(new[] { "A", "B" }, messages.Select(m => m.Frame!.DevicePn));
        Assert.All(messages, m => Assert.Null(m.Line));
        Assert.All(messages, m => Assert.Null(m.Capture));
    }

    [Theory]
    [InlineData(16, 0, false, 0x18)] // original unconnected board
    [InlineData(16, 8, false, 0x20)] // would add an analog timestamp offset
    [InlineData(16, 16, false, 0x28)]
    [InlineData(8, 0, false, 0x10)] // would add a ninth count
    [InlineData(16, 4, false, 0x1C)] // invalid tag
    [InlineData(1, 0, false, 0x08)] // would overwrite the timestamp
    [InlineData(1, 1, false, 0x0A)]
    [InlineData(16, 7, true, 0x28)]
    public void TornCounter_LeavesTheNextFrameIntactAtEveryReadBoundary(
        int inputs, int withSignal, bool digital, int length)
    {
        var frame = new DaqifiOutMessage { MsgTimeStamp = 4_014_321_321 + 83 * 11_940 };
        frame.AnalogInData.Add(Enumerable.Range(0, inputs).Select(i => i < withSignal ? 100 : 0));
        if (digital)
        {
            frame.DigitalData = ByteString.CopyFrom(0x80, 0x01);
            frame.DigitalPortDir = ByteString.CopyFrom(0xFF, 0x00);
        }

        var original = Delimited(frame);
        var next = frame.Clone();
        next.MsgTimeStamp = length == 8 ? 4_000_000u : frame.MsgTimeStamp + 11_940;
        Assert.Equal(length, next.CalculateSize());
        var data = Concat(original[..2], original[4..], Delimited(next));

        for (var split = 1; split < data.Length; split++)
        {
            var parser = new DeviceWireParser();
            var first = parser.ParseMessages(data[..split], out var consumed);
            var last = parser.ParseMessages(data[consumed..], out var remaining);
            Assert.Collection(first.Concat(last),
                m => Assert.Equal(inputs, Assert.IsType<WireMessage.TornFrame>(m.Data).AnalogCount),
                m => Assert.Equal(next, m.Data.Frame));
            Assert.Equal(data.Length, consumed + remaining);
        }
    }

    [Fact]
    public void TornCounter_RecoversAllSingleByteVarintTags()
    {
        var torn = Convert.FromHexString("1008D3FA0E12080000000000000000");
        for (var length = 8; length < 128; length += 8)
        {
            var next = new DaqifiOutMessage { MsgTimeStamp = 4_000_000 };
            next.AnalogInData.Add(new int[length - 7]);
            Assert.Equal(length, next.CalculateSize());

            var data = Concat(torn, Delimited(next));
            var messages = new DeviceWireParser().ParseMessages(data, out var consumed);
            Assert.Collection(messages,
                m => Assert.Equal(8, Assert.IsType<WireMessage.TornFrame>(m.Data).AnalogCount),
                m => Assert.Equal(next, m.Data.Frame));
            Assert.Equal(data.Length, consumed);
        }
    }

    [Theory]
    [InlineData("06080112021008")]
    [InlineData("06080112022008")]
    [InlineData("0A0801120200002A022808")] // inside digital data
    [InlineData("06080112021808")] // the last two analog counts
    [InlineData("0B080112021808D23E021808")] // inside an unknown length-delimited field
    [InlineData("0B0801120200001D00001808")] // unpacked float
    [InlineData("0C0801120200001A0400001808")] // packed float
    public void HeaderBytesInsideAField_AreData(string hex)
    {
        var data = Convert.FromHexString(hex);
        var expected = DaqifiOutMessage.Parser.ParseFrom(data[1..]);
        var messages = new DeviceWireParser().ParseMessages(data, out var consumed);
        Assert.Equal(expected, Assert.Single(messages).Data.Frame);
        Assert.Equal(data.Length, consumed);
    }

    // Firmware up to 3.9.1 writes the error line of a refused command into a running stream, and
    // every version can write one just before a stream starts. A letter near the end of the line
    // then read as the length of a frame that took the start of the real ones with it.
    [Theory]
    [InlineData("**ERROR: -222, \"Data out of range\"\r\n", 0)]
    [InlineData("**ERROR: -222, \"Data out of range\"\r\n", 3)]
    [InlineData("**ERROR: -221, \"Settings conflict\"\r\n", 0)]
    [InlineData("**ERROR: -221, \"Settings conflict\"\r\n", 3)]
    [InlineData("**ERROR: -200, \"Execution error\"\r\n", 0)]
    [InlineData("**ERROR: -200, \"Execution error\"\r\n", 3)]
    [InlineData("**ERROR: -113, \"Undefined header\"\r\n", 0)]
    [InlineData("**ERROR: -113, \"Undefined header\"\r\n", 3)]
    public void ALineOfTextInAStream_LosesNoFrame(string line, int framesAhead)
    {
        var random = new Random(1);
        var damaged = 0;
        for (var attempt = 0; attempt < 500; attempt++)
        {
            var frames = Enumerable.Range(0, framesAhead + 8).Select(_ => StreamFrame(random, inputs: 16, digital: false)).ToArray();
            var data = Concat(Delimited(frames[..framesAhead]), Ascii(line), Delimited(frames[framesAhead..]));

            var messages = new DeviceWireParser().ParseMessages(data, out var consumed);

            if (consumed != data.Length || !messages.Select(m => m.Data.Frame).SequenceEqual(frames))
            {
                damaged++;
            }
        }

        Assert.Equal(0, damaged);
    }

    [Fact]
    public void ALineOfTextInAStream_LosesNoFrameAtAnyReadBoundary()
    {
        var random = new Random(2);
        var frames = Enumerable.Range(0, 10).Select(_ => StreamFrame(random, inputs: 16, digital: true)).ToArray();
        var data = Concat(Delimited(frames[..2]), Ascii("**ERROR: -222, \"Data out of range\"\r\n"), Delimited(frames[2..]));

        for (var split = 1; split < data.Length; split++)
        {
            var parser = new DeviceWireParser();
            var first = parser.ParseMessages(data[..split], out var consumed);
            var last = parser.ParseMessages(data[consumed..], out var remaining);

            Assert.Equal(frames, first.Concat(last).Select(m => m.Data.Frame));
            Assert.Equal(data.Length, consumed + remaining);
        }
    }

    [Fact]
    public void AFrameWhoseBytesAreMostlyPrintable_IsNotTakenForText()
    {
        // The other side: lengths, counts and digital bytes in the range of letters, CR and LF.
        var random = new Random(3);
        for (var attempt = 0; attempt < 5_000; attempt++)
        {
            var frames = Enumerable.Range(0, 8).Select(i => i == 5
                ? Status("\r\nDAQIFI>\r\n")
                : StreamFrame(random, inputs: random.Next(0, 17), digital: true, printable: true)).ToArray();
            var data = Delimited(frames);

            var messages = new DeviceWireParser().ParseMessages(data, out var consumed);

            Assert.Equal(frames, messages.Select(m => m.Data.Frame));
            Assert.Equal(data.Length, consumed);
        }
    }

    private static DaqifiOutMessage StreamFrame(Random random, int inputs, bool digital, bool printable = false)
    {
        ReadOnlySpan<byte> text = "\r\n !*0AZaz~"u8;
        var frame = new DaqifiOutMessage
        {
            MsgTimeStamp = printable
                ? text[random.Next(text.Length)]
                : (uint)random.NextInt64(1, uint.MaxValue),
        };
        for (var i = 0; i < inputs; i++)
        {
            var value = printable ? text[random.Next(text.Length)] : random.Next(0, 4096);
            frame.AnalogInData.Add(printable ? (value >> 1) ^ -(value & 1) : value); // zigzag
        }

        if (digital)
        {
            frame.DigitalData = printable
                ? ByteString.CopyFrom(text[random.Next(text.Length)], text[random.Next(text.Length)])
                : ByteString.CopyFrom((byte)random.Next(256), (byte)random.Next(256));
        }

        return frame;
    }

    [Theory]
    [InlineData("whole frames")]
    [InlineData("partial trailing frame")]
    [InlineData("leading echo noise")]
    [InlineData("garbage between frames")]
    public void WithoutACapture_FramesExactlyAsTheProtobufParserDoes(string shape)
    {
        // The reader's protobuf framing is ProtobufMessageParser's, step for step: the same
        // consumed count and the same frames on every shape the stream parser's own tests pin,
        // including the #268 echo prefix and a frame split across reads.
        var frames = Delimited(Status("A"), Status("B"));
        var data = shape switch
        {
            "whole frames" => frames,
            "partial trailing frame" => frames[..^5],
            "leading echo noise" => Concat(Ascii("SYSTem:SYSInfoPB?\r\n"), Delimited(Status("A")), Ascii("\r\nDAQIFI>")),
            "garbage between frames" => Concat(Delimited(Status("A")), new byte[] { 0xFF, 0xFF, 0xFF }, Delimited(Status("B"))),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        var expected = new ProtobufMessageParser().ParseMessages(data, out var expectedConsumed).ToList();
        var actual = new DeviceWireParser().ParseMessages(data, out var actualConsumed).ToList();

        Assert.Equal(expectedConsumed, actualConsumed);
        Assert.Equal(
            expected.Select(m => m.Data.ToByteString()),
            actual.Select(m => m.Data.Frame!.ToByteString()));
    }

    [Fact]
    public void WithACapture_FramesLinesTaggedWithThatCapture()
    {
        var capture = new TextReplyCapture(_ => { });
        var parser = new DeviceWireParser { Capture = capture };
        var data = Ascii("DAQiFi,Nq1,7E2815916200E898,01-02\r\n0,\"No error\"\r\n");

        var messages = parser.ParseMessages(data, out var consumed).Select(m => m.Data).ToList();

        Assert.Equal(data.Length, consumed);
        Assert.Equal(new[] { "DAQiFi,Nq1,7E2815916200E898,01-02", "0,\"No error\"" }, messages.Select(m => m.Line));
        Assert.All(messages, m => Assert.Same(capture, m.Capture));
        Assert.All(messages, m => Assert.Null(m.Frame));
    }

    [Fact]
    public void WithACapture_KeepsBareLineFeedRepliesAndBlankLines()
    {
        // The two reply shapes that used to vanish (issue #538): a bare-LF reply, and the lone
        // CRLF an empty SYSTem:LOG? dump consists of. The exchange counts lines to decide that the
        // device answered, so both must come out as lines.
        var parser = new DeviceWireParser { Capture = new TextReplyCapture(_ => { }) };
        var data = Ascii("Log cleared\n\r\n");

        var lines = parser.ParseMessages(data, out var consumed).Select(m => m.Data.Line).ToList();

        Assert.Equal(data.Length, consumed);
        Assert.Equal(new[] { "Log cleared", string.Empty }, lines);
    }

    [Fact]
    public void WithACapture_LeavesAnUnfinishedLineForTheNextRead()
    {
        var parser = new DeviceWireParser { Capture = new TextReplyCapture(_ => { }) };
        var data = Ascii("0,\"No error\"\r\nDAQiFi,Nq1");

        var lines = parser.ParseMessages(data, out var consumed).Select(m => m.Data.Line).ToList();

        Assert.Equal(new[] { "0,\"No error\"" }, lines);
        Assert.Equal("0,\"No error\"\r\n".Length, consumed);
    }

    [Theory]
    [InlineData("0,\"No error\"\r\nDAQiFi,Nq1", 1)]
    [InlineData("{\"schema_version\":2,", 1)]
    [InlineData("0,\"No error\"\r\n", 0)]
    [InlineData("", 0)]
    public void WithACapture_ReportsProgressOnlyWhenALineIsUnfinished(string wire, int expectedReports)
    {
        // Issue #977: the exchange counts whole lines, so the parser is what tells it that the
        // device is still sending one. A read that ends exactly on a line end reports nothing.
        var reports = 0;
        var parser = new DeviceWireParser { Capture = new TextReplyCapture(_ => { }, () => reports++) };

        _ = parser.ParseMessages(Ascii(wire), out _).ToList();

        Assert.Equal(expectedReports, reports);
    }

    [Fact]
    public void Capture_ReportsProgressUntilClosed()
    {
        var reports = 0;
        var capture = new TextReplyCapture(_ => { }, () => reports++);

        capture.ReportLineProgress();
        capture.Close();
        capture.ReportLineProgress();

        Assert.Equal(1, reports);
    }

    [Fact]
    public void ThreeSwitches_FrameEachBufferTheWayTheCaptureInForceSays()
    {
        var capture = new TextReplyCapture(_ => { });
        var parser = new DeviceWireParser();

        var before = parser.ParseMessages(Delimited(Status("A")), out _).Single().Data;
        parser.Capture = capture;
        var during = parser.ParseMessages(Ascii("0,\"No error\"\r\n"), out _).Single().Data;
        parser.Capture = null;
        var after = parser.ParseMessages(Delimited(Status("B")), out _).Single().Data;

        Assert.Equal("A", before.Frame!.DevicePn);
        Assert.Equal("0,\"No error\"", during.Line);
        Assert.Same(capture, during.Capture);
        Assert.Equal("B", after.Frame!.DevicePn);
    }

    [Fact]
    public void SpanAndArrayEntryPoints_Agree()
    {
        var parser = new DeviceWireParser();
        var data = Delimited(Status("A"), Status("B"));

        var fromArray = parser.ParseMessages(data, out var arrayConsumed).Select(m => m.Data.Frame!.DevicePn).ToList();
        var fromSpan = parser.ParseMessages(new ReadOnlySpan<byte>(data), out var spanConsumed).Select(m => m.Data.Frame!.DevicePn).ToList();

        Assert.Equal(arrayConsumed, spanConsumed);
        Assert.Equal(fromArray, fromSpan);
    }

    [Fact]
    public void Capture_DeliversUntilClosedAndDropsAfterwards()
    {
        var delivered = new List<string>();
        var capture = new TextReplyCapture(delivered.Add);

        capture.Deliver("first");
        capture.Close();
        capture.Deliver("late");
        capture.Close();

        Assert.True(capture.IsClosed);
        Assert.Equal(new[] { "first" }, delivered);
    }

    [Fact]
    public void WireMessage_IsExactlyOneOfAFrameOrALine()
    {
        var capture = new TextReplyCapture(_ => { });
        var frame = WireMessage.ForFrame(Status());
        var line = WireMessage.ForLine("x", capture);

        Assert.NotNull(frame.Frame);
        Assert.Null(frame.Line);
        Assert.Null(frame.Capture);
        Assert.Same(frame, ((IInboundMessage<WireMessage>)frame).Data);

        Assert.Null(line.Frame);
        Assert.Equal("x", line.Line);
        Assert.Same(capture, line.Capture);

        Assert.Throws<ArgumentNullException>(() => WireMessage.ForFrame(null!));
        Assert.Throws<ArgumentNullException>(() => WireMessage.ForLine(null!, capture));
        Assert.Throws<ArgumentNullException>(() => WireMessage.ForLine("x", null!));
    }
}
