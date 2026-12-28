using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Parses SD card log <c>.json</c> files produced by DAQiFi firmware.
/// <para>
/// The firmware writes the log as a stream of JSON objects rather than one object per line
/// (<c>JSON_Encoder.c</c>):
/// </para>
/// <list type="bullet">
///   <item><description>A one-line metadata header, <c>{"meta":{"dev":...,"sn":...,"tick_hz":...}}</c>,
///   written once at the start of a session. Firmware 3.10.0 adds <c>"units"</c>.</description></item>
///   <item><description>Sample objects that open with a bare <c>{</c> and spend one line on each
///   field: <c>"ts"</c>, then <c>"ai":[{"ch":0,"val":...},...]</c> with one entry per enabled
///   channel, plus an optional <c>"di"</c> array of digital samples.</description></item>
///   <item><description>Several samples queued at one encoder call go into a single object as
///   repeated <c>"ts"</c> and <c>"ai"</c> keys.</description></item>
/// </list>
/// <para>
/// The older one-line shape, <c>{"ts":...,"analog":[...],"digital":"hex"}</c>, still parses,
/// whatever order its fields come in.
/// </para>
/// <para>
/// One rule covers every shape, rather than a case for each: <b>every reading an object states
/// is a sample</b>. An <c>"ai"</c> array is a sample; so is each entry of a <c>"di"</c> array,
/// which is a reading at a time of its own and needs no analog reading beside it. Field order
/// matters only where the firmware's repeated <c>"ts"</c>/<c>"ai"</c> keys make order the one
/// thing that pairs a reading with its time, so a legacy object parses in any order. And a
/// damaged object costs one object, not the rest of the file
/// (<see cref="SdCardJsonObjectReader"/>). The loss is reported: damaged objects are counted in
/// <see cref="SdCardParseProgress.RowsSkipped"/>, and an object the file ends inside sets
/// <see cref="SdCardParseProgress.TruncatedFinalRow"/>.
/// </para>
/// <para>
/// An analog value is not always a raw ADC code (issue #1234). The header's <c>"units"</c> says
/// what the values are: <c>"V"</c>, <c>"mV"</c> or <c>"raw"</c>. A log without it (firmware 3.9.1
/// and older) is read with the CSV parser's rule: a decimal point means volts, and
/// <see cref="SdCardParseOptions.IntegerValueUnits"/> says what a whole number means. Every entry
/// reports the unit in <see cref="SdCardLogEntry.SourceAnalogValueUnit"/>. A header that states
/// a unit this version does not know, and a sample that mixes the two number forms in a log that
/// states none, are refused with <see cref="InvalidDataException"/>: by the parse itself up to the
/// first analog reading with a finite value, and after it when <see cref="SdCardLogSession.Samples"/> is enumerated.
/// See <see cref="SdCardAnalogValueUnitRule"/>.
/// </para>
/// <para>
/// Firmware 3.9.0 and newer write <c>"val":null</c> for a sample that was taken and read non-finite.
/// It is reported as NaN, and the other channels keep their readings (issue #1282). It states no
/// unit. An entry with no finite value has the unit of the last reading before it that has one, and
/// at the start of the file the unit of the first such reading after it. If the file has none, it
/// has the unit of whole numbers.
/// </para>
/// </summary>
internal sealed class SdCardJsonFileParser
{
    /// <summary>
    /// How many analog readings after the first with no <c>null</c> are read to find the channels of
    /// the log. The same number of messages as the scan of a <c>.bin</c> log reads by default.
    /// </summary>
    private const int ChannelScanReadingLimit = 512;

    /// <summary>
    /// Parses an SD card JSON log file from a <see cref="Stream"/>.
    /// </summary>
    /// <param name="fileStream">A readable stream containing the JSON log data.</param>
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

        return await SdCardTextFileSource.ParseAsync(
            fileStream,
            ct,
            (openLines, totalBytes, token) => BuildSessionAsync(openLines, totalBytes, fileName, options, token))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Parses an SD card JSON log file from a file path.
    /// </summary>
    /// <param name="filePath">The path to the JSON log file.</param>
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

        return await SdCardTextFileSource.ParseFileAsync(
            filePath,
            options.BufferSize,
            ct,
            (openLines, totalBytes, token) => BuildSessionAsync(openLines, totalBytes, Path.GetFileName(filePath), options, token))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the metadata header and the first sample-bearing object to settle the layout, then
    /// hands the session a sample iterator that re-reads the file lazily rather than holding its
    /// objects in memory.
    /// </summary>
    private static async Task<SdCardLogSession> BuildSessionAsync(
        Func<CancellationToken, IAsyncEnumerable<SdCardLogLine>> openLines,
        Func<long> totalBytes,
        string fileName,
        SdCardParseOptions options,
        CancellationToken ct)
    {
        var fileCreatedDate = options.SessionStartTime
                              ?? SdCardFileListParser.TryParseDateFromLogFileName(fileName);

        var header = await ReadHeaderAsync(openLines, options.IntegerValueUnits, ct).ConfigureAwait(false);

        // Anchored once, here, rather than inside the iterator: a session whose samples can
        // be enumerated more than once must not shift its timestamps between reads when the
        // file name carries no date.
        var baseTime = fileCreatedDate ?? DateTime.UtcNow;

        if (!header.SawAnyObject)
        {
            // No object to take a sample from. Unless the file is empty, enumerating it still
            // has a loss to report.
            return new SdCardLogSession(
                fileName,
                fileCreatedDate,
                null,
                header.SawLoss
                    ? SdCardTimestampReconstructor.ReadAsync(
                        header.Config.TimestampFrequencyHz,
                        clock => ParseJsonObjects(
                            openLines,
                            totalBytes,
                            header.Config,
                            null,
                            baseTime,
                            null,
                            options.IntegerValueUnits,
                            options.Progress,
                            clock,
                            ct),
                        ct)
                    : SdCardTextFileSource.EmptySamples());
        }

        // An override from another board must not fill this log's gaps with that board's
        // calibration (issue #1100).
        SdCardConfigurationMerge.ThrowIfSerialMismatch(header.Config.DeviceSerialNumber, options.ConfigurationOverride);

        var config = SdCardConfigurationMerge.Merge(header.Config, options.ConfigurationOverride);

        var (timestampFrequency, timestampSource) = SdCardTimestampFrequencyResolver.Resolve(
            header.Config.TimestampFrequencyHz,
            options.ConfigurationOverride?.TimestampFrequencyHz ?? 0u,
            options.FallbackTimestampFrequencyHz);

        config = config with { TimestampFrequencyHz = timestampFrequency };

        // Each "ai" entry names its channel in "ch", and that wins, sample by sample. The
        // caller's list covers the legacy "analog" array, which names none.
        var optionChannels = options.AnalogChannelNumbers?.ToArray();

        var samples = SdCardTimestampReconstructor.ReadAsync(
            config.TimestampFrequencyHz,
            clock => ParseJsonObjects(
                openLines,
                totalBytes,
                config,
                optionChannels,
                baseTime,
                header.FirstAnalogValueUnit,
                options.IntegerValueUnits,
                options.Progress,
                clock,
                ct),
            ct);

        return new SdCardLogSession(fileName, fileCreatedDate, config, samples)
        {
            TimestampFrequencyHz = timestampFrequency,
            TimestampFrequencySource = timestampSource,
            AnalogChannelNumbers = header.AnalogChannelNumbers ?? optionChannels,
            RawAdcCodesScaled = config.FullScaleCount != 0,
            ObservedAnalogValueCount = header.Config.AnalogPortCount,
            FirstAnalogValueUnit = header.FirstAnalogValueUnit
        };
    }

    /// <summary>
    /// What the preamble states: whether the file holds anything at all, and the device context
    /// the file itself supplies.
    /// </summary>
    /// <param name="SawAnyObject">Whether the file contained any complete JSON object.</param>
    /// <param name="SawLoss">Whether the part read held an object that was damaged or cut off.</param>
    /// <param name="Config">Device metadata and channel layout stated by the file itself.</param>
    /// <param name="AnalogChannelNumbers">
    /// The channels the analog readings that were read name in <c>"ch"</c>, or <c>null</c> when
    /// they name none.
    /// </param>
    /// <param name="FirstAnalogValueUnit">
    /// The unit of the first analog reading that has one: the unit the file states, or the form of
    /// the first finite value. <c>null</c> when there is neither.
    /// </param>
    private sealed record JsonHeader(
        bool SawAnyObject,
        bool SawLoss,
        SdCardDeviceConfiguration Config,
        IReadOnlyList<int>? AnalogChannelNumbers,
        SdCardAnalogValueUnit? FirstAnalogValueUnit);

    /// <summary>
    /// Reads the metadata header and the start of the log, for its unit and its analog channels. It
    /// keeps no objects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The unit comes from the first reading with a finite value; one without holds no evidence for
    /// it. A caller can take the unit of the log from here, so there is no limit to how far this
    /// reads on: a wrong unit after a limit would cost it every later reading.
    /// </para>
    /// <para>
    /// The channels come from the first reading in which every value is finite, those before it, and
    /// the <see cref="ChannelScanReadingLimit"/> after it. The header does not state them, and the
    /// firmware leaves a channel with no sample out of its reading: firmware older than 3.8.0 can do
    /// that to all but one channel of the first reading of a log. This has a limit because nothing in
    /// the file says when every channel has been seen. The limit counts only from a reading with no
    /// <c>null</c>: versions that refused a reading with one got the channels from there, however far
    /// in it was, and a log must not lose a column it had. So a log with a <c>null</c> in every
    /// reading is read through once here, keeping nothing.
    /// </para>
    /// </remarks>
    private static async Task<JsonHeader> ReadHeaderAsync(
        Func<CancellationToken, IAsyncEnumerable<SdCardLogLine>> openLines,
        SdCardIntegerValueUnits? integerValueUnits,
        CancellationToken ct)
    {
        string? deviceName = null;
        string? serialNumber = null;

        // File-stated frequency only. The device override and the caller's fallback are applied
        // afterwards, in that order, so that a connected device's real clock beats a fallback
        // guess instead of losing to it.
        var timestampFrequency = 0u;
        var widestReading = 0;
        List<int>? analogChannelNumbers = null;
        SdCardAnalogValueUnit? statedUnit = null;
        SdCardAnalogValueUnit? firstAnalogValueUnit = null;
        var sawAnyObject = false;
        var sawLoss = false;
        var sawFiniteReading = false;
        var sawReadingWithoutNull = false;
        var readingsAfterThat = 0;

        await foreach (var jsonObject in SdCardJsonObjectReader.ReadObjectsAsync(openLines, ct)
                           .WithCancellation(ct)
                           .ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            if (jsonObject.Kind != SdCardJsonObjectKind.Complete)
            {
                sawLoss = true;
                continue;
            }

            sawAnyObject = true;

            var parsed = TryReadObject(jsonObject.Text, digitalState: null);
            if (parsed == null)
            {
                continue;
            }

            // A later header belongs to another recording joined to this one, and speaks for its own
            // part only.
            if (parsed.Meta != null && sawReadingWithoutNull)
            {
                break;
            }

            if (parsed.Meta != null && !sawFiniteReading)
            {
                deviceName = parsed.Meta.DeviceName;
                serialNumber = parsed.Meta.SerialNumber;
                timestampFrequency = parsed.Meta.TickHz;
                statedUnit = StatedUnit(parsed.Meta);
            }

            // A digital-only sample states no analog layout, so keep reading until a reading
            // does. A log with no analog readings at all is read through here, which costs one
            // pass over a file that holds nothing else to find.
            foreach (var sample in parsed.Samples)
            {
                var reading = sample.Analog;
                if (reading.Values.Count == 0)
                {
                    continue;
                }

                widestReading = Math.Max(widestReading, reading.Values.Count);
                analogChannelNumbers = Union(analogChannelNumbers, reading.Channels);

                if (!sawFiniteReading)
                {
                    sawFiniteReading = reading.FiniteValueCount > 0;
                    firstAnalogValueUnit ??= sawFiniteReading
                        ? ResolveUnit(statedUnit, null, reading, integerValueUnits, jsonObject.Text)
                        : statedUnit;
                }

                if (sawReadingWithoutNull)
                {
                    readingsAfterThat++;
                }
                else
                {
                    sawReadingWithoutNull = reading.FiniteValueCount == reading.Values.Count;
                }
            }

            if (readingsAfterThat >= ChannelScanReadingLimit)
            {
                break;
            }
        }

        var config = new SdCardDeviceConfiguration
        {
            AnalogPortCount = analogChannelNumbers?.Count ?? widestReading,
            DigitalPortCount = 0,  // The firmware's log states no digital port count.
            TimestampFrequencyHz = timestampFrequency,
            DeviceSerialNumber = serialNumber,
            DevicePartNumber = deviceName,
            FirmwareVersion = null,
            CalibrationValues = null
        };

        return new JsonHeader(sawAnyObject, sawLoss, config, analogChannelNumbers, firstAnalogValueUnit);
    }

    /// <summary>
    /// Adds the channels a reading names to those the readings before it named. The order of the
    /// first reading is kept unless a later one adds a channel, and is then ascending, as in the file.
    /// </summary>
    private static List<int>? Union(List<int>? known, IReadOnlyList<int>? named)
    {
        if (named == null)
        {
            return known;
        }

        if (known == null)
        {
            return [.. named];
        }

        var knownCount = known.Count;
        foreach (var channel in named)
        {
            if (!known.Contains(channel))
            {
                known.Add(channel);
            }
        }

        if (known.Count > knownCount)
        {
            known.Sort();
        }

        return known;
    }

    /// <summary>The unit a header states, or <c>null</c> when it states none.</summary>
    private static SdCardAnalogValueUnit? StatedUnit(JsonMeta meta) =>
        meta.Units is { } units ? SdCardAnalogValueUnitRule.FromStatedName(units) : null;

    /// <summary>
    /// The unit of one reading, by the same rule as a CSV row (issue #1234).
    /// </summary>
    private static SdCardAnalogValueUnit ResolveUnit(
        SdCardAnalogValueUnit? statedUnit,
        SdCardAnalogValueUnit? knownUnit,
        JsonAnalogReading reading,
        SdCardIntegerValueUnits? integerValueUnits,
        string objectText) =>
        SdCardAnalogValueUnitRule.Resolve(
            statedUnit,
            knownUnit,
            reading.FiniteValueCount,
            reading.DecimalFormCount,
            integerValueUnits,
            objectText);

    private static async IAsyncEnumerable<SdCardLogEntry> ParseJsonObjects(
        Func<CancellationToken, IAsyncEnumerable<SdCardLogLine>> openLines,
        Func<long> totalBytesProvider,
        SdCardDeviceConfiguration config,
        IReadOnlyList<int>? optionChannels,
        DateTime baseTime,
        SdCardAnalogValueUnit? leadingUnit,
        SdCardIntegerValueUnits? integerValueUnits,
        IProgress<SdCardParseProgress>? progress,
        SdCardTimestampReconstructor timestampReconstructor,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var samplesProduced = 0;
        var bytesRead = 0L;
        var totalBytes = totalBytesProvider();
        var objectsSkipped = 0;
        var truncatedFinalObject = false;

        // Whether what is being read may still be the rest of an object already counted as lost,
        // so that one damaged object counts once however many pieces it leaves.
        var insideLoss = false;

        // The firmware writes "di" only when digital samples are queued, so an object can carry
        // analog samples and no digital report at all. A digital line holds its level until the
        // next report, so the last reported state carries forward. Null until the log has
        // reported one, so a log with no digital port is not read as every line low.
        uint? digitalState = null;

        var previousWasDigitalOnly = false;

        // The unit the header in force states, or null when it states none.
        SdCardAnalogValueUnit? statedUnit = null;

        // The unit of the last reading with a finite value, for the entries that have none.
        var knownUnit = leadingUnit;

        await foreach (var jsonObject in SdCardJsonObjectReader.ReadObjectsAsync(openLines, ct)
                           .WithCancellation(ct)
                           .ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            bytesRead = jsonObject.BytesRead;

            if (jsonObject.Kind == SdCardJsonObjectKind.CutOff)
            {
                truncatedFinalObject = true;
                continue;
            }

            var parsed = jsonObject.Kind == SdCardJsonObjectKind.Complete
                ? TryReadObject(jsonObject.Text, digitalState)
                : null;
            if (parsed == null)
            {
                // Skip the object so the rest of the file still imports, but count it, unless it
                // is a piece of one counted already.
                var isPiece = jsonObject.Kind == SdCardJsonObjectKind.Fragment
                    || (jsonObject.Kind == SdCardJsonObjectKind.Complete
                        && !SdCardJsonObjectReader.StartsLikeALogObject(jsonObject.Text));
                if (!isPiece || !insideLoss)
                {
                    objectsSkipped++;
                }

                insideLoss = true;
                continue;
            }

            if (parsed.LostReading)
            {
                objectsSkipped++;
                insideLoss = true;
            }
            else if (parsed.Meta != null || parsed.Samples.Count > 0)
            {
                insideLoss = false;
            }

            digitalState = parsed.DigitalState;

            if (parsed.Meta != null)
            {
                statedUnit = StatedUnit(parsed.Meta);
            }

            foreach (var sample in parsed.Samples)
            {
                var valueUnit = ResolveUnit(statedUnit, knownUnit, sample.Analog, integerValueUnits, jsonObject.Text);
                if (sample.Analog.FiniteValueCount > 0)
                {
                    knownUnit = valueUnit;
                }

                // Scale raw ADC values with each value's own channel calibration: the "ch" the
                // file names, not the position in the array (issue #1088). Each reading names
                // its own channels, so the entry carries them: two readings need not share one.
                var channelNumbers = sample.Analog.Channels ?? optionChannels;
                var analogValues = SdCardAnalogScaling.ToVolts(
                    sample.Analog.Values,
                    valueUnit,
                    config,
                    channelNumbers);

                // Reconstruct absolute timestamp. When the encoder has a backlog, the firmware
                // writes digital readings ahead of older analog ones, and before 3.9.0 it can
                // write one digital reading ahead of another. So, as in the CSV and .bin parsers,
                // the count can go back a little next to a digital-only sample, and that is no
                // wraparound. Two samples with analog values always count forward.
                var isDigitalOnly = sample.Analog.Values.Count == 0;
                var hasDeviceTimestamp = timestampReconstructor.HasDeviceClock;
                var absoluteTime = hasDeviceTimestamp
                    ? timestampReconstructor.Advance(
                        sample.Timestamp, baseTime, mayStepBack: isDigitalOnly || previousWasDigitalOnly)
                    : baseTime;
                previousWasDigitalOnly = isDigitalOnly;

                yield return new SdCardLogEntry
                {
                    Timestamp = absoluteTime,
                    AnalogValues = analogValues,
                    DigitalData = sample.DigitalData ?? 0u,
                    AnalogTimestamps = null,
                    HasDeviceTimestamp = hasDeviceTimestamp,
                    SourceAnalogValueUnit = valueUnit,
                    HasDigitalData = sample.DigitalData.HasValue,
                    AnalogChannelNumbers = SdCardAnalogScaling.EffectiveChannelNumbers(channelNumbers, analogValues.Count)
                };

                samplesProduced++;

                // Report progress every 100 samples for efficiency
                if (samplesProduced % 100 == 0 && progress != null)
                {
                    progress.Report(new SdCardParseProgress
                    {
                        BytesRead = bytesRead,
                        TotalBytes = totalBytes,
                        MessagesRead = samplesProduced,
                        RowsSkipped = objectsSkipped
                    });
                }
            }
        }

        // Final progress report
        progress?.Report(new SdCardParseProgress
        {
            BytesRead = bytesRead,
            TotalBytes = totalBytes,
            MessagesRead = samplesProduced,
            RowsSkipped = objectsSkipped,
            TruncatedFinalRow = truncatedFinalObject
        });
    }

    /// <summary>The device context a <c>"meta"</c> header states.</summary>
    /// <param name="DeviceName">The <c>"dev"</c> value, for example <c>Nyquist 1</c>.</param>
    /// <param name="SerialNumber">
    /// The <c>"sn"</c> value, kept exactly as written. The firmware formats it as 16 hex digits
    /// in both the JSON and the CSV log, and the CSV parser reports it the same way.
    /// </param>
    /// <param name="TickHz">The <c>"tick_hz"</c> value, or zero when the header states none.</param>
    /// <param name="Units">
    /// The <c>"units"</c> value, exactly as written, or <c>null</c> when the header states none:
    /// firmware 3.9.1 and older.
    /// </param>
    private sealed record JsonMeta(string? DeviceName, string? SerialNumber, uint TickHz, string? Units);

    /// <summary>One analog reading: the values of one <c>"ai"</c> or <c>"analog"</c> array.</summary>
    /// <param name="Values">
    /// The channel values, in the order the file states them. The firmware writes one entry
    /// per enabled channel, in ascending channel order, and names the channel in each entry's
    /// <c>"ch"</c> field.
    /// </param>
    /// <param name="Channels">
    /// The <c>"ch"</c> of each value, or <c>null</c> when the reading names no channels — the
    /// legacy <c>"analog"</c> array, or an <c>"ai"</c> entry without a usable <c>"ch"</c>. It is
    /// all or nothing, because a partial list could pair a value with the wrong channel.
    /// </param>
    /// <param name="FiniteValueCount">How many of the values are finite, and so state a unit.</param>
    /// <param name="DecimalFormCount">
    /// How many of those the file writes with a decimal point or an exponent. Taken from the
    /// text, because <c>245</c> and <c>245.0</c> parse to the same number and mean different units.
    /// </param>
    private sealed record JsonAnalogReading(
        IReadOnlyList<double> Values,
        IReadOnlyList<int>? Channels,
        int FiniteValueCount,
        int DecimalFormCount)
    {
        /// <summary>The reading of a digital-only sample: no values at all.</summary>
        internal static readonly JsonAnalogReading None = new(Array.Empty<double>(), null, 0, 0);
    }

    /// <summary>One sample read out of a JSON object, before scaling.</summary>
    /// <param name="Timestamp">The raw device tick count.</param>
    /// <param name="Analog">The analog reading.</param>
    /// <param name="DigitalData">
    /// The digital state in force when this sample was taken, or <c>null</c> when the log has
    /// reported none by then.
    /// </param>
    private sealed record JsonSample(
        uint Timestamp,
        JsonAnalogReading Analog,
        uint? DigitalData);

    /// <summary>One digital reading: the state a port was left in, and when.</summary>
    /// <param name="Timestamp">The raw device tick the reading was taken on.</param>
    /// <param name="State">The port state the entry reports.</param>
    private readonly record struct JsonDigitalReading(uint Timestamp, uint State);

    /// <summary>Everything one JSON object contributed.</summary>
    /// <param name="Meta">The metadata header, when this object was one.</param>
    /// <param name="Samples">The samples the object states, in order.</param>
    /// <param name="DigitalState">
    /// The digital state to carry into the next object, or <c>null</c> when none has been reported.
    /// </param>
    /// <param name="LostReading">
    /// Whether the object states a reading that <paramref name="Samples"/> does not hold as the
    /// device took it, because its value, its time or its channel cannot be read.
    /// </param>
    private sealed record JsonObjectContent(
        JsonMeta? Meta,
        IReadOnlyList<JsonSample> Samples,
        uint? DigitalState,
        bool LostReading);

    /// <summary>
    /// Reads one complete JSON object.
    /// </summary>
    /// <param name="objectText">The object text, as the object reader produced it.</param>
    /// <param name="digitalState">The digital state carried in from earlier objects.</param>
    /// <returns>What the object contributed, or <c>null</c> when it is not usable JSON.</returns>
    /// <remarks>
    /// <para>
    /// The properties are walked in the order the file states them, because the firmware packs
    /// several samples into one object as repeated <c>"ts"</c> and <c>"ai"</c> keys and only
    /// their order says which reading belongs to which timestamp. Order is the tie-breaker and
    /// not the rule, though: a field only ends the sample before it when it would overwrite a
    /// slot that sample has already filled, so a legacy object states its fields in any order
    /// and still reads as one sample.
    /// </para>
    /// <para>
    /// Every reading becomes a sample. An <c>"ai"</c> array is one; so is each entry of a
    /// <c>"di"</c> array, which the firmware times as <c>StreamTrigStamp - sampleTime</c>
    /// (<c>JSON_Encoder.c</c>) and which therefore has a tick of its own — a digital reading on
    /// an analog sample's tick is carried by that sample, and one on any other tick is a sample
    /// with no analog values, as the binary parser's digital-only messages already are. A
    /// trigger stamp with no reading against it is still not a sample.
    /// </para>
    /// </remarks>
    private static JsonObjectContent? TryReadObject(string objectText, uint? digitalState)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(objectText);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonMeta? meta = null;
            var analogReadings = new List<(uint Timestamp, JsonAnalogReading Reading)>();
            var digitalReadings = new List<JsonDigitalReading>();

            // The legacy "digital" hex string belongs to its own object: that shape puts one
            // self-contained sample on each line, so an object that states no digital field
            // states a state of zero rather than inheriting one. Only the firmware's "di"
            // reports carry forward, in digitalState.
            var baselineDigital = digitalState;

            // The first timestamp the object states, which every tick in it is ordered against.
            uint? reference = null;

            // The timestamp a "di" array's offsets are stated against: the trigger stamp the
            // firmware writes ahead of the array.
            uint? trigger = null;

            uint? pendingTimestamp = null;
            JsonAnalogReading? pendingAnalog = null;
            var lostReading = false;
            var statesDigital = false;

            void CloseReading(bool keepTimestamp)
            {
                if (pendingTimestamp != null && pendingAnalog != null)
                {
                    analogReadings.Add((pendingTimestamp.Value, pendingAnalog));
                }

                // A reading with no usable time is dropped.
                lostReading |= pendingTimestamp == null && pendingAnalog != null;

                pendingAnalog = null;
                if (!keepTimestamp)
                {
                    pendingTimestamp = null;
                }
            }

            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "meta":
                        meta = ReadMeta(property.Value);
                        break;

                    case "ts":
                        // Only a second timestamp ends the sample before it. A first one, after
                        // the readings it belongs to, simply names their time.
                        if (pendingTimestamp != null)
                        {
                            CloseReading(keepTimestamp: false);
                        }

                        if (property.Value.ValueKind == JsonValueKind.Number
                            && property.Value.TryGetUInt32(out var timestamp))
                        {
                            pendingTimestamp = timestamp;
                            trigger = timestamp;
                            reference ??= timestamp;
                        }
                        else
                        {
                            // Whichever reading it times, analog or digital, is lost, even when
                            // the object states another time that can be read.
                            lostReading = true;
                            pendingTimestamp = null;
                        }

                        break;

                    case "ai":
                        if (pendingAnalog != null)
                        {
                            CloseReading(keepTimestamp: true);
                        }

                        pendingAnalog = TryReadAnalogObjects(property.Value);
                        lostReading |= pendingAnalog?.Channels == null;
                        break;

                    case "analog":
                        if (pendingAnalog != null)
                        {
                            CloseReading(keepTimestamp: true);
                        }

                        pendingAnalog = TryReadAnalogNumbers(property.Value);
                        lostReading |= pendingAnalog == null;
                        break;

                    case "di":
                        statesDigital = true;
                        lostReading |= !ReadDigitalReadings(
                            property.Value,
                            trigger,
                            digitalReadings,
                            ref digitalState,
                            ref baselineDigital);
                        break;

                    case "digital":
                        if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            var hexString = property.Value.GetString();
                            baselineDigital = string.IsNullOrEmpty(hexString)
                                ? 0u
                                : ParseDigitalHexString(hexString, ref lostReading);
                        }
                        else
                        {
                            lostReading |= property.Value.ValueKind != JsonValueKind.Null;
                        }

                        break;
                }
            }

            CloseReading(keepTimestamp: false);

            // So is a digital reading in an object that states no time at all.
            lostReading |= statesDigital && reference == null;

            return new JsonObjectContent(
                meta,
                BuildSamples(analogReadings, digitalReadings, reference, baselineDigital),
                digitalState,
                lostReading);
        }
    }

    /// <summary>
    /// Turns one object's readings into its samples, in the order they were taken.
    /// </summary>
    /// <param name="analogReadings">The analog readings and the ticks they state.</param>
    /// <param name="digitalReadings">The digital readings and the ticks they state.</param>
    /// <param name="reference">
    /// The first tick the object states, which the others are ordered against as signed offsets
    /// from it, so an object the 32-bit tick counter wraps inside still orders correctly.
    /// </param>
    /// <param name="baselineDigital">
    /// The digital state in force before the object's own digital readings — carried from the
    /// objects before it, or stated by a legacy <c>"digital"</c> field.
    /// </param>
    private static IReadOnlyList<JsonSample> BuildSamples(
        List<(uint Timestamp, JsonAnalogReading Reading)> analogReadings,
        List<JsonDigitalReading> digitalReadings,
        uint? reference,
        uint? baselineDigital)
    {
        if (analogReadings.Count == 0 && digitalReadings.Count == 0)
        {
            return Array.Empty<JsonSample>();
        }

        var anchor = reference ?? 0u;
        int Order(uint tick) => unchecked((int)(tick - anchor));

        // The firmware pops its digital queue from the front, so the entries arrive oldest
        // first; sorted anyway, so that a state is never read out of order. Two entries on one
        // tick keep the order the file states them in, so the later one is the state it leaves.
        var digitalOrder = new int[digitalReadings.Count];
        for (var i = 0; i < digitalReadings.Count; i++)
        {
            digitalOrder[i] = i;
        }

        Array.Sort(digitalOrder, (left, right) =>
        {
            var byTick = Order(digitalReadings[left].Timestamp)
                .CompareTo(Order(digitalReadings[right].Timestamp));
            return byTick != 0 ? byTick : left.CompareTo(right);
        });

        var sortedDigital = new JsonDigitalReading[digitalReadings.Count];
        for (var i = 0; i < digitalOrder.Length; i++)
        {
            sortedDigital[i] = digitalReadings[digitalOrder[i]];
        }

        var samples = new List<(int Order, int Index, JsonSample Sample)>(
            analogReadings.Count + sortedDigital.Length);

        foreach (var (tick, reading) in analogReadings)
        {
            var order = Order(tick);

            // The state in force when this reading was taken, not the state the object ends in.
            var state = baselineDigital;
            foreach (var digital in sortedDigital)
            {
                if (Order(digital.Timestamp) > order)
                {
                    break;
                }

                state = digital.State;
            }

            samples.Add((order, samples.Count, new JsonSample(tick, reading, state)));
        }

        foreach (var digital in sortedDigital)
        {
            var order = Order(digital.Timestamp);

            // A digital reading on an analog sample's tick is already carried by that sample.
            var carried = false;
            foreach (var (tick, _) in analogReadings)
            {
                if (Order(tick) == order)
                {
                    carried = true;
                    break;
                }
            }

            if (!carried)
            {
                samples.Add((
                    order,
                    samples.Count,
                    new JsonSample(digital.Timestamp, JsonAnalogReading.None, digital.State)));
            }
        }

        samples.Sort((left, right) =>
        {
            var byTick = left.Order.CompareTo(right.Order);
            return byTick != 0 ? byTick : left.Index.CompareTo(right.Index);
        });

        var ordered = new JsonSample[samples.Count];
        for (var i = 0; i < samples.Count; i++)
        {
            ordered[i] = samples[i].Sample;
        }

        return ordered;
    }

    private static JsonMeta ReadMeta(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new JsonMeta(null, null, 0u, null);
        }

        var deviceName = element.TryGetProperty("dev", out var dev) && dev.ValueKind == JsonValueKind.String
            ? dev.GetString()
            : null;

        // Firmware writes hex; every other path reports decimal (issue #915).
        var serialNumber = element.TryGetProperty("sn", out var sn) && sn.ValueKind == JsonValueKind.String
            ? FirmwareSerialNumber.ToDecimal(sn.GetString()!)
            : null;

        var tickHz = element.TryGetProperty("tick_hz", out var tick)
                     && tick.ValueKind == JsonValueKind.Number
                     && tick.TryGetUInt32(out var hz)
            ? hz
            : 0u;

        // Firmware 3.10.0 and newer (daqifi/daqifi-nyquist-firmware#1179).
        var units = element.TryGetProperty("units", out var unitName) && unitName.ValueKind == JsonValueKind.String
            ? unitName.GetString()
            : null;

        return new JsonMeta(deviceName, serialNumber, tickHz, units);
    }

    /// <summary>
    /// Reads the firmware's <c>"ai":[{"ch":0,"val":...},...]</c> array.
    /// </summary>
    /// <param name="element">The <c>"ai"</c> value.</param>
    /// <returns>
    /// The reading, or <c>null</c> when any entry is neither a channel reading nor a <c>null</c> one — in which case the
    /// sample is dropped rather than reported short.
    /// </returns>
    private static JsonAnalogReading? TryReadAnalogObjects(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var values = new List<double>();
        List<int>? channelNumbers = new();
        var finiteValueCount = 0;
        var decimalFormCount = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("val", out var value)
                || !TryReadAnalogValue(value, values, ref finiteValueCount, ref decimalFormCount))
            {
                return null;
            }

            if (channelNumbers != null
                && item.TryGetProperty("ch", out var ch)
                && ch.ValueKind == JsonValueKind.Number
                && ch.TryGetInt32(out var channel)
                && channel >= 0)
            {
                channelNumbers.Add(channel);
            }
            else
            {
                channelNumbers = null;
            }
        }

        return new JsonAnalogReading(values, channelNumbers, finiteValueCount, decimalFormCount);
    }

    /// <summary>
    /// Reads the legacy <c>"analog":[1.0,2.0]</c> array.
    /// </summary>
    /// <returns>
    /// The reading, or <c>null</c> when any element is neither a number nor <c>null</c> — in which case the sample is
    /// dropped, as it was before the firmware shape was supported.
    /// </returns>
    private static JsonAnalogReading? TryReadAnalogNumbers(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var values = new List<double>();
        var finiteValueCount = 0;
        var decimalFormCount = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (!TryReadAnalogValue(item, values, ref finiteValueCount, ref decimalFormCount))
            {
                return null;
            }
        }

        return new JsonAnalogReading(values, null, finiteValueCount, decimalFormCount);
    }

    /// <summary>
    /// Reads one analog value and counts the form it is written in, for
    /// <see cref="SdCardAnalogValueUnitRule.ResolveRowUnit"/>.
    /// </summary>
    /// <returns><c>false</c> when the element is neither a number nor <c>null</c>, which is NaN.</returns>
    private static bool TryReadAnalogValue(
        JsonElement element,
        List<double> values,
        ref int finiteValueCount,
        ref int decimalFormCount)
    {
        var value = double.NaN;
        if (element.ValueKind != JsonValueKind.Null
            && (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out value)))
        {
            return false;
        }

        values.Add(value);

        if (!SdCardAnalogValueUnitRule.IsUnitlessValue(value))
        {
            finiteValueCount++;

            if (SdCardAnalogValueUnitRule.IsDecimalForm(element.GetRawText()))
            {
                decimalFormCount++;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads the firmware's <c>"di":[{"ts":..,"mask":..,"val":..},...]</c> array.
    /// </summary>
    /// <param name="element">The <c>"di"</c> value.</param>
    /// <param name="trigger">
    /// The trigger stamp the entries' offsets are stated against, or <c>null</c> when the object
    /// has stated no timestamp yet.
    /// </param>
    /// <param name="readings">Collects each entry's state and the tick it was taken on.</param>
    /// <param name="carriedState">
    /// The state to carry into the objects that follow. A digital line holds its level until the
    /// next report, so the last state reported carries forward.
    /// </param>
    /// <param name="baselineState">
    /// The state a sample takes when no reading in this object precedes it.
    /// </param>
    /// <returns><c>false</c> when the state or the time of any entry could not be read.</returns>
    /// <remarks>
    /// The firmware writes each entry's time as <c>StreamTrigStamp - sampleTime</c>
    /// (<c>JSON_Encoder.c</c>), so the entry was taken on tick <c>trigger - ts</c>, counted the
    /// way the device's own 32-bit counter counts. An entry read before the object has stated
    /// any timestamp names no tick, so it sets the state without becoming a sample.
    /// </remarks>
    private static bool ReadDigitalReadings(
        JsonElement element,
        uint? trigger,
        List<JsonDigitalReading> readings,
        ref uint? carriedState,
        ref uint? baselineState)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var readEveryEntry = true;

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("val", out var value)
                || value.ValueKind != JsonValueKind.Number
                || !value.TryGetUInt32(out var state))
            {
                readEveryEntry = false;
                continue;
            }

            carriedState = state;

            var offset = 0u;
            if (!item.TryGetProperty("ts", out var ts)
                || ts.ValueKind != JsonValueKind.Number
                || !ts.TryGetUInt32(out offset))
            {
                readEveryEntry = false;
            }

            if (trigger == null)
            {
                baselineState = state;
                continue;
            }

            readings.Add(new JsonDigitalReading(unchecked(trigger.Value - offset), state));
        }

        return readEveryEntry;
    }

    private static uint ParseDigitalHexString(string hexString, ref bool lostReading)
    {
        if (string.IsNullOrEmpty(hexString))
        {
            return 0;
        }

        var hexBytes = hexString.Split('-', StringSplitOptions.RemoveEmptyEntries);
        var result = 0u;

        for (var i = 0; i < hexBytes.Length && i < 4; i++)  // Max 4 bytes for uint32
        {
            if (byte.TryParse(hexBytes[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var byteValue))
            {
                result |= (uint)byteValue << (i * 8);  // Little-endian packing
            }
            else
            {
                lostReading = true;
            }
        }

        return result;
    }
}
