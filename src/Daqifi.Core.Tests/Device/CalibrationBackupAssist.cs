using Daqifi.Core.Device;

namespace Daqifi.Core.Tests.Device;

/// <summary>What the tests of <see cref="IAdcCalibrationBackup"/> share.</summary>
internal static class CalibrationBackupAssist
{
    public static Task<AdcCalibrationBackup> ReadAsync(DaqifiStreamingDevice device) =>
        device.ReadAdcCalibrationAsync().WaitAsync(TimeSpan.FromSeconds(60));

    public static Task<AdcCalibrationRestoreResult> RestoreAsync(DaqifiStreamingDevice device, AdcCalibrationBackup backup) =>
        device.RestoreAdcCalibrationAsync(backup).WaitAsync(TimeSpan.FromSeconds(60));

    public static void AssertSame(
        Dictionary<int, (double Slope, double Offset)>? expected, Dictionary<int, (double Slope, double Offset)>? actual)
    {
        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        Assert.All(expected, entry =>
        {
            Assert.Equal(entry.Value.Slope, actual[entry.Key].Slope, 1e-12);
            Assert.Equal(entry.Value.Offset, actual[entry.Key].Offset, 1e-12);
        });
    }
}
