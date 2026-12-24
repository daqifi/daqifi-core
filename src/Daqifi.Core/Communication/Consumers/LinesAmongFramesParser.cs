using System.Text;
using Daqifi.Core.Communication.Messages;

namespace Daqifi.Core.Communication.Consumers;

/// <summary>
/// Reads the lines of a reply while stream frames come on the same connection. Whole frames are taken out,
/// and the text around them is joined.
/// </summary>
/// <remarks>
/// <para>
/// The firmware writes a reply in parts and a frame in one piece, so frames can stand between any two
/// characters of a line. Over WiFi at 1000 Hz they stand between the parts of each reply to a question
/// with more than one part.
/// </para>
/// <para>
/// A frame starts with its length and the tag of its time stamp, byte 8, which no reply has in it. One
/// parser belongs to one exchange, because it keeps the start of a line between two reads.
/// </para>
/// </remarks>
internal sealed class LinesAmongFramesParser : IMessageParser<string>
{
    private const byte TimeStampTag = 0x08;

    private readonly StringBuilder _line = new();

    /// <inheritdoc />
    public IEnumerable<IInboundMessage<string>> ParseMessages(byte[] data, out int consumedBytes)
        => ParseMessages(new ReadOnlySpan<byte>(data), out consumedBytes);

    /// <inheritdoc />
    public IEnumerable<IInboundMessage<string>> ParseMessages(ReadOnlySpan<byte> data, out int consumedBytes)
    {
        var lines = new List<IInboundMessage<string>>();
        consumedBytes = 0;
        while (consumedBytes < data.Length)
        {
            var rest = data[consumedBytes..];
            if (CanBeFrame(rest) is not { } canBeFrame)
            {
                // The last byte can be the length of the next frame. Behind a CR, a LF ends the line: also
                // if it was such a length, no character of the line is missing.
                if (rest is not [(byte)'\n'] || _line is not [.., '\r'])
                {
                    break;
                }

                canBeFrame = false;
            }

            if (canBeFrame)
            {
                var step = ProtobufMessageParser.StepFrame(
                    data, consumedBytes, anyFrameRead: true, out _, out var next, liveWire: true);
                if (step == ProtobufFrameStep.EndOfBuffer)
                {
                    break;
                }

                if (step != ProtobufFrameStep.Resync)
                {
                    consumedBytes = next;
                    continue;
                }
            }

            consumedBytes++;
            if (rest[0] != '\n')
            {
                _line.Append((char)rest[0]);
                continue;
            }

            lines.Add(new TextInboundMessage(_line.ToString().Trim()));
            _line.Clear();
        }

        return lines;
    }

    /// <summary>Whether a frame can start here, or <c>null</c> when more bytes are needed to say so.</summary>
    private static bool? CanBeFrame(ReadOnlySpan<byte> data) => data switch
    {
        // A character ahead of a frame with a length of 8. As a frame, its time stamp would be 8 as well.
        [< 0x80, TimeStampTag, TimeStampTag, ..] => false,
        [< 0x80, TimeStampTag, _, ..] => true,
        [< 0x80] or [< 0x80, TimeStampTag] => null,
        [>= 0x80, < 0x80, TimeStampTag, ..] => true,
        [>= 0x80] or [>= 0x80, < 0x80] => null,
        _ => false
    };
}
