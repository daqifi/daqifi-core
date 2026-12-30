using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;

namespace Daqifi.Core.Device.Internal;

/// <summary>What <see cref="DeviceIdentityReader"/> needs of the device.</summary>
internal interface IDeviceIdentityReaderHost
{
    /// <summary>The clock the check is measured on.</summary>
    TimeProvider TimeProvider { get; }

    /// <summary>The device's name, for messages.</summary>
    string Name { get; }

    /// <summary>Sends <c>SYSTem:SYSInfoPB?</c>. The status goes to the running probe.</summary>
    void RequestStatus();

    /// <summary>Asks <c>*IDN?</c> in a text exchange of its own, and returns the lines of the reply.</summary>
    Task<IReadOnlyList<string>> AskIdentificationAsync(TimeSpan responseTimeout, CancellationToken cancellationToken);

    /// <inheritdoc cref="DaqifiDevice.EndExchangesOn"/>
    IDisposable EndExchangesOn(FinalReply finalReply);

    /// <summary>
    /// Sends the board's messages to <paramref name="probe"/> alone, in one step with the check that the
    /// initialization on the current flow, if there is one, still owns the device.
    /// </summary>
    void StartProbe(ProtobufProtocolHandler probe);

    /// <summary>Ends the probe, unless another handler has taken its place.</summary>
    void EndProbe(ProtobufProtocolHandler probe);

    /// <summary>
    /// Throws when the current flow is an initialization whose connection has ended. Does nothing on
    /// any other flow.
    /// </summary>
    void ThrowIfInitializationOvertaken();
}
