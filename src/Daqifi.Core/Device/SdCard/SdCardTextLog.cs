using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// One CSV or JSON log that is being parsed: its lines, its name and the caller's options, and the
/// session made from them.
/// </summary>
/// <remarks>
/// What does not depend on the format is here, once, so that the two parsers cannot drift apart: how
/// a stream or a file is read and read again, which configuration, tick rate and start time a log has,
/// and what a session reports about them. <see cref="SdCardTextLogPass"/> does the same for one sample.
/// </remarks>
internal sealed class SdCardTextLog
{
    private readonly string _fileName;
    private readonly DateTime? _fileCreatedDate;

    private SdCardTextLog(
        Func<CancellationToken, IAsyncEnumerable<SdCardLogLine>> openLines,
        Func<long> totalBytes,
        string fileName,
        SdCardParseOptions options)
    {
        OpenLines = openLines;
        TotalBytes = totalBytes;
        Options = options;
        _fileName = fileName;
        _fileCreatedDate = options.SessionStartTime ?? SdCardFileListParser.TryParseDateFromLogFileName(fileName);
    }

    /// <summary>Starts reading the lines from the beginning of the log. Can be called again.</summary>
    public Func<CancellationToken, IAsyncEnumerable<SdCardLogLine>> OpenLines { get; }

    /// <summary>The size of the log, as far as it is known.</summary>
    public Func<long> TotalBytes { get; }

    /// <summary>The caller's options, or the defaults.</summary>
    public SdCardParseOptions Options { get; }

    /// <summary>Opens a log that the caller holds as a stream.</summary>
    /// <remarks>
    /// A seekable stream is re-read from its starting position on each enumeration via
    /// <see cref="SdCardParseSource"/>. A forward-only stream can only be read once, so its
    /// lines are decoded up front instead.
    /// </remarks>
    public static async Task<SdCardTextLog> OpenAsync(
        Stream fileStream,
        string fileName,
        SdCardParseOptions? options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileStream);
        ArgumentNullException.ThrowIfNull(fileName);
        options = ValidOptions(options);

        if (SdCardParseSource.TryCreate(fileStream) is { } source)
        {
            return FromSource(source, fileName, options);
        }

        var lines = new List<SdCardLogLine>();
        await foreach (var line in SdCardTextLineReader.ReadLinesAsync(fileStream, ct).ConfigureAwait(false))
        {
            lines.Add(line);
        }

        return new SdCardTextLog(
            _ => SdCardTextLineReader.ToAsyncEnumerable(lines),
            () => lines.Count > 0 ? lines[^1].BytesRead : 0,
            fileName,
            options);
    }

    /// <summary>Opens a log file. Each enumeration reads the file for itself.</summary>
    public static SdCardTextLog OpenFile(string filePath, SdCardParseOptions? options)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        options = ValidOptions(options);

        return FromSource(
            SdCardParseSource.ForFile(filePath, options.BufferSize), Path.GetFileName(filePath), options);
    }

    /// <summary>The session of a log that states nothing about its device.</summary>
    /// <param name="samples">The samples, or <c>null</c> when there is nothing to read.</param>
    public SdCardLogSession CreateSession(IAsyncEnumerable<SdCardLogEntry>? samples) =>
        new(_fileName, _fileCreatedDate, null, samples ?? AsyncEnumerable.Empty<SdCardLogEntry>());

    /// <summary>The session of a log whose header has been read.</summary>
    /// <param name="fileConfig">What the file itself states about its device.</param>
    /// <param name="channelNumbers">The analog channels of the log, or <c>null</c> when nothing names them.</param>
    /// <param name="observedAnalogValueCount">How many analog values a sample of the log holds.</param>
    /// <param name="firstAnalogValueUnit">The unit of the log, or <c>null</c> when it isn't known yet.</param>
    /// <param name="readSamples">Gives the samples for the configuration to convert them with.</param>
    /// <exception cref="SdCardConfigurationMismatchException">
    /// The caller's configuration is from another board, and must not fill this log's gaps with that
    /// board's calibration (issue #1100).
    /// </exception>
    public SdCardLogSession CreateSession(
        SdCardDeviceConfiguration fileConfig,
        IReadOnlyList<int>? channelNumbers,
        int observedAnalogValueCount,
        SdCardAnalogValueUnit? firstAnalogValueUnit,
        Func<SdCardDeviceConfiguration, IAsyncEnumerable<SdCardLogEntry>> readSamples)
    {
        SdCardConfigurationMerge.ThrowIfSerialMismatch(fileConfig.DeviceSerialNumber, Options.ConfigurationOverride);

        // A connected device's real clock beats the caller's fallback guess.
        var (timestampFrequency, timestampSource) = SdCardTimestampFrequencyResolver.Resolve(
            fileConfig.TimestampFrequencyHz,
            Options.ConfigurationOverride?.TimestampFrequencyHz ?? 0u,
            Options.FallbackTimestampFrequencyHz);

        var config = SdCardConfigurationMerge.Merge(fileConfig, Options.ConfigurationOverride) with
        {
            TimestampFrequencyHz = timestampFrequency
        };

        return new SdCardLogSession(_fileName, _fileCreatedDate, config, readSamples(config))
        {
            TimestampFrequencyHz = timestampFrequency,
            TimestampFrequencySource = timestampSource,
            AnalogChannelNumbers = channelNumbers,
            RawAdcCodesScaled = config.FullScaleCount != 0,
            ObservedAnalogValueCount = observedAnalogValueCount,
            FirstAnalogValueUnit = firstAnalogValueUnit
        };
    }

    /// <summary>The samples of the log, read again with a new clock on each enumeration.</summary>
    /// <param name="config">The configuration to convert the samples with.</param>
    /// <param name="leadingUnit">The unit for the samples before the first one that states a unit.</param>
    /// <param name="read">Reads the format.</param>
    /// <param name="ct">Cancels the reading.</param>
    public IAsyncEnumerable<SdCardLogEntry> ReadSamples(
        SdCardDeviceConfiguration config,
        SdCardAnalogValueUnit? leadingUnit,
        Func<SdCardTextLogPass, IAsyncEnumerable<SdCardLogEntry>> read,
        CancellationToken ct)
    {
        // Anchored once, here, rather than in each pass: a session whose samples can be enumerated
        // more than once must not shift its timestamps between reads when the file name carries no
        // date.
        var baseTime = _fileCreatedDate ?? DateTime.UtcNow;

        return SdCardTimestampReconstructor.ReadAsync(
            config.TimestampFrequencyHz,
            clock => read(new SdCardTextLogPass(config, baseTime, clock, leadingUnit, TotalBytes(), Options)),
            ct);
    }

    private static SdCardTextLog FromSource(SdCardParseSource source, string fileName, SdCardParseOptions options) =>
        new(
            token => SdCardTextLineReader.ReadLinesAsync(source, token),
            () => source.TotalBytes,
            fileName,
            options);

    private static SdCardParseOptions ValidOptions(SdCardParseOptions? options)
    {
        options ??= new SdCardParseOptions();
        SdCardParseOptions.ThrowIfInvalid(options);
        return options;
    }
}
