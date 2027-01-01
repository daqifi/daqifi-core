using Microsoft.Extensions.Logging;

namespace Daqifi.Core.Firmware.Wifi;

/// <summary>
/// Opens the serial port of a board in WiFi update mode and brings the bridge to the module up, for
/// reading (<see cref="WifiModuleInspector"/>) and writing (<see cref="WincModuleWriter"/>).
/// </summary>
internal sealed class WincBridgeConnector
{
    private readonly Func<string, int, IWincSerialPort> _portFactory;
    private readonly ILogger _logger;
    private readonly TimeSpan _baudSettleDelay;
    private readonly TimeSpan _responseTimeout;
    private readonly TimeSpan _openTimeout;

    internal WincBridgeConnector(
        Func<string, int, IWincSerialPort> portFactory,
        ILogger logger,
        TimeSpan? baudSettleDelay = null,
        TimeSpan? responseTimeout = null,
        TimeSpan? openTimeout = null)
    {
        _portFactory = portFactory ?? throw new ArgumentNullException(nameof(portFactory));
        _logger = logger;
        _baudSettleDelay = baudSettleDelay ?? TimeSpan.FromMilliseconds(100);
        _responseTimeout = responseTimeout ?? TimeSpan.FromSeconds(2);
        _openTimeout = openTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>
    /// Opens the port, proves a bridge is listening, and negotiates up to the fast baud rate.
    /// </summary>
    /// <param name="portName">The board's serial port.</param>
    /// <param name="cancellationToken">Ends the wait for the port and for the bridge.</param>
    /// <param name="attempts">How often to ask the bridge, all over the one port that was opened.</param>
    /// <param name="retryDelay">How long to wait before asking again.</param>
    /// <param name="onPortOpened">Called when the port is open, before anything is sent.</param>
    internal WincBridgeSession Open(
        string portName,
        CancellationToken cancellationToken,
        int attempts = 1,
        TimeSpan retryDelay = default,
        Action? onPortOpened = null)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            throw new ArgumentException("Port name cannot be empty.", nameof(portName));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var port = _portFactory(portName, WifiModuleInspector.InitialBaudRate);

        // Ownership flag: once the open has been abandoned it is still running on a pool thread
        // and holding the handle, so disposing here would race it. In that case the abandonment
        // continuation owns disposal instead.
        var ownsPort = true;
        try
        {
            OpenWithTimeout(port, portName, ref ownsPort, cancellationToken);
            onPortOpened?.Invoke();

            var bridge = new WincSerialBridgeClient(port, _responseTimeout, _logger);

            for (var attempt = 1; !bridge.TryHandshake(); attempt++)
            {
                if (attempt < attempts)
                {
                    _logger.LogWarning(
                        "The bridge to the WiFi module did not answer on try {Attempt} of {Attempts}; asking again.",
                        attempt,
                        attempts);
                    cancellationToken.WaitHandle.WaitOne(retryDelay);
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }

                throw new IOException(
                    $"No WINC serial bridge responded on {portName}. The device must be in WiFi " +
                    "firmware-update (bridge) mode before the module can be reached.");
            }

            bridge.ChangeBaudRate(WifiModuleInspector.FastBaudRate, _baudSettleDelay, cancellationToken);

            // Re-handshake at the new rate: this both confirms the switch actually took and leaves
            // the bridge back in its op-code state before any command is issued.
            if (!bridge.TryHandshake())
            {
                throw new IOException(
                    $"The WINC bridge on {portName} stopped responding after switching to " +
                    $"{WifiModuleInspector.FastBaudRate} baud.");
            }

            return new WincBridgeSession(port, bridge);
        }
        catch
        {
            if (ownsPort)
            {
                port.Dispose();
            }

            throw;
        }
    }

    /// <summary>
    /// Opens the port under a hard deadline.
    /// </summary>
    /// <remarks>
    /// <see cref="System.IO.Ports.SerialPort.Open"/> can block indefinitely on a wedged or
    /// half-enumerated USB CDC device and takes no cancellation token, so the only way to stay
    /// responsive is to run it elsewhere and walk away from it. An abandoned open keeps running on
    /// a pool thread and still owns the handle, so disposal is handed to a continuation rather than
    /// done here — disposing underneath a blocked open is how you turn a hang into a crash.
    /// <paramref name="ownsPort"/> is cleared on that path so the caller does not double-dispose.
    /// </remarks>
    private void OpenWithTimeout(
        IWincSerialPort port,
        string portName,
        ref bool ownsPort,
        CancellationToken cancellationToken)
    {
        var openTask = Task.Run(port.Open, CancellationToken.None);

        try
        {
            openTask.WaitAsync(_openTimeout, cancellationToken).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            ownsPort = false;

            // Hoisted so the continuation closes over the logger rather than `this`. An open that
            // never returns keeps this continuation — and everything it captured — alive for the
            // life of the process, and it only needs the port and the logger, not the whole
            // inspector. `port` and `portName` are already parameters, so this removes the last
            // reach through the instance.
            var logger = _logger;

            openTask.ContinueWith(
                completed =>
                {
                    // Releasing the handle is the entire reason this continuation exists — the
                    // abandoned open owns the port and nothing else will ever free it. So disposal
                    // sits in a finally that nothing above can be reachable-past: a throwing logger
                    // would otherwise leak the handle and break every later open until the process
                    // exits, which is a strictly worse outcome than the fault it was reporting.
                    try
                    {
                        // Observe the abandoned open's fault. Nobody awaits this task any more, so
                        // an unobserved exception here would be exactly the silently-swallowed
                        // background failure #377/#394 set out to eliminate. Reading Exception is
                        // what marks it observed; Debug keeps the diagnostic without implying the
                        // caller must act — they already got a TimeoutException or a cancellation.
                        if (completed.Exception is { } fault)
                        {
                            logger.LogDebug(
                                fault,
                                "Abandoned open of {PortName} faulted after it was given up on.",
                                portName);
                        }
                    }
                    catch (Exception)
                    {
                        // Swallowed rather than propagated: nothing awaits this continuation
                        // either, so rethrowing would recreate the unobserved fault this whole
                        // path exists to avoid.
                    }
                    finally
                    {
                        try
                        {
                            port.Dispose();
                        }
                        catch (Exception)
                        {
                            // Best-effort cleanup of a port we already gave up on.
                        }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            if (ex is TimeoutException)
            {
                throw new TimeoutException(
                    $"Opening serial port {portName} did not complete within {_openTimeout}. The port " +
                    "may be held by another process, or the device may be half-enumerated.");
            }

            throw;
        }
    }
}

/// <summary>An open bridge to the WiFi module. Disposing it closes the port.</summary>
internal sealed class WincBridgeSession(IWincSerialPort port, WincSerialBridgeClient bridge) : IDisposable
{
    internal IWincSerialPort Port { get; } = port;

    internal WincSerialBridgeClient Bridge { get; } = bridge;

    internal WincFlashReader Reader { get; } = new(bridge);

    public void Dispose() => Port.Dispose();
}
