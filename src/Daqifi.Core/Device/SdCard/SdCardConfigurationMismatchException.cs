using System;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Thrown by an SD card log parse when the log was recorded by a different device than the one
/// <see cref="SdCardParseOptions.ConfigurationOverride"/> describes.
/// </summary>
/// <remarks>
/// <para>
/// The override fills in what the log does not state, calibration first among it. A card moved
/// from one board to another and parsed with the second board's configuration was scaled with
/// the wrong board's calibration, and nothing in the result said so (issue #1100). The parse now
/// refuses instead: a reading wrong by another board's gain and offset is worse than a refused
/// file.
/// </para>
/// <para>
/// It is an <see cref="ArgumentException"/> naming the parse options: the log is sound, and it
/// is the override the caller passed that does not belong to it. To parse the log anyway, drop
/// the override, or pass one built from the recording device.
/// </para>
/// </remarks>
public sealed class SdCardConfigurationMismatchException : ArgumentException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SdCardConfigurationMismatchException"/> class.
    /// </summary>
    /// <param name="fileSerialNumber">The serial number the log states.</param>
    /// <param name="overrideSerialNumber">The serial number the override states.</param>
    public SdCardConfigurationMismatchException(string fileSerialNumber, string overrideSerialNumber)
        : base(
            $"The SD card log was recorded by device serial {fileSerialNumber}, but the " +
            $"configuration override describes device serial {overrideSerialNumber}. Scaling the " +
            "log with another device's calibration would report wrong readings. Parse it " +
            "without the override, or with one built from the recording device.",
            "options")
    {
        FileSerialNumber = fileSerialNumber;
        OverrideSerialNumber = overrideSerialNumber;
    }

    /// <summary>
    /// Gets the serial number of the device that recorded the log, as the log states it.
    /// </summary>
    public string FileSerialNumber { get; }

    /// <summary>
    /// Gets the serial number <see cref="SdCardParseOptions.ConfigurationOverride"/> states.
    /// </summary>
    public string OverrideSerialNumber { get; }
}
