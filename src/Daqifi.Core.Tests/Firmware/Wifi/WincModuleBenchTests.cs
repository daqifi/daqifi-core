using System.Diagnostics;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using Daqifi.Core.Firmware.Wifi;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Daqifi.Core.Tests.Firmware.Wifi;

/// <summary>
/// The three steps of a test on a real module: look, write, and put the old contents back. Each one has a
/// variable of its own with the serial port of the board, so a run that looks can never write.
/// </summary>
/// <remarks>
/// All of them need DAQIFI_WINC_PACKAGE (an unpacked WiFi firmware package) and DAQIFI_WINC_FOLDER (where the
/// backups and copies go).
/// </remarks>
public sealed class WincModuleBenchTests(ITestOutputHelper output)
{
    // The module's own firmware keeps its state there once it runs: which firmware starts, the backup of that,
    // and the last connection. So a module that has started differs from its image here, and is not damaged.
    private static readonly int[] _sectorsTheModuleWrites = [0x1000, 0x2000, 0x9000];

    [EnvFact("DAQIFI_WINC_INSPECT_PORT", "Needs a board. Name its serial port in DAQIFI_WINC_INSPECT_PORT.")]
    public async Task Inspect_ReadsTheModuleTwice_AndSaysWhetherAWriteIsPossible()
    {
        var port = Variable("DAQIFI_WINC_INSPECT_PORT");
        var image = WincModuleImage.Load(Variable("DAQIFI_WINC_PACKAGE"), null);

        var board = await OpenBridgeAsync(port);
        try
        {
            var inspector = new WifiModuleInspector();
            var identity = await inspector.ReadIdentityAsync(port);
            Log($"Chip 0x{identity.ChipId:X8}, flash 0x{identity.FlashJedecId:X8}, known: {identity.IsRecognizedWinc}");

            var clock = Stopwatch.StartNew();
            var first = await inspector.ReadFlashAsync(port, 0, WincModuleImage.Size);
            Log($"Read 512 KB in {clock.Elapsed.TotalSeconds:F1} s");
            var second = await inspector.ReadFlashAsync(port, 0, WincModuleImage.Size);
            Assert.True(first.AsSpan().SequenceEqual(second), "Two readings differ. Do not write to this module.");

            var path = new WincModuleBackupStore(Variable("DAQIFI_WINC_FOLDER")).Save(board, first);
            Log($"Copy: {path}");

            var table = first[0x3000..0x3400];
            Assert.True(
                WincCrystalTable.IsValid(table),
                "The module has no valid radio calibration. Core refuses to write it. Do not go on.");

            var target = image.ForModule(table);
            var different = Enumerable.Range(0, WincModuleImage.Size / 4096)
                .Select(sector => sector * 4096)
                .Where(at => !first.AsSpan(at, 4096).SequenceEqual(target.AsSpan(at, 4096)))
                .ToLookup(_sectorsTheModuleWrites.Contains);
            Log($"Sectors that differ from {image.Version}: {List(different[false])}");
            Log($"Sectors that the module wrote itself, which is normal after a start: {List(different[true])}");
        }
        finally
        {
            await WifiBridgeActivator.DeactivateAsync(port);
        }
    }

    private static string List(IEnumerable<int> sectors) =>
        string.Join(", ", sectors.Select(at => $"0x{at:X5}").DefaultIfEmpty("none"));

    [EnvFact("DAQIFI_WINC_WRITE_PORT", "WRITES to a WiFi module. Name the serial port in DAQIFI_WINC_WRITE_PORT.")]
    public async Task Write_UpdatesTheModuleOfABoard()
    {
        using var device = (DaqifiStreamingDevice)await DaqifiDeviceFactory.ConnectSerialAsync(
            Variable("DAQIFI_WINC_WRITE_PORT"));
        var options = new FirmwareUpdateServiceOptions
        {
            UseBuiltInWifiModuleWriter = true,
            WifiModuleBackupDirectory = Variable("DAQIFI_WINC_FOLDER"),
        };
        using var transport = HidTransport.ForPic32Bootloader();
        using var http = new HttpClient();
        using var service = new FirmwareUpdateService(
            transport,
            new GitHubFirmwareDownloadService(http),
            new ProcessExternalProcessRunner(),
            NullLogger<FirmwareUpdateService>.Instance,
            options: options);

        var clock = Stopwatch.StartNew();
        var last = "";
        await service.UpdateWifiModuleAsync(
            device,
            Variable("DAQIFI_WINC_PACKAGE"),
            new WifiUpdateOptions { SkipVersionCheck = true, FirmwareVersion = "19.7.7" },
            new Progress<FirmwareUpdateProgress>(report =>
            {
                var line = $"{report.State}: {report.CurrentOperation}";
                if (line != last)
                {
                    last = line;
                    Log($"{clock.Elapsed.TotalSeconds,6:F1} s  {report.PercentComplete,5:F1} %  {line}");
                }
            }));

        await Task.Delay(TimeSpan.FromSeconds(10));
        var probe = await device.GetWifiChipInfoWithRetryAsync();
        Log($"The module reports {probe.ChipInfo?.FirmwareVersion ?? "nothing"}");
        Assert.Equal("19.7.7", probe.ChipInfo?.FirmwareVersion);
    }

    [EnvFact("DAQIFI_WINC_RESTORE_PORT", "WRITES to a WiFi module. Name the serial port in DAQIFI_WINC_RESTORE_PORT.")]
    public async Task Restore_PutsTheContentsOfABackupBack()
    {
        var port = Variable("DAQIFI_WINC_RESTORE_PORT");
        var path = Variable("DAQIFI_WINC_BACKUP");

        // Which board this is comes from the board. A backup of another one is refused before the bridge opens.
        var board = await SerialNumberAsync(port);
        var backup = WincModuleBackupStore.Load(path, board);
        await OpenBridgeAsync(port);
        try
        {
            var writer = new WincModuleWriter(
                new WincBridgeConnector((name, baud) => new SystemWincSerialPort(name, baud), NullLogger.Instance),
                new WincModuleBackupStore(Variable("DAQIFI_WINC_FOLDER")),
                NullLogger.Instance,
                attempts: 2,
                retryDelay: TimeSpan.FromSeconds(5));

            var result = await writer.RestoreAsync(port, path, board, null, CancellationToken.None);
            Log($"Sectors written: {result.SectorsWritten}");

            var now = await new WifiModuleInspector().ReadFlashAsync(port, 0, WincModuleImage.Size);
            Assert.True(now.AsSpan().SequenceEqual(backup), "The module does not hold the backup.");
        }
        finally
        {
            await WifiBridgeActivator.DeactivateAsync(port);
        }
    }

    // The WiFi module has no power while the board is in standby, so the board is switched on first. A module
    // whose firmware does not start holds the bridge up for as long as the board waits for it.
    private static async Task<string> OpenBridgeAsync(string port)
    {
        string board;
        using (var device = await DaqifiDeviceFactory.ConnectSerialAsync(port))
        {
            board = RequireSerialNumber(device);
            device.Send(ScpiMessageProducer.TurnDeviceOn);
            await Task.Delay(TimeSpan.FromSeconds(3));
            device.Disconnect();
        }

        await Task.Delay(TimeSpan.FromSeconds(2));
        await WifiBridgeActivator.ActivateAsync(port);
        await Task.Delay(TimeSpan.FromSeconds(40));
        return board;
    }

    private static async Task<string> SerialNumberAsync(string port)
    {
        using var device = await DaqifiDeviceFactory.ConnectSerialAsync(port);
        return RequireSerialNumber(device);
    }

    private static string RequireSerialNumber(DaqifiStreamingDevice device) =>
        string.IsNullOrWhiteSpace(device.Metadata.SerialNumber)
            ? throw new InvalidOperationException("The board reports no serial number.")
            : device.Metadata.SerialNumber;

    private static string Variable(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Set {name}.");

    private void Log(string message)
    {
        output.WriteLine(message);
        Console.WriteLine(message);
    }
}
