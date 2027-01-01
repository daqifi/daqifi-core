using System;
using System.Collections.Generic;
using System.Linq;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Internal;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Collects what the messages of a binary log state about the device, and how wide their data is. Takes
/// one message at a time, so that the caller can stop at the one that settles the answer (issue #697).
/// </summary>
internal sealed class SdCardConfigurationScanner
{
    private IReadOnlyList<int>? _analogChannelNumbers;
    private int _maxAnalogValueCount;
    private bool _hasFullAnalogMessage;

    /// <summary>
    /// Gets the first value that the messages state for each field, or <c>null</c> when they state none.
    /// </summary>
    public SdCardDeviceConfiguration? Configuration { get; private set; }

    /// <summary>
    /// Gets the widest analog payload any scanned message carried, which is how many analog
    /// columns an export of this log needs when nothing states a port count (issue #902). When
    /// the file names its channels it is at least their number, because a message can be
    /// missing one (issue #1255).
    /// </summary>
    /// <remarks>
    /// Only the file's own list counts. A caller compares this with the list it passed in to
    /// tell whether that list belongs to the log, so that list must not change it.
    /// </remarks>
    public int AnalogWidth => _maxAnalogValueCount == 0
        ? 0
        : Math.Max(_maxAnalogValueCount, _analogChannelNumbers?.Count ?? 0);

    /// <summary>
    /// Gets a value indicating whether <see cref="AnalogWidth"/> is known: from a message with
    /// analog values and no mask, which is a full one, or from any message with analog values
    /// once the file has named its channels. A stated port count does not
    /// settle this: it is the board's channel count, not how many values an entry holds.
    /// </summary>
    public bool HasSettledAnalogWidth =>
        _hasFullAnalogMessage || (_maxAnalogValueCount != 0 && _analogChannelNumbers != null);

    /// <summary>
    /// Gets the channel numbers of the enabled analog channels, in ascending order, from the
    /// first message whose <c>analog_in_port_enabled</c> mask names at least one, or
    /// <c>null</c> when none did.
    /// </summary>
    public IReadOnlyList<int>? AnalogChannelNumbers => _analogChannelNumbers;

    /// <summary>
    /// Gets a value indicating whether every field has been found, so no further message can
    /// change the result.
    /// </summary>
    public bool IsComplete =>
        HasSettledAnalogWidth &&
        Configuration is
        {
            TimestampFrequencyHz: not 0, AnalogPortCount: not 0, DigitalPortCount: not 0, FullScaleCount: not 0,
            DeviceSerialNumber: not null, DevicePartNumber: not null, FirmwareVersion: not null,
            CalibrationValues: not null, PortRange: not null, InternalScaleM: not null
        };

    /// <summary>
    /// Takes the configuration fields of <paramref name="msg"/> that no message before it has
    /// stated, and the width of its data.
    /// </summary>
    public void Add(DaqifiOutMessage msg)
    {
        AddWidth(msg);

        var stated = ReadStatusMessage(msg);
        stated = stated with
        {
            DevicePartNumber = NullIfEmpty(stated.DevicePartNumber),
            FirmwareVersion = NullIfEmpty(stated.FirmwareVersion)
        };
        if (stated != Nothing)
        {
            Configuration = Merge(Configuration, stated);
        }

        _analogChannelNumbers ??= ReadEnabledChannels(msg);
    }

    private static readonly SdCardDeviceConfiguration Nothing = new()
    {
        AnalogPortCount = 0,
        DigitalPortCount = 0,
        TimestampFrequencyHz = 0,
        DeviceSerialNumber = null,
        DevicePartNumber = null,
        FirmwareVersion = null,
        CalibrationValues = null
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private void AddWidth(DaqifiOutMessage msg)
    {
        // Read from the payload, not from a configuration field: this is what the data carries, and
        // it is the only width a log that states no port count has. The widest payload wins rather
        // than the first, so a short leading message cannot narrow the export below the log's real
        // width.
        var analogValues = SdCardFileParser.AnalogValueCountOf(msg);
        if (analogValues > 0 && msg.AnalogInDataMask == 0)
        {
            _hasFullAnalogMessage = true;
        }
        else if (analogValues > 0 && AnalogDataMask.Fits(msg.AnalogInDataMask, analogValues, null))
        {
            // A message that says it is short is at least as wide as the last channel it has.
            analogValues = AnalogDataMask.HighestPosition(msg.AnalogInDataMask) + 1;
        }

        _maxAnalogValueCount = Math.Max(_maxAnalogValueCount, analogValues);
    }

    private static int[]? ReadEnabledChannels(DaqifiOutMessage msg)
    {
        // Bit N of the mask is channel N, least significant bit of the first byte first —
        // the encoding the live status message uses (StatusChannelPopulator). Values are
        // written in ascending channel order, so the set bits in order are the channel of
        // each value. A mask with no bit set names nothing and is not taken.
        var mask = msg.AnalogInPortEnabled;
        var channels = new List<int>();
        for (var bit = 0; bit < mask.Length * 8; bit++)
        {
            if ((mask[bit / 8] & (1 << (bit % 8))) != 0)
            {
                channels.Add(bit);
            }
        }

        return channels.Count > 0 ? channels.ToArray() : null;
    }

    /// <summary>
    /// Merges two configurations, preferring non-zero/non-null values from the primary config,
    /// falling back to values from the other one.
    /// </summary>
    public static SdCardDeviceConfiguration Merge(
        SdCardDeviceConfiguration? primary,
        SdCardDeviceConfiguration fallback)
    {
        if (primary == null)
        {
            return fallback;
        }

        return new SdCardDeviceConfiguration
        {
            AnalogPortCount = primary.AnalogPortCount != 0 ? primary.AnalogPortCount : fallback.AnalogPortCount,
            DigitalPortCount = primary.DigitalPortCount != 0 ? primary.DigitalPortCount : fallback.DigitalPortCount,
            TimestampFrequencyHz = primary.TimestampFrequencyHz != 0 ? primary.TimestampFrequencyHz : fallback.TimestampFrequencyHz,
            DeviceSerialNumber = primary.DeviceSerialNumber ?? fallback.DeviceSerialNumber,
            DevicePartNumber = !string.IsNullOrEmpty(primary.DevicePartNumber)
                ? primary.DevicePartNumber
                : fallback.DevicePartNumber,
            FirmwareVersion = !string.IsNullOrEmpty(primary.FirmwareVersion)
                ? primary.FirmwareVersion
                : fallback.FirmwareVersion,
            CalibrationValues = primary.CalibrationValues ?? fallback.CalibrationValues,
            FullScaleCount = primary.FullScaleCount != 0 ? primary.FullScaleCount : fallback.FullScaleCount,
            PortRange = primary.PortRange ?? fallback.PortRange,
            InternalScaleM = primary.InternalScaleM ?? fallback.InternalScaleM
        };
    }

    /// <summary>
    /// Reads the configuration fields that a message states. Mostly that is a status message.
    /// </summary>
    public static SdCardDeviceConfiguration ReadStatusMessage(DaqifiOutMessage statusMessage)
    {
        IReadOnlyList<(double Slope, double Offset)>? calibration = null;
        if (statusMessage.AnalogInCalM.Count > 0 && statusMessage.AnalogInCalB.Count > 0)
        {
            var count = Math.Min(statusMessage.AnalogInCalM.Count, statusMessage.AnalogInCalB.Count);
            var cal = new (double, double)[count];
            for (var i = 0; i < count; i++)
            {
                cal[i] = (statusMessage.AnalogInCalM[i], statusMessage.AnalogInCalB[i]);
            }

            calibration = cal;
        }

        var portRange = statusMessage.AnalogInPortRange.Count > 0
            ? statusMessage.AnalogInPortRange.Select(v => (double)v).ToArray()
            : null;

        var internalScaleM = statusMessage.AnalogInIntScaleM.Count > 0
            ? statusMessage.AnalogInIntScaleM.Select(v => (double)v).ToArray()
            : null;

        return new SdCardDeviceConfiguration
        {
            AnalogPortCount = (int)statusMessage.AnalogInPortNum,
            DigitalPortCount = (int)statusMessage.DigitalPortNum,
            TimestampFrequencyHz = statusMessage.TimestampFreq,
            DeviceSerialNumber = statusMessage.DeviceSn != 0 ? statusMessage.DeviceSn.ToString() : null,
            DevicePartNumber = statusMessage.DevicePn,
            FirmwareVersion = statusMessage.DeviceFwRev,
            CalibrationValues = calibration,
            FullScaleCount = statusMessage.AnalogInRes,
            PortRange = portRange,
            InternalScaleM = internalScaleM
        };
    }
}
