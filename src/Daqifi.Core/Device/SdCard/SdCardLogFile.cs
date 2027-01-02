using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Parses SD card log files of every format the device writes, choosing the format from the file
/// extension (.bin, .json, .csv) unless one is given.
/// </summary>
public static class SdCardLogFile
{
    private static readonly string[] _supportedExtensions = { ".bin", ".json", ".csv" };

    /// <summary>
    /// The file extensions supported for format auto-detection, in the order they are checked.
    /// </summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } = Array.AsReadOnly(_supportedExtensions);

    /// <summary>
    /// Parses an SD card log file with format auto-detection from file extension.
    /// </summary>
    /// <param name="filePath">The path to the log file.</param>
    /// <param name="options">Optional parse options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An <see cref="SdCardLogSession"/> providing lazy access to sample data.</returns>
    /// <remarks>
    /// The returned session opens its own read of the file each time
    /// <see cref="SdCardLogSession.Samples"/> is enumerated, so the file must still exist then.
    /// </remarks>
    public static Task<SdCardLogSession> ParseFileAsync(
        string filePath,
        SdCardParseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePath);

        return DetectFormat(filePath) switch
        {
            SdCardLogFormat.Protobuf => new SdCardFileParser().ParseFileAsync(filePath, options, cancellationToken),
            SdCardLogFormat.Json => new SdCardJsonFileParser().ParseFileAsync(filePath, options, cancellationToken),
            SdCardLogFormat.Csv => new SdCardCsvFileParser().ParseFileAsync(filePath, options, cancellationToken),
            var format => throw new ArgumentException($"Unsupported format: {format}", nameof(filePath))
        };
    }

    /// <summary>
    /// Parses an SD card log file from a stream with format auto-detection from file name.
    /// </summary>
    /// <param name="fileStream">A readable stream containing the log data.</param>
    /// <param name="fileName">The file name (used for format detection and metadata).</param>
    /// <param name="options">Optional parse options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An <see cref="SdCardLogSession"/> providing lazy access to sample data.</returns>
    /// <remarks>
    /// The session reads <paramref name="fileStream"/> lazily: keep the stream open and do not
    /// read from it yourself until you have finished enumerating
    /// <see cref="SdCardLogSession.Samples"/>. A seekable stream is re-read from its starting
    /// position on each enumeration, and only one enumeration may be in flight at a time; a
    /// forward-only stream cannot be re-read, so its contents are decoded up front instead.
    /// </remarks>
    public static async Task<SdCardLogSession> ParseAsync(
        Stream fileStream,
        string fileName,
        SdCardParseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileStream);
        ArgumentNullException.ThrowIfNull(fileName);

        var format = DetectFormat(fileName);
        return await ParseWithFormatAsync(fileStream, fileName, format, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses an SD card log file using an explicitly specified format.
    /// </summary>
    /// <param name="fileStream">A readable stream containing the log data.</param>
    /// <param name="fileName">The file name (used for metadata and date extraction).</param>
    /// <param name="format">The log file format.</param>
    /// <param name="options">Optional parse options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An <see cref="SdCardLogSession"/> providing lazy access to sample data.</returns>
    /// <remarks>
    /// The session reads <paramref name="fileStream"/> lazily: keep the stream open and do not
    /// read from it yourself until you have finished enumerating
    /// <see cref="SdCardLogSession.Samples"/>. A seekable stream is re-read from its starting
    /// position on each enumeration, and only one enumeration may be in flight at a time; a
    /// forward-only stream cannot be re-read, so its contents are decoded up front instead.
    /// </remarks>
    public static Task<SdCardLogSession> ParseWithFormatAsync(
        Stream fileStream,
        string fileName,
        SdCardLogFormat format,
        SdCardParseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return format switch
        {
            SdCardLogFormat.Protobuf => new SdCardFileParser().ParseAsync(fileStream, fileName, options, cancellationToken),
            SdCardLogFormat.Json => new SdCardJsonFileParser().ParseAsync(fileStream, fileName, options, cancellationToken),
            SdCardLogFormat.Csv => new SdCardCsvFileParser().ParseAsync(fileStream, fileName, options, cancellationToken),
            _ => throw new ArgumentException($"Unsupported format: {format}", nameof(format))
        };
    }

    /// <summary>
    /// Joins the logs of one recording that the board split into several files: <c>log_….bin</c>,
    /// <c>log_…-1.bin</c>, <c>log_…-2.bin</c> and so on.
    /// </summary>
    /// <param name="parts">The parsed logs, in the order the board wrote them, with none left out.</param>
    /// <returns>
    /// One log with the name, the start and the configuration of the first one. Each later log begins
    /// where the tick counter of the board puts it, so the samples lost at a split show as a pause.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// There is no log, or the logs can't be of one recording: they state different devices, one is in
    /// volts and another in ADC codes, or they have no common timestamp frequency.
    /// </exception>
    /// <remarks>
    /// <para>The counter begins again after 2^32 ticks, which is 102 s at 42 MHz. A longer pause between
    /// two logs comes out too short by that time, and nothing in the files shows it. So don't join
    /// logs when one between them is missing.</para>
    /// <para>In a log with analog and digital samples, the last second before that turn is not certain
    /// either (101.3 to 102.3 s at 42 MHz). Firmware 3.9.1 and older writes some digital samples late, so
    /// such a pause before a sample of the other kind counts as a step back of less than one second. It
    /// counts as a pause when the step would end before the first sample of the recording.</para>
    /// <para>The logs are read when <see cref="SdCardLogSession.Samples"/> is enumerated, one after the
    /// other, so keep their files or streams until then. Each log reports to the
    /// <see cref="SdCardParseOptions.Progress"/> it was parsed with.</para>
    /// </remarks>
    public static SdCardLogSession Join(IReadOnlyList<SdCardLogSession> parts) => SdCardJoinedLog.Join(parts);

    /// <summary>
    /// Detects the SD card log file format from the file extension.
    /// </summary>
    /// <param name="fileName">The file name or path.</param>
    /// <returns>The detected <see cref="SdCardLogFormat"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when the file extension is not supported.</exception>
    public static SdCardLogFormat DetectFormat(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);

        if (!TryDetectFormat(fileName, out var format))
        {
            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            throw new ArgumentException($"Unsupported file extension: {ext}. Supported extensions are .bin, .json, .csv", nameof(fileName));
        }

        return format;
    }

    /// <summary>
    /// Attempts to detect the SD card log file format from the file extension.
    /// </summary>
    /// <param name="fileName">The file name or path.</param>
    /// <param name="format">The detected <see cref="SdCardLogFormat"/>, if the extension is supported.</param>
    /// <returns><c>true</c> if the extension was recognized; otherwise <c>false</c>.</returns>
    public static bool TryDetectFormat(string fileName, out SdCardLogFormat format)
    {
        ArgumentNullException.ThrowIfNull(fileName);

        switch (Path.GetExtension(fileName).ToLowerInvariant())
        {
            case ".bin":
                format = SdCardLogFormat.Protobuf;
                return true;
            case ".json":
                format = SdCardLogFormat.Json;
                return true;
            case ".csv":
                format = SdCardLogFormat.Csv;
                return true;
            default:
                format = default;
                return false;
        }
    }
}
