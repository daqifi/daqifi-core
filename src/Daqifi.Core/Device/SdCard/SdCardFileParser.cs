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

        // Only the leading messages are examined, never the whole file: firmware states the
        // configuration in the status message or in the first handful of stream messages.
        // No progress is reported for this pass — it is not the caller's read of the file.
        //
        // The scan reads only as far as it has to. It used to read the whole
        // ConfigurationScanMessageLimit window every time and decide afterwards, so the common
        // case — a status message that states everything, which is then used on its own —
        // decoded 512 messages and discarded 511 of them before the caller saw a sample
        // (issue #697). Each break below is a point at which no later message can change the
        // configuration that comes out of this pass.
        SdCardDeviceConfiguration? statusConfig = null;
        var scanner = new ConfigurationScanner();
        var messagesScanned = 0;
        var limit = options.ConfigurationScanMessageLimit;

        await foreach (var message in openMessages(null, ct).WithCancellation(ct).ConfigureAwait(false))
        {
            // Some firmware versions embed config fields (e.g., AnalogInPortNum/TimestampFreq)
            // inside stream messages, so we only treat the first message as a dedicated status
            // message when it has no stream payload.
            if (messagesScanned == 0 && !HasStreamPayload(message))
            {
                statusConfig = ExtractDeviceConfiguration(message);
            }

            messagesScanned++;
            scanner.Add(message);

            // A status message that stated the timestamp clock settles it: the embedded-field
            // scan below is skipped entirely in that case, so what the rest of the file says is
            // never consulted and there is nothing left to read for.
            //
            // Except the width of the data, which takes one entry carrying values — and a status
            // message never carries any. Stopping before that entry left an export with no analog
            // columns when the status message stated no port count (issue #902), and left
            // ObservedAnalogValueCount at 0 when it did (issue #1100): firmware 3.9.1's metadata
            // message states AnalogInPortNum, which is the board's channel count, not how many
            // values an entry holds.
            //
            // An entry whose mask says it is short does not settle the width either, unless the
            // file names its channels: the mask says only how wide the log is at least (#1255).
            if (statusConfig is { TimestampFrequencyHz: not 0 } && scanner.HasSettledAnalogWidth)
            {
                break;
            }

            // Every field the scan can find has been found.
            if (scanner.IsComplete)
            {
                break;
            }

            if (limit > 0 && messagesScanned >= limit)
            {
                break;
            }
        }

        var config = statusConfig;

        // If no dedicated status message was found, or the status message had no TimestampFreq,
        // use the config fields scanned out of the leading messages. Device firmware often embeds
        // config fields (TimestampFreq, DeviceSn, etc.) in streaming data messages rather than
        // writing a separate status header.
        if (config == null || config.TimestampFrequencyHz == 0)
        {
            var scannedConfig = scanner.ToConfiguration();
            if (scannedConfig != null)
            {
                config = MergeConfigurations(config, scannedConfig);
            }
        }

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
            config = MergeConfigurations(config, options.ConfigurationOverride);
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
            RawAdcCodesScaled = config is { FullScaleCount: not 0 }
        };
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

        // Try to parse any remaining carry bytes (may contain a partial final message)
        if (carry.Length > 0 || paddedCut || zeroEndingFrame != null)
        {
            var offset = 0;
            var framesFromCarry = 0;
            var paddingStart = carry.AsSpan().LastIndexOfAnyExcept((byte)0) + 1;

            while (offset < carry.Length)
            {
                var step = parser.TryReadFrame(carry, offset, framesFromCarry > 0, out var frame, out var nextOffset);
                if (step == ProtobufFrameStep.EndOfBuffer)
                {
                    // A damaged length can claim more bytes than the file has left, up to 4 KB of
                    // good samples. No more bytes will come, so look for the samples behind it.
                    var next = FindSamplesBehindDamage(parser, carry, offset + 1);
                    if (next < 0)
                    {
                        break;
                    }

                    offset = next;
                    (progress as SkipCountingProgress)?.CountSkipped();
                    continue;
                }

                // As above: zeros at the end of the file can stand in for the rest of a cut record.
                if (offset < paddingStart && nextOffset < carry.Length
                    && ProtobufMessageParser.StepFrame(
                        carry.AsSpan(0, paddingStart), offset, framesFromCarry > 0, out _, out _)
                        == ProtobufFrameStep.EndOfBuffer)
                {
                    paddedCut = true;
                    break;
                }

                offset = nextOffset;

                if (step != ProtobufFrameStep.Frame)
                {
                    continue;
                }

                framesFromCarry++;
                messagesRead++;
                yield return frame!;
            }

            // EndOfBuffer with bytes still pending means the decoder needs more of a
            // length prefix or payload. Only a real EOF makes that a cut record (#1194).
            // Zero padding and CR LF were consumed by resync. An erased tail of all FF
            // bytes can look like an unfinished varint, so do not flag it either.
            ct.ThrowIfCancellationRequested();
            progress?.Report(new SdCardParseProgress
            {
                BytesRead = totalBytesRead,
                TotalBytes = totalBytes,
                MessagesRead = messagesRead,
                TruncatedFinalRow = paddedCut || carry.AsSpan(offset).ContainsAnyExcept((byte)0xFF)
            });
        }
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

                    // Merge into a copy. A forward-only stream's messages are kept and read again
                    // by the next enumeration, which has to find them as they were decoded (issue
                    // #1274). With two kinds of payload an entry is merged, and copied, once.
                    msg = msg.Clone();

                    // Take the kinds this message adds. The guard above means every assignment
                    // here lands on an empty field, so nothing can be overwritten.
                    if (next.AnalogInDataFloat.Count > 0)
                    {
                        msg.AnalogInDataFloat.AddRange(next.AnalogInDataFloat);
                    }
                    else if (next.AnalogInData.Count > 0)
                    {
                        msg.AnalogInData.AddRange(next.AnalogInData);
                    }

                    if (next.DigitalData.Length > 0)
                    {
                        msg.DigitalData = next.DigitalData;
                    }

                    // Per-channel timestamps ride along with the analog payload they describe.
                    if (msg.AnalogInDataTs.Count == 0 && next.AnalogInDataTs.Count > 0)
                    {
                        msg.AnalogInDataTs.AddRange(next.AnalogInDataTs);
                    }

                    // So does the mask that says which channels that payload holds.
                    if ((nextKinds & StreamPayloadKinds.Analog) != 0)
                    {
                        msg.AnalogInDataMask = next.AnalogInDataMask;
                    }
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

                // Extract analog values (prefer float, fall back to scaled raw int)
                IReadOnlyList<double> analogValues;
                var valueUnit = SdCardAnalogValueUnit.RawAdcCodes;
                if (!channelsKnown)
                {
                    analogValues = Array.Empty<double>();
                }
                else if (msg.AnalogInDataFloat.Count > 0)
                {
                    // Hand-rolled rather than LINQ: this runs once per sample in the file.
                    var floats = msg.AnalogInDataFloat;
                    var converted = new double[floats.Count];
                    for (var v = 0; v < floats.Count; v++)
                    {
                        converted[v] = floats[v];
                    }

                    analogValues = converted;

                    // The device calibrated these itself and they are passed through unchanged,
                    // so they are volts. Left at the RawAdcCodes default, a caller was told a
                    // 2.0 V reading was two ADC counts (issue #1089).
                    valueUnit = SdCardAnalogValueUnit.Volts;
                }
                else if (msg.AnalogInData.Count > 0)
                {
                    // Each code with its own channel's coefficients, not those of the channel at
                    // its position: a log of AI5 alone holds one value per entry (issue #1088).
                    analogValues = SdCardAnalogScaling.ScaleRawAnalogValues(msg.AnalogInData, config, entryChannels);
                }
                else
                {
                    analogValues = Array.Empty<double>();
                }

                // Extract digital data
                var digitalData = 0u;
                if (msg.DigitalData.Length > 0)
                {
                    var bytes = msg.DigitalData.ToByteArray();
                    for (var b = 0; b < bytes.Length && b < 4; b++)
                    {
                        digitalData |= (uint)bytes[b] << (b * 8);
                    }
                }

                // Per-channel timestamps
                IReadOnlyList<uint>? analogTimestamps = channelsKnown && msg.AnalogInDataTs.Count > 0
                    ? msg.AnalogInDataTs.ToArray()
                    : null;

                yield return new SdCardLogEntry
                {
                    Timestamp = timestamp,
                    AnalogValues = analogValues,
                    DigitalData = digitalData,
                    AnalogTimestamps = analogTimestamps,
                    HasDeviceTimestamp = hasDeviceTimestamp,
                    SourceAnalogValueUnit = valueUnit,
                    HasDigitalData = msg.DigitalData.Length > 0,
                    AnalogChannelNumbers = entryChannels
                };
            }
        }

        progress?.ReportSkipped();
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
    private static int AnalogValueCountOf(DaqifiOutMessage message) =>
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
    /// Collects the device configuration fields that firmware may embed in streaming data
    /// messages, keeping the first non-zero value seen for each, and reporting when there is
    /// nothing left to look for.
    /// </summary>
    /// <remarks>
    /// Accumulating message by message rather than over a materialized list is what lets
    /// <see cref="BuildSessionAsync"/> stop reading the moment the answer is settled, instead of
    /// always reading <see cref="SdCardParseOptions.ConfigurationScanMessageLimit"/> messages
    /// first (issue #697).
    /// </remarks>
    private sealed class ConfigurationScanner
    {
        private uint _timestampFreq;
        private uint _analogPortNum;
        private uint _digitalPortNum;
        private ulong _deviceSn;
        private string? _devicePn;
        private string? _fwRev;
        private IReadOnlyList<(double Slope, double Offset)>? _calibration;
        private uint _resolution;
        private IReadOnlyList<double>? _portRange;
        private IReadOnlyList<double>? _internalScaleM;
        private IReadOnlyList<int>? _analogChannelNumbers;
        private int _maxAnalogValueCount;
        private bool _hasFullAnalogMessage;

        /// <summary>
        /// Gets the widest analog payload any scanned message carried, which is how many analog
        /// columns an export of this log needs when nothing states a port count (issue #902). When
        /// the file names its channels it is at least their number, because a message can be
        /// missing one (issue #1255).
        /// </summary>
        /// <remarks>
        /// Only the file's own list counts. A caller compares this with the list it passed in to
        /// tell whether that list belongs to the log, so that list must not change it.
        /// </remarks>
        public int AnalogWidth => _maxAnalogValueCount == 0
            ? 0
            : Math.Max(_maxAnalogValueCount, _analogChannelNumbers?.Count ?? 0);

        /// <summary>
        /// Gets a value indicating whether <see cref="AnalogWidth"/> is known: from a message with
        /// analog values and no mask, which is a full one, or from any message with analog values
        /// once the file has named its channels. A stated port count does not
        /// settle this: it is the board's channel count, not how many values an entry holds.
        /// </summary>
        public bool HasSettledAnalogWidth =>
            _hasFullAnalogMessage || (_maxAnalogValueCount != 0 && _analogChannelNumbers != null);

        /// <summary>
        /// Gets the channel numbers of the enabled analog channels, in ascending order, from the
        /// first message whose <c>analog_in_port_enabled</c> mask names at least one, or
        /// <c>null</c> when none did.
        /// </summary>
        public IReadOnlyList<int>? AnalogChannelNumbers => _analogChannelNumbers;

        /// <summary>
        /// Gets a value indicating whether every field has been found, so no further message
        /// can change the result.
        /// </summary>
        public bool IsComplete =>
            HasSettledAnalogWidth &&
            _timestampFreq != 0 && _analogPortNum != 0 && _digitalPortNum != 0 &&
            _deviceSn != 0 && _devicePn != null && _fwRev != null && _calibration != null &&
            _resolution != 0 && _portRange != null && _internalScaleM != null;

        /// <summary>
        /// Takes whichever configuration fields <paramref name="msg"/> states and that have not
        /// been seen already.
        /// </summary>
        public void Add(DaqifiOutMessage msg)
        {
            // Read from the payload, not from a configuration field: this is what the data
            // carries, and it is the only width a log that states no port count has. The widest
            // payload wins rather than the first, so a short leading message cannot narrow the
            // export below the log's real width.
            var analogValues = AnalogValueCountOf(msg);
            if (analogValues > 0 && msg.AnalogInDataMask == 0)
            {
                _hasFullAnalogMessage = true;
            }
            else if (analogValues > 0 && AnalogDataMask.Fits(msg.AnalogInDataMask, analogValues, null))
            {
                // A message that says it is short is at least as wide as the last channel it has.
                analogValues = AnalogDataMask.HighestPosition(msg.AnalogInDataMask) + 1;
            }

            if (analogValues > _maxAnalogValueCount)
            {
                _maxAnalogValueCount = analogValues;
            }

            if (_timestampFreq == 0 && msg.TimestampFreq != 0)
            {
                _timestampFreq = msg.TimestampFreq;
            }

            if (_analogPortNum == 0 && msg.AnalogInPortNum != 0)
            {
                _analogPortNum = msg.AnalogInPortNum;
            }

            if (_digitalPortNum == 0 && msg.DigitalPortNum != 0)
            {
                _digitalPortNum = msg.DigitalPortNum;
            }

            if (_deviceSn == 0 && msg.DeviceSn != 0)
            {
                _deviceSn = msg.DeviceSn;
            }

            if (_devicePn == null && !string.IsNullOrEmpty(msg.DevicePn))
            {
                _devicePn = msg.DevicePn;
            }

            if (_fwRev == null && !string.IsNullOrEmpty(msg.DeviceFwRev))
            {
                _fwRev = msg.DeviceFwRev;
            }

            if (_calibration == null && msg.AnalogInCalM.Count > 0 && msg.AnalogInCalB.Count > 0)
            {
                var count = Math.Min(msg.AnalogInCalM.Count, msg.AnalogInCalB.Count);
                var cal = new (double, double)[count];
                for (var i = 0; i < count; i++)
                {
                    cal[i] = (msg.AnalogInCalM[i], msg.AnalogInCalB[i]);
                }

                _calibration = cal;
            }

            if (_resolution == 0 && msg.AnalogInRes != 0)
            {
                _resolution = msg.AnalogInRes;
            }

            if (_portRange == null && msg.AnalogInPortRange.Count > 0)
            {
                _portRange = msg.AnalogInPortRange.Select(v => (double)v).ToArray();
            }

            if (_internalScaleM == null && msg.AnalogInIntScaleM.Count > 0)
            {
                _internalScaleM = msg.AnalogInIntScaleM.Select(v => (double)v).ToArray();
            }

            if (_analogChannelNumbers == null && msg.AnalogInPortEnabled.Length > 0)
            {
                // Bit N of the mask is channel N, least significant bit of the first byte first —
                // the encoding the live status message uses (StatusChannelPopulator). Values are
                // written in ascending channel order, so the set bits in order are the channel of
                // each value. A mask with no bit set names nothing and is not taken.
                var mask = msg.AnalogInPortEnabled;
                var channels = new List<int>();
                for (var bit = 0; bit < mask.Length * 8; bit++)
                {
                    if ((mask[bit / 8] & (1 << (bit % 8))) != 0)
                    {
                        channels.Add(bit);
                    }
                }

                if (channels.Count > 0)
                {
                    _analogChannelNumbers = channels.ToArray();
                }
            }
        }

        /// <summary>
        /// Returns what was found, or <c>null</c> when no message stated a single field.
        /// </summary>
        public SdCardDeviceConfiguration? ToConfiguration()
        {
            // Only return a config if we found at least one meaningful field
            if (_timestampFreq == 0 && _analogPortNum == 0 && _digitalPortNum == 0 &&
                _deviceSn == 0 && _devicePn == null && _fwRev == null && _calibration == null &&
                _resolution == 0 && _portRange == null && _internalScaleM == null)
            {
                return null;
            }

            return new SdCardDeviceConfiguration
            {
                AnalogPortCount = (int)_analogPortNum,
                DigitalPortCount = (int)_digitalPortNum,
                TimestampFrequencyHz = _timestampFreq,
                DeviceSerialNumber = _deviceSn != 0 ? _deviceSn.ToString() : null,
                DevicePartNumber = _devicePn,
                FirmwareVersion = _fwRev,
                CalibrationValues = _calibration,
                FullScaleCount = _resolution,
                PortRange = _portRange,
                InternalScaleM = _internalScaleM
            };
        }
    }

    /// <summary>
    /// Merges two configurations, preferring non-zero/non-null values from the primary config,
    /// falling back to values from the scanned config.
    /// </summary>
    private static SdCardDeviceConfiguration MergeConfigurations(
        SdCardDeviceConfiguration? primary,
        SdCardDeviceConfiguration scanned)
    {
        if (primary == null)
        {
            return scanned;
        }

        return new SdCardDeviceConfiguration
        {
            AnalogPortCount = primary.AnalogPortCount != 0 ? primary.AnalogPortCount : scanned.AnalogPortCount,
            DigitalPortCount = primary.DigitalPortCount != 0 ? primary.DigitalPortCount : scanned.DigitalPortCount,
            TimestampFrequencyHz = primary.TimestampFrequencyHz != 0 ? primary.TimestampFrequencyHz : scanned.TimestampFrequencyHz,
            DeviceSerialNumber = primary.DeviceSerialNumber ?? scanned.DeviceSerialNumber,
            DevicePartNumber = !string.IsNullOrEmpty(primary.DevicePartNumber)
                ? primary.DevicePartNumber
                : scanned.DevicePartNumber,
            FirmwareVersion = !string.IsNullOrEmpty(primary.FirmwareVersion)
                ? primary.FirmwareVersion
                : scanned.FirmwareVersion,
            CalibrationValues = primary.CalibrationValues ?? scanned.CalibrationValues,
            FullScaleCount = primary.FullScaleCount != 0 ? primary.FullScaleCount : scanned.FullScaleCount,
            PortRange = primary.PortRange ?? scanned.PortRange,
            InternalScaleM = primary.InternalScaleM ?? scanned.InternalScaleM
        };
    }

    /// <summary>
    /// Extracts device configuration from a status message.
    /// </summary>
    private static SdCardDeviceConfiguration ExtractDeviceConfiguration(DaqifiOutMessage statusMessage)
    {
        // Extract calibration values if present
        IReadOnlyList<(double Slope, double Offset)>? calibration = null;
        if (statusMessage.AnalogInCalM.Count > 0 && statusMessage.AnalogInCalB.Count > 0)
        {
            var count = Math.Min(statusMessage.AnalogInCalM.Count, statusMessage.AnalogInCalB.Count);
            var cal = new (double, double)[count];
            for (var i = 0; i < count; i++)
            {
                cal[i] = (statusMessage.AnalogInCalM[i], statusMessage.AnalogInCalB[i]);
            }

            calibration = cal;
        }

        var portRange = statusMessage.AnalogInPortRange.Count > 0
            ? statusMessage.AnalogInPortRange.Select(v => (double)v).ToArray()
            : null;

        var internalScaleM = statusMessage.AnalogInIntScaleM.Count > 0
            ? statusMessage.AnalogInIntScaleM.Select(v => (double)v).ToArray()
            : null;

        return new SdCardDeviceConfiguration
        {
            AnalogPortCount = (int)statusMessage.AnalogInPortNum,
            DigitalPortCount = (int)statusMessage.DigitalPortNum,
            TimestampFrequencyHz = statusMessage.TimestampFreq,
            DeviceSerialNumber = statusMessage.DeviceSn != 0 ? statusMessage.DeviceSn.ToString() : null,
            DevicePartNumber = statusMessage.DevicePn,
            FirmwareVersion = statusMessage.DeviceFwRev,
            CalibrationValues = calibration,
            FullScaleCount = statusMessage.AnalogInRes,
            PortRange = portRange,
            InternalScaleM = internalScaleM
        };
    }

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
