using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// Asks the board on an open connection which unit it is, and changes nothing on it. The initialization
/// uses it when a serial number is expected (issue #1196), and a reconnect before it takes a board for
/// the lost one (issue #1110).
/// </summary>
internal sealed class DeviceIdentityReader(IDeviceIdentityReaderHost host)
{
    /// <summary>Asks until the board says which unit it is, or <paramref name="timeout"/> has passed.</summary>
    /// <param name="expected">The unit it should be, for the exception. The caller compares.</param>
    /// <param name="timeout">How long the board has to answer.</param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>What the board reported. <see cref="DeviceIdentity.Empty"/> when it gave no identity.</returns>
    /// <exception cref="DeviceIdentityTimeoutException">The board answered neither query in time.</exception>
    /// <exception cref="DeviceNotConnectedException">
    /// The initialization on the current flow has lost its connection.
    /// </exception>
    internal async Task<DeviceIdentity> ReadAsync(
        DeviceIdentity expected, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // Issues #1110 and #1196. The board has to identify itself before setup because
        // initialization stops a running stream, sets the power state and the stream format, and
        // rewrites the metadata and channels — none of which belongs on a board that turns out to
        // be a different one. SYSInfoPB? and *IDN? only read, in any power state.
        //
        // The handler sees status frames only and touches nothing but this wait.
        // The initialization builds its own handler. Cleared only if still ours, so a handler
        // installed by anything that overtook this probe is never taken away.
        var reported = new TaskCompletionSource<DeviceIdentity>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ProtobufProtocolHandler(
            statusMessageHandler: message => reported.TrySetResult(DeviceIdentity.FromStatus(message)));

        host.StartProbe(probe);

        void ThrowIfOvertaken()
        {
            cancellationToken.ThrowIfCancellationRequested();
            host.ThrowIfInitializationOvertaken();
        }

        try
        {
            var clock = host.TimeProvider;
            var startedAt = clock.GetTimestamp();
            var asks = true;

            while (true)
            {
                ThrowIfOvertaken();

                var remaining = timeout - clock.GetElapsedTime(startedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                // Re-sent each round: a serial port that has just come back can miss the first.
                if (asks)
                {
                    host.RequestStatus();
                }

                (var pause, asks) = InitializationWaits.NextPoll(remaining);
                await Task.WhenAny(reported.Task, Task.Delay(pause, clock, cancellationToken)).ConfigureAwait(false);
                if (reported.Task.IsCompleted)
                {
                    return await reported.Task.ConfigureAwait(false);
                }

                ThrowIfOvertaken();

                // Firmware 3.10.0 refuses SYSInfoPB? while the board streams or records, and on the
                // connection that carries the stream it does so in silence. It answers *IDN? in
                // every state (issue #1233). Asked only now, so an idle board, which has answered
                // by here, is sent nothing more than before, and only with time left for the reply.
                remaining = timeout - clock.GetElapsedTime(startedAt);
                if (remaining >= IdentificationResponseTimeout
                    && await ReadIdentificationAsync(remaining, cancellationToken).ConfigureAwait(false) is { } identity)
                {
                    return identity;
                }
            }

            if (reported.Task.IsCompleted)
            {
                return await reported.Task.ConfigureAwait(false);
            }

            throw new DeviceIdentityTimeoutException(host.Name, expected, timeout);
        }
        finally
        {
            host.EndProbe(probe);
        }
    }

    /// <summary>
    /// The longest <see cref="ReadIdentificationAsync"/> waits for a first line. The reply takes
    /// milliseconds. A board that streams on this connection keeps lines coming, and one exchange
    /// then ends after five times this, or when the identity check runs out of time.
    /// </summary>
    private static readonly TimeSpan IdentificationResponseTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Asks the board <c>*IDN?</c> once. The identity has a serial number and no MAC address.
    /// </summary>
    /// <param name="remaining">
    /// What is left of the time for the identity check. A reply after it does not count: the caller
    /// takes control of the board on a match, and must not do that once the check has timed out.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to observe.</param>
    /// <returns>The identity, or <c>null</c> when no readable reply came in time.</returns>
    private async Task<DeviceIdentity?> ReadIdentificationAsync(TimeSpan remaining, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines;
        using var deadline = new CancellationTokenSource(remaining, host.TimeProvider);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        // Ends on the reply. Without this, a board that streams on this connection would hold the
        // exchange open to its limit, because its frames read as lines that never stop.
        using (host.EndExchangesOn(FinalReply.Identification))
        {
            try
            {
                lines = await host.AskIdentificationAsync(IdentificationResponseTimeout, either.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested)
        {
            return null;
        }

        return lines.Select(IdentificationReply.TryRead).FirstOrDefault(reply => reply != null) is { } identity
            ? DeviceIdentity.FromStatus(identity)
            : null;
    }
}
