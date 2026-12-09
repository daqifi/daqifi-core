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
/// when the command for it went out to the device, and the state it changed to.
/// </summary>
/// <remarks>
/// The new state is captured when the change is recorded, in the one property that matches
/// <see cref="Change"/>; the others are <see langword="null"/>. Read it from here rather than
/// from <see cref="Channel"/>: by the time a subscriber runs, a later command (one an earlier
/// subscriber sent, say) can have changed the channel again, and that change is raised after this
/// one.
/// </remarks>
public sealed class ChannelStateChangedEventArgs : EventArgs
{
    private ChannelStateChangedEventArgs(ChannelStateChange change, IChannel? channel)
    {
        Change = change;
        Channel = channel;
    }

    /// <summary>Gets which piece of state changed.</summary>
    public ChannelStateChange Change { get; }

    /// <summary>
    /// Gets the channel whose state changed; <see langword="null"/> for
    /// <see cref="ChannelStateChange.PwmFrequency"/>, which belongs to the device and not to one
    /// channel.
    /// </summary>
    public IChannel? Channel { get; }

    /// <summary>Gets whether the channel is now enabled, for <see cref="ChannelStateChange.Enabled"/>.</summary>
    public bool? IsEnabled { get; private init; }

    /// <summary>Gets the pin's new direction, for <see cref="ChannelStateChange.Direction"/>.</summary>
    public ChannelDirection? Direction { get; private init; }

    /// <summary>Gets whether PWM now drives the pin, for <see cref="ChannelStateChange.PwmEnabled"/>.</summary>
    public bool? IsPwmEnabled { get; private init; }

    /// <summary>Gets the pin's new PWM duty cycle in percent, for <see cref="ChannelStateChange.PwmDutyCycle"/>.</summary>
    public int? PwmDutyCyclePercent { get; private init; }

    /// <summary>Gets the device's new PWM frequency in hertz, for <see cref="ChannelStateChange.PwmFrequency"/>.</summary>
    public int? PwmFrequencyHz { get; private init; }

    /// <summary>A channel was enabled or disabled.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="isEnabled">Whether it is now enabled.</param>
    /// <exception cref="ArgumentNullException"><paramref name="channel"/> is <see langword="null"/>.</exception>
    public static ChannelStateChangedEventArgs ForEnabled(IChannel channel, bool isEnabled)
        => new(ChannelStateChange.Enabled, channel ?? throw new ArgumentNullException(nameof(channel)))
        {
            IsEnabled = isEnabled,
        };

    /// <summary>A digital pin's direction changed.</summary>
    /// <param name="channel">The pin.</param>
    /// <param name="direction">Its new direction.</param>
    /// <exception cref="ArgumentNullException"><paramref name="channel"/> is <see langword="null"/>.</exception>
    public static ChannelStateChangedEventArgs ForDirection(IDigitalChannel channel, ChannelDirection direction)
        => new(ChannelStateChange.Direction, channel ?? throw new ArgumentNullException(nameof(channel)))
        {
            Direction = direction,
        };

    /// <summary>PWM was enabled or disabled on a digital pin.</summary>
    /// <param name="channel">The pin.</param>
    /// <param name="isPwmEnabled">Whether PWM now drives it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="channel"/> is <see langword="null"/>.</exception>
    public static ChannelStateChangedEventArgs ForPwmEnabled(IDigitalChannel channel, bool isPwmEnabled)
        => new(ChannelStateChange.PwmEnabled, channel ?? throw new ArgumentNullException(nameof(channel)))
        {
            IsPwmEnabled = isPwmEnabled,
        };

    /// <summary>A digital pin's PWM duty cycle changed.</summary>
    /// <param name="channel">The pin.</param>
    /// <param name="percent">Its new duty cycle in percent.</param>
    /// <exception cref="ArgumentNullException"><paramref name="channel"/> is <see langword="null"/>.</exception>
    public static ChannelStateChangedEventArgs ForPwmDutyCycle(IDigitalChannel channel, int percent)
        => new(ChannelStateChange.PwmDutyCycle, channel ?? throw new ArgumentNullException(nameof(channel)))
        {
            PwmDutyCyclePercent = percent,
        };

    /// <summary>The device's PWM frequency changed.</summary>
    /// <param name="frequencyHz">The new frequency in hertz.</param>
    public static ChannelStateChangedEventArgs ForPwmFrequency(int frequencyHz)
        => new(ChannelStateChange.PwmFrequency, channel: null)
        {
            PwmFrequencyHz = frequencyHz,
        };
}
