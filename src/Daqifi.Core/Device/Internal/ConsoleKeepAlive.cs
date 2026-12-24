using Daqifi.Core.Internal;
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
    /// A count that changes whenever the device sends anything: a frame, or an answer to somebody
    /// else's query. Only compared with itself.
    /// </summary>
    long InboundReadCount { get; }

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

    /// <summary>
    /// The identity of the connection a keep-alive sent now would go to, or <c>null</c> when there
    /// is no connection whose console can time out. Read under the operation lock, right before the
    /// query goes out.
    /// </summary>
    object? KeepAliveSession { get; }

    /// <summary>
    /// Reports that the console stopped answering: <paramref name="missedReplies"/> keep-alives in
    /// a row went out and got nothing back. The host takes the session down as lost, through the
    /// path a transport drop takes, so the reconnect policy applies. Called without the operation
    /// lock held.
    /// </summary>
    /// <param name="missedReplies">How many keep-alives in a row went unanswered.</param>
    /// <param name="session">
    /// The connection (<see cref="KeepAliveSession"/>) those keep-alives went to. The host does
    /// nothing when it has been replaced since: the report is about the old connection.
    /// </param>
    void ReportUnresponsive(int missedReplies, object session);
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
/// quiet: a stream that started, a command that went out, or frames that arrived while it waited.
/// </para>
/// <para>
/// <see cref="MissedRepliesBeforeLost"/> keep-alives in a row that go out and get no answer mean
/// the console is gone even though the transport still accepts writes, and the session is
/// reported lost through the path a transport drop takes. Anything the device sends between two of
/// them starts the count again.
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
    /// How many keep-alives in a row may go unanswered before the session is reported lost.
    /// </summary>
    /// <remarks>
    /// Two, not one: a single reply lost on a WiFi link is not a dead console, and at the default
    /// 60 s interval two misses still report the loss well inside the firmware's 300 s window.
    /// </remarks>
    internal const int MissedRepliesBeforeLost = 2;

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

            // On the default scheduler, whatever context the caller is on: Start runs inside a state
            // change or a property setter, possibly on a UI thread, and a loop whose first step is
            // posted back to a busy context would not start its timer until that context is free.
            // Without the caller's operation lock, which every later keep-alive would then run past.
            _loop = CallerContextFree.Run(() => RunAsync(interval, session.Token));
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
        var clock = _host.Clock;

        // The start of the session counts as traffic: the connect itself just used the link.
        var quietSince = clock.GetTimestamp();
        var framesSeen = _host.InboundFrameCount;
        var missedReplies = 0;
        object? missedOn = null;
        var receivedAtMiss = 0L;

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

                var receivedBefore = _host.InboundReadCount;
                var (answered, sentOn) = await SendOnceAsync(decidedAt, framesSeen, cancellationToken).ConfigureAwait(false);
                if (answered == true)
                {
                    missedReplies = 0;
                }
                else if (answered == false)
                {
                    // Misses count in a row only on one connection, and only while the device is
                    // silent: a miss on a connection that replaced the one the last miss went to
                    // starts the count again, and so does one after the device sent something.
                    if (sentOn is null || !ReferenceEquals(sentOn, missedOn) || receivedBefore != receivedAtMiss)
                    {
                        missedReplies = 0;
                        missedOn = sentOn;
                    }

                    receivedAtMiss = _host.InboundReadCount;

                    if (++missedReplies >= MissedRepliesBeforeLost && sentOn is not null)
                    {
                        // Outside the lock: the loss runs the device's drop handling, and the
                        // reconnect it starts tears the session down, which waits for that lock.
                        // The report carries the connection the misses went to, so one that
                        // replaced it after this check is not the one taken down.
                        cancellationToken.ThrowIfCancellationRequested();
                        ReportUnresponsive(missedReplies, sentOn);
                        missedReplies = 0;
                        missedOn = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    /// <summary>
    /// Sends one keep-alive under the operation lock, unless what made it due stopped being true
    /// while it waited for the lock.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the device answered, <c>false</c> when it went out and got nothing back, and
    /// <c>null</c> when it was not sent or failed in a way that says nothing about the console; and
    /// the connection (<see cref="IConsoleKeepAliveHost.KeepAliveSession"/>) it went to.
    /// </returns>
    private async Task<(bool? Answered, object? Session)> SendOnceAsync(long decidedAt, long framesSeen, CancellationToken cancellationToken)
    {
        bool? answered = null;
        object? session = null;
        try
        {
            await _host.RunExclusiveAsync(
                async ct =>
                {
                    // The wait for the lock can be long — an SD download holds it for minutes —
                    // and what was true when this was decided may not be now: a stream started, a
                    // command went out, or a stream another session runs sent frames.
                    if (!_host.KeepAliveAllowed
                        || _host.LastSendTimestamp > decidedAt
                        || _host.InboundFrameCount != framesSeen)
                    {
                        return;
                    }

                    // Read under the lock, right before the query: the connection it goes to.
                    session = _host.KeepAliveSession;
                    answered = await _host.SendKeepAliveQueryAsync(ct).ConfigureAwait(false);
                    if (answered == false)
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
            return (null, null);
        }

        return (answered, session);
    }

    private void ReportUnresponsive(int missedReplies, object session)
    {
        SafeLog(() => _host.Logger.LogWarning(
            "[KeepAlive] Device '{DeviceName}' did not answer {MissedReplies} console keep-alives in a row; reporting the connection lost.",
            _host.Name,
            missedReplies));

        try
        {
            _host.ReportUnresponsive(missedReplies, session);
        }
        catch (Exception ex)
        {
            // The drop handling isolates its own subscribers; anything else that escapes it must
            // not end the loop, which the state change it caused stops anyway.
            SafeLog(() => _host.Logger.LogDebug(
                ex,
                "[KeepAlive] Reporting device '{DeviceName}' unresponsive failed.",
                _host.Name));
        }
    }
}
