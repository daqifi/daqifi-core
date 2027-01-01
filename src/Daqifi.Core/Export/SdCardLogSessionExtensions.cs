using System;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;

namespace Daqifi.Core.Export;

/// <summary>
/// Export helpers for a parsed SD-card log.
/// </summary>
public static class SdCardLogSessionExtensions
{
    /// <summary>
    /// Wraps a parsed log as an <see cref="ISampleSource"/> that <see cref="CsvExporter"/> can
    /// export, deriving the channel layout from the log's own device configuration.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The log's own <see cref="SdCardLogSession.DeviceConfig"/> wins, field by field;
    /// <paramref name="fallbackConfiguration"/> fills in only where the log carries no
    /// configuration at all, or carries one whose serial number is absent — null <i>or</i> blank,
    /// since a blank serial is a gap rather than an answer (#627). That ordering matters
    /// because the fallback is normally the live device the log was downloaded from, which may not
    /// be the device that recorded it — a log that identifies itself is the better witness. A log
    /// that states zero analog ports is taken at its word rather than widened from the fallback,
    /// which is what <see cref="SdCardParseOptions.ConfigurationOverride"/> is for. With no
    /// configuration on either side the serial becomes <c>"unknown"</c>.
    /// </para>
    /// <para>
    /// <b>The analog width comes from the data when nothing states it.</b> "This device has no
    /// analog channels" and "the file did not say" are different facts, and only the first one
    /// means zero columns. A protobuf log carries no configuration block at all, so taking its
    /// width as zero exported the digital column alone and discarded the sixteen readings every
    /// entry carried — a successful export that lost the data (issue #902). So
    /// <see cref="SdCardLogSession.ObservedAnalogValueCount"/>, the width of the entries
    /// themselves, is used whenever it is wider than what is stated. A log recorded on a device
    /// with no analog channels carries no analog values, so the width is zero there too and the
    /// digital column is still exported on its own.
    /// </para>
    /// <para>
    /// A <c>.bin</c> log whose enabled-channel mask names its channels gets one column for each of them,
    /// however many ports the device has. A list from
    /// <see cref="SdCardParseOptions.AnalogChannelNumbers"/> can be short, so there each stated port
    /// still gets a column, and a later entry with more values loses none.
    /// </para>
    /// <para>
    /// A width that is still zero while entries carry values — a log whose first values lie
    /// beyond <see cref="SdCardParseOptions.ConfigurationScanMessageLimit"/> — is reported by
    /// <see cref="SdCardLogSampleSource.DroppedAnalogColumns"/> as the export runs, so a caller
    /// is never left to infer the loss from the file.
    /// </para>
    /// <para>
    /// A configuration reporting a negative analog port count — only reachable from a corrupt
    /// status message, since the field is unsigned on the wire — is read as no analog ports rather
    /// than throwing. It is parsed data being normalized, not a caller's argument being validated:
    /// the digital column of a damaged log is still worth exporting. The constructor this calls
    /// does reject a negative count, because there it <i>is</i> the caller's argument.
    /// </para>
    /// <para>
    /// <b>The export states the unit of its analog columns.</b> An SD export carried raw ADC
    /// counts where a live recording of the same channel carried volts, and neither file said
    /// which, so the two could not be read together (issue #903). The unit is
    /// <see cref="SampleValueUnits.Volts"/> when the parse had the device's resolution
    /// to convert the log's values with, and <see cref="SampleValueUnits.Unscaled"/>
    /// when it did not. A JSON log the device wrote in volts or millivolts, or a CSV log whose
    /// header states one of the two, is in volts without a resolution too (issues #1234 and
    /// #1251). If such a log, or one in raw ADC codes, changes between the
    /// two later on and there is no resolution, the export stops with an
    /// <see cref="System.IO.InvalidDataException"/>: one column header cannot name both.
    /// </para>
    /// <para>
    /// It is the <i>parse</i> that decides that, not this call:
    /// <paramref name="fallbackConfiguration"/> fills in channel keys, it does not convert values
    /// that have already been read. Supply the device through
    /// <see cref="SdCardParseOptions.ForDevice"/> so the parse itself converts them, and the
    /// export comes out in volts like a live recording.
    /// </para>
    /// <para>
    /// <b>To match a live recording of the same device, pass its name:</b>
    /// <c>session.AsSampleSource(SdCardDeviceConfiguration.FromDevice(device), device.Name)</c>.
    /// The serial number already agrees, because both paths write it in decimal. The name is not
    /// in the log, and a device connected through discovery is named after whatever that transport
    /// reported, so only the caller can supply the one the live recording used. With no name on
    /// either side both paths write <see cref="DeviceConnectionOptions.DefaultDeviceName"/>
    /// (issue #915).
    /// </para>
    /// <para>
    /// <b>Each analog column is named after its channel.</b> A log of AI1 and AI5 holds two values
    /// per entry, and the export names their columns <c>AI1</c> and <c>AI5</c> from
    /// <see cref="SdCardLogSession.AnalogChannelNumbers"/>, the same channels whose calibration the
    /// parse applied (issue #1122). A log that names no channels is exported as <c>AI0</c>,
    /// <c>AI1</c>… by position. Each value goes to the column of the channel its own entry names,
    /// so a JSON reading that lists its channels in another order, or names none, is not written
    /// under another pin. A value whose channel has no column is counted in
    /// <see cref="SdCardLogSampleSource.UnmappedAnalogValueCount"/>.
    /// </para>
    /// <para>
    /// Nothing is read here. The returned source enumerates the session lazily when the exporter
    /// asks it to, subject to the single-cursor rule described on
    /// <see cref="SdCardLogSampleSource"/>.
    /// </para>
    /// </remarks>
    /// <param name="session">The parsed log to export.</param>
    /// <param name="fallbackConfiguration">
    /// Device context to fill gaps the log itself does not carry, normally
    /// <see cref="SdCardDeviceConfiguration.FromDevice"/> for the connected device. Optional.
    /// </param>
    /// <param name="deviceName">
    /// The device name to build channel keys from, normally the connected device's
    /// <see cref="IDevice.Name"/>. A log carries none, so null or blank becomes
    /// <see cref="DeviceConnectionOptions.DefaultDeviceName"/>.
    /// </param>
    /// <returns>A source over <see cref="SdCardLogSession.Samples"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    public static SdCardLogSampleSource AsSampleSource(
        this SdCardLogSession session,
        SdCardDeviceConfiguration? fallbackConfiguration = null,
        string? deviceName = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        var config = session.DeviceConfig;

        // A blank serial in the log is a gap, not an answer — the same rule the SD-card
        // configuration merge applies (#627). Coalescing on null alone would let a log that
        // carries an empty serial field shadow the connected device's real one, and the caller
        // would get "unknown" in every channel key with a perfectly good serial in hand.
        var serial = Stated(config?.DeviceSerialNumber) ?? Stated(fallbackConfiguration?.DeviceSerialNumber);

        // What the log states, or failing that the fallback device. A log that states a count —
        // zero included — is not widened from the fallback, so the log's own word is read first.
        // The ports say nothing once the file has named every channel: a column for each further port
        // would be empty, and named after a channel that is in the list already or was never recorded.
        // A caller's list can be short, and the parse saw only the start of the log, so there the
        // ports keep a column for a wider entry that comes later.
        var statedCount = session is { NamesEveryAnalogChannel: true, AnalogChannelNumbers: { Count: > 0 } named }
            ? named.Count
            : Math.Max(0, config?.AnalogPortCount ?? fallbackConfiguration?.AnalogPortCount ?? 0);

        // What the entries carry overrules a stated width that is narrower, because an entry
        // with values and no column to hold them loses readings whichever side is wrong (#902).
        var analogCount = Math.Max(statedCount, session.ObservedAnalogValueCount);

        // What the parse did to the values, which is what the file has to say. A resolution is
        // what SdCardAnalogScaling needs to convert a log's values; without one it returns them
        // untouched. The resolution is read off the session's own configuration — the one the
        // parse used — rather than off the fallback, which is what keeps the label and the values
        // from disagreeing: a configuration handed to this call arrives too late to convert
        // anything.
        var convertsRawCodes = config?.FullScaleCount is > 0;

        // Volts and millivolts need no resolution, so a log that holds them is in volts anyway.
        bool? deviceCalibrated = session.FirstAnalogValueUnit is { } unit
            ? unit != SdCardAnalogValueUnit.RawAdcCodes
            : null;
        var valueUnit = convertsRawCodes || deviceCalibrated == true
            ? SampleValueUnits.Volts
            : SampleValueUnits.Unscaled;

        // A log that names no channels is AI0, AI1… by position, and is still routed by channel:
        // a later JSON reading can name its channels, and a value of a channel with no column is
        // then counted rather than written under another pin.
        var channelNumbers = session.AnalogChannelNumbers ?? PositionalChannels(analogCount);

        return new SdCardLogSampleSource(
            session.Samples,
            analogCount,
            deviceName,
            serial,
            channelNumbers)
        {
            ValueUnit = valueUnit,
            // With a resolution every value comes out in volts, whatever unit the file changes to.
            RequiredDeviceCalibrated = convertsRawCodes ? null : deviceCalibrated
        };

        static string? Stated(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

        static int[] PositionalChannels(int count)
        {
            var channels = new int[count];
            for (var i = 0; i < count; i++)
            {
                channels[i] = i;
            }

            return channels;
        }
    }
}
