using System.Collections.Concurrent;
using Daqifi.Core.Channel;
using Daqifi.Core.Device;

namespace Daqifi.Mcp;

/// <summary>
/// The connected boards, and whether a tool may use one now: a board has to be connected, no background
/// capture may hold it, and <c>--read-only</c> allows no change. Also finds the channels a tool names.
/// </summary>
internal sealed class BoardAccess(ServerOptions options)
{
    /// <summary>The connected boards, by device id.</summary>
    internal DaqifiDeviceRegistry Registry { get; } = new();

    /// <summary>The capture that <c>start_capture</c> has running on each device, by device id.</summary>
    internal ConcurrentDictionary<string, BackgroundCapture> Running { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether the server runs with <c>--read-only</c>.</summary>
    internal bool IsReadOnly => options.ReadOnly;

    /// <summary>
    /// Computes the effective sample-rate ceiling for <paramref name="streaming"/> right now: the
    /// device's own cap for its currently enabled channels
    /// (<see cref="IStreamingDevice.CurrentMaximumSampleRateHz"/>, kept current by
    /// <see cref="DaqifiAgent.RefreshCapabilityDocumentAsync"/> after analog channel configuration),
    /// lowered further by <c>--max-sample-rate-hz</c> if one was configured. Shared by
    /// <see cref="DaqifiAgent.SetSampleRateAsync"/> (to validate a request) and
    /// <see cref="DaqifiAgent.ConfigureAnalogChannelsAsync"/> (to re-validate the rate that is already live
    /// once the analog channel set — and therefore the cap — changes underneath it).
    /// </summary>
    /// <remarks>
    /// The device half of this arithmetic lives in Core (<see cref="SampleRateCap"/>) so every
    /// consumer of the library gets it, not only this server (#481). What stays here is the one
    /// part that is genuinely the server's: its own operator-configured clamp. Zero is a real
    /// answer (no channels enabled) and passes through unfloored.
    /// </remarks>
    internal int SampleRateCapHz(IStreamingDevice streaming) =>
        ApplyServerRateClamp(streaming.CurrentMaximumSampleRateHz, options.MaxSampleRateHz);

    /// <summary>
    /// Lowers a device's own cap to the operator's <c>--max-sample-rate-hz</c> when one is
    /// configured and is the stricter of the two. The whole of what this server still decides
    /// about sample rate; everything else is Core's (#481).
    /// </summary>
    /// <param name="deviceCapHz">The device's cap, from <see cref="IStreamingDevice.CurrentMaximumSampleRateHz"/>.</param>
    /// <param name="maxSampleRateHzOption">The server's <c>--max-sample-rate-hz</c>, or <c>null</c>.</param>
    /// <returns>The effective cap in Hz.</returns>
    internal static int ApplyServerRateClamp(int deviceCapHz, int? maxSampleRateHzOption) =>
        maxSampleRateHzOption.HasValue ? Math.Min(maxSampleRateHzOption.Value, deviceCapHz) : deviceCapHz;

    /// <summary>
    /// A connected device that no background capture holds. Refused here rather than left to queue
    /// for the device: that capture can have hours to go.
    /// </summary>
    internal DaqifiStreamingDevice Require(string deviceId)
    {
        var device = RequireConnected(deviceId);
        return Running.TryGetValue(deviceId, out var running) ? throw Busy(running, deviceId) : device;
    }

    /// <summary>A connected device, for a call that only reads what this server knows of it.</summary>
    internal DaqifiStreamingDevice RequireConnected(string deviceId)
    {
        if (!Registry.TryGet(deviceId, out var registration))
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' is not connected. Call connect_device first.");
        }
        if (!registration!.Device.IsConnected)
        {
            // Evict by reference so only the exact stale instance we inspected is removed: a
            // concurrent reconnect may already have replaced it with a live one under the same id.
            Registry.Remove(registration.Device);
            throw new InvalidOperationException($"Device '{deviceId}' is no longer connected.");
        }
        return registration.Device;
    }

    internal void RequireControl()
    {
        if (options.ReadOnly)
        {
            throw new InvalidOperationException(
                "Server is running in --read-only mode; configuration and logging are disabled.");
        }
    }

    internal static InvalidOperationException Busy(BackgroundCapture? running, string deviceId) => new(
        $"Capture '{running?.Id}' is running on '{deviceId}' and holds the device until it ends. "
        + "Call stop_capture to end it now and keep its data; get_capture shows what it has so far.");

    /// <summary>Lock-protected channel snapshot so callers never fold the live view while the consumer thread repopulates it.</summary>
    internal static IReadOnlyList<IChannel> Snapshot(IStreamingDevice device) => device.GetChannelsSnapshot();

    internal static IReadOnlyList<int> EnabledAnalog(IStreamingDevice device) => Snapshot(device)
        .Where(c => c.Type == ChannelType.Analog && c.IsEnabled)
        .Select(c => c.ChannelNumber)
        .OrderBy(n => n)
        .ToList();

    internal static IDigitalChannel RequireDigitalChannel(IStreamingDevice device, int channelNumber)
    {
        var digital = Snapshot(device).OfType<IDigitalChannel>().ToList();
        var match = digital.FirstOrDefault(c => c.ChannelNumber == channelNumber);
        if (match is null)
        {
            throw new InvalidOperationException(
                $"Unknown digital channel {channelNumber}. This device has digital channels: " +
                $"{string.Join(", ", digital.Select(c => c.ChannelNumber).OrderBy(n => n))}.");
        }
        return match;
    }

    /// <summary>
    /// Fails fast with MCP-actionable guidance when PWM is enabled on <paramref name="channel"/>,
    /// rather than letting the call reach Core and surface its SDK-oriented
    /// <see cref="InvalidOperationException"/> message (which points at <c>SetPwmEnabled</c>, a
    /// method MCP callers have no tool for) — see #449. The check is the channel's
    /// <see cref="IDigitalChannel.Mode"/>, the same one Core makes (#945); only the wording of
    /// the refusal is this server's own.
    /// </summary>
    internal static void RequirePwmDisabled(IDigitalChannel channel)
    {
        if (channel.Mode == DigitalPinMode.Pwm)
        {
            throw new InvalidOperationException(
                $"Channel {channel.ChannelNumber} has PWM enabled; the firmware ignores digital direction/state " +
                "commands while PWM is running. Call disable_pwm_output on this channel first.");
        }
    }

    /// <summary>
    /// Value, then direction — the order every digital write here uses. The firmware stores a value
    /// for a pin that is an input, and drives the stored value when the pin becomes an output, so the
    /// other order would first drive the level the pin had before. Call it inside the device's
    /// exclusive section, after <see cref="RequirePwmDisabled"/>.
    /// </summary>
    internal static void DriveDigitalOutput(IStreamingDevice streaming, IDigitalChannel channel, bool high)
    {
        streaming.SetDioValue(channel, high);

        if (channel.Direction != ChannelDirection.Output)
        {
            streaming.SetDioDirection(channel, ChannelDirection.Output);
        }
    }

    /// <summary>
    /// The serial number, or <c>null</c> when the device did not report one. Core renders the
    /// protobuf field as it is, so a status message that left it out reads as <c>"0"</c>.
    /// </summary>
    internal static string? KnownSerialNumber(string? serialNumber) =>
        serialNumber?.Trim() is { Length: > 0 } serial && serial != "0" ? serial : null;
}
