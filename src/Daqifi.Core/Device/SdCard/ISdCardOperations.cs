using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Defines operations for interacting with a device's SD card for data logging and file management.
/// </summary>
/// <remarks>
/// The device has one stream, and it has to be stopped before the card can be listed, read, measured,
/// changed or logged to. When another program streams or records on the device, these operations
/// change nothing and throw <see cref="SdCardInUseByOtherClientException"/>, a
/// <see cref="SdCardBusyException"/>. A device that does not say whose stream it runs is left alone
/// too: they throw <see cref="SdCardOperationException"/> then, and work once
/// the caller has stopped its own stream and tries again.
/// </remarks>
public interface ISdCardOperations
{
    /// <summary>
    /// Raised before SD-card logging starts when a low-free-space condition is detected by
    /// <see cref="CheckSdCardSpaceAsync"/> — either the card is nearly full or the planned capture
    /// will not fit. The warning is advisory: it does not block logging. Subscribers can surface a
    /// confirmable prompt and let the user proceed.
    /// </summary>
    event EventHandler<LowSdSpaceWarningEventArgs>? LowSdSpaceWarning;

    /// <summary>
    /// Gets a value indicating whether the device is currently logging data to the SD card.
    /// </summary>
    /// <remarks>
    /// It goes false when the session ends, by <see cref="StopSdCardLoggingAsync"/>,
    /// <see cref="IStreamingDevice.StopStreaming"/>, or a stop command sent any other way,
    /// including the one <see cref="DaqifiDevice.InitializeAsync"/> sends. It also goes false when
    /// the connection ends, by a disconnect or a lost link: this object then knows nothing of what
    /// the device is doing, although nothing has told the device to stop.
    /// </remarks>
    bool IsLoggingToSdCard { get; }

    /// <summary>
    /// Gets the most recently retrieved list of files on the SD card, without the manifests of the
    /// recordings in it (see <see cref="GetSdCardFilesAsync"/>).
    /// </summary>
    IReadOnlyList<SdCardFileInfo> SdCardFiles { get; }

    /// <summary>
    /// Retrieves the list of files stored on the device's SD card.
    /// </summary>
    /// <remarks>
    /// Firmware v3.10.0 and later writes an integrity manifest, <c>&lt;recording&gt;.mfst</c>, for
    /// each recording. It is not a log file, so it is left out while its recording, or a part of
    /// it (<c>exp-1.csv</c>), is listed; it can still be downloaded or deleted by name. A manifest
    /// whose recording is gone is listed, under its own <c>.mfst</c> name: the device refuses a new
    /// recording under that name until the manifest is deleted (issue #1235). The listing goes by
    /// name, so any other file named like the manifest of a listed file is left out too.
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation, containing the list of files.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">
    /// Thrown when a logging session is running (<see cref="IsLoggingToSdCard"/>). The device
    /// cannot serve a listing from a card it is writing to, and taking the card off streaming to
    /// read the directory would end the recording, so the listing refuses instead of changing the
    /// session. Stop the session first (closes #851).
    /// </exception>
    /// <exception cref="SdCardNotPresentException">Thrown when no SD card is installed in the device.</exception>
    /// <exception cref="SdCardFilesystemException">
    /// Thrown when the SD card filesystem cannot satisfy the request (e.g. corrupt card,
    /// unreadable directory). A log directory that is simply not on the card is not one of
    /// these: a new card has no log directory until the first capture writes one, so the listing
    /// reports it as an empty card and returns an empty list (closes #730). An absent card still
    /// throws <see cref="SdCardNotPresentException"/>, and a directory the device could not read
    /// for any other reason still throws this.
    /// </exception>
    /// <exception cref="SdCardOperationException">Thrown when the device returned an SCPI error that did not match a more specific condition. An empty directory returns an empty list rather than throwing.</exception>
    /// <exception cref="SdCardListIncompleteException">
    /// Thrown when the listing cannot be trusted as complete. Either the device did not answer
    /// — the <c>SYSTem:ERRor?</c> terminator appended to the listing query never came back — or
    /// it did answer and its own end-of-listing marker reported the walk as incomplete or failed
    /// (<c>__END_OF_LIST__</c> with <c>INCOMPLETE</c>, <c>FAILED</c>, or any status other than
    /// <c>OK</c>; firmware #794), or — on firmware that emits that marker, v3.8.0 and above —
    /// the listing lacks the required marker. Even if an error line follows real entries,
    /// the walk may have stopped early (#1180). The last complete listing stays cached.
    /// When the device itself said <c>INCOMPLETE</c>, which it says on every listing of a card with
    /// a damaged folder entry, <see cref="SdCardListIncompleteException.ListedFiles"/> has the files
    /// it did list, and they can be downloaded (#1435).
    /// More specific device errors, such as a missing card, still take precedence.
    /// <para>
    /// One case stays outside what Core can see: firmware that answers
    /// <c>__END_OF_LIST__ OK</c> with no entries while the directory was in fact unreadable is
    /// claiming a finished walk, and Core has no second source to contradict it. That is a
    /// firmware-side report of "I could not look" as "there is nothing there", tracked as a
    /// companion to <c>daqifi-nyquist-firmware#925</c>; below v3.8.0, where there is no marker,
    /// Core cannot distinguish a short walk from a complete one at all and an empty listing is
    /// taken at face value.
    /// </para>
    /// </exception>
    Task<IReadOnlyList<SdCardFileInfo>> GetSdCardFilesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetSdCardFilesAsync"/> with every manifest in it, for a caller that has to resolve
    /// a manifest's name against all that is on the card.
    /// </summary>
    internal Task<IReadOnlyList<SdCardFileInfo>> GetSdCardFilesWithManifestsAsync(CancellationToken cancellationToken)
        => GetSdCardFilesAsync(cancellationToken);

    /// <summary>
    /// Retrieves the free and total byte counts of the device's SD card.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation, containing the SD card storage info.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">Thrown when the device is currently logging to SD card.</exception>
    /// <exception cref="SdCardNotPresentException">Thrown when no SD card is installed in the device.</exception>
    /// <exception cref="Daqifi.Core.Device.FeatureNotSupportedException">Thrown when the device's firmware does not recognize the storage query (SCPI -113 "Undefined header"), typically because it predates the minimum supported firmware.</exception>
    /// <exception cref="SdCardOperationException">Thrown when the device returned an SCPI error or an unparseable response.</exception>
    Task<SdCardStorageInfo> GetSdCardStorageAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Queries the SD card's free space and evaluates it against the optional planned capture, raising
    /// <see cref="LowSdSpaceWarning"/> when the card is nearly full or the capture will not fit.
    /// Intended to be called immediately before <see cref="StartSdCardLoggingAsync(string?, SdCardLogFormat, CancellationToken)"/> as a pre-flight check.
    /// </summary>
    /// <param name="plannedCapture">
    /// An optional estimate of the upcoming capture. When supplied, the result includes a "won't fit"
    /// check and a truncation ETA. When omitted, only the "nearly full" threshold is applied.
    /// </param>
    /// <param name="minimumFreeBytes">
    /// The "nearly full" threshold in bytes. Defaults to <see cref="SdCardSpaceCheck.DefaultMinimumFreeBytes"/> (100 MB).
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>
    /// A task that resolves to the evaluated <see cref="SdCardSpaceCheckResult"/>. The check never blocks
    /// logging; callers decide whether to proceed based on <see cref="SdCardSpaceCheckResult.ShouldWarn"/>.
    /// </returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">Thrown when the device is currently logging to SD card.</exception>
    /// <exception cref="SdCardNotPresentException">Thrown when no SD card is installed in the device.</exception>
    /// <exception cref="SdCardOperationException">Thrown when the device returned an SCPI error or an unparseable response.</exception>
    Task<SdCardSpaceCheckResult> CheckSdCardSpaceAsync(
        SdCardCaptureEstimate? plannedCapture = null,
        long minimumFreeBytes = SdCardSpaceCheck.DefaultMinimumFreeBytes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the firmware-enforced minimum free-space floor on the SD card. When set, the firmware refuses
    /// to start an SD-output stream once free space would drop below the floor, surfacing a
    /// <c>-200 "Execution error"</c> rather than silently truncating. This is the optional hand-off to the
    /// firmware gate; the client-side <see cref="LowSdSpaceWarning"/> remains the primary UX surface.
    /// </summary>
    /// <remarks>
    /// The device checks the floor when an SD log starts, so setting it during a log affects the
    /// next one and leaves the running one alone. The value is read back from the device to
    /// confirm it, and for that a live stream this object is running is paused and resumed
    /// afterwards; an SD log is not. The device forgets the floor when it reboots.
    /// </remarks>
    /// <param name="bytes">The minimum free space to keep available, in bytes. Use 0 to disable the gate.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that completes once the device reports the new floor.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="System.ArgumentOutOfRangeException">Thrown when <paramref name="bytes"/> is negative.</exception>
    /// <exception cref="SdCardOperationException">
    /// Thrown when the device reports a different floor or refuses the command, or does not
    /// answer, in which case whether the floor changed is unknown.
    /// </exception>
    Task SetSdCardMinimumFreeSpaceAsync(long bytes, CancellationToken cancellationToken = default);

    /// <summary>
    /// Turns CRC-protected SD card writes on or off (firmware v3.9.0 and later).
    /// </summary>
    /// <remarks>
    /// <para>
    /// With protection on, the card checks a CRC on every block and the device writes each block
    /// on its own. A block the card picked up from other traffic on the shared SPI bus then fails
    /// its check and is refused, instead of being written over whatever sector it landed on. That
    /// is the failure that corrupted the card's FAT in <c>daqifi-nyquist-firmware#1217</c>. Turn
    /// it on when the integrity of a log matters more than how fast it can be written.
    /// </para>
    /// <para>
    /// <b>It costs throughput.</b> It takes roughly two thirds off the SD write speed, leaving
    /// about a third, so a sample rate that logs cleanly unprotected may not keep up protected. It
    /// also makes a WiFi connection much less responsive while the device is logging to the card
    /// (<c>daqifi-nyquist-firmware#1234</c>): commands sent over WiFi during an SD log can stall.
    /// Both are why the device ships with it off.
    /// </para>
    /// <para>
    /// The device accepts the change only while SD storage is off and idle. This call refuses
    /// while this object is running an SD log rather than stopping it: stop the log with
    /// <see cref="StopSdCardLoggingAsync"/> first. A live stream this object is running is paused
    /// for the command and resumed afterwards, as the other SD operations do. Nothing else is
    /// stopped: an SD log another connection is recording is left to the device to refuse.
    /// </para>
    /// <para>
    /// A change takes a second or two. The device applies it by re-initializing the card, which
    /// cannot be mounted until the device picks it up again at its next card check. This call
    /// confirms a card is ready by mounting it (the storage-space query) and then reads back the
    /// mode the card came up in, so an SD log or file operation started right after it finds the
    /// card in that mode. That check runs even when the value did not change, so an empty slot
    /// reports <see cref="SdCardCrcProtectionResult.Pending"/> rather than
    /// <see cref="SdCardCrcProtectionResult.Applied"/>. Calls on one device run one at a time,
    /// each through to its confirmation, and an SD log started during a change waits for it.
    /// </para>
    /// <para>
    /// <b>The device forgets the setting every time it boots</b>, and Core does not re-apply it.
    /// Set it again after each connect, and after a reboot. Read it back with
    /// <see cref="GetSdCardCrcProtectionAsync"/> before a capture whose integrity matters.
    /// </para>
    /// </remarks>
    /// <param name="enabled"><c>true</c> to turn protection on; <c>false</c> for the fast default.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>
    /// <see cref="SdCardCrcProtectionResult.Applied"/> once a card is mounted in the new mode,
    /// or <see cref="SdCardCrcProtectionResult.Pending"/> when the device stored the change but no
    /// card is ready with it yet. <see cref="SdCardCrcProtectionResult.Pending"/> lists the
    /// causes and what each blocks.
    /// </returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">
    /// Thrown when the device has no SD card slot or its firmware predates v3.9.0
    /// (<see cref="DeviceFeature.SdCardCrcProtection"/>). Nothing is sent.
    /// </exception>
    /// <exception cref="SdCardBusyException">
    /// Thrown when the SD card is in use, so the setting was not changed. Either this object is
    /// running an SD log (<see cref="IsLoggingToSdCard"/>), in which case nothing is sent, or the
    /// device refused with SCPI <c>-221</c> (settings conflict) because its SD storage is enabled
    /// or still busy — for example a format that is still running, or SD storage turned on by
    /// another connection. Let it finish or turn SD storage off, then try again.
    /// </exception>
    /// <exception cref="SdCardOperationException">
    /// Thrown when the device answered with any other SCPI error, did not answer at all, or
    /// reported an error that cannot be told apart from one an earlier command left queued; in
    /// the last two cases whether the setting changed is unknown, and
    /// <see cref="GetSdCardCrcProtectionAsync"/> reads what the device holds. Also thrown when
    /// the card came back in the other mode, because something other than this call (another
    /// connection, a raw command) changed the setting while it waited.
    /// </exception>
    Task<SdCardCrcProtectionResult> SetSdCardCrcProtectionAsync(bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads whether CRC-protected SD card writes are on (firmware v3.9.0 and later). See
    /// <see cref="SetSdCardCrcProtectionAsync"/> for what the setting does and what it costs.
    /// </summary>
    /// <remarks>
    /// This asks the device rather than remembering the last value set, because the device
    /// forgets the setting on every boot: a device that rebooted since it was set reports
    /// <c>false</c> here. The answer is the value the device holds, which may still be waiting to
    /// be applied (<see cref="SdCardCrcProtectionResult.Pending"/>). Safe to call during an SD log.
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns><c>true</c> when protection is on; otherwise <c>false</c>.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">
    /// Thrown when the device has no SD card slot or its firmware predates v3.9.0
    /// (<see cref="DeviceFeature.SdCardCrcProtection"/>). Nothing is sent.
    /// </exception>
    /// <exception cref="SdCardOperationException">
    /// Thrown when the device answered with a SCPI error or with no readable <c>0</c> or
    /// <c>1</c>. A live stream running at the time can bury the answer among stream data.
    /// </exception>
    Task<bool> GetSdCardCrcProtectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts logging data to the SD card and returns the effective session details.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The log records the channels enabled on the device when it starts. Choose them first with
    /// <see cref="IStreamingDevice.EnableChannels"/> and <see cref="IStreamingDevice.DisableAllChannels"/>.
    /// The returned <see cref="SdCardRecording"/> names them, and the start sets the device's
    /// digital port enable from the digital channels enabled, so the port is recorded exactly when
    /// one of them is.
    /// </para>
    /// <para>
    /// The device does not answer the commands that start a log, so Core empties the device's
    /// error queue before the first command, and reads it again ahead of the start and once the start
    /// has gone out. When the device refused the file name or a setting, no start is sent: the
    /// device would still hold the name of the last log, which firmware before 3.10.0 writes over.
    /// When the device refused any of it, the start throws <see cref="SdCardLogStartRefusedException"/>,
    /// puts the device back as it was, and leaves
    /// <see cref="DaqifiStreamingDevice.IsLoggingToSdCard"/> <c>false</c>. A start the queue cannot
    /// confirm (the reply to the first read after it goes missing or stops short, and a second read
    /// finds no error) is ended the same way and throws <see cref="DeviceCommandFailedException"/>;
    /// so is a start whose queue cannot be emptied beforehand, in which case no start is sent. A successful start therefore returns only once
    /// the device has finished starting, which waits for the card. A live stream running when the
    /// start is called is stopped first; a start that fails resumes it.
    /// </para>
    /// <para>
    /// This method does not perform a free-space pre-flight. To warn the user about a near-full card
    /// before committing to a capture, call <see cref="CheckSdCardSpaceAsync"/> first and let the user
    /// decide whether to proceed.
    /// </para>
    /// </remarks>
    /// <param name="fileName">
    /// The name of the log file. If null or empty, a timestamped name is generated automatically
    /// using the pattern "log_YYYYMMDD_HHMMSS" with an extension matching <paramref name="format"/>
    /// (.bin for Protobuf, .json for JSON, .csv for CSV).
    /// </param>
    /// <param name="format">The logging format to use. Defaults to <see cref="SdCardLogFormat.Protobuf"/>.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>
    /// A task that resolves to an <see cref="SdCardRecording"/> carrying the effective on-card
    /// file name (supplied or auto-generated), the logging format and the channels recorded, so
    /// callers can report, download, parse, or later delete the log without re-deriving Core's
    /// naming convention or keeping their own record of the channel set.
    /// </returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardRequiresUsbException">
    /// Thrown when the device is not connected over USB/serial. Nothing is sent.
    /// </exception>
    /// <exception cref="SdCardBusyException">Thrown when an SD log is already starting, recording or stopping.</exception>
    /// <exception cref="System.ArgumentException">Thrown when the file name contains invalid characters.</exception>
    /// <exception cref="SdCardLogStartRefusedException">
    /// Thrown when the device refused the start, for example because no card is ready, the sample
    /// rate is more than the card can take, or the file name is already on the card. Nothing is
    /// recorded, and that file is not changed.
    /// </exception>
    /// <exception cref="SdCardOperationException">
    /// Thrown when the firmware is older than 3.10.0 and the card could not be listed. That firmware
    /// replaces a file without a word, so for a <paramref name="fileName"/> of the caller Core looks
    /// for the file itself, and does not start a log when it cannot tell.
    /// </exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the start could not be confirmed: the error queue could not be read to "No
    /// error" before the first command or ahead of the start (no start is sent), or the first read after the start got no
    /// complete reply (Core stops the log). Either way nothing is recorded.
    /// </exception>
#pragma warning disable RS0027 // Shipped before the overload with overwrite, which takes every parameter as required, so a call that leaves options out cannot be ambiguous.
    Task<SdCardRecording> StartSdCardLoggingAsync(string? fileName = null, SdCardLogFormat format = SdCardLogFormat.Protobuf, CancellationToken cancellationToken = default);
#pragma warning restore RS0027

    /// <summary>
    /// Starts logging data to the SD card, as
    /// <see cref="StartSdCardLoggingAsync(string?, SdCardLogFormat, CancellationToken)"/> does, and can
    /// replace a file that is already on the card.
    /// </summary>
    /// <param name="fileName">The name of the log file, or null for a generated one.</param>
    /// <param name="format">The logging format to use.</param>
    /// <param name="overwrite">
    /// <c>true</c> to replace a file of that name, whose data is then lost. <c>false</c> is the same as
    /// the other overload: the start is refused when the card has such a file.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>The recording, as the other overload gives it.</returns>
    /// <exception cref="NotSupportedException">This implementation cannot replace a file.</exception>
    Task<SdCardRecording> StartSdCardLoggingAsync(string? fileName, SdCardLogFormat format, bool overwrite, CancellationToken cancellationToken)
        => overwrite
            ? throw new NotSupportedException("This device cannot replace a file on the SD card with a new log.")
            : StartSdCardLoggingAsync(fileName, format, cancellationToken);

    /// <summary>
    /// Stops logging data to the SD card and returns the device to the state a live stream
    /// expects: the stream encoding back to protobuf, the stream interface back to USB, and the
    /// LAN interface back on.
    /// </summary>
    /// <remarks>
    /// The encoding is one global firmware setting shared by every interface, so a JSON or CSV
    /// session changed it for live streaming too. This call sets it back to protobuf, the format
    /// the library establishes on every connection and the only one its frame decoder reads. A
    /// caller that chose a different live format by hand must set it again (closes #851).
    /// <para>
    /// Another program can have ended the log and started a stream of its own since. The device is
    /// asked, and when it says that its stream goes to another client, or to USB and the card at once,
    /// which is never the log of this object, nothing is sent: this call then
    /// only sets <see cref="IsLoggingToSdCard"/> to <c>false</c>, and does not throw, because the log
    /// has ended. The format and the interface stay as the other program set them. Calling this again
    /// sends nothing either. To stop the device whoever has it, call
    /// <see cref="DaqifiStreamingDevice.StopStreamingAsync"/>.
    /// </para>
    /// <para>
    /// The device does not say which log it writes. When another program has started a log of its own
    /// since, it looks like the one of this object, and this call ends it.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">
    /// A cancellation token to observe. Cancelled during the question, nothing is sent and the log goes on.
    /// </param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">
    /// Thrown when an SD log start is still sending its commands (cancel that start instead: its
    /// own cleanup sends the stop sequence), or when another stop is still sending its own.
    /// </exception>
    Task StopSdCardLoggingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a file from the SD card. Deleting the last part of a recording also deletes its
    /// manifest, <c>&lt;recording&gt;.mfst</c>, if the card has one, so the name can be recorded again.
    /// </summary>
    /// <remarks>
    /// The manifest is read first, and deleted only if it describes the deleted file and none that
    /// is still on the card. If it cannot be read or deleted, or the listing cannot prove that the
    /// recording is gone (firmware below v3.8.0), it stays and the call still succeeds, because the
    /// recording was deleted; <see cref="SdCardFiles"/> then lists it. Naming a <c>.mfst</c> file
    /// deletes only that file.
    /// </remarks>
    /// <param name="fileName">The file to delete: its <see cref="SdCardFileInfo.RelativePath"/>, which is the name for a file at the top of the log directory and <c>P001/name</c> for a file in a bucket folder. A bare <see cref="SdCardFileInfo.FileName"/> (such as <see cref="SdCardRecording.FileName"/>) is resolved against the last <see cref="GetSdCardFilesAsync"/> listing on the current connection: to the entry with that path if there is one, else to the path of the one entry with that name; a name nothing listed matches is sent unchanged.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">Thrown when the device is currently logging to SD card.</exception>
    /// <exception cref="System.ArgumentException">Thrown when the filename is null, empty, or contains invalid characters, or is a bare name more than one bucket folder in the last listing holds; the message names every candidate path, and nothing is sent to the device.</exception>
    /// <exception cref="SdCardOperationException">Thrown when the device refused the delete or it could not be confirmed.</exception>
    Task DeleteSdCardFileAsync(string fileName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Formats the entire SD card, erasing all data.
    /// </summary>
    /// <remarks>
    /// The task completes once the device reports the format finished (it formats in the
    /// background, typically for a few seconds) and SD storage is switched off again, with the
    /// LAN back on over USB, as after any other SD file operation; a stream the format paused is
    /// resumed after that. Other SD operations are refused with
    /// <see cref="SdCardBusyException"/> while the format runs. The wait is capped at two
    /// minutes. Cancelling, or the cap, stops the wait but not the format already running on the
    /// device: the card stays claimed and a paused stream stays stopped until a later SD operation
    /// finds the format over, hands the bus back and resumes the stream (until then SD operations
    /// are refused).
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="SdCardBusyException">Thrown when the device is currently logging to SD card, or a format still holds the card.</exception>
    /// <exception cref="TimeoutException">Thrown when the device still reports the format running after two minutes.</exception>
    /// <exception cref="SdCardNotPresentException">Thrown when the device refused the format because no SD card is installed.</exception>
    /// <exception cref="SdCardOperationException">Thrown when the device refused the format, or reported that it failed.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    Task FormatSdCardAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads a file from the device's SD card, over USB or over WiFi/TCP.
    /// </summary>
    /// <param name="fileName">The file to download: its <see cref="SdCardFileInfo.RelativePath"/>, which is the name for a file at the top of the log directory and <c>P001/name</c> for a file in a bucket folder. A bare <see cref="SdCardFileInfo.FileName"/> (such as <see cref="SdCardRecording.FileName"/>) is resolved against the last <see cref="GetSdCardFilesAsync"/> listing on the current connection: to the entry with that path if there is one, else to the path of the one entry with that name; a name nothing listed matches is sent unchanged.</param>
    /// <param name="destinationStream">The stream to write file contents to.</param>
    /// <param name="progress">Optional progress reporting.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Metadata about the downloaded file.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">Thrown over a WiFi/TCP transport when the firmware predates SD-over-WiFi file transfer.</exception>
    /// <exception cref="System.ArgumentException">Thrown when the filename is null, empty, or contains invalid characters, or is a bare name more than one bucket folder in the last listing holds; the message names every candidate path, and nothing is sent to the device.</exception>
    /// <exception cref="SdCardBusyException">
    /// Thrown when the device is currently logging to SD card, or when an earlier download on it
    /// is still in flight — including one that was abandoned and still holds the transport, which
    /// only a reconnect clears.
    /// </exception>
    /// <exception cref="SdCardEmptyTransferException">
    /// Thrown when the device serves a marker-only (0-byte) transfer for a file the last
    /// listing reported as non-empty (or whose listed size is unknown). A file the listing
    /// reports as 0 bytes downloads successfully as a legitimate empty file.
    /// On firmware v3.9.0+ the device's error queue is read first, and a reason found there
    /// raises <see cref="SdCardFileNotFoundException"/> or <see cref="SdCardFilesystemException"/>
    /// instead; the same read applies to a listed 0-byte file.
    /// </exception>
    /// <exception cref="SdCardFileNotFoundException">
    /// Thrown on firmware v3.9.0+ when the device could not open the file because the name does
    /// not lead to one: it is not on the card (<c>-256</c>) or the device rejected the name
    /// (<c>-257</c>). On older firmware the same request raises
    /// <see cref="SdCardEmptyTransferException"/>, because the device reports nothing more.
    /// </exception>
    /// <exception cref="SdCardFilesystemException">
    /// Thrown on firmware v3.9.0+ when the device could not open the file because its storage is
    /// unusable (<c>-250</c>): no card mounted, access denied, or out of file handles.
    /// </exception>
    /// <exception cref="SdCardTransferErrorException">
    /// Thrown when the device ends the transfer with the transfer-error marker it gained in
    /// firmware v3.7.3 — it failed to read the rest of the file off the card. What was written
    /// to <paramref name="destinationStream"/> is genuine but partial file content.
    /// </exception>
    /// <exception cref="SdCardTruncatedTransferException">
    /// Thrown when the transfer ends at the end-of-file marker with fewer bytes than the last
    /// listing reported for the file — the device served a short reply, such as a SCPI error
    /// line, in place of the file. Anything already written to
    /// <paramref name="destinationStream"/> is not the file and must be discarded. The check
    /// needs a size to compare against, so call <see cref="GetSdCardFilesAsync"/> before
    /// downloading; with no listing the download cannot tell a short reply from a small file.
    /// </exception>
    /// <exception cref="SdCardNotPresentException">
    /// Thrown when the device still answers "No SD Card Detected" after asking again three times
    /// over about 6 s. Nothing is written to the destination in that case.
    /// </exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the device does not confirm its command echo is off after three tries. With
    /// echo on, the commands the download sends would be read as the start of the file, so the
    /// download does not start; nothing is written to the destination (#1083).
    /// </exception>
    /// <exception cref="SdCardTransferStalledException">
    /// Thrown when the transfer stops making progress before the end-of-file marker arrives;
    /// <see cref="SdCardTransferStalledException.Reason"/> distinguishes a stalled read from a
    /// closed transport and from an elapsed transfer deadline
    /// (<see cref="SdCardTransferStallReason.TransferTimeout"/>).
    /// Two time limits apply: no byte for 20 s (the idle timeout, which
    /// <see cref="SdCardDownloadOptions.IdleTimeout"/> changes) and 30 minutes without more of the
    /// file (the deadline). The deadline starts again each time bytes of the file arrive, so it
    /// sets no limit on how long a large file takes.
    /// The deadline is enforced by the download itself, so it holds even when the transfer is
    /// parked in a call that cannot observe a cancellation token; the in-flight transfer is
    /// then abandoned rather than awaited (#399). An abandoned transfer still owns the
    /// transport, so the interface it switched is left as-is rather than restored over the top
    /// of it — reconnect before using the device again. The exception message says when the
    /// transfer was abandoned.
    /// When the connection to the device is lost or closed during the download, it fails within
    /// about a second with <see cref="SdCardTransferStallReason.TransportClosed"/> instead of
    /// waiting for either limit; the in-flight transfer is abandoned the same way (#1102). A
    /// read that fails with an <see cref="IOException"/> or <see cref="ObjectDisposedException"/>
    /// before the end-of-file marker is reported the same way, with that failure as the inner
    /// exception. A transfer that already received the whole file and its end-of-file marker
    /// keeps it.
    /// </exception>
#pragma warning disable RS0027 // Shipped before the SdCardDownloadOptions overload, which takes every parameter as required, so a call that leaves options out cannot bind to it.
    Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        Stream destinationStream,
        IProgress<SdCardTransferProgress>? progress = null,
        CancellationToken cancellationToken = default);
#pragma warning restore RS0027

    /// <summary>
    /// Downloads a file from the device's SD card, over USB or over WiFi/TCP, with the time limits
    /// in <paramref name="options"/>.
    /// </summary>
    /// <param name="fileName">The file to download: its <see cref="SdCardFileInfo.RelativePath"/>, which is the name for a file at the top of the log directory and <c>P001/name</c> for a file in a bucket folder. A bare <see cref="SdCardFileInfo.FileName"/> (such as <see cref="SdCardRecording.FileName"/>) is resolved against the last <see cref="GetSdCardFilesAsync"/> listing on the current connection: to the entry with that path if there is one, else to the path of the one entry with that name; a name nothing listed matches is sent unchanged.</param>
    /// <param name="destinationStream">The stream to write file contents to.</param>
    /// <param name="progress">Optional progress reporting.</param>
    /// <param name="options">The download's options, such as its idle timeout.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Metadata about the downloaded file.</returns>
    /// <remarks>
    /// Behaves as
    /// <see cref="DownloadSdCardFileAsync(string, Stream, IProgress{SdCardTransferProgress}?, CancellationToken)"/>
    /// in every other way, and throws the same exceptions.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <c>null</c>.</exception>
    /// <exception cref="NotSupportedException">
    /// Thrown by an implementation that does not override this member, when
    /// <paramref name="options"/> asks for something other than the defaults.
    /// </exception>
    Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        Stream destinationStream,
        IProgress<SdCardTransferProgress>? progress,
        SdCardDownloadOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.IdleTimeout is null
            ? DownloadSdCardFileAsync(fileName, destinationStream, progress, cancellationToken)
            : throw new NotSupportedException($"{GetType().Name} does not support SD card download options.");
    }

    /// <summary>
    /// Downloads a file from the device's SD card, over USB or over WiFi/TCP, to a temporary file.
    /// </summary>
    /// <param name="fileName">The file to download: its <see cref="SdCardFileInfo.RelativePath"/>, which is the name for a file at the top of the log directory and <c>P001/name</c> for a file in a bucket folder. A bare <see cref="SdCardFileInfo.FileName"/> (such as <see cref="SdCardRecording.FileName"/>) is resolved against the last <see cref="GetSdCardFilesAsync"/> listing on the current connection: to the entry with that path if there is one, else to the path of the one entry with that name; a name nothing listed matches is sent unchanged.</param>
    /// <param name="progress">Optional progress reporting.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Metadata about the downloaded file, including the local <see cref="SdCardDownloadResult.FilePath"/>.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">Thrown over a WiFi/TCP transport when the firmware predates SD-over-WiFi file transfer.</exception>
    /// <exception cref="System.ArgumentException">Thrown when the filename is null, empty, or contains invalid characters, or is a bare name more than one bucket folder in the last listing holds; the message names every candidate path, and nothing is sent to the device.</exception>
    /// <exception cref="SdCardBusyException">
    /// Thrown when the device is currently logging to SD card, or when an earlier download on it
    /// is still in flight — including one that was abandoned and still holds the transport, which
    /// only a reconnect clears.
    /// </exception>
    /// <exception cref="SdCardNotPresentException">
    /// Thrown when the device still answers "No SD Card Detected" after asking again three times
    /// over about 6 s. Nothing is written to the destination in that case.
    /// </exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the device does not confirm its command echo is off after three tries. With
    /// echo on, the commands the download sends would be read as the start of the file, so the
    /// download does not start; nothing is written to the destination (#1083).
    /// </exception>
    /// <exception cref="SdCardTransferStalledException">
    /// Thrown when the transfer stops making progress or does not finish within the
    /// implementation's download deadline (see the <see cref="Stream"/> overload above); the
    /// temporary file is removed.
    /// </exception>
#pragma warning disable RS0027 // Shipped before the SdCardDownloadOptions overload, which takes every parameter as required, so a call that leaves options out cannot bind to it.
    Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        IProgress<SdCardTransferProgress>? progress = null,
        CancellationToken cancellationToken = default);
#pragma warning restore RS0027

    /// <summary>
    /// Downloads a file from the device's SD card, over USB or over WiFi/TCP, to a temporary file,
    /// with the time limits in <paramref name="options"/>.
    /// </summary>
    /// <param name="fileName">The file to download: its <see cref="SdCardFileInfo.RelativePath"/>, which is the name for a file at the top of the log directory and <c>P001/name</c> for a file in a bucket folder. A bare <see cref="SdCardFileInfo.FileName"/> (such as <see cref="SdCardRecording.FileName"/>) is resolved against the last <see cref="GetSdCardFilesAsync"/> listing on the current connection: to the entry with that path if there is one, else to the path of the one entry with that name; a name nothing listed matches is sent unchanged.</param>
    /// <param name="progress">Optional progress reporting.</param>
    /// <param name="options">The download's options, such as its idle timeout.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Metadata about the downloaded file, including the local <see cref="SdCardDownloadResult.FilePath"/>.</returns>
    /// <remarks>
    /// Behaves as
    /// <see cref="DownloadSdCardFileAsync(string, IProgress{SdCardTransferProgress}?, CancellationToken)"/>
    /// in every other way, and throws the same exceptions.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is <c>null</c>.</exception>
    /// <exception cref="NotSupportedException">
    /// Thrown by an implementation that does not override this member, when
    /// <paramref name="options"/> asks for something other than the defaults.
    /// </exception>
    Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        IProgress<SdCardTransferProgress>? progress,
        SdCardDownloadOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.IdleTimeout is null
            ? DownloadSdCardFileAsync(fileName, progress, cancellationToken)
            : throw new NotSupportedException($"{GetType().Name} does not support SD card download options.");
    }

    /// <summary>
    /// Prepares the SD card interface for use. Over USB the LAN interface is disabled first to
    /// free the shared SPI bus for the SD card. Over WiFi/TCP the LAN is left enabled.
    /// </summary>
    /// <remarks>
    /// On older firmware the SD card and LAN interfaces share the same SPI bus and cannot be
    /// used simultaneously, so over USB the LAN is disabled before accessing the SD card. On
    /// firmware &gt;= v3.7.0 (#598/#599) the Harmony SPI driver arbitrates SD/WiFi transactions
    /// on the shared bus, so over a WiFi/TCP control transport the LAN MUST stay enabled (the
    /// SD reply routes back over that channel). The other operations on this interface switch the
    /// bus themselves. Call this method only to hand the bus back to the SD card after something
    /// else took it, such as
    /// <see cref="Network.INetworkConfigurable.UpdateNetworkConfigurationAsync"/>, which leaves
    /// the LAN enabled.
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    void PrepareSdInterface();

    /// <summary>
    /// Prepares the LAN interface for use by disabling the SD card interface. Over USB the LAN
    /// is re-enabled; over WiFi/TCP the LAN (never disabled) is left untouched.
    /// </summary>
    /// <remarks>
    /// The mirror of <see cref="PrepareSdInterface"/> for restoring the interface after an SD
    /// card operation. Over USB it disables the SD subsystem and re-enables the LAN. Over a
    /// WiFi/TCP control transport the LAN was never disabled, so it is left alone (re-enabling
    /// it would re-initialize the WiFi module and drop the connection). Note: a
    /// network-reconfiguration flow that must unconditionally bring the LAN back up should
    /// enable it explicitly rather than rely on this transport-aware helper.
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    void PrepareWifiInterface();
}
