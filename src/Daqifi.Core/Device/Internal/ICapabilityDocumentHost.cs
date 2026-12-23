using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The slice of <see cref="DaqifiDevice"/> that <see cref="CapabilityDocumentReader"/> needs: the
/// text exchange it asks through, and the metadata, channels and streaming rate it applies the
/// answer to.
/// </summary>
/// <remarks>
/// Every member forwards to something the device already had, so an override of a virtual one stays
/// in the path. The device implements this explicitly, so none of it widens the public API — the
/// same arrangement <see cref="IReconnectHost"/> uses.
/// </remarks>
internal interface ICapabilityDocumentHost
{
    /// <summary>The device's logger. The reader wraps every call to it.</summary>
    ILogger Logger { get; }

    /// <summary>The clock the gaps between queries are measured on (issue #637).</summary>
    TimeProvider TimeProvider { get; }

    /// <inheritdoc cref="DaqifiDevice.EnsureConnected()"/>
    void EnsureConnected();

    /// <inheritdoc cref="DaqifiDevice.Supports"/>
    bool Supports(DeviceFeature feature);

    /// <summary>
    /// Throws when the current flow is an initialization whose connection has ended. Does nothing
    /// on any other flow.
    /// </summary>
    void ThrowIfInitializationOvertaken();

    /// <inheritdoc cref="DaqifiDevice.Send{T}"/>
    void Send<T>(IOutboundMessage<T> message);

    /// <summary>
    /// Runs one text exchange on the device: sends what <paramref name="setupActionAsync"/> sends
    /// and collects the reply's lines.
    /// </summary>
    Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
        Func<CancellationToken, Task> setupActionAsync,
        TimeSpan responseTimeout,
        TimeSpan completionTimeout,
        CancellationToken cancellationToken);

    /// <inheritdoc cref="DaqifiDevice.UpdateMetadata"/>
    void UpdateMetadata(Func<DeviceMetadata, DeviceMetadata> change);

    /// <inheritdoc cref="DaqifiDevice.SyncAnalogOutputChannelsFromCapabilities"/>
    int SyncAnalogOutputChannelsFromCapabilities();

    /// <inheritdoc cref="DaqifiDevice.GetChannelsSnapshot"/>
    IReadOnlyList<IChannel> GetChannelsSnapshot();

    /// <inheritdoc cref="DaqifiDevice.OnStoredStreamingRateRead"/>
    void OnStoredStreamingRateRead(int rateHz, bool? rateConfigured);
}
