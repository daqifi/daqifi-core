using System.IO.Ports;
using Daqifi.Core.Communication.Transport;

namespace Daqifi.Core.Tests.Communication.Transport;

/// <summary>
/// What a reconnect waiting for an unplugged port reads from the transport (issue #1110): absence
/// only for a port the probe has seen present while it was open, and whether periodic presence
/// polling is on or not.
/// </summary>
public class SerialStreamTransportReturningPortTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public void AKnownPort_IsReportedGoneAndBack(int livenessIntervalMs)
    {
        // Interval zero is an application that relies on I/O faults to detect drops. It still
        // needs the wait, so the baseline is taken without the periodic timer.
        var present = true;
        using var transport = Armed(livenessIntervalMs, () => present);

        present = false;
        Assert.False(transport.TryObserveReturningPort());

        present = true;
        Assert.True(transport.TryObserveReturningPort());
    }

    [Fact]
    public void WithPollingOff_NoTimerIsStarted()
    {
        using var transport = Armed(0, () => true);

        Assert.False(transport.IsLivenessMonitorActive);
    }

    [Fact]
    public void APortTheProbeNeverSaw_IsNoEvidenceEitherWay()
    {
        // A platform that lists the port under another spelling would otherwise read as "gone"
        // forever and hold a reconnect to its deadline for nothing.
        using var transport = Armed(0, () => false);

        Assert.Null(transport.TryObserveReturningPort());
    }

    [Fact]
    public void AProbeThatThrowsAtConnect_IsNoEvidenceEitherWay()
    {
        var calls = 0;
        using var transport = Armed(0, () => ++calls == 1 ? throw new IOException("enumeration failed") : false);

        Assert.Null(transport.TryObserveReturningPort());
    }

    [Fact]
    public void BeforeAnyConnect_ThereIsNoEvidence()
    {
        using var transport = new SerialStreamTransport("/dev/ttyReturning1110")
        {
            PortPresenceProbe = _ => false,
        };

        Assert.Null(transport.TryObserveReturningPort());
    }

    private static SerialStreamTransport Armed(int livenessIntervalMs, Func<bool> presence)
    {
        var transport = new SerialStreamTransport(
            "/dev/ttyReturning1110",
            new SerialTransportOptions { LivenessCheckInterval = TimeSpan.FromMilliseconds(livenessIntervalMs) })
        {
            PortPresenceProbe = _ => presence(),
        };

        transport.SetSerialPortForTesting(new SerialPort("/dev/ttyReturning1110"));
        transport.StartDropDetection();
        return transport;
    }
}
