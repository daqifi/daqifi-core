using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// What <see cref="ConsoleKeepAlive"/> needs from the device it keeps alive.
/// </summary>
internal interface IConsoleKeepAliveHost
{
    /// <summary>The clock every wait and timestamp below is read on.</summary>
    TimeProvider Clock { get; }

    /// <summary>Where a keep-alive that failed is reported.</summary>
    ILogger Logger { get; }

    /// <summary>The device's name, for the log.</summary>
    string Name { get; }

    /// <summary>
    /// Timestamp on <see cref="Clock"/> of the last message Core put on the wire, or 0 when it has
    /// sent nothing yet.
    /// </summary>
    long LastSendTimestamp { get; }

    /// <summary>
    /// A count that changes whenever the device sends a stream frame. Only compared with itself, so
    /// it says whether frames arrived between two reads.
    /// </summary>
    long InboundFrameCount { get; }

    /// <summary>
    /// Whether a keep-alive may go out now: a session is up, it is not being initialized or torn
    /// down, and no stream runs on it.
    /// </summary>
    bool KeepAliveAllowed { get; }

    /// <summary>Runs <paramref name="operation"/> under the device's operation lock.</summary>
    Task RunExclusiveAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken);

    /// <summary>
    /// Sends the keep-alive query and reads its reply. Called with the operation lock held.
    /// </summary>
    /// <returns><c>true</c> when the device answered.</returns>
    Task<bool> SendKeepAliveQueryAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Sends a cheap query on a link that has been quiet for a set time, so the firmware does not close
/// the console for inactivity (issue #1105).
/// </summary>
/// <remarks>
/// <para>
/// The firmware closes a TCP console that receives nothing for 300 s. The OS TCP keep-alive does
/// not reset that timer, because its probes carry no data. This sends a real command instead.
/// </para>
/// <para>
/// One loop per session. <see cref="Start"/> is called when a connect brings a session up and
/// <see cref="Stop"/> when the session ends, however it ends. Each loop owns a cancellation source
/// of its own, and the query it sends is cancelled with it, so a loop never sends on a session
/// that was torn down or replaced: it can only ever reach the lock for its own session.
/// </para>
/// <para>
/// The keep-alive takes the device's operation lock, so it never overlaps a stream start, an SD
/// transfer, another text query or a <see cref="DaqifiDevice.RunExclusiveAsync(Func{CancellationToken, Task}, CancellationToken)"/>
/// block. Under the lock it looks again, because the wait for the lock can have outlasted the
/// quiet: a stream that started, or a command that went out, while it waited.
/// </para>
/// </remarks>
internal sealed class ConsoleKeepAlive
{
    private readonly IConsoleKeepAliveHost _host;
    private readonly Lock _gate = new();

    /// <summary>
    /// The running loop's cancellation source, or <c>null</c> while none runs. Replaced by every
    /// <see cref="Start"/>, so at most one loop is ever live.
    /// </summary>
    private CancellationTokenSource? _session;

    /// <summary>The running loop, for tests.</summary>
    private Task _loop = Task.CompletedTask;

    /// <summary>Initializes a new keep-alive for <paramref name="host"/>.</summary>
    /// <param name="host">The device to keep alive.</param>
    public ConsoleKeepAlive(IConsoleKeepAliveHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <summary>Whether a loop is running.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _session != null;
            }
        }
    }

    /// <summary>The loop started last. Completes once it has seen its <see cref="Stop"/>.</summary>
    internal Task Loop
    {
        get
        {
            lock (_gate)
            {
                return _loop;
            }
        }
    }

    /// <summary>
    /// Starts a loop for the session that is up now, ending any loop that is still running.
    /// </summary>
    /// <param name="interval">
    /// How long the link must be quiet before a keep-alive goes out. Not positive starts nothing.
    /// </param>
    public void Start(TimeSpan interval)
    {
        lock (_gate)
        {
            _session?.Cancel();
            _session = null;

            if (interval <= TimeSpan.Zero)
            {
                return;
            }

            var session = new CancellationTokenSource();
            _session = session;
            _loop = RunAsync(interval, session.Token);
        }
    }

    /// <summary>Ends the running loop, if there is one. Does not wait for it.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _session?.Cancel();
            _session = null;
        }
    }

    private async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        // Off the caller's thread: Start runs inside a state change.
        await Task.Yield();

        var clock = _host.Clock;

        // The start of the session counts as traffic: the connect itself just used the link.
        var quietSince = clock.GetTimestamp();
        var framesSeen = _host.InboundFrameCount;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var lastTraffic = Math.Max(quietSince, _host.LastSendTimestamp);
                var remaining = interval - clock.GetElapsedTime(lastTraffic);
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, clock, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // A stream keeps the console alive by itself, and a text query would cost it its
                // frames for the length of the exchange. Frames that arrived since the last look
                // count too: a session that observes a stream another session started
                // (PreserveActiveStream) receives frames while IsStreaming is false.
                var frames = _host.InboundFrameCount;
                var framesArrived = frames != framesSeen;
                framesSeen = frames;
                var decidedAt = clock.GetTimestamp();

                // Counted from here whatever happens below, so a keep-alive that fails before it
                // sends anything waits a whole interval before it tries again.
                quietSince = decidedAt;

                if (framesArrived || !_host.KeepAliveAllowed)
                {
                    continue;
                }

                await SendOnceAsync(decidedAt, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    private async Task SendOnceAsync(long decidedAt, CancellationToken cancellationToken)
    {
        try
        {
            await _host.RunExclusiveAsync(
                async ct =>
                {
                    // The wait for the lock can be long — an SD download holds it for minutes —
                    // and what was true when this was decided may not be now.
                    if (!_host.KeepAliveAllowed || _host.LastSendTimestamp > decidedAt)
                    {
                        return;
                    }

                    var answered = await _host.SendKeepAliveQueryAsync(ct).ConfigureAwait(false);
                    if (!answered)
                    {
                        SafeLog(() => _host.Logger.LogWarning(
                            "[KeepAlive] Device '{DeviceName}' did not answer the console keep-alive.",
                            _host.Name));
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A session that is going away fails the query in many ways (not connected, shutting
            // down, transport dropped). None of them is the caller's business: the loop is stopped
            // by the state change that follows, and a link that really died is reported by the
            // transport.
            SafeLog(() => _host.Logger.LogDebug(
                ex,
                "[KeepAlive] Console keep-alive for device '{DeviceName}' failed.",
                _host.Name));
        }
    }
}
