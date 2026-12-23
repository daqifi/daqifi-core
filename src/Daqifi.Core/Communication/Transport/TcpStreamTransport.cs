using System.Net;
using System.Net.Sockets;
using Daqifi.Core.Device.Internal;
using static Daqifi.Core.Internal.DiagnosticGuard;

namespace Daqifi.Core.Communication.Transport;

/// <summary>
/// TCP implementation of IStreamTransport that provides stream-based communication
/// over TCP connections. Handles connection lifecycle and provides the underlying
/// NetworkStream for message producers and consumers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Drop detection.</b> <see cref="TcpClient.Connected"/> describes the last completed operation
/// rather than the current link, and nothing used to raise <see cref="StatusChanged"/> for an
/// unexpected drop, so <see cref="Device.DeviceState.Lost"/> was unreachable here too
/// (issue #382). Two things now cover it:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>I/O fault escalation</b> via <see cref="ITransportHealthSink"/>. The reader loop reports
/// an unreadable stream or a zero-byte socket read (peer shutdown) immediately and exits.
/// Other I/O failures require five consecutive faults with no intervening success. Either
/// condition closes the socket and raises <see cref="StatusChanged"/> with
/// <c>IsConnected == false</c>. A read timeout is never reported as a failure.
/// </description></item>
/// <item><description>
/// <b>TCP keep-alive</b> (10 s idle, 3 s probes, 3 retries), so a link that is silently severed —
/// a device losing power or dropping off WiFi, where no FIN or RST ever arrives — still fails a
/// read instead of hanging forever. This bounds detection of a silent drop at roughly
/// <b>twenty seconds</b> of idleness.
/// </description></item>
/// </list>
/// <para>
/// An intentional <see cref="DisconnectAsync"/> disarms detection first, so it reports a normal
/// disconnect and never a loss.
/// </para>
/// </remarks>
public sealed class TcpStreamTransport : IStreamTransport, ITransportHealthSink, IStreamSessionSource
{
    /// <summary>
    /// Idle time, in seconds, before TCP keep-alive probing starts on an established connection.
    /// </summary>
    internal const int KeepAliveTimeSeconds = 10;

    /// <summary>
    /// Interval, in seconds, between TCP keep-alive probes once probing has started.
    /// </summary>
    internal const int KeepAliveIntervalSeconds = 3;

    /// <summary>
    /// Number of unanswered TCP keep-alive probes before the OS fails the connection. With
    /// <see cref="KeepAliveTimeSeconds"/> and <see cref="KeepAliveIntervalSeconds"/> this bounds
    /// detection of a silently severed link at roughly twenty seconds.
    /// </summary>
    internal const int KeepAliveRetryCount = 3;

    /// <summary>
    /// Socket receive timeout applied once the connection is established, in milliseconds.
    /// </summary>
    /// <remarks>
    /// The connection timeout is only needed for the connect handshake and retry/backoff logic,
    /// not for blocking reads during normal operation. Leaving the (multi-second) connect timeout
    /// in place meant a <see cref="Consumers.StreamMessageConsumer{T}"/> reader thread parked in a
    /// blocking <see cref="NetworkStream.Read(byte[], int, int)"/> could not be joined inside the
    /// consumer-swap window used by the text-exchange path, which surfaced as a spurious
    /// "a previous consumer thread has not yet exited" failure on connect (issue #383).
    /// A short operational timeout bounds that wait, matching the serial transport's post-open
    /// <c>ReadTimeout</c>.
    /// <para>
    /// Bounding that wait is not the same as making it short. At the 500 ms this used to be, a
    /// text exchange paid up to half a second to put the protobuf consumer down before it sent
    /// anything, and it paid it again on the way out — the serial half of issue #900, measured on
    /// the same wire. The two transports are kept at the same value so neither path carries a
    /// stop latency the other does not. A text exchange no longer stops the reader at all
    /// (issue #900); the value now bounds a raw capture's stop and a disconnect's.
    /// </para>
    /// </remarks>
    internal const int OperationalReceiveTimeoutMs = 50;

    private readonly IPEndPoint _endPoint;
    private readonly IPAddress? _localInterface;
    private readonly TransportConnectionWatchdog _watchdog;
    private TcpClient? _tcpClient;
    private NetworkStream? _networkStream;
    private volatile IPAddress? _connectedAddress;
    private volatile bool _disposed;

    // Signalled (and replaced) by every disconnect and dispose, to end the connects in flight. Never
    // disposed: it holds no timer or wait handle, and a late Cancel must stay safe.
    private CancellationTokenSource _teardown = new();

    // Makes "is this connect still wanted?" and publishing its handle one step against a teardown
    // taking that handle. Never held while anything blocking or any subscriber runs.
    private readonly Lock _handleLock = new();

    /// <summary>
    /// Test seam: substitutes the dial so cancellation and the timeout translation can be exercised
    /// deterministically (e.g., with one that only ends when its token does) instead of relying on
    /// real network behavior. Never set in production code.
    /// </summary>
    internal Func<TcpClient, CancellationToken, Task>? ConnectTaskFactory { get; set; }

    /// <summary>
    /// Initializes a new instance of the TcpStreamTransport class.
    /// </summary>
    /// <param name="ipAddress">The IP address to connect to.</param>
    /// <param name="port">The port to connect to.</param>
    /// <param name="localInterface">
    /// Optional local interface address to bind the outbound socket to. When supplied, the TCP
    /// connection egresses on the specified NIC; required for multi-homed hosts where the OS
    /// would otherwise pick the wrong interface for the route.
    /// </param>
    public TcpStreamTransport(IPAddress ipAddress, int port, IPAddress? localInterface = null)
    {
        _endPoint = new IPEndPoint(ipAddress, port);
        _localInterface = localInterface;
        _watchdog = CreateWatchdog();
    }

    /// <summary>
    /// Initializes a new instance of the TcpStreamTransport class.
    /// </summary>
    /// <param name="host">The hostname to connect to.</param>
    /// <param name="port">The port to connect to.</param>
    /// <param name="localInterface">
    /// Optional local interface address to bind the outbound socket to. When supplied, the TCP
    /// connection egresses on the specified NIC; required for multi-homed hosts where the OS
    /// would otherwise pick the wrong interface for the route.
    /// </param>
    public TcpStreamTransport(string host, int port, IPAddress? localInterface = null)
    {
        if (IPAddress.TryParse(host, out var ipAddress))
        {
            _endPoint = new IPEndPoint(ipAddress, port);
        }
        else
        {
            // For hostname resolution, we'll resolve during connection
            _endPoint = new IPEndPoint(IPAddress.None, port);
            Hostname = host;
        }
        _localInterface = localInterface;
        _watchdog = CreateWatchdog();
    }

    /// <summary>
    /// Creates the drop detector shared by both constructors.
    /// </summary>
    private TransportConnectionWatchdog CreateWatchdog()
    {
        return new TransportConnectionWatchdog(
            $"TCP transport ({Hostname ?? _endPoint.Address.ToString()}:{_endPoint.Port})",
            HandleConnectionLost);
    }

    /// <summary>
    /// Gets the hostname if provided instead of IP address.
    /// </summary>
    public string? Hostname { get; }

    /// <summary>
    /// The address this transport reaches: the peer of the most recent successful connect, so a
    /// host-name transport reports what the name resolved to <i>that time</i> and follows it when
    /// a reconnect resolves somewhere else. Before any connect it is the constructed address, or
    /// <c>null</c> for a host name. It keeps the last peer across a disconnect.
    /// </summary>
    internal IPAddress? RemoteAddress =>
        _connectedAddress ?? (Hostname == null ? _endPoint.Address : null);

    /// <summary>
    /// The connected socket's peer address, IPv4-mapped addresses unwrapped; <c>null</c> when the
    /// socket cannot say.
    /// </summary>
    private static IPAddress? PeerAddressOf(TcpClient client)
    {
        try
        {
            if (client.Client?.RemoteEndPoint is IPEndPoint remote)
            {
                return remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }

        return null;
    }

    /// <summary>
    /// Gets the local interface address the outbound socket will bind to, or null to let the OS choose.
    /// </summary>
    public IPAddress? LocalInterface => _localInterface;

    /// <summary>
    /// Gets the underlying stream for read/write operations.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown when the transport has been disposed.</exception>
    /// <exception cref="TransportNotConnectedException">
    /// Thrown when the TCP connection has not been established or has dropped.
    /// </exception>
    public Stream Stream
    {
        get
        {
            ThrowIfDisposed();
            // Surface the same typed exception as the serial transport so consumers can
            // classify a not-connected transport uniformly across transport types (issue #238).
            return _networkStream ?? throw new TransportNotConnectedException("TCP transport is not connected.");
        }
    }

    /// <summary>
    /// Gets a value indicating whether the transport is connected.
    /// </summary>
    public bool IsConnected => _tcpClient?.Connected == true && _networkStream != null;

    /// <summary>
    /// Always <c>false</c>: a TCP transport reaches the device over its WiFi/LAN module.
    /// </summary>
    public bool IsUsbConnection => false;

    /// <summary>
    /// Gets information about the transport connection.
    /// </summary>
    public string ConnectionInfo
    {
        get
        {
            if (!IsConnected)
                return $"TCP: Disconnected ({_endPoint})";

            var localEndPoint = _tcpClient?.Client?.LocalEndPoint;
            return $"TCP: {localEndPoint} -> {_endPoint}";
        }
    }

    /// <summary>
    /// Occurs when the connection status changes.
    /// </summary>
    /// <remarks>
    /// A handler that throws when <see cref="TransportStatusEventArgs.IsConnected"/> is <c>true</c>
    /// fails that connect: the connection is closed again, and unless a retry succeeds the exception
    /// comes out of <see cref="ConnectAsync"/>. When it is <c>false</c> (a failed connect attempt, a
    /// disconnect, or a dropped connection) the exception is only traced and the other handlers are
    /// still called. It neither ends the retries, nor replaces the error of the connect, nor comes
    /// out of <see cref="DisconnectAsync"/>.
    /// </remarks>
    public event EventHandler<TransportStatusEventArgs>? StatusChanged;

    /// <inheritdoc />
    /// <exception cref="TimeoutException">
    /// Thrown when the final connection attempt does not complete within
    /// <see cref="ConnectionRetryOptions.ConnectionTimeout"/>.
    /// </exception>
    /// <exception cref="TransportNotConnectedException">
    /// Thrown when the transport was disconnected while it was connecting.
    /// </exception>
    public async Task ConnectAsync(
        ConnectionRetryOptions? retryOptions = null,
        CancellationToken cancellationToken = default)
    {
        // Read before the disposed check, so a dispose that this check misses is one whose signal
        // this connect sees.
        var teardownToken = Volatile.Read(ref _teardown).Token;
        ThrowIfDisposed();

        if (IsConnected)
            return;

        // Retire the previous session's drop detection before any new handle is published: a
        // reconnect straight over a dead session (no Disconnect in between) would otherwise leave
        // it armed. Arm() below starts the new session's detection once the connect succeeds.
        _watchdog.Disarm();

        // The socket this connect published, so cleaning up after it can never take down the socket
        // of a connect that has replaced it.
        TcpClient? published = null;

        await ConnectRetryExecutor.ExecuteAsync(
            retryOptions,
            connectAttempt: async (options, attemptToken) =>
            {
                // A dead socket still held from the previous session is released, not overwritten.
                (TcpClient? Client, NetworkStream? Stream) dead;
                lock (_handleLock)
                {
                    attemptToken.ThrowIfCancellationRequested();
                    dead = TakeSocket();
                }

                Release(dead);

                var client = _localInterface != null
                    ? new TcpClient(new IPEndPoint(_localInterface, 0))
                    : new TcpClient();

                try
                {
                    // Set timeouts from retry options or use defaults
                    var timeout = (int)options.ConnectionTimeout.TotalMilliseconds;
                    client.ReceiveTimeout = timeout;
                    client.SendTimeout = timeout;

                    // Two independent reasons to give up — the connect timeout and the caller's
                    // token — are linked into one source so either ends the dial itself, not just the
                    // wait for it. Which one fired is disambiguated below, because the two mean very
                    // different things to the caller.
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
                    cts.CancelAfter(options.ConnectionTimeout);

                    try
                    {
                        await DialAsync(client, cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException oce)
                        when (cts.IsCancellationRequested && !attemptToken.IsCancellationRequested)
                    {
                        // The timeout — not the caller — ended the wait, so surface the failure as what
                        // it actually is rather than a misleading TaskCanceledException
                        // (daqifi-desktop#517). A caller-driven cancel falls through this filter and
                        // propagates as OperationCanceledException, which is what callers expect from a
                        // token they signalled themselves.
                        throw new TimeoutException(
                            $"TCP connect to {Hostname ?? _endPoint.Address.ToString()}:{_endPoint.Port} " +
                            $"timed out after {options.ConnectionTimeout.TotalSeconds:0.###}s.", oce);
                    }

                    var stream = client.GetStream();

                    // After a successful connect, lower the receive timeout to a short operational
                    // value so consumer threads blocked in a synchronous read can always be stopped
                    // promptly (StopSafely). Only synchronous reads observe this; the async SD-card
                    // download path uses ReadAsync, which ignores SO_RCVTIMEO and keeps its own
                    // long timeout. See OperationalReceiveTimeoutMs.
                    client.ReceiveTimeout = OperationalReceiveTimeoutMs;

                    EnableKeepAlive(client);
                    var peer = PeerAddressOf(client);

                    // Published and armed in one step, before the executor announces the connection:
                    // a StatusChanged(true) subscriber may disconnect (which disarms) or reconnect
                    // (which arms its own session) synchronously, and arming afterwards would act on
                    // whatever the fields hold by then.
                    lock (_handleLock)
                    {
                        attemptToken.ThrowIfCancellationRequested();
                        _tcpClient = published = client;
                        _networkStream = stream;
                        _connectedAddress = peer ?? _connectedAddress;
                        _watchdog.Arm(stream);
                    }
                }
                catch
                {
                    // Not published, so nothing else will close it.
                    client.Dispose();
                    throw;
                }
            },
            onAttemptFailed: () =>
            {
                // An attempt can fail after it armed detection for its stream (a StatusChanged(true)
                // subscriber that throws fails the attempt), so the failed attempt's detection is
                // retired with its socket.
                (TcpClient? Client, NetworkStream? Stream) failed = (published, null);
                lock (_handleLock)
                {
                    if (published is not null && ReferenceEquals(_tcpClient, published))
                    {
                        _watchdog.Disarm();
                        failed = TakeSocket();
                    }
                }

                Release(failed);
                published = null;
            },
            onStatusChanged: (isConnected, error) => OnStatusChanged(isConnected, error),
            cancellationToken,
            teardownToken,
            CreateTornDownException).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the socket. The token aborts the dial, including the name lookup in front of it.
    /// </summary>
    private Task DialAsync(TcpClient client, CancellationToken cancellationToken)
    {
        if (ConnectTaskFactory != null)
        {
            return ConnectTaskFactory(client, cancellationToken);
        }

        return Hostname != null
            ? client.ConnectAsync(Hostname, _endPoint.Port, cancellationToken).AsTask()
            : client.ConnectAsync(_endPoint.Address, _endPoint.Port, cancellationToken).AsTask();
    }

    /// <summary>Whether drop detection is armed; for tests.</summary>
    internal bool IsDropDetectionArmed => _watchdog.IsArmed;

    /// <summary>
    /// Clears both references and hands back what they held. Call with <see cref="_handleLock"/> held.
    /// </summary>
    private (TcpClient? Client, NetworkStream? Stream) TakeSocket()
    {
        var held = (_tcpClient, _networkStream);
        _tcpClient = null;
        _networkStream = null;
        return held;
    }

    private static void Release((TcpClient? Client, NetworkStream? Stream) socket)
    {
        socket.Stream?.Dispose();
        socket.Client?.Dispose();
    }

    /// <summary>
    /// Ends every connect in flight, including one waiting out a backoff. Called first by every
    /// teardown, so a connect cannot redial or publish a handle after the caller has closed the
    /// transport; a connect started afterwards gets the fresh source and is unaffected.
    /// </summary>
    private void EndConnectsInFlight() =>
        Interlocked.Exchange(ref _teardown, new CancellationTokenSource()).Cancel();

    /// <summary>What a connect ended by a disconnect or a dispose throws.</summary>
    private Exception CreateTornDownException(Exception cause) =>
        _disposed
            ? new ObjectDisposedException(nameof(TcpStreamTransport))
            : new TransportNotConnectedException(
                $"TCP transport was disconnected while it was connecting ({Hostname ?? _endPoint.Address.ToString()}:{_endPoint.Port}).", cause);

    /// <summary>
    /// Turns on TCP keep-alive so a silently severed link (device powered off, WiFi dropped) fails
    /// a read instead of blocking forever with no FIN or RST ever arriving.
    /// </summary>
    /// <remarks>
    /// The per-socket tuning knobs are supported on Windows, macOS, and Linux, but a platform or
    /// socket that rejects one must not fail the connect: keep-alive is a detection improvement,
    /// not a requirement, and I/O fault escalation still covers a link that produces read errors.
    /// </remarks>
    private static void EnableKeepAlive(TcpClient client)
    {
        try
        {
            var socket = client.Client;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, KeepAliveTimeSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, KeepAliveIntervalSeconds);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, KeepAliveRetryCount);
        }
        catch (Exception)
        {
            // Not every platform/socket accepts every knob. A connection without keep-alive tuning
            // is still a working connection.
        }
    }

    /// <inheritdoc />
    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            Close();
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    /// <summary>
    /// Closes the connection. Shared by <see cref="DisconnectAsync"/> and <see cref="Dispose"/>.
    /// </summary>
    private void Close()
    {
        EndConnectsInFlight();

        // Disarm before touching the socket: closing it makes any in-flight read fail, and a
        // still-armed watchdog would report an intentional disconnect as a lost connection.
        (TcpClient? Client, NetworkStream? Stream) held;
        lock (_handleLock)
        {
            _watchdog.Disarm();
            held = TakeSocket();
        }

        // Gated on holding a socket, not on IsConnected: a socket whose last read was reset reports
        // Connected == false while it is still open, and returning early on it would leave the
        // socket held with the watchdog already disarmed, so nothing would ever close it.
        if (held is (null, null))
            return;

        try
        {
            held.Stream?.Close();
            held.Client?.Close();
        }
        catch (Exception ex)
        {
            OnStatusChanged(false, ex, held.Stream);
            throw;
        }
        finally
        {
            Release(held);
            OnStatusChanged(false, null, held.Stream);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Escalates to a lost connection only after five failures with no successful transfer in
    /// between, so a transient read error cannot tear down a healthy socket.
    /// </remarks>
    public void ReportIoFault(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        _watchdog.RecordFault(error);
    }

    TransportConnectionWatchdog.Session? IStreamSessionSource.GetReaderSession(Stream stream)
    {
        var session = _watchdog.CurrentSession;
        return ReferenceEquals(session?.Handle, stream) ? session : null;
    }

    /// <inheritdoc />
    public void ReportIoSuccess()
    {
        _watchdog.RecordSuccess();
    }

    /// <summary>
    /// Takes the connection down as lost because the device's console stopped answering, through
    /// the same path as any other detected drop (issue #1105). A no-op when no connection is up.
    /// </summary>
    /// <param name="reason">What went unanswered, for the exception attached to the loss.</param>
    /// <param name="session">
    /// The connection (<see cref="DropDetectionSession"/>) the unanswered queries went to. A report
    /// for a connection that has since been replaced does nothing.
    /// </param>
    internal void ReportUnresponsive(string reason, object session)
    {
        _watchdog.DeclareLost(
            new TransportNotConnectedException(
                $"TCP transport ({ConnectionInfo}): {reason}; the connection is treated as lost."),
            session);
    }

    /// <summary>
    /// The identity of the connection that is up now, or <c>null</c> when none is. Handed back to
    /// <see cref="ReportUnresponsive"/>, so a verdict reached on one connection can never close the
    /// connection that replaced it.
    /// </summary>
    internal object? DropDetectionSession => _watchdog.ArmedSession;

    /// <summary>
    /// Tears down a connection that was detected as dropped and reports it as a loss.
    /// </summary>
    /// <param name="error">The condition that identified the drop.</param>
    /// <param name="session">The stream of the connection the watchdog was armed for.</param>
    /// <remarks>
    /// Internal so a test can deliver a loss for a connection that has since been replaced.
    /// </remarks>
    internal void HandleConnectionLost(Exception error, object session)
    {
        // Only the connection the loss was detected on is taken down. A loss that arrives after a
        // reconnect replaced it (the detector was already running when the reconnect began) finds
        // a different stream here and leaves the new connection alone; the old socket was already
        // released by the reconnect.
        var stream = (NetworkStream)session;
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _networkStream, null, stream), stream))
        {
            return;
        }

        // Drop the references before anything that can block: IsConnected must already read false
        // when StatusChanged fires, so a handler (or the device registry's pruning) sees the truth.
        // The client is taken only if it is the one this stream belongs to.
        var client = Volatile.Read(ref _tcpClient);
        if (client is null
            || !ReferenceEquals(client.Client, stream.Socket)
            || !ReferenceEquals(Interlocked.CompareExchange(ref _tcpClient, null, client), client))
        {
            client = null;
        }

        try
        {
            OnStatusChanged(false, error, session);
        }
        finally
        {
            // Whatever happens above, the socket is released (issue #494): it is already out of its
            // field, so no later DisconnectAsync() or Dispose() would find it.
            try
            {
                stream?.Dispose();
                client?.Dispose();
            }
            catch (Exception)
            {
                // The peer is already gone; failing to close the socket changes nothing.
            }
        }
    }

    /// <summary>
    /// Raises the StatusChanged event. Only a connect being announced can throw.
    /// </summary>
    /// <param name="isConnected">The current connection status.</param>
    /// <param name="error">Any error that occurred, if applicable.</param>
    /// <param name="connection">The connection that ended, when one did.</param>
    private void OnStatusChanged(bool isConnected, Exception? error, object? connection = null)
    {
        if (StatusChanged is not { } handler)
        {
            return;
        }

        var status = new TransportStatusEventArgs(isConnected, ConnectionInfo, error) { Connection = connection };
        if (isConnected)
        {
            handler(this, status);
            return;
        }

        // One at a time: a DaqifiDevice learns that its link is gone, and starts its reconnect, from a
        // subscriber of its own, so another one that throws must not keep it from that one (issue
        // #1304). Nor may it replace the error a connect failed with, or end its retries (#1315).
        EventRaiser.Raise(handler, this, status, nameof(StatusChanged), TraceDisconnectedSubscriberError);
    }

    /// <summary>
    /// Traces a subscriber that threw when told that there is no connection. The line is composed
    /// inside the guard: the exception came out of consumer code too, so a throwing <c>ToString</c>
    /// must not disturb the watchdog or reader thread this can run on (issue #494).
    /// </summary>
    private static void TraceDisconnectedSubscriberError(TcpStreamTransport transport, string eventName, Exception error) =>
        SafeTrace(() =>
            $"[{nameof(TcpStreamTransport)}] a {eventName} subscriber threw while the end of a connection or connect attempt was being reported: {error}");

    /// <summary>
    /// Throws ObjectDisposedException if this instance has been disposed.
    /// </summary>
    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(TcpStreamTransport));
    }

    /// <summary>
    /// Disposes the transport and releases resources.
    /// </summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            // Set before connects in flight are ended, so they see why, and no connect can start after.
            _disposed = true;

            try
            {
                Close();
            }
            catch
            {
                // Ignore errors during disposal
            }

            _watchdog.Dispose();
            Release((_tcpClient, _networkStream));
        }
    }
}