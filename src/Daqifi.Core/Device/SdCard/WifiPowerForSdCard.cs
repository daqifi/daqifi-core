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
/// past the end of the connection. A later connection gets it only when the board there has reported the
/// serial number of the one that this object switched off.
/// </para>
/// </remarks>
/// <param name="host">The device.</param>
/// <param name="board">The connection that is up, and the serial number reported on it, if any.</param>
/// <param name="isCardInUse">Whether an operation, a log or a format has the card.</param>
internal sealed class WifiPowerForSdCard(
    ISdCardOperationHost host,
    Func<(int Connection, string? SerialNumber)> board,
    Func<bool> isCardInUse)
{
    /// <summary>A board whose power this object has taken and not given back, with the connection.</summary>
    private sealed record Debt(int Connection, string? SerialNumber);

    /// <summary>One for each board, because another one can be on the port after a reconnect. Also the lock.</summary>
    private readonly List<Debt> _debts = [];

    /// <summary>1 while the device has confirmed on this connection that the module is off.</summary>
    private int _isKnownOff;

    private ITimer? _timer;

    /// <summary>
    /// Counts the timers. A callback can wait for the operation lock long after its time, and then only
    /// the last timer counts.
    /// </summary>
    private int _lastTimer;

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
        if (!host.TurnsWifiOffForSdCard)
        {
            await EndDebtAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (!host.IsUsbConnection || !host.Supports(DeviceFeature.WifiPowerControl))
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
            AddDebtToThisBoard();
            host.Send(ScpiMessageProducer.PowerOffNetworkLan);
            await Task.Delay(host.WifiPowerDownDelay, host.TimeProvider, cancellationToken).ConfigureAwait(false);
            before = await AskAsync(beforeSend, cancellationToken).ConfigureAwait(false);
        }

        // Not when someone else switched it off: then it is not ours to switch on.
        var isOff = before is { HasPower: false } && DebtToThisBoard() != null;
        Volatile.Write(ref _isKnownOff, isOff ? 1 : 0);
        return isOff;
    }

    /// <summary>
    /// The program has just chosen to keep WiFi on, and the module is still off from an operation before.
    /// The next one gets it back first, and time for it to start.
    /// </summary>
    private async Task EndDebtAsync(CancellationToken cancellationToken)
    {
        if (DebtToThisBoard() == null || !host.IsUsbConnection)
        {
            return;
        }

        GiveBack();

        // A module that starts was back within this time too.
        await Task.Delay(host.WifiPowerDownDelay, host.TimeProvider, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What this object owes the board that is up, or <c>null</c>, also when that board is not known.</summary>
    private Debt? DebtToThisBoard()
    {
        var (connection, serialNumber) = board();
        lock (_debts)
        {
            return _debts.Find(debt => debt.Connection == connection
                || (!string.IsNullOrEmpty(debt.SerialNumber) && debt.SerialNumber == serialNumber));
        }
    }

    private void AddDebtToThisBoard()
    {
        if (DebtToThisBoard() != null)
        {
            return;
        }

        var (connection, serialNumber) = board();
        AddDebt(new Debt(connection, serialNumber));
    }

    private void AddDebt(Debt debt)
    {
        lock (_debts)
        {
            _debts.Add(debt);
        }
    }

    private bool TryRemoveDebt(Debt debt)
    {
        lock (_debts)
        {
            return _debts.Remove(debt);
        }
    }

    /// <summary>
    /// Switches the module on again once nothing has used the card for a while. Without a delay, at once.
    /// </summary>
    internal void GiveBackSoon()
    {
        if (DebtToThisBoard() == null)
        {
            return;
        }

        if (host.WifiPowerUpDelay <= TimeSpan.Zero)
        {
            GiveBack();
            return;
        }

        var number = Interlocked.Increment(ref _lastTimer);

        // The timer would else carry the operation lock of this flow into its callback.
        var isSuppressed = ExecutionContext.IsFlowSuppressed();
        var flow = isSuppressed ? default : ExecutionContext.SuppressFlow();
        ITimer timer;
        try
        {
            timer = host.TimeProvider.CreateTimer(
                _ => _ = GiveBackWhenUnusedAsync(number), null, host.WifiPowerUpDelay, Timeout.InfiniteTimeSpan);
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

    private async Task GiveBackWhenUnusedAsync(int number)
    {
        try
        {
            await host.RunExclusiveAsync(_ =>
            {
                // The start or the end of a log sees to the power then.
                if (number != Volatile.Read(ref _lastTimer) || !host.IsConnected || host.IsStreaming)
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
        if (!host.IsUsbConnection
            || DebtToThisBoard() is not { } debt
            || !TryRemoveDebt(debt))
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
            AddDebt(debt);
            throw;
        }
    }

    /// <summary>
    /// What the device said about the module counts no more. A debt to a board that never said its serial
    /// number ends too, because no later connection can tell that it is the same board. Call it while the
    /// connection that ends is still the current one.
    /// </summary>
    internal void OnConnectionEnded()
    {
        var (connection, serialNumber) = board();
        if (DebtToThisBoard() is { } debt && string.IsNullOrEmpty(debt.SerialNumber) && TryRemoveDebt(debt)
            && !string.IsNullOrEmpty(serialNumber))
        {
            AddDebt(new Debt(connection, serialNumber));
        }

        Volatile.Write(ref _isKnownOff, 0);
        Interlocked.Increment(ref _lastTimer);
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
