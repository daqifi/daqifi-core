using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Core.Firmware.Wifi;

/// <summary>
/// Managed, cross-platform access to the WINC module over its UART serial bridge — no external
/// tool, so it works on Linux and macOS where Microchip's programmer does not run.
/// </summary>
/// <remarks>
/// <para>
/// <b>This inspects; it does not flash.</b> It implements the non-destructive half of the WINC
/// protocol — bridge handshake, baud negotiation, chip and flash identity, and flash
/// read-back/verify — and the name says so rather than hiding it behind a "flasher" that cannot
/// write.
/// </para>
/// <para>
/// Writing is a separate thing that a caller has to ask for by name: see
/// <see cref="FirmwareUpdateServiceOptions.UseBuiltInWifiModuleWriter"/>.
/// </para>
/// </remarks>
public sealed class WifiModuleInspector
{
    /// <summary>Rate the bridge starts at before renegotiation.</summary>
    public const int InitialBaudRate = 115200;

    /// <summary>
    /// Rate the bridge is moved to for bulk transfer, matching Microchip's tool.
    /// </summary>
    /// <remarks>
    /// Over the DAQiFi device's USB-CDC link this is largely ceremonial — CDC ignores the line
    /// rate — but the exchange still has to happen: it is what the bridge expects, and completing
    /// it proves the command path works before any bulk transfer starts.
    /// </remarks>
    public const int FastBaudRate = 500000;

    private readonly WincBridgeConnector _connector;
    private readonly ILogger _logger;

    /// <summary>
    /// Creates an inspector that opens real serial ports.
    /// </summary>
    public WifiModuleInspector(ILogger<WifiModuleInspector>? logger = null)
        : this((port, baud) => new SystemWincSerialPort(port, baud), logger)
    {
    }

    /// <summary>
    /// Test seam: supply the serial port implementation.
    /// </summary>
    internal WifiModuleInspector(
        Func<string, int, IWincSerialPort> portFactory,
        ILogger? logger = null,
        TimeSpan? baudSettleDelay = null,
        TimeSpan? responseTimeout = null,
        TimeSpan? openTimeout = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _connector = new WincBridgeConnector(portFactory, _logger, baudSettleDelay, responseTimeout, openTimeout);
    }

    /// <summary>
    /// Opens the bridge, handshakes, moves to <see cref="FastBaudRate"/>, and reports the module's
    /// chip and flash identity. Changes nothing on the device.
    /// </summary>
    public Task<WifiModuleIdentity> ReadIdentityAsync(
        string portName,
        CancellationToken cancellationToken = default)
        => Task.Run(() => ReadIdentity(portName, cancellationToken), cancellationToken);

    /// <summary>
    /// Reads a span of the module's SPI flash. Changes nothing on the device.
    /// </summary>
    public Task<byte[]> ReadFlashAsync(
        string portName,
        uint offset,
        int length,
        CancellationToken cancellationToken = default)
        => Task.Run(() => ReadFlash(portName, offset, length, cancellationToken), cancellationToken);

    private WifiModuleIdentity ReadIdentity(string portName, CancellationToken cancellationToken)
    {
        using var session = OpenSession(portName, cancellationToken);

        // Each bridge exchange is individually bounded by the response timeout, but a caller who
        // cancels should not have to wait out the remaining ones.
        cancellationToken.ThrowIfCancellationRequested();
        var chipId = session.Reader.ReadChipId();

        cancellationToken.ThrowIfCancellationRequested();
        var flashId = session.Reader.ReadFlashJedecId();

        _logger.LogInformation(
            "WINC identity: chipId=0x{ChipId:X8} flashJedecId=0x{FlashId:X8} baud={Baud}.",
            chipId,
            flashId,
            session.Port.BaudRate);

        return new WifiModuleIdentity
        {
            ChipId = chipId,
            FlashJedecId = flashId,
            IsRecognizedWinc = WincFlashReader.IsKnownWincChipId(chipId),
            NegotiatedBaudRate = session.Port.BaudRate
        };
    }

    private byte[] ReadFlash(string portName, uint offset, int length, CancellationToken cancellationToken)
    {
        using var session = OpenSession(portName, cancellationToken);
        return session.Reader.ReadFlash(offset, length, cancellationToken);
    }

    private WincBridgeSession OpenSession(string portName, CancellationToken cancellationToken) =>
        _connector.Open(portName, cancellationToken);
}
