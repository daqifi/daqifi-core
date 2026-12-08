using System;
using System.Globalization;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Merges an override <see cref="SdCardDeviceConfiguration"/> into a file-derived one.
/// </summary>
/// <remarks>
/// The CSV and JSON SD card log parsers each carried an identical copy of this merge logic
/// (the binary/protobuf parser's variant compares differently and is intentionally not folded
/// in here); it now lives once so the two formats can't drift out of sync with each other.
/// </remarks>
internal static class SdCardConfigurationMerge
{
    /// <summary>
    /// Merges <paramref name="overrideConfig"/> into <paramref name="parsed"/>. File-derived
    /// values are primary; the override fills in gaps.
    /// </summary>
    /// <remarks>
    /// A gap is a field the file states no value for: a non-positive number, a null reference, or
    /// a blank string. Blank counts because a text header spells a field's label out even when it
    /// has no value to put after it — <c>"# Serial Number:"</c> alone on a line parses to
    /// <see cref="string.Empty"/>, not null — and an empty label carries no more information than
    /// an absent one, so it must not shadow the real serial a connected device reported. The
    /// binary parser's own merge already treats an empty part number or firmware revision this way.
    /// The same test applies to the override side, where blanks are if anything more common:
    /// <see cref="DeviceMetadata"/> initializes its metadata strings to <see cref="string.Empty"/>,
    /// so a device that has not reported a firmware revision yet carries one. The merged result
    /// then reports a field nobody stated as null, the value the record documents for absent.
    /// <para>
    /// The list fields keep the plain null test. Both text parsers hand those in as literal null,
    /// so an empty-but-non-null list cannot reach here, and whether an explicitly empty channel
    /// list means "absent" is a separate question, worth answering when a parser can produce one.
    /// </para>
    /// </remarks>
    public static SdCardDeviceConfiguration Merge(
        SdCardDeviceConfiguration parsed,
        SdCardDeviceConfiguration? overrideConfig)
    {
        if (overrideConfig == null)
        {
            return parsed;
        }

        return new SdCardDeviceConfiguration
        {
            AnalogPortCount = parsed.AnalogPortCount > 0 ? parsed.AnalogPortCount : overrideConfig.AnalogPortCount,
            DigitalPortCount = parsed.DigitalPortCount > 0 ? parsed.DigitalPortCount : overrideConfig.DigitalPortCount,
            TimestampFrequencyHz = parsed.TimestampFrequencyHz > 0 ? parsed.TimestampFrequencyHz : overrideConfig.TimestampFrequencyHz,
            DeviceSerialNumber = Stated(parsed.DeviceSerialNumber) ?? Stated(overrideConfig.DeviceSerialNumber),
            DevicePartNumber = Stated(parsed.DevicePartNumber) ?? Stated(overrideConfig.DevicePartNumber),
            FirmwareVersion = Stated(parsed.FirmwareVersion) ?? Stated(overrideConfig.FirmwareVersion),
            CalibrationValues = parsed.CalibrationValues ?? overrideConfig.CalibrationValues,
            FullScaleCount = parsed.FullScaleCount > 0 ? parsed.FullScaleCount : overrideConfig.FullScaleCount,
            PortRange = parsed.PortRange ?? overrideConfig.PortRange,
            InternalScaleM = parsed.InternalScaleM ?? overrideConfig.InternalScaleM
        };
    }

    /// <summary>
    /// Throws when the log and the override each state a serial number and the two differ, so
    /// one board's calibration is never applied to another board's log (issue #1100).
    /// </summary>
    /// <param name="fileSerialNumber">The serial number the log states, or <c>null</c>.</param>
    /// <param name="overrideConfig">The caller's override, or <c>null</c>.</param>
    /// <exception cref="SdCardConfigurationMismatchException">The two serial numbers differ.</exception>
    /// <remarks>
    /// Shared by all three parsers, including the binary one whose merge is otherwise its own.
    /// A blank on either side is a gap, not a statement, so it cannot mismatch — the same test
    /// <see cref="Merge"/> applies.
    /// <para>
    /// Both sides are canonical decimal, as <see cref="SdCardDeviceConfiguration.DeviceSerialNumber"/>
    /// documents: each text parser converts the firmware's hex at the boundary that knows the
    /// text is hex, the binary log carries the serial as a number, and a connected device
    /// reports decimal. So nothing is reinterpreted here. A decimal serial written only with
    /// the digits 0-9 is also valid hex, and reading it as hex can turn one board's serial into
    /// another's — the very mismatch this check exists to catch. Two decimal serials compare by
    /// value, so a leading zero cannot make the same board look like another.
    /// </para>
    /// </remarks>
    public static void ThrowIfSerialMismatch(
        string? fileSerialNumber,
        SdCardDeviceConfiguration? overrideConfig)
    {
        var fromFile = Stated(fileSerialNumber)?.Trim();
        var fromOverride = Stated(overrideConfig?.DeviceSerialNumber)?.Trim();
        if (fromFile == null || fromOverride == null)
        {
            return;
        }

        if (!SameSerial(fromFile, fromOverride))
        {
            throw new SdCardConfigurationMismatchException(fromFile, fromOverride);
        }
    }

    /// <summary>
    /// Compares two serial numbers by decimal value when both are decimal, and as text otherwise.
    /// </summary>
    private static bool SameSerial(string left, string right) =>
        ulong.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var leftValue)
        && ulong.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var rightValue)
            ? leftValue == rightValue
            : string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns <paramref name="value"/> when the file actually stated something, or
    /// <see langword="null"/> when it left a gap for the override to fill.
    /// </summary>
    private static string? Stated(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
