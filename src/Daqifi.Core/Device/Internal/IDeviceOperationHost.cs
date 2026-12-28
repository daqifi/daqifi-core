using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The slice of a streaming device that its operation collaborators work through: the
/// text-exchange and raw-capture primitives, and the few pieces of device state those
/// operations own.
/// </summary>
/// <remarks>
/// <para>
/// Every member here forwards to a member the device already had, and the ones that are
/// <c>virtual</c> on the device stay virtual through this seam. That matters more than it
/// looks: subclasses — instrumented devices in the field, and the test doubles that stand in
/// for hardware — override <see cref="ExecuteTextCommandAsync"/>,
/// <see cref="ExecuteRawCaptureAsync"/> and <see cref="Send"/> to intercept device I/O.
/// Routing the collaborators through the device's own virtual members
/// keeps those overrides in the path; a collaborator that reached for the transport directly
/// would silently step around every one of them.
/// </para>
/// <para>
/// Kept to what <em>every</em> collaborator needs. A concern that belongs to one of them and to
/// a peripheral only some devices have — the SD card's transfer budgets, its low-space event,
/// and the USB-versus-network transport fact that only its shared-SPI-bus handling turns on —
/// lives on a facet that extends this seam (<see cref="SdCard.ISdCardOperationHost"/>) instead,
/// so channel control, administration, network configuration and diagnostics never have to see
/// it.
/// </para>
/// <para>
/// <see cref="DaqifiStreamingDevice"/> implements this explicitly, so none of it widens the
/// public API.
/// </para>
/// </remarks>
internal interface IDeviceOperationHost
{
    /// <inheritdoc cref="DaqifiDevice.IsConnected"/>
    bool IsConnected { get; }

    /// <inheritdoc cref="DaqifiStreamingDevice.IsStreaming"/>
    bool IsStreaming { get; }

    /// <summary>
    /// Whether the device is acquiring as of the last start or stop that went out, in the order
    /// commands reach it — what decides whether it takes a channel enable that goes out now (#1079).
    /// </summary>
    bool IsAcquiringOnDevice => IsStreaming;

    /// <summary>
    /// Sends a stream stop whatever <see cref="IsStreaming"/> says, and ends the session, as one
    /// step. The SD operations defensively stop streaming before they touch the card (issue #118).
    /// </summary>
    /// <returns><see cref="IsStreaming"/> as it stood immediately before the stop.</returns>
    bool SendStreamStop();

    /// <inheritdoc cref="DaqifiStreamingDevice.SampleRateHz"/>
    int SampleRateHz { get; }

    /// <inheritdoc cref="DaqifiStreamingDevice.StopStreaming"/>
    void StopStreaming();

    /// <inheritdoc cref="DaqifiStreamingDevice.StartStreaming"/>
    /// <remarks>
    /// Used by the SD operations to resume a live stream their own defensive stop suspended, so
    /// the resume runs through the device's own session bookkeeping
    /// (<see cref="DaqifiStreamingDevice.StartStreaming"/> resets the frame decoder's session)
    /// rather than a raw <see cref="Send{T}"/> that would skip it.
    /// </remarks>
    void StartStreaming();

    /// <inheritdoc cref="DaqifiDevice.Send{T}"/>
    void Send<T>(IOutboundMessage<T> message);

    /// <summary>
    /// Whether sends parked behind another flow's exclusive operation are still waiting to go
    /// out, so one of them can reach the device after a send made now (#342). A collaborator that
    /// remembers what it last sent asks this to know whether delivery order matched call order.
    /// </summary>
    /// <remarks>
    /// <see cref="DaqifiStreamingDevice"/> answers from its operation serializer. The default is
    /// for hosts with no deferral at all — the test doubles — where a send always goes out in
    /// call order.
    /// </remarks>
    bool HasDeferredSends => false;

    /// <inheritdoc cref="DaqifiDevice.SendsAreNeverHeldBack"/>
    bool SendsAreNeverHeldBack => false;

    /// <inheritdoc cref="DaqifiDevice.Metadata"/>
    DeviceMetadata Metadata { get; }

    /// <inheritdoc cref="DaqifiDevice.UpdateMetadata"/>
    /// <remarks>
    /// The friendly-name write updates <see cref="DeviceMetadata.FriendlyName"/> optimistically
    /// through this, because the firmware does not echo the new name back and may not stream
    /// another status frame for a while.
    /// </remarks>
    void UpdateMetadata(Func<DeviceMetadata, DeviceMetadata> change);

    /// <inheritdoc cref="DaqifiDevice.Disconnect"/>
    /// <remarks>
    /// Needed by the reboot command, which has to tear the local connection down after the
    /// device drops its link. Routed through the device so the whole disconnect path — lifecycle
    /// lock, message pumps, status event — runs exactly as it does for a caller-issued
    /// <see cref="DaqifiDevice.Disconnect"/>.
    /// </remarks>
    void Disconnect();

    /// <summary>
    /// Reports a command that was accepted, held back, and not sent when its turn came. Its caller has
    /// gone on, so it is raised as <see cref="DaqifiDevice.ErrorOccurred"/>.
    /// </summary>
    void ReportHeldBackCommandRefused(Exception refusal)
    {
    }

    /// <inheritdoc cref="DaqifiDevice.GetChannelsSnapshot"/>
    IReadOnlyList<IChannel> SnapshotChannels();

    /// <inheritdoc cref="DaqifiDevice.ChannelStateVersion"/>
    long ChannelStateVersion { get; }

    /// <summary>
    /// Runs <paramref name="action"/> under the device's channels lock, so a collaborator that
    /// mutates <see cref="IChannel.IsEnabled"/> and derives outbound state from it does both in
    /// one critical section (#409). Blocking I/O — <see cref="Send{T}"/> — must stay outside it.
    /// </summary>
    void WithChannelsLock(Action action);

    /// <inheritdoc cref="DaqifiDevice.ExecuteTextCommandAsync(Action, TimeSpan?, TimeSpan?, Func{CancellationToken, Task}, Func{Task}, bool, CancellationToken)"/>
    Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
        Action setupAction,
        TimeSpan? responseTimeout = null,
        TimeSpan? completionTimeout = null,
        Func<CancellationToken, Task>? prepareAsync = null,
        Func<Task>? finalizeAsync = null,
        bool keepBlankLines = false,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="DaqifiDevice.DrainErrorQueueAsync"/>
    /// <remarks>
    /// Needed by the confirming administration commands, which drain the queue before they send so
    /// the entry they pop afterwards is their own command's and not an older one's.
    /// </remarks>
    Task<IReadOnlyList<string>> DrainErrorQueueAsync(
        int maximumIterations = 256,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="DrainErrorQueueAsync"/>, reporting whether the drain read the queue down to
    /// <c>0,"No error"</c>. <see langword="false"/> means it stopped early (a missing or unreadable
    /// reply, or the cap), so older entries may still be queued and an entry popped afterwards
    /// cannot be pinned on the command sent in between (#1146).
    /// </summary>
    /// <remarks>
    /// The default throws so only the hosts of collaborators that need it (the identify query)
    /// have to implement it.
    /// </remarks>
    Task<bool> DrainErrorQueueToEmptyAsync(int maximumIterations, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    /// <inheritdoc cref="DaqifiDevice.RunExclusiveAsync(Func{CancellationToken, Task}, CancellationToken)"/>
    /// <remarks>
    /// <para>
    /// For sequences whose meaning depends on no other caller's command landing between their
    /// exchanges. Two collaborators need it:
    /// </para>
    /// <para>
    /// The confirming administration commands drain the error queue in one exchange and read the
    /// command's verdict in the next; a rejected command from another caller in between would
    /// queue an error the verdict then pops, reporting an accepted command as refused.
    /// </para>
    /// <para>
    /// The SD download on firmware v3.9.0+ (#959) reads the queue before an <c>SD:GET</c> to empty
    /// it, and again after an empty reply to find out why. A raw capture and each error-queue read
    /// take the device lock separately, so without one block around all three a query could pop
    /// the GET's error first, or a failing command could queue one that would be blamed on the GET.
    /// </para>
    /// </remarks>
    Task RunExclusiveAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="DaqifiDevice.ExecuteRawCaptureAsync"/>
    Task ExecuteRawCaptureAsync(
        Func<Stream, CancellationToken, Task> rawAction,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="DaqifiDevice.Supports"/>
    /// <remarks>
    /// The non-throwing half of the pair below, for a collaborator that branches on a feature
    /// rather than refusing without it. Both resolve through the device's one evaluation path,
    /// so they cannot disagree about whether a feature is available (ADR 0001).
    /// </remarks>
    bool Supports(DeviceFeature feature);

    /// <inheritdoc cref="DaqifiDevice.EnsureSupported"/>
    void EnsureSupported(DeviceFeature feature);

    /// <inheritdoc cref="DaqifiDevice.CreateFeatureNotSupportedException"/>
    FeatureNotSupportedException CreateFeatureNotSupportedException(DeviceFeature feature, IReadOnlyList<string> rawDeviceResponse);

    /// <summary>
    /// Raises the device's <see cref="DaqifiStreamingDevice.StreamFrameDiscarded"/> event,
    /// isolating a throwing subscriber.
    /// </summary>
    /// <remarks>
    /// Deliberately a call back into the device rather than an event the collaborator owns: the
    /// event is part of the device's public surface, so its <c>sender</c> must stay the device a
    /// subscriber attached to — a collaborator raising it in its own name would be a silent,
    /// compile-clean behavior change.
    /// </remarks>
    void RaiseStreamFrameDiscarded(StreamFrameDiscardedEventArgs e);

    /// <summary>
    /// Raises the device's <see cref="DaqifiStreamingDevice.GapDetected"/> event, isolating a
    /// throwing subscriber so it cannot skip the rest of the frame's decode.
    /// </summary>
    void RaiseGapDetected(TimestampGapEventArgs e);

    /// <summary>
    /// Whether anything is subscribed to the device's
    /// <see cref="DaqifiStreamingDevice.StreamFrameDecoded"/> event, so the decoder collects a
    /// frame's samples for it only when someone will read them.
    /// </summary>
    /// <remarks>A default body, so a host that never streams need not say.</remarks>
    bool HasStreamFrameDecodedSubscribers => false;

    /// <summary>
    /// Raises the device's <see cref="DaqifiStreamingDevice.StreamFrameDecoded"/> event, isolating
    /// each subscriber from the others and from the decode.
    /// </summary>
    /// <remarks>A default body, so a host that never streams need not say.</remarks>
    void RaiseStreamFrameDecoded(StreamFrameDecodedEventArgs e)
    {
    }

    /// <summary>
    /// Raises the device's <see cref="DaqifiStreamingDevice.ChannelStateChanged"/> event, isolating
    /// each subscriber from the others and from the command that caused the change. Called with no
    /// lock held.
    /// </summary>
    /// <remarks>A default body, so a host with no public event for it need not say.</remarks>
    void RaiseChannelStateChanged(ChannelStateChangedEventArgs e)
    {
    }

    /// <summary>
    /// Re-raises a streaming frame for raw-frame consumers, through the device's base
    /// <see cref="DaqifiDevice.OnStreamMessageReceived"/>.
    /// </summary>
    /// <remarks>
    /// This is the <c>MessageReceived</c> path most callers actually use. It has to run through
    /// the device rather than from a collaborator so the base implementation — and any subclass
    /// sitting between it and the streaming device — still sees the frame.
    /// </remarks>
    void RaiseRawStreamFrame(DaqifiOutMessage message);

    /// <summary>
    /// Prepares the report of what went wrong on a frame, through the device's
    /// <see cref="DaqifiDevice.ErrorOccurred"/> surface as
    /// <see cref="DeviceErrorSource.StreamDecode"/> (issue #378).
    /// </summary>
    /// <remarks>
    /// Observation only: the report changes nothing about the frame. The device's throttling
    /// decides whether there is one, and it goes to the subscribers there are now, not to ones
    /// added before it is sent. Runs no consumer code itself, so it can be called under a lock.
    /// </remarks>
    /// <returns>Sends the report; <c>null</c> when the throttling collapsed it.</returns>
    Action? PrepareStreamDecodeFailure(Exception error);
}
