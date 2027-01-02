using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Internal;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Parses SD card log <c>.bin</c> files containing varint32-prefixed
/// <see cref="DaqifiOutMessage"/> protobuf payloads.
/// </summary>
internal sealed class SdCardFileParser
{
    /// <summary>
    /// Marker bytes written at the end of a USB-transferred file.
    /// </summary>
    private static readonly byte[] EndOfFileMarker =
        Encoding.ASCII.GetBytes("__END_OF_FILE__");

    /// <summary>
    /// Parses an SD card log file from a <see cref="Stream"/>.
    /// </summary>
    /// <param name="fileStream">A readable stream containing the binary log data.</param>
    /// <param name="fileName">The file name (used for metadata and date extraction).</param>
    /// <param name="options">Optional parse options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An <see cref="SdCardLogSession"/> providing lazy access to sample data.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="SdCardParseOptions.BufferSize"/> is not greater than zero.
    /// </exception>
    /// <remarks>
    /// The session reads <paramref name="fileStream"/> lazily: keep the stream open and do not
    /// read from it yourself until you have finished enumerating
    /// <see cref="SdCardLogSession.Samples"/>. A seekable stream is re-read from its starting
    /// position on each enumeration, and only one enumeration may be in flight at a time; a
    /// forward-only stream cannot be re-read, so its contents are decoded up front instead.
    /// </remarks>
    public async Task<SdCardLogSession> ParseAsync(
        Stream fileStream,
        string fileName,
        SdCardParseOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fileStream);
        ArgumentNullException.ThrowIfNull(fileName);

        options ??= new SdCardParseOptions();

        SdCardParseOptions.ThrowIfInvalid(options);

        var source = SdCardParseSource.TryCreate(fileStream);
        if (source != null)
        {
            return await BuildSessionAsync(
                (progress, token) => ReadMessagesAsync(source, options, progress, token),
                fileName,
                options,
                ct).ConfigureAwait(false);
        }

        // A forward-only stream can only be read once, so it has to be decoded up front.
        // Callers that want the streaming parse hand the parser a seekable stream or a path.
        var buffered = new List<DaqifiOutMessage>();
        var progress = options.Progress == null ? null : new SkipCountingProgress(options.Progress);
        await foreach (var message in ReadMessagesAsync(fileStream, options, progress, -1L, ct)
                           .WithCancellation(ct).ConfigureAwait(false))
        {
            buffered.Add(message);
        }

        return await BuildSessionAsync(
            (_, _) => SdCardTextLineReader.ToAsyncEnumerable(buffered),
            fileName,
            options,
            ct,
            progress?.LastReport).ConfigureAwait(false);
    }

    /// <summary>
    /// Convenience overload that opens a file by path.
    /// </summary>
    /// <param name="filePath">Absolute or relative path to the <c>.bin</c> file.</param>
    /// <param name="options">Optional parse options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An <see cref="SdCardLogSession"/> providing lazy access to sample data.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="SdCardParseOptions.BufferSize"/> is not greater than zero.
    /// </exception>
    /// <remarks>
    /// The returned session opens its own read of the file each time
    /// <see cref="SdCardLogSession.Samples"/> is enumerated, so the file must still exist then.
    /// </remarks>
    public async Task<SdCardLogSession> ParseFileAsync(
        string filePath,
        SdCardParseOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        options ??= new SdCardParseOptions();

        SdCardParseOptions.ThrowIfInvalid(options);

        var source = SdCardParseSource.ForFile(filePath, options.BufferSize);

        return await BuildSessionAsync(
            (progress, token) => ReadMessagesAsync(source, options, progress, token),
            Path.GetFileName(filePath),
            options,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the session's configuration from a short prefix of the log, then hands the
    /// session a sample iterator that re-reads the log lazily.
    /// </summary>
    /// <param name="openMessages">Opens the log's messages from the start.</param>
    /// <param name="fileName">The log's file name.</param>
    /// <param name="options">The parse options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="readProgress">
    /// The last progress report of a log that was read up front, or <c>null</c> for one that is
    /// read, and reports, as its samples are enumerated.
    /// </param>
    private static async Task<SdCardLogSession> BuildSessionAsync(
        Func<IProgress<SdCardParseProgress>?, CancellationToken, IAsyncEnumerable<DaqifiOutMessage>> openMessages,
        string fileName,
        SdCardParseOptions options,
        CancellationToken ct,
        SdCardParseProgress? readProgress = null)
    {
        var fileCreatedDate = options.SessionStartTime
                              ?? SdCardFileListParser.TryParseDateFromLogFileName(fileName);

        var (config, scanner) = await ScanConfigurationAsync(openMessages, options, ct).ConfigureAwait(false);

        // Whatever the file itself stated, captured before the override is merged in so the
        // two sources stay distinguishable when reporting which one was used.
        var fileTimestampFrequency = config?.TimestampFrequencyHz ?? 0u;

        // An override from another board must not fill this log's gaps with that board's
        // calibration (issue #1100).
        SdCardConfigurationMerge.ThrowIfSerialMismatch(config?.DeviceSerialNumber, options.ConfigurationOverride);

        // Apply ConfigurationOverride as a fallback for any fields not found in the file.
        // This is useful when the device is connected during download — the device's live
        // status provides calibration, resolution, port range, and timestamp clock values
        // that may not be embedded in the SD card log file.
        if (options.ConfigurationOverride != null)
        {
            config = SdCardConfigurationScanner.Merge(config, options.ConfigurationOverride);
        }

        var (timestampFrequency, timestampSource) = SdCardTimestampFrequencyResolver.Resolve(
            fileTimestampFrequency,
            options.ConfigurationOverride?.TimestampFrequencyHz ?? 0u,
            options.FallbackTimestampFrequencyHz);

        // The file's own enabled-channel mask wins; the caller's list covers a log that states
        // none, which is every log from firmware before 3.10.0 (daqifi/daqifi-nyquist-firmware#1377).
        var channelNumbers = scanner.AnalogChannelNumbers ?? options.AnalogChannelNumbers?.ToArray();

        // Anchored once, here, rather than inside the iterator: a session whose samples can
        // be enumerated more than once must not shift its timestamps between reads when the
        // file name carries no date.
        var baseTime = fileCreatedDate ?? DateTime.UtcNow;
        var samples = SdCardTimestampReconstructor.ReadAsync(
            timestampFrequency,
            clock => ProduceSamples(
                openMessages,
                options.Progress,
                readProgress,
                baseTime,
                config,
                channelNumbers,
                clock,
                ct),
            ct);

        return new SdCardLogSession(fileName, fileCreatedDate, config, samples)
        {
            TimestampFrequencyHz = timestampFrequency,
            TimestampFrequencySource = timestampSource,
            ObservedAnalogValueCount = scanner.AnalogWidth,
            AnalogChannelNumbers = channelNumbers,
            NamesEveryAnalogChannel = scanner.AnalogChannelNumbers != null,
            RawAdcCodesScaled = config is { FullScaleCount: not 0 }
        };
    }

    /// <summary>
    /// Reads the configuration that the log itself states, from its leading messages.
    /// </summary>
    /// <returns>The configuration, or <c>null</c> when they state none, and what they say about the data.</returns>
    /// <remarks>
    /// Never the whole file: firmware states the configuration in the status message or in the first
    /// handful of stream messages. And only as far as it has to. Each break below is a point at which
    /// no later message can change the result; without them, the caller waited for
    /// <see cref="SdCardParseOptions.ConfigurationScanMessageLimit"/> messages before its first sample
    /// (issue #697). No progress is reported, because this is not the caller's read of the file.
    /// </remarks>
    private static async Task<(SdCardDeviceConfiguration? Config, SdCardConfigurationScanner Scanner)> ScanConfigurationAsync(
        Func<IProgress<SdCardParseProgress>?, CancellationToken, IAsyncEnumerable<DaqifiOutMessage>> openMessages,
        SdCardParseOptions options,
        CancellationToken ct)
    {
        SdCardDeviceConfiguration? statusConfig = null;
        var scanner = new SdCardConfigurationScanner();
        var messagesScanned = 0;
        var limit = options.ConfigurationScanMessageLimit;

        await foreach (var message in openMessages(null, ct).WithCancellation(ct).ConfigureAwait(false))
        {
            // Some firmware versions embed config fields (e.g., AnalogInPortNum/TimestampFreq)
            // inside stream messages, so only a first message with no stream payload is a
            // dedicated status message.
            if (messagesScanned == 0 && !HasStreamPayload(message))
            {
                statusConfig = SdCardConfigurationScanner.ReadStatusMessage(message);
            }

            messagesScanned++;
            scanner.Add(message);

            // A status message that states the timestamp clock is used on its own, so what later
            // messages state does not matter. Only the width of the data is missing then: a status
            // message carries no values (issue #902), and the port count it states is the board's
            // channel count, not how many values an entry holds (issue #1100).
            if (statusConfig is { TimestampFrequencyHz: not 0 } && scanner.HasSettledAnalogWidth)
            {
                break;
            }

            if (scanner.IsComplete || (limit > 0 && messagesScanned >= limit))
            {
                break;
            }
        }

        if (statusConfig is { TimestampFrequencyHz: not 0 } || scanner.Configuration is not { } scanned)
        {
            return (statusConfig, scanner);
        }

        // Firmware often puts the configuration into its data messages rather than into a status
        // message, or states no clock in the status message.
        return (SdCardConfigurationScanner.Merge(statusConfig, scanned), scanner);
    }

    /// <summary>
    /// Streams the protobuf messages of the source, re-opening it from the start each time.
    /// </summary>
    private static async IAsyncEnumerable<DaqifiOutMessage> ReadMessagesAsync(
        SdCardParseSource source,
        SdCardParseOptions options,
        IProgress<SdCardParseProgress>? progress,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var lease = source.Open();
        await using (lease.ConfigureAwait(false))
        {
            await foreach (var message in ReadMessagesAsync(lease.Stream, options, progress, source.TotalBytes, ct)
                               .WithCancellation(ct).ConfigureAwait(false))
            {
                yield return message;
            }
        }
    }

    /// <summary>
    /// Deserializes protobuf messages from the stream, holding at most one read buffer plus
    /// the bytes of a straddling frame.
    /// </summary>
    /// <remarks>
    /// Each frame is handed on as it is decoded rather than after its whole chunk has been
    /// parsed. Parsing the chunk first made the caller's first sample cost every frame in the
    /// leading <see cref="SdCardParseOptions.BufferSize"/> bytes — about 1,300 of them at the
    /// 64 KB default — which is what made this parser two to three orders of magnitude slower
    /// to its first sample than the CSV and JSON parsers (issue #697).
    /// </remarks>
    private static async IAsyncEnumerable<DaqifiOutMessage> ReadMessagesAsync(
        Stream stream,
        SdCardParseOptions options,
        IProgress<SdCardParseProgress>? progress,
        long totalBytes,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var parser = new ProtobufMessageParser();
        var buffer = new byte[options.BufferSize];
        var carry = Array.Empty<byte>();
        long totalBytesRead = 0;
        var messagesRead = 0;
        DaqifiOutMessage? zeroEndingFrame = null;
        var paddedCut = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                ct.ThrowIfCancellationRequested();
                break;
            }

            totalBytesRead += bytesRead;

            // Combine carry-over bytes from previous chunk with new data
            var chunk = CombineBuffers(carry, buffer, bytesRead);

            // Strip end-of-file marker if present at the tail
            chunk = StripEndOfFileMarker(chunk);

            // A zero run may fill the missing part of a packed field. Hold just the
            // last frame if it ends within that run. Later nonzero data rules out a
            // terminal run, so even a long zero-filled gap inside the file is harmless.
            var zeroStart = chunk.AsSpan().LastIndexOfAnyExcept((byte)0) + 1;
            if (zeroStart > 0)
            {
                paddedCut = false;
                if (zeroEndingFrame != null)
                {
                    messagesRead++;
                    yield return zeroEndingFrame;
                    zeroEndingFrame = null;
                }
            }
            else if (zeroEndingFrame != null && chunk.Length > 0)
            {
                paddedCut = true;
            }

            var consumed = 0;
            var framesFromChunk = 0;

            while (true)
            {
                // A transfer marker split between reads starts with two underscores. The
                // protobuf resync would discard the first and strand a plausible, incomplete
                // frame at EOF. Retain a possible marker at a frame boundary until resolved.
                if (consumed < chunk.Length && chunk[consumed] == EndOfFileMarker[0] &&
                    EndOfFileMarker.AsSpan().StartsWith(chunk.AsSpan(consumed)))
                {
                    break;
                }

                // The parser only applies its leading-noise recovery before the first frame of
                // a buffer, so framesFromChunk has to be per-chunk — exactly what the count of
                // a whole-chunk parse used to say.
                var step = parser.TryReadFrame(chunk, consumed, framesFromChunk > 0, out var frame, out var nextOffset);
                if (step == ProtobufFrameStep.EndOfBuffer)
                {
                    break;
                }

                if (step != ProtobufFrameStep.Frame)
                {
                    // A cut in the header can become invalid when padded, so resync
                    // would consume all evidence of it. Check the unpadded prefix.
                    if (consumed < zeroStart && zeroStart < chunk.Length && !paddedCut)
                    {
                        paddedCut = ProtobufMessageParser.StepFrame(
                            chunk.AsSpan(0, zeroStart), consumed, framesFromChunk > 0, out _, out _)
                            == ProtobufFrameStep.EndOfBuffer;
                    }
                    consumed = nextOffset;
                    continue;
                }

                consumed = nextOffset;
                if (consumed > zeroStart)
                {
                    zeroEndingFrame = frame;
                    paddedCut = consumed < chunk.Length;
                    consumed = chunk.Length;
                    break;
                }

                paddedCut = false;
                framesFromChunk++;
                messagesRead++;
                yield return frame!;
            }

            // Carry the bytes the parser did not consume — a frame straddling this chunk and
            // the next. The inner loop has fully drained the chunk by now, so the reader's
            // state is consistent again before the next read.
            if (consumed < chunk.Length)
            {
                carry = new byte[chunk.Length - consumed];
                Array.Copy(chunk, consumed, carry, 0, carry.Length);
            }
            else
            {
                carry = Array.Empty<byte>();
            }

            progress?.Report(new SdCardParseProgress
            {
                BytesRead = totalBytesRead,
                TotalBytes = totalBytes,
                MessagesRead = messagesRead
            });
        }

        // An exact fit is a legitimate zero-valued reading. Only excess zeros
        // spanning the boundary make the last record suspect.
        if (zeroEndingFrame != null && !paddedCut)
        {
            messagesRead++;
            yield return zeroEndingFrame;
        }

        // The bytes left over can hold complete messages and a cut last one.
        if (carry.Length > 0 || paddedCut || zeroEndingFrame != null)
        {
            var (lastMessages, endsInCutRecord) = ReadLastBytes(parser, carry, progress as SkipCountingProgress);
            foreach (var message in lastMessages)
            {
                messagesRead++;
                yield return message;
            }

            ct.ThrowIfCancellationRequested();
            progress?.Report(new SdCardParseProgress
            {
                BytesRead = totalBytesRead,
                TotalBytes = totalBytes,
                MessagesRead = messagesRead,
                TruncatedFinalRow = paddedCut || endsInCutRecord
            });
        }
    }

    /// <summary>
    /// Decodes the bytes that were left when the log ended, which no further read can complete.
    /// </summary>
    /// <returns>The complete messages in them, and whether a cut record follows.</returns>
    private static (List<DaqifiOutMessage> Messages, bool EndsInCutRecord) ReadLastBytes(
        ProtobufMessageParser parser, byte[] data, SkipCountingProgress? progress)
    {
        var messages = new List<DaqifiOutMessage>();
        var offset = 0;
        var paddingStart = data.AsSpan().LastIndexOfAnyExcept((byte)0) + 1;

        while (offset < data.Length)
        {
            var step = parser.TryReadFrame(data, offset, messages.Count > 0, out var frame, out var nextOffset);
            if (step == ProtobufFrameStep.EndOfBuffer)
            {
                // A damaged length can claim more bytes than the file has left, up to 4 KB of
                // good samples. No more bytes will come, so look for the samples behind it.
                var next = FindSamplesBehindDamage(parser, data, offset + 1);
                if (next < 0)
                {
                    break;
                }

                offset = next;
                progress?.CountSkipped();
                continue;
            }

            // Zeros at the end of the file can stand in for the rest of a cut record.
            if (offset < paddingStart && nextOffset < data.Length
                && ProtobufMessageParser.StepFrame(
                    data.AsSpan(0, paddingStart), offset, messages.Count > 0, out _, out _)
                    == ProtobufFrameStep.EndOfBuffer)
            {
                return (messages, EndsInCutRecord: true);
            }

            offset = nextOffset;

            if (step == ProtobufFrameStep.Frame)
            {
                messages.Add(frame!);
            }
        }

        // EndOfBuffer with bytes still pending means the decoder needs more of a
        // length prefix or payload. Only a real EOF makes that a cut record (#1194).
        // Zero padding and CR LF were consumed by resync. An erased tail of all FF
        // bytes can look like an unfinished varint, so do not flag it either.
        return (messages, EndsInCutRecord: data.AsSpan(offset).ContainsAnyExcept((byte)0xFF));
    }

    /// <summary>
    /// Finds where the samples go on behind a record that does not end inside the file.
    /// </summary>
    /// <returns>The offset of the first sample, or -1 when the record is the cut last one.</returns>
    /// <remarks>
    /// Values inside a cut record can read as a sample by chance. So two samples in a row are asked
    /// for, each with a time and with readings, the second right behind the first.
    /// </remarks>
    private static int FindSamplesBehindDamage(ProtobufMessageParser parser, byte[] data, int start)
    {
        for (var offset = start; offset < data.Length; offset++)
        {
            if (TryReadSample(offset, out var second) && TryReadSample(second, out _))
            {
                return offset;
            }
        }

        return -1;

        bool TryReadSample(int offset, out int nextOffset) =>
            parser.TryReadFrame(data, offset, anyFrameRead: true, out var frame, out nextOffset) == ProtobufFrameStep.Frame
            && frame!.MsgTimeStamp != 0
            && HasStreamPayload(frame);
    }

    /// <summary>
    /// Produces <see cref="SdCardLogEntry"/> samples, decoding the log as they are consumed.
    /// </summary>
    private static async IAsyncEnumerable<SdCardLogEntry> ProduceSamples(
        Func<IProgress<SdCardParseProgress>?, CancellationToken, IAsyncEnumerable<DaqifiOutMessage>> openMessages,
        IProgress<SdCardParseProgress>? callerProgress,
        SdCardParseProgress? readProgress,
        DateTime baseTime,
        SdCardDeviceConfiguration? config,
        IReadOnlyList<int>? channelNumbers,
        SdCardTimestampReconstructor timestampReconstructor,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var progress = callerProgress == null ? null : new SkipCountingProgress(callerProgress, readProgress);
        var previousTimeWasDigital = false;

        var enumerator = openMessages(progress, ct).GetAsyncEnumerator(ct);
        await using (enumerator.ConfigureAwait(false))
        {
            var current = await enumerator.MoveNextAsync().ConfigureAwait(false)
                ? enumerator.Current
                : null;

            while (current != null)
            {
                ct.ThrowIfCancellationRequested();

                var msg = current;
                current = await enumerator.MoveNextAsync().ConfigureAwait(false)
                    ? enumerator.Current
                    : null;

                // Skip non-stream messages (no analog and no digital data). The same reading
                // also seeds the merge below with the kinds this entry already holds.
                var mergedKinds = PayloadKindsOf(msg);
                if (mergedKinds == StreamPayloadKinds.None)
                {
                    continue;
                }

                // Merge consecutive messages at the same timestamp into a single entry, but only
                // while each one adds a payload kind the entry does not have yet. Device firmware
                // often sends an analog message and a digital message per sample period with the
                // same MsgTimeStamp; those describe one instant, so they become one entry. A
                // second message of a kind the entry already holds is a distinct sample, so it
                // ends the merge instead of overwriting what is there (issue #850). A message
                // that ends the merge is not consumed, so the loop above handles it next turn.
                while (current != null && current.MsgTimeStamp == msg.MsgTimeStamp)
                {
                    var nextKinds = PayloadKindsOf(current);
                    if (nextKinds == StreamPayloadKinds.None || (nextKinds & mergedKinds) != 0)
                    {
                        break;
                    }

                    var next = current;
                    current = await enumerator.MoveNextAsync().ConfigureAwait(false)
                        ? enumerator.Current
                        : null;
                    mergedKinds |= nextKinds;

                    msg = Merge(msg, next, nextKinds);
                }

                // Reconstruct timestamp. Firmware 3.9.1 and older stamp a digital sample when the
                // pins are read, and write the ones left over from a backlog after newer analog
                // samples. So, as in the CSV parser, the count can go back a little between a
                // message with analog values and a digital-only one, and that is no wraparound.
                var hasDeviceTimestamp = msg.MsgTimeStamp != 0 && timestampReconstructor.HasDeviceClock;
                var timestamp = baseTime;
                if (hasDeviceTimestamp)
                {
                    var isDigitalTime = mergedKinds == StreamPayloadKinds.Digital;
                    timestamp = timestampReconstructor.Advance(
                        msg.MsgTimeStamp, baseTime, mayStepBack: isDigitalTime != previousTimeWasDigital);
                    previousTimeWasDigital = isDigitalTime;
                }

                // Values whose channels are not known are left out: read by position, a short
                // message's values land on the wrong channels (issue #1255). The clock above has
                // already advanced, so the next message's timestamp is still right.
                var channelsKnown = TryResolveChannels(msg, channelNumbers, out var entryChannels);
                if (!channelsKnown)
                {
                    progress?.CountSkipped();
                    if (msg.DigitalData.Length == 0)
                    {
                        continue;
                    }
                }

                IReadOnlyList<double> analogValues = Array.Empty<double>();
                var valueUnit = SdCardAnalogValueUnit.RawAdcCodes;
                if (channelsKnown)
                {
                    analogValues = ReadAnalogValues(msg, config, entryChannels, out valueUnit);
                }

                yield return new SdCardLogEntry
                {
                    Timestamp = timestamp,
                    AnalogValues = analogValues,
                    DigitalData = ReadDigitalData(msg),
                    AnalogTimestamps = channelsKnown && msg.AnalogInDataTs.Count > 0 ? msg.AnalogInDataTs.ToArray() : null,
                    HasDeviceTimestamp = hasDeviceTimestamp,
                    DeviceTicks = hasDeviceTimestamp ? msg.MsgTimeStamp : null,
                    SourceAnalogValueUnit = valueUnit,
                    HasDigitalData = msg.DigitalData.Length > 0,
                    AnalogChannelNumbers = entryChannels
                };
            }
        }

        progress?.ReportSkipped();
    }

    /// <summary>
    /// Adds the payload of <paramref name="next"/> to a copy of <paramref name="message"/>, which
    /// has none of its kinds.
    /// </summary>
    /// <remarks>
    /// A copy, because the messages of a forward-only stream are kept and read again by the next
    /// enumeration, which has to find them as they were decoded (issue #1274). With two kinds of
    /// payload an entry is merged, and copied, once.
    /// </remarks>
    private static DaqifiOutMessage Merge(DaqifiOutMessage message, DaqifiOutMessage next, StreamPayloadKinds nextKinds)
    {
        var merged = message.Clone();

        if (next.AnalogInDataFloat.Count > 0)
        {
            merged.AnalogInDataFloat.AddRange(next.AnalogInDataFloat);
        }
        else if (next.AnalogInData.Count > 0)
        {
            merged.AnalogInData.AddRange(next.AnalogInData);
        }

        if (next.DigitalData.Length > 0)
        {
            merged.DigitalData = next.DigitalData;
        }

        // Per-channel timestamps ride along with the analog payload they describe.
        if (merged.AnalogInDataTs.Count == 0 && next.AnalogInDataTs.Count > 0)
        {
            merged.AnalogInDataTs.AddRange(next.AnalogInDataTs);
        }

        // So does the mask that says which channels that payload holds.
        if ((nextKinds & StreamPayloadKinds.Analog) != 0)
        {
            merged.AnalogInDataMask = next.AnalogInDataMask;
        }

        return merged;
    }

    /// <summary>
    /// The analog values of a message: the floats as they are, or else the raw codes, scaled.
    /// </summary>
    private static IReadOnlyList<double> ReadAnalogValues(
        DaqifiOutMessage message,
        SdCardDeviceConfiguration? config,
        IReadOnlyList<int>? channels,
        out SdCardAnalogValueUnit unit)
    {
        if (message.AnalogInDataFloat.Count > 0)
        {
            // The device calibrated these itself and they are passed through unchanged, so they
            // are volts. Reported as RawAdcCodes, a 2.0 V reading was two ADC counts (issue #1089).
            unit = SdCardAnalogValueUnit.Volts;

            // Hand-rolled rather than LINQ: this runs once per sample in the file.
            var floats = message.AnalogInDataFloat;
            var converted = new double[floats.Count];
            for (var v = 0; v < floats.Count; v++)
            {
                converted[v] = floats[v];
            }

            return converted;
        }

        // Each code with its own channel's coefficients, not those of the channel at its position:
        // a log of AI5 alone holds one value per entry (issue #1088).
        unit = SdCardAnalogValueUnit.RawAdcCodes;
        return message.AnalogInData.Count > 0
            ? SdCardAnalogScaling.ScaleRawAnalogValues(message.AnalogInData, config, channels)
            : Array.Empty<double>();
    }

    /// <summary>The digital port state of a message, the first byte lowest; 0 when it has none.</summary>
    private static uint ReadDigitalData(DaqifiOutMessage message)
    {
        var digitalData = 0u;
        for (var b = 0; b < message.DigitalData.Length && b < 4; b++)
        {
            digitalData |= (uint)message.DigitalData[b] << (b * 8);
        }

        return digitalData;
    }

    /// <summary>
    /// Works out which channel each of a message's analog values belongs to.
    /// </summary>
    /// <remarks>
    /// Firmware leaves a channel out of a message when it has no valid sample on that tick. From
    /// 3.10.0 it then says which channels are there; before that, a short message says nothing.
    /// When nothing names the log's channels either, how many a full message holds is not known, so
    /// a message with no mask is read by position whatever its length.
    /// </remarks>
    /// <param name="message">The message.</param>
    /// <param name="channelNumbers">The enabled channels, or <c>null</c> when nothing names them.</param>
    /// <param name="entryChannels">
    /// The channel number of each value, or <c>null</c> when they are AI0, AI1… by position.
    /// </param>
    /// <returns><c>false</c> when the message has values and their channels cannot be known.</returns>
    private static bool TryResolveChannels(
        DaqifiOutMessage message,
        IReadOnlyList<int>? channelNumbers,
        out IReadOnlyList<int>? entryChannels)
    {
        var valueCount = AnalogValueCountOf(message);
        var mask = message.AnalogInDataMask;
        var named = channelNumbers is { Count: > 0 } ? channelNumbers : null;

        if (valueCount == 0 || mask == 0)
        {
            var isShort = valueCount != 0 && valueCount < named?.Count;
            entryChannels = SdCardAnalogScaling.EffectiveChannelNumbers(channelNumbers, isShort ? 0 : valueCount);
            return !isShort;
        }

        if (!AnalogDataMask.Fits(mask, valueCount, named?.Count))
        {
            entryChannels = SdCardAnalogScaling.EffectiveChannelNumbers(channelNumbers, 0);
            return false;
        }

        var channels = new int[valueCount];
        for (var i = 0; i < channels.Length; i++)
        {
            var position = AnalogDataMask.TakeNextPosition(ref mask);
            channels[i] = named?[position] ?? position;
        }

        entryChannels = channels;
        return true;
    }

    /// <summary>
    /// The number of analog values a message holds, in whichever form it holds them.
    /// </summary>
    internal static int AnalogValueCountOf(DaqifiOutMessage message) =>
        message.AnalogInDataFloat.Count > 0 ? message.AnalogInDataFloat.Count : message.AnalogInData.Count;

    /// <summary>
    /// Adds <see cref="SdCardParseProgress.RowsSkipped"/> to the reports of one enumeration. The
    /// reader that makes the reports does not know the channels, so it cannot count the messages
    /// whose values have none, and its last report comes before the last message is looked at.
    /// </summary>
    private sealed class SkipCountingProgress(
        IProgress<SdCardParseProgress> inner,
        SdCardParseProgress? lastReport = null) : IProgress<SdCardParseProgress>
    {
        private int _rowsSkipped = lastReport?.RowsSkipped ?? 0;

        /// <summary>Gets the last report made, or the one this was created with.</summary>
        public SdCardParseProgress? LastReport { get; private set; } = lastReport;

        /// <inheritdoc />
        public void Report(SdCardParseProgress value)
        {
            LastReport = _rowsSkipped == 0 ? value : value with { RowsSkipped = _rowsSkipped };
            inner.Report(LastReport);
        }

        /// <summary>Counts one message that was damaged, or whose analog values were left out.</summary>
        public void CountSkipped() => _rowsSkipped++;

        /// <summary>Repeats the last report if messages have been skipped since.</summary>
        public void ReportSkipped()
        {
            if (LastReport is { } last && last.RowsSkipped != _rowsSkipped)
            {
                Report(last);
            }
        }
    }

    /// <summary>
    /// The kinds of sample payload a stream message can carry. Firmware splits one sample period
    /// across one message per kind, so the kinds are what decides whether two messages that share
    /// a timestamp describe one instant or two separate samples.
    /// </summary>
    [Flags]
    private enum StreamPayloadKinds
    {
        /// <summary>No sample payload: the message is a status or configuration message.</summary>
        None = 0,

        /// <summary>
        /// Analog channel readings, as floats or as raw ADC counts. One kind, not two: a log
        /// reports a sample's analog values in one form or the other, and the decoder reads only
        /// the float form when both are present.
        /// </summary>
        Analog = 1,

        /// <summary>Digital port state.</summary>
        Digital = 2,
    }

    /// <summary>
    /// Reports which sample payload kinds a message carries.
    /// </summary>
    private static StreamPayloadKinds PayloadKindsOf(DaqifiOutMessage message)
    {
        var kinds = StreamPayloadKinds.None;

        if (message.AnalogInDataFloat.Count > 0 || message.AnalogInData.Count > 0)
        {
            kinds |= StreamPayloadKinds.Analog;
        }

        if (message.DigitalData.Length > 0)
        {
            kinds |= StreamPayloadKinds.Digital;
        }

        return kinds;
    }

    /// <summary>
    /// Determines whether a message contains stream sample payload fields.
    /// </summary>
    private static bool HasStreamPayload(DaqifiOutMessage message) =>
        PayloadKindsOf(message) != StreamPayloadKinds.None;

    /// <summary>
    /// Combines carry-over bytes with newly read data into a single array.
    /// </summary>
    private static byte[] CombineBuffers(byte[] carry, byte[] buffer, int bytesRead)
    {
        if (carry.Length == 0)
        {
            var result = new byte[bytesRead];
            Array.Copy(buffer, 0, result, 0, bytesRead);
            return result;
        }

        var combined = new byte[carry.Length + bytesRead];
        Array.Copy(carry, 0, combined, 0, carry.Length);
        Array.Copy(buffer, 0, combined, carry.Length, bytesRead);
        return combined;
    }

    /// <summary>
    /// Strips the <c>__END_OF_FILE__</c> marker if it appears at the tail of the data.
    /// </summary>
    private static byte[] StripEndOfFileMarker(byte[] data)
    {
        if (data.Length < EndOfFileMarker.Length)
        {
            return data;
        }

        var tailStart = data.Length - EndOfFileMarker.Length;
        for (var i = 0; i < EndOfFileMarker.Length; i++)
        {
            if (data[tailStart + i] != EndOfFileMarker[i])
            {
                return data;
            }
        }

        var trimmed = new byte[tailStart];
        Array.Copy(data, 0, trimmed, 0, tailStart);
        return trimmed;
    }
}
