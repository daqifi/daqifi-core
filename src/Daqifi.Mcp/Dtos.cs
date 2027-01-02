using System.ComponentModel;
using System.Text.Json.Serialization;
using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Device.SdCard;

namespace Daqifi.Mcp;

/// <summary>
/// A device seen during discovery. <see cref="DeviceId"/> is the handle used by other tools; see
/// <see cref="DaqifiAgent.MintIds"/> for what it is made of.
/// </summary>
public sealed record DiscoveredDevice(
    string DeviceId,
    string Name,
    WireConnectionType ConnectionType,
    string SerialNumber,
    string FirmwareVersion,
    string? Address,
    WireDeviceType DeviceType)
{
    public static DiscoveredDevice From(string id, IDeviceInfo info) => new(
        id,
        info.Name,
        info.ConnectionType.ToWire(),
        info.SerialNumber,
        info.FirmwareVersion,
        DaqifiAgent.Address(info),
        info.Type.ToWire());
}

/// <summary>
/// A USB/serial port that discovery could not look at, so a device on it is not in the list.
/// </summary>
/// <param name="Port">The port name, for example <c>/dev/cu.usbmodem1101</c> or <c>COM3</c>.</param>
/// <param name="AccessDenied">
/// Whether the user has no permission for the port. <c>false</c> means that another program has it open.
/// </param>
/// <param name="HeldBy">The programs that have it open. Empty when they are not known, as on Windows.</param>
public sealed record UnavailablePort(string Port, bool AccessDenied, IReadOnlyList<string> HeldBy)
{
    internal static UnavailablePort From(BusyPort port) => new(
        port.PortName,
        port.Reason == BusySerialPortReason.AccessDenied,
        (port.Holders ?? [])
            .Select(h => h.ProcessName.Length > 0 ? $"{h.ProcessName} (process {h.ProcessId})" : $"process {h.ProcessId}")
            .ToList());
}

/// <summary>
/// What a discovery pass found. No device and no unavailable port means that nothing answered.
/// </summary>
public sealed record DiscoveryResult(
    IReadOnlyList<DiscoveredDevice> Devices, IReadOnlyList<UnavailablePort> UnavailablePorts);

/// <summary>The devices this server is connected to.</summary>
public sealed record ConnectedDevices(IReadOnlyList<ConnectedDeviceInfo> Devices);

/// <summary>
/// Result of disconnecting a device. <see cref="WasConnected"/> is <c>false</c> when there was no
/// such connection to close, which is reported rather than thrown: either way it is not connected now.
/// <see cref="Note"/> says what the board goes on doing, an SD log or an output, or is null.
/// </summary>
public sealed record DisconnectResult(string DeviceId, bool WasConnected, string? Note);

/// <summary>
/// Summary of a currently-connected device. <see cref="AnalogOutputChannelCount"/> counts DAC
/// channels, which are reported separately from <see cref="AnalogChannelCount"/> because they are
/// driven rather than measured — they never appear in an acquisition and are written with
/// set_analog_output. It is 0 on every board but Nyquist 3, and also on a Nyquist 3 whose
/// capability document did not describe them (see <see cref="AnalogOutputState"/>).
/// </summary>
public sealed record ConnectedDeviceInfo(
    string DeviceId,
    string Name,
    WireConnectionStatus ConnectionStatus,
    int AnalogChannelCount,
    int DigitalChannelCount,
    int AnalogOutputChannelCount)
{
    public static ConnectedDeviceInfo From(string id, IStreamingDevice device)
    {
        var analog = 0;
        var digital = 0;
        var analogOutput = 0;
        foreach (var ch in device.GetChannelsSnapshot())
        {
            if (ch.Type == ChannelType.Analog) analog++;
            else if (ch.Type == ChannelType.Digital) digital++;
            else if (ch.Type == ChannelType.AnalogOutput) analogOutput++;
        }
        return new ConnectedDeviceInfo(id, device.Name, device.State.ToWire(), analog, digital, analogOutput);
    }
}

/// <summary>Live status snapshot for a connected device.</summary>
public sealed record DeviceStatus(
    string DeviceId,
    string Name,
    WireConnectionStatus ConnectionStatus,
    bool Streaming,
    bool LoggingToSdCard,
    int SampleRateHz,
    IReadOnlyList<int> EnabledAnalogChannels,
    IReadOnlyList<int> EnabledDigitalChannels)
{
    public static DeviceStatus From(string id, DaqifiStreamingDevice device)
    {
        ISdCardOperations sd = device;
        var channels = device.GetChannelsSnapshot();
        var enabledAnalog = channels
            .Where(c => c.Type == ChannelType.Analog && c.IsEnabled)
            .Select(c => c.ChannelNumber)
            .OrderBy(n => n)
            .ToList();
        var enabledDigital = channels
            .Where(c => c.Type == ChannelType.Digital && c.IsEnabled)
            .Select(c => c.ChannelNumber)
            .OrderBy(n => n)
            .ToList();
        return new DeviceStatus(
            id, device.Name, device.State.ToWire(), device.IsStreaming, sd.IsLoggingToSdCard, device.SampleRateHz,
            enabledAnalog, enabledDigital);
    }
}

/// <summary>
/// A single channel on a device. <see cref="PwmCapable"/>/<see cref="PwmEnabled"/> report PWM
/// hardware support and the last commanded PWM state (both are null for analog channels).
/// <see cref="Unit"/> is the engineering unit this channel's readings are expressed in — the
/// device's own (typically <c>"V"</c>) until <c>label_analog_channel</c> gives it another, and
/// <c>null</c> until the capability document has been read. A reading is
/// volts * <see cref="Gain"/> + <see cref="Offset"/>; both are null for a channel that cannot be
/// converted.
/// </summary>
/// <remarks>
/// <see cref="MaxRawValue"/>, <see cref="ResolutionBits"/>, <see cref="ResolutionIsAssumed"/> and
/// <see cref="PortRangeVolts"/> are the analog counterparts, and they are what tells an agent how
/// to read a value: 2.47 V means something different from a 12-bit converter than from a 24-bit
/// one. The device reports all of them in its capability document
/// (<c>analog_in_res</c>, <c>analog_in_port_range</c>), and Core divides by exactly these numbers
/// to scale a sample, so they describe the unit on the bench rather than its product page.
/// </remarks>
public sealed record ChannelInfo(
    int Channel,
    WireChannelType Type,
    string Name,
    bool Enabled,
    WireChannelDirection Direction,
    bool? PwmCapable,
    bool? PwmEnabled,
    string? Unit = null,
    uint? MaxRawValue = null,
    int? ResolutionBits = null,
    bool? ResolutionIsAssumed = null,
    double? PortRangeVolts = null,
    double? Gain = null,
    double? Offset = null)
{
    public static ChannelInfo From(IChannel ch)
    {
        var digital = ch as IDigitalChannel;
        var analog = ch as IAnalogChannel;
        var scaling = ch is IScaledChannel scaled ? scaled.Scaling ?? ChannelScaling.Identity : null;
        return new(
            ch.ChannelNumber,
            ch.Type.ToWire(),
            ch.Name,
            ch.IsEnabled,
            ch.Direction.ToWire(),
            digital?.IsPwmCapable,
            digital?.IsPwmEnabled,
            scaling?.Unit,
            analog?.FullScaleCount,
            analog is null ? null : ResolutionToBits(analog.FullScaleCount),
            // Surfaced rather than hidden: when the device omitted its resolution Core scales
            // every sample on this channel by an assumed 65535, which can be systematically
            // wrong. An agent reporting a voltage deserves to know that.
            analog?.FullScaleCountIsAssumed,
            analog?.PortRange,
            scaling?.Gain,
            scaling?.Offset);
    }

    /// <summary>
    /// The bit depth behind a maximum raw count, or null when the count is not one bit depth
    /// short of a power of two.
    /// </summary>
    /// <remarks>
    /// The device reports resolution as a maximum count (4095, 262143), which is the divisor Core
    /// actually uses; bit depth is the form a person and a model both think in. Derived rather
    /// than stored so the two can never disagree, and left null rather than rounded when the
    /// count is not 2^n - 1 — a device reporting something else is reporting something this
    /// cannot describe honestly, and <see cref="MaxRawValue"/> is still there to be read.
    /// </remarks>
    internal static int? ResolutionToBits(uint resolution)
    {
        var counts = (ulong)resolution + 1;

        // A power of two has exactly one bit set, so n & (n-1) clears it to zero.
        if (counts < 2 || (counts & (counts - 1)) != 0)
        {
            return null;
        }

        return System.Numerics.BitOperations.Log2(counts);
    }
}

/// <summary>Every channel on a device.</summary>
public sealed record ChannelListing(string DeviceId, IReadOnlyList<ChannelInfo> Channels);

/// <summary>
/// Result of a channel-configuration change. <see cref="SampleRateAdjustedFromHz"/> is non-null
/// only when the newly-enabled channel set lowered the device's rate cap below the sample rate
/// that was already live, in which case <see cref="SampleRateHz"/> has already been brought down
/// to the new cap — see <see cref="DaqifiAgent.EnforceSampleRateCap"/> (#447). It is <c>null</c>
/// when the rate needed no adjustment, including when nothing was ever set.
/// <see cref="MaxSampleRateHz"/> is the highest rate <c>set_sample_rate</c> accepts for the set just
/// enabled, and 0 when no analog channel is enabled.
/// </summary>
public sealed record ConfigureResult(
    string DeviceId,
    IReadOnlyList<int> EnabledAnalogChannels,
    int SampleRateHz,
    int MaxSampleRateHz,
    int? SampleRateAdjustedFromHz);

/// <summary>
/// Result of a digital channel-configuration change. <see cref="SampleRateHz"/> is the live
/// streaming frequency, echoed as-is. Digital enablement does not change Core's analog-only
/// rate cap, so this path does not re-validate or adjust the live rate.
/// </summary>
public sealed record ConfigureDigitalResult(
    string DeviceId,
    IReadOnlyList<int> EnabledDigitalChannels,
    int SampleRateHz);

/// <summary>
/// Result of a digital direction or output change, reflecting the channel's direction after the
/// operation. The pin's level is not echoed: Core keeps no local copy of a commanded level, and
/// the streamed reading only reflects the write once the next sample arrives (#901).
/// </summary>
public sealed record DigitalPinResult(string DeviceId, int Channel, WireChannelDirection Direction)
{
    public static DigitalPinResult From(string deviceId, IChannel ch) => new(
        deviceId,
        ch.ChannelNumber,
        ch.Direction.ToWire());
}

/// <summary>
/// Result of a PWM operation, reflecting the channel's state after it. <see cref="DutyCyclePercent"/>
/// and <see cref="FrequencyHz"/> are <c>null</c> until a value has actually been commanded this
/// session — Core seeds both with session defaults (not device state) that are indistinguishable
/// from a real command, so a caller cannot otherwise tell "this is what the device is doing" from
/// "this is a constant Core made up" (#450). <see cref="FrequencyHz"/> is device-wide; all PWM
/// channels share one frequency.
/// </summary>
public sealed record PwmResult(string DeviceId, int Channel, bool PwmEnabled, int? DutyCyclePercent, int? FrequencyHz)
{
    public static PwmResult From(string deviceId, IStreamingDevice device, IChannel ch, bool dutyCommanded, bool frequencyCommanded)
    {
        var digital = ch as IDigitalChannel;
        return new(
            deviceId,
            ch.ChannelNumber,
            digital?.IsPwmEnabled ?? false,
            dutyCommanded ? digital?.PwmDutyCyclePercent : null,
            frequencyCommanded ? device.PwmFrequencyHz : null);
    }
}

/// <summary>
/// One analog-output (DAC) channel: what it accepts and what it is driving.
/// </summary>
/// <param name="Channel">The channel number, as set_analog_output takes it.</param>
/// <param name="Name">The channel's display name.</param>
/// <param name="Volts">
/// The voltage this channel is driving, or <c>null</c> when nothing has driven it yet. It is what
/// this server last latched or last read back — the DAC has no hardware readback, so no value
/// anywhere is a measurement of the pin.
/// </param>
/// <param name="PendingVolts">
/// A voltage staged by set_analog_output with <c>latch=false</c> and not yet applied, or
/// <c>null</c> when nothing is waiting. It reaches the pin on the next latch_analog_outputs.
/// </param>
/// <param name="MinVolts">The lowest voltage the channel accepts.</param>
/// <param name="MaxVolts">The highest voltage the channel accepts.</param>
/// <param name="RangeIsAssumed">
/// Whether the range above is this library's fallback rather than the device's own statement. When
/// <c>true</c> the device described the channel but not its range, so a rejected write may reflect
/// an assumption rather than the hardware's real limit.
/// </param>
/// <param name="ResolutionBits">The DAC resolution in bits.</param>
public sealed record AnalogOutputState(
    int Channel,
    string Name,
    double? Volts,
    double? PendingVolts,
    double MinVolts,
    double MaxVolts,
    bool RangeIsAssumed,
    int ResolutionBits)
{
    public static AnalogOutputState From(IAnalogOutputChannel ch) => new(
        ch.ChannelNumber,
        ch.Name,
        ch.OutputVoltage,
        ch.PendingVoltage,
        ch.MinimumVoltage,
        ch.MaximumVoltage,
        ch.RangeIsAssumed,
        ch.ResolutionBits);
}

/// <summary>
/// The device's analog-output (DAC) channels. Empty when it has none, or described none.
/// </summary>
public sealed record AnalogOutputListing(string DeviceId, IReadOnlyList<AnalogOutputState> Outputs);

/// <summary>
/// Result of writing an analog-output voltage.
/// </summary>
/// <param name="Volts">The voltage that was asked for.</param>
/// <param name="Applied">
/// Whether the value is now on the pin. <c>false</c> means it was staged only and is waiting for
/// latch_analog_outputs.
/// </param>
/// <param name="Output">The channel afterwards.</param>
public sealed record AnalogOutputResult(
    string DeviceId,
    int Channel,
    double Volts,
    bool Applied,
    AnalogOutputState Output);

/// <summary>
/// Result of latching the staged analog outputs: every modelled analog-output channel afterwards,
/// so a caller that staged several sees them all. <see cref="Outputs"/> is empty when the
/// device described no analog outputs — the latch command was still sent.
/// </summary>
public sealed record AnalogOutputLatchResult(string DeviceId, IReadOnlyList<AnalogOutputState> Outputs);

/// <summary>
/// What the device answered when asked what an analog output is holding.
/// </summary>
/// <param name="Volts">
/// The voltage the device reports. Not a measurement of the pin: the DAC has no readback path, so
/// the firmware answers with the value it was last told to drive. It is still the authoritative
/// round-trip — it reflects what the device accepted, including a write made before this server
/// connected.
/// </param>
public sealed record AnalogOutputReading(string DeviceId, int Channel, double Volts);

/// <summary>
/// Result of a sample-rate change. A request exceeding the effective ceiling (the device's cap
/// for its currently enabled channels, or a lower <c>--max-sample-rate-hz</c>) is rejected
/// outright rather than clamped — see <see cref="DaqifiAgent.SetSampleRateAsync"/>.
/// </summary>
public sealed record SampleRateResult(string DeviceId, int SampleRateHz);

/// <summary>Result of starting SD-card logging. <see cref="Note"/> says when the log ends.</summary>
public sealed record StartLoggingResult(
    string DeviceId,
    string FileName,
    WireSdLogFormat Format,
    int SampleRateHz,
    IReadOnlyList<int> EnabledAnalogChannels,
    string Note);

/// <summary>
/// Result of stopping SD-card logging: the same <c>loggingToSdCard</c> flag
/// <see cref="DeviceStatus"/> reports, as it stands afterwards. <see cref="Note"/> says that another
/// program had ended the log before, or is null.
/// </summary>
public sealed record StopLoggingResult(string DeviceId, bool LoggingToSdCard, string? Note);

/// <summary>
/// One file in the device's SD-card directory listing. <see cref="SizeBytes"/> and
/// <see cref="CreatedDate"/> are null when the listing carried neither — a size of 0 is a real
/// (empty) file, which is why an unknown size is null rather than zero. <see cref="Path"/> is the
/// file's path in the log directory: the same as <see cref="FileName"/> for a file at the top,
/// <c>P001/&lt;name&gt;</c> for a file the firmware put in a bucket folder (Core #1174). It is the
/// unambiguous value to pass back to download_sd_file and delete_sd_file.
/// </summary>
public sealed record SdFileEntry(string FileName, long? SizeBytes, DateTime? CreatedDate, string Path)
{
    public static SdFileEntry From(SdCardFileInfo info) =>
        new(info.FileName, info.SizeInBytes, info.CreatedDate, info.RelativePath);
}

/// <summary>
/// The device's SD-card directory listing. An empty <see cref="Files"/> list always means an
/// empty card: a device that did not answer the query fails the tool call instead (#396).
/// </summary>
public sealed record SdFileListing(string DeviceId, int FileCount, IReadOnlyList<SdFileEntry> Files);

/// <summary>
/// Free/used/total space on the device's SD card. <see cref="FreePercent"/> is rounded to one
/// decimal and is 0 when the device reports a total of 0 bytes.
/// </summary>
public sealed record SdStorageReport(
    string DeviceId, long FreeBytes, long UsedBytes, long TotalBytes, double FreePercent)
{
    public static SdStorageReport From(string deviceId, SdCardStorageInfo info) => new(
        deviceId,
        info.FreeBytes,
        info.UsedBytes,
        info.TotalBytes,
        info.TotalBytes > 0 ? Math.Round(info.FreeBytes * 100.0 / info.TotalBytes, 1) : 0);
}

/// <summary>
/// Result of downloading an SD-card file to this machine.
/// </summary>
/// <param name="DurationMs">How long the transfer took.</param>
/// <param name="FilePath">Where the raw file was written locally (a temporary file owned by this server).</param>
/// <param name="CsvPath">Where the CSV was written, or null when CSV export was not requested or failed.</param>
/// <param name="CsvRowCount">CSV lines written — one per distinct timestamp, not one per sample.</param>
/// <param name="SampleCount">Log entries read out of the file.</param>
/// <param name="CsvError">
/// What went wrong in the CSV step while the download itself succeeded — an unparseable format, an
/// empty log, or a CSV that was written but is missing columns or rows, or whose channels are not
/// known. Reported rather than thrown so a download that can take minutes is not discarded along
/// with the error. Worth reading even when <paramref name="CsvPath"/> is set: that combination means
/// the CSV exists but cannot be used without what the text says.
/// </param>
/// <param name="CaptureId">
/// Names the recording for <c>measure_capture</c>, <c>find_capture_events</c> and <c>test_capture</c>,
/// or null when there is no CSV, or no analog value in it.
/// </param>
public sealed record SdDownloadReport(
    string DeviceId,
    string FileName,
    long SizeBytes,
    long DurationMs,
    string FilePath,
    string? CsvPath,
    long? CsvRowCount,
    long? SampleCount,
    string? CsvError,
    string? CaptureId);

/// <summary>Result of deleting a file from the SD card.</summary>
public sealed record SdDeleteResult(string DeviceId, string FileName);

/// <summary>
/// The most recent live value on one channel.
/// </summary>
/// <param name="Column">The channel's label — <c>AI0</c>, <c>DIO3</c>.</param>
/// <param name="Channel">The channel number, which repeats across types (AI0 and DIO0 both exist).</param>
/// <param name="Type">Analog or digital.</param>
/// <param name="Value">
/// The decoded value — in <paramref name="Unit"/> for an analog channel, 0/1 for a digital one — or
/// <c>null</c> when this channel produced no sample inside the read window. Null is not zero: it
/// means no data arrived.
/// </param>
/// <param name="Timestamp">When the sample was taken, reconstructed from the device clock.</param>
/// <param name="DeviceTimestampTicks">The device's own clock ticks for the sample, verbatim.</param>
/// <param name="RawValue">
/// The raw device value the reading was decoded from: the raw ADC count for an analog channel, or
/// the 0/1 bit for a digital one. Supported firmware streams raw counts on every transport, so an
/// analog reading carries one. <c>null</c> means no sample arrived inside the read window (the same
/// condition that makes <c>Value</c> null), or that the frame carried an already-scaled value
/// instead of a count, which no supported firmware sends.
/// </param>
/// <param name="Name">The name <c>label_analog_channel</c> gave the channel, or null.</param>
/// <param name="Unit">The unit of the value: <c>V</c> unless the channel has a conversion; null for a digital one.</param>
public sealed record ChannelReading(
    string Column,
    int Channel,
    WireChannelType Type,
    double? Value,
    DateTime? Timestamp,
    uint? DeviceTimestampTicks,
    int? RawValue,
    string? Name,
    string? Unit);

/// <summary>
/// A spot reading of every enabled channel.
/// </summary>
/// <param name="SampleRateHz">The device's streaming rate while the reading was taken.</param>
/// <param name="StartedStream">
/// Whether this call started the device's stream (and stopped it again afterwards). <c>false</c>
/// means a stream was already running and was left running.
/// </param>
/// <param name="ChannelsReported">How many of the listed channels actually produced a value.</param>
/// <param name="DurationMs">How long the read waited — well under the timeout once every channel has reported.</param>
/// <param name="DroppedSampleCount">Samples the device produced faster than this server consumed them.</param>
/// <param name="IgnoredSampleCount">
/// Samples that arrived for a channel outside the enabled set this call snapshotted — someone
/// enabled a channel while the read was running.
/// </param>
public sealed record ChannelReadings(
    string DeviceId,
    int SampleRateHz,
    bool StartedStream,
    int ChannelsReported,
    long DurationMs,
    long DroppedSampleCount,
    long IgnoredSampleCount,
    IReadOnlyList<ChannelReading> Channels);

/// <summary>
/// One row of a capture: a single sample tick, with one entry per column in
/// <see cref="CaptureResult.Columns"/> order.
/// </summary>
/// <param name="Timestamp">The tick's timestamp, reconstructed from the device clock.</param>
/// <param name="DeviceTimestampTicks">The device's own clock ticks for the row, verbatim.</param>
/// <param name="Values">
/// One value per column, in <see cref="CaptureResult.Columns"/> order. An entry is <c>null</c> when
/// that channel had no value on this tick, which in practice happens only at the two ends: the
/// device's first frame after a stream starts can carry the digital port without the analog
/// readings, and a capture that runs out of time mid-tick keeps the part of the tick it got. A value
/// that is not a finite number is <c>null</c> too; <see cref="ChannelStatistics.NonFiniteSampleCount"/>
/// counts those.
/// </param>
public sealed record CaptureRow(DateTime Timestamp, uint? DeviceTimestampTicks, IReadOnlyList<double?> Values);

/// <summary>
/// What one channel did over a whole capture, so a question about its level or noise is answered
/// without reading the rows.
/// </summary>
/// <param name="Column">The channel's label, as in <see cref="CaptureResult.Columns"/>.</param>
/// <param name="Name">The name <c>label_analog_channel</c> gave the channel, or null.</param>
/// <param name="Unit">The unit of the values: <c>V</c> for an analog channel without a conversion, null for a digital one, which is 0 or 1.</param>
/// <param name="SampleCount">
/// Every sample the capture received on this channel. When the row limit ended the capture, one
/// channel has one more here than in the rows: the sample that found the limit reached.
/// </param>
/// <param name="NonFiniteSampleCount">
/// How many of those were not a finite number (NaN or infinity). They are left out of the figures
/// below.
/// </param>
/// <param name="Minimum">The lowest value, or null when there was none.</param>
/// <param name="MinimumAtMs">When <paramref name="Minimum"/> was first read, in milliseconds from the capture's first row by the device's clock.</param>
/// <param name="Maximum">The highest value, or null when there was none. Peak-to-peak is this minus <paramref name="Minimum"/>.</param>
/// <param name="MaximumAtMs">When <paramref name="Maximum"/> was first read, on the same scale.</param>
/// <param name="Mean">The mean, or null when there was no value. For a digital channel, the fraction of samples that were high.</param>
/// <param name="StandardDeviation">
/// The sample standard deviation (n - 1), which for a steady signal is its RMS noise. Null with
/// fewer than two values, and for a digital channel.
/// </param>
public sealed record ChannelStatistics(
    string Column,
    string? Name,
    string? Unit,
    long SampleCount,
    long NonFiniteSampleCount,
    double? Minimum,
    double? MinimumAtMs,
    double? Maximum,
    double? MaximumAtMs,
    double? Mean,
    double? StandardDeviation);

/// <summary>
/// A bounded block of live data.
/// </summary>
/// <remarks>
/// The rows are last because they are what makes a result too long: a client that cuts it short
/// still shows the figures ahead of them.
/// </remarks>
/// <param name="SampleRateHz">The rate the device was asked to stream at. 0 for a recording from the SD card, which does not tell it.</param>
/// <param name="StartedStream">
/// Whether this call started the device's stream (and stopped it again afterwards). <c>false</c>
/// means it attached to a stream that was already running and left it running.
/// </param>
/// <param name="DurationMs">How long the capture actually ran.</param>
/// <param name="RowCount">Rows captured: the ones returned, or the ones for the CSV file when that was asked for.</param>
/// <param name="SampleCount">Individual channel samples those rows hold.</param>
/// <param name="DroppedSampleCount">
/// Samples the device produced faster than this server consumed them, so they never reached a row.
/// Non-zero means the capture has gaps — the rows themselves cannot show that.
/// </param>
/// <param name="IgnoredSampleCount">
/// Samples that arrived for a channel outside the enabled set this call snapshotted — someone
/// enabled a channel while the capture was running.
/// </param>
/// <param name="MeasuredRateHz">
/// Rows per second actually achieved, timed by this machine's clock from the first row to the last
/// (so the wait for the device's stream to start is not counted against it). Compare it with
/// <paramref name="SampleRateHz"/>: a large gap means the device is not streaming at the rate it
/// was asked for.
/// </param>
/// <param name="DeviceClockRateHz">
/// Rows per second according to the device's <b>own</b> clock — the timestamps on the rows rather
/// than this machine's stopwatch. It is reported alongside <paramref name="MeasuredRateHz"/>
/// because the two disagreeing is its own diagnosis: either alone can only say "slower than
/// requested", while a device whose clock claims the full rate while real time says otherwise has a
/// clock that is not keeping real time, and its timestamps cannot be trusted as durations. Zero
/// when fewer than two rows were captured.
/// </param>
/// <param name="RowSpanMs">From the first row to the last, by the device's clock: the end of the time scale of the capture's queries.</param>
/// <param name="RowLimitReached">
/// Whether the capture stopped because it filled its row budget rather than because its time ran
/// out — so there was more data available.
/// </param>
/// <param name="Statistics">One entry per column, over every sample received.</param>
/// <param name="CaptureId">
/// Names the capture for <c>get_capture</c>, or null when no CSV was written: rows that are only in
/// this result are not kept.
/// </param>
/// <param name="Sha256">The SHA-256 of the CSV file, in lowercase hex, or null when there is none.</param>
/// <param name="CsvPath">Where the rows were written locally, or null when that was not asked for or failed.</param>
/// <param name="CsvError">Why a requested CSV was not written. The statistics are still good.</param>
/// <param name="Rows">The rows, or an empty list when they were asked for as a CSV file.</param>
public sealed record CaptureResult(
    string DeviceId,
    int SampleRateHz,
    bool StartedStream,
    long DurationMs,
    int RowCount,
    long SampleCount,
    long DroppedSampleCount,
    long IgnoredSampleCount,
    double MeasuredRateHz,
    double DeviceClockRateHz,
    double RowSpanMs,
    bool RowLimitReached,
    IReadOnlyList<ChannelStatistics> Statistics,
    string? CaptureId,
    string? Sha256,
    string? CsvPath,
    string? CsvError,
    IReadOnlyList<string> Columns,
    IReadOnlyList<CaptureRow> Rows)
{
    /// <summary>Says that the data stopped before the capture ended, or never came. Null otherwise.</summary>
    [JsonPropertyOrder(-1)] // Ahead of the rows, as every figure is.
    public string? Warning { get; init; }

    /// <summary>
    /// Whether the columns may have the names of other inputs, as in an SD card recording that does not
    /// name them. Not in the result: <see cref="Warning"/> says it.
    /// </summary>
    internal bool ChannelsAreUncertain { get; init; }

    /// <summary>
    /// The longest time this host waited for the next sample, also at the start and the end. The start
    /// includes the wait for the stream to begin, about 100 ms when this call started it. A silence can
    /// hide lost data that the rows do not show: a device clock that wrapped meanwhile makes the gap
    /// look shorter.
    /// </summary>
    [JsonPropertyOrder(-1)]
    public long LongestSilenceMs { get; init; }
}

/// <summary>A capture this server keeps: how far it got, and whether its file is still the one it wrote.</summary>
/// <param name="Error">Why it failed, or null. The rows before the failure are kept.</param>
/// <param name="File">
/// Compared with <see cref="CaptureResult.Sha256"/> by reading the file again. Null when there is no
/// finished file to compare.
/// </param>
/// <param name="Capture">The figures, so far while it is running. Null when it has not begun: it waits for another call to let go of the device, or failed before that.</param>
public sealed record StoredCapture(
    string CaptureId, WireCaptureState State, string? Error, WireCaptureFile? File, CaptureResult? Capture)
{
    /// <summary>
    /// The newest sample of each channel, only while the capture is running. The statistics hold the
    /// lowest and highest value of the whole capture, which do not show that a value has dropped since.
    /// </summary>
    public IReadOnlyList<ChannelReading>? Latest { get; init; }
}

/// <summary>The figures of a window of a kept capture. Times are milliseconds from its first row.</summary>
/// <param name="StartMs">Where the window starts, after it was fitted to the capture.</param>
/// <param name="EndMs">Where the window ends. Rows at both ends are in it.</param>
/// <param name="LargestGapMs">
/// The longest time between two rows of the window. Much more than one sample period means that rows
/// are missing there, and the figures say nothing about that time.
/// </param>
/// <param name="Slices">Equal parts of the window in time order; one, the whole window, unless more were asked for.</param>
public sealed record CaptureMeasurement(
    string CaptureId,
    double StartMs,
    double EndMs,
    long RowCount,
    double LargestGapMs,
    IReadOnlyList<CaptureSlice> Slices);

/// <summary>One part of a <see cref="CaptureMeasurement"/>.</summary>
public sealed record CaptureSlice(
    double StartMs, double EndMs, long RowCount, IReadOnlyList<ChannelStatistics> Statistics);

/// <summary>
/// Where one channel was past a threshold in a window of a kept capture. The question is repeated in
/// the answer, so the answer can be quoted alone. Times are milliseconds from the capture's first row.
/// </summary>
/// <param name="LargestGapMs">See <see cref="CaptureMeasurement"/>. Of this channel's samples. An event inside a gap is not found.</param>
/// <param name="EventCount">Every event found, also those not listed.</param>
/// <param name="TotalDurationMs">How long all of them lasted together.</param>
public sealed record CaptureEvents(
    string CaptureId,
    string Column,
    string? Unit,
    WireThresholdSide Side,
    double Threshold,
    double MinDurationMs,
    double MergeGapMs,
    double StartMs,
    double EndMs,
    double LargestGapMs,
    long EventCount,
    double TotalDurationMs,
    IReadOnlyList<CaptureEvent> Events);

/// <summary>One stretch of samples past a threshold.</summary>
/// <param name="StartMs">The first sample past the threshold.</param>
/// <param name="EndMs">The last one.</param>
/// <param name="DurationMs">Between those two samples, so 0 for a single sample. The true crossings are up to one sample period outside it on each side.</param>
/// <param name="Extreme">The value furthest past the threshold.</param>
/// <param name="CutOff">Whether the event touches an end of the window, so it can be longer than this.</param>
public sealed record CaptureEvent(
    double StartMs, double EndMs, double DurationMs, double Extreme, double ExtremeAtMs, bool CutOff);

/// <summary>
/// What one channel of a capture has to do to pass: stay at or above <paramref name="Low"/> and at or
/// below <paramref name="High"/>. At least one of the two is needed.
/// </summary>
public sealed record CaptureLimit(
    [property: Description("The column, e.g. 'AI0' or 'DIO3'.")] string Column,
    [property: Description("Lowest value allowed, in the column's unit.")] double? Low = null,
    [property: Description("Highest value allowed, in the column's unit.")] double? High = null,
    [property: Description("The unit of the limit, e.g. 'V'. Refused when the capture has another one.")] string? Unit = null,
    [property: Description("What the limit is about. By default each sample on its own.")] WireTestFigure Figure = WireTestFigure.EverySample,
    [property: Description("Check from this time on, in milliseconds from the first row, e.g. after a signal has settled.")] double? StartMs = null,
    [property: Description("Check up to this time. When the capture is shorter, the result is incomplete.")] double? EndMs = null);

/// <summary>What a capture has to say about one <see cref="CaptureLimit"/>, which is repeated here.</summary>
/// <param name="Problem">Why it could not be checked in full, or null.</param>
/// <param name="Measured">The figure that was compared, or null for a limit on every sample.</param>
/// <param name="FirstPastAtMs">The first sample past the limit. Null when there is none, and for a limit on another figure.</param>
/// <param name="PastCount">How many times the signal was past the limit.</param>
/// <param name="PastSampleCount">How many samples were past the limit.</param>
/// <param name="PastDurationMs">For how long in all, between the first and the last sample of each time. A time of one sample adds 0.</param>
/// <param name="LargestGapMs">See <see cref="CaptureMeasurement"/>. Of this channel's samples.</param>
/// <param name="Statistics">The figures of the time that the limit covers.</param>
public sealed record CaptureLimitResult(
    string Column,
    string? Name,
    string? Unit,
    WireTestFigure Figure,
    double? Low,
    double? High,
    double StartMs,
    double EndMs,
    WireTestVerdict Verdict,
    string? Problem,
    double? Measured,
    double? FirstPastAtMs,
    long PastCount,
    long PastSampleCount,
    double PastDurationMs,
    double LargestGapMs,
    ChannelStatistics Statistics);

/// <summary>Whether a kept capture passes a test, and the report that says so.</summary>
/// <param name="Sha256">The hash of the file that was checked.</param>
/// <param name="Verdict">Fail when one limit failed. Pass only when each limit passed and the capture has data to its end.</param>
/// <param name="Warnings">What to tell the user beside the verdict, such as a capture that was stopped early.</param>
/// <param name="ReportPath">The report, an HTML file, or null when it could not be written.</param>
/// <param name="ReportError">Why it could not be written, or null. The verdict stands.</param>
public sealed record CaptureTestResult(
    string Name,
    string CaptureId,
    string Sha256,
    WireTestVerdict Verdict,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CaptureLimitResult> Limits,
    string? ReportPath,
    string? ReportError);

/// <summary>
/// A capture with a digital edge driven part-way through it: when the edge went out, and the rows
/// it should be visible in.
/// </summary>
/// <param name="Channel">The digital channel that was driven.</param>
/// <param name="High">
/// The level the edge drove the pin to. It was put at the opposite level before the capture
/// started, so the rows ahead of the edge are that baseline.
/// </param>
/// <param name="DelayMs">The delay actually used, after clamping to the capture window.</param>
/// <param name="PulseWidthMs">The pulse width actually used, or null for a step that was left in place.</param>
/// <param name="EdgeIssuedAtMs">
/// Host scheduling information: when this server issued the edge command, in whole milliseconds
/// after it read the capture's first sample. It is <b>not</b> a position in the rows. That first
/// sample had already waited in the receive path before it was read, and the command still had
/// to wait in the write queue, cross the transport and be acted on, so the transition sits later
/// in the rows than this offset suggests, by an amount nothing here measures — using it as the
/// edge would bias a response-time measurement. To locate the edge, enable the driven channel and
/// find the transition in its <c>DIO</c> column. Null when sampling ended (the duration or the
/// row budget) before the edge was due, in which case no edge was commanded.
/// </param>
/// <param name="ReleaseIssuedAtMs">
/// When the command returning the pin to its baseline was issued, on the same clock. Null when
/// none was: a step, or an edge that never went out. A capture that ends mid-pulse releases the
/// pin on its way out, so this can be <i>earlier</i> than <paramref name="EdgeIssuedAtMs"/> +
/// <paramref name="PulseWidthMs"/> — the pulse was cut short, not stretched.
/// </param>
/// <param name="LastCommandedHigh">
/// The level this call last commanded on the pin. A command, not a reading: nothing here
/// confirms the pin followed it, and a write that fails on the wire after it was queued is not
/// reported. The pin's actual level is in the driven channel's <c>DIO</c> column when that
/// channel is enabled.
/// </param>
/// <param name="Capture">The captured block, exactly as <c>capture_samples</c> returns one.</param>
public sealed record DriveAndCaptureResult(
    string DeviceId,
    int Channel,
    bool High,
    int DelayMs,
    int? PulseWidthMs,
    int? EdgeIssuedAtMs,
    int? ReleaseIssuedAtMs,
    bool LastCommandedHigh,
    CaptureResult Capture);

/// <summary>
/// What version of this MCP server is running and whether a newer one has been published
/// (issue #727).
/// </summary>
/// <remarks>
/// Worth a tool of its own because the tool surface grows release to release: an install several
/// versions behind is missing whole capabilities, and an agent has no way to tell that apart from
/// hardware that cannot do the thing. <see cref="Message"/> says which of those it is, in a
/// sentence an agent can pass straight on to the user.
/// </remarks>
/// <param name="PackageId">The NuGet package this server ships as.</param>
/// <param name="Version">The running version.</param>
/// <param name="LatestVersion">
/// The newest stable version published to nuget.org, or null when the check was disabled or could
/// not reach it.
/// </param>
/// <param name="UpdateAvailable">
/// Whether <see cref="LatestVersion"/> is newer than <see cref="Version"/>. False whenever
/// staleness is unknown, so a true here is always a real finding.
/// </param>
/// <param name="VersionCheck">
/// How the comparison went: <c>ok</c> (nuget.org answered), <c>disabled</c> (started with
/// <c>--no-version-check</c>), or <c>unavailable</c> (nuget.org could not be reached).
/// </param>
/// <param name="Message">A one-line summary, including the update command when one is warranted.</param>
public sealed record ServerVersionInfo(
    string PackageId,
    string Version,
    string? LatestVersion,
    bool UpdateAvailable,
    WireVersionCheck VersionCheck,
    string Message)
{
    internal static ServerVersionInfo Checked(string current, string latest)
    {
        var updateAvailable = ServerVersion.IsNewer(latest, current);
        var message = updateAvailable
            ? $"{ServerVersion.PackageId} {current} is running, but {latest} is published. "
              + "Newer versions expose tools this one does not, so a capability that looks missing may just be out of date. "
              + $"Update with `{ServerVersion.UpdateCommand}`, then restart your MCP client."
            : $"{ServerVersion.PackageId} {current} is up to date ({latest} is the newest published version).";

        return new ServerVersionInfo(ServerVersion.PackageId, current, latest, updateAvailable, WireVersionCheck.Ok, message);
    }

    internal static ServerVersionInfo CheckDisabled(string current) => new(
        ServerVersion.PackageId,
        current,
        LatestVersion: null,
        UpdateAvailable: false,
        VersionCheck: WireVersionCheck.Disabled,
        Message: $"{ServerVersion.PackageId} {current} is running. The version check is disabled "
            + "(--no-version-check), so whether a newer release exists is unknown.");

    internal static ServerVersionInfo CheckUnavailable(string current) => new(
        ServerVersion.PackageId,
        current,
        LatestVersion: null,
        UpdateAvailable: false,
        VersionCheck: WireVersionCheck.Unavailable,
        Message: $"{ServerVersion.PackageId} {current} is running. nuget.org could not be reached, "
            + $"so whether a newer release exists is unknown; `{ServerVersion.UpdateCommand}` "
            + "updates it either way.");
}
