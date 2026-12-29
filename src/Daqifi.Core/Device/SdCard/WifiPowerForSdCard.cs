using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Network;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Keeps the WiFi module without power while the SD card is in use over USB, and gives the power back
/// afterwards. The module and the card share one SPI bus. A module that uses an existing network can make
/// a log end early, a download stop part-way and a listing fail. A device that is its own access point had
/// none of these, so its module is left alone.
/// </summary>
/// <remarks>
/// <para>
/// <c>LAN:ENAbled 0</c> does not help, with <c>LAN:APPLY</c> or without: the module goes on. Over USB
/// only, because over WiFi this would cut the connection that asks for it.
/// </para>
/// <para>
/// The power does not come back at once, because a list and downloads often follow a log, and a module
/// that starts disturbs them too. <see cref="GiveBackSoon"/> waits for <see cref="ISdCardOperationHost.WifiPowerUpDelay"/>
/// in which nothing uses the card.
/// </para>
/// <para>
/// The device keeps the module off until it is told otherwise, goes to standby or restarts. So the
/// power that this object owes the device stays owed until <see cref="GiveBack"/> has sent it, also
/// past the end of the connection.
/// </para>
/// </remarks>
/// <param name="host">The device.</param>
/// <param name="isCardInUse">Whether an operation, a log or a format has the card.</param>
internal sealed class WifiPowerForSdCard(ISdCardOperationHost host, Func<bool> isCardInUse)
{
    /// <summary>1 while this object has taken the power and not given it back.</summary>
    private int _isOwed;

    /// <summary>1 while the device has confirmed on this connection that the module is off.</summary>
    private int _isKnownOff;

    private ITimer? _timer;

    /// <summary>
    /// Switches the module off if it is on, and waits until it is down. Says whether the device confirmed
    /// that. The caller already counts as a user of the card.
    /// </summary>
    /// <remarks>
    /// A device that gives no clear answer, or refuses, does not stop the operation: that goes on as it did
    /// before. A refusal is in the error queue, so the caller has to empty that afterwards.
    /// </remarks>
    /// <param name="beforeSend">Throws when the connection of the operation is no longer the one that is up.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    internal async Task<bool> TakeAsync(Action? beforeSend, CancellationToken cancellationToken)
    {
        if (!host.TurnsWifiOffForSdCard
            || !host.IsUsbConnection
            || !host.Supports(DeviceFeature.WifiPowerControl))
        {
            return false;
        }

        if (Volatile.Read(ref _isKnownOff) == 1)
        {
            return true;
        }

        var before = await AskAsync(beforeSend, cancellationToken).ConfigureAwait(false);
        if (before is { HasPower: true, UsesANetwork: true })
        {
            cancellationToken.ThrowIfCancellationRequested();
            beforeSend?.Invoke();

            // Ahead of the send: one that fails can have reached the device.
            Volatile.Write(ref _isOwed, 1);
            host.Send(ScpiMessageProducer.PowerOffNetworkLan);
            await Task.Delay(host.WifiPowerDownDelay, host.TimeProvider, cancellationToken).ConfigureAwait(false);
            before = await AskAsync(beforeSend, cancellationToken).ConfigureAwait(false);
        }

        // Not when someone else switched it off: then it is not ours to switch on.
        var isOff = before is { HasPower: false } && Volatile.Read(ref _isOwed) == 1;
        Volatile.Write(ref _isKnownOff, isOff ? 1 : 0);
        return isOff;
    }

    /// <summary>
    /// Switches the module on again once nothing has used the card for a while. Without a delay, at once.
    /// </summary>
    internal void GiveBackSoon()
    {
        if (Volatile.Read(ref _isOwed) == 0)
        {
            return;
        }

        if (host.WifiPowerUpDelay <= TimeSpan.Zero)
        {
            GiveBack();
            return;
        }

        // The timer would else carry the operation lock of this flow into its callback.
        var isSuppressed = ExecutionContext.IsFlowSuppressed();
        var flow = isSuppressed ? default : ExecutionContext.SuppressFlow();
        ITimer timer;
        try
        {
            timer = host.TimeProvider.CreateTimer(
                _ => _ = GiveBackWhenUnusedAsync(), null, host.WifiPowerUpDelay, Timeout.InfiniteTimeSpan);
        }
        finally
        {
            if (!isSuppressed)
            {
                flow.Undo();
            }
        }

        Interlocked.Exchange(ref _timer, timer)?.Dispose();
    }

    private async Task GiveBackWhenUnusedAsync()
    {
        try
        {
            await host.RunExclusiveAsync(_ =>
            {
                // The start or the end of a log sees to the power then.
                if (!host.IsConnected || host.IsStreaming)
                {
                    return Task.CompletedTask;
                }

                // Cleared before the question who uses the card. An operation counts itself first and reads
                // this second. So one of the two sees the other.
                var wasKnownOff = Interlocked.Exchange(ref _isKnownOff, 0);
                if (isCardInUse())
                {
                    Volatile.Write(ref _isKnownOff, wasKnownOff);
                    GiveBackSoon();
                }
                else
                {
                    GiveBack();
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch
        {
            // The link has failed. The power stays owed, and the next connection of this object gives it back.
        }
    }

    /// <summary>
    /// Switches the module on again now, if this object switched it off. Only when the device does not
    /// stream: it refuses the command during a stream.
    /// </summary>
    internal void GiveBack()
    {
        if (!host.IsUsbConnection || Interlocked.Exchange(ref _isOwed, 0) == 0)
        {
            return;
        }

        Volatile.Write(ref _isKnownOff, 0);
        try
        {
            host.Send(ScpiMessageProducer.PowerOnNetworkLan);
        }
        catch
        {
            Volatile.Write(ref _isOwed, 1);
            throw;
        }
    }

    /// <summary>What the device said about the module on the connection that ended counts no more.</summary>
    internal void OnConnectionEnded()
    {
        Volatile.Write(ref _isKnownOff, 0);
        Interlocked.Exchange(ref _timer, null)?.Dispose();
    }

    /// <remarks>
    /// The module can run with WiFi not enabled, because that setting does not stop it. Then only the mode
    /// that runs tells. Without that answer such a module is left alone: it can be one that never started,
    /// and giving the power back would start it.
    /// </remarks>
    private async Task<(bool HasPower, bool UsesANetwork)?> AskAsync(
        Action? beforeSend, CancellationToken cancellationToken)
    {
        var knowsActiveMode = host.Supports(DeviceFeature.WifiLinkStatus);
        IReadOnlyList<string> lines = await host.ExecuteTextCommandAsync(
            () =>
            {
                beforeSend?.Invoke();
                host.Send(knowsActiveMode
                    ? ScpiMessageProducer.GetNetworkLanPowerStateWithActiveMode
                    : ScpiMessageProducer.GetNetworkLanPowerState);
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var answers = lines[i].Split(';')
                .Select(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1)
                .ToArray();
            if (answers is [0 or 1, 0 or 1, 0 or 1 or 4] or [0 or 1, 0 or 1, 0 or 1 or 4, 0 or 1 or 4]
                && answers.Length == (knowsActiveMode ? 4 : 3))
            {
                var isEnabledForANetwork = answers[1] == 1 && answers[2] == (int)WifiMode.ExistingNetwork;
                var runsOnANetwork = knowsActiveMode && answers[3] == (int)WifiMode.ExistingNetwork;
                return (answers[0] == 1, isEnabledForANetwork || runsOnANetwork);
            }
        }

        return null;
    }
}
