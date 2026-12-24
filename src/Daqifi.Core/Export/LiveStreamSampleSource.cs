using System.Runtime.CompilerServices;
using Daqifi.Core.Channel;
using Daqifi.Core.Channel.Internal;
using Daqifi.Core.Device;

namespace Daqifi.Core.Export;

/// <summary>
/// Adapts a live device stream — an <see cref="IAsyncEnumerable{T}"/> of <see cref="LiveSample"/>,
/// as produced by <see cref="ILiveSampleSource.StreamSamplesAsync"/> — to the offline
/// <see cref="ISampleSource"/> that <see cref="CsvExporter"/> consumes, so samples can be written
/// to CSV as they arrive rather than buffered into a session first.
/// </summary>
/// <remarks>
/// <para>
/// This is the join between the two sample abstractions the package ships. Before it,
/// <see cref="ILiveSampleSource"/> handed a caller an <c>IAsyncEnumerable&lt;LiveSample&gt;</c> in
/// one namespace and <see cref="CsvExporter"/> asked for an <see cref="ISampleSource"/> in another,
/// with no supported way to connect them — so the most basic DAQ workflow, stream from the device
/// and record it to a file, had no answer in Core at all (issue #639).
/// </para>
/// <para>
/// <b>Nothing is buffered.</b> Each <see cref="LiveSample"/> is translated into a
/// <see cref="SampleRow"/> and yielded straight through, so a recording's memory does not grow with
/// its length. The counters below are the only state kept, and they are all scalars.
/// </para>
/// <para>
/// <b>The channel set is fixed when this source is constructed</b>, because
/// <see cref="ISampleSource.Channels"/> is synchronous and the exporter reads it before it reads
/// a single sample — a CSV cannot grow a column halfway down the file. A sample that arrives for a
/// channel outside that set (one enabled by another caller after the recording started) is counted
/// in <see cref="UnmappedSampleCount"/> and dropped, rather than silently emitted under a key with
/// no column, which would have produced a row of empty cells.
/// </para>
/// <para>
/// Samples are matched to channels by <see cref="IChannel.Type"/> and
/// <see cref="IChannel.ChannelNumber"/> rather than by object identity, because a device rebuilds
/// its channel objects when it repopulates them from a status message. The number alone is
/// ambiguous — a device numbers its analog inputs and its digital pins from 0 independently — which
/// is why the type is part of the key.
/// </para>
/// </remarks>
public sealed class LiveStreamSampleSource : ISampleSource
{
    /// <summary>
    /// Stands in for a serial number that is missing or blank. A blank string is a
    /// gap rather than an answer, and letting one through would produce channel keys like
    /// <c>Daqifi::AI0</c> whose columns cannot be told apart between two unidentified devices.
    /// </summary>
    private const string Unknown = "unknown";

    private readonly IAsyncEnumerable<LiveSample> _samples;
    private readonly List<ChannelDescriptor> _channels;
    private readonly Dictionary<(ChannelType Type, int Number), string> _keysByChannel;

    /// <summary>
    /// Creates a source that replays <paramref name="samples"/> as export rows for the given channels.
    /// </summary>
    /// <param name="samples">
    /// The live stream to read, normally <see cref="ILiveSampleSource.StreamSamplesAsync"/>. It is
    /// enumerated once, when the exporter calls <see cref="StreamSamplesAsync"/>.
    /// </param>
    /// <param name="channels">
    /// The channels to give columns to, in the order the columns should appear. Normally the
    /// enabled subset of <see cref="IStreamingDevice.GetChannelsSnapshot"/>. Duplicates — entries
    /// sharing a <see cref="IChannel.Type"/> and <see cref="IChannel.ChannelNumber"/> — are ignored
    /// after the first, since two identical columns cannot be told apart in the output. Distinct
    /// channels that share a <see cref="IChannel.Name"/> each keep their own column: the shared
    /// name gets the channel's canonical label appended, e.g. <c>Temp (AI0)</c> and
    /// <c>Temp (AI3)</c>. A name no other channel uses is left exactly as it is.
    /// </param>
    /// <param name="deviceName">
    /// The device name to build channel keys from, normally <see cref="IDevice.Name"/>. Null or
    /// blank becomes <see cref="DeviceConnectionOptions.DefaultDeviceName"/>.
    /// </param>
    /// <param name="deviceSerialNumber">
    /// The decimal serial number to build channel keys from. Null or blank becomes
    /// <c>"unknown"</c>.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="samples"/> or <paramref name="channels"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="channels"/> contains a null entry.</exception>
    public LiveStreamSampleSource(
        IAsyncEnumerable<LiveSample> samples,
        IEnumerable<IChannel> channels,
        string? deviceName,
        string? deviceSerialNumber)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(channels);

        _samples = samples;

        var name = string.IsNullOrWhiteSpace(deviceName) ? DeviceConnectionOptions.DefaultDeviceName : deviceName;
        var serial = string.IsNullOrWhiteSpace(deviceSerialNumber) ? Unknown : deviceSerialNumber;

        // Read each name once: IChannel.Name is settable from another thread, and the
        // disambiguation below has to see the same name it later writes into the descriptor.
        var distinct = new List<(ChannelType Type, int Number, string Name)>();
        var seen = new HashSet<(ChannelType Type, int Number)>();

        foreach (var channel in channels)
        {
            if (channel is null)
            {
                throw new ArgumentException("The channel collection contains a null entry.", nameof(channels));
            }

            if (seen.Add((channel.Type, channel.ChannelNumber)))
            {
                distinct.Add((channel.Type, channel.ChannelNumber, channel.Name));
            }
        }

        var columnNames = UniqueColumnNames(distinct);

        _channels = new List<ChannelDescriptor>(distinct.Count);
        _keysByChannel = new Dictionary<(ChannelType Type, int Number), string>(distinct.Count);

        for (var i = 0; i < distinct.Count; i++)
        {
            var (type, number, _) = distinct[i];
            var descriptor = new ChannelDescriptor(name, serial, columnNames[i], type);
            _channels.Add(descriptor);
            _keysByChannel[(type, number)] = descriptor.Key;
        }
    }

    /// <summary>
    /// Picks the column name for each channel so that no two columns share one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A channel's <see cref="IChannel.Name"/> is a display name the user can set to anything,
    /// including the name of another channel. The column key is built from it, and
    /// <see cref="CsvExporter"/> joins each <see cref="SampleRow"/> to its column by that key — so two
    /// channels sharing a name used to share a key, get two identical headers, and have their
    /// values merged into one slot, each column showing whichever channel arrived last. Nothing
    /// reported it.
    /// </para>
    /// <para>
    /// A name no other channel uses is kept exactly as it is, so a recording whose names are
    /// already unique is unchanged. A shared name gets the channel's canonical label appended —
    /// <c>Temp (AI0)</c>, <c>Temp (AI3)</c> — which is unique by construction, because the channels
    /// here are already distinct by type and number. In the unlikely case that result still
    /// matches another column (a channel the user had already named <c>Temp (AI3)</c>), a counter
    /// is appended until it does not. Every step depends only on the names and the order given, so
    /// the same channels always produce the same headers.
    /// </para>
    /// </remarks>
    private static string[] UniqueColumnNames(List<(ChannelType Type, int Number, string Name)> channels)
    {
        var uses = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            uses[channel.Name] = uses.GetValueOrDefault(channel.Name) + 1;
        }

        // Names nobody else uses are claimed first, so a disambiguated name can never take one.
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, count) in uses)
        {
            if (count == 1)
            {
                taken.Add(key);
            }
        }

        var result = new string[channels.Count];
        for (var i = 0; i < channels.Count; i++)
        {
            var (type, number, channelName) = channels[i];
            if (uses[channelName] == 1)
            {
                result[i] = channelName;
                continue;
            }

            var candidate = $"{channelName} ({ChannelNaming.PhysicalName(type, number)})";
            var unique = candidate;
            for (var suffix = 2; !taken.Add(unique); suffix++)
            {
                unique = $"{candidate} {suffix}";
            }

            result[i] = unique;
        }

        return result;
    }

    /// <summary>
    /// Gets the number of live samples read off the stream, including any counted in
    /// <see cref="UnmappedSampleCount"/>. This is samples, not CSV lines — see <see cref="RowCount"/>.
    /// </summary>
    public long SampleCount { get; private set; }

    /// <summary>
    /// Gets the number of distinct consecutive timestamps seen, which is the number of CSV data
    /// lines a default export writes.
    /// </summary>
    /// <remarks>
    /// A row is a timestamp, not a sample: <see cref="CsvExporter"/> collapses every consecutive
    /// <see cref="SampleRow"/> sharing a timestamp into one line, and every channel decoded from one
    /// device stream frame shares that frame's timestamp exactly. Reporting
    /// <see cref="SampleCount"/> as the line count would therefore over-report by the channel count.
    /// This tracks the exporter's own flush rule, so it holds even when consecutive frames repeat a
    /// timestamp. It does <b>not</b> describe an averaged export
    /// (<see cref="CsvExportOptions.AverageWindow"/>), which writes one line per window instead.
    /// </remarks>
    public long RowCount { get; private set; }

    /// <summary>
    /// Gets the number of samples that arrived for a channel this source has no column for, and
    /// were therefore left out of the export. Non-zero means the recording is missing data the
    /// device sent, so it is reported rather than swallowed.
    /// </summary>
    public long UnmappedSampleCount { get; private set; }

    /// <summary>
    /// Gets the number of samples whose timestamp went backwards relative to the sample before it.
    /// </summary>
    /// <remarks>
    /// <see cref="ISampleSource.StreamSamplesAsync"/> is contractually ascending, and the live path is
    /// expected to satisfy it: <see cref="TimestampProcessor"/> reconstructs a monotonic host
    /// timestamp across the device counter's ~86-second rollover, and the live buffer preserves
    /// arrival order. This counts the exception rather than assuming it away — a device clock reset,
    /// a rollover mis-detection, or a caller feeding this source a stream of its own can all break
    /// the assumption, and the resulting CSV has a time column that goes backwards. Rows are still
    /// exported: losing data is worse than exporting it out of order, and a caller that cannot
    /// tolerate it can see that it happened.
    /// </remarks>
    public long NonMonotonicSampleCount { get; private set; }

    /// <summary>
    /// The unit a live analog sample is in: volts. The device applies its own calibration before
    /// it streams, so a <see cref="LiveSample"/> needs no conversion here.
    /// </summary>
    /// <remarks>
    /// Stated so that a live recording and an SD-card export of the same channel can be told
    /// apart in the files themselves. They used to be written in different units with nothing in
    /// either file to say which (issue #903).
    /// </remarks>
    public string? ValueUnit => SampleValueUnits.Volts;

    /// <summary>
    /// How the host converts a local time to UTC. A test sets it, so its result does not depend on
    /// the time zone of the machine that runs it.
    /// </summary>
    internal Func<DateTime, DateTime> LocalToUtc { get; init; } = local => local.ToUniversalTime();

    /// <inheritdoc />
    public IReadOnlyList<ChannelDescriptor> Channels => _channels;

    /// <summary>
    /// Always returns <see langword="null"/> — a live stream has no length until it ends.
    /// </summary>
    /// <remarks>
    /// This is exactly the "not known" case <see cref="ISampleSource.GetSampleCountAsync"/>
    /// documents, and returning null is what makes <see cref="CsvExporter"/> skip percentage progress
    /// rather than divide by a total it does not have. Progress over a live recording is a sample
    /// count, not a percentage; read <see cref="SampleCount"/> or <see cref="RowCount"/> for that.
    /// </remarks>
    /// <param name="cancellationToken">Unused; the answer needs no work.</param>
    public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<long?>(null);

    /// <summary>
    /// Streams the live samples as export rows, one row per channel value, updating the counters as
    /// it goes.
    /// </summary>
    /// <remarks>
    /// The value written is <see cref="IDataSample.ScaledValue"/> — the sample in the engineering
    /// units the channel was configured with, which is the plain reading when the channel has no
    /// scaling. That is the number the caller asked the device for; exporting the pre-scaling
    /// <see cref="IDataSample.Value"/> would silently discard a conversion the user set up.
    /// </remarks>
    /// <param name="cancellationToken">Ends the enumeration, and with it the underlying live stream.</param>
    public async IAsyncEnumerable<SampleRow> StreamSamplesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        long? previousTicks = null;
        TimeSpan? localOffset = null;

        await foreach (var live in _samples.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            SampleCount++;

            if (live?.Channel is not { } channel
                || !_keysByChannel.TryGetValue((channel.Type, channel.ChannelNumber), out var key))
            {
                UnmappedSampleCount++;
                continue;
            }

            // A stream that stops and starts again within the recording reads the clock of the host again.
            // Converted for each sample: the starts of two sessions can compare equal in the hour that
            // repeats when daylight-saving time ends.
            if (live.Sample is DataSample { SessionStart: var start } && start != default)
            {
                localOffset = start - LocalToUtc(start);
            }

            var row = SampleRow.At(live.Sample.Timestamp, key, live.Sample.ScaledValue, LocalToUtc, ref localOffset);
            var ticks = row.TimestampTicks;

            // Mirrors the exporter's own flush rule — a new line whenever the timestamp changes —
            // so the count matches the file line for line.
            if (previousTicks != ticks)
            {
                RowCount++;
            }

            if (previousTicks is { } previous && ticks < previous)
            {
                NonMonotonicSampleCount++;
            }

            previousTicks = ticks;

            yield return row;
        }
    }
}
