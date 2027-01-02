using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Capabilities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The channels a device has: the list, the one lock every path takes to change it, and the
/// version that moves when it does. Extracted from <see cref="DaqifiDevice"/> (issue #480), which
/// keeps the public surface.
/// </summary>
/// <remarks>
/// <para>
/// There is one lock, and it is reentrant. Status messages, the capability document and the
/// channel commands all change the same channels, so a second lock would let one of them act on a
/// state another is replacing (#409).
/// </para>
/// <para>
/// Nothing here raises an event. The methods that change the list return what the device has to
/// announce, and it does so after they return, when the lock is free.
/// </para>
/// </remarks>
internal sealed class ChannelSet
{
    private readonly ILogger _logger;
    private readonly Func<string> _deviceName;
    private readonly Func<DeviceMetadata> _metadata;

    private readonly List<IChannel> _channels = new();

    // Guards structural access to _channels: the consumer thread repopulates it
    // (Clear/Add in Populate) while caller threads fold over a snapshot for the
    // device-level channel-management API.
    private readonly Lock _lock = new();

    // Backing counter for Version. Interlocked because it is bumped from whichever
    // thread changed a channel and read from the message-consumer thread.
    private long _version;

    // Translates a status frame's channel description into channel instances. Stateless, so
    // it is built once per device and reused for every population.
    private readonly StatusChannelPopulator _populator;

    // The document the channels were last described from, so a status message describes only what
    // is new to it. Guarded by _lock.
    private CapabilityDocument? _describedBy;

    /// <summary>Creates the empty channel set of one device.</summary>
    /// <param name="logger">The device's logger.</param>
    /// <param name="deviceName">Reads the device's current name, for log lines.</param>
    /// <param name="metadata">
    /// Reads the device's current metadata. Called with the lock held, so it must not take a lock
    /// that is held while a channel is changed.
    /// </param>
    internal ChannelSet(ILogger logger, Func<string> deviceName, Func<DeviceMetadata> metadata)
    {
        _logger = logger;
        _deviceName = deviceName;
        _metadata = metadata;
        _populator = new StatusChannelPopulator(logger, deviceName);
    }

    /// <summary>A live view of the list. Reading it does not take the lock.</summary>
    internal IReadOnlyList<IChannel> Channels => _channels.AsReadOnly();

    /// <inheritdoc cref="DaqifiDevice.GetChannelsSnapshot"/>
    internal IReadOnlyList<IChannel> Snapshot()
    {
        lock (_lock)
        {
            return _channels.ToArray();
        }
    }

    /// <summary>
    /// A counter that changes whenever the set of channels, or any of their enabled
    /// states, changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Lets a caller that would otherwise re-derive something from <see cref="DaqifiDevice.Channels"/> on
    /// every frame cache that derivation instead and rebuild it only when this value moves. The
    /// streaming decoder does exactly that with the sorted set of active analog channels, which
    /// it used to snapshot, filter and sort a thousand times a second for a set that changes
    /// when someone configures the device (issue #490).
    /// </para>
    /// <para>
    /// It is a change token, not a count: only inequality with a previously observed value is
    /// meaningful. Read it <em>before</em> taking the snapshot you intend to cache — a change
    /// landing in between then makes the cached value merely stale-by-one-frame rather than
    /// stale forever.
    /// </para>
    /// </remarks>
    internal long Version => Interlocked.Read(ref _version);

    /// <summary>
    /// Bumps <see cref="Version"/>. Subscribed to every channel in the set,
    /// so that every change of <see cref="IChannel.IsEnabled"/> invalidates the same caches that
    /// <see cref="Populate"/> does.
    /// </summary>
    private void OnChannelEnablementChanged() => Interlocked.Increment(ref _version);

    /// <summary>
    /// Whether <paramref name="updated"/> holds a different set of channel instances, in a
    /// different order, from <paramref name="current"/>.
    /// </summary>
    /// <remarks>
    /// Instance identity, not <c>(type, number)</c> identity. Two channels can carry the same
    /// number and type and still be different objects — the populator builds a new one whenever
    /// it cannot reuse the old — and anything caching the old instance would keep writing
    /// samples into a channel the device has replaced.
    /// </remarks>
    private static bool MembershipChanged(List<IChannel> current, List<IChannel> updated)
    {
        if (current.Count != updated.Count)
        {
            return true;
        }

        for (var i = 0; i < current.Count; i++)
        {
            if (!ReferenceEquals(current[i], updated[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs <paramref name="action"/> under the same lock that guards structural access to
    /// <see cref="_channels"/> and the status-driven <c>IsEnabled</c> resync in
    /// <see cref="Populate"/>. A subclass's channel-management API (e.g.
    /// enable/disable) should mutate <see cref="IChannel.IsEnabled"/> and compute any derived
    /// outbound state (an ADC/DIO enable mask) inside this critical section, so a concurrent
    /// status frame on the consumer thread cannot interleave between the mutation and the
    /// read that derives the mask — which would send a mask computed from a value the status
    /// frame is about to overwrite (#409). Callers must perform blocking I/O (e.g. <c>Send</c>)
    /// outside this method; the lock is reentrant, so calling <see cref="Snapshot"/>
    /// from within <paramref name="action"/> is safe.
    /// </summary>
    internal void WithLock(Action action)
    {
        lock (_lock)
        {
            action();
        }
    }

    /// <summary>
    /// Applies a status message's channel description to the list. See
    /// <see cref="DaqifiDevice.PopulateChannelsFromStatus"/>.
    /// </summary>
    /// <returns>The channels after this status, and how many of each kind it reported.</returns>
    internal (IChannel[] Channels, int AnalogCount, int DigitalCount) Populate(DaqifiOutMessage message)
    {
        int analogCount;
        int digitalCount;
        IChannel[] channelsSnapshot;

        // Repopulate under the channels lock so a caller folding over a snapshot on
        // another thread (the device-level channel-management API) never observes a
        // half-cleared or torn list. The mapping itself runs inside the lock exactly as it
        // did before the extraction — it reads the current channels to reuse them in place.
        lock (_lock)
        {
            var updatedChannels = new List<IChannel>();

            (analogCount, digitalCount) =
                _populator.Populate(message, _channels, updatedChannels, CustomBoardDocument(_metadata()));

            // Analog-output (DAC) channels are described only by the capability document —
            // the protobuf declares analog_out_port_num/_res/_range but the firmware never
            // fills them in — so a status message says nothing about them and must not be read
            // as "this device has none". Carry the modelled ones across untouched, in the same
            // order, so the membership comparison below still sees no change.
            //
            // Their lifetime is the document's: metadata is updated from this same message
            // before we get here, so a reconnect that lands this instance on a *different*
            // known board has already dropped the document it read from the previous one, and
            // the channels it described go with it rather than lingering as another board's
            // DACs.
            var document = _metadata().CapabilityDocument;
            if (document is not null)
            {
                CarryForwardAnalogOutputChannels(_channels, updatedChannels);
            }

            // A channel the document has already described keeps what it has: the caller may have
            // cleared its unit since.
            var isSameDocument = ReferenceEquals(document, _describedBy);
            CapabilityChannelDescriptions.Apply(
                isSameDocument ? updatedChannels.Except(_channels) : updatedChannels, document);
            _describedBy = document;

            // Only a change of *membership* needs handling here. A status that re-asserts a
            // different enabled mask on channels the device already had has moved the version
            // already, through those channels' own notifications — they were still subscribed
            // while Populate ran, which is why the comparison and the swap happen after it.
            //
            // Compared by reference rather than by (type, number): the populator builds a fresh
            // instance whenever it cannot reuse one, and a cache holding the instance it
            // replaced would go on delivering samples to a channel the device no longer has.
            // Identical by reference and in order means the list it just built is the list the
            // device already holds, so there is nothing to swap, re-subscribe or invalidate.
            if (MembershipChanged(_channels, updatedChannels))
            {
                foreach (var channel in _channels)
                {
                    if (channel is IChannelEnablementNotifier notifier)
                    {
                        notifier.EnablementChanged -= OnChannelEnablementChanged;
                    }
                }

                _channels.Clear();
                _channels.AddRange(updatedChannels);

                foreach (var channel in _channels)
                {
                    if (channel is IChannelEnablementNotifier notifier)
                    {
                        notifier.EnablementChanged += OnChannelEnablementChanged;
                    }
                }

                // No per-channel notification covers the set itself changing.
                Interlocked.Increment(ref _version);
            }

            channelsSnapshot = _channels.ToArray();
        }

        return (channelsSnapshot, analogCount, digitalCount);
    }

    /// <summary>
    /// Gives the channels the names, units and sensors that the capability document states, and the
    /// pins of a custom board their PWM capability.
    /// </summary>
    /// <returns>How many analog inputs were given a scaling.</returns>
    internal int ApplyDescriptions()
    {
        lock (_lock)
        {
            var metadata = _metadata();
            if (CustomBoardDocument(metadata) is { } customBoard)
            {
                foreach (var pin in _channels.OfType<DigitalChannel>())
                {
                    pin.ApplyPwmCapability(StatusChannelPopulator.IsPwmCapable(pin.ChannelNumber, customBoard));
                }
            }

            _describedBy = metadata.CapabilityDocument;
            return CapabilityChannelDescriptions.Apply(_channels, metadata.CapabilityDocument);
        }
    }

    /// <summary>The document of a board that is not a Nyquist, or <c>null</c>.</summary>
    private static CapabilityDocument? CustomBoardDocument(DeviceMetadata metadata) =>
        metadata.DeviceType == DeviceType.Unknown ? metadata.CapabilityDocument : null;

    /// <summary>
    /// Appends the analog-output channels already modelled on this device to a freshly-built
    /// channel list, preserving their instances and their order.
    /// </summary>
    private static void CarryForwardAnalogOutputChannels(
        IReadOnlyList<IChannel> existing, List<IChannel> destination)
    {
        foreach (var channel in existing)
        {
            if (channel.Type == ChannelType.AnalogOutput)
            {
                destination.Add(channel);
            }
        }
    }

    /// <summary>
    /// Applies the capability document's analog outputs to the list. See
    /// <see cref="DaqifiDevice.SyncAnalogOutputChannelsFromCapabilities"/>.
    /// </summary>
    /// <returns>
    /// How many analog outputs there are now, and the new list with its input counts, or
    /// <c>null</c> channels when the set did not change.
    /// </returns>
    internal (int OutputCount, IChannel[]? Channels, int AnalogCount, int DigitalCount) SyncAnalogOutputs()
    {
        var document = _metadata().CapabilityDocument;
        if (document is null || document.Channels.Count == 0)
        {
            return (0, null, 0, 0);
        }

        IChannel[]? channelsSnapshot = null;
        var analogCount = 0;
        var digitalCount = 0;
        int outputCount;

        lock (_lock)
        {
            var existingOutputs = new Dictionary<int, AnalogOutputChannel>();
            var retained = new List<IChannel>(_channels.Count);

            foreach (var channel in _channels)
            {
                if (channel is AnalogOutputChannel output)
                {
                    existingOutputs[output.ChannelNumber] = output;
                }
                else
                {
                    retained.Add(channel);

                    if (channel.Type == ChannelType.Analog)
                    {
                        analogCount++;
                    }
                    else if (channel.Type == ChannelType.Digital)
                    {
                        digitalCount++;
                    }
                }
            }

            var rebuiltOutputs = new List<IChannel>();
            var seenNumbers = new HashSet<int>();

            foreach (var descriptor in document.Channels)
            {
                if (descriptor.Kind != CapabilityChannelKind.AnalogOutput)
                {
                    continue;
                }

                if (descriptor.Id < 0)
                {
                    var negativeId = descriptor.Id;
                    SafeLog(() => _logger.LogWarning(
                        "[SyncAnalogOutputChannels] Device '{DeviceName}' described an analog output with a negative id ({ChannelId}); ignoring it.",
                        _deviceName(), negativeId));
                    continue;
                }

                if (!seenNumbers.Add(descriptor.Id))
                {
                    var duplicateId = descriptor.Id;
                    SafeLog(() => _logger.LogWarning(
                        "[SyncAnalogOutputChannels] Device '{DeviceName}' described analog output {ChannelId} more than once; keeping the first description.",
                        _deviceName(), duplicateId));
                    continue;
                }

                var (resolutionBits, minimumVoltage, maximumVoltage, rangeIsAssumed) =
                    ResolveAnalogOutputDescriptor(descriptor);

                if (existingOutputs.TryGetValue(descriptor.Id, out var existing))
                {
                    existing.UpdateFromCapabilities(resolutionBits, minimumVoltage, maximumVoltage, rangeIsAssumed);
                    rebuiltOutputs.Add(existing);
                }
                else
                {
                    rebuiltOutputs.Add(new AnalogOutputChannel(
                        descriptor.Id, resolutionBits, minimumVoltage, maximumVoltage, rangeIsAssumed));
                }
            }

            outputCount = rebuiltOutputs.Count;

            // Only disturb the collection when the set of output channels actually changed; a
            // re-read describing the same DACs updates them in place and raises nothing.
            var compositionChanged =
                outputCount != existingOutputs.Count ||
                !seenNumbers.SetEquals(existingOutputs.Keys);

            if (compositionChanged)
            {
                retained.AddRange(rebuiltOutputs);
                _channels.Clear();
                _channels.AddRange(retained);
                channelsSnapshot = _channels.ToArray();

                // An analog output carries no enablement notification of its own, so the set
                // changing is the only thing a cache keyed on the channel list can observe.
                Interlocked.Increment(ref _version);
            }
        }

        return (outputCount, channelsSnapshot, analogCount, digitalCount);
    }

    /// <summary>
    /// Derives the resolution and voltage range to model an analog-output channel with, falling
    /// back to <see cref="AnalogOutputChannel"/>'s NQ3 defaults for anything the document does
    /// not state or states implausibly.
    /// </summary>
    private (int ResolutionBits, double MinimumVoltage, double MaximumVoltage, bool RangeIsAssumed)
        ResolveAnalogOutputDescriptor(CapabilityChannel descriptor)
    {
        var resolutionBits = descriptor.ResolutionBits ?? AnalogOutputChannel.DefaultResolutionBits;

        if (resolutionBits is < AnalogOutputChannel.MinimumResolutionBits or > AnalogOutputChannel.MaximumResolutionBits)
        {
            var stated = resolutionBits;
            SafeLog(() => _logger.LogWarning(
                "[SyncAnalogOutputChannels] Device '{DeviceName}' reported an implausible DAC resolution ({Resolution} bits) for analog output {ChannelId}; assuming {AssumedResolution}.",
                _deviceName(), stated, descriptor.Id, AnalogOutputChannel.DefaultResolutionBits));
            resolutionBits = AnalogOutputChannel.DefaultResolutionBits;
        }

        var minimum = descriptor.RangeMinimum;
        var maximum = descriptor.RangeMaximum;

        var statedRangeIsUsable =
            minimum.HasValue && maximum.HasValue &&
            double.IsFinite(minimum.Value) && double.IsFinite(maximum.Value) &&
            Math.Abs(minimum.Value) <= AnalogOutputChannel.MaximumRangeMagnitudeVolts &&
            Math.Abs(maximum.Value) <= AnalogOutputChannel.MaximumRangeMagnitudeVolts &&
            minimum.Value < maximum.Value;

        if (statedRangeIsUsable)
        {
            return (resolutionBits, minimum!.Value, maximum!.Value, false);
        }

        if (minimum.HasValue || maximum.HasValue)
        {
            SafeLog(() => _logger.LogWarning(
                "[SyncAnalogOutputChannels] Device '{DeviceName}' reported an unusable output range ({Minimum} to {Maximum}) for analog output {ChannelId}; assuming {AssumedMinimum} to {AssumedMaximum} V.",
                _deviceName(), minimum, maximum, descriptor.Id,
                AnalogOutputChannel.DefaultMinimumVoltage, AnalogOutputChannel.DefaultMaximumVoltage));
        }

        return (
            resolutionBits,
            AnalogOutputChannel.DefaultMinimumVoltage,
            AnalogOutputChannel.DefaultMaximumVoltage,
            true);
    }
}
