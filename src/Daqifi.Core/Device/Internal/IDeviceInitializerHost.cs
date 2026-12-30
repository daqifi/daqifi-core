using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Microsoft.Extensions.Logging;

namespace Daqifi.Core.Device.Internal;

/// <summary>What <see cref="DeviceInitializer"/> needs of the device.</summary>
/// <remarks>
/// Every member forwards to something the device already had, so an override of a virtual one stays in
/// the path.
/// </remarks>
internal interface IDeviceInitializerHost
{
    /// <summary>The device's logger. The initializer wraps every call to it.</summary>
    ILogger Logger { get; }

    /// <summary>The clock the settle delays run on.</summary>
    TimeProvider TimeProvider { get; }

    /// <summary>The device's name, for messages.</summary>
    string Name { get; }

    /// <inheritdoc cref="DaqifiDevice.Send{T}"/>
    void Send(IOutboundMessage<string> message);

    /// <summary>Runs one text exchange whose setup can wait between its commands.</summary>
    Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
        Func<CancellationToken, Task> setupActionAsync,
        TimeSpan responseTimeout,
        TimeSpan completionTimeout,
        CancellationToken cancellationToken);

    /// <inheritdoc cref="DaqifiDevice.EndExchangesOn"/>
    IDisposable EndExchangesOn(FinalReply finalReply);

    /// <inheritdoc cref="DaqifiDevice.DrainErrorQueueAsync"/>
    Task DrainErrorQueueAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Drops the board's messages from now on. One step with the check that this initialization still owns
    /// the device, like <see cref="HandleInboundMessages"/>.
    /// </summary>
    void DropInboundMessages();

    /// <summary>Hands the board's status and stream messages to the device from now on.</summary>
    void HandleInboundMessages();

    /// <summary>Throws when the connection of this initialization has ended.</summary>
    void ThrowIfInitializationOvertaken();

    /// <inheritdoc cref="DaqifiDevice.ReadCapabilityDocumentAsync"/>
    Task ReadCapabilityDocumentAsync(CancellationToken cancellationToken);

    /// <inheritdoc cref="DaqifiDevice.OnInitializationStreamStoppedAsync"/>
    Task OnInitializationStreamStoppedAsync(CancellationToken cancellationToken);

    /// <inheritdoc cref="DaqifiDevice.OnSendingInitializationCommands"/>
    void OnSendingInitializationCommands();

    /// <inheritdoc cref="DaqifiDevice.LacksOptionalInitializationCommandAsync"/>
    Task<bool> LacksOptionalInitializationCommandAsync(CancellationToken cancellationToken);

    /// <inheritdoc cref="DaqifiDevice.OnDeviceDescribedAsync"/>
    Task OnDeviceDescribedAsync(CancellationToken cancellationToken);

    /// <inheritdoc cref="DaqifiDevice.OnDeviceInitializingAsync"/>
    Task OnDeviceInitializingAsync(bool preserveActiveStream, CancellationToken cancellationToken);
}
