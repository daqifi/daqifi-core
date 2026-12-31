using System;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device;

/// <summary>
/// Reads the stored analog calibration of a device and puts it back after it was erased.
/// </summary>
/// <remarks>
/// <para>
/// A firmware update of a device with an old bootloader erases all that the device has stored, the
/// factory calibration too, and the device then measures without a calibration and does not say so.
/// Neither the version of the firmware nor that of the bootloader tells which devices do that. So read
/// the calibration before each update, and restore it after the update. A restore writes only what is
/// missing.
/// </para>
/// <code>
/// var backup = await device.ReadAdcCalibrationAsync(cancellationToken);
/// // Write the backup to a file, so that a crash cannot lose it. Then update the firmware.
/// var result = await device.RestoreAdcCalibrationAsync(backup, cancellationToken);
/// </code>
/// <para>
/// <see cref="DaqifiStreamingDevice"/> implements it, so every device <see cref="DaqifiDeviceFactory"/>
/// connects does. Each call takes some seconds, and refuses while the device streams or records, for
/// this connection or for another program.
/// </para>
/// </remarks>
public interface IAdcCalibrationBackup
{
    /// <summary>
    /// Reads the factory and the user calibration that the device has stored.
    /// </summary>
    /// <remarks>
    /// Not strictly read-only: nothing is written to the device's permanent memory, but its working memory
    /// changes. The device can show a stored calibration only by using it, so each one is loaded, and its
    /// readings can change for these seconds. Then the values from before are written back. If the connection
    /// is lost in between, the device can keep the loaded values until it restarts.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The stored calibration.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when this connection streams or logs to the SD card, or when the device has a calibration but has
    /// not said its serial number.
    /// </exception>
    /// <exception cref="DeviceInUseByOtherClientException">
    /// Thrown when another program streams or records on the device. That goes on, and nothing was changed.
    /// </exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the device did not answer clearly, or has a stored value that is not a usable number. There
    /// is then no backup: a caller must not take this for "not calibrated".
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when the call is cancelled.</exception>
    Task<AdcCalibrationBackup> ReadAdcCalibrationAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes back the parts of a backup that the device has lost, checks them, and has the device use the
    /// calibration it used before.
    /// </summary>
    /// <remarks>
    /// A calibration that the device still has is never written over, also when it differs from the backup.
    /// The call can be repeated after a failure.
    /// </remarks>
    /// <param name="backup">What <see cref="ReadAdcCalibrationAsync"/> read from the same device.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What was done with each calibration.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown when the backup is from another device or does not say which, or when a calibration in it has other
    /// channels than the device, a channel twice or a value that is not a usable number. Nothing was stored.
    /// </exception>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="InvalidOperationException">Thrown when this connection streams or logs to the SD card.</exception>
    /// <exception cref="DeviceInUseByOtherClientException">
    /// Thrown when another program streams or records on the device. That goes on, and nothing was changed.
    /// </exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the device refused a command, did not answer clearly, or gave back other values than were written.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when the call is cancelled.</exception>
    Task<AdcCalibrationRestoreResult> RestoreAdcCalibrationAsync(
        AdcCalibrationBackup backup, CancellationToken cancellationToken = default);
}
