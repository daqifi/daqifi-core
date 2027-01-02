using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Firmware;
using Daqifi.Core.Internal;
using System;
using System.Collections.Generic;
using System.Threading;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The streaming hot path extracted from <see cref="DaqifiStreamingDevice"/> (#344): everything
/// that happens to a frame between the transport handing it over and the per-channel
/// <see cref="IChannel.SampleReceived"/> samples it becomes — the two frame guards, timestamp
/// reconstruction, gap detection, and the analog/digital unpacking.
/// </summary>
/// <remarks>
/// <para>
/// The session-scoped state this owns — the timestamp anchor, the gap detector, the
/// cross-session leftover gate, the warmup-frame guard, and the two per-session counters — is
/// exactly the set that <see cref="BeginSession"/> resets together. Keeping it in one object is
/// the point: the failure mode this guards against is a partial reset, where frames are decoded
/// against the previous session's anchor and stamped with times that never happened.
/// </para>
/// <para>
/// The <see cref="DaqifiStreamingDevice.StreamFrameDiscarded"/> and
/// <see cref="DaqifiStreamingDevice.GapDetected"/> events stay on the device, raised through
/// <see cref="IDeviceOperationHost"/> rather than owned here, because their <c>sender</c> has to
/// remain the device a subscriber attached to. So does re-raising the raw frame, which must go
/// through the device's <c>base.OnStreamMessageReceived</c> so a subclass that overrides it
/// still intercepts it.
/// </para>
/// <para>
/// Not thread-safe, matching the code it was moved from. The decode path —
/// <see cref="ProcessFrame"/> and everything under it — runs solely on the single
/// message-consumer thread, which is also the thread that repopulates channels.
/// <see cref="BeginSession"/> is the exception, and the reason this is stated rather than
/// assumed: it runs on whichever thread called <see cref="DaqifiStreamingDevice.StartStreaming"/>
/// or sent a raw start-streaming command through <c>Send</c>, and it writes the session fields
/// with no synchronization against the consumer thread reading them.
/// </para>
/// <para>
/// What makes that sound is the session boundary, not synchronization: a session's frames only
/// exist once the device has been told to start, and the two starts bracket the reset so that
/// no frame is decoded as part of a session whose reset has not run. <c>StartStreaming</c>
/// resets before it sends the command. The raw-<c>Send</c> path can only reset after the
/// command has gone out, but it leaves <see cref="IDeviceOperationHost.IsStreaming"/> false
/// until the reset completes, so a frame landing in that window is re-raised as a stray frame
/// and never decoded. Only the caller that claims an idle session resets, and it does so while
/// no other can (<see cref="StreamingSessionController"/>), so a start that loses to another one
/// never resets the winner's decoder.
/// </para>
/// <para>
/// The two counters are interlocked because they are read from arbitrary threads through the
/// device's public properties.
/// </para>
/// </remarks>
internal sealed class StreamFrameDecoder
{
    /// <summary>
    /// The maximum number of leading short-analog frames suppressed at stream start
    /// (see <see cref="_awaitingFirstFullAnalogFrame"/>). Bounds the warmup-frame guard so a
    /// genuinely short stream can never be withheld indefinitely.
    /// </summary>
    private const int MaxSuppressedWarmupFrames = 5;

    /// <summary>
    /// The per-device key used with <see cref="_timestampProcessor"/>. The processor is not
    /// shared across devices, so the key only needs to be stable within this instance.
    /// </summary>
    private const string StreamTimestampKey = "stream";

    /// <summary>
    /// The first firmware release that does not latch the last frame of a stopped session and
    /// emit it into the next one: the firmware fix for that defect, daqifi-nyquist-firmware
    /// #535, shipped in v3.6.0.
    /// </summary>
    /// <remarks>
    /// Firmware v3.5.x still latches, and v3.5.0 is <see cref="DaqifiDevice.MinimumSupportedFirmware"/>
    /// — so the defect sits inside the supported range and the first session of a connection has
    /// to be guarded against it (issue #773). Below this version the guard that holds the first
    /// frame is armed; from this version on it is not, because the frame it looks for cannot
    /// arrive and the hold would delay every first sample by a sample period for nothing. For the
    /// same reason the window of the later sessions is narrower from this version on
    /// (<see cref="StreamFrameGate"/>).
    /// </remarks>
    private static readonly FirmwareVersion FirstFirmwareWithoutFrameLatch = new(3, 6, 0, 0, null, 0);

    private readonly IDeviceOperationHost _host;

    /// <summary>
    /// Reconstructs host timestamps from the device's rolling 32-bit tick counter during a
    /// streaming session. Scoped to this device instance, so a single fixed key suffices.
    /// </summary>
    private readonly ITimestampProcessor _timestampProcessor;

    /// <summary>
    /// Detects dropped samples from the device-clock delta between frames. Reset at the start of
    /// every streaming session alongside <see cref="_timestampProcessor"/>. Drives
    /// <see cref="DaqifiStreamingDevice.GapDetected"/>.
    /// </summary>
    private readonly TimestampGapDetector _gapDetector = new();

    /// <summary>Whether a gap was reported since the pause that the time is still to be corrected for.</summary>
    private bool _hasReportedLongPause;

    /// <summary>
    /// Keeps frames the device latched from the previous streaming session out of this one
    /// (daqifi-nyquist-firmware #533). Re-armed by <see cref="BeginSession"/>.
    /// </summary>
    private readonly StreamFrameGate _frameGate;

    /// <summary>
    /// True from the start of a streaming session that begins with analog channels enabled,
    /// until the first analog-bearing frame carrying the full enabled-channel complement has
    /// been decoded (disarmed for a digital-only start). Guards the malformed warmup frame
    /// the firmware emits at stream start (issue #351): its fast streaming encoder can emit a
    /// leading frame with fewer analog values than the enabled channel mask, which would
    /// otherwise reach every consumer as a partial <see cref="DataSample"/> (silently corrupting
    /// first-value baselining, gap detection, and export). Such a leading short frame yields no
    /// samples at all: its analog payload is malformed, and its digital payload is withheld with
    /// it so that the first emitted time point carries both analog and digital samples (issue
    /// #1093). On firmware 3.9.1 the first trigger of a mixed stream can have no analog
    /// values at all (#1175). See <see cref="ShouldSuppressPartialAnalog"/> for its scope.
    /// Its timestamp still anchors the session clock and still feeds gap detection. This holds
    /// until the first full frame arrives, bounded by <see cref="MaxSuppressedWarmupFrames"/>.
    /// A digital-only start never arms the guard, so its frames are not affected.
    /// </summary>
    private bool _awaitingFirstFullAnalogFrame;
    private bool _digitalEnabledAtStart;

    /// <summary>
    /// Count of leading short-analog frames suppressed in the current session; capped by
    /// <see cref="MaxSuppressedWarmupFrames"/>.
    /// </summary>
    private int _suppressedWarmupFrameCount;

    /// <summary>
    /// Backing counter for <see cref="DiscardedStreamFrameCount"/>.
    /// </summary>
    private long _discardedStreamFrameCount;

    /// <summary>
    /// Backing counter for <see cref="DecodeFailureCount"/>.
    /// </summary>
    private long _decodeFailureCount;

    /// <summary>
    /// Backing counter for <see cref="AdmittedStreamFrameCount"/>.
    /// </summary>
    private long _admittedStreamFrameCount;

    /// <summary>
    /// Moves on with every <see cref="BeginSession"/>, so a frame held for a session can tell
    /// whether that session is still the one running once a subscriber has had the frame before
    /// it. Interlocked, because <see cref="BeginSession"/> runs on the caller's thread.
    /// </summary>
    private long _sessionGeneration;

    /// <summary>
    /// Makes counting a failure for the session its frame arrived under, and beginning the next
    /// session, one step each, so a failure of the old session is never the new one's. Held only for
    /// that, and never while consumer code runs.
    /// </summary>
    private readonly Lock _failureLock = new();

    /// <summary>
    /// The <see cref="IDeviceOperationHost.ChannelStateVersion"/> the two cached views below
    /// were built from, or -1 before the first build. Any other value means they are stale.
    /// </summary>
    private long _cachedChannelStateVersion = -1;

    /// <summary>
    /// The channel snapshot the current frame decodes against. Refreshed only when the device
    /// reports a different channel-state version.
    /// </summary>
    private IReadOnlyList<IChannel> _cachedChannels = Array.Empty<IChannel>();

    /// <summary>
    /// The enabled analog channels, ordered by channel number — the order the device streams
    /// analog values in.
    /// </summary>
    /// <remarks>
    /// Rebuilding this per frame was the single largest steady-state cost on the decode path
    /// (issue #490): a snapshot copy taken under the device's channels lock, a fresh list, and
    /// a comparison sort, a thousand times a second, for a set that only changes when channels
    /// are configured. Caching it also takes the decode thread out of contention with
    /// <c>EnableChannel</c> for that lock.
    /// </remarks>
    private AnalogChannel[] _cachedActiveAnalogChannels = Array.Empty<AnalogChannel>();

    /// <summary>
    /// The host time of the first frame of the session, which every timestamp of the session is
    /// reconstructed from. Consumer-thread only.
    /// </summary>
    private DateTime _sessionStart;

    /// <param name="host">The device that frames are decoded for.</param>
    /// <param name="timeProvider">
    /// The monotonic host clock that <see cref="_timestampProcessor"/> uses to tell a stream gap
    /// across a counter wrap from an out-of-order frame (issue #1090), and that
    /// <see cref="_frameGate"/> measures the pause between two sessions with.
    /// <see cref="TimeProvider.System"/> when <see langword="null"/>; tests supply a fake one.
    /// </param>
    internal StreamFrameDecoder(IDeviceOperationHost host, TimeProvider? timeProvider = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _timestampProcessor = new TimestampProcessor(
            TimestampProcessor.DefaultTickPeriod, timeProvider ?? TimeProvider.System);
        _frameGate = new StreamFrameGate(timeProvider);
    }

    /// <inheritdoc cref="DaqifiStreamingDevice.DiscardedStreamFrameCount"/>
    internal long DiscardedStreamFrameCount => Interlocked.Read(ref _discardedStreamFrameCount);

    /// <inheritdoc cref="DaqifiStreamingDevice.DecodeFailureCount"/>
    internal long DecodeFailureCount => Interlocked.Read(ref _decodeFailureCount);

    /// <summary>
    /// How many stream frames have been accepted as belonging to this session since it began:
    /// is the device streaming it?
    /// </summary>
    /// <remarks>
    /// Counted behind the gate, because a frame left over from the previous session says nothing
    /// about the start of this one, and ahead of the warmup guard, because a leading frame whose
    /// analog payload is unusable is still a frame of this session. This is what
    /// <see cref="DaqifiStreamingDevice.StartStreamingAsync"/> takes as proof of a stream before it
    /// asks the device anything, because asking while frames are flowing would switch the device's
    /// reader to framing text, and the frames arriving meanwhile would be lost.
    /// </remarks>
    internal long AdmittedStreamFrameCount => Interlocked.Read(ref _admittedStreamFrameCount);

    /// <summary>
    /// Resets everything that is scoped to one streaming session, so the frames that follow are
    /// decoded against this session rather than the last one.
    /// </summary>
    /// <remarks>
    /// Called for <see cref="DaqifiStreamingDevice.StartStreaming"/> and for a start-streaming
    /// command sent directly through <c>Send</c>. It is one method precisely so the two cannot
    /// drift: a raw-started stream that skipped this would reconstruct timestamps from the
    /// previous session's anchor and re-use its gap detector, producing samples stamped with
    /// times that never happened — silently.
    /// </remarks>
    /// <param name="timestampFrequency">
    /// The device-reported tick frequency for this session (the device's 50 MHz fallback when
    /// unreported).
    /// </param>
    /// <param name="streamingFrequencyHz">The rate this session is starting at.</param>
    internal void BeginSession(uint timestampFrequency, int streamingFrequencyHz)
    {
        // Re-anchor per-session timestamp reconstruction: the first frame of this session
        // anchors to the current host time, and subsequent frames advance by the device-tick
        // delta. Apply the device-reported tick frequency (falls back to the 50 MHz default
        // when unreported, e.g. older firmware).
        _timestampProcessor.Reset(StreamTimestampKey);
        _timestampProcessor.SetTimestampFrequency(StreamTimestampKey, timestampFrequency);
        _gapDetector.Reset();
        _hasReportedLongPause = false;

        // Arm the warmup-frame guard only when analog channels are enabled at stream start —
        // the reproduced failure mode (issue #351) is the firmware's leading partial-analog
        // frame at the start of an *analog* stream. A digital-only start needs no guard; leaving
        // it disarmed there also avoids suppressing short analog frames that could arrive far
        // from session start if analog channels are enabled mid-stream (a scenario with no
        // observed warmup frame).
        // Reads the device directly rather than through the decode path's cache: this runs on
        // the caller's thread (see the class remarks), and the cache fields belong to the
        // consumer thread. Once per session, so there is nothing to save here anyway.
        (_awaitingFirstFullAnalogFrame, _digitalEnabledAtStart) = EnabledInputs(_host.SnapshotChannels());
        _suppressedWarmupFrameCount = 0;

        // Re-arm the cross-session leftover guard against the counter value this session
        // inherits. Only for firmware that latches frames is the window a number of sample
        // periods, and is the first frame of an instance's first session held and judged against
        // the next one: on other firmware both would cost samples or time for nothing.
        _frameGate.BeginSession(
            timestampFrequency,
            streamingFrequencyHz,
            deviceLatchesFrames: DeviceLatchesFramesAcrossSessions());
        Interlocked.Exchange(ref _discardedStreamFrameCount, 0);
        Interlocked.Exchange(ref _admittedStreamFrameCount, 0);
        lock (_failureLock)
        {
            Interlocked.Exchange(ref _decodeFailureCount, 0);
            Interlocked.Increment(ref _sessionGeneration);
        }
    }

    /// <summary>
    /// Handles a streaming data frame: screens out the frames the device should not have sent,
    /// then re-raises the frame for raw-frame consumers and, while streaming, decodes it into
    /// per-channel samples that drive <see cref="IChannel.SampleReceived"/>.
    /// </summary>
    /// <remarks>
    /// Screening covers both consumer paths, which is the whole point of issue #425. The
    /// per-channel decode has guarded against the firmware's malformed leading frame since
    /// issue #351, but the raw <see cref="DaqifiDevice.MessageReceived"/> event was still handed
    /// the frame verbatim — and that is the path most callers actually use, including the
    /// example CLI, whose offline export inferred a channel count of one from it and truncated
    /// every sample that followed. Whatever is unfit for the decoded path is unfit for the raw
    /// one; both are now gated together, and every drop is reported through
    /// <see cref="DaqifiStreamingDevice.StreamFrameDiscarded"/>.
    /// </remarks>
    /// <param name="message">The streaming message from the device.</param>
    internal void ProcessFrame(DaqifiOutMessage message)
    {
        // Read before anything else: a frame belongs to the session that was running when it
        // arrived, and a subscriber can end that session partway through delivering it.
        var generation = Interlocked.Read(ref _sessionGeneration);

        if (_host.IsStreaming && _frameGate.IsValidating && _frameGate.HoldIfAmbiguous(message))
        {
            return;
        }

        if (_host.IsStreaming && _frameGate.IsValidating && _frameGate.IsLeftoverFromPreviousSession(message))
        {
            RaiseStreamFrameDiscarded(
                StreamFrameDiscardReason.StaleLeftoverFrame,
                message,
                CountAnalogValues(message),
                GetActiveAnalogChannels().Length);
            return;
        }

        if (_host.IsStreaming && _frameGate.IsAwaitingFirstFramePair)
        {
            AdmitFirstFrameOfSession(message, generation);
            return;
        }

        _frameGate.TrackFrame(message.MsgTimeStamp);

        // Only decode into channel samples while an app-driven stream is active. A stray frame
        // that arrives outside a streaming session is still re-raised but not decoded.
        if (!_host.IsStreaming)
        {
            _host.RaiseRawStreamFrame(message);
            return;
        }

        EmitStreamFrame(message, generation);
    }

    /// <summary>
    /// Runs a frame that cannot be judged without its neighbor through the gate's
    /// hold-and-compare guard, and acts on its verdict.
    /// </summary>
    /// <remarks>
    /// Nothing reaches a consumer until the gate releases it, raw-frame consumers included: a
    /// frame the device latched before the session began is as unusable to them as it is to the
    /// decoded path (issue #425). The release delivers the held frame first, so it — not its
    /// successor — anchors the session clock, exactly as it would have had the gate never held
    /// it.
    /// </remarks>
    /// <param name="message">The frame that just arrived.</param>
    /// <param name="generation">The session generation the frame arrived under.</param>
    private void AdmitFirstFrameOfSession(DaqifiOutMessage message, long generation)
    {
        switch (_frameGate.AdmitFirstFrameOfSession(message, out var heldFrame))
        {
            case StreamFrameAdmission.Hold:
                return;

            case StreamFrameAdmission.DiscardHeldFrame:
                ReportHeldFrameDiscarded(heldFrame!);
                return;

            case StreamFrameAdmission.DiscardHeldFrameAndReleaseThisOne:
                ReportHeldFrameDiscarded(heldFrame!);
                DeliverSecondOfReleasedPair(message, generation);
                return;

            default: // StreamFrameAdmission.ReleaseHeldFrameThenThisOne
                EmitStreamFrame(heldFrame!, generation);
                DeliverSecondOfReleasedPair(message, generation);
                return;
        }
    }

    private void ReportHeldFrameDiscarded(DaqifiOutMessage heldFrame) =>
        RaiseStreamFrameDiscarded(
            StreamFrameDiscardReason.StaleLeftoverFrame,
            heldFrame,
            CountAnalogValues(heldFrame),
            GetActiveAnalogChannels().Length);

    /// <summary>
    /// Delivers the second frame of a released pair, unless a subscriber to the first one ended
    /// the session they both belong to.
    /// </summary>
    /// <remarks>
    /// Both frames arrived before any subscriber saw the first, but a subscriber that stops, or
    /// stops and starts again, from inside a <see cref="IChannel.SampleReceived"/> or
    /// <see cref="DaqifiStreamingDevice.StreamFrameDecoded"/> handler has ended that session by
    /// the time the second is due. Delivered anyway, the second would reach the decoded path
    /// after the stop returned, or become the first reading of the new acquisition. So it is
    /// treated as the frame it now is: one that arrived while not streaming (re-raised for raw
    /// consumers, not decoded), or one left over from the previous session (withheld and
    /// reported). Its counter value is already tracked, so a new session's leftover guard
    /// measures from it.
    /// </remarks>
    /// <param name="message">The second frame of the pair.</param>
    /// <param name="generation">The session generation both frames were admitted under.</param>
    private void DeliverSecondOfReleasedPair(DaqifiOutMessage message, long generation)
    {
        if (Interlocked.Read(ref _sessionGeneration) != generation)
        {
            RaiseStreamFrameDiscarded(
                StreamFrameDiscardReason.StaleLeftoverFrame,
                message,
                CountAnalogValues(message),
                GetActiveAnalogChannels().Length);
            return;
        }

        if (!_host.IsStreaming)
        {
            _host.RaiseRawStreamFrame(message);
            return;
        }

        EmitStreamFrame(message, generation);
    }

    /// <summary>
    /// Whether the session a frame arrived under is still the one running: no stop since, and no
    /// new session begun.
    /// </summary>
    /// <remarks>
    /// Checked after every subscriber call made while delivering a frame. A handler on the
    /// consumer thread can stop streaming, or stop and start again, from inside the very frame
    /// being delivered; what is left of that frame then belongs to an ended session, and nothing
    /// more of it is delivered.
    /// </remarks>
    /// <param name="generation">The session generation the frame arrived under.</param>
    private bool IsSessionStillRunning(long generation)
        => _host.IsStreaming && Interlocked.Read(ref _sessionGeneration) == generation;

    /// <summary>
    /// Whether this device's firmware is in the range that latches the last frame of a stopped
    /// session and emits it into the next one (below
    /// <see cref="FirstFirmwareWithoutFrameLatch"/>).
    /// </summary>
    /// <remarks>
    /// A device that reports no parseable version is treated as fixed firmware and is not
    /// guarded. That is the same version string
    /// <see cref="DaqifiDevice.IsFirmwareVersionSupported"/> reads, and it reports false on an
    /// unparseable version too, so a device whose version cannot be parsed is already outside
    /// the supported contract; holding its first frame would buy it nothing and would cost a
    /// sample period on every connection that has not reported a version yet.
    /// </remarks>
    private bool DeviceLatchesFramesAcrossSessions()
        => FirmwareVersion.TryParse(_host.Metadata.FirmwareVersion, out var firmware)
            && firmware < FirstFirmwareWithoutFrameLatch;

    /// <summary>
    /// Delivers a frame that has cleared <see cref="_frameGate"/>: re-raises it for raw-frame
    /// consumers and decodes it into per-channel samples.
    /// </summary>
    /// <remarks>
    /// The firmware's malformed leading frame (issue #351) is caught here rather than by the
    /// gate, because it needs the enabled-channel count and because what it costs is narrower:
    /// the frame still belongs to this session. Such a frame is withheld from raw consumers — they
    /// read <c>AnalogInData</c> straight off it, so there is no way to hand it over safely — and
    /// it yields no per-channel samples, digital ones included (issue #1093), but its timestamp
    /// still anchors the session clock and still feeds gap detection.
    /// </remarks>
    /// <param name="message">The frame to deliver.</param>
    /// <param name="generation">The session generation the frame arrived under.</param>
    private void EmitStreamFrame(DaqifiOutMessage message, long generation)
    {
        var admitted = Interlocked.Increment(ref _admittedStreamFrameCount);

        var suppressAnalog = false;
        var analogValueCount = 0;
        var enabledAnalogChannelCount = 0;

        if (_awaitingFirstFullAnalogFrame)
        {
            suppressAnalog = ShouldSuppressPartialAnalog(
                message, admitted == 1, out analogValueCount, out enabledAnalogChannelCount);
        }

        if (suppressAnalog)
        {
            // The counts reported here are the very ones the suppression decision was made on,
            // not a fresh reading: channel enablement can change from another thread, and a
            // discard whose reported numbers disagree with the reason it was discarded would
            // make the telemetry harder to trust than no telemetry at all.
            RaiseStreamFrameDiscarded(
                StreamFrameDiscardReason.PartialAnalogFrame,
                message,
                analogValueCount,
                enabledAnalogChannelCount);
        }
        else
        {
            // #1186: a damaged packed list can contain the start of the next packet. Once
            // one count is impossible, even the apparently valid entries have no reliable
            // channel positions. Check before publishing *any* of it, including the raw event.
            // The same goes for a mask that does not fit the values it describes (#1255).
            if (HasImpossibleAdcCount(message) || HasUnusableAnalogMask(message))
            {
                RaiseStreamFrameDiscarded(
                    StreamFrameDiscardReason.InvalidAnalogData,
                    message,
                    CountAnalogValues(message),
                    GetActiveAnalogChannels().Length);

                // Keep an independent digital port snapshot. Never edit the caller's protobuf
                // object, and do not let a discard handler pass this data into a new session.
                if (message.DigitalData.Length == 0 || !IsSessionStillRunning(generation))
                {
                    return;
                }

                message = message.Clone();
                message.AnalogInData.Clear();
                message.AnalogInDataFloat.Clear();
                message.AnalogInDataTs.Clear();
                message.AnalogInDataMask = 0;
            }

            // Preserve the raw-frame MessageReceived event so existing consumers that hand-demux
            // the protobuf frame keep working unchanged.
            _host.RaiseRawStreamFrame(message);
        }

        // A raw-frame or discard subscriber can end the session from its handler. Decoded now,
        // the frame would anchor the new session's clock and reach its sample subscribers.
        if (!IsSessionStillRunning(generation))
        {
            return;
        }

        StreamFrameDecodedEventArgs? decoded = null;
        Exception? failure = null;
        try
        {
            decoded = DecodeStreamFrame(message, suppressAnalog, generation, ref failure);
        }
        catch (Exception ex)
        {
            // A single malformed frame must never tear down the stream or starve other
            // consumers; decoding is best-effort per frame. That isolation stays exactly as it
            // was — the frame is dropped and the loop continues — but it is no longer silent
            // (issue #378): a decode that throws on every frame yields no samples, which used
            // to be indistinguishable from a device sending nothing at all.
            failure = ex;
        }

        // Once per frame, whether it failed to decode or a SampleReceived subscriber threw on it
        // (issue #1305). Both the counter and the (throttled) event are observation only; neither
        // changes what happens to this frame or the next one.
        if (failure != null)
        {
            ReportFailure(failure, generation);
        }

        // Outside the try: the frame is done, and what a subscriber does with it is not a decode
        // failure. The device isolates subscriber exceptions, so nothing here can reach the
        // consumer loop. A frame whose decode threw raises nothing: not all of it was published.
        // Nor does one whose session a subscriber ended while it was being delivered: it is not
        // the running session's frame, and a handler that replaced its subscriber from the
        // callback would otherwise be handed the previous session's data.
        if (decoded != null && IsSessionStillRunning(generation))
        {
            _host.RaiseStreamFrameDecoded(decoded);
        }
    }

    /// <summary>
    /// Counts and reports what went wrong on a frame, unless a new session has begun since the frame
    /// arrived: that session's counter, throttle and subscribers are not for the old one's failures.
    /// After a stop alone it is still reported.
    /// </summary>
    /// <param name="failure">What went wrong.</param>
    /// <param name="generation">The session generation the frame arrived under.</param>
    private void ReportFailure(Exception failure, long generation)
    {
        Action? report = null;
        bool isCurrent;
        lock (_failureLock)
        {
            isCurrent = Interlocked.Read(ref _sessionGeneration) == generation;
            if (isCurrent)
            {
                Interlocked.Increment(ref _decodeFailureCount);
                report = _host.PrepareStreamDecodeFailure(failure);
            }
        }

        if (!isCurrent)
        {
            DiagnosticGuard.SafeTrace(() =>
                $"[{nameof(StreamFrameDecoder)}] A frame of a session that has since been replaced failed: {failure}");
            return;
        }

        // The subscribers were picked in the step above, so one that a new session adds from here on
        // does not get this.
        report?.Invoke();
    }

    /// <summary>
    /// Checks the wire representation, independently of enabled-channel count, calibration
    /// and engineering units. Short frames are valid during changes to the channel mask.
    /// </summary>
    private bool HasImpossibleAdcCount(DaqifiOutMessage message)
    {
        var counts = message.AnalogInData;
        if (counts.Count == 0)
        {
            return false;
        }

        // Firmware v3.9.1, services/streaming.c: MC12b is unsigned, AD7609 is signed
        // 18-bit but the test-pattern and pipeline modes also emit unsigned codes.
        // NQ2 and unidentified boards use the protocol's 24-bit ceiling (field 2 of
        // DaqifiOutMessage.proto), allowing either signed or unsigned converters. The
        // fallback FullScaleCount when status omits the resolution is not a wire limit.
        var (minimum, maximum) = _host.Metadata.DeviceType switch
        {
            DeviceType.Nyquist1 => (0, 4095),
            DeviceType.Nyquist3 => (-131072, 262143),
            _ => (-8388608, 16777215)
        };

        for (var i = 0; i < counts.Count; i++)
        {
            var value = counts[i];
            if (value < minimum || value > maximum)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a frame says which channels its analog values belong to, but not in a way that fits
    /// them. Its values are known to be incomplete, so taking them by position would put some on
    /// the wrong channel.
    /// </summary>
    private bool HasUnusableAnalogMask(DaqifiOutMessage message)
    {
        var mask = message.AnalogInDataMask;
        var valueCount = CountAnalogValues(message);
        return mask != 0
            && valueCount != 0
            && !AnalogDataMask.Fits(mask, valueCount, GetActiveAnalogChannels().Length);
    }

    /// <summary>
    /// Decides whether a leading frame's analog payload is the firmware's malformed warmup frame
    /// (issue #351): fewer analog values than there are enabled analog channels. Disarms the
    /// guard on the first analog-bearing frame that is not short, or once
    /// <see cref="MaxSuppressedWarmupFrames"/> have been suppressed.
    /// </summary>
    /// <remarks>
    /// The comparison below has to stay a "fewer than" rather than an equality against one. The
    /// malformed frame's width follows the enabled channel mask instead of a fixed shape — on a
    /// bench Nq1 at 3.7.2 it ran from 1 value up to 7 for a sixteen-channel capture (see
    /// <see cref="StreamFrameDiscardReason.PartialAnalogFrame"/> and issue #544). Narrowing this
    /// to <c>analogValueCount == 1</c> would pass a 7-value leading frame straight through on a
    /// wide capture, reintroducing issue #351 at a width plausible enough to go unnoticed.
    /// <para>
    /// A frame whose <c>analog_in_data_mask</c> says which channels it holds is withheld here too.
    /// Its values could be assigned, but a consumer that takes its layout from the first frame it
    /// sees (issue #425) would still lose the missing channel for the whole capture.
    /// </para>
    /// </remarks>
    /// <param name="message">The frame about to be delivered.</param>
    /// <param name="isFirstFrame">Whether this is the first frame admitted by the session gate.</param>
    /// <param name="analogValueCount">The number of analog values the frame carried.</param>
    /// <param name="enabledAnalogChannelCount">
    /// The number of enabled analog channels the decision was made against. Handed back so the
    /// discard event reports the same numbers the decision used rather than re-reading channel
    /// state that another thread may have changed in between.
    /// </param>
    /// <returns><c>true</c> when the frame's analog values must be withheld.</returns>
    private bool ShouldSuppressPartialAnalog(
        DaqifiOutMessage message,
        bool isFirstFrame,
        out int analogValueCount,
        out int enabledAnalogChannelCount)
    {
        analogValueCount = CountAnalogValues(message);
        enabledAnalogChannelCount = 0;

        // Mixed Nyquist inputs share a trigger, but the first one can carry only the
        // digital snapshot (#1175). Never wait for analog at the expense of a sub-rate
        // stream: keep every later digital-only frame and any independently timed event.
        if (analogValueCount == 0 && (!isFirstFrame || !_digitalEnabledAtStart
            || message.DigitalData.Length == 0 || message.DigitalDataTs.Count != 0))
        {
            return false;
        }

        enabledAnalogChannelCount = GetActiveAnalogChannels().Length;
        if (enabledAnalogChannelCount > 0
            && analogValueCount < enabledAnalogChannelCount
            && _suppressedWarmupFrameCount < MaxSuppressedWarmupFrames)
        {
            _suppressedWarmupFrameCount++;
            return true;
        }

        _awaitingFirstFullAnalogFrame = false;
        return false;
    }

    /// <summary>
    /// The number of analog values a frame carries, from whichever payload it used. Supported
    /// firmware always fills the raw-count payload; the float payload is read only because the
    /// protocol still defines it.
    /// </summary>
    private static int CountAnalogValues(DaqifiOutMessage message) =>
        message.AnalogInDataFloat.Count > 0
            ? message.AnalogInDataFloat.Count
            : message.AnalogInData.Count;

    /// <summary>
    /// Counts a withheld frame and asks the device to raise
    /// <see cref="DaqifiStreamingDevice.StreamFrameDiscarded"/> for it.
    /// </summary>
    /// <remarks>
    /// The increment happens before the event is raised, so a handler that reads
    /// <see cref="DaqifiStreamingDevice.DiscardedStreamFrameCount"/> sees a total that already
    /// includes the frame it is being told about — a documented guarantee.
    /// </remarks>
    /// <param name="reason">Why the frame was withheld.</param>
    /// <param name="frame">The withheld frame, or null if its timestamp was torn.</param>
    /// <param name="analogValueCount">The number of analog values the frame carried.</param>
    /// <param name="enabledAnalogChannelCount">
    /// The number of enabled analog channels to report. Passed in rather than re-derived so it
    /// is the same reading the discard decision was made against.
    /// </param>
    private void RaiseStreamFrameDiscarded(
        StreamFrameDiscardReason reason,
        DaqifiOutMessage? frame,
        int analogValueCount,
        int enabledAnalogChannelCount)
    {
        Interlocked.Increment(ref _discardedStreamFrameCount);

        _host.RaiseStreamFrameDiscarded(new StreamFrameDiscardedEventArgs(
            reason, frame?.MsgTimeStamp ?? 0, analogValueCount, enabledAnalogChannelCount));
    }

    internal void ReportTornFrame(int analogCount)
    {
        if (_host.IsStreaming)
        {
            RaiseStreamFrameDiscarded(StreamFrameDiscardReason.TornFrame, null, analogCount, GetActiveAnalogChannels().Length);
        }
    }

    /// <summary>
    /// Decodes a streaming frame into per-channel samples: selects the active channels in
    /// device order, chooses the correct value source (the frame's raw ADC counts, scaled via
    /// calibration, or the already-scaled floats it carries instead), unpacks digital bits, and
    /// pushes a sample to each channel.
    /// </summary>
    /// <param name="message">The streaming message to decode.</param>
    /// <param name="isWarmupFrame">
    /// When <c>true</c>, the frame is the firmware's malformed warmup frame (issue #351) and no
    /// samples are decoded from it. Its analog payload is malformed, and its digital payload is
    /// withheld too, so that the first time point of an analog-and-digital session is complete
    /// rather than digital-only (issue #1093). Nothing is lost: the same digital state arrives
    /// one sample period later in the first full frame. The frame's (normal one-period)
    /// timestamp still anchors the session clock and still feeds gap detection.
    /// </param>
    /// <returns>
    /// The frame to report through <see cref="DaqifiStreamingDevice.StreamFrameDecoded"/>, or
    /// <c>null</c> when there is none to report: no subscriber, a warmup frame, or a frame with no
    /// analog or digital payload.
    /// </returns>
    /// <param name="generation">
    /// The session generation the frame arrived under. A subscriber that ends that session stops
    /// the frame's remaining samples.
    /// </param>
    /// <param name="subscriberError">
    /// Receives the first exception a <see cref="IChannel.SampleReceived"/> subscriber threw. The
    /// frame is still delivered in full to everyone else.
    /// </param>
    private StreamFrameDecodedEventArgs? DecodeStreamFrame(
        DaqifiOutMessage message, bool isWarmupFrame, long generation, ref Exception? subscriberError)
    {
        var hasFloat = message.AnalogInDataFloat.Count > 0;
        var hasRawAnalog = message.AnalogInData.Count > 0;
        var hasDigital = message.DigitalData.Length > 0;

        if (!hasFloat && !hasRawAnalog && !hasDigital)
        {
            return null;
        }

        // Snapshot channels once: the consumer thread that repopulates channels is the same
        // thread that runs this decode, so the structure is stable for the duration of the call.
        // Both views are read after a single refresh so this frame's analog and digital decodes
        // are guaranteed to be describing the same set of channels.
        RefreshChannelCacheIfStale();
        var channels = _cachedChannels;
        var activeAnalog = _cachedActiveAnalogChannels;

        // Reconstruct a host timestamp from the device tick counter (rollover-aware) and carry
        // the raw device tick value through to each decoded sample.
        var deviceTimestamp = message.MsgTimeStamp;
        var timestampResult = _timestampProcessor.ProcessTimestamp(StreamTimestampKey, deviceTimestamp);
        var hostTimestamp = timestampResult.Timestamp;
        if (timestampResult.IsFirstMessage)
        {
            _sessionStart = hostTimestamp;
        }

        // Flag dropped samples from the device-clock delta (immune to host arrival jitter).
        // Isolate subscriber exceptions (the device does that) so a throwing GapDetected handler
        // cannot skip the per-channel decode below — which the per-frame catch in EmitStreamFrame
        // would then drop.
        var isGap = _gapDetector.IsGap(timestampResult.SecondsBetweenMessages);

        // A pause of about a whole counter period looks like a usual step, so nothing was reported at it. The time moves at
        // this frame, and this is the first moment that anybody can know of the pause.
        var unreportedSeconds = _hasReportedLongPause ? 0 : timestampResult.CorrectionSeconds;
        // Before the event, because a subscriber can begin a new session.
        _hasReportedLongPause = timestampResult.IsAfterLongPause
            && (_hasReportedLongPause || (isGap && timestampResult.CanBeTheLongPause));
        if (isGap || unreportedSeconds > 0)
        {
            _host.RaiseGapDetected(new TimestampGapEventArgs(
                hostTimestamp, timestampResult.SecondsBetweenMessages + unreportedSeconds, deviceTimestamp));
        }

        // The warmup frame stops here, after it has anchored the clock and fed gap detection.
        // Decoding its digital payload alone would start every analog-and-digital session with
        // a digital-only time point (issue #1093).
        if (isWarmupFrame)
        {
            return null;
        }

        // Collected only for a subscriber: it costs a list and a pair per sample, on every frame.
        var published = _host.HasStreamFrameDecodedSubscribers ? new List<LiveSample>() : null;

        if (hasFloat || hasRawAnalog)
        {
            DecodeAnalog(message, activeAnalog, hostTimestamp, deviceTimestamp, hasFloat, published, generation, ref subscriberError);
        }

        if (hasDigital)
        {
            DecodeDigital(message, channels, hostTimestamp, deviceTimestamp, published, generation, ref subscriberError);
        }

        return published == null
            ? null
            : new StreamFrameDecodedEventArgs(
                hostTimestamp, deviceTimestamp, published.AsReadOnly(), _host.Metadata.Health);
    }

    /// <summary>
    /// Brings <see cref="_cachedChannels"/> and <see cref="_cachedActiveAnalogChannels"/> up to
    /// date if the device's channel state has moved since they were built.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The version is read <em>before</em> the snapshot, deliberately. A channel change landing
    /// between the two reads then leaves the cache carrying newer contents under an older
    /// version, so the next frame simply rebuilds — the cost of a redundant rebuild. Reading it
    /// afterwards would do the opposite and stamp a pre-change snapshot with the post-change
    /// version, which no later frame could ever detect: analog values would keep being mapped
    /// onto the channels that were enabled before the change, silently.
    /// </para>
    /// <para>
    /// Consumer-thread only, like the rest of the decode path. <see cref="BeginSession"/> runs
    /// on the caller's thread and deliberately does not touch these fields.
    /// </para>
    /// </remarks>
    private void RefreshChannelCacheIfStale()
    {
        var version = _host.ChannelStateVersion;
        if (version == _cachedChannelStateVersion)
        {
            return;
        }

        var channels = _host.SnapshotChannels();

        var activeAnalogCount = 0;
        foreach (var channel in channels)
        {
            if (channel.IsEnabled && channel is AnalogChannel)
            {
                activeAnalogCount++;
            }
        }

        var activeAnalog = activeAnalogCount == 0
            ? Array.Empty<AnalogChannel>()
            : new AnalogChannel[activeAnalogCount];

        var index = 0;
        foreach (var channel in channels)
        {
            if (channel.IsEnabled && channel is AnalogChannel analog)
            {
                activeAnalog[index++] = analog;
            }
        }

        // The device streams one value per enabled analog channel, ordered by channel number,
        // not by activation order — so re-derive that ordering here.
        Array.Sort(activeAnalog, static (a, b) => a.ChannelNumber.CompareTo(b.ChannelNumber));

        _cachedChannels = channels;
        _cachedActiveAnalogChannels = activeAnalog;
        _cachedChannelStateVersion = version;
    }

    /// <summary>
    /// The enabled analog channels in device order, refreshing the cache if it is stale.
    /// </summary>
    private AnalogChannel[] GetActiveAnalogChannels()
    {
        RefreshChannelCacheIfStale();
        return _cachedActiveAnalogChannels;
    }

    /// <summary>
    /// Which input types are enabled at session start, from one channel snapshot.
    /// </summary>
    private static (bool Analog, bool Digital) EnabledInputs(IReadOnlyList<IChannel> channels)
    {
        var analog = false;
        var digital = false;
        foreach (var channel in channels)
        {
            analog |= channel is AnalogChannel { IsEnabled: true };
            digital |= channel is DigitalChannel { IsEnabled: true };
        }
        return (analog, digital);
    }

    /// <summary>
    /// Maps a frame's analog values to the enabled analog channels, in ascending channel order,
    /// leaving out the ones a short frame's <c>analog_in_data_mask</c> says are missing.
    /// A frame carrying raw ADC counts is scaled per channel via
    /// <see cref="IAnalogChannel.GetScaledValue"/> — this is what every supported firmware
    /// sends, on every transport. A frame carrying pre-scaled floats is used as-is; the
    /// protocol still defines that payload, but no supported firmware fills it.
    /// </summary>
    /// <param name="message">The frame being decoded.</param>
    /// <param name="activeAnalog">
    /// The enabled analog channels already ordered by channel number — the order the device
    /// streams values in. Supplied by <see cref="GetActiveAnalogChannels"/> rather than derived
    /// here, so the filter and the sort happen when channels change instead of per frame.
    /// </param>
    /// <param name="hostTimestamp">The reconstructed host timestamp for this frame.</param>
    /// <param name="deviceTimestamp">The frame's raw device tick value.</param>
    /// <param name="hasFloat">
    /// Whether the frame carries pre-scaled floats rather than raw counts. False for every frame
    /// supported firmware sends; kept because the protocol still defines the float payload.
    /// </param>
    /// <param name="published">Collects each sample once it is published; <c>null</c> for none.</param>
    /// <param name="generation">The session generation the frame arrived under.</param>
    /// <param name="subscriberError">See <see cref="DecodeStreamFrame"/>.</param>
    private void DecodeAnalog(
        DaqifiOutMessage message,
        AnalogChannel[] activeAnalog,
        DateTime hostTimestamp,
        uint deviceTimestamp,
        bool hasFloat,
        List<LiveSample>? published,
        long generation,
        ref Exception? subscriberError)
    {
        var dataCount = hasFloat ? message.AnalogInDataFloat.Count : message.AnalogInData.Count;
        var count = Math.Min(dataCount, activeAnalog.Length);
        var mask = message.AnalogInDataMask;
        var isMasked = mask != 0;

        for (var i = 0; i < count; i++)
        {
            // A GapDetected or SampleReceived subscriber may have ended the session.
            if (!IsSessionStillRunning(generation))
            {
                return;
            }

            var position = isMasked ? AnalogDataMask.TakeNextPosition(ref mask) : i;
            if (position >= activeAnalog.Length)
            {
                // The channels changed after the mask was checked against them.
                return;
            }

            var channel = activeAnalog[position];
            double scaled;
            int? raw;

            if (hasFloat)
            {
                // The frame carried volts already; no raw ADC count to report. Defensive:
                // no supported firmware fills this payload.
                scaled = message.AnalogInDataFloat[i];
                raw = null;
            }
            else
            {
                // The normal path: a raw ADC count, scaled by this channel's calibration.
                var rawValue = message.AnalogInData[i];
                scaled = channel.GetScaledValue(rawValue);
                raw = rawValue;
            }

            // The engineering-unit conversion, if the caller configured one. Stamped onto the
            // sample rather than applied to its Value: the volts stay readable next to the
            // converted reading, and nothing about the sample is mutated after the fact. Read
            // per sample because scaling can change at any time without a channel-state version
            // bump, which is what the cached channel array keys off (#501).
            var sample = new DataSample(hostTimestamp, scaled, raw, deviceTimestamp)
            {
                Scaling = channel.Scaling,
                SessionStart = _sessionStart
            };
            var thrown = channel.SetActiveSample(sample);
            subscriberError ??= thrown;
            published?.Add(new LiveSample(channel, sample));
        }
    }

    /// <summary>
    /// Unpacks a frame's digital byte(s) into per-channel high/low samples for every enabled
    /// digital channel. The firmware streams the whole DIO port as a raw pin-state
    /// snapshot (the wire-level DIO enable is global, not per pin), so a channel's bit
    /// position is its channel number — bit <c>n</c> lives at byte <c>n / 8</c>, bit
    /// <c>n % 8</c> (LSB first) — independent of which channels the client has enabled.
    /// Direction is not consulted. The firmware reads the pin back, not the direction
    /// register, so the bit is the pin's true state for a driven output exactly as it is for
    /// an input — measured on an Nq1 (fw 3.8.0) with all 16 pins driven to 0xAAAA (#901).
    /// Channels whose number lies beyond the payload get no sample rather than a bogus "low"
    /// reading.
    /// </summary>
    private void DecodeDigital(
        DaqifiOutMessage message,
        IReadOnlyList<IChannel> channels,
        DateTime hostTimestamp,
        uint deviceTimestamp,
        List<LiveSample>? published,
        long generation,
        ref Exception? subscriberError)
    {
        var digitalData = message.DigitalData;
        var bitCount = digitalData.Length * 8;

        foreach (var channel in channels)
        {
            if (channel is not DigitalChannel { IsEnabled: true } digital)
            {
                continue;
            }

            var bitIndex = channel.ChannelNumber;
            if (bitIndex >= bitCount)
            {
                continue;
            }

            // A GapDetected or SampleReceived subscriber may have ended the session.
            if (!IsSessionStillRunning(generation))
            {
                return;
            }

            var bit = (digitalData[bitIndex / 8] & (1 << (bitIndex % 8))) != 0;

            var sample = new DataSample(hostTimestamp, bit ? 1.0 : 0.0, bit ? 1 : 0, deviceTimestamp)
            {
                SessionStart = _sessionStart
            };
            var thrown = digital.SetActiveSample(sample);
            subscriberError ??= thrown;
            published?.Add(new LiveSample(digital, sample));
        }
    }
}
