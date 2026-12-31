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
    internal string Save(string? board, byte[] flash)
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
    /// The crystal table from the newest backup of this board that has a valid one, or null. Without a name
    /// for the board there is none: a table of another module must never be used.
    /// </summary>
    internal byte[]? FindCrystalTable(string? board)
    {
        if (string.IsNullOrWhiteSpace(board) || !Directory.Exists(_directory))
        {
            return null;
        }

        return Directory.EnumerateFiles(_directory, Prefix(board) + "*.bin")
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .Select(File.ReadAllBytes)
            .Where(flash => flash.Length == WincModuleImage.Size)
            .Select(flash => flash[WincCrystalTable.FlashOffset..(WincCrystalTable.FlashOffset + WincCrystalTable.Length)])
            .FirstOrDefault(table => WincCrystalTable.IsValid(table));
    }

    // A digest and not the serial number, because the path goes to the log.
    private static string Prefix(string? board)
    {
        var name = string.IsNullOrWhiteSpace(board)
            ? "unknown-board"
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(board.Trim())))[..12];
        return $"wifi-module-{name}-";
    }
}
