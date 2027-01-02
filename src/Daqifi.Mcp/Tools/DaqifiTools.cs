using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Daqifi.Mcp.Tools;

/// <summary>
/// The MCP tool surface for controlling a DAQiFi device. Each tool is a thin wrapper over
/// <see cref="DaqifiAgent"/>; the agent is supplied by dependency injection and is not part of
/// the tool's input schema. Validation/runtime failures are surfaced to the agent as
/// <see cref="McpException"/> so the human-readable message (e.g. "call connect_device first")
/// reaches the model instead of a generic error.
/// </summary>
[McpServerToolType]
public static class DaqifiTools
{
    [McpServerTool(Name = "get_server_info", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Report this server's version and whether a newer Daqifi.Mcp is on NuGet. Call it when a tool you expected is missing — an out-of-date server lacks capabilities, not the hardware.")]
    public static Task<ServerVersionInfo> GetServerInfo(
        VersionStatus versionStatus,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => versionStatus.GetAsync(cancellationToken));

    [McpServerTool(Name = "get_hardware_info", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Published specifications of the Nyquist boards: the single-channel sample-rate ceiling, whether the analog inputs sample simultaneously, which board's analog outputs this server drives, and the nominal resolution and range. Call it for a board nobody has connected. For a connected device prefer what the device reports: resolution and range from list_channels, and maxSampleRateHz from configure_analog_channels.")]
    public static HardwareInfo GetHardwareInfo(
        [Description("A board to describe, as discovery reports it in deviceType. Omit for every board.")] WireDeviceType? deviceType = null)
    {
        if (deviceType is not { } wanted)
        {
            return new HardwareInfo(HardwareCatalog.All);
        }

        // An unrecognized board is an error rather than an empty list: the agent asked about a
        // specific board, and silence reads as "this board has no analog outputs" just as easily
        // as "ask about a different board". Listing the known ones makes the retry obvious —
        // discovery reports "unknown" for a device whose type it could not establish, and that is
        // the value that lands here.
        var profile = HardwareCatalog.Find(wanted)
            ?? throw new McpException(
                "No published specifications for that device type. Known device types: "
                + string.Join(", ", HardwareCatalog.All.Select(p => ToolRegistration.WireName(p.DeviceType)))
                + ". A connected device's own channel counts come from list_channels.");

        return new HardwareInfo([profile]);
    }

    [McpServerTool(Name = "discover_devices", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Discover DAQiFi devices on USB/serial and WiFi. Returns the deviceId values the other tools take; call this first. A deviceId is the transport plus the serial number, so it survives a replug or a new IP address; one device on USB and WiFi is listed once per transport. unavailablePorts are USB ports it could not look at: another program has the port open (heldBy, if known), or accessDenied. A device can be there: tell the user.")]
    public static Task<DiscoveryResult> DiscoverDevices(
        DaqifiAgent agent,
        [Description("Discovery timeout in milliseconds (default 2000; clamped to 1000..30000). Below the floor can return an empty list before a device could answer.")] int timeoutMs = 2000,
        [Description("Include WiFi/network discovery (default true).")] bool wifi = true,
        [Description("Include USB/serial discovery (default true).")] bool serial = true,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.DiscoverAsync(timeoutMs, wifi, serial, cancellationToken));

    [McpServerTool(Name = "connect_device", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Connect to a previously-discovered device by deviceId. If that physical device is already connected, the existing connection is returned — use the deviceId from the result. Connecting stops a stream or SD recording the board is running, powers it on and sets its stream format; in --read-only it does none of that. After a replug or a network change call discover_devices again first: the deviceId is the same, its address may not be.")]
    public static Task<ConnectedDeviceInfo> ConnectDevice(
        DaqifiAgent agent,
        [Description("The deviceId from discover_devices.")] string deviceId,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.ConnectAsync(deviceId, cancellationToken));

    [McpServerTool(Name = "disconnect_device", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Disconnect from a connected device and release it. This does not stop an SD log: the board goes on recording until the next connect. To end the log, call stop_sd_logging first. Nor does it switch an output or PWM off.")]
    public static Task<DisconnectResult> DisconnectDevice(
        DaqifiAgent agent,
        [Description("The deviceId to disconnect.")] string deviceId,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.DisconnectAsync(deviceId, cancellationToken));

    [McpServerTool(Name = "list_connected_devices", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("List the devices currently connected to this server. Cheap; safe to call often.")]
    public static ConnectedDevices ListConnectedDevices(DaqifiAgent agent)
        => Guard(agent.ListConnected);

    [McpServerTool(Name = "get_device_status", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Get a live status snapshot for a connected device: connection state, streaming/logging flags (only what this server started), sample rate, and enabled analog and digital channels.")]
    public static DeviceStatus GetDeviceStatus(
        DaqifiAgent agent,
        [Description("The deviceId to inspect.")] string deviceId)
        => Guard(() => agent.GetStatus(deviceId));

    [McpServerTool(Name = "list_channels", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("List all channels on a connected device with their type, enabled state, and direction. Analog channels also carry what the device said about itself: ADC resolution (maxRawValue, and resolutionBits) and the port range in volts, which is how a reading is interpreted. resolutionIsAssumed=true means the device did not report its resolution and scaled values may be systematically wrong.")]
    public static ChannelListing ListChannels(
        DaqifiAgent agent,
        [Description("The deviceId to inspect.")] string deviceId)
        => Guard(() => agent.ListChannels(deviceId));

    [McpServerTool(Name = "configure_analog_channels", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Enable exactly the given analog input channels and disable the rest. Pass an empty list to disable all. maxSampleRateHz is the highest rate set_sample_rate accepts for this set; it falls as the set grows. If the current rate no longer fits it is lowered and sampleRateAdjustedFromHz reports the old rate.")]
    public static Task<ConfigureResult> ConfigureAnalogChannels(
        DaqifiAgent agent,
        [Description("The deviceId to configure.")] string deviceId,
        [Description("Analog channel numbers to enable, e.g. [0,1,2,3]. Channels not listed are disabled.")] int[] enabledChannels,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.ConfigureAnalogChannelsAsync(deviceId, enabledChannels, cancellationToken));

    [McpServerTool(Name = "label_analog_channel", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Say what is wired to an analog input: a name, and the unit and scale of the sensor. Live readings and captures then report volts * gain + offset in that unit. Each call replaces the whole label; pass only the channel to go back to volts. It is kept by this server until the device disconnects. SD card logs stay in volts.")]
    public static Task<ChannelInfo> LabelAnalogChannel(
        DaqifiAgent agent,
        [Description("The deviceId the channel is on.")] string deviceId,
        [Description("The analog channel number.")] int channel,
        [Description("What the channel measures, e.g. 'supply current'.")] string? name = null,
        [Description("The unit after conversion, e.g. 'A'. Required with a gain or offset.")] string? unit = null,
        [Description("Units per volt at the input (default 1). A 10:1 divider in volts is 10.")] double gain = 1,
        [Description("Added after the gain, in the unit (default 0).")] double offset = 0,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.LabelAnalogChannelAsync(deviceId, channel, name, unit, gain, offset, cancellationToken));

    [McpServerTool(Name = "configure_digital_channels", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Enable exactly the given digital channels and disable the rest. Enabling any digital channel powers the whole port; pass an empty list to disable all.")]
    public static Task<ConfigureDigitalResult> ConfigureDigitalChannels(
        DaqifiAgent agent,
        [Description("The deviceId to configure.")] string deviceId,
        [Description("Digital channel numbers to enable, e.g. [0,1,2]. Channels not listed are disabled.")] int[] enabledChannels,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.ConfigureDigitalChannelsAsync(deviceId, enabledChannels, cancellationToken));

    [McpServerTool(Name = "set_digital_direction", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Set a digital channel's direction. Rejected while PWM is enabled on the channel — call disable_pwm_output first.")]
    public static Task<DigitalPinResult> SetDigitalDirection(
        DaqifiAgent agent,
        [Description("The deviceId to configure.")] string deviceId,
        [Description("The digital channel number (e.g. 0-15 on Nyquist).")] int channel,
        [Description("The direction to put the channel in.")] WireDigitalDirection direction,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SetDigitalDirectionAsync(deviceId, channel, direction, cancellationToken));

    [McpServerTool(Name = "set_digital_output", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Drive a digital channel high or low, switching it to output if needed. Rejected while PWM is enabled on the channel — call disable_pwm_output first.")]
    public static Task<DigitalPinResult> SetDigitalOutput(
        DaqifiAgent agent,
        [Description("The deviceId to control.")] string deviceId,
        [Description("The digital channel number (e.g. 0-15 on Nyquist).")] int channel,
        [Description("true to drive the pin high, false to drive it low.")] bool high,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SetDigitalOutputAsync(deviceId, channel, high, cancellationToken));

    [McpServerTool(Name = "set_pwm_output", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Start PWM on a PWM-capable digital channel (Nyquist: 0, 3, 4, 5, 6, 7). Frequency is shared by all PWM channels; digital writes on the channel are rejected until disable_pwm_output.")]
    public static Task<PwmResult> SetPwmOutput(
        DaqifiAgent agent,
        [Description("The deviceId to control.")] string deviceId,
        [Description("The PWM-capable digital channel number.")] int channel,
        [Description("Duty cycle in whole percent, 1-100. To stop the output use disable_pwm_output, not duty 0.")] int dutyCyclePercent,
        [Description("Hz, device-wide: from the device's minimum (6 Hz; on firmware 3.9.0+ the unit's own, which can differ) to 50000. Lower is rejected, naming the minimum. 0 keeps the session frequency (default 1000).")] int frequencyHz = 0,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SetPwmOutputAsync(deviceId, channel, dutyCyclePercent, frequencyHz, cancellationToken));

    [McpServerTool(Name = "disable_pwm_output", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stop PWM on a digital channel. A pin set to output is then driven low (before firmware 3.10.0 only at the next write to it or the next streaming tick; until then it is high-impedance). Allowed on any digital channel (recovery for a half-armed firmware state); firmware rejection of an unarmed channel is not surfaced.")]
    public static Task<PwmResult> DisablePwmOutput(
        DaqifiAgent agent,
        [Description("The deviceId to control.")] string deviceId,
        [Description("The digital channel number to stop PWM on.")] int channel,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.DisablePwmOutputAsync(deviceId, channel, cancellationToken));

    [McpServerTool(Name = "list_analog_outputs", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("List analog output (DAC) channels with range, resolution, and the volts this server last wrote or read. An empty list means the device described none, and writes are refused; a null volts is untouched this session, not 0 V.")]
    public static AnalogOutputListing ListAnalogOutputs(
        DaqifiAgent agent,
        [Description("The deviceId to inspect.")] string deviceId)
        => Guard(() => agent.ListAnalogOutputs(deviceId));

    [McpServerTool(Name = "set_analog_output", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Drive an analog output (DAC) channel to a voltage. Nyquist 3 only — other boards are refused. Out-of-range voltages are rejected before send; latch=false stages instead. The latch is device-wide: latch=true also applies anything staged earlier on other channels.")]
    public static Task<AnalogOutputResult> SetAnalogOutput(
        DaqifiAgent agent,
        [Description("The deviceId to control.")] string deviceId,
        [Description("The analog output channel number, as list_analog_outputs reports it.")] int channel,
        [Description("The output voltage in volts. Must lie inside the channel's range (commonly 0-10 V).")] double volts,
        [Description("Apply the value now (default). Pass false to stage it without changing the pin; the next latch_analog_outputs applies it.")] bool latch = true,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SetAnalogOutputAsync(deviceId, channel, volts, latch, cancellationToken));

    [McpServerTool(Name = "latch_analog_outputs", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Apply every analog output voltage staged with set_analog_output latch=false. Harmless with nothing staged — the device re-applies what it already holds.")]
    public static Task<AnalogOutputLatchResult> LatchAnalogOutputs(
        DaqifiAgent agent,
        [Description("The deviceId to latch.")] string deviceId,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.LatchAnalogOutputsAsync(deviceId, cancellationToken));

    [McpServerTool(Name = "get_analog_output", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Ask the device what voltage a DAC channel was last told to drive — not a pin measurement. Refused while streaming.")]
    public static Task<AnalogOutputReading> GetAnalogOutput(
        DaqifiAgent agent,
        [Description("The deviceId to query.")] string deviceId,
        [Description("The analog output channel number.")] int channel,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.GetAnalogOutputAsync(deviceId, channel, cancellationToken));

    [McpServerTool(Name = "set_sample_rate", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Set the device sample rate in Hz for streaming and SD logging. Requests above the enabled-channel ceiling (or --max-sample-rate-hz) are rejected, not silently lowered. Refused while streaming or logging — call stop_sd_logging first.")]
    public static Task<SampleRateResult> SetSampleRate(
        DaqifiAgent agent,
        [Description("The deviceId to configure.")] string deviceId,
        [Description("Sample rate in Hz. The ceiling varies with the enabled analog channel count.")] int sampleRateHz,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SetSampleRateAsync(deviceId, sampleRateHz, cancellationToken));

    [McpServerTool(Name = "start_sd_logging", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Start on-device SD-card logging using the currently enabled channels and sample rate. Requires a USB/serial connection (the SD card and WiFi share a bus). Configure channels and sample rate first. The log ends when this server closes, so tell the user to keep the assistant app open.")]
    public static Task<StartLoggingResult> StartSdLogging(
        DaqifiAgent agent,
        [Description("The deviceId to log on.")] string deviceId,
        [Description("Optional log file name. If omitted, the name is log_<timestamp>. A name that is already on the card is refused.")] string? fileName = null,
        [Description("Log format (default protobuf).")] WireSdLogFormat format = WireSdLogFormat.Protobuf,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SdLogs.StartLoggingAsync(deviceId, fileName, format, cancellationToken));

    [McpServerTool(Name = "stop_sd_logging", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stop on-device SD-card logging on a device.")]
    public static Task<StopLoggingResult> StopSdLogging(
        DaqifiAgent agent,
        [Description("The deviceId to stop logging on.")] string deviceId,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SdLogs.StopLoggingAsync(deviceId, cancellationToken));

    [McpServerTool(Name = "list_sd_files", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("List the log files on the device's SD card. An empty list means an empty card; a device that fails to answer raises instead. A listed .mfst file is not a log: it is the manifest of a deleted recording, and blocks logging under that name until deleted. In --read-only, refused while the board is streaming or recording.")]
    public static Task<SdFileListing> ListSdFiles(
        DaqifiAgent agent,
        [Description("The deviceId to list files on.")] string deviceId,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SdLogs.ListSdFilesAsync(deviceId, cancellationToken));

    [McpServerTool(Name = "get_sd_storage", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Report free, used, and total space on the device's SD card. Refused while logging — call stop_sd_logging first. In --read-only, refused while the board is streaming or recording.")]
    public static Task<SdStorageReport> GetSdStorage(
        DaqifiAgent agent,
        [Description("The deviceId to inspect.")] string deviceId,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SdLogs.GetSdStorageAsync(deviceId, cancellationToken));

    [McpServerTool(Name = "download_sd_file", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Download an SD-card log file and by default parse it to CSV. Ask measure_capture, find_capture_events or test_capture about its analog channels with the captureId. Unless the device reports firmware 3.7.3 or later, retrieve before any live stream on the same connection — on older firmware streaming collapses the SD buffer (firmware #703) and later downloads come back empty. In --read-only, refused while the board is streaming or recording.")]
    public static Task<SdDownloadReport> DownloadSdFile(
        DaqifiAgent agent,
        [Description("The deviceId to download from.")] string deviceId,
        [Description("The file's path as list_sd_files reports it (its fileName also works when no other folder holds the same name). A name that is not on the card is rejected.")] string fileName,
        [Description("Also parse the download and write a CSV (default true). If the parse fails, the download still succeeds and csvError explains why.")] bool exportCsv = true,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SdLogs.DownloadSdFileAsync(deviceId, fileName, exportCsv, cancellationToken));

    [McpServerTool(Name = "delete_sd_file", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Permanently delete a file from the device's SD card, and its .mfst manifest with the last part of a recording. No undo — download first if the data matters. A name the card does not list is refused, naming the files that are there, so a success means that file was found and removed. Refused in --read-only mode and while logging.")]
    public static Task<SdDeleteResult> DeleteSdFile(
        DaqifiAgent agent,
        [Description("The deviceId to delete from.")] string deviceId,
        [Description("The file's path, exactly as list_sd_files reports it (its fileName also works when no other folder holds the same name). A name that is not on the card is rejected rather than reported as deleted.")] string fileName,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.SdLogs.DeleteSdFileAsync(deviceId, fileName, cancellationToken));

    [McpServerTool(Name = "read_channel_values", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read the latest value on every enabled channel (in its unit, or 0/1) with its sample timestamp. Enable channels first — none enabled is refused. Starts the stream if idle; a running stream is left running. Refused in --read-only. Silent channels come back null, not zero.")]
    public static Task<ChannelReadings> ReadChannelValues(
        DaqifiAgent agent,
        [Description("The deviceId to read.")] string deviceId,
        [Description("How long to wait for every enabled channel, in milliseconds (default 2000; clamped to 500..30000). Reached only when a channel stays silent.")] int timeoutMs = 2000,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.Captures.ReadChannelValuesAsync(deviceId, timeoutMs, cancellationToken));

    [McpServerTool(Name = "capture_samples", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Capture live data: statistics per channel over every sample, then rows (one per sample tick, columns AI0/DIO0). Judge level and noise from statistics, not the rows. Configure channels first. Ends at durationMs or maxRows, whichever first; for a long one use exportCsv or start_capture. Starts the stream if idle; holds the device exclusively. Refused in --read-only. Compare measuredRateHz (host clock) and deviceClockRateHz with sampleRateHz.")]
    public static Task<CaptureResult> CaptureSamples(
        DaqifiAgent agent,
        [Description("The deviceId to capture from.")] string deviceId,
        [Description("How long to capture, in milliseconds (default 1000; clamped to 250..60000).")] int durationMs = 1000,
        [Description("Most rows to return (default 500; clamped to 1..10000). A row is one sample tick across all enabled channels. Ignored with exportCsv.")] int maxRows = 500,
        [Description("Write the rows to a CSV file on this machine instead of returning them, and capture for all of durationMs (default false). Returns csvPath, captureId and sha256.")] bool exportCsv = false,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.Captures.CaptureSamplesAsync(deviceId, durationMs, maxRows, exportCsv, cancellationToken));

    [McpServerTool(Name = "start_capture", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Start a capture that goes on in the background, for up to 24 hours, and return its captureId. Every row goes to a CSV file on this machine. get_capture shows the statistics so far; stop_capture ends it and keeps the data. Until then other tools that need the device are refused: configure channels, labels and rate first. It also ends when this server does, or when less than 1 GB of disk is free. Refused in --read-only.")]
    public static Task<StoredCapture> StartCapture(
        DaqifiAgent agent,
        [Description("The deviceId to capture from.")] string deviceId,
        [Description("How long to capture, in milliseconds (clamped to 250..86400000).")] int durationMs,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.Captures.StartCaptureAsync(deviceId, durationMs, cancellationToken));

    [McpServerTool(Name = "stop_capture", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("End a capture that start_capture has running, and keep what it recorded. Returns the finished capture. Harmless on one that has ended.")]
    public static Task<StoredCapture> StopCapture(
        DaqifiAgent agent,
        [Description("The captureId that start_capture returned.")] string captureId,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.Captures.StopCaptureAsync(captureId, cancellationToken));

    [McpServerTool(Name = "get_capture", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Get a capture that goes to a file, by captureId: its state (running, complete, stopped or failed), settings, statistics (so far, while it runs, with the latest value of each channel), csvPath and sha256. file says whether the CSV still has that hash. Knows the captures of this server session only.")]
    public static Task<StoredCapture> GetCapture(
        DaqifiAgent agent,
        [Description("The captureId from start_capture, from capture_samples with exportCsv, or from download_sd_file.")] string captureId,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.Captures.GetCaptureAsync(captureId, cancellationToken));

    [McpServerTool(Name = "measure_capture", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Figures of a window of a stored capture: minimum and maximum with their times, mean and standard deviation per channel. slices divides the window into equal parts, which shows a trend or a waveform without the rows. Times are milliseconds from the first row, by the device's clock. A largestGapMs far above one sample period means missing rows.")]
    public static Task<CaptureMeasurement> MeasureCapture(
        DaqifiAgent agent,
        [Description("The captureId from start_capture, from capture_samples with exportCsv, or from download_sd_file.")] string captureId,
        [Description("Columns to measure, e.g. ['AI0','DIO3']. Omit for all of them.")] string[]? columns = null,
        [Description("Start of the window in milliseconds from the first row (default 0).")] double startMs = 0,
        [Description("End of the window in milliseconds. Omit for the end of the capture.")] double? endMs = null,
        [Description("Equal parts to divide the window into (default 1; clamped to 1..100).")] int slices = 1,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.Captures.MeasureCaptureAsync(captureId, columns, startMs, endMs, slices, cancellationToken));

    [McpServerTool(Name = "find_capture_events", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Find where a channel of a stored capture was above or below a threshold: how often, when, how long, and how far. Every sample is checked. The answer repeats the threshold and the window. Times are milliseconds from the first row, by the device's clock. cutOff means the event touches an end of the window; an event inside a gap (largestGapMs) is not seen.")]
    public static Task<CaptureEvents> FindCaptureEvents(
        DaqifiAgent agent,
        [Description("The captureId from start_capture, from capture_samples with exportCsv, or from download_sd_file.")] string captureId,
        [Description("The column to search, e.g. 'AI0' or 'DIO3'.")] string column,
        [Description("Which side of the threshold is an event.")] WireThresholdSide side,
        [Description("The threshold, in the column's unit. For a digital column use 0.5.")] double threshold,
        [Description("Leave out events shorter than this many milliseconds (default 0).")] double minDurationMs = 0,
        [Description("Count events this many milliseconds apart or closer as one (default 0), so noise at the threshold is not many events.")] double mergeGapMs = 0,
        [Description("Start of the window in milliseconds from the first row (default 0).")] double startMs = 0,
        [Description("End of the window in milliseconds. Omit for the end of the capture.")] double? endMs = null,
        [Description("Events to pass over before listing, to read on in a long list (default 0).")] int skip = 0,
        [Description("Most events to list (default 20; clamped to 1..100). All of them are counted.")] int maxEvents = 20,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.Captures.FindCaptureEventsAsync(
            captureId, column, side, threshold, minDurationMs, mergeGapMs, startMs, endMs, skip, maxEvents, cancellationToken));

    [McpServerTool(Name = "test_capture", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Check a stored capture against limits and write a report with plots (HTML, prints to PDF). verdict is pass, fail, or incomplete when not all of it could be checked, which is no pass. One sample past a limit fails, unless the limit is about another figure. Use the limits the user gave, set before you saw the data. Give the user the verdict, the warnings and reportPath.")]
    public static Task<CaptureTestResult> TestCapture(
        DaqifiAgent agent,
        [Description("The captureId from start_capture, from capture_samples or drive_and_capture with exportCsv, or from download_sd_file.")] string captureId,
        [Description("The name of the test, which is the title of the report.")] string name,
        [Description("The limits, 1 to 50. A channel can have several, e.g. one for its level and one for its noise.")] CaptureLimit[] limits,
        [Description("What the report says about how the test was done: what was tested, the wiring, what was driven.")] string? conditions = null,
        [Description("Name the device in the report (default false). Its deviceId has the serial number, and a report is often sent to others.")] bool withDeviceId = false,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.Captures.TestCaptureAsync(captureId, name, limits, conditions, withDeviceId, cancellationToken));

    [McpServerTool(Name = "drive_and_capture", ReadOnly = false, Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("capture_samples with a digital edge inside it, to record what an output does to an input. Sets the pin to the opposite level, starts capturing, drives it to `high` after delayMs, and with pulseWidthMs returns it. Needs an analog channel enabled. Also enable the driven channel: its DIO column is where the edge is; edgeIssuedAtMs is only when this host issued the command. Refused while PWM runs on the pin.")]
    public static Task<DriveAndCaptureResult> DriveAndCapture(
        DaqifiAgent agent,
        [Description("The deviceId to drive and capture from.")] string deviceId,
        [Description("The digital channel to drive (e.g. 0-15 on Nyquist). Switched to output if needed.")] int channel,
        [Description("The level the edge drives the pin to: true for high. The pin is put at the opposite level before the capture starts.")] bool high,
        [Description("Baseline to record before the edge, in milliseconds from the first sample (default 200; clamped to 0..durationMs).")] int delayMs = 200,
        [Description("Return the pin to its baseline this many milliseconds after the edge (clamped to what is left of the capture). 0, the default, leaves it at the new level.")] int pulseWidthMs = 0,
        [Description("How long to capture, in milliseconds (default 1000; clamped to 250..60000). Stream start-up, about 100 ms, comes out of it.")] int durationMs = 1000,
        [Description("Most rows to return (default 500; clamped to 1..10000). Budget for delayMs at your sample rate, or the capture ends before the edge.")] int maxRows = 500,
        [Description("Write the rows to a CSV on this machine and return csvPath and a captureId instead of them (default false). maxRows is then ignored.")] bool exportCsv = false,
        CancellationToken cancellationToken = default)
        => GuardAsync(() => agent.Captures.DriveAndCaptureAsync(deviceId, channel, high, delayMs, pulseWidthMs, durationMs, maxRows, cancellationToken, exportCsv));

    // Surface real exception messages (validation + Core errors) to the agent rather than a
    // generic "An error occurred". Cancellation is allowed to propagate untouched.
    private static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (McpException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private static async Task<T> GuardAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (McpException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new McpException(LocalNetworkAccess.Describe(ex), ex);
        }
    }
}
