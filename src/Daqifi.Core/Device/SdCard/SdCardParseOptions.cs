using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Options for controlling SD card log file parsing.
/// </summary>
/// <remarks>
/// Immutable: set what you need in the initializer, or change a copy with a <c>with</c>
/// expression, e.g. <c>SdCardParseOptions.ForDevice(device) with { SessionStartTime = start }</c>.
/// </remarks>
public sealed record SdCardParseOptions
{
    /// <summary>
    /// Gets the session start time override.
    /// When set, this is used as the timestamp anchor instead of the filename-derived date.
    /// </summary>
    public DateTime? SessionStartTime { get; init; }

    /// <summary>
    /// Gets the read buffer size in bytes. Default is 64 KB. Must be greater than zero.
    /// </summary>
    /// <remarks>
    /// Zero is rejected along with negative values, even though <see cref="System.IO.FileStream"/>
    /// reads a zero buffer size as "no buffering" rather than as an error. The protobuf parser
    /// allocates a <c>byte[]</c> of this size to read into, and a zero-length read buffer can
    /// never make progress — so one contract for all three log formats has to be the stricter one.
    /// </remarks>
    public int BufferSize { get; init; } = 64 * 1024;

    /// <summary>
    /// Gets an optional progress reporter.
    /// </summary>
    /// <remarks>
    /// Progress is reported while <see cref="SdCardLogSession.Samples"/> is being enumerated,
    /// because that is when the file is actually read. That is why it is an option of the session
    /// rather than an argument of the parse call, which has returned by then.
    /// </remarks>
    public IProgress<SdCardParseProgress>? Progress { get; init; }

    /// <summary>
    /// Gets how many leading protobuf messages are examined when looking for the
    /// device configuration fields (timestamp clock, calibration, port counts) that firmware
    /// embeds in the log. Default is 512; set to 0 to scan the whole file.
    /// </summary>
    /// <remarks>
    /// Firmware writes these fields in the status message or in the first handful of stream
    /// messages, so a short look-ahead finds everything a full scan would. The bound is what
    /// keeps opening a multi-gigabyte log cheap: without it, a log that never states one of
    /// the fields forces a read of the entire file before the first sample is produced.
    /// Applies to <c>.bin</c> logs only — the CSV and JSON headers are at the top of the file
    /// by construction.
    /// </remarks>
    public int ConfigurationScanMessageLimit { get; init; } = 512;

    /// <summary>
    /// Gets a fallback timestamp frequency (in Hz) to use when no
    /// <c>TimestampFreq</c> field is found in the file's protobuf messages.
    /// <para>
    /// Device firmware may not include <c>TimestampFreq</c> in SD card log data.
    /// When this fallback is set and the file contains no timestamp frequency,
    /// it will be used to convert raw tick deltas to elapsed time.
    /// </para>
    /// <para>
    /// This value is the last resort. A frequency stated by the file wins, and a frequency
    /// reported by a connected device through <see cref="ConfigurationOverride"/> comes next;
    /// this fallback applies only when neither is available.
    /// </para>
    /// <para>
    /// Defaults to 42 MHz, the timestamp clock shipped Nyquist firmware reports. It was 50 MHz
    /// — a historical figure that matched no shipped device — and a log that stated no clock
    /// was therefore converted as though its 42 MHz ticks were 50 MHz, which made every
    /// timestamp in the file roughly 19% fast (issue #902). Prefer supplying
    /// <see cref="ConfigurationOverride"/> from the connected device so this default is never
    /// needed, and check <see cref="SdCardLogSession.TimestampFrequencySource"/> on the parsed
    /// session to see whether it was: <see cref="SdCardTimestampSource.Fallback"/> means the
    /// rate is this default rather than a figure the file or the device reported. Set to 0 to
    /// disable the fallback entirely, which leaves tick counts unconverted rather than
    /// converted with a default.
    /// </para>
    /// </summary>
    public uint FallbackTimestampFrequencyHz { get; init; } = 42_000_000;

    /// <summary>
    /// Gets a device configuration override. When set, fields from this
    /// config fill in any gaps not found in the file itself.
    /// <para>
    /// This is useful when the device is connected during download — the device's
    /// live status provides calibration, resolution, port range, and timestamp clock
    /// values that may not be embedded in the SD card log file. Build one with
    /// <see cref="SdCardDeviceConfiguration.FromDevice"/>.
    /// </para>
    /// </summary>
    public SdCardDeviceConfiguration? ConfigurationOverride { get; init; }

    /// <summary>
    /// Gets what a whole-number analog value in a CSV or JSON log means: a raw ADC code
    /// or a millivolt reading. Leave it unset only when the recording used raw mode.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Firmware writes volts with a decimal point, so the parser reads that unit from the file
    /// and reports those values unchanged. It writes raw ADC codes and millivolts as whole
    /// numbers, and in a CSV log, or in a JSON log from firmware 3.9.1 or older, the parser finds
    /// nothing that separates the two, so this option supplies the answer. A recording
    /// made in raw mode (<c>CONF:ADC:USECal 2</c>) is
    /// <see cref="SdCardIntegerValueUnits.RawAdcCodes"/>; one made at
    /// <c>CONF:VOLTage:PRECision 0</c> is <see cref="SdCardIntegerValueUnits.Millivolts"/>.
    /// </para>
    /// <para>
    /// A JSON log from firmware 3.10.0 or newer states its unit in the header
    /// (daqifi/daqifi-nyquist-firmware#1179). The parser uses that unit, and this option has no
    /// effect on such a log.
    /// </para>
    /// <para>
    /// Unset means <see cref="SdCardIntegerValueUnits.RawAdcCodes"/>, which is what every
    /// release before this one assumed for every value. A millivolt log read that way comes out
    /// wrong, so check <see cref="SdCardLogEntry.SourceAnalogValueUnit"/> on the samples to see
    /// which unit the parser actually applied.
    /// </para>
    /// </remarks>
    public SdCardIntegerValueUnits? IntegerValueUnits { get; init; }

    /// <summary>
    /// Gets the channel number of each analog value in an entry, in the order the entry holds
    /// them — for example <c>[5]</c> for a log of AI5 only, or <c>[2, 7]</c> for AI2 and AI7.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An entry holds one value per <em>enabled</em> channel, in ascending channel order, and a
    /// <c>.bin</c> log from firmware before 3.10.0 does not say which channels those were
    /// (daqifi/daqifi-nyquist-firmware#1377). Without this list the parser can only assume the
    /// values are AI0, AI1, AI2…, so a log of AI5 alone was scaled with channel 0's calibration,
    /// port range and internal scale (issue #1088). The caller that started the log knows the
    /// set; this is how it reaches the parse.
    /// </para>
    /// <para>
    /// The file wins when it names its channels: the CSV column header (<c>ain5_val</c>), the
    /// JSON <c>"ch"</c> field, or an enabled-channel mask in a <c>.bin</c> status message. This
    /// list applies only when the file names none. Read
    /// <see cref="SdCardLogSession.AnalogChannelNumbers"/> to see the list the parse used.
    /// </para>
    /// <para>
    /// A value past the end of the list falls back to its position, as it does when the list is
    /// not set. A <c>.bin</c> message with fewer values than the list has channels keeps them only
    /// when it says which channels they are; otherwise it is counted in
    /// <see cref="SdCardParseProgress.RowsSkipped"/>.
    /// </para>
    /// </remarks>
    public IReadOnlyList<int>? AnalogChannelNumbers { get; init; }

    /// <summary>
    /// Options for parsing a log downloaded from <paramref name="device"/>, carrying that
    /// device's own calibration, resolution, port range, and timestamp clock as the
    /// <see cref="ConfigurationOverride"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the one call a caller that is connected to the device should make. Firmware 3.8.0
    /// writes no calibration into an SD-card log, so a parse without the device's figures hands
    /// back the log's raw ADC codes untouched — the same channel then exported as counts from the
    /// card and as volts from a live recording, with nothing in either file to say which (issue
    /// #903). The device has those figures while the download is happening, and this is how they
    /// reach the parse.
    /// </para>
    /// <para>
    /// The log still wins field by field. Nothing supplied here overrides a figure the file
    /// itself states.
    /// </para>
    /// </remarks>
    /// <param name="device">
    /// A connected and initialized device, normally the one the log was downloaded from.
    /// </param>
    /// <returns>
    /// Options carrying the device's configuration, or carrying none when the device reports no
    /// analog channels — which is what <see cref="SdCardDeviceConfiguration.FromDevice"/> answers
    /// for a device with nothing to calibrate.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="device"/> is null.</exception>
    public static SdCardParseOptions ForDevice(DaqifiDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);

        return new SdCardParseOptions
        {
            ConfigurationOverride = SdCardDeviceConfiguration.FromDevice(device)
        };
    }

    /// <summary>
    /// Throws if <paramref name="options"/> asks for something no parser can honour. Called by
    /// every public parse entry point, before it touches the file.
    /// </summary>
    /// <param name="options">The options to validate.</param>
    /// <param name="paramName">
    /// The name the caller gave the options argument, captured automatically so the exception
    /// reports the parameter the caller actually wrote.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="BufferSize"/> is not greater than zero.
    /// </exception>
    /// <remarks>
    /// This lives here, rather than in each parser, because the three log formats had already
    /// drifted apart on it: the protobuf parser guarded <see cref="BufferSize"/> while the CSV and
    /// JSON parsers handed the value to <see cref="System.IO.FileStream"/> and inherited its
    /// different contract (issue #712). Validating the options object once, where it is declared,
    /// is what stops a fourth format from missing the check the same way.
    /// </remarks>
    internal static void ThrowIfInvalid(
        SdCardParseOptions options,
        [CallerArgumentExpression(nameof(options))] string? paramName = null)
    {
        if (options.BufferSize <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "BufferSize must be greater than zero.");
        }
    }
}
