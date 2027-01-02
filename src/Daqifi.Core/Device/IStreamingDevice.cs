using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Channel;
using Daqifi.Core.Device.Capabilities;

namespace Daqifi.Core.Device;

/// <summary>
/// Represents a device that supports data streaming.
/// </summary>
/// <remarks>
/// <para>
/// The synchronous commands here are fire-and-forget: each sends and returns, and parses no reply.
/// An <c>...Async</c> member of this interface means one thing: its task completes once the device
/// has confirmed the command, and fails with <see cref="DeviceCommandFailedException"/> when the
/// device refuses it or does not confirm it. What counts as confirmation is stated on each member. The
/// reads (<see cref="RefreshDeviceStatusAsync"/>, <see cref="ReadCapabilityDocumentAsync"/>,
/// <see cref="GetAnalogOutputAsync"/>) complete with what the device reported.
/// </para>
/// <para>
/// Extends <see cref="IConfirmingDeviceAdministration"/>, so the calibration commands, which exist
/// only in confirming form, are available directly on this interface with no cast needed.
/// </para>
/// </remarks>
public interface IStreamingDevice : IDevice, IConfirmingDeviceAdministration
{
    /// <summary>
    /// Gets a snapshot of the device metadata: part number, firmware version, capabilities, etc.
    /// The snapshot never changes; read this property again for the latest one.
    /// </summary>
    DeviceMetadata Metadata { get; }

    /// <summary>
    /// Asks the device for a status message and waits for it, so that <see cref="Metadata"/>,
    /// including <see cref="DeviceMetadata.Health"/>, is current when this completes.
    /// </summary>
    /// <remarks>
    /// The device sends a status message only when asked, so without this call the health
    /// values stay as they were at initialization.
    /// </remarks>
    /// <param name="timeout">How long to wait, in total. Defaults to 5 seconds when omitted.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>A task that completes once a status message has been received and applied.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive.</exception>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="TimeoutException">Thrown when no status message arrives in time.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    Task RefreshDeviceStatusAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the device's capability document and applies it to <see cref="Metadata"/>.
    /// </summary>
    /// <remarks>
    /// Best-effort: a device that does not support the document
    /// (<see cref="DeviceFeature.CapabilityDocument"/>), does not answer, or answers with one that
    /// cannot be trusted keeps the capabilities it already had. Read it again when a fresh
    /// <see cref="CapabilityStreaming.CurrentMaximumSampleRateHz"/> is needed: the device computes that
    /// from the channels enabled at the moment of the read. This runs a text-mode exchange, so do
    /// not call it while streaming.
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe while reading.</param>
    /// <returns>
    /// The document, already applied to <see cref="Metadata"/>; or <c>null</c> when the device did
    /// not supply a usable one.
    /// </returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is canceled.</exception>
    Task<CapabilityDocument?> ReadCapabilityDocumentAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the collection of channels populated from device status messages. Every
    /// enable/disable/DIO/PWM method below documents that the channel it is given "must belong
    /// to this device's <c>Channels</c> collection" — this member is what makes that
    /// requirement satisfiable from an <see cref="IStreamingDevice"/> reference alone, with no
    /// cast to the concrete device type (#333).
    /// </summary>
    /// <remarks>
    /// This is a live view over the backing collection; callers that fold over channels off the
    /// consumer thread should prefer <see cref="GetChannelsSnapshot"/> instead, for the same
    /// reason documented there.
    /// </remarks>
    IReadOnlyList<IChannel> Channels { get; }

    /// <summary>
    /// Returns a point-in-time snapshot of the channel collection, safe to enumerate even when
    /// a status message repopulates the collection concurrently on the consumer thread.
    /// </summary>
    /// <returns>A lock-protected copy of the current channel collection.</returns>
    IReadOnlyList<IChannel> GetChannelsSnapshot();

    /// <summary>
    /// Occurs when channels have been populated from a device status message.
    /// </summary>
    event EventHandler<ChannelsPopulatedEventArgs>? ChannelsPopulated;

    /// <summary>
    /// Gets or sets the streaming frequency in Hz.
    /// </summary>
    int SampleRateHz { get; set; }

    /// <summary>
    /// Gets the highest streaming frequency in Hz this device can actually sustain with the
    /// channels it has enabled right now — which is lower, usually far lower, than the absolute
    /// ceiling <see cref="SampleRateHz"/> validates against.
    /// </summary>
    /// <remarks>
    /// Zero is a real answer: it means no analog input is enabled, so there is no sampling
    /// cadence to set a rate for. A digital-only selection reads zero too — digital pins are
    /// captured on the analog sample tick rather than driving one of their own, and the device
    /// reports zero for that selection itself. The exception is a device that has stated
    /// nothing about how its channel set affects the rate, which reports the board ceiling
    /// whatever is enabled; see <see cref="SampleRateCap"/> for that case, for where the figure
    /// comes from, and for how fresh it is.
    /// </remarks>
    int CurrentMaximumSampleRateHz => SampleRateCap.ComputeForDevice(this);

    /// <summary>
    /// Gets a value indicating whether the device is currently streaming data.
    /// </summary>
    bool IsStreaming { get; }

    /// <summary>
    /// Starts streaming data from the device, at no more than
    /// <see cref="CurrentMaximumSampleRateHz"/>.
    /// </summary>
    /// <remarks>
    /// A rate above what the enabled channels sustain is lowered to the cap rather than sent.
    /// The device would otherwise answer the start with SCPI <c>-222</c> and stream nothing,
    /// which a caller cannot tell apart from a quiet signal (issue #899). Read
    /// <see cref="SampleRateHz"/> afterwards for the rate the stream is running at.
    /// <para>
    /// This does not ask whether another client streams on the device, and can take that stream over.
    /// Prefer <see cref="StartStreamingAsync"/>, which asks first.
    /// </para>
    /// </remarks>
    void StartStreaming();

    /// <summary>
    /// Starts streaming, and completes once the device has confirmed that it is streaming.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Confirmed means one of two things: a stream frame arrived after this was called, or, when
    /// none arrived in the first few sample periods, the device was asked and answered that it is
    /// streaming. Use
    /// <see cref="StartStreaming"/> to send the command without waiting for either.
    /// </para>
    /// <para>
    /// When a stream is already running no start is sent; the running stream is confirmed the
    /// same way.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">
    /// A cancellation token to observe. Cancelling after the command was sent abandons the
    /// confirmation, not the stream.
    /// </param>
    /// <returns>A task that completes once the device has confirmed the stream.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the device refused the start, reports that it is not streaming, or did not answer, or
    /// when the start was dropped before it could be sent.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when the operation is cancelled, or another caller stops the stream before it is confirmed.
    /// </exception>
    Task StartStreamingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops streaming data from the device.
    /// </summary>
    /// <remarks>
    /// Does nothing when <see cref="IsStreaming"/> is <c>false</c>.
    /// </remarks>
    void StopStreaming();

    /// <summary>
    /// Stops streaming, and completes once the device has confirmed that it is not streaming.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Confirmed means the device was asked, after the stop, whether it is streaming and answered
    /// that it is not. The stop is sent whether or not <see cref="IsStreaming"/> is set, so this
    /// also ends a stream this object did not start, and can be called again after a failure. Use
    /// <see cref="StopStreaming"/> to send the command without waiting.
    /// </para>
    /// <para>
    /// The device answers only after it has closed an SD log the stop ended, or after its own
    /// limit for that, so ending a log can take several seconds. A confirmed stop means sampling
    /// has ended; it does not mean the log file reached the card intact.
    /// </para>
    /// <para>
    /// It waits its turn behind another operation that has exclusive use of the device.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">
    /// A cancellation token to observe. Cancelling after the command was sent abandons the
    /// confirmation, not the stop.
    /// </param>
    /// <returns>A task that completes once the device has confirmed the stop.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the device reports that it is still streaming, or did not answer.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when the operation is cancelled, or another caller starts the stream again before the stop
    /// is confirmed.
    /// </exception>
    Task StopStreamingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enables a single channel and reconfigures the device accordingly.
    /// </summary>
    /// <param name="channel">The channel to enable. Must belong to this device's <c>Channels</c> collection.</param>
    /// <remarks>
    /// For analog channels the device-level ADC enable bitmask is recomputed over all enabled
    /// analog channels and sent to the device. For digital channels the global DIO enable state
    /// is updated. The channel's <see cref="IChannel.IsEnabled"/> flag is <c>true</c> once the command
    /// has gone out.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The device is streaming or logging to the SD card. The firmware refuses channel changes
    /// then, so nothing is sent or recorded; stop streaming first.
    /// </exception>
    void EnableChannel(IChannel channel);

    /// <summary>
    /// Enables multiple channels in a single operation, sending at most one command per channel type.
    /// </summary>
    /// <param name="channels">The channels to enable. Each must belong to this device's <c>Channels</c> collection.</param>
    /// <remarks>
    /// Each channel's <see cref="IChannel.IsEnabled"/> flag is set to <c>true</c>. The device then
    /// receives at most one command per affected channel type: the recomputed ADC enable bitmask for
    /// analog channels and the global DIO enable for digital channels. The input is enumerated once.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The device is streaming or logging to the SD card. The firmware refuses channel changes
    /// then, so nothing is sent or recorded; stop streaming first.
    /// </exception>
    void EnableChannels(IEnumerable<IChannel> channels);

    /// <summary>
    /// Disables a single channel and reconfigures the device accordingly.
    /// </summary>
    /// <param name="channel">The channel to disable. Must belong to this device's <c>Channels</c> collection.</param>
    /// <remarks>
    /// Sets the channel's <see cref="IChannel.IsEnabled"/> flag to <c>false</c>. For analog channels the
    /// ADC enable bitmask is recomputed over the remaining enabled analog channels; for digital channels
    /// the global DIO enable state is updated.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The device is streaming or logging to the SD card. The firmware refuses channel changes
    /// then, so nothing is sent or recorded; stop streaming first.
    /// </exception>
    void DisableChannel(IChannel channel);

    /// <summary>
    /// Disables all channels on the device.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The device is streaming or logging to the SD card. The firmware refuses channel changes
    /// then, so nothing is sent or recorded; stop streaming first.
    /// </exception>
    void DisableAllChannels();

    /// <summary>
    /// Sets the direction (input or output) of a digital I/O channel. A pin that becomes an output
    /// drives the last level set with <see cref="SetDioValue"/>, or low after a device start, so set
    /// the level first.
    /// </summary>
    /// <param name="channel">The digital channel. Must belong to this device's <c>Channels</c> collection.
    /// Rejected if <see cref="Channel.IDigitalChannel.IsPwmEnabled"/> is <c>true</c> on this channel — see
    /// <see cref="SetPwmEnabled"/>.</param>
    /// <param name="direction">The direction to apply. Must be <see cref="ChannelDirection.Input"/> or <see cref="ChannelDirection.Output"/>.</param>
    /// <exception cref="InvalidOperationException">Thrown when PWM is enabled on <paramref name="channel"/>; the
    /// firmware ignores direction writes while PWM drives the pin. Call <see cref="SetPwmEnabled"/> with
    /// <c>enabled: false</c> first.</exception>
    void SetDioDirection(IDigitalChannel channel, ChannelDirection direction);

    /// <summary>
    /// Sets the output state (high or low) of a digital I/O channel. The device keeps the state set on
    /// an input, and drives it when the channel becomes an output.
    /// </summary>
    /// <param name="channel">The digital channel. Must belong to this device's <c>Channels</c> collection.
    /// Rejected if <see cref="Channel.IDigitalChannel.IsPwmEnabled"/> is <c>true</c> on this channel — see
    /// <see cref="SetPwmEnabled"/>.</param>
    /// <param name="value"><c>true</c> to drive the output high; <c>false</c> to drive it low.</param>
    /// <exception cref="InvalidOperationException">Thrown when PWM is enabled on <paramref name="channel"/>; the
    /// firmware ignores state writes while PWM drives the pin. Call <see cref="SetPwmEnabled"/> with
    /// <c>enabled: false</c> first.</exception>
    void SetDioValue(IDigitalChannel channel, bool value);

    /// <summary>
    /// Enables or disables PWM output on a PWM-capable digital channel.
    /// </summary>
    /// <param name="channel">The digital channel. Must belong to this device's <c>Channels</c> collection.
    /// Enabling requires <see cref="Channel.IDigitalChannel.IsPwmCapable"/>; disabling is accepted on any
    /// digital channel.</param>
    /// <param name="enabled"><c>true</c> to start PWM output; <c>false</c> to stop it.</param>
    /// <remarks>
    /// Set the duty cycle (and, once per session, the shared frequency) before enabling — see
    /// <see cref="SetPwmDutyCycle"/> and <see cref="SetPwmFrequency"/>. While PWM is enabled the firmware
    /// ignores digital direction/state writes for the channel at the hardware level. Firmware
    /// 3.10.0 and newer drives an output pin low as soon as PWM is disabled. Older firmware leaves the
    /// pin transiently high-impedance, but it keeps the channel's stored direction (mirrored by
    /// <see cref="Channel.IChannel.Direction"/>), and any subsequent <see cref="SetDioValue"/> or
    /// <see cref="SetDioDirection"/> write — or the per-tick refresh while streaming — re-applies it and
    /// resumes driving, so no explicit direction resend is required first.
    /// <para>
    /// Core records PWM as off on every channel when the connection ends (#945): the device stops
    /// PWM if it restarts, and keeps it running if only the link was lost, and Core cannot tell
    /// which happened. The next connect asks the device and records what it answers; without an
    /// answer PWM stays recorded as off. A digital write that waited for that answer and finds PWM
    /// running is not sent, and is reported through <see cref="DaqifiDevice.ErrorOccurred"/>.
    /// </para>
    /// </remarks>
    void SetPwmEnabled(IDigitalChannel channel, bool enabled);

    /// <summary>
    /// Sets the PWM duty cycle of a PWM-capable digital channel.
    /// </summary>
    /// <param name="channel">The digital channel. Must belong to this device's <c>Channels</c> collection
    /// and be <see cref="Channel.IDigitalChannel.IsPwmCapable"/>.</param>
    /// <param name="dutyCyclePercent">The duty cycle in whole percent, 1-100. A duty of 0 is rejected
    /// because the firmware stores but never applies it (the old duty keeps toggling); stop the output
    /// with <see cref="SetPwmEnabled"/> instead.</param>
    void SetPwmDutyCycle(IDigitalChannel channel, int dutyCyclePercent);

    /// <summary>
    /// Sets the PWM frequency, in hertz, for the whole device.
    /// </summary>
    /// <param name="frequencyHz">The frequency in hertz, from the device's floor up to 50000. The floor is
    /// 6 Hz (<see cref="DaqifiStreamingDevice.MinimumPwmFrequencyHz"/>), or on firmware v3.9.0 and newer the
    /// floor the device advertises (<see cref="PwmFrequencyFloorHz"/>). Values below it
    /// are rejected because the firmware's 16-bit period register silently wraps for them, producing a
    /// kilohertz-range output.</param>
    /// <remarks>
    /// All PWM channels share one hardware timer, so this applies to every PWM channel at once — there is
    /// no per-channel frequency. Changing it while channels are enabled takes effect live and rescales
    /// each enabled channel's duty cycle.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The board states that none of its pins can do PWM.</exception>
    void SetPwmFrequency(int frequencyHz);

    /// <summary>
    /// Gets the last PWM frequency commanded through <see cref="SetPwmFrequency"/> this
    /// session, in hertz. Local bookkeeping only — a device keeps its PWM state across host
    /// disconnects, so this defaults to a commandable value (see
    /// <see cref="DaqifiStreamingDevice.DefaultPwmFrequencyHz"/>) rather than 0, and does not
    /// prove the device is actually running at that frequency.
    /// </summary>
    int PwmFrequencyHz { get; }

    /// <summary>
    /// Gets the lowest frequency <see cref="SetPwmFrequency"/> accepts on this device, in hertz.
    /// </summary>
    /// <remarks>
    /// On firmware v3.9.0 and newer (<see cref="DeviceFeature.PwmFrequencyFloor"/>) with a
    /// capability document read, this is the floor the device advertises
    /// (<see cref="Capabilities.CapabilityChannel.PwmMinimumFrequencyHz"/>), which the firmware
    /// computes from its actual peripheral clock and enforces itself. Otherwise it is
    /// <see cref="DaqifiStreamingDevice.MinimumPwmFrequencyHz"/>: older firmware advertises a fixed 1 Hz it cannot produce.
    /// Read it when bounding a frequency input rather than hard-coding the constant.
    /// </remarks>
    int PwmFrequencyFloorHz { get; }

    /// <summary>
    /// Sets the analog output (DAC) voltage of a channel and applies it immediately.
    /// </summary>
    /// <param name="channel">The analog output. Must belong to this device's <c>Channels</c> collection.</param>
    /// <param name="voltage">
    /// The output voltage, in volts. Must be within the channel's range
    /// (<see cref="Daqifi.Core.Channel.IAnalogOutputChannel.IsInRange"/>).
    /// </param>
    /// <remarks>
    /// Analog output is available on NQ3 hardware only. A voltage staged on another channel
    /// (<see cref="StageAnalogOutput"/>) is applied too, as with <see cref="LatchAnalogOutputs"/>.
    /// <para>
    /// The new voltage is raised as the channel's <see cref="Daqifi.Core.Channel.IChannel.SampleReceived"/>,
    /// as described for <see cref="LatchAnalogOutputs"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">The channel does not belong to this device.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The voltage falls outside the channel's range.</exception>
    /// <exception cref="FeatureNotSupportedException">The known board does not support analog output.</exception>
    void SetAnalogOutput(IAnalogOutputChannel channel, double voltage);

    /// <summary>
    /// Stages an analog output (DAC) voltage without applying it. The value takes effect on the
    /// next <see cref="LatchAnalogOutputs"/>, so several channels can be changed with one call.
    /// </summary>
    /// <param name="channel">The analog output. Must belong to this device's <c>Channels</c> collection.</param>
    /// <param name="voltage">
    /// The output voltage, in volts. Must be within the channel's range.
    /// </param>
    /// <remarks>
    /// Nothing is sent to the device: it has no staged state, and drives the pin as soon as it gets
    /// a voltage. The staged value is held in this library. Until the latch,
    /// <see cref="Daqifi.Core.Channel.IAnalogOutputChannel.PendingVoltage"/> reports the staged
    /// value and <see cref="Daqifi.Core.Channel.IAnalogOutputChannel.OutputVoltage"/> still
    /// reports what the pin is driving. A voltage that is still staged when the connection ends, by a
    /// disconnect or a lost link, is dropped: the next connection never sends it. Analog output is
    /// available on NQ3 hardware only.
    /// </remarks>
    /// <exception cref="ArgumentException">The channel does not belong to this device.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The voltage falls outside the channel's range.</exception>
    /// <exception cref="DeviceNotConnectedException">The device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">The known board does not support analog output.</exception>
    void StageAnalogOutput(IAnalogOutputChannel channel, double voltage);

    /// <summary>
    /// Applies every analog output (DAC) voltage staged since the last latch.
    /// </summary>
    /// <remarks>
    /// The staged voltages are sent one after the other, in the order of the device's channels, and
    /// the device drives each pin when it gets that channel's voltage. The outputs therefore change
    /// shortly after each other, not at the same instant.
    /// <para>
    /// Latching with nothing staged is harmless — the device re-applies what it already holds.
    /// Analog output is available on NQ3 hardware only.
    /// </para>
    /// <para>
    /// Once every staged channel has been updated, each raises
    /// <see cref="Daqifi.Core.Channel.IChannel.SampleReceived"/> with its new voltage, one at a time
    /// and in the order of the device's channels. If one of those handlers changes an output itself,
    /// that change is raised after the handler returns; if another thread is already raising changes
    /// of this device's channels, it raises these too, which can be after this method has returned.
    /// A handler that throws is written to the trace
    /// and does not keep the other handlers from running, and its exception does not reach the caller
    /// of this method: the voltages have been applied either way.
    /// </para>
    /// </remarks>
    /// <exception cref="DeviceNotConnectedException">The device is not connected.</exception>
    /// <exception cref="FeatureNotSupportedException">The known board does not support analog output.</exception>
    void LatchAnalogOutputs();

    /// <summary>
    /// Asks the device what voltage an analog output (DAC) channel is holding, and records it
    /// on the channel.
    /// </summary>
    /// <param name="channel">The analog output. Must belong to this device's <c>Channels</c> collection.</param>
    /// <param name="cancellationToken">Cancels the exchange.</param>
    /// <returns>The voltage the device reports, in volts.</returns>
    /// <remarks>
    /// The DAC has no hardware readback, so the device answers with the value it was last told
    /// to drive. That still makes this the authoritative round-trip: it reflects what the
    /// device actually accepted, including a write made before this session connected.
    /// Analog output is available on NQ3 hardware only.
    /// The voltage is raised as the channel's
    /// <see cref="Daqifi.Core.Channel.IChannel.SampleReceived"/>, as described for
    /// <see cref="LatchAnalogOutputs"/>.
    /// </remarks>
    /// <exception cref="ArgumentException">The channel does not belong to this device.</exception>
    /// <exception cref="DeviceNotConnectedException">The device is not connected.</exception>
    /// <exception cref="InvalidOperationException">
    /// The device rejected the query, did not confirm it (no error-queue verdict arrived, so the
    /// value is unknown and the channel keeps its last recorded voltage), or answered with
    /// something that is not a voltage.
    /// </exception>
    /// <exception cref="FeatureNotSupportedException">The known board does not support analog output.</exception>
    Task<double> GetAnalogOutputAsync(IAnalogOutputChannel channel, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reboots the device and disconnects from it.
    /// </summary>
    /// <remarks>
    /// Sends the reboot command and then tears down the local connection, since the device
    /// drops its link while restarting. Reconnect once the device is back online. A running stream
    /// is stopped first, because the device can refuse a reboot during one. Nothing here reads the
    /// device's answer: use <see cref="RebootAsync"/> to know that it did go to restart.
    /// </remarks>
    /// <exception cref="TimeoutException">
    /// Another operation had the device for 10 seconds. Nothing was sent, and the connection is still
    /// open.
    /// </exception>
    void Reboot();

    /// <summary>
    /// Reboots the device, and completes once the device has gone to restart and this side has
    /// disconnected from it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A device that accepts the reboot answers nothing sent after it and drops its link, so
    /// silence, or the link dropping, means the reboot was accepted. A device that did not reboot
    /// is still there and answers the error-queue query sent behind the command: with its refusal,
    /// or with no error at all. Completing does not mean the device is back: reconnect once it is.
    /// Use <see cref="Reboot"/> to send the command and disconnect without waiting.
    /// </para>
    /// <para>
    /// A running stream is stopped first, because the device's answer cannot be read out of one.
    /// </para>
    /// <para>
    /// Once the command has been sent the connection is closed, whether or not this throws, with
    /// one exception: a device that answers is still there, so it stays connected.
    /// </para>
    /// <para>
    /// The reboot is bound to the connection it started on. If that connection ends before the
    /// command is sent, nothing is sent and this throws <see cref="DeviceNotConnectedException"/>;
    /// if it ends after, the reboot counts as accepted. Either way a board that has connected in
    /// its place is sent nothing and left connected.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">
    /// A cancellation token to observe. Cancelling after the command was sent abandons the
    /// confirmation, not the reboot.
    /// </param>
    /// <returns>A task that completes once the device has gone to restart and the connection is closed.</returns>
    /// <exception cref="DeviceNotConnectedException">
    /// Thrown when the device is not connected, or its connection ended before the command was sent.
    /// </exception>
    /// <exception cref="DeviceCommandFailedException">
    /// Thrown when the device refused the reboot, or answered without restarting.
    /// </exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled.</exception>
    Task RebootAsync(CancellationToken cancellationToken = default);
}
