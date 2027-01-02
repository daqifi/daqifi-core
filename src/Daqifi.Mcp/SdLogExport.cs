using System.Text;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Google.Protobuf;

namespace Daqifi.Mcp;

/// <summary>A downloaded log as a CSV file.</summary>
/// <param name="Rows">The CSV lines after the header.</param>
/// <param name="Samples">The entries of the log.</param>
/// <param name="Warning">What the caller has to know about the file, or null.</param>
internal sealed record SdLogCsv(string CsvPath, long Rows, long Samples, string? Warning)
{
    /// <summary>The analog columns, in the order of the file: AI0, AI1...</summary>
    internal required IReadOnlyList<string> AnalogColumns { get; init; }

    /// <summary>The unit of the analog columns, or null when the log does not tell.</summary>
    internal string? Unit { get; init; }

    /// <summary>
    /// The part of <see cref="Warning"/> about the values: some are missing, or may be of another
    /// channel. Null when there is no such doubt. An unknown start time is none.
    /// </summary>
    internal string? DataProblem { get; init; }

    /// <summary>Whether a value may be of another input than its column says, with the calibration of that one.</summary>
    internal bool ChannelsAreUncertain { get; init; }
}

/// <summary>Writes a downloaded SD card log as a CSV file.</summary>
internal static class SdLogExport
{
    /// <summary>
    /// Write buffer for the CSV a download exports. An exported CSV is several times the size of
    /// the log it came from — a row per timestamp, a column per channel — so it is worth more than
    /// the 4 KB a <see cref="FileStream"/> defaults to.
    /// </summary>
    /// <remarks>
    /// Deliberately its own number rather than <see cref="SdCardParseOptions.BufferSize"/>: that
    /// one is how much of the raw log is read at a time, this one is how much CSV is held before
    /// it goes to disk. They happen to be equal today, and nothing should have to keep them that
    /// way.
    /// </remarks>
    private const int CsvWriteBufferBytes = 64 * 1024;

    /// <summary>
    /// Parses a downloaded log and writes a CSV next to it, returning the CSV path, the two counts
    /// the caller reports (CSV lines and log entries), and a warning when the CSV was written but
    /// is known to be incomplete or its channels are not known.
    /// </summary>
    /// <param name="localPath">The downloaded file.</param>
    /// <param name="deviceFileName">The file's name on the card.</param>
    /// <param name="liveConfig">The connected device's configuration, for what the log leaves out.</param>
    /// <param name="deviceName">The device name to build the column names from.</param>
    /// <param name="cancellationToken">Cancels the export.</param>
    /// <param name="recordedChannels">
    /// The analog channels the log was started with, or <c>null</c> when this server did not start it.
    /// </param>
    internal static async Task<SdLogCsv> ExportCsvAsync(
        string localPath,
        string deviceFileName,
        SdCardDeviceConfiguration? liveConfig,
        string? deviceName,
        CancellationToken cancellationToken,
        IReadOnlyList<int>? recordedChannels = null)
    {
        var format = DetectFormat(localPath, deviceFileName);

        var progress = new LastParseProgress();
        var parseOptions = new SdCardParseOptions
        {
            ConfigurationOverride = liveConfig,
            AnalogChannelNumbers = recordedChannels is { Count: > 0 } ? recordedChannels : null,
            Progress = progress,
        };

        var stream = new FileStream(
            localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: parseOptions.BufferSize, useAsync: true);

        await using (stream.ConfigureAwait(false))
        {
            var session = await SdCardLogFile
                .ParseWithFormatAsync(stream, Path.GetFileName(deviceFileName), format, parseOptions, cancellationToken)
                .ConfigureAwait(false);

            // More values in an entry than channels were recorded: another program has since written
            // a file of this name, so what this server recorded says nothing about it. The parse has
            // seen only the start of the log here; the export below looks at the rest.
            if (parseOptions.AnalogChannelNumbers is { } known && session.ObservedAnalogValueCount > known.Count)
            {
                return await ExportCsvAsync(localPath, deviceFileName, liveConfig, deviceName, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Core's adapter, not a local one: the file's own status message wins and the live
            // device fills in when the log carries none, which is what AsSampleSource does. Zero
            // is the honest last resort — a device with no analog channels exports the digital
            // column alone rather than inventing width.
            var source = session.AsSampleSource(liveConfig, deviceName);

            // Appended, not swapped: the firmware logs in CSV as well as protobuf and JSON, and
            // Core's temp file keeps the device-side extension — so Path.ChangeExtension(".csv")
            // would hand back the path of the file being read for a .csv log and truncate the
            // download on the way to parsing it. A suffix cannot collide with what it is added to.
            var csvPath = localPath + ".csv";

            // The log holds clock ticks and no date. Without a date in its name Core counts from the
            // moment of the parse, and written as absolute times that reads like the recording's own.
            var startIsKnown = session.CreatedDate is not null;

            // Every failure from here on deletes the file it was writing. A caller that is told
            // "no CSV" gets CsvPath=null, so a half-written one left on disk would be litter
            // nobody can name — not even to clean it up. The delete runs after the streams have
            // been disposed by the blocks below, which is what makes it work on Windows too.
            try
            {
                // useAsync, like the input stream above: CsvExporter writes through WriteAsync for
                // every row, and a FileStream opened without it services those on the thread pool
                // instead of the OS async path. See CsvWriteBufferBytes for why the buffer is its
                // own number and not the parse buffer.
                var fileStream = new FileStream(
                    csvPath, FileMode.Create, FileAccess.Write, FileShare.Read,
                    bufferSize: CsvWriteBufferBytes, useAsync: true);
                await using (fileStream.ConfigureAwait(false))
                {
                    var writer = new StreamWriter(fileStream);
                    await using (writer.ConfigureAwait(false))
                    {
                        await new CsvExporter()
                            .ExportAsync(source, writer, new CsvExportOptions { UseRelativeTime = !startIsKnown }, progress: null, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                if (source.SampleCount == 0)
                {
                    // A header and nothing else reads like a successful export of a file that had
                    // no data in it. Say so instead, and leave the raw download in place for
                    // whoever wants to look at why.
                    throw new InvalidOperationException(
                        $"'{deviceFileName}' parsed to zero samples, so no CSV was written. The raw file is still available at the returned path.");
                }
            }
            catch
            {
                TryDelete(csvPath);
                throw;
            }

            // The same check as above, for a wider entry that came later in the log.
            if (parseOptions.AnalogChannelNumbers is { } listed && source.WidestAnalogEntry > listed.Count)
            {
                TryDelete(csvPath);
                return await ExportCsvAsync(localPath, deviceFileName, liveConfig, deviceName, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Reported rather than thrown, and the CSV is kept: the columns that did map are real
            // data. Silence is the one unacceptable option — an agent analysing a CSV that quietly
            // lost channels has no way to notice.
            var problem = source.DroppedAnalogColumns > 0
                ? $"The CSV is incomplete: samples in '{deviceFileName}' carry {source.AnalogChannelCount + source.DroppedAnalogColumns} " +
                  $"analog values but only {source.AnalogChannelCount} analog channels are known, so {source.DroppedAnalogColumns} " +
                  "column(s) were dropped."
                : null;

            // A reading can name a channel the CSV has no column for, with no change in width,
            // so the dropped-column check above cannot see it (#1122).
            if (source.UnmappedAnalogValueCount > 0)
            {
                var unmapped =
                    $"The CSV is incomplete: {source.UnmappedAnalogValueCount} analog value(s) in '{deviceFileName}' are of a " +
                    "channel the CSV has no column for, and were left out. The raw file at the returned path holds the complete recording.";
                problem = problem is null ? unmapped : $"{problem} {unmapped}";
            }

            // The parser leaves out a row it cannot read and goes on, so the counts above look
            // like those of a whole file.
            if (progress.Last is { RowsSkipped: > 0 } or { TruncatedFinalRow: true })
            {
                var skipped = "The CSV is incomplete:"
                    + (progress.Last.RowsSkipped > 0
                        ? $" {progress.Last.RowsSkipped} row(s) of '{deviceFileName}' could not be read completely."
                        : string.Empty)
                    + (progress.Last.TruncatedFinalRow
                        ? $" The last row at the end of '{deviceFileName}' was cut off and was left out."
                        : string.Empty);
                problem = problem is null ? skipped : $"{problem} {skipped}";
            }

            // Nothing names the channels, so Core took the values as AI0, AI1... by position, for
            // the column names and for the calibration. That can be wrong without looking wrong. Asked
            // of what the export wrote: the values can start after the part the parse looked at.
            var channelsAreUncertain = source.HasUnnamedAnalogValues
                || (session.AnalogChannelNumbers is null && source.WidestAnalogEntry > 0);
            if (channelsAreUncertain)
            {
                var unnamed =
                    $"'{deviceFileName}' does not say which analog channels some or all of its values are from, and this "
                    + "server did not record them. The CSV takes those values as AI0, AI1, ... in order, for the column names "
                    + "and for the calibration. They are correct only if the channels enabled for the recording started at AI0 "
                    + "with no gaps.";
                problem = problem is null ? unnamed : $"{problem} {unnamed}";
            }

            var undated = startIsKnown
                ? null
                : $"The start time is not known, because '{deviceFileName}' has no date in its name. "
                    + "The CSV has a 'Relative Time (s)' column, in seconds from its first row, instead of dates and times.";

            return new SdLogCsv(
                csvPath, source.RowCount, source.SampleCount,
                problem is null ? undated : undated is null ? problem : $"{problem} {undated}")
            {
                AnalogColumns = source.Channels.Where(c => c.ChannelType == ChannelType.Analog).Select(c => c.ChannelName).ToList(),
                Unit = source.ValueUnit,
                DataProblem = problem,
                ChannelsAreUncertain = channelsAreUncertain,
            };
        }
    }

    /// <summary>
    /// Reads the format of a downloaded log from its first bytes. A log can be started with any name
    /// and any format, and a protobuf log that is read as CSV can give rows nobody recorded. The
    /// device-side name decides only what the bytes leave open.
    /// </summary>
    private static SdCardLogFormat DetectFormat(string localPath, string deviceFileName)
    {
        using var stream = File.OpenRead(localPath);
        var buffer = new byte[4096]; // several JSON records of a board with 16 channels
        var start = buffer.AsSpan(0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
        if (start.IsEmpty)
        {
            return SdCardLogFile.DetectFormat(deviceFileName);
        }

        var nameIsKnown = SdCardLogFile.TryDetectFormat(deviceFileName, out var named);

        // A text log has no control characters but tabs and line ends. The first message of a protobuf
        // log always has some, in its field tags.
        var isText = true;
        foreach (var value in start[..Math.Min(start.Length, 64)])
        {
            isText &= value >= 0x20 || value is (byte)'\t' or (byte)'\n' or (byte)'\r';
        }

        if (isText)
        {
            var text = Encoding.UTF8.GetString(start).TrimStart();
            if (text.StartsWith('{'))
            {
                return SdCardLogFormat.Json;
            }

            if (text.StartsWith('#'))
            {
                return SdCardLogFormat.Csv;
            }

            // A part of a split log can start in the middle of a record, so its first line says
            // nothing. The complete lines after it do.
            foreach (var line in text.Split('\n').Skip(1).SkipLast(1).Select(l => l.Trim()))
            {
                if (line.StartsWith('{'))
                {
                    return SdCardLogFormat.Json;
                }

                if (line.Contains(',') && line.AsSpan().IndexOfAny("{}[]\":") < 0)
                {
                    return SdCardLogFormat.Csv;
                }
            }

            return nameIsKnown && named == SdCardLogFormat.Json ? SdCardLogFormat.Json : SdCardLogFormat.Csv;
        }

        if (nameIsKnown && named == SdCardLogFormat.Protobuf)
        {
            return named;
        }

        try
        {
            stream.Position = 0;
            DaqifiOutMessage.Parser.ParseDelimitedFrom(stream);
            return SdCardLogFormat.Protobuf;
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new InvalidOperationException(
                $"The format of '{deviceFileName}' is not known, so no CSV was written: the file does not start with text, " +
                "as a CSV or JSON log does, nor with a protobuf message. The raw file is still available at the returned path.",
                ex);
        }
    }

    /// <summary>
    /// Keeps the last parse report, which carries the totals of the file. <see cref="Progress{T}"/>
    /// would deliver it later, on another thread.
    /// </summary>
    private sealed class LastParseProgress : IProgress<SdCardParseProgress>
    {
        public SdCardParseProgress? Last { get; private set; }

        public void Report(SdCardParseProgress value) => Last = value;
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort; a leftover temp file is not worth failing over */ }
    }
}
