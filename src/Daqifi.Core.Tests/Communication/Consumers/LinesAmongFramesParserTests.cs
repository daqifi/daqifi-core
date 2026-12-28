using System.Text;
using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Tests.Device.SdCard;
using Google.Protobuf;

namespace Daqifi.Core.Tests.Communication.Consumers;

public class LinesAmongFramesParserTests
{
    private const string Reply = "DAQiFi,Nq1,0123456789ABCDEF,01-02;1;1;0";

    /// <summary>
    /// A frame at each place of the line, also between CR and LF, for each way to cut the bytes into two
    /// reads and byte by byte. The lengths are bytes that a reply has too: LF, CR, 0, 1, semicolon and D.
    /// </summary>
    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData('\n')]
    [InlineData('\r')]
    [InlineData('0')]
    [InlineData('1')]
    [InlineData(';')]
    [InlineData('D')]
    [InlineData(200)]
    public void AFrameAnywhereInALine_IsTakenOut(int length)
    {
        var text = Encoding.ASCII.GetBytes(Reply + "\r\n");
        var frame = FrameOf(length);
        for (var place = 0; place <= text.Length; place++)
        {
            byte[] wire = [.. text[..place], .. frame, .. frame, .. text[place..], .. frame];

            Assert.Single(LinesOf(wire.Chunk(1)), Reply);
            for (var cut = 1; cut < wire.Length; cut++)
            {
                Assert.Single(LinesOf([wire[..cut], wire[cut..]]), Reply);
            }
        }
    }

    [Theory]
    [InlineData(StreamOwnerAtConnectTests.RecordedAt1000Hz)]
    [InlineData(StreamOwnerAtConnectTests.RecordedAt3000Hz)]
    public void ARecordedReply_IsOneLine_ForEachSizeOfTheReads(string recorded)
    {
        var wire = Convert.FromHexString(recorded);
        for (var size = 1; size <= wire.Length; size++)
        {
            Assert.EndsWith(Reply, Assert.Single(LinesOf(wire.Chunk(size))));
        }
    }

    [Fact]
    public void WithoutFrames_EachLineComesAtItsLineEnd()
    {
        var parser = new LinesAmongFramesParser();

        var first = parser.ParseMessages(Encoding.ASCII.GetBytes("*IDN?\r\nDAQIFI> 1\r\n\r"), out var consumed);
        Assert.Equal(["*IDN?", "DAQIFI> 1"], first.Select(line => line.Data));
        Assert.Equal(18, consumed); // The CR waits for the next read.

        Assert.Equal("", Assert.Single(parser.ParseMessages("\r\n"u8.ToArray(), out _)).Data);
    }

    private static byte[] FrameOf(int length)
    {
        var message = new DaqifiOutMessage { MsgTimeStamp = length == 8 ? 300_000u : 0x7B8F9A2Bu };
        while (message.CalculateSize() < length)
        {
            message.AnalogInData.Add(9); // On the wire 0x12, as in the recording.
        }

        Assert.Equal(length, message.CalculateSize());
        using var frame = new MemoryStream();
        message.WriteDelimitedTo(frame);
        return frame.ToArray();
    }

    /// <summary>Keeps what the parser does not take for the next read, as the reader does.</summary>
    private static List<string> LinesOf(IEnumerable<byte[]> reads)
    {
        var parser = new LinesAmongFramesParser();
        var lines = new List<string>();
        byte[] kept = [];
        foreach (var read in reads)
        {
            byte[] data = [.. kept, .. read];
            lines.AddRange(parser.ParseMessages(data, out var consumed).Select(line => line.Data));
            kept = data[consumed..];
        }

        return lines;
    }
}
