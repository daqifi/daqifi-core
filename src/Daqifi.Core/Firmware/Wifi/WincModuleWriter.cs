using Microsoft.Extensions.Logging;

namespace Daqifi.Core.Firmware.Wifi;

/// <summary>What a write did.</summary>
/// <param name="SectorsWritten">How many 4 KB sectors differed and were written. 0 means none.</param>
/// <param name="BackupPath">The file with the module's contents from before, if this run made one.</param>
internal sealed record WincModuleWriteResult(int SectorsWritten, string? BackupPath);

/// <summary>
/// Writes firmware to the WiFi module of a board whose bridge is open for it, without Microchip's tool.
/// </summary>
/// <remarks>
/// <para>
/// A mistake here can cost a customer the WiFi of a board, so the order is fixed. Core reads the whole flash
/// and stops unless it finds the module's crystal table, there or in the backup that belongs to a write that
/// did not end. It saves the flash to a file. Only then does it change something, and only the sectors that
/// differ.
/// </para>
/// <para>
/// The first sector holds what the module starts from. It is erased first and written last, after everything
/// else was read back and compared. So a write that ends in the middle leaves a module that does not start,
/// never one that runs half of a firmware. The board opens the bridge to such a module too, because it does
/// that below the module's firmware, and the next try goes on with the sectors that still differ.
/// </para>
/// <para>
/// Once the first sector is erased, a cancel is not obeyed any more: to finish is the shortest way back to
/// a module that works.
/// </para>
/// </remarks>
internal sealed class WincModuleWriter
{
    private const int SectorSize = WincFlashProgrammer.SectorSize;
    private const int WriteRounds = 3;

    private readonly WincBridgeConnector _connector;
    private readonly WincModuleBackupStore _backups;
    private readonly ILogger _logger;
    private readonly TimeSpan _retryDelay;
    private readonly int _attempts;

    // What this writer knows about the module from one try to the next.
    private byte[]? _crystalTable;
    private byte[]? _restoredTable;
    private string? _backupPath;
    private bool _changed;
    private bool _startErased;

    // True from the moment that the new start goes to the flash, when everything else was compared. Before
    // that, a module that is complete cannot be the one of this write.
    private bool _startSent;
    private byte[]? _contentsBeforeWrite;
    private int _sectorsWritten;

    /// <summary>One writer is for one update of one board.</summary>
    internal WincModuleWriter(
        WincBridgeConnector connector,
        WincModuleBackupStore backups,
        ILogger logger,
        int attempts,
        TimeSpan retryDelay)
    {
        _connector = connector;
        _backups = backups;
        _logger = logger;
        _attempts = Math.Max(1, attempts);
        _retryDelay = retryDelay;
    }

    /// <param name="portName">The board's serial port. The board has to be in WiFi update mode.</param>
    /// <param name="image">The firmware.</param>
    /// <param name="board">The serial number of the board, to find an earlier backup of its module. Required.</param>
    /// <param name="progress">Called with 0 to 100 and what is being done.</param>
    /// <param name="cancellationToken">Obeyed until the first erase.</param>
    /// <exception cref="WincModuleWriteException">The module does not hold the new firmware.</exception>
    internal async Task<WincModuleWriteResult> WriteAsync(
        string portName,
        WincModuleImage image,
        string? board,
        Action<double, string>? progress,
        CancellationToken cancellationToken)
    {
        // The backup is found again by the name of its board. Without one, a write that ends in the middle
        // could lose the calibration for good.
        if (string.IsNullOrWhiteSpace(board))
        {
            throw Failure(
                "The board does not report a serial number, so a backup of its WiFi module could not be found " +
                "again. Core does not write the module without that.");
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await Task.Run(
                    () => WriteOnce(portName, image, board, progress ?? ((_, _) => { }), cancellationToken),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsLinkFailure(ex) && attempt < _attempts)
            {
                _logger.LogWarning(
                    ex,
                    "The link to the WiFi module failed on try {Attempt} of {Attempts}; trying again.",
                    attempt,
                    _attempts);
                await Task.Delay(_retryDelay, _changed ? CancellationToken.None : cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (IsLinkFailure(ex))
            {
                throw Failure($"The link to the WiFi module failed: {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// Puts the contents of one backup back. The backup has to be of this board, which is checked before the
    /// port is opened, and of the module that is in it now, which is checked before the first change.
    /// </summary>
    /// <exception cref="InvalidDataException">The backup is of another board or not complete.</exception>
    internal Task<WincModuleWriteResult> RestoreAsync(
        string portName,
        string backupPath,
        string board,
        Action<double, string>? progress,
        CancellationToken cancellationToken)
    {
        var flash = WincModuleBackupStore.Load(backupPath, board);
        _restoredTable = WincModuleBackupStore.TableOf(flash);
        _backupPath = backupPath;
        return WriteAsync(portName, new WincModuleImage("from a backup", flash), board, progress, cancellationToken);
    }

    // A wrong image, a missing table and a failed check come as WincModuleWriteException: another try over
    // the same link does not help against those.
    private static bool IsLinkFailure(Exception ex) =>
        ex is not WincModuleWriteException
        && ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException;

    private WincModuleWriteException Failure(string message, Exception? inner = null) =>
        new(message, _changed ? WincModuleCondition.NoFirmware : WincModuleCondition.NotChanged, inner);

    private WincModuleWriteResult WriteOnce(
        string portName,
        WincModuleImage image,
        string board,
        Action<double, string> progress,
        CancellationToken cancellationToken)
    {
        var token = _changed ? CancellationToken.None : cancellationToken;
        using var session = _connector.Open(portName, token);
        RequireKnownChip(session.Reader);

        var programmer = new WincFlashProgrammer(session.Bridge, session.Reader);
        programmer.Prepare();
        RequireKnownFlash(session.Reader);

        var present = ReadAll(session.Reader, 0, 25, "Reading the WiFi module.", progress, token);
        var target = image.ForModule(FindCrystalTable(present, image, board));
        var different = DifferentSectors(present, target);

        // When the start is there after a lost link, this write was complete, and the module may have started
        // since and written its own sectors.
        var complete = _changed
            ? _startSent && different.All(WincModuleImage.SectorsTheModuleWrites.Contains)
            : different.Count == 0;
        if (complete)
        {
            _logger.LogInformation("The WiFi module already holds firmware {Version}.", image.Version);
            MarkFinished(board);
            progress(100, "The WiFi module holds the new firmware.");
            return new WincModuleWriteResult(_sectorsWritten, _backupPath);
        }

        RequireSameModule(present, target, different);
        token.ThrowIfCancellationRequested();

        MarkUnfinished(board);
        EraseStart(session.Reader, programmer, present);
        WriteAndCompare(session.Reader, programmer, present, target, different, progress);

        _startSent = true;
        programmer.ProgramSector(0, target.AsSpan(0, SectorSize));
        programmer.Finish();
        if (!session.Reader.ReadFlash(0, SectorSize).AsSpan().SequenceEqual(target.AsSpan(0, SectorSize)))
        {
            // Not left as it is: a damaged start can be worse than none.
            programmer.EraseSector(0);
            programmer.Finish();
            throw Failure("The start of the firmware reads back wrong after the write.");
        }

        _sectorsWritten++;
        _changed = false;
        MarkFinished(board);
        _logger.LogInformation(
            "WiFi firmware {Version} written: {Sectors} sectors, all contents compared.",
            image.Version,
            _sectorsWritten);
        progress(100, "The WiFi module holds the new firmware.");
        return new WincModuleWriteResult(_sectorsWritten, _backupPath);
    }

    private void MarkUnfinished(string board)
    {
        try
        {
            _backups.MarkUnfinished(board, _backupPath!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Failure($"The backup of the WiFi module cannot be noted: {ex.Message}", ex);
        }
    }

    // A note that stays does no harm: it is used only for a flash that fits its backup.
    private void MarkFinished(string board)
    {
        try
        {
            _backups.MarkFinished(board);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The note about the unfinished WiFi update could not be deleted.");
        }
    }

    /// <summary>
    /// Erases the first sector and proves it by reading it. A flash that ignores an erase says that it is not
    /// busy, like one that is done. With the old start still there, a write that ends in the middle would
    /// leave a module that starts with half of a firmware.
    /// </summary>
    private void EraseStart(WincFlashReader reader, WincFlashProgrammer programmer, byte[] present)
    {
        // From here on, an answer that gets lost can hide an erase that happened.
        var changedBefore = _changed;
        _contentsBeforeWrite ??= present;
        _changed = true;
        _startSent = false;
        programmer.EraseSector(0);

        var start = reader.ReadFlash(0, SectorSize);
        if (start.AsSpan().IndexOfAnyExcept((byte)0xFF) < 0)
        {
            _startErased = true;
            return;
        }

        programmer.Finish();
        _changed = changedBefore || !start.AsSpan().SequenceEqual(present.AsSpan(0, SectorSize));
        throw Failure("The flash of the WiFi module does not erase. Core wrote nothing else to it.");
    }

    /// <summary>
    /// After a lost link, stops when the flash cannot be the one that this write left. Two modules can have
    /// the same calibration, but only this one has its start erased, or a part of the new one.
    /// </summary>
    private void RequireSameModule(byte[] present, byte[] target, List<int> different)
    {
        if (!_changed)
        {
            return;
        }

        // The link was lost during the first erase: nothing but the start can differ from what was there, and
        // an erase only sets bits.
        if (!_startErased)
        {
            var before = _contentsBeforeWrite!;
            if (!present.AsSpan(SectorSize).SequenceEqual(before.AsSpan(SectorSize))
                || Enumerable.Range(0, SectorSize).Any(at => (present[at] & before[at]) != before[at]))
            {
                throw AnotherModule();
            }

            return;
        }

        // Programming only clears bits, so a start that is written in part has each bit that the new one has.
        // A whole one is written last, when nothing else differs.
        var startFits = different.Contains(0)
            && Enumerable.Range(0, SectorSize).All(at => (present[at] & target[at]) == target[at]);
        if (!startFits)
        {
            throw AnotherModule();
        }
    }

    private WincModuleWriteException AnotherModule() => Failure(
        "After the link was lost, another WiFi module answers on the port. Core did not change it.");

    private void RequireKnownChip(WincFlashReader reader)
    {
        var chipId = reader.ReadChipId();
        if (!WincFlashReader.IsKnownWincChipId(chipId))
        {
            throw Failure($"The WiFi module does not answer as a WINC1500 (chip ID 0x{chipId:X8}).");
        }
    }

    private void RequireKnownFlash(WincFlashReader reader)
    {
        // Byte 2 is the size as a power of two: 0x13 is 512 KB.
        var flashId = reader.ReadFlashJedecId();
        var sizePower = (flashId >> 16) & 0xFF;
        if (sizePower is < 0x13 or > 0x15)
        {
            throw Failure($"The flash of the WiFi module is of an unknown kind (ID 0x{flashId:X8}).");
        }
    }

    private byte[] FindCrystalTable(byte[] present, WincModuleImage image, string board)
    {
        var table = WincModuleBackupStore.TableOf(present);
        if (_crystalTable != null)
        {
            // The link was lost, and what answers on the port now may be another board. Without the table
            // there is no proof that it is not. A new update asks the board for its serial number first.
            return table.AsSpan().SequenceEqual(_crystalTable)
                ? _crystalTable
                : throw Failure(
                    "After the link was lost, the port does not show the radio calibration of the same WiFi " +
                    "module any more. Core changed nothing since then.");
        }

        try
        {
            if (WincCrystalTable.IsValid(table))
            {
                if (_restoredTable != null && !table.AsSpan().SequenceEqual(_restoredTable))
                {
                    throw Failure("The backup is of another WiFi module: its radio calibration is different.");
                }

                _backupPath = _backups.Save(board, present);
                _logger.LogInformation("The contents of the WiFi module are saved in {Path}.", _backupPath);
                return _crystalTable = table;
            }

            // A restore uses the table of the backup that it was given, and never looks for another.
            if (_restoredTable != null)
            {
                return _crystalTable = _restoredTable;
            }

            if (_backups.FindUnfinished(board) is { } path
                && WincModuleBackupStore.Load(path, board) is var saved
                && IsLeftBy(present, saved, image))
            {
                _logger.LogWarning(
                    "The WiFi module has no crystal table, because its last write did not end. Using the one " +
                    "that was saved before that write, from {Path}.",
                    path);
                _backupPath = path;
                return _crystalTable = WincModuleBackupStore.TableOf(saved);
            }
        }
        catch (Exception ex) when (ex is not WincModuleWriteException
            && ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw Failure($"The backup of the WiFi module cannot be written or read: {ex.Message}", ex);
        }

        throw Failure(
            "The radio calibration of this WiFi module cannot be read, and no unfinished update " +
            "on this computer has it. Core does not write the module then, because its radio would be off frequency. " +
            "Microchip's tool on a Windows computer can read the calibration from the chip itself.");
    }

    /// <summary>
    /// True when this flash can be what is left of a write over <paramref name="before"/>: the start is
    /// erased, and each sector but that of the calibration is an old one or a new one.
    /// </summary>
    private static bool IsLeftBy(byte[] present, byte[] before, WincModuleImage image)
    {
        var target = image.ForModule(WincModuleBackupStore.TableOf(before));
        return present.AsSpan(0, SectorSize).IndexOfAnyExcept((byte)0xFF) < 0
            && DifferentSectors(present, target)
                .Intersect(DifferentSectors(present, before))
                .All(address => address is 0 or WincCrystalTable.FlashOffset);
    }

    private void WriteAndCompare(
        WincFlashReader reader,
        WincFlashProgrammer programmer,
        byte[] present,
        byte[] target,
        List<int> different,
        Action<double, string> progress)
    {
        var pending = different.Where(address => address != 0).ToList();
        for (var round = 1; ; round++)
        {
            for (var i = 0; i < pending.Count; i++)
            {
                var address = pending[i];
                if (round > 1 || present.AsSpan(address, SectorSize).IndexOfAnyExcept((byte)0xFF) >= 0)
                {
                    programmer.EraseSector(address);
                }

                programmer.ProgramSector(address, target.AsSpan(address, SectorSize));
                _sectorsWritten++;
                progress(25 + 50.0 * (i + 1) / pending.Count, "Writing the WiFi module.");
            }

            var written = ReadAll(reader, 75, 99, "Comparing the WiFi module.", progress, CancellationToken.None);
            pending = DifferentSectors(written, target).Where(address => address != 0).ToList();
            if (pending.Count == 0)
            {
                return;
            }

            if (round == WriteRounds)
            {
                throw Failure(
                    $"The WiFi module reads back wrong in {pending.Count} sector(s) after {WriteRounds} writes, " +
                    $"the first at 0x{pending[0]:X6}.");
            }

            _logger.LogWarning(
                "{Count} sector(s) of the WiFi module read back wrong, the first at 0x{Address:X6}; writing them again.",
                pending.Count,
                pending[0]);
        }
    }

    private static List<int> DifferentSectors(byte[] present, byte[] target) =>
        Enumerable.Range(0, target.Length / SectorSize)
            .Select(sector => sector * SectorSize)
            .Where(at => !present.AsSpan(at, SectorSize).SequenceEqual(target.AsSpan(at, SectorSize)))
            .ToList();

    private static byte[] ReadAll(
        WincFlashReader reader,
        double from,
        double to,
        string operation,
        Action<double, string> progress,
        CancellationToken cancellationToken)
    {
        const int step = 4 * SectorSize;
        var flash = new byte[WincModuleImage.Size];
        for (var at = 0; at < flash.Length; at += step)
        {
            reader.ReadFlash((uint)at, step, cancellationToken).CopyTo(flash, at);
            progress(from + (to - from) * (at + step) / flash.Length, operation);
        }

        return flash;
    }
}
