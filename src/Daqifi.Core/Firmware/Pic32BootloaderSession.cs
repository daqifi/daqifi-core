using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;
using Microsoft.Extensions.Logging;

namespace Daqifi.Core.Firmware;

/// <summary>
/// The low-level HID conversation with the PIC32 bootloader: enumerate and connect to the
/// bootloader device, read its version, erase, program and CRC-verify flash, and jump back to the
/// application. Every operation is a single bootloader exchange (with the configured transient
/// retry); the ordering, state transitions and failure handling belong to
/// <see cref="Pic32FirmwareUpdater"/>.
/// </summary>
internal sealed class Pic32BootloaderSession
{
    private readonly FirmwareUpdateContext _context;
    private readonly IHidTransport _hidTransport;
    private readonly IBootloaderProtocol _bootloaderProtocol;
    private readonly IHidDeviceEnumerator _hidDeviceEnumerator;
    private readonly IUsbLocationProvider _usbLocationProvider;

    private int _bootloaderPollAttempts;
    private Exception? _lastBootloaderEnumerationError;
    private string? _targetBootloaderDevicePath;
    private string? _targetBootloaderLocationKey;
    private IReadOnlyList<string> _bootloadersPresentBeforeReboot = [];

    internal Pic32BootloaderSession(
        FirmwareUpdateContext context,
        IHidTransport hidTransport,
        IBootloaderProtocol bootloaderProtocol,
        IHidDeviceEnumerator hidDeviceEnumerator,
        IUsbLocationProvider usbLocationProvider)
    {
        _context = context;
        _hidTransport = hidTransport;
        _bootloaderProtocol = bootloaderProtocol;
        _hidDeviceEnumerator = hidDeviceEnumerator;
        _usbLocationProvider = usbLocationProvider;
    }

    internal bool IsConnected => _hidTransport.IsConnected;

    /// <summary>
    /// What this update has done to the application flash so far. The failure cleanup reads this,
    /// not the update state, to decide whether there is anything to re-erase (issue #952).
    /// </summary>
    internal Pic32FlashProgress FlashProgress { get; private set; }

    /// <summary>
    /// Starts the flash record over for a new update, so one run's erase is never read as the
    /// next run's.
    /// </summary>
    internal void ResetFlashProgress() => FlashProgress = Pic32FlashProgress.NotChanged;

    private ILogger Logger => _context.Logger;

    private FirmwareUpdateServiceOptions Options => _context.Options;

    /// <summary>
    /// Parses and validates the HEX image before any device I/O, returning the programmable
    /// records, the CRC regions used by the post-programming verify pass and the total byte count.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything this method decides, it decides before the flow can erase the device. That is
    /// the point of it: the flow erases the application flash first and programs second, so an
    /// image refused any later than here costs the board its firmware.
    /// </para>
    /// <para>
    /// Three separate conditions are checked here, and all have to hold. An image that programs no
    /// flash byte at all is refused, because erasing the board to write nothing leaves it with no
    /// application (#838). An image that does not end with its end-of-file record is refused,
    /// because part of it is missing (#1254). And a record that cannot be framed inside one HID
    /// OUT report is refused: a PROGRAM_FLASH frame has to fit one report, and DLE escaping can
    /// take a legal 32-byte HEX record past that length; the transport then refuses the write
    /// during programming, with the application flash already erased (#840). So the records are
    /// re-packed to fit here, and an image that still cannot fit is refused here, while the device
    /// is whole.
    /// </para>
    /// </remarks>
    internal (IReadOnlyList<byte[]> HexRecords, IReadOnlyList<FlashCrcRegion> CrcRegions, long TotalBytes)
        PrepareHexImage(string[] hexLines)
    {
        var parsedRecords = _bootloaderProtocol.ParseHexFile(hexLines);

        // Count the bytes the device will program, not the bytes the records are made of. An
        // end-of-file record is 5 bytes long and programs nothing, so a file holding only
        // non-data records has a byte total above zero and nothing to write (#838). Asked of the
        // parsed records, before the re-packing below, so the count the refusal reports is the
        // count the file itself parsed to.
        Pic32BootloaderImageContent.EnsureImageHasDataToProgram(parsedRecords);
        Pic32BootloaderImageContent.EnsureImageIsComplete(hexLines);

        // Split any record whose escaped frame could outgrow one HID report, then confirm that
        // nothing is left over. Same bytes, same addresses — only the records they arrive in
        // change. Both steps run before any device I/O.
        var hexRecords = Pic32BootloaderFrameBudget.FitRecordsToOneReport(parsedRecords);
        Pic32BootloaderFrameBudget.EnsureEveryRecordFitsOneReport(hexRecords);

        // Record bytes, which is what the Programming progress band counts out.
        var totalBytes = hexRecords.Sum(record => (long)record.Length);

        // Computed up front (alongside parsing) so the post-programming Verifying
        // state can checksum exactly the bytes we programmed via the bootloader
        // READ_CRC command. See VerifyFlashContentsAsync.
        var crcRegions = _bootloaderProtocol.ComputeCrcRegions(hexLines);

        return (hexRecords, crcRegions, totalBytes);
    }

    /// <summary>
    /// Clears the per-run bootloader poll counters and targeting state so a
    /// <see cref="FirmwareUpdateState.WaitingForBootloader"/> timeout message describes only the
    /// current run.
    /// </summary>
    internal void ResetTargetingState(string? targetDevicePath = null, string? targetLocationKey = null)
    {
        _bootloaderPollAttempts = 0;
        _lastBootloaderEnumerationError = null;
        _targetBootloaderDevicePath = targetDevicePath;
        _targetBootloaderLocationKey = targetLocationKey;
        _bootloadersPresentBeforeReboot = [];
    }

    /// <summary>
    /// Records the target requested for this run so a
    /// <see cref="FirmwareUpdateState.WaitingForBootloader"/> timeout can name it.
    /// </summary>
    internal void SetRequestedTarget(string? targetDevicePath, string? targetLocationKey)
    {
        _targetBootloaderDevicePath = targetDevicePath;
        _targetBootloaderLocationKey = targetLocationKey;
        _bootloadersPresentBeforeReboot = [];
    }

    /// <summary>
    /// Records the bootloader devices that are present while the board to update still runs its
    /// application. None of them can be that board, so a search with no target leaves them alone.
    /// </summary>
    /// <remarks>
    /// The list cannot be made later: after the reboot nothing tells the board to update from one
    /// that was there before. So a read that fails is tried again, and an update that gets no list
    /// stops while the board still runs its application.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The list could not be read.</exception>
    internal async Task RememberPresentBootloadersAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var devices = await _hidDeviceEnumerator
                    .EnumerateAsync(Options.BootloaderVendorId, Options.BootloaderProductId, cancellationToken)
                    .ConfigureAwait(false);
                _bootloadersPresentBeforeReboot = devices.Select(d => d.DevicePath).ToArray();
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= PresentBootloadersAttempts)
                {
                    throw new InvalidOperationException(
                        "HID enumeration failed while looking for boards that are already in their bootloader "
                        + $"(VID=0x{Options.BootloaderVendorId:X4}, PID=0x{Options.BootloaderProductId:X4}, "
                        + $"{attempt} attempts). The device was not rebooted, because without that list the update "
                        + "could erase another board. Try again, or name the board to update.",
                        ex);
                }

                Logger.LogWarning(
                    ex, "Could not read which bootloader devices are present before the reboot. Trying again.");
            }

            await Task.Delay(Options.PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>How often the list of present bootloaders is read before the update gives up.</summary>
    private const int PresentBootloadersAttempts = 3;

    /// <summary>
    /// Extra detail appended to a <see cref="FirmwareUpdateState.WaitingForBootloader"/> timeout,
    /// naming the VID/PID searched, the poll attempts made, any requested target and the last
    /// enumeration error.
    /// </summary>
    internal string DescribeBootloaderSearch()
    {
        var details =
            $"No matching HID bootloader device was enumerated for VID=0x{Options.BootloaderVendorId:X4}, " +
            $"PID=0x{Options.BootloaderProductId:X4} after {_bootloaderPollAttempts} poll attempt(s).";

        if (_targetBootloaderDevicePath != null)
        {
            details += $" Target device path requested: {_targetBootloaderDevicePath}.";
        }

        if (_targetBootloaderLocationKey != null)
        {
            details += $" Target location key requested: {_targetBootloaderLocationKey}.";
        }

        if (_bootloadersPresentBeforeReboot.Count > 0)
        {
            details +=
                " Left alone because they were present before the device rebooted, so they are other boards: " +
                $"{string.Join(", ", _bootloadersPresentBeforeReboot)}.";
        }

        if (_lastBootloaderEnumerationError == null)
        {
            return details;
        }

        var errorSummary = FirmwareUpdateContext.FormatExceptionSummary(_lastBootloaderEnumerationError);
        return $"{details} Last HID enumeration error: {errorSummary}.";
    }

    /// <summary>
    /// Polls HID enumeration until a bootloader matching the requested target appears. Bounded by
    /// the caller's state timeout.
    /// </summary>
    /// <exception cref="AmbiguousBootloaderTargetException">
    /// No target was requested and more than one bootloader device is present, so the board to
    /// update cannot be identified (#837).
    /// </exception>
    internal async Task<HidDeviceInfo> WaitForBootloaderDeviceAsync(
        string? targetDevicePath,
        string? targetLocationKey,
        CancellationToken cancellationToken)
    {
        // A device path's physical location can't change while it stays enumerated, so caching
        // per call (across poll iterations, not across separate update runs) avoids re-issuing a
        // WMI query for the same candidate on every poll while targeting by location.
        var locationCache = new Dictionary<string, string?>(StringComparer.Ordinal);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            _bootloaderPollAttempts++;

            IReadOnlyList<HidDeviceInfo> devices;
            try
            {
                devices = await _hidDeviceEnumerator
                    .EnumerateAsync(Options.BootloaderVendorId, Options.BootloaderProductId, cancellationToken)
                    .ConfigureAwait(false);
                _lastBootloaderEnumerationError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _lastBootloaderEnumerationError = ex;
                throw new InvalidOperationException(
                    $"HID enumeration failed while searching for bootloader device " +
                    $"VID=0x{Options.BootloaderVendorId:X4}, PID=0x{Options.BootloaderProductId:X4} " +
                    $"on poll attempt {_bootloaderPollAttempts}.",
                    ex);
            }

            // Multiple identical bootloaders can be enumerated at once; when a specific one was
            // requested, match it by path (the rest stay held by the caller). Otherwise, if a
            // location key was requested, resolve each candidate's physical-location key and match
            // on that — this is what lets a caller target the bootloader a device rebooted INTO,
            // before its device path exists, using the location it observed while the device was
            // still in serial/app mode. With no target at all, see SelectUntargeted below.
            // Ordinal (case-sensitive): a device path is an OS identifier and, in this flow, comes from
            // the same in-process HID enumeration (via IHidPlatform) the caller used to obtain targetDevicePath.
            var match = targetDevicePath != null
                ? devices.FirstOrDefault(d =>
                    string.Equals(d.DevicePath, targetDevicePath, StringComparison.Ordinal))
                : targetLocationKey != null
                    ? devices.FirstOrDefault(d =>
                        string.Equals(
                            ResolveLocationCached(d.DevicePath, locationCache),
                            targetLocationKey,
                            StringComparison.Ordinal))
                    : SelectUntargeted(devices);
            if (match != null)
            {
                return match;
            }

            await Task.Delay(Options.PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Chooses the bootloader for a run that named no target: the single candidate when there is
    /// one, nothing while none has enumerated yet, and a refusal when several are present.
    /// </summary>
    /// <remarks>
    /// #837. A bootloader device carries no serial number, so several of them are
    /// indistinguishable. Taking the first one erases whichever board the OS happened to list
    /// first, which can be a board the caller never meant to touch — a board left in bootloader
    /// mode by an earlier failed update, or a bootloader-only board. Erasing flash cannot be
    /// undone, so an ambiguous run stops instead of guessing. The caller resolves it by naming the
    /// board (device path or USB location key). One candidate is still accepted, because that is
    /// the ordinary single-board update and it is not ambiguous. The exception is a candidate that
    /// was present before the board rebooted: it is another board, alone in the list only until
    /// the rebooted one appears, so the search goes on.
    /// </remarks>
    /// <exception cref="AmbiguousBootloaderTargetException">
    /// More than one bootloader device is present and no target was requested.
    /// </exception>
    private HidDeviceInfo? SelectUntargeted(IReadOnlyList<HidDeviceInfo> devices)
    {
        if (devices.Count > 1)
        {
            throw new AmbiguousBootloaderTargetException(
                devices.Select(d => d.DevicePath).ToArray());
        }

        return devices.Count == 1 && !_bootloadersPresentBeforeReboot.Contains(devices[0].DevicePath)
            ? devices[0]
            : null;
    }

    private string? ResolveLocationCached(string devicePath, Dictionary<string, string?> cache)
    {
        if (cache.TryGetValue(devicePath, out var cached))
        {
            return cached;
        }

        var resolved = _usbLocationProvider.GetLocationKey(devicePath);
        cache[devicePath] = resolved;
        return resolved;
    }

    /// <summary>
    /// Opens the HID handle on <paramref name="bootloaderDevice"/>, the board
    /// <see cref="WaitForBootloaderDeviceAsync"/> selected, with the configured transient retry.
    /// </summary>
    /// <remarks>
    /// #837. The connect always addresses the selected board by its device path. It never asks the
    /// transport for a VID/PID first-match, not even when the caller named no target.
    /// <see cref="IHidTransport.ConnectAsync(int,int,string?,CancellationToken)"/> reads HID
    /// enumeration again and opens its own first match, and a bootloader advertises no serial
    /// number to narrow that search. A second board entering bootloader mode between the search
    /// and this connect would therefore hand back a different board, and the erase that follows
    /// would destroy it. Addressing the selected path cannot pick the wrong board: if that exact
    /// board is gone, the open fails and the run stops, which is the safe outcome.
    /// </remarks>
    internal async Task ConnectWithRetryAsync(
        HidDeviceInfo bootloaderDevice,
        CancellationToken cancellationToken)
    {
        await _context.ExecuteWithRetryAsync(
            "connect HID bootloader",
            Options.HidConnectRetryCount,
            Options.HidConnectRetryDelay,
            async ct =>
            {
                if (_hidTransport.IsConnected)
                {
                    await _hidTransport.DisconnectAsync().ConfigureAwait(false);
                }

                await _hidTransport
                    .ConnectByPathAsync(bootloaderDevice.DevicePath, ct)
                    .ConfigureAwait(false);
            },
            ex => ex is IOException or TimeoutException or InvalidOperationException,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<string> RequestVersionAsync(CancellationToken cancellationToken)
    {
        await _hidTransport
            .WriteAsync(_bootloaderProtocol.CreateRequestVersionMessage(), cancellationToken)
            .ConfigureAwait(false);

        var response = await _hidTransport
            .ReadAsync(Options.BootloaderResponseTimeout, cancellationToken)
            .ConfigureAwait(false);

        var version = _bootloaderProtocol.DecodeVersionResponse(response);
        if (string.Equals(version, "Error", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Bootloader returned an invalid version response.");
        }

        return version;
    }

    internal async Task EraseFlashWithRetryAsync(CancellationToken cancellationToken)
    {
        await _context.ExecuteWithRetryAsync(
            "erase flash",
            Options.FlashWriteRetryCount,
            Options.FlashWriteRetryDelay,
            async ct =>
            {
                // Recorded before the write, not after it: a write that fails can still have
                // reached the bootloader. Recorded here and not before the retry loop, because
                // the loop checks the caller's token first and a cancel there writes nothing.
                FlashProgress = Pic32FlashProgress.EraseSent;

                await _hidTransport
                    .WriteAsync(_bootloaderProtocol.CreateEraseFlashMessage(), ct)
                    .ConfigureAwait(false);

                var response = await _hidTransport
                    .ReadAsync(Options.BootloaderResponseTimeout, ct)
                    .ConfigureAwait(false);

                if (!_bootloaderProtocol.DecodeEraseFlashResponse(response))
                {
                    throw new InvalidDataException("Bootloader erase acknowledgment was invalid.");
                }
            },
            ex => ex is IOException or TimeoutException or InvalidDataException,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task ProgramFlashAsync(
        IReadOnlyList<byte[]> hexRecords,
        long totalBytes,
        IProgress<FirmwareUpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        long bytesWritten = 0;
        for (var index = 0; index < hexRecords.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var record = hexRecords[index];
            await _context.ExecuteWithRetryAsync(
                $"program flash record {index + 1}",
                Options.FlashWriteRetryCount,
                Options.FlashWriteRetryDelay,
                async ct =>
                {
                    var message = _bootloaderProtocol.CreateProgramFlashMessage(record);
                    await _hidTransport.WriteAsync(message, ct).ConfigureAwait(false);

                    var response = await _hidTransport
                        .ReadAsync(Options.BootloaderResponseTimeout, ct)
                        .ConfigureAwait(false);

                    if (!_bootloaderProtocol.DecodeProgramFlashResponse(response))
                    {
                        throw new InvalidDataException(
                            $"Bootloader program acknowledgment was invalid for record {index + 1}.");
                    }
                },
                ex => ex is IOException or TimeoutException or InvalidDataException,
                cancellationToken).ConfigureAwait(false);

            bytesWritten += record.Length;
            var completion = totalBytes <= 0 ? 90 : 20 + (bytesWritten / (double)totalBytes * 70);
            _context.ReportProgress(
                progress,
                FirmwareUpdateState.Programming,
                completion,
                $"Programming record {index + 1} of {hexRecords.Count}",
                bytesWritten,
                totalBytes);
        }
    }

    internal async Task VerifyFlashContentsAsync(
        IReadOnlyList<FlashCrcRegion> crcRegions,
        IProgress<FirmwareUpdateProgress>? progress,
        long totalBytes,
        CancellationToken cancellationToken)
    {
        if (crcRegions.Count == 0)
        {
            // No flashable regions to verify (degenerate/empty image). Fall back
            // to confirming the bootloader is still responsive so we never jump
            // to an application we couldn't reach over HID.
            var version = await RequestVersionAsync(cancellationToken).ConfigureAwait(false);
            Logger.LogInformation(
                "No flash CRC regions to verify; confirmed bootloader liveness: {BootloaderVersion}.",
                version);
            return;
        }

        for (var index = 0; index < crcRegions.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var region = crcRegions[index];
            await _context.ExecuteWithRetryAsync(
                $"read flash CRC for region {index + 1} at 0x{region.Address:X8}",
                Options.FlashWriteRetryCount,
                Options.FlashWriteRetryDelay,
                async ct =>
                {
                    await _hidTransport
                        .WriteAsync(_bootloaderProtocol.CreateReadCrcMessage(region.Address, region.Length), ct)
                        .ConfigureAwait(false);

                    var response = await _hidTransport
                        .ReadAsync(Options.BootloaderResponseTimeout, ct)
                        .ConfigureAwait(false);

                    ushort actualCrc;
                    try
                    {
                        actualCrc = _bootloaderProtocol.DecodeReadCrcResponse(response);
                    }
                    catch (InvalidDataException ex)
                    {
                        // A malformed / framing-corrupt READ_CRC frame is a
                        // transport-level fault, not evidence of bad flash. Surface
                        // it as transient (like a HID read error) so a one-off USB
                        // glitch is retried rather than failing the whole update —
                        // consistent with how the erase/program steps treat
                        // InvalidDataException.
                        throw new IOException(
                            $"READ_CRC response for region {index + 1} at 0x{region.Address:X8} was malformed; " +
                            "treating as a transient transport fault.",
                            ex);
                    }

                    if (actualCrc != region.ExpectedCrc)
                    {
                        // A genuine CRC mismatch is deterministic — the flash does
                        // not match the image. Throw InvalidDataException, which the
                        // retry predicate excludes, so verification fails fast into
                        // the failure/cleanup path rather than masking a bad flash
                        // behind retries.
                        throw new InvalidDataException(
                            $"Flash CRC mismatch in region {index + 1} at 0x{region.Address:X8} " +
                            $"(length {region.Length}): expected 0x{region.ExpectedCrc:X4}, " +
                            $"device reported 0x{actualCrc:X4}.");
                    }
                },
                // Retry transient transport faults: HID read errors, timeouts, and
                // malformed frames (wrapped as IOException above). A CRC mismatch
                // throws InvalidDataException, which is intentionally NOT retried —
                // it is deterministic and must fail fast into the failure/cleanup path.
                ex => ex is IOException or TimeoutException,
                cancellationToken).ConfigureAwait(false);

            // Verifying occupies the 92→94% band (JumpingToApplication starts at 95%).
            var verifyPercent = 92 + ((index + 1) / (double)crcRegions.Count * 2);
            _context.ReportProgress(
                progress,
                FirmwareUpdateState.Verifying,
                verifyPercent,
                $"Verified flash CRC region {index + 1} of {crcRegions.Count}",
                totalBytes,
                totalBytes);
        }

        Logger.LogInformation(
            "Flash CRC verification passed for {RegionCount} region(s).",
            crcRegions.Count);
    }

    /// <summary>
    /// Writes the <c>JMP_TO_APP</c> command. Touches no flash — the bootloader simply hands control
    /// to the application image and the device re-enumerates as USB CDC.
    /// </summary>
    internal Task SendJumpToApplicationAsync(CancellationToken cancellationToken)
        => _hidTransport.WriteAsync(_bootloaderProtocol.CreateJumpToApplicationMessage(), cancellationToken);

    internal async Task SafeDisconnectAsync()
    {
        if (!_hidTransport.IsConnected)
        {
            return;
        }

        try
        {
            await _hidTransport.DisconnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to disconnect HID transport during cleanup.");
        }
    }
}
