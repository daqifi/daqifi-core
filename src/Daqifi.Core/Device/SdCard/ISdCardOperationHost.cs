using Daqifi.Core.Device.Internal;
using System;

namespace Daqifi.Core.Device.SdCard;

/// <summary>What the device says, ahead of a stop, about the log that this object started.</summary>
internal enum SdCardLogFate
{
    /// <summary>It still writes a log, or it gave no clear answer.</summary>
    Unknown,

    /// <summary>It does not write to the card any more, and no other client has the device.</summary>
    Ended,

    /// <summary>Another client has the device.</summary>
    TakenOver,
}

/// <summary>
/// The extra slice of a streaming device that <see cref="SdCardOperations"/> needs on top of
/// <see cref="IDeviceOperationHost"/>: whether the link is USB, the two SD transfer budgets,
/// and the low-space event.
/// </summary>
/// <remarks>
/// <para>
/// These members used to sit on <see cref="IDeviceOperationHost"/> itself, which made an SD
/// card — a peripheral only some devices have — part of the seam that <em>every</em> operation
/// collaborator works through. Channel control, device administration, network configuration,
/// diagnostics, the live-sample stream and the frame decoder all had to depend on an interface
/// that talked about SD downloads and about which kind of cable the device was on, and every
/// test double for them had to stub members it would never call.
/// </para>
/// <para>
/// Same arrangement as the seam it extends: every member forwards to a member
/// <see cref="DaqifiStreamingDevice"/> already had, the device implements it explicitly, and the
/// two timeouts are read through the device on each access so a subclass's override of them
/// still applies.
/// </para>
/// </remarks>
internal interface ISdCardOperationHost : IDeviceOperationHost
{
    /// <inheritdoc cref="DaqifiStreamingDevice.IsUsbConnection"/>
    /// <remarks>
    /// The SD operations are the only collaborator that acts on the transport's identity, which
    /// is why it lives on this facet rather than on the shared seam. The card and the WiFi/LAN
    /// module share one SPI bus, so whether the link is USB decides how each SD command prepares
    /// that bus, what a silent transport means to a file transfer, and whether SD logging can be
    /// started at all. Read through the device so a subclass's override of it still applies.
    /// </remarks>
    bool IsUsbConnection { get; }

    /// <inheritdoc cref="DaqifiStreamingDevice.AsyncReadsIgnoreCancellation"/>
    bool AsyncReadsIgnoreCancellation { get; }

    /// <inheritdoc cref="DaqifiStreamingDevice.IsLoggingToSdCard"/>
    /// <remarks>
    /// Read from the device's one session value, so it cannot disagree with
    /// <see cref="IDeviceOperationHost.IsStreaming"/>.
    /// <see cref="IDeviceOperationHost.SendStreamStop"/> is what ends the session (issue #932).
    /// </remarks>
    bool IsLoggingToSdCard { get; }

    /// <inheritdoc cref="ChannelControlOperations.SendEnabledAnalogChannels"/>
    void SendEnabledAnalogChannels();

    /// <summary>
    /// Sends the stream start of an SD card log and records that the stream is going to the card,
    /// as one step.
    /// </summary>
    /// <param name="rateHz">The rate to start at, in Hz.</param>
    void StartSdCardLogStream(int rateHz);

    /// <summary>
    /// When the streaming rate is one the device object inherited from the device rather than
    /// one anybody chose, lowers it to the most the device says it can stream with the
    /// interface, format and channels now configured, or to Core's default when that cannot be
    /// read. Does nothing for a chosen rate.
    /// </summary>
    /// <remarks>
    /// Called by an SD log start after it has routed the stream to the card and before it sends
    /// the start, because that is the configuration the device will check the rate against
    /// (<see cref="Internal.StreamingSessionController.LowerInheritedFrequency"/>).
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>A task that completes once the rate has been checked.</returns>
    Task LowerInheritedStreamingFrequencyAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks the device whose stream it runs. Each operation on the card stops the stream first, and
    /// the device obeys a stop from any connection.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks the device, one time and for a short time, what became of the log of this object.
    /// <see cref="SdCardLogFate.Unknown"/> when there is no log or no way to ask, too.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    Task<SdCardLogFate> AskWhatBecameOfTheLogAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks the board on this connection for its serial number, with <c>*IDN?</c>, which only reads and
    /// which every firmware answers in every state.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>
    /// The serial number in the form of <see cref="DeviceMetadata.SerialNumber"/>, empty when the board
    /// said that it has none, or <see langword="null"/> when it did not answer or the answer is damaged.
    /// </returns>
    Task<string?> AskBoardSerialNumberAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Whether samples came over this connection during the log of this object. The device sends none
    /// while it writes to the card, so it has stopped doing that.
    /// </summary>
    bool SamplesCameDuringTheLog { get; }

    /// <summary>Records that the log of this object has ended, and sends nothing.</summary>
    void EndSdCardLogWithoutStop();

    /// <summary>
    /// How long one SD card download may go on with no more of its file arriving, read through the
    /// device so a subclass's override of it still applies.
    /// </summary>
    TimeSpan SdCardDownloadTimeout { get; }

    /// <summary>
    /// Inactivity window for an SD card transfer, read through the device so a subclass's
    /// override of it still applies.
    /// </summary>
    TimeSpan SdCardTransferIdleTimeout { get; }

    /// <summary>
    /// Settle period for a switch of the shared SPI bus between the LAN and the SD card, read
    /// through the device so a subclass's override of it still applies.
    /// </summary>
    /// <remarks>
    /// A test double shortens it to <see cref="TimeSpan.Zero"/> so a test that only cares which
    /// commands went out does not pay two real settle periods per operation. What the delay is
    /// for — that the firmware gets a pause before the next command — is behavior of the
    /// collaborator, and is asserted on the stepped clock rather than by waiting.
    /// </remarks>
    TimeSpan SdInterfaceSettleDelay { get; }

    /// <summary>
    /// Step of the recheck schedule after the device answered "No SD Card Detected" — the
    /// <c>n</c>th recheck waits <c>n</c> times this — read through the device so a subclass's
    /// override of it still applies (#896).
    /// </summary>
    /// <remarks>
    /// The firmware answers presence from its last card-detect poll, which backs off to 5 s
    /// while no card is seen, so a "no card" answer can be seconds stale. It kicks a fresh poll
    /// as it answers and leaves the host to ask again. A test double shortens it to
    /// <see cref="TimeSpan.Zero"/>, as it does <see cref="SdInterfaceSettleDelay"/>.
    /// </remarks>
    TimeSpan SdNoCardRecheckDelay { get; }

    /// <summary>
    /// Sends the device's echo-off command and then asks for the echo setting, in one text
    /// exchange, and returns the lines that came back (#1083). Whatever the old setting echoed is
    /// read and dropped with them, before any raw capture starts. The caller decides from the
    /// answer whether echo is off. A test double reports it off.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <param name="beforeEachSend">
    /// Called ahead of each of the exchange's sends; a throw from it ends the exchange with that
    /// exception. The download passes its connection check (owner review on #1135).
    /// </param>
    Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
        => Task.FromResult<IReadOnlyList<string>>(["-1"]);

    /// <summary>
    /// The clock the SD operations measure their budgets and settle delays on (issue #637).
    /// </summary>
    /// <remarks>
    /// <see cref="TimeProvider.System"/> on the real device, so every settle delay and every
    /// deadline is what it has always been. It is the seam that makes the two budgets above
    /// testable: <see cref="SdCardDownloadTimeout"/> and
    /// <see cref="SdCardTransferIdleTimeout"/> are counted in seconds, so the watchdog they
    /// arm (issue #399) could previously only be exercised by actually waiting for it — which
    /// is why it was asserted at its short-timeout edges and the real budget went untested.
    /// </remarks>
    TimeProvider TimeProvider { get; }

    /// <summary>
    /// Raises the device's <see cref="DaqifiStreamingDevice.LowSdSpaceWarning"/> event.
    /// </summary>
    /// <remarks>
    /// Deliberately a call back into the device rather than an event the collaborator owns.
    /// The event is part of <see cref="ISdCardOperations"/>, so its <c>sender</c> has to remain
    /// the device a subscriber attached to — a collaborator raising it in its own name would be
    /// a silent, compile-clean behavior change.
    /// </remarks>
    void RaiseLowSdSpaceWarning(LowSdSpaceWarningEventArgs e);

    /// <inheritdoc cref="DaqifiDevice.DrainErrorQueueUntilEmptyAsync"/>
    /// <remarks>
    /// The SD download drains the queue before each v3.9.0+ <c>SD:GET</c> as a boundary (#959).
    /// It may blame what it reads afterwards on the GET only when that drain reached
    /// "No error". A drain that stopped early may have left an older <c>-256</c> behind.
    /// <para>
    /// The SD log start drains it before its first command, for the same reason, and again once
    /// the start has gone out, to find out whether the device refused it (issue #1086).
    /// </para>
    /// </remarks>
    Task<ErrorQueueDrainResult> DrainErrorQueueUntilEmptyAsync(
        int maximumIterations,
        TimeSpan? firstResponseTimeout,
        CancellationToken cancellationToken = default,
        Action? beforeEachQuery = null);

    /// <summary>
    /// Whether the connection is being taken down, by the caller or by the device itself.
    /// <see cref="IDeviceOperationHost.IsConnected"/> is still <c>true</c> then.
    /// </summary>
    bool IsDisconnecting => false;

    /// <summary>
    /// Closes the link of a device that may still be sending a file nobody wants, so that the device
    /// is <see cref="DeviceState.Lost"/> and nothing takes those bytes for a reply or for samples.
    /// </summary>
    /// <param name="reason">What the device's <c>ErrorOccurred</c> reports.</param>
    Task CloseUnusableLinkAsync(string reason) => Task.CompletedTask;

    /// <inheritdoc cref="DaqifiDevice.RunAbandonableExclusiveAsync"/>
    /// <remarks>
    /// The SD download runs its transfer through this, and cancels the signal when it abandons a
    /// worker that is still parked on the transport (#399). A disconnect then closes the transport
    /// at once instead of waiting for that worker to release the lock. A test double that has no
    /// teardown to speed up runs the operation as an ordinary exclusive one.
    /// </remarks>
    Task RunAbandonableExclusiveAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken abandonedSignal,
        CancellationToken cancellationToken)
        => RunExclusiveAsync(operation, cancellationToken);
}
