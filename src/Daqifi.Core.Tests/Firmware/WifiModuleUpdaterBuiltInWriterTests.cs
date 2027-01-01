using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using Daqifi.Core.Firmware.Wifi;
using Daqifi.Core.Tests.Firmware.Wifi;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>
/// The whole WiFi update with <see cref="FirmwareUpdateServiceOptions.UseBuiltInWifiModuleWriter"/>, on a
/// <see cref="SimulatedWincModule"/>.
/// </summary>
public sealed class WifiModuleUpdaterBuiltInWriterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("daqifi-winc-update-").FullName;
    private readonly WincModuleImage _image = WincModuleWriterTests.TestImage(seed: 2);
    private readonly SimulatedWincModule _module = new();
    private readonly FakeExternalProcessRunner _tool = new();
    private readonly FakeStreamingDevice _device =
        new("COM7") { Metadata = new DeviceMetadata { SerialNumber = "1" } };
    private readonly byte[] _table = WincCrystalTable.Build(0x0123);

    public WifiModuleUpdaterBuiltInWriterTests() =>
        WincModuleWriterTests.TestImage(seed: 1).ForModule(_table).CopyTo(_module.Flash, 0);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Update_WritesTheModule_AndBringsTheBoardBack()
    {
        var reports = new List<FirmwareUpdateProgress>();

        await UpdateAsync(new Recorder(reports));

        Assert.Equal(_image.ForModule(_table), _module.Flash);
        Assert.Equal(0, _tool.RunCount);
        Assert.True(_device.IsConnected);
        Assert.Contains(_device.SentCommands, command => command.Contains("LAN:SAVE", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(reports.Select(report => report.PercentComplete).Order(), reports.Select(report => report.PercentComplete));
        Assert.Equal(FirmwareUpdateState.Complete, reports[^1].State);
    }

    [Fact]
    public async Task WrongPackage_IsRefusedBeforeTheBoardHearsOfIt()
    {
        var before = (byte[])_module.Flash.Clone();

        // The real loader: this folder has a release with nothing in it.
        Directory.CreateDirectory(Path.Combine(_folder, "19.7.7", "firmware"));
        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => UpdateAsync(loader: WincModuleImage.Load));

        Assert.IsType<InvalidDataException>(error.InnerException);
        Assert.Empty(_device.SentCommands);
        Assert.Equal(0, _module.PortsOpened);
        Assert.Equal(before, _module.Flash);
    }

    [Fact]
    public async Task CutConnection_SaysWhatIsOnTheModule_AndTheNextUpdateCompletes()
    {
        _module.CutAfterFlashChanges = 50;

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => UpdateAsync());

        Assert.Equal(FirmwareUpdateState.Programming, error.FailedState);
        Assert.Contains("no working firmware", error.RecoveryGuidance, StringComparison.Ordinal);
        // A program that shows only the messages tells the user too.
        Assert.Contains(error.RecoveryGuidance!, error.InnerException!.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("..", error.Message, StringComparison.Ordinal);
        Assert.Contains(_device.SentCommands, command => command.Contains("TRANSPARENT", StringComparison.OrdinalIgnoreCase));

        _module.ComesBackAfterCut = true;
        await UpdateAsync();
        Assert.Equal(_image.ForModule(_table), _module.Flash);
    }

    [Fact]
    public async Task CutConnection_WhileTheCalibrationIsErased_GetsItBackFromTheBackupOfThisBoard()
    {
        // 1 is the start, 2 is the sector with the calibration.
        _module.CutAfterFlashChanges = 2;
        await Assert.ThrowsAsync<FirmwareUpdateException>(() => UpdateAsync());
        Assert.False(WincCrystalTable.IsValid(_module.Flash.AsSpan(0x3000, WincCrystalTable.Length)));

        _module.ComesBackAfterCut = true;
        await UpdateAsync();

        Assert.Equal(_image.ForModule(_table), _module.Flash);
    }

    [Fact]
    public async Task FailedCheck_FailsTheUpdate()
    {
        _module.BitsLostWhenProgramming = address => address == 0x20000 ? (byte)0xFF : (byte)0;

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => UpdateAsync());

        Assert.Contains("reads back wrong", error.InnerException!.Message, StringComparison.Ordinal);
        Assert.Contains("no working firmware", error.RecoveryGuidance, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusedModule_SaysThatItIsUnchanged()
    {
        _module.FlashId = 0;

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => UpdateAsync());

        Assert.Contains("changed nothing", error.RecoveryGuidance, StringComparison.Ordinal);
    }

    private Task UpdateAsync(
        IProgress<FirmwareUpdateProgress>? progress = null,
        Func<string, string?, WincModuleImage>? loader = null)
    {
        var options = WifiModuleUpdaterTests.CreateFastOptions();
        options.UseBuiltInWifiModuleWriter = true;
        options.WifiModuleBackupDirectory = Path.Combine(_folder, "backups");

        var updater = new WifiModuleUpdater(
            new FirmwareUpdateContext(new object(), NullLogger.Instance, options),
            _tool,
            new FakeFirmwareDownloadService(),
            (_, _) => _module.OpenPort(),
            loader ?? ((_, _) => _image));
        return updater.RunUpdateAsync(_device, _folder, progress, skipVersionCheck: true, "19.7.7", default);
    }

    private sealed class Recorder(List<FirmwareUpdateProgress> reports) : IProgress<FirmwareUpdateProgress>
    {
        public void Report(FirmwareUpdateProgress value) => reports.Add(value);
    }
}
