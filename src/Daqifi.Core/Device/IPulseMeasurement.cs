using Daqifi.Core.Channel;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device;

/// <summary>
/// Counts pulses on a digital terminal, and measures the frequency, period, pulse width and duty cycle
/// of a signal there. The board does both in hardware.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="DaqifiStreamingDevice"/> implements it, so every device <see cref="DaqifiDeviceFactory"/>
/// connects does. It needs firmware v3.8.0 or newer (<see cref="DeviceFeature.PulseMeasurement"/>).
/// </para>
/// <para>
/// <b>Terminals.</b> Current boards count on DIO 0, 3, 11 and 12, with two counters: DIO 0 and 11 share
/// one, and DIO 3 and 12 share the other. They measure on DIO 0, 2 to 7, 11, 12, 14 and 15. Core does
/// not check the terminal itself, because a later firmware can add some. The board refuses the others.
/// </para>
/// <para>
/// A terminal is an input while it counts or is measured, whatever <see cref="IChannel.Direction"/>
/// says, and gets its earlier state back afterwards. The board refuses a terminal that runs PWM.
/// </para>
/// <para>
/// <b>Not during a stream or an SD log of this connection:</b> each call reads a text reply, which would
/// stop the decoding of the stream, so it throws <see cref="InvalidOperationException"/> and sends
/// nothing. A counter goes on counting meanwhile, and can be read after the stop.
/// </para>
/// </remarks>
public interface IPulseMeasurement
{
    /// <summary>
    /// Starts counting the pulses on a terminal, from 0.
    /// </summary>
    /// <remarks>
    /// A counter that already runs on this terminal goes on, and keeps its count. Call
    /// <see cref="ResetPulseCountAsync"/> to begin again at 0. The counter belongs to the board: it runs
    /// until <see cref="StopPulseCounterAsync"/> or a restart of the board, also after a disconnect.
    /// </remarks>
    /// <param name="channel">The terminal, one of this device's channels.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes once the board has confirmed the command.</returns>
    /// <exception cref="ArgumentException">Thrown when the channel does not belong to this device.</exception>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">Thrown when the firmware is older than v3.8.0, or does not know the command.</exception>
    /// <exception cref="InvalidOperationException">Thrown when this connection streams or logs to the SD card.</exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the board refused, for example because the terminal cannot count or its counter is in
    /// use on the other terminal, or when it did not confirm the command.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when the call is cancelled.</exception>
    Task StartPulseCounterAsync(IDigitalChannel channel, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops counting on a terminal. The count is lost, so read it first. Does nothing when no counter runs.
    /// </summary>
    /// <inheritdoc cref="StartPulseCounterAsync" path="/param|/returns|/exception"/>
    Task StopPulseCounterAsync(IDigitalChannel channel, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the count of a terminal back to 0. The counter goes on. The board refuses it when no counter runs.
    /// </summary>
    /// <inheritdoc cref="StartPulseCounterAsync" path="/param|/returns|/exception"/>
    Task ResetPulseCountAsync(IDigitalChannel channel, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads how many pulses a terminal has counted since its counter started or was last reset.
    /// </summary>
    /// <returns>
    /// The count, or <c>null</c> when no counter runs on this terminal. That is also the answer after a
    /// restart of the board, which ends its counters.
    /// </returns>
    /// <inheritdoc cref="StartPulseCounterAsync" path="/param|/exception"/>
    Task<long?> GetPulseCountAsync(IDigitalChannel channel, CancellationToken cancellationToken = default);

    /// <summary>
    /// Measures the frequency of the signal on a terminal, in hertz, as an average over up to 14 periods.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The range is about 0.4 Hz to 100 kHz. The board waits for a signal, up to 7.5 seconds by default,
    /// and then refuses: it never answers 0 for a terminal without a signal.
    /// </para>
    /// <para>
    /// The board cannot stop a measurement that has begun. A cancellation after that is reported once the
    /// board has answered, so that the late answer is not taken for the reply to the next command. No other
    /// operation of the device runs meanwhile. A disconnect ends it at once, with a
    /// <see cref="DeviceNotConnectedException"/>.
    /// </para>
    /// </remarks>
    /// <param name="channel">The terminal, one of this device's channels.</param>
    /// <param name="gate">
    /// How long the board collects periods, 1 ms to 60 s; <c>null</c> for the board's default, 100 ms. A
    /// longer gate averages more periods of a slow signal, and above 1.67 s it also makes the wait for a
    /// signal longer, to 4.5 times the gate. A gate of 7 s reaches about 0.3 Hz.
    /// </param>
    /// <param name="cancellationToken">Cancels the call until the measurement begins; see the remarks.</param>
    /// <returns>The frequency in hertz.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="gate"/> is out of range.</exception>
    /// <exception cref="ArgumentException">Thrown when the channel does not belong to this device.</exception>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">Thrown when the firmware is older than v3.8.0, or does not know the command.</exception>
    /// <exception cref="InvalidOperationException">Thrown when this connection streams or logs to the SD card.</exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the board refused, mostly because there is no signal or it is too slow or too fast, or
    /// when its answer could not be read.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when the call is cancelled.</exception>
    Task<double> MeasureFrequencyHzAsync(
        IDigitalChannel channel, TimeSpan? gate = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Measures the time from one rising edge to the next, in microseconds, as an average over up to 14 periods.
    /// </summary>
    /// <remarks>
    /// As <see cref="MeasureFrequencyHzAsync"/>, for the wait for a signal and for a cancellation.
    /// </remarks>
    /// <param name="channel">The terminal, one of this device's channels.</param>
    /// <param name="cancellationToken">Cancels the call until the measurement begins.</param>
    /// <returns>The period in microseconds.</returns>
    /// <inheritdoc cref="MeasureFrequencyHzAsync" path="/exception[not(@cref='T:System.ArgumentOutOfRangeException')]"/>
    Task<double> MeasurePeriodMicrosecondsAsync(IDigitalChannel channel, CancellationToken cancellationToken = default);

    /// <summary>
    /// Measures how long the signal stays high, or low, in microseconds, as an average over the pulses captured.
    /// </summary>
    /// <remarks>
    /// As <see cref="MeasureFrequencyHzAsync"/>, for the wait for a signal and for a cancellation.
    /// </remarks>
    /// <param name="channel">The terminal, one of this device's channels.</param>
    /// <param name="high"><c>true</c> for the high part of the signal, <c>false</c> for the low part.</param>
    /// <param name="cancellationToken">Cancels the call until the measurement begins.</param>
    /// <returns>The pulse width in microseconds.</returns>
    /// <inheritdoc cref="MeasureFrequencyHzAsync" path="/exception[not(@cref='T:System.ArgumentOutOfRangeException')]"/>
    Task<double> MeasurePulseWidthMicrosecondsAsync(
        IDigitalChannel channel, bool high = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Measures how much of the time the signal is high, in percent.
    /// </summary>
    /// <remarks>
    /// As <see cref="MeasureFrequencyHzAsync"/>, for the wait for a signal and for a cancellation. A signal
    /// that is always high or always low has no edges, so the board refuses it.
    /// </remarks>
    /// <param name="channel">The terminal, one of this device's channels.</param>
    /// <param name="cancellationToken">Cancels the call until the measurement begins.</param>
    /// <returns>The duty cycle in percent, between 0 and 100.</returns>
    /// <inheritdoc cref="MeasureFrequencyHzAsync" path="/exception[not(@cref='T:System.ArgumentOutOfRangeException')]"/>
    Task<double> MeasureDutyCyclePercentAsync(IDigitalChannel channel, CancellationToken cancellationToken = default);
}
