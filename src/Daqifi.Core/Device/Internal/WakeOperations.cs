using System;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;

namespace Daqifi.Core.Device.Internal;

/// <summary>What <see cref="WakeOperations"/> needs of the device.</summary>
internal interface IWakeHost : IDeviceOperationHost
{
    /// <summary>The device's clock.</summary>
    TimeProvider Clock { get; }

    /// <summary>
    /// Asks a question whose answer is a number, one time. Gives <c>null</c> when no clear answer came in
    /// time, and does not ask when the answer to an earlier question can still come in.
    /// </summary>
    Task<int?> AskNumberAsync(IOutboundMessage<string> question, CancellationToken cancellationToken);
}

/// <summary>
/// The implementation of <see cref="DaqifiStreamingDevice.WakeAsync"/>. The button of a board puts it in
/// standby, and over USB it stays connected. It takes the power-on at once, but it refuses each start until
/// it is awake, about 1 s later, and nothing says so.
/// </summary>
internal sealed class WakeOperations(IWakeHost host)
{
    /// <summary>What the board answers in standby. It answers 1 when it is on, and 2 when the supply for sensors is off too.</summary>
    private const int Standby = 0;

    /// <summary>
    /// How long the first question can take. Data that comes in without a pause would hold it open.
    /// </summary>
    private static readonly TimeSpan QuestionLimit = TimeSpan.FromSeconds(4);

    /// <summary>How long the board has to wake. It takes about 1 s (firmware 3.10.0).</summary>
    private static readonly TimeSpan WakeLimit = TimeSpan.FromSeconds(4);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc cref="DaqifiStreamingDevice.WakeAsync"/>
    internal async Task<DeviceWakeResult> WakeAsync(CancellationToken cancellationToken)
    {
        var result = DeviceWakeResult.Unknown;
        await host.RunExclusiveAsync(
            async ct =>
            {
                // A board that streams or records is on, and a question would cost samples.
                if (host.IsAcquiringOnDevice)
                {
                    result = DeviceWakeResult.AlreadyOn;
                    return;
                }

                using var limit = new CancellationTokenSource(QuestionLimit, host.Clock);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
                try
                {
                    var power = await host.AskNumberAsync(ScpiMessageProducer.GetPowerState, linked.Token).ConfigureAwait(false);
                    if (power != Standby)
                    {
                        result = power is null ? DeviceWakeResult.Unknown : DeviceWakeResult.AlreadyOn;
                        return;
                    }

                    result = DeviceWakeResult.StillInStandby;
                    linked.Token.ThrowIfCancellationRequested();
                    host.Send(ScpiMessageProducer.TurnDeviceOn);
                    limit.CancelAfter(WakeLimit);
                    while (true)
                    {
                        await Task.Delay(PollInterval, host.Clock, linked.Token).ConfigureAwait(false);

                        // No answer says nothing, so the next one decides.
                        if (await host.AskNumberAsync(ScpiMessageProducer.GetPowerState, linked.Token).ConfigureAwait(false)
                            is not (null or Standby))
                        {
                            result = DeviceWakeResult.Woken;
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // The result says how far it came.
                }
            },
            cancellationToken).ConfigureAwait(false);
        return result;
    }
}
