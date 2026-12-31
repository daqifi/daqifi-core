using System.Security.Cryptography;
using System.Text;

namespace Daqifi.Core.Firmware.Wifi;

/// <summary>
/// Keeps the contents of a WiFi module as they were before Core changed them. The crystal table in it exists
/// nowhere else that Core can read.
/// </summary>
internal sealed class WincModuleBackupStore
{
    private readonly string _directory;

    internal WincModuleBackupStore(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(data))
            {
                throw new IOException(
                    "This computer names no folder for application data, so the contents of the WiFi module " +
                    $"cannot be kept. Set {nameof(FirmwareUpdateServiceOptions)}." +
                    $"{nameof(FirmwareUpdateServiceOptions.WifiModuleBackupDirectory)}.");
            }

            directory = Path.Combine(data, "DAQiFi", "WiFi module backups");
        }

        _directory = directory;
    }

    /// <summary>Writes a backup and returns its path. A backup never replaces another one.</summary>
    /// <remarks>The flash can hold the password of a network, so only this user may read the file.</remarks>
    internal string Save(string board, byte[] flash)
    {
        Directory.CreateDirectory(_directory);
        for (var number = 1; ; number++)
        {
            var path = Path.Combine(_directory, $"{Prefix(board)}{number:D4}.bin");
            if (File.Exists(path))
            {
                if (File.ReadAllBytes(path).AsSpan().SequenceEqual(flash))
                {
                    return path;
                }

                continue;
            }

            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var file = new FileStream(path, options))
            {
                file.Write(flash);
                file.Flush(flushToDisk: true);
            }

            return path;
        }
    }

    /// <summary>
    /// Notes, before the first change, which backup belongs to the module that is about to be written. The
    /// newest file is no answer to that: a board can get another module and later its old one back.
    /// </summary>
    internal void MarkUnfinished(string board, string backupPath)
    {
        Directory.CreateDirectory(_directory);
        var note = NotePath(board);
        var temporary = note + ".new";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            file.Write(Encoding.UTF8.GetBytes(Path.GetFullPath(backupPath)));
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, note, overwrite: true);
    }

    /// <summary>Takes the note away: the module holds complete firmware.</summary>
    internal void MarkFinished(string board) => File.Delete(NotePath(board));

    /// <summary>
    /// The path of the backup that belongs to a write of this board that did not end, or null.
    /// </summary>
    internal string? FindUnfinished(string board)
    {
        var note = NotePath(board);
        return File.Exists(note) ? File.ReadAllText(note) : null;
    }

    private string NotePath(string board) => Path.Combine(_directory, $"{Prefix(board)}unfinished.txt");

    /// <summary>Reads one backup, after checking that it is of this board and complete.</summary>
    /// <exception cref="InvalidDataException">It is of another board, or no whole backup.</exception>
    internal static byte[] Load(string path, string board)
    {
        if (!Path.GetFileName(path).StartsWith(Prefix(board), StringComparison.Ordinal))
        {
            throw new InvalidDataException("This backup is of the WiFi module of another board.");
        }

        var flash = File.ReadAllBytes(path);
        return flash.Length == WincModuleImage.Size && WincCrystalTable.IsValid(TableOf(flash))
            ? flash
            : throw new InvalidDataException("This file is no complete backup of a WiFi module.");
    }

    internal static byte[] TableOf(byte[] flash) =>
        flash[WincCrystalTable.FlashOffset..(WincCrystalTable.FlashOffset + WincCrystalTable.Length)];

    // A digest and not the serial number, because the path goes to the log.
    private static string Prefix(string board)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(board);
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(board.Trim())))[..12];
        return $"wifi-module-{name}-";
    }
}
