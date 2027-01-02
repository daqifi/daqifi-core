using System;
using System.Collections.Generic;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Represents a single sample from an SD card log file.
/// </summary>
public sealed record SdCardLogEntry
{
    /// <summary>
    /// Reconstructed absolute timestamp for this sample.
    /// </summary>
    public required DateTime Timestamp { get; init; }

    /// <summary>
    /// Analog channel readings.
    /// </summary>
    public required IReadOnlyList<double> AnalogValues { get; init; }

    /// <summary>
    /// The analog channel number of each value in <see cref="AnalogValues"/>, position for
    /// position, or <c>null</c> when the values were taken as AI0, AI1, AI2… by position.
    /// </summary>
    /// <remarks>
    /// Each raw ADC code was scaled with the coefficients of the channel this list names for its
    /// position. When not <c>null</c> it holds exactly one number per value: where the channel
    /// list the parse had (for example <see cref="SdCardParseOptions.AnalogChannelNumbers"/>)
    /// is shorter than the entry, the values past its end were taken by position and are
    /// reported by position, so <c>[5]</c> for a two-value entry reports <c>[5, 1]</c>. A JSON log names the channels reading by reading (its <c>"ch"</c> field), so two
    /// entries of one JSON log can carry different lists, and only this list says which channel a
    /// value belongs to; <see cref="SdCardLogSession.AnalogChannelNumbers"/> lists the
    /// channels found near the start of the log. A <c>.bin</c> or CSV log states one layout for the whole file, and every entry
    /// carries the session's list, except an entry with no sample of some channel: that channel is
    /// absent from this list and from <see cref="AnalogValues"/>. When nothing names the channels, the
    /// list of such an entry holds positions, the same names a full entry's values have: among the
    /// enabled channels in a <c>.bin</c> log, among the columns in a CSV log.
    /// </remarks>
    public IReadOnlyList<int>? AnalogChannelNumbers { get; init; }

    /// <summary>
    /// Digital port state. Read <see cref="HasDigitalData"/> first: <c>0</c> is both "every line
    /// low" and "the log stated no digital state for this entry".
    /// </summary>
    public required uint DigitalData { get; init; }

    /// <summary>
    /// <c>true</c> when the log stated a digital port state for this entry, so
    /// <see cref="DigitalData"/> is a reading; <c>false</c> when it stated none, so
    /// <see cref="DigitalData"/> is a placeholder <c>0</c>.
    /// </summary>
    /// <remarks>
    /// Firmware writes the digital port only while a digital channel is enabled. A log with no
    /// digital channel and a log with every line low both used to come out as
    /// <see cref="DigitalData"/> = <c>0</c>, with nothing to separate them (issue #1088). A
    /// <c>.bin</c> entry has it when its message carried <c>digital_data</c>; a CSV row when it
    /// has a <c>dio</c> value; a JSON sample once the log has reported a digital state at or
    /// before it.
    /// </remarks>
    public bool HasDigitalData { get; init; }

    /// <summary>
    /// Per-channel timestamps if available.
    /// </summary>
    public required IReadOnlyList<uint>? AnalogTimestamps { get; init; }

    /// <summary>
    /// <c>true</c> when <see cref="Timestamp"/> was reconstructed from a real device tick for this
    /// entry; <c>false</c> when no usable device timestamp was available (e.g. a zero message
    /// timestamp or an unknown tick rate) and the session's base time was substituted instead.
    /// </summary>
    public bool HasDeviceTimestamp { get; init; } = true;

    /// <summary>
    /// The tick count <see cref="Timestamp"/> was made from, or <c>null</c> when
    /// <see cref="HasDeviceTimestamp"/> is <c>false</c>. It joins the files of one recording.
    /// </summary>
    internal uint? DeviceTicks { get; init; }

    /// <summary>
    /// The unit the log file held <see cref="AnalogValues"/> in, and therefore which conversion
    /// produced them.
    /// </summary>
    /// <remarks>
    /// <see cref="SdCardAnalogValueUnit.RawAdcCodes"/> means the file held ADC codes and
    /// <see cref="AnalogValues"/> is the converted voltage — or the codes themselves when the
    /// parse had no device configuration to convert them with;
    /// <see cref="SdCardLogSession.RawAdcCodesScaled"/> says which.
    /// <see cref="SdCardAnalogValueUnit.Volts"/> and
    /// <see cref="SdCardAnalogValueUnit.Millivolts"/> mean the device had already applied its
    /// calibration, so no ADC conversion was applied.
    /// </remarks>
    public SdCardAnalogValueUnit SourceAnalogValueUnit { get; init; } = SdCardAnalogValueUnit.RawAdcCodes;
}
