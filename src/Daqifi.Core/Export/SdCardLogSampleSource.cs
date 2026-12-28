using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Channel;
using Daqifi.Core.Channel.Internal;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;

namespace Daqifi.Core.Export;

/// <summary>
/// Adapts a parsed SD-card log — the <see cref="SdCardLogEntry"/> stream behind
/// <see cref="SdCardLogSession.Samples"/> — to the <see cref="ISampleSource"/> that
/// <see cref="CsvExporter"/> consumes, so a downloaded log can be turned into a CSV without the
/// caller writing the adapter itself.
/// </summary>
/// <remarks>
/// <para>
/// This is the SD-card counterpart of <see cref="LiveStreamSampleSource"/>, and the other half of the
/// join described there: Core shipped the parsers that produce an <see cref="SdCardLogSession"/>
/// and the exporter that consumes an <see cref="ISampleSource"/>, but nothing in between — so
/// every consumer that wanted a CSV out of a log file wrote the same adapter (issue #655).
/// </para>
/// <para>
/// <b>The layout is one column per analog channel plus one for the digital port.</b> Analog
/// column <c>i</c> carries value <c>i</c> of the entry's <see cref="SdCardLogEntry.AnalogValues"/>
/// and is named after the channel that value came from: <c>AI5</c> for a log of AI5 alone, when
/// the source is given the session's <see cref="SdCardLogSession.AnalogChannelNumbers"/>. Without
/// them the columns are named <c>AI0</c>…<c>AI(n-1)</c> by position. The digital column is named
/// <see cref="DigitalChannelName"/> and carries <see cref="SdCardLogEntry.DigitalData"/> as its
/// raw port value. A log records the port, not the individual pins, so splitting it into per-pin
/// columns here would be an invention rather than a decode. The digital column is always there; its
/// cell is empty for an entry with no digital reading (<see cref="SdCardLogEntry.HasDigitalData"/>
/// is <see langword="false"/>), so a log recorded with the digital lines off has an empty column.
/// </para>
/// <para>
/// <b>Nothing is buffered.</b> Entries are translated to <see cref="SampleRow"/> values and
/// yielded straight through, so exporting a large log costs one read buffer rather than a session
/// in memory. The counters below are the only state kept, and they are all scalars.
/// </para>
/// <para>
/// <b>Enumerate one export at a time.</b> <see cref="StreamSamplesAsync"/> reads the entry stream this
/// source was built with, and a session parsed from a caller-supplied <see cref="System.IO.Stream"/>
/// has a single read cursor: a second, overlapping enumeration throws rather than interleaving
/// reads and handing back corrupt samples. Two concurrent exports of one stream-backed session are
/// therefore not supported — export sequentially, or parse the log twice. A session parsed from a
/// file path re-opens the file for each enumeration and has no such limit.
/// </para>
/// </remarks>
public sealed class SdCardLogSampleSource : ISampleSource
{
    /// <summary>
    /// The channel name given to the digital-port column.
    /// </summary>
    public const string DigitalChannelName = "DIO";

    /// <summary>
    /// Stands in for a serial number that is missing or blank. A blank string is a gap rather than
    /// an answer, and letting one through produces channel keys like <c>Daqifi::AI0</c> whose
    /// columns cannot be told apart between two unidentified devices — the same disposition
    /// <see cref="LiveStreamSampleSource"/> and #627 take.
    /// </summary>
    private const string Unknown = "unknown";

    private readonly IAsyncEnumerable<SdCardLogEntry> _samples;
    private readonly List<ChannelDescriptor> _channels;
    private readonly string[] _analogKeys;
    private readonly int[] _columnChannels;
    private readonly Dictionary<int, string[]> _keysByChannel;
    private readonly bool _routeByChannel;
    private readonly string _digitalKey;

    /// <summary>
    /// Creates a source over a parsed log's entry stream.
    /// </summary>
    /// <param name="samples">
    /// The entries to read, normally <see cref="SdCardLogSession.Samples"/>. It is enumerated when
    /// the exporter calls <see cref="StreamSamplesAsync"/>, not before.
    /// </param>
    /// <param name="analogChannelCount">
    /// How many analog columns to emit, normally
    /// <see cref="SdCardDeviceConfiguration.AnalogPortCount"/>. Zero is allowed and exports the
    /// digital column alone — <see cref="CsvExporter"/> writes nothing at all for a source with no
    /// channels, so an analog-less device would otherwise produce an empty file.
    /// </param>
    /// <param name="deviceName">
    /// The device name to build channel keys from. A log file carries none, so null or blank
    /// becomes <see cref="DeviceConnectionOptions.DefaultDeviceName"/>. Pass the connected device's
    /// <see cref="IDevice.Name"/> to get the same keys as a live recording of that device.
    /// </param>
    /// <param name="deviceSerialNumber">
    /// The decimal serial number to build channel keys from, normally
    /// <see cref="SdCardDeviceConfiguration.DeviceSerialNumber"/>. Null or blank becomes
    /// <c>"unknown"</c>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="samples"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="analogChannelCount"/> is negative.
    /// </exception>
    public SdCardLogSampleSource(
        IAsyncEnumerable<SdCardLogEntry> samples,
        int analogChannelCount,
        string? deviceName,
        string? deviceSerialNumber)
        : this(samples, analogChannelCount, deviceName, deviceSerialNumber, analogChannelNumbers: null)
    {
    }

    /// <summary>
    /// Creates a source over a parsed log's entry stream, naming each analog column after the
    /// channel its values came from.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An entry holds one value per enabled channel, so the first value of a log of AI1 and AI5
    /// is AI1 and the second is AI5. Naming the columns <c>AI0</c> and <c>AI1</c> by position put
    /// the AI5 readings in a column called AI1 (issue #1122). With
    /// <paramref name="analogChannelNumbers"/> column <c>i</c> is named
    /// <c>AI{analogChannelNumbers[i]}</c>.
    /// </para>
    /// <para>
    /// A column past the end of the list is named by its position, as the parse scales it
    /// (<see cref="SdCardParseOptions.AnalogChannelNumbers"/>). A column is never named after a
    /// channel no value came from. Column names must be unique, so the second column of one channel
    /// gets a number after its name, as <see cref="LiveStreamSampleSource"/> does: the list
    /// <c>[1]</c> over two columns gives <c>AI1</c> and <c>AI1 2</c>, because the parse scaled both
    /// values as AI1.
    /// </para>
    /// <para>
    /// Each value is written to the column of the channel its entry names
    /// (<see cref="SdCardLogEntry.AnalogChannelNumbers"/>), not to the column at its position. A
    /// JSON log names the channels reading by reading, and a later reading can list them in a
    /// different order than the first one did. A value whose channel has no column is left out and
    /// counted in <see cref="UnmappedAnalogValueCount"/>. An entry that names no channels holds
    /// AI0, AI1… by position, as the parse scaled it, and its values go to those channels' columns.
    /// </para>
    /// <para>
    /// With <paramref name="analogChannelNumbers"/> null the columns are named <c>AI0</c>,
    /// <c>AI1</c>… and every value is written to the column at its position, as the four-argument
    /// constructor always did.
    /// </para>
    /// </remarks>
    /// <param name="samples">
    /// The entries to read, normally <see cref="SdCardLogSession.Samples"/>. It is enumerated when
    /// the exporter calls <see cref="StreamSamplesAsync"/>, not before.
    /// </param>
    /// <param name="analogChannelCount">
    /// How many analog columns to emit, normally
    /// <see cref="SdCardDeviceConfiguration.AnalogPortCount"/>. Zero is allowed and exports the
    /// digital column alone.
    /// </param>
    /// <param name="deviceName">
    /// The device name to build channel keys from. Null or blank becomes
    /// <see cref="DeviceConnectionOptions.DefaultDeviceName"/>.
    /// </param>
    /// <param name="deviceSerialNumber">
    /// The decimal serial number to build channel keys from. Null or blank becomes
    /// <c>"unknown"</c>.
    /// </param>
    /// <param name="analogChannelNumbers">
    /// The channel number of each analog value in an entry, normally
    /// <see cref="SdCardLogSession.AnalogChannelNumbers"/>. Null names the columns, and writes the
    /// values, by position.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="samples"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="analogChannelCount"/> is negative.
    /// </exception>
    public SdCardLogSampleSource(
        IAsyncEnumerable<SdCardLogEntry> samples,
        int analogChannelCount,
        string? deviceName,
        string? deviceSerialNumber,
        IReadOnlyList<int>? analogChannelNumbers)
    {
        ArgumentNullException.ThrowIfNull(samples);

        if (analogChannelCount < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(analogChannelCount),
                analogChannelCount,
                "The analog channel count cannot be negative.");
        }

        _samples = samples;

        var name = string.IsNullOrWhiteSpace(deviceName) ? DeviceConnectionOptions.DefaultDeviceName : deviceName;
        var serial = string.IsNullOrWhiteSpace(deviceSerialNumber) ? Unknown : deviceSerialNumber;

        AnalogChannelCount = analogChannelCount;
        _channels = new List<ChannelDescriptor>(analogChannelCount + 1);
        _analogKeys = new string[analogChannelCount];
        _columnChannels = new int[analogChannelCount];
        var keysByChannel = new Dictionary<int, List<string>>();
        var takenNames = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < analogChannelCount; i++)
        {
            // The parse's own rule: the listed number, or the position past the end of the list.
            var number = analogChannelNumbers != null && i < analogChannelNumbers.Count ? analogChannelNumbers[i] : i;
            var channelName = UniqueName(ChannelNaming.PhysicalName(ChannelType.Analog, number), takenNames);
            var descriptor = new ChannelDescriptor(name, serial, channelName, ChannelType.Analog);
            _channels.Add(descriptor);
            _analogKeys[i] = descriptor.Key;
            _columnChannels[i] = number;

            if (!keysByChannel.TryGetValue(number, out var keys))
            {
                keys = [];
                keysByChannel.Add(number, keys);
            }

            keys.Add(descriptor.Key);
        }

        _routeByChannel = analogChannelNumbers != null;
        _keysByChannel = new Dictionary<int, string[]>(keysByChannel.Count);
        foreach (var (number, keys) in keysByChannel)
        {
            _keysByChannel.Add(number, keys.ToArray());
        }

        var digital = new ChannelDescriptor(name, serial, DigitalChannelName, ChannelType.Digital);
        _channels.Add(digital);
        _digitalKey = digital.Key;
    }

    /// <summary>
    /// The unit the analog values are in, named in the exported column headers, or
    /// <see langword="null"/> when the log states none.
    /// </summary>
    /// <remarks>
    /// An SD-card export used to carry raw ADC counts where a live recording of the same channel
    /// carried volts, and neither file said which (issue #903). This is what puts the answer in
    /// the file. <see cref="SdCardLogSessionExtensions.AsSampleSource"/> derives it from the
    /// parse; <see cref="SdCardLogEntry.SourceAnalogValueUnit"/> is the per-entry detail behind
    /// it.
    /// </remarks>
    /// <value>
    /// One of <see cref="SampleValueUnits"/>, or <see langword="null"/> for a source that states
    /// none.
    /// </value>
    public string? ValueUnit { get; init; }

    /// <summary>
    /// Whether every analog value must be one the device calibrated itself (<c>true</c>) or a raw
    /// ADC code (<c>false</c>), so that <see cref="ValueUnit"/> is true of the whole column.
    /// <c>null</c> when the log cannot contradict it, or the parse does not know the unit.
    /// </summary>
    internal bool? RequiredDeviceCalibrated { get; init; }

    /// <summary>
    /// Gets the number of analog columns this source was built with, excluding the digital column.
    /// </summary>
    /// <remarks>
    /// Read with <see cref="DroppedAnalogColumns"/> this says how wide the log really was: an entry
    /// carrying <see cref="AnalogChannelCount"/> + <see cref="DroppedAnalogColumns"/> values was
    /// seen while only <see cref="AnalogChannelCount"/> columns existed to hold them.
    /// </remarks>
    public int AnalogChannelCount { get; }

    /// <summary>
    /// Gets the number of log entries read from the file. Entries, not CSV lines — see
    /// <see cref="RowCount"/>.
    /// </summary>
    public long SampleCount { get; private set; }

    /// <summary>
    /// Gets the number of distinct consecutive timestamps that had a value to write, which is the
    /// number of CSV data lines a default export writes.
    /// </summary>
    /// <remarks>
    /// A row is a timestamp, not a sample: <see cref="CsvExporter"/> collapses every consecutive
    /// <see cref="SampleRow"/> sharing a timestamp into one line, and every channel of one log
    /// entry shares that entry's timestamp exactly. Reporting <see cref="SampleCount"/> as the line
    /// count would therefore over-report by the channel count. This tracks the exporter's own flush
    /// rule, so it holds even when consecutive entries repeat a timestamp. An entry with no value
    /// for any column makes no line and is not counted here. It does <b>not</b>
    /// describe an averaged export (<see cref="CsvExportOptions.AverageWindow"/>), which writes one
    /// line per window instead.
    /// </remarks>
    public long RowCount { get; private set; }

    /// <summary>
    /// Gets the largest number of analog values a single entry carried beyond
    /// <see cref="AnalogChannelCount"/>, and which therefore had nowhere to go.
    /// </summary>
    /// <remarks>
    /// Non-zero means the CSV is missing columns the log had data for — usually because the log
    /// carries no status message and the channel count came from a fallback that does not match the
    /// recording device. It is the widest overflow seen rather than a running total, so it reads as
    /// "this many columns short" instead of a number that grows with the file's length. It is
    /// surfaced rather than swallowed: an export that quietly drops channels gives the caller no
    /// way to notice.
    /// </remarks>
    public int DroppedAnalogColumns { get; private set; }

    /// <summary>
    /// Gets the number of entries whose timestamp went backwards relative to the entry before it.
    /// </summary>
    /// <remarks>
    /// <see cref="ISampleSource.StreamSamplesAsync"/> is contractually ascending, and a log normally
    /// satisfies it: <see cref="SdCardTimestampReconstructor"/> rebuilds a monotonic time across
    /// the device counter's rollover. This counts the exception rather than assuming it away — a
    /// damaged tick count that reads too late, or a log spliced from two recordings, produces a CSV whose time
    /// column goes backwards. Rows are still exported, because losing data is worse than exporting
    /// it out of order, and a caller that cannot tolerate it can see that it happened.
    /// </remarks>
    public long NonMonotonicEntryCount { get; private set; }

    /// <summary>
    /// How the host converts a local time to UTC. A test sets it, so its result does not depend on
    /// the time zone of the machine that runs it.
    /// </summary>
    internal Func<DateTime, DateTime> LocalToUtc { get; init; } = local => local.ToUniversalTime();

    /// <inheritdoc />
    public IReadOnlyList<ChannelDescriptor> Channels => _channels;

    /// <summary>
    /// Always returns <see langword="null"/> — the length of a log is not known without reading it.
    /// </summary>
    /// <remarks>
    /// This is exactly the "not known" case
    /// <see cref="ISampleSource.GetSampleCountAsync"/> documents, and returning null is what makes
    /// <see cref="CsvExporter"/> skip percentage progress rather than divide by a total it does not
    /// have. Counting first would mean reading the whole log before exporting it — twice the I/O,
    /// and on a stream-backed session an extra pass over the one read cursor it has. Read
    /// <see cref="SampleCount"/> or <see cref="RowCount"/> as the export runs instead.
    /// </remarks>
    /// <param name="cancellationToken">Unused; the answer needs no work.</param>
    public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<long?>(null);

    /// <summary>
    /// Streams the log entries as export rows — one row per analog column that has a value, then
    /// one for the digital port if the entry has a digital reading — updating the counters as it goes.
    /// </summary>
    /// <remarks>
    /// An entry with fewer analog values than there are columns leaves the remaining columns empty
    /// for that timestamp rather than filling them with zeros, which the exporter writes as blank
    /// cells; an entry with more is truncated to the columns that exist and reported through
    /// <see cref="DroppedAnalogColumns"/>. Values are passed through as parsed, since the SD
    /// parsers have already applied whatever calibration and scaling the parse had — which is
    /// what <see cref="ValueUnit"/> names.
    /// <para>
    /// The counters accumulate over the lifetime of the source rather than resetting per call, so
    /// a source enumerated twice reports both passes. One source per export is the normal use.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Ends the enumeration, and with it the read of the log.</param>
    /// <exception cref="InvalidDataException">
    /// The source comes from a JSON log parsed without an ADC resolution, and the log changes
    /// between volts and raw ADC codes.
    /// </exception>
    public async IAsyncEnumerable<SampleRow> StreamSamplesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        long? previousTicks = null;
        TimeSpan? localOffset = null;
        long? rowTicks = null;
        Dictionary<int, int>? occurrences = null;

        await foreach (var entry in _samples.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            SampleCount++;

            // Converted once per entry, so every column of the entry carries the same stamp.
            var stamp = SampleRow.At(entry.Timestamp, _digitalKey, entry.DigitalData, LocalToUtc, ref localOffset);
            var ticks = stamp.TimestampTicks;

            if (previousTicks is { } previous && ticks < previous)
            {
                NonMonotonicEntryCount++;
            }

            previousTicks = ticks;

            var values = entry.AnalogValues;
            if (RequiredDeviceCalibrated is { } required
                && values.Count > 0
                && (entry.SourceAnalogValueUnit != SdCardAnalogValueUnit.RawAdcCodes) != required)
            {
                throw new InvalidDataException(
                    $"The SD card log changes between volts and raw ADC codes at {entry.Timestamp:O}, and there " +
                    "is no ADC resolution to convert the codes with, so one column cannot hold both. Parse the " +
                    "log with the configuration of the device that recorded it.");
            }

            WidestAnalogEntry = Math.Max(WidestAnalogEntry, values.Count);
            HasUnnamedAnalogValues |= values.Count > 0 && entry.AnalogChannelNumbers is null;

            var overflow = values.Count - _analogKeys.Length;
            if (overflow > DroppedAnalogColumns)
            {
                DroppedAnalogColumns = overflow;
            }

            // An entry that names no channels holds AI0, AI1… by position: the parse scaled it so.
            var numbers = entry.AnalogChannelNumbers is { } named && named.Count == values.Count ? named : null;
            if (!_routeByChannel || MatchesColumnOrder(numbers, values.Count))
            {
                var mapped = Math.Min(values.Count, _analogKeys.Length);
                for (var i = 0; i < mapped; i++)
                {
                    CountRow(ref rowTicks, ticks);
                    yield return stamp with { ChannelKey = _analogKeys[i], Value = values[i] };
                }
            }
            else
            {
                // The entry's channels are in another order than the columns, so each value goes
                // to the column of its own channel. The n-th value of one channel goes to the n-th
                // column of that channel, which is how the columns were named.
                occurrences ??= new Dictionary<int, int>();
                occurrences.Clear();
                for (var i = 0; i < values.Count; i++)
                {
                    var channel = numbers?[i] ?? i;
                    occurrences.TryGetValue(channel, out var seen);
                    occurrences[channel] = seen + 1;

                    if (_keysByChannel.TryGetValue(channel, out var keys) && seen < keys.Length)
                    {
                        CountRow(ref rowTicks, ticks);
                        yield return stamp with { ChannelKey = keys[seen], Value = values[i] };
                    }
                    else
                    {
                        UnmappedAnalogValueCount++;
                    }
                }
            }

            // DigitalData is 0 when the entry has no reading, and writing it would say "every line low".
            if (entry.HasDigitalData)
            {
                CountRow(ref rowTicks, ticks);
                yield return stamp;
            }
        }
    }

    /// <summary>
    /// Counts a CSV line when the value about to be yielded starts one. Mirrors the exporter's own
    /// flush rule — a new line whenever the timestamp changes — so the count matches the file.
    /// </summary>
    private void CountRow(ref long? rowTicks, long ticks)
    {
        if (rowTicks != ticks)
        {
            RowCount++;
            rowTicks = ticks;
        }
    }

    /// <summary>
    /// Gets the number of analog values left out because their entry names a channel that no
    /// column carries.
    /// </summary>
    /// <remarks>
    /// The columns are fixed before the log is read, from the channel numbers the source was built
    /// with. A JSON log names the channels of every reading, so a later reading can name a channel
    /// the first one did not. Such a value is not written to another channel's column. Non-zero
    /// means the CSV is missing readings the log holds. An entry with more values than there are
    /// columns counts here for each value it could not place, and also in
    /// <see cref="DroppedAnalogColumns"/>. Always zero for a source built without channel numbers,
    /// which writes every entry by position.
    /// </remarks>
    public long UnmappedAnalogValueCount { get; private set; }

    /// <summary>
    /// Gets the largest number of analog values a single entry carried. Unlike
    /// <see cref="SdCardLogSession.ObservedAnalogValueCount"/> it comes from the whole log, not from
    /// its first messages.
    /// </summary>
    internal int WidestAnalogEntry { get; private set; }

    /// <summary>
    /// Gets whether an entry carried analog values and named no channels for them.
    /// </summary>
    internal bool HasUnnamedAnalogValues { get; private set; }

    /// <summary>
    /// Gets whether value <c>i</c> of an entry belongs in column <c>i</c>, for each of its
    /// <paramref name="count"/> values. <paramref name="numbers"/> null means the values are
    /// channels 0, 1, 2… by position.
    /// </summary>
    private bool MatchesColumnOrder(IReadOnlyList<int>? numbers, int count)
    {
        if (count > _columnChannels.Length)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if ((numbers?[i] ?? i) != _columnChannels[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Gets <paramref name="name"/>, or the name followed by the lowest number from 2 up that no
    /// column has, and records it as taken.
    /// </summary>
    private static string UniqueName(string name, HashSet<string> taken)
    {
        var unique = name;
        for (var suffix = 2; !taken.Add(unique); suffix++)
        {
            unique = $"{name} {suffix}";
        }

        return unique;
    }
}
