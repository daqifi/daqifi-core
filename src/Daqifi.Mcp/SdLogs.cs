using System.Collections.Concurrent;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Diagnostics;
using Daqifi.Core.Device.SdCard;
using Microsoft.Extensions.Logging;

namespace Daqifi.Mcp;

/// <summary>
/// The tools for the SD card of a board: starting and stopping a log, and listing, downloading and deleting files.
/// </summary>
internal sealed class SdLogs(BoardAccess boards, Captures captures, ILogger logger)
{
    /// <summary>
    /// The analog channels of each SD log this server started, by <see cref="RecordingKey"/>.
    /// Firmware 3.9.1 and older do not write them into a <c>.bin</c> log, so nobody else knows them.
    /// </summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<int>> _recordedChannels =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a board has to say whether it is streaming. It reads a flag held in RAM.</summary>
    private static readonly TimeSpan StreamingStateResponseTimeout = TimeSpan.FromSeconds(1);

    public async Task<StartLoggingResult> StartLoggingAsync(
        string deviceId, string? fileName, WireSdLogFormat format, CancellationToken cancellationToken)
    {
        var fmt = format.ToCore();

        boards.RequireControl();
        var device = boards.Require(deviceId);
        ISdCardOperations sd = device;

        // Before the card is listed for a free name. Over WiFi, old firmware refuses the listing, and
        // the reason would then name a newer firmware, which cannot start a log over WiFi either.
        if (!device.IsUsbConnection)
        {
            throw new SdCardRequiresUsbException(
                "Recording to the SD card can only be started over USB, whatever the firmware. Connect "
                + "the board with a USB cable, call discover_devices, and connect to its 'serial:' "
                + "deviceId. Over WiFi, start_capture records to a file on this computer instead.");
        }

        return await device.RunExclusiveAsync(async ct =>
        {
            // Use-time backstop for #447: set_sample_rate refuses an over-cap rate and
            // EnforceSampleRateCap lowers one when configure_analog_channels moves the cap, but
            // re-check here too, since this is the point an out-of-range rate would actually
            // reach the firmware. The firmware's response to an over-cap rate is a silent one —
            // it refuses with "Data out of range" and streams zero samples, with no exception and
            // no ErrorOccurred — so failing loudly here is the only way an agent finds out before
            // a logging session comes back empty.
            var cap = boards.SampleRateCapHz(device);
            if (cap > 0 && device.SampleRateHz > cap)
            {
                throw new InvalidOperationException(
                    $"The current sample rate ({device.SampleRateHz} Hz) exceeds the " +
                    $"maximum {cap} Hz for the currently enabled channels. Call set_sample_rate " +
                    "with a value at or below the maximum before starting SD-card logging.");
            }

            SdCardRecording session;
            try
            {
                var logName = await FindFreeLogNameAsync(device, fileName, fmt, ct).ConfigureAwait(false);

                // The file this server knew by that name is gone from the card. A start that is
                // refused before this, because a log is running, leaves what is known about it.
                _recordedChannels.TryRemove(RecordingKey(device, deviceId, logName), out _);
                _recordedChannels.TryRemove(LaterFilesKey(device, deviceId, logName), out _);
                ForgetLogsNamedAsPartsOf(device, deviceId, logName);

                session = await sd.StartSdCardLoggingAsync(logName, fmt, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
            {
                throw rewritten;
            }

            _recordedChannels[RecordingKey(device, deviceId, session.FileName)] = session.AnalogChannelNumbers;
            _recordedChannels[LaterFilesKey(device, deviceId, session.FileName)] = session.AnalogChannelNumbers;

            return new StartLoggingResult(
                deviceId, session.FileName, session.Format.ToWire(), device.SampleRateHz, BoardAccess.EnabledAnalog(device),
                "The log ends when stop_sd_logging is called, or when this server closes, for example because "
                + "the user quits the assistant app. Tell the user.");
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The name to start a log with, so that the log replaces no file on the card. Firmware before
    /// 3.10.0 empties a file of that name when the log starts, and says nothing.
    /// </summary>
    /// <remarks>
    /// The folder does not count: the device picks a bucket folder itself. A card that cannot be
    /// listed fails the start too, because then nobody knows.
    /// </remarks>
    /// <param name="device">The device.</param>
    /// <param name="fileName">The name the caller asked for, or none for the date and time.</param>
    /// <param name="format">The format of the log.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <exception cref="InvalidOperationException">
    /// The log would replace a file under the name the caller asked for, or the board would shorten the name.
    /// </exception>
    private static async Task<string> FindFreeLogNameAsync(
        DaqifiStreamingDevice device, string? fileName, SdCardLogFormat format, CancellationToken cancellationToken)
    {
        // The file system of the board drops these, so the log would have another name than this one.
        if (!string.IsNullOrWhiteSpace(fileName)
            && (fileName[^1] is '.' or ' ' or '/' or '\\' || fileName.Any(char.IsControl)))
        {
            throw new InvalidOperationException(
                "A fileName cannot end with a dot, a space or a slash, or have a control character in it: the "
                + "board drops those, and the log could replace another file. The log was not started. "
                + "Use another fileName.");
        }

        var files = await ((ISdCardOperations)device).GetSdCardFilesAsync(cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            return SdCardLogNames.FindFileALogWouldReplace(files, fileName) is not { } file
                ? fileName
                : throw new InvalidOperationException(
                    $"'{file.RelativePath}' is already on the SD card, and a log with the name '{fileName}' "
                    + "would replace it, at the start or when the log gets too large for one file. The log was "
                    + "not started. Use another fileName, or none to get a name with the date and time. "
                    + "To use this name again, save the file with download_sd_file, then call delete_sd_file.");
        }

        // The same local time comes twice when summer time ends, and a card can come from another board.
        var time = device.Clock.GetLocalNow().DateTime;
        while (true)
        {
            var name = SdCardOperations.GenerateLogFileName(time, format);
            if (SdCardLogNames.FindFileALogWouldReplace(files, name) is null)
            {
                return name;
            }

            time = time.AddSeconds(1);
        }
    }

    public async Task<StopLoggingResult> StopLoggingAsync(string deviceId, CancellationToken cancellationToken)
    {
        boards.RequireControl();
        var device = boards.Require(deviceId);
        ISdCardOperations sd = device;

        return await device.RunExclusiveAsync(async ct =>
        {
            var wasLogging = sd.IsLoggingToSdCard;
            await sd.StopSdCardLoggingAsync(ct).ConfigureAwait(false);
            var note = !wasLogging ? null
                : device.LastSdCardLogWasTakenOver
                    ? "Another program had taken the board before this stop, so the log ended earlier than now. "
                      + "The stream of that program was not stopped. Tell the user."
                : device.LastSdCardLogEndedEarly
                    ? "The board had stopped recording to the SD card before this stop, so the log is shorter than "
                      + "expected. The usual cause is a card that failed or was taken out. Tell the user."
                : null;
            if (wasLogging && !device.LastSdCardLogWasTakenOver
                && await DescribeSdLossAsync(device, ct).ConfigureAwait(false) is { } loss)
            {
                note = note is null ? loss : $"{note} {loss}";
            }

            return new StopLoggingResult(deviceId, sd.IsLoggingToSdCard, note);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What the log that was just stopped has lost on its way to the card, or <c>null</c> when the board
    /// counted no loss or does not say.
    /// </summary>
    private static async Task<string?> DescribeSdLossAsync(DaqifiStreamingDevice device, CancellationToken cancellationToken)
    {
        StreamStats stats;
        try
        {
            // The board answers nothing until it has closed the file, which can take seconds. This
            // question allows for that time, and the one for the counters does not.
            await device.GetStreamOwnerAsync(cancellationToken).ConfigureAwait(false);
            stats = await device.GetStreamStatsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null; // The log has been stopped, and only this remark is missing.
        }

        return stats.SdDroppedBytes is not > 0 ? null
            : $"The board could not write {stats.SdDroppedBytes}"
              + (stats.TotalBytesStreamed is { } total ? $" of {total}" : string.Empty)
              + " bytes of this log to the SD card, so the recording has gaps and can be split into several files. Tell the user.";
    }

    /// <summary>
    /// Lists the files on the device's SD card. Available under <c>--read-only</c> on a board that is
    /// neither streaming nor recording: see <see cref="RequireNoSessionToEndAsync"/>.
    /// </summary>
    public async Task<SdFileListing> ListSdFilesAsync(string deviceId, CancellationToken cancellationToken)
    {
        var device = boards.Require(deviceId);
        ISdCardOperations sd = device;

        await RequireNoSessionToEndAsync(device, deviceId, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<SdCardFileInfo> files;
        try
        {
            files = await sd.GetSdCardFilesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }

        var entries = files.Select(SdFileEntry.From).ToList();
        return new SdFileListing(deviceId, entries.Count, entries);
    }

    /// <summary>
    /// Reports free/used/total space on the device's SD card. Available even under
    /// <c>--read-only</c>, under the same condition as <see cref="ListSdFilesAsync"/>.
    /// </summary>
    public async Task<SdStorageReport> GetSdStorageAsync(string deviceId, CancellationToken cancellationToken)
    {
        var device = boards.Require(deviceId);
        ISdCardOperations sd = device;

        await RequireNoSessionToEndAsync(device, deviceId, cancellationToken).ConfigureAwait(false);

        try
        {
            var storage = await sd.GetSdCardStorageAsync(cancellationToken).ConfigureAwait(false);
            return SdStorageReport.From(deviceId, storage);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }
    }

    /// <summary>
    /// Downloads an SD-card file to this machine and, when <paramref name="exportCsv"/> is set,
    /// parses it and writes a CSV alongside it.
    /// </summary>
    /// <remarks>
    /// Available under <c>--read-only</c>, under the same condition as <see cref="ListSdFilesAsync"/>:
    /// it reads device data and changes nothing on the card. It does write two files into this machine's temp directory, which is the only way the agent
    /// can be handed the data at all.
    /// </remarks>
    public async Task<SdDownloadReport> DownloadSdFileAsync(
        string deviceId, string fileName, bool exportCsv, CancellationToken cancellationToken)
    {
        var name = RequireFileName(fileName);
        var device = boards.Require(deviceId);
        ISdCardOperations sd = device;

        // Snapshotted BEFORE the download: the download stops the device's reader and can
        // leave the transport mid-switch on a timeout, so this is the last point the live channel
        // state is guaranteed readable. It carries the calibration and — the part that actually
        // matters — the timestamp clock, which firmware 3.7.2 and earlier do not write into SD
        // logs at all. Without it the parser falls back to a 50 MHz guess against a 42 MHz clock
        // and every reconstructed timestamp comes out ~19% fast.
        var liveConfig = exportCsv ? SdCardDeviceConfiguration.FromDevice(device) : null;

        // Ahead of the listing and again ahead of the transfer: each stops the board, and a listing
        // can take long enough for another program to start something in between.
        await RequireNoSessionToEndAsync(device, deviceId, cancellationToken).ConfigureAwait(false);

        // listingIsAuthoritative: false — a download that cannot be satisfied fails loudly on its
        // own, so an unreadable listing must never be the reason a retrievable file is refused.
        name = await ResolveFileNameAsync(sd, name, listingIsAuthoritative: false, cancellationToken)
            .ConfigureAwait(false);

        await RequireNoSessionToEndAsync(device, deviceId, cancellationToken).ConfigureAwait(false);
        boards.Require(deviceId); // again: start_capture can have taken the device during the listing

        SdCardDownloadResult download;
        try
        {
            download = await sd.DownloadSdCardFileAsync(name, progress: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }

        var localPath = download.FilePath
            ?? throw new InvalidOperationException(
                $"The download of '{name}' reported no local file path, so there is nothing to read.");

        SdLogCsv? csv = null;
        string? captureId = null;
        string? csvError = null;

        if (exportCsv)
        {
            try
            {
                csv = await SdLogExport.ExportCsvAsync(
                    localPath, name, liveConfig, device.Name, cancellationToken,
                    RecordedChannelsOf(device, deviceId, name, sd.SdCardFiles)).ConfigureAwait(false);
                csvError = csv.Warning;
                captureId = await captures.KeepRecordingAsync(deviceId, csv, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The raw file is already on disk and took the whole transfer to get there.
                // Failing the tool call here would hand back an error and no path, and the agent
                // would re-download to discover the same thing.
                csvError = csvError is null ? ex.Message : $"{csvError} {ex.Message}";
                logger.LogWarning(ex, "CSV export failed for '{FileName}'; the raw download at {Path} is unaffected.", name, localPath);
            }
        }

        return new SdDownloadReport(
            deviceId,
            download.FileName,
            download.SizeInBytes,
            LiveCaptureRunner.Milliseconds(download.Duration),
            localPath,
            csv?.CsvPath,
            csv?.Rows,
            csv?.Samples,
            csvError,
            captureId);
    }

    /// <summary>
    /// Deletes a file from the device's SD card. Destructive, so it is refused under
    /// <c>--read-only</c>, and refused outright for a name the card does not list.
    /// </summary>
    /// <remarks>
    /// The firmware accepts a delete for a name that is not on the card without complaint, and the
    /// result record carries nothing that could tell the two apart — so a caller that mistyped a
    /// name used to be told its file was gone while the file was still there. The listing is
    /// consulted first, and a name that is not in it is refused with the names that are, which is
    /// what a caller needs to correct itself.
    /// <para>
    /// Unlike the download, this passes <c>listingIsAuthoritative: true</c>: there is no later step
    /// that would fail loudly, so a listing that cannot be read has to fail the call rather than
    /// wave an unverifiable delete through.
    /// </para>
    /// </remarks>
    public async Task<SdDeleteResult> DeleteSdFileAsync(
        string deviceId, string fileName, CancellationToken cancellationToken)
    {
        boards.RequireControl();
        var name = RequireFileName(fileName);
        var device = boards.Require(deviceId);
        ISdCardOperations sd = device;

        try
        {
            name = await ResolveFileNameAsync(sd, name, listingIsAuthoritative: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }

        boards.Require(deviceId); // again: start_capture can have taken the device during the listing
        try
        {
            await sd.DeleteSdCardFileAsync(name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Rewrite(ex, deviceId) is { } rewritten)
        {
            throw rewritten;
        }

        _recordedChannels.TryRemove(RecordingKey(device, deviceId, name), out _);
        return new SdDeleteResult(deviceId, name);
    }

    /// <summary>
    /// Under <c>--read-only</c>, refuses to read the card of a board that is streaming or recording,
    /// or that does not say. Core stops a running stream before it reads the card, and that would end a
    /// session another program started (issue #1237). Sends nothing without <c>--read-only</c>.
    /// </summary>
    /// <remarks>
    /// Core asks the board too, and refuses when another client has it or when the board gives no
    /// readable answer. It goes on when the board streams to this connection, and stops the board
    /// then, which this mode must not do.
    /// </remarks>
    private async Task RequireNoSessionToEndAsync(
        DaqifiStreamingDevice device, string deviceId, CancellationToken cancellationToken)
    {
        if (!boards.IsReadOnly)
        {
            return;
        }

        var (isStreaming, reply) = await device
            .QueryStreamingStateAsync(StreamingStateResponseTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (isStreaming == false)
        {
            return;
        }

        // -221 is how firmware 3.10.0 refuses a command because of a running session.
        var isBusy = isStreaming == true || reply?.Contains("-221", StringComparison.Ordinal) == true;
        throw new InvalidOperationException(
            (isBusy
                ? $"Device '{deviceId}' is streaming or recording"
                : $"Device '{deviceId}' did not say whether it is streaming or recording"
                  + (reply is null ? string.Empty : $" (it answered {reply.Trim()})"))
            + ", and reading its SD card would end that. This server runs with --read-only, so the card "
            + "was not read. "
            + (isBusy
                ? "Let the stream or recording end, or stop it in the program that started it, then try again."
                : "Try again."));
    }

    /// <summary>
    /// Confirms the file is actually on the card before a transfer is attempted, and returns the
    /// file's path in the log directory exactly as the card spells it (Core #1174).
    /// </summary>
    /// <remarks>
    /// Asking the firmware for a file that is not there produces no answer at all: the transfer
    /// stalls and gives up 20 seconds later with "the device stopped feeding the transfer", which
    /// tells the caller to retry the one thing that cannot work. A name that does not appear in a
    /// listing is worth failing on immediately, with the names that do.
    /// <para>
    /// Free when the caller listed first — the check runs against the listing Core already cached.
    /// The re-listing on a miss is what keeps it honest: a file recorded since that listing (by
    /// <c>start_sd_logging</c>, say) is genuinely on the card, and must not be rejected for being
    /// absent from a stale snapshot.
    /// </para>
    /// </remarks>
    /// <param name="sd">The card to ask.</param>
    /// <param name="fileName">The name the caller supplied.</param>
    /// <param name="listingIsAuthoritative">
    /// Whether a listing that cannot be read should fail the call. <c>false</c> for the download,
    /// whose own transfer fails loudly, so the check can never be the reason a retrievable file is
    /// refused. <c>true</c> for the delete, where nothing later would notice: the firmware accepts
    /// a delete for an absent name silently, so an unverifiable delete must not proceed.
    /// </param>
    /// <param name="cancellationToken">Cancels the listing refresh.</param>
    internal static async Task<string> ResolveFileNameAsync(
        ISdCardOperations sd, string fileName, bool listingIsAuthoritative, CancellationToken cancellationToken)
    {
        // Core leaves the manifest of a listed recording out of its listing (Core #1235), and in a
        // cached one its recording may be missing only because it was recorded since. So a manifest
        // is looked up in a fresh, full listing.
        var isManifest = SdCardManifest.IsManifestName(fileName);

        // An ambiguous name in the cached listing is checked against a fresh one too: a file
        // deleted since may have made it unique.
        var match = isManifest ? null : Match(sd.SdCardFiles, fileName, out _);
        if (match is not null)
        {
            return match;
        }

        IReadOnlyList<SdCardFileInfo> files;
        try
        {
            files = isManifest
                ? await sd.GetSdCardFilesWithManifestsAsync(cancellationToken).ConfigureAwait(false)
                : await sd.GetSdCardFilesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch when (!listingIsAuthoritative)
        {
            // The listing is a courtesy, not a gate. If it cannot be taken — a busy card, a
            // firmware that will not answer — let the download itself be the thing that fails, so
            // this check can never be the reason a downloadable file is refused.
            return fileName;
        }

        match = Match(files, fileName, out var candidates);
        if (match is not null)
        {
            // Deleting it alone would only take the checksums from a recording that stays.
            if (listingIsAuthoritative && SdCardManifest.FindRecordingOf(match, files)?.RelativePath is { } recording)
            {
                throw new InvalidOperationException(
                    $"'{match}' has the name of the manifest of '{recording}', so it is not deleted on its own. "
                    + $"Delete '{recording}' instead: the manifest goes with the last part of the recording.");
            }

            return match;
        }

        if (candidates.Count > 1)
        {
            throw new InvalidOperationException(
                $"More than one file on the SD card is named '{fileName}'. Pass the path of the one you mean: "
                + string.Join(", ", candidates.Select(f => f.RelativePath)) + ".");
        }

        var available = files.Count == 0
            ? "The card is empty."
            : "On the card: " + string.Join(", ", files.Take(20).Select(f => f.RelativePath))
              + (files.Count > 20 ? $", and {files.Count - 20} more (call list_sd_files for all of them)." : ".");

        throw new InvalidOperationException($"There is no file named '{fileName}' on the SD card. {available}");

        // Matched without case sensitivity because the card's filesystem is not case-sensitive,
        // and what comes back is the card's own spelling of the file's path in the log directory —
        // the firmware is handed what it put in the listing rather than whatever the caller typed.
        // The path is what reaches a file in a bucket folder (Core #1174), so a caller's bare file
        // name is taken only when one entry carries it: two buckets can hold the same name.
        static string? Match(
            IReadOnlyList<SdCardFileInfo> files, string fileName, out IReadOnlyList<SdCardFileInfo> byName)
        {
            byName = Array.Empty<SdCardFileInfo>();

            var byPath = files.FirstOrDefault(
                f => string.Equals(f.RelativePath, fileName, StringComparison.OrdinalIgnoreCase));
            if (byPath is not null)
            {
                return byPath.RelativePath;
            }

            byName = files
                .Where(f => string.Equals(f.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            // The caller supplied only the leaf. Check the path supplied by the card
            // before using it in a download or delete command too.
            return byName.Count == 1 ? RequireFileName(byName[0].RelativePath) : null;
        }
    }

    /// <summary>
    /// Names one recording: the board, by its serial number when it stated one so that a reconnect
    /// under another id still finds it, and the file on its card.
    /// </summary>
    private static string RecordingKey(DaqifiDevice device, string deviceId, string fileName) =>
        $"{BoardAccess.KnownSerialNumber(device.Metadata.SerialNumber) ?? deviceId}\n{SdCardLogNames.NameWithoutFolder(fileName)}";

    /// <summary>
    /// Names the later files of a recording, which the board begins when one gets too large or a write
    /// fails. Apart from <see cref="RecordingKey"/>, because they stay when the first file is deleted.
    /// </summary>
    private static string LaterFilesKey(DaqifiDevice device, string deviceId, string logName) =>
        RecordingKey(device, deviceId, logName) + "\n";

    /// <summary>
    /// Forgets the logs whose names the later files of a new log can get. They are gone from the card, as
    /// the new log can only start then, so a file with such a name is from now on one of the new log.
    /// </summary>
    private void ForgetLogsNamedAsPartsOf(DaqifiDevice device, string deviceId, string logName)
    {
        var board = RecordingKey(device, deviceId, "");
        var log = SdCardLogNames.NameWithoutFolder(logName);
        foreach (var key in _recordedChannels.Keys)
        {
            if (key.StartsWith(board, StringComparison.OrdinalIgnoreCase)
                && string.Equals(SdCardLogNames.LogOfPart(key[board.Length..]), log, StringComparison.OrdinalIgnoreCase))
            {
                _recordedChannels.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// The analog channels of the log that a file belongs to, when this server started it. <c>null</c>
    /// also when the card has that file name in more than one folder, or when a folder was asked for and
    /// no listing shows the file: the server does not know the folder of its log.
    /// </summary>
    private IReadOnlyList<int>? RecordedChannelsOf(
        DaqifiDevice device, string deviceId, string fileName, IReadOnlyList<SdCardFileInfo> listing)
    {
        var name = SdCardLogNames.NameWithoutFolder(fileName);
        var found = listing.Where(f => string.Equals(f.FileName, name, StringComparison.OrdinalIgnoreCase)).ToList();
        var path = fileName.Trim();
        var isListedPath = found is [var only] && string.Equals(only.RelativePath, path, StringComparison.OrdinalIgnoreCase);
        return found.Count > 1 || (name != path && !isListedPath) ? null : LookUpChannels(device, deviceId, name);
    }

    private IReadOnlyList<int>? LookUpChannels(DaqifiDevice device, string deviceId, string fileName) =>
        _recordedChannels.TryGetValue(RecordingKey(device, deviceId, fileName), out var own) ? own
        : SdCardLogNames.LogOfPart(fileName) is { } log
            ? _recordedChannels.GetValueOrDefault(LaterFilesKey(device, deviceId, log))
            : null;

    /// <summary>
    /// Rewrites the SD-card failures that have an MCP-specific next step into messages naming the
    /// tool to call, and lets everything else through untouched (Core's own messages are already
    /// written for a human). Used as an exception filter, so a null return leaves the original
    /// exception — and its stack — completely unmodified.
    /// </summary>
    private static Exception? Rewrite(Exception ex, string deviceId) => ex switch
    {
        SdCardInUseByOtherClientException => new InvalidOperationException(
            $"Another program is streaming or recording on device '{deviceId}', and an SD card "
            + "operation would end that. Nothing was changed. Let it end, or stop it in the program "
            + "that started it, then try again. Only if the user wants to end it from here, call "
            + "disconnect_device and then connect_device: connecting stops it.", ex),

        // Core's message says what holds the card: an abandoned download needs a reconnect, and
        // stopping a log that is not running would not help it.
        SdCardBusyException busy => new InvalidOperationException(
            $"Device '{deviceId}' is busy with the SD card: {busy.Message} " +
            "If it is still logging, call stop_sd_logging first, then retry.", ex),

        SdCardEmptyTransferException empty => new InvalidOperationException(
            $"{empty.Message} This is also what a live-streaming session does to the SD subsystem: " +
            "run SD retrieval before streaming in the same connection, or start and stop an SD " +
            "recording to re-arm it.", ex),

        FeatureNotSupportedException { Feature: DeviceFeature.SdFileTransferOverWifi } feature =>
            new InvalidOperationException(
                "Over WiFi, the SD card can be used only with firmware newer than 3.10.0, and device "
                + $"'{deviceId}' has {(string.IsNullOrEmpty(feature.ActualVersion) ? "an unknown version" : feature.ActualVersion)}. "
                + "Over USB it works without an update: connect the board with a USB cable, call "
                + "discover_devices, and connect to its 'serial:' deviceId.", ex),

        _ => null,
    };

    /// <summary>
    /// Validates a caller-supplied SD file name and returns it trimmed.
    /// </summary>
    /// <remarks>
    /// The character check mirrors the one Core applies before putting a name into an SCPI command
    /// (quotes, newlines and semicolons), widened to every control character. It has to happen
    /// here, not just in Core: the listing pre-flight runs first and would otherwise answer a name
    /// full of newlines with "there is no file called &lt;several lines of garbage&gt;" instead of
    /// the plain "that is not a valid file name" the caller can act on.
    /// <para>
    /// The firmware opens a bucket file by its forward-slash path relative to the log directory.
    /// Check that format on every host without normalizing the path into a different file.
    /// </para>
    /// </remarks>
    private static string RequireFileName(string? fileName)
    {
        var trimmed = fileName?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new InvalidOperationException(
                "A file name is required. Call list_sd_files to see what is on the card.");
        }

        foreach (var c in trimmed)
        {
            if (char.IsControl(c) || c is '"' or ';')
            {
                throw new InvalidOperationException(
                    "That is not a valid SD file name: quotes, semicolons and control characters "
                    + "(including newlines and tabs) are not allowed. Call list_sd_files and pass a "
                    + "name exactly as it is listed.");
            }
        }

        // Split preserves empty segments, including leading and trailing slashes.
        if (trimmed.Contains('\\') || trimmed.Contains(":/", StringComparison.Ordinal) ||
            trimmed.Split('/').Any(segment => segment.Trim() is "" or "." or ".."))
        {
            throw new InvalidOperationException(
                "That is not a valid SD file name. Pass a relative path from list_sd_files, "
                + "using forward slashes and no drive, empty, '.' or '..' segments.");
        }

        return trimmed;
    }
}
