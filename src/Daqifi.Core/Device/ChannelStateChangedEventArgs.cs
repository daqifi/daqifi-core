using Daqifi.Core.Channel;
using System;

namespace Daqifi.Core.Device;

/// <summary>
/// The piece of channel state that a <see cref="DaqifiStreamingDevice.ChannelStateChanged"/> event
/// reports a change of.
/// </summary>
public enum ChannelStateChange
{
    /// <summary>Whether the channel is enabled: <see cref="IChannel.IsEnabled"/>.</summary>
    Enabled,

    /// <summary>The direction of a digital pin: <see cref="IChannel.Direction"/>.</summary>
    Direction,

    /// <summary>Whether PWM drives a digital pin: <see cref="IDigitalChannel.IsPwmEnabled"/>.</summary>
    PwmEnabled,

    /// <summary>The PWM duty cycle of a digital pin: <see cref="IDigitalChannel.PwmDutyCyclePercent"/>.</summary>
    PwmDutyCycle,

    /// <summary>
    /// The PWM frequency, which one timer applies to every PWM pin:
    /// <see cref="IStreamingDevice.PwmFrequencyHz"/>.
    /// </summary>
    PwmFrequency,
}

/// <summary>
/// Carries one change to the channel state that <see cref="DaqifiStreamingDevice"/> records, made
/// when the command for it went out to the device.
/// </summary>
public sealed class ChannelStateChangedEventArgs : EventArgs
{
    /// <summary>Gets which piece of state changed.</summary>
    public ChannelStateChange Change { get; }

    /// <summary>
    /// Gets the channel whose state changed, which reads the new state; <see langword="null"/> for
    /// <see cref="ChannelStateChange.PwmFrequency"/>, which belongs to the device and not to one
    /// channel (read <see cref="IStreamingDevice.PwmFrequencyHz"/>).
    /// </summary>
    public IChannel? Channel { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelStateChangedEventArgs"/> class.
    /// </summary>
    /// <param name="change">Which piece of state changed.</param>
    /// <param name="channel">
    /// The channel whose state changed; <see langword="null"/> for
    /// <see cref="ChannelStateChange.PwmFrequency"/>.
    /// </param>
    public ChannelStateChangedEventArgs(ChannelStateChange change, IChannel? channel)
    {
        Change = change;
        Channel = channel;
    }
}
