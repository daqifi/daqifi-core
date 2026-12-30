using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// The slice of <see cref="DaqifiDevice"/> that <see cref="InitializationWaits"/> needs.
/// </summary>
/// <remarks>
/// Every member forwards to something the device already had, so an override of a virtual one stays
/// in the path. The device implements this explicitly, so none of it widens the public API — the
/// same arrangement <see cref="ICapabilityDocumentHost"/> uses.
/// </remarks>
internal interface IInitializationWaitHost
{
    /// <summary>The device's logger. The waits wrap every call to it.</summary>
    ILogger Logger { get; }

    /// <summary>The clock the waits are measured on (issue #637).</summary>
    TimeProvider TimeProvider { get; }

    /// <summary>The device's name, for messages.</summary>
    string Name { get; }

    /// <summary>
    /// The device's own reader, or <c>null</c> when it does not run or is of a kind that cannot be
    /// asked what it has read.
    /// </summary>
    StreamMessageConsumer<WireMessage>? RunningReader { get; }

    /// <inheritdoc cref="DaqifiDevice.Send{T}"/>
    void Send<T>(IOutboundMessage<T> message);

    /// <summary>Sends one text query in an exchange of its own, and returns the reply's lines.</summary>
    Task<IReadOnlyList<string>> AskAsync(IOutboundMessage<string> query, CancellationToken cancellationToken);

    /// <summary>
    /// Throws when the current flow is an initialization whose connection has ended. Does nothing
    /// on any other flow.
    /// </summary>
    void ThrowIfInitializationOvertaken();

    /// <summary>
    /// Runs <paramref name="write"/> as one step with the check that the initialization on the
    /// current flow still owns the device.
    /// </summary>
    void WriteWhileInitializing(Action write);
}
