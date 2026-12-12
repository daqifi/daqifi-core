using Daqifi.Core.Communication.Messages;
using Google.Protobuf;

namespace Daqifi.Core.Communication.Consumers;

/// <summary>
/// Message parser for binary protobuf messages.
/// Uses CodedInputStream to properly track consumed bytes and handle variable-length messages.
/// </summary>
internal class ProtobufMessageParser : IMessageParser<DaqifiOutMessage>
{
    private const int MaxVarint32Bytes = 5;

    // Upper bound on a single DaqifiOutMessage frame. Real streaming frames are well
    // under 1 KB even at 32 channels (16 analog floats + 16 digital bits + headers);
    // initial-status frames that include channel metadata and calibration are a few
    // KB at most. 4 KB leaves generous headroom for any legitimate frame while
    // cutting off the failure mode where boot-time garbage on the serial port
    // happens to form a plausible varint prefix encoding tens of KB — previously
    // accepted under the old 1 MB cap, which left the parser waiting indefinitely
    // for data that would never arrive (device LED streaming, but zero frames
    // parsed; the buffer grows unbounded). Declared lengths over this cap are
    // rejected immediately and the parser resyncs one byte at a time.
    private const int MaxMessageSizeBytes = 4 * 1024;

    // Maximum gap between the declared message length and the bytes currently
    // available before we give up waiting and treat the prefix as garbage.
    // A legitimate partial frame is always small — the stream consumer feeds
    // ParseMessages every few milliseconds and real frames are <1 KB, so a real
    // partial never leaves a multi-KB gap between declared and available bytes.
    // A prefix that *claims* thousands of bytes and is nowhere close to being
    // satisfied is overwhelmingly likely to be boot-time garbage (USB CDC setup,
    // DTR pulse bytes) that happens to varint-encode a large value. Capping the
    // tolerable gap bounds the worst-case stall: without this, a plausible-under-
    // the-cap bogus prefix still deadlocks until the buffer reaches the declared
    // size, which at slow sample rates can be many seconds.
    private const int MaxPartialFrameGapBytes = 1024;

    /// <summary>
    /// Parses raw data into protobuf messages.
    /// </summary>
    /// <param name="data">The raw data to parse.</param>
    /// <param name="consumedBytes">The number of bytes consumed from the data during parsing.</param>
    /// <returns>A collection of parsed protobuf messages.</returns>
    public IEnumerable<IInboundMessage<DaqifiOutMessage>> ParseMessages(byte[] data, out int consumedBytes)
        => ParseMessages(new ReadOnlySpan<byte>(data), out consumedBytes);

    /// <summary>
    /// Parses raw data into protobuf messages directly from the caller's buffer.
    /// </summary>
    /// <remarks>
    /// The whole method body already worked in spans — only the entry point required an array,
    /// which forced <see cref="StreamMessageConsumer{T}"/> to copy its accumulation buffer out on
    /// every read (issue #490). Nothing here retains <paramref name="data"/> past the call.
    /// </remarks>
    /// <param name="data">The raw data to parse.</param>
    /// <param name="consumedBytes">The number of bytes consumed from the data during parsing.</param>
    /// <returns>A collection of parsed protobuf messages.</returns>
    public IEnumerable<IInboundMessage<DaqifiOutMessage>> ParseMessages(ReadOnlySpan<byte> data, out int consumedBytes)
    {
        var messages = new List<IInboundMessage<DaqifiOutMessage>>();
        consumedBytes = 0;

        var offset = 0;

        while (true)
        {
            var step = StepFrame(data, offset, anyFrameRead: messages.Count > 0, out var frame, out var nextOffset);
            if (step == ProtobufFrameStep.EndOfBuffer)
            {
                // Either the buffer is exhausted or what remains is a partial frame the
                // caller should complete on its next read. Leave consumedBytes where the
                // last advancing step put it so those bytes are preserved.
                break;
            }

            offset = nextOffset;
            consumedBytes = offset;

            if (step == ProtobufFrameStep.Frame)
            {
                messages.Add(new ProtobufMessage(frame!));
            }
        }

        return messages;
    }

    /// <summary>
    /// Reads at most one frame from <paramref name="data"/>, starting at
    /// <paramref name="offset"/>, so a caller can take each frame as it is decoded instead of
    /// waiting for a whole buffer to be parsed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This exists for <c>SdCardFileParser</c>, which reads a log in 64 KB chunks and hands
    /// samples to the caller as they appear. Going through <see cref="ParseMessages(byte[], out int)"/>
    /// meant the first sample of a 10,000-row log paid for every frame in that first chunk —
    /// 1.6 ms and 6.7 MB before anything came back, against about 2 µs for the CSV and JSON
    /// parsers (issue #697). Stepping decodes exactly as far as the caller asks.
    /// </para>
    /// <para>
    /// The parameter is an array rather than a <see cref="ReadOnlySpan{T}"/> because the SD card
    /// caller is an async iterator, which cannot hold a ref struct across a <c>yield</c>.
    /// </para>
    /// </remarks>
    /// <param name="data">The buffer to read from.</param>
    /// <param name="offset">The index to start reading at.</param>
    /// <param name="anyFrameRead">
    /// Whether a frame has already been read from this buffer. Leading-noise recovery only runs
    /// before the first frame — see the wait path in <see cref="StepFrame"/> — so a caller
    /// stepping through one buffer must pass <c>true</c> once it has taken a frame from it, and
    /// reset to <c>false</c> for the next buffer.
    /// </param>
    /// <param name="frame">The decoded frame, or <c>null</c> when this step produced none.</param>
    /// <param name="nextOffset">
    /// The index to step from next. Unchanged from <paramref name="offset"/> when the result is
    /// <see cref="ProtobufFrameStep.EndOfBuffer"/>, so it doubles as the count of bytes consumed.
    /// </param>
    /// <returns>What the step produced.</returns>
    internal ProtobufFrameStep TryReadFrame(
        byte[] data,
        int offset,
        bool anyFrameRead,
        out DaqifiOutMessage? frame,
        out int nextOffset)
        => StepFrame(new ReadOnlySpan<byte>(data), offset, anyFrameRead, out frame, out nextOffset);

    /// <summary>
    /// The single frame-boundary implementation, shared by <see cref="ParseMessages(ReadOnlySpan{byte}, out int)"/>,
    /// <see cref="TryReadFrame"/> and the device's own reader (<c>DeviceWireParser</c>, issue
    /// #900) so the resync and partial-frame rules below have exactly one definition.
    /// </summary>
    internal static ProtobufFrameStep StepFrame(
        ReadOnlySpan<byte> data,
        int offset,
        bool anyFrameRead,
        out DaqifiOutMessage? frame,
        out int nextOffset,
        bool liveWire = false)
    {
        frame = null;
        nextOffset = offset;

        if (offset >= data.Length)
        {
            return ProtobufFrameStep.EndOfBuffer;
        }

        var remainingData = data.Slice(offset);

        // The firmware ends its SYSInfoPB? reply with CR LF, so a status refresh during a stream
        // leaves those two bytes between the reply and the next frame. Read as a frame, the CR is
        // a length of 13 and the LF a plausible first tag; the parse failed, the resync then took
        // the LF as a length of 10 and decoded the start of the next frame as a frame of its own,
        // and from inside that frame a run of digital-channel frames (whose 18-byte length prefix
        // is also a valid field tag) parsed as one bogus message: about 128 ms of samples lost
        // per refresh, none of them counted (#1080). No frame starts with CR LF — a 13-byte frame
        // whose first field is field 1 with a length-delimited wire type, which DaqifiOutMessage
        // does not have — so the pair is the line ending and is stepped over.
        if (remainingData.Length >= 2 && remainingData[0] == (byte)'\r' && remainingData[1] == (byte)'\n')
        {
            nextOffset = offset + 2;
            return ProtobufFrameStep.Resync;
        }

        if (!TryReadLengthPrefix(remainingData, out var messageLength, out var prefixBytes, out var prefixIsMalformed))
        {
            if (prefixIsMalformed)
            {
                // Skip this byte and resync; advancing by 1 (not by prefixBytes) is
                // important because the malformed run may overlap a valid frame that
                // starts mid-way through it.
                nextOffset = offset + 1;
                return ProtobufFrameStep.Resync;
            }

            return ProtobufFrameStep.EndOfBuffer; // Not enough data for length prefix yet — wait for the next read.
        }

        if (messageLength <= 0 || messageLength > MaxMessageSizeBytes)
        {
            nextOffset = offset + 1;
            return ProtobufFrameStep.Resync;
        }

        if (remainingData.Length < prefixBytes + messageLength)
        {
            // Not enough buffered data for this frame yet. For a real partial frame
            // this just means "wait a bit" — streaming messages are well under 1 KB,
            // so the next read or two will complete it. But a plausible-looking yet
            // bogus prefix can claim thousands of bytes, and waiting for that much
            // never-arriving data is exactly the stall that masqueraded as "parser
            // hung": device LED blinking, buffer growing, zero messages parsed.
            //
            // Two recovery gates protect the wait path from garbage while leaving
            // real partial frames intact for the caller to complete:
            //
            //  1. Gap gate: a declared length more than MaxPartialFrameGapBytes
            //     beyond the *payload* bytes currently buffered (remainingData
            //     minus the prefix we already consumed when reading it) is almost
            //     certainly garbage. Real partials for streaming frames leave
            //     gaps measured in hundreds of bytes, not kilobytes.
            //
            //  2. Field-tag gate: when at least one body byte is available, we
            //     can peek at it. The first body byte of a real DaqifiOutMessage
            //     is a protobuf field tag — field_number >= 1 and wire_type in
            //     {0,1,2,5}. A byte that fails both conditions (e.g., wire_type
            //     of deprecated SGROUP/EGROUP or field_number == 0) is not a
            //     real frame start; treat it as garbage. A multi-byte tag
            //     (continuation bit set) can't be fully validated from one byte,
            //     so we let it through and wait.
            //
            // Neither gate advances into a real frame's prefix or payload: only
            // into bytes already identified as implausible. Callers that trim
            // consumedBytes from their buffer never lose recoverable data.
            var availableBodyBytes = remainingData.Length - prefixBytes;
            var missingPayload = messageLength - availableBodyBytes;
            var firstBodyByteIsGarbage = availableBodyBytes > 0
                && !IsPlausibleFieldTagByte(remainingData[prefixBytes]);

            // Gap gate ONLY applies in the pure-prefix-no-body case
            // (no body bytes arrived). Once any body byte is buffered,
            // the field-tag gate above provides positive evidence that
            // the prefix really is a frame start; a large declared
            // length at that point is just a multi-chunk read of a
            // legitimate frame (e.g. a multi-KB initial-status frame
            // on a transport that returns smaller reads). Including
            // availableBodyBytes == 1 here would corrupt real frames
            // whose first body byte arrives alone — a single-byte
            // mistaken advance is unrecoverable because callers trim
            // consumedBytes from their buffer.
            var gapIsSuspicious = availableBodyBytes == 0
                && missingPayload > MaxPartialFrameGapBytes;

            if (gapIsSuspicious || firstBodyByteIsGarbage)
            {
                nextOffset = offset + 1;
                return ProtobufFrameStep.Resync;
            }

            // The declared frame isn't fully buffered. Normally that means a
            // genuine frame split across reads — wait for the rest. But the
            // same condition is reached by leading non-protobuf noise whose
            // bytes happen to varint-decode to a plausible length with a
            // plausible first body byte. The motivating case (issue #268): an
            // echo-on device prefixes its SYSInfoPB? reply with the echoed
            // ASCII command ("SYSTem:SYSInfoPB?\r\n") and trails it with a
            // "DAQIFI>" prompt. The leading 'S' (0x53) decodes as length 83
            // and the next byte 'Y' looks like a field tag, so a plain wait
            // would block forever on 83 bytes that never arrive while the real
            // frame sitting further along is never parsed — the device is
            // silently missed.
            //
            // Tell the two apart structurally: a genuine partial frame runs
            // past the end of the buffer, so nothing parseable can follow it;
            // noise, by contrast, is followed by the real, complete frame. Scan
            // ahead for the next fully-buffered, parseable frame. If one exists,
            // the current position is noise — skip straight to it (everything
            // before the first parseable frame is, by definition, not a frame
            // start and holds no recoverable partial, since a partial would
            // extend past the buffer end and thus past that frame). If none
            // exists, this really is a partial: preserve it and wait.
            //
            // The scan cannot tell those two apart on its own, because a real frame's
            // body is full of complete sub-messages: a status reply carries strings,
            // byte fields and packed calibration arrays, and any of them can parse as
            // a frame of its own. Scanning the first half of a split status reply
            // found one of those, skipped into the reply's body, and lost it — about
            // 1 connect in 30 on the bench, 564 of 571 split points offline (#926).
            // So the scan only runs when the bytes after the prefix are not the start
            // of a protobuf message: a real partial frame reads as a clean run of
            // fields to the end of the buffer, while ASCII noise hits a field tag no
            // message can carry (see BodyPrefixIsWellFormed).
            //
            // Only do this when no frame has been read yet from this buffer. Once
            // one frame has come out of it, a trailing under-buffered frame is
            // overwhelmingly a genuine split frame to wait for (the normal
            // streaming case) — not leading noise — so we skip the linear scan and
            // keep that hot path cheap. Stray bytes appearing mid-stream are still
            // recovered: the caller trims the preceding frame and those bytes lead
            // the next buffer, where no frame has been read yet and the scan runs.
            // Discovery always reaches here with zero frames read, so it recovers
            // on the first reply.
            // Echoed command text is recognized for what it is first: a line of printable
            // ASCII ending in CR LF, which no DaqifiOutMessage frame starts with (see
            // TryReadLeadingTextLine). Skipping the whole line lands on whatever follows it —
            // the reply, complete or still arriving — without depending on how the text's
            // bytes happen to read as protobuf fields.
            if (!anyFrameRead && TryReadLeadingTextLine(remainingData, out var lineLength))
            {
                nextOffset = offset + lineLength;
                return ProtobufFrameStep.Resync;
            }

            if (!anyFrameRead
                && !BodyPrefixIsWellFormed(remainingData.Slice(prefixBytes), messageLength))
            {
                var nextFrameIndex = FindNextParseableFrameStart(data, offset + 1);
                if (nextFrameIndex >= 0)
                {
                    nextOffset = nextFrameIndex;
                    return ProtobufFrameStep.Resync;
                }
            }

            return ProtobufFrameStep.EndOfBuffer;
        }

        try
        {
            // ParseFrom(ReadOnlySpan) avoids the per-attempt byte[] copy, which matters
            // because byte-by-byte resync over a garbage buffer can call this many times
            // before finding (or failing to find) a valid frame.
            var body = remainingData.Slice(prefixBytes, messageLength);
            nextOffset = offset + prefixBytes + messageLength;

            // #1187: two missing counter bytes can put the next length and timestamp tag
            // inside this frame. A length of 0x10 even appends a ninth value to an 8-input
            // row. Check before parsing so an invalid tag (e.g. 0x1C) recovers just as well.
            if (liveWire && body is [0x08, .., >= 5 and < 128, 0x08] && IsTornAnalogFrame(body[..^2]))
            {
                frame = DaqifiOutMessage.Parser.ParseFrom(body[..^2]); // only for the actual count
                nextOffset -= 2;
                return ProtobufFrameStep.TornFrame;
            }

            frame = DaqifiOutMessage.Parser.ParseFrom(body);
            return ProtobufFrameStep.Frame;
        }
        catch (Exception)
        {
            frame = null;
            nextOffset = offset + 1;
            return ProtobufFrameStep.Resync;
        }
    }

    /// <summary>
    /// Scans forward from <paramref name="start"/> for the first index at which a
    /// complete, fully-buffered, successfully-parseable length-delimited frame
    /// begins, returning that index or -1 if none exists before the end of
    /// <paramref name="data"/>. Used by the partial-frame wait path to tell leading
    /// non-protobuf noise (echoed command text, a "DAQIFI>" prompt, stray bytes)
    /// apart from a real frame split across reads: noise is followed by a parseable
    /// frame, a genuine partial is not.
    /// </summary>
    /// <remarks>
    /// The scan only recognizes frames whose declared length is fully present and
    /// whose body parses — it never reports a partial and never emits a message, so
    /// it cannot advance into (and corrupt) a real frame that is still arriving.
    /// It is a bounded linear scan, and the caller only invokes it when no frame has
    /// been parsed from the buffer yet (leading-noise recovery), so the normal
    /// streaming path — which parses frames before reaching a trailing partial —
    /// never pays for it. A cheap field-tag pre-filter rejects most noise offsets
    /// before the expensive ParseFrom, keeping the per-offset cost low even when the
    /// scan covers a large noisy buffer.
    /// </remarks>
    private static int FindNextParseableFrameStart(ReadOnlySpan<byte> data, int start)
    {
        for (var i = start; i < data.Length; i++)
        {
            var remaining = data.Slice(i);

            if (!TryReadLengthPrefix(remaining, out var messageLength, out var prefixBytes, out _))
            {
                // Incomplete or malformed length prefix here — not a frame start.
                continue;
            }

            if (messageLength <= 0 || messageLength > MaxMessageSizeBytes)
            {
                continue;
            }

            if (remaining.Length < prefixBytes + messageLength)
            {
                // Declared frame isn't fully buffered at i, so it can't be the
                // complete, parseable frame we're scanning for.
                continue;
            }

            // Cheap pre-filter before the comparatively expensive ParseFrom: the
            // first body byte of a real DaqifiOutMessage is always a valid protobuf
            // field tag, so an implausible tag byte here cannot begin a real frame.
            // This skips the parse attempt at the vast majority of noise offsets
            // (echoed ASCII command text, "DAQIFI>" prompt, stray bytes) and never
            // skips a real frame — any byte that fails this check would also fail
            // ParseFrom. messageLength is > 0 and fully buffered, so the indexed byte
            // is in range.
            if (!IsPlausibleFieldTagByte(remaining[prefixBytes]))
            {
                continue;
            }

            try
            {
                DaqifiOutMessage.Parser.ParseFrom(remaining.Slice(prefixBytes, messageLength));
                return i;
            }
            catch (Exception)
            {
                // A varint length that happens to fit but whose body isn't a valid
                // message is not a real frame boundary — keep scanning.
            }
        }

        return -1;
    }

    /// <summary>
    /// Returns true if <paramref name="data"/> starts with a complete line of text: printable
    /// ASCII (possibly none) ending in CR LF, the shape of a command the device echoes back
    /// and of its <c>DAQIFI&gt;</c> prompt (#268). <paramref name="lineLength"/> includes the
    /// CR LF.
    /// </summary>
    /// <remarks>
    /// A real frame does not look like this. Its body starts with a field tag and soon carries a
    /// length or a varint below 0x20, which is not printable; and CR LF at the front would be a
    /// 13-byte frame whose first tag is field 1 with wire type 2, while field 1
    /// (<c>msg_time_stamp</c>) is a varint. Only called on the wait path, where the frame the
    /// first byte declares is not fully buffered.
    /// </remarks>
    private static bool TryReadLeadingTextLine(ReadOnlySpan<byte> data, out int lineLength)
    {
        lineLength = 0;

        for (var i = 0; i < data.Length; i++)
        {
            var b = data[i];
            if (b == (byte)'\r')
            {
                if (i + 1 < data.Length && data[i + 1] == (byte)'\n')
                {
                    lineLength = i + 2;
                    return true;
                }

                return false;
            }

            if (b < 0x20 || b > 0x7E)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="body"/> — the buffered start of a frame whose body is
    /// <paramref name="declaredLength"/> bytes long — reads as a run of protobuf fields up to
    /// the end of the buffer: the start of a real message that the rest of the frame will
    /// complete (#926).
    /// </summary>
    /// <remarks>
    /// Each field is a tag, then a value whose size the tag's wire type sets. A real message
    /// walks cleanly: every tag has a field number above zero and a wire type in {0,1,2,5}, and
    /// every length stays inside the declared body. The walk is allowed to run off the end of
    /// the buffer, because that is what a partial frame does. Noise does not walk cleanly for
    /// long: the #268 echo, <c>SYSTem:SYSInfoPB?\r\n</c> ahead of a status reply, reads as two
    /// eight-byte fields and then meets the reply's own length prefix as a tag of wire type 4.
    /// Field numbers are not checked against <see cref="DaqifiOutMessage"/>'s, so a field
    /// added by newer firmware still walks.
    /// </remarks>
    private static bool BodyPrefixIsWellFormed(ReadOnlySpan<byte> body, int declaredLength)
    {
        var position = 0;
        var end = Math.Min(body.Length, declaredLength);

        while (position < end)
        {
            if (!TryReadVarint(body, ref position, out var tag, out var tagTruncated))
            {
                return tagTruncated;
            }

            var fieldNumber = tag >> 3;
            if (fieldNumber == 0)
            {
                return false;
            }

            switch (tag & 0x07)
            {
                case 0:
                    if (!TryReadVarint(body, ref position, out _, out var valueTruncated))
                    {
                        return valueTruncated;
                    }

                    break;
                case 1:
                    position += 8;
                    break;
                case 5:
                    position += 4;
                    break;
                case 2:
                    if (!TryReadVarint(body, ref position, out var length, out var lengthTruncated))
                    {
                        return lengthTruncated;
                    }

                    if (length > (ulong)(declaredLength - position))
                    {
                        return false;
                    }

                    position += (int)length;
                    break;
                default:
                    return false;
            }

            if (position > declaredLength)
            {
                return false;
            }
        }

        return true;
    }

    // The Nyquist fast encoder writes a timestamp followed by packed ADC counts
    // and optional digital bytes (fields 5 and 37). Require the suspected header to
    // start at a field boundary: those same two bytes inside a value are ordinary data.
    private static bool IsTornAnalogFrame(ReadOnlySpan<byte> payload)
    {
        var position = 1;
        if (!TryReadVarint(payload, ref position, out _, out _)
            || position >= payload.Length || payload[position] != 0x12)
        {
            return false;
        }

        while (position < payload.Length)
        {
            if (!TryReadVarint(payload, ref position, out var tag, out _)
                || tag is not (0x12 or 0x2A or 0x12A)
                || !TryReadVarint(payload, ref position, out var size, out _)
                || size > (ulong)(payload.Length - position))
            {
                return false;
            }

            position += (int)size;
        }

        return true;
    }

    /// <summary>
    /// Reads a varint of up to 10 bytes at <paramref name="position"/>. Returns false when it
    /// runs off the end of <paramref name="data"/> (<paramref name="truncated"/> true) or is
    /// longer than any varint can be (<paramref name="truncated"/> false).
    /// </summary>
    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int position, out ulong value, out bool truncated)
    {
        value = 0;
        truncated = false;

        for (var i = 0; i < 10; i++)
        {
            if (position >= data.Length)
            {
                truncated = true;
                return false;
            }

            var b = data[position++];
            value |= (ulong)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="b"/> could plausibly be the first byte of a
    /// real DaqifiOutMessage body (a protobuf field tag). Used by the partial-frame
    /// wait path to reject garbage whose varint prefix happens to decode to a
    /// plausible-looking length. Multi-byte tags (continuation bit set) can't have
    /// their full field number validated from a single byte, but the wire type
    /// always lives in the low 3 bits of the first byte regardless — so impossible
    /// wire types are rejected even on continuation bytes.
    /// </summary>
    private static bool IsPlausibleFieldTagByte(byte b)
    {
        // Wire type lives in the low 3 bits regardless of whether the field
        // number spans multiple bytes. Valid wire types are VARINT(0), I64(1),
        // LEN(2), I32(5). Wire types 3 (SGROUP) and 4 (EGROUP) are deprecated
        // group types that DaqifiOutMessage does not use; 6/7 are undefined.
        var wireType = b & 0x07;
        if (wireType is 3 or 4 or 6 or 7)
        {
            return false;
        }

        // Continuation bit set → multi-byte tag. The field number spans more
        // bytes which we may not have yet; accept once wire type passed.
        if ((b & 0x80) != 0)
        {
            return true;
        }

        // Single-byte tag: bits 6..3 are the field number. Field number 0 is
        // reserved and never appears in a real message.
        var fieldNumber = (b >> 3) & 0x0F;
        return fieldNumber != 0;
    }

    private static bool TryReadLengthPrefix(
        ReadOnlySpan<byte> data,
        out int length,
        out int bytesRead,
        out bool isMalformed)
    {
        length = 0;
        bytesRead = 0;
        isMalformed = false;
        var shift = 0;

        for (var i = 0; i < MaxVarint32Bytes; i++)
        {
            if (i >= data.Length)
            {
                return false;
            }

            var value = data[i];
            length |= (value & 0x7F) << shift;
            bytesRead++;

            if ((value & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        isMalformed = true;
        return false;
    }
}
