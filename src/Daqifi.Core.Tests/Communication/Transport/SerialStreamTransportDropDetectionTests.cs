using System.IO.Ports;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Tests.TestSupport;

namespace Daqifi.Core.Tests.Communication.Transport;

/// <summary>
/// Issue #382 for the serial transport: a physically unplugged device must be reported as a drop
/// within a bounded time, an intentional disconnect must not be, and the port-presence check must
/// never fire on a platform where it cannot see the port it is watching.
/// </summary>
/// <remarks>
/// The port-presence probe is substituted so "the cable was pulled" is reproducible without
/// hardware; the real probe is covered separately by <see cref="IsPortEnumerated_ForAPortThatDoesNotExist_ReportsAbsent"/>
/// and the bench validation on the PR.
/// </remarks>
public class SerialStreamTransportDropDetectionTests
{
    private static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(50);

    [Fact]
    public void WhenThePortStopsBeingPresent_TransportReportsTheDrop()
    {
        var present = true;
        using var transport = new SerialStreamTransport("/dev/ttyTest382", new SerialTransportOptions { LivenessCheckInterval = FastInterval })
        {
            PortPresenceProbe = _ => Volatile.Read(ref present)
        };

        var dropped = new ManualResetEventSlim(false);
        TransportStatusEventArgs? captured = null;
        transport.StatusChanged += (_, e) =>
        {
            if (e.IsConnected)
            {
                return;
            }

            captured = e;
            dropped.Set();
        };

        transport.SetSerialPortForTesting(new SerialPort("COM-test"));

        transport.StartDropDetection();
        Assert.True(transport.IsLivenessMonitorActive);

        // The cable is pulled: the port stops being enumerated.
        Volatile.Write(ref present, false);

        Assert.True(dropped.Wait(TimeSpan.FromSeconds(10)), "the transport never reported the unplug");
        Assert.False(transport.IsConnected);
        Assert.IsType<TransportNotConnectedException>(captured!.Error);
        Assert.Contains("/dev/ttyTest382", captured.Error!.Message);
        Assert.False(transport.IsLivenessMonitorActive);
    }

    [Fact]
    public void WhenThePortMomentarilyDisappearsAndComesBack_NoDropIsReported()
    {
        // A single hiccup in the enumeration is not an unplug.
        var present = 1;
        using var transport = new SerialStreamTransport("/dev/ttyTest382", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.FromHours(1) })
        {
            // Alternates absent/present on every poll, so the miss run never reaches the threshold.
            PortPresenceProbe = _ => Interlocked.Increment(ref present) % 2 == 0
        };

        var drops = 0;
        transport.StatusChanged += (_, e) =>
        {
            if (!e.IsConnected)
            {
                Interlocked.Increment(ref drops);
            }
        };

        transport.SetSerialPortForTesting(new SerialPort("COM-test"));

        transport.StartDropDetection();

        for (var i = 0; i < 50; i++)
        {
            transport.PollLivenessForTesting();
        }

        Assert.Equal(0, Volatile.Read(ref drops));
        Assert.True(transport.IsLivenessMonitorActive);
    }

    [Fact]
    public void WhenTheProbeCannotSeeThePortAtConnectTime_TheCheckIsNotArmed()
    {
        // A platform (or port-name spelling) the probe cannot see must disable the check rather
        // than report a drop on every poll. I/O fault escalation still covers such a port.
        using var transport = new SerialStreamTransport("COM-not-enumerated", new SerialTransportOptions { LivenessCheckInterval = FastInterval })
        {
            PortPresenceProbe = _ => false
        };

        var drops = 0;
        transport.StatusChanged += (_, e) =>
        {
            if (!e.IsConnected)
            {
                Interlocked.Increment(ref drops);
            }
        };

        transport.SetSerialPortForTesting(new SerialPort("COM-test"));

        transport.StartDropDetection();

        Assert.False(transport.IsLivenessMonitorActive);
        for (var i = 0; i < TransportConnectionWatchdog.PresenceMissThreshold * 5; i++)
        {
            transport.PollLivenessForTesting();
        }
        Assert.Equal(0, Volatile.Read(ref drops));
    }

    [Fact]
    public void WhenThePortIsReplacedUnderTheSameName_TheDropIsReported()
    {
        // Issue #1322: a restarting device is off USB for about a second, between two polls. The name
        // is there at every poll, but the open handle belongs to the port that went away.
        var handleAlive = true;
        using var transport = CreatePresentPort(_ => handleAlive);
        var drops = CountDrops(transport);
        transport.StartDropDetection();

        transport.PollLivenessForTesting();
        handleAlive = false;
        transport.PollLivenessForTesting();
        handleAlive = true;
        transport.PollLivenessForTesting();
        handleAlive = false;
        transport.PollLivenessForTesting();
        Assert.Empty(drops); // One refusal at a time is not a drop.

        transport.PollLivenessForTesting();

        Assert.IsType<TransportNotConnectedException>(Assert.Single(drops));
        Assert.False(transport.IsLivenessMonitorActive);
    }

    [Fact]
    public void WhenTheWatchedPortClosesByItself_TheDropIsReported()
    {
        // On Windows .NET marks the port closed when the device goes, and then the modem status throws.
        // The name can be back by the next poll.
        var opened = true;
        using var transport = CreatePresentPort(port => opened || port.CDHolding);
        var drops = CountDrops(transport);
        transport.StartDropDetection();
        opened = false; // The test port was never open, so its real modem status throws.

        transport.PollLivenessForTesting();
        Assert.Empty(drops);
        transport.PollLivenessForTesting();

        Assert.IsType<TransportNotConnectedException>(Assert.Single(drops));
    }

    [Theory]
    [InlineData(false)] // A driver without modem status, such as a pseudo-terminal.
    [InlineData(true)] // A port that is closed here.
    public void WhenTheHandleNeverAnswered_ItIsNotHeldAgainstThePort(bool throws)
    {
        using var transport = CreatePresentPort(_ => throws ? throw new InvalidOperationException("The port is closed.") : false);
        var drops = CountDrops(transport);
        transport.StartDropDetection();
        Assert.True(transport.IsLivenessMonitorActive);

        for (var i = 0; i < TransportConnectionWatchdog.PresenceMissThreshold * 5; i++)
        {
            transport.PollLivenessForTesting();
        }

        Assert.Empty(drops);
    }

    [Fact]
    public async Task WhenTheCloseNeverReturns_DisconnectStillEnds()
    {
        // Issue #1322: with a write queued on a port whose device restarted, SerialPort.Close hangs.
        using var never = new ManualResetEventSlim();
        using var transport = CreatePresentPort(_ => true);
        transport.PortCloser = _ => never.Wait();
        var drops = CountDrops(transport);
        transport.StartDropDetection();

        try
        {
            await Task.Run(() => transport.DisconnectAsync()).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Null(Assert.Single(drops));
            Assert.False(transport.IsConnected);
        }
        finally
        {
            never.Set();
        }
    }

    [Fact]
    public async Task WhenTheCloseOfALostPortNeverReturns_TheNextConnectionIsStillWatched()
    {
        // The loss is reported from the presence poll, so a close that kept that poll from returning
        // would leave the reconnected port without one.
        using var never = new ManualResetEventSlim();
        SerialPort? restarted = null;
        using var transport = CreatePresentPort(port => !ReferenceEquals(port, restarted));
        transport.PortCloser = _ => never.Wait();
        var drops = CountDrops(transport);

        try
        {
            for (var connection = 1; connection <= 2; connection++)
            {
                var port = new SerialPort("COM-test");
                transport.SetSerialPortForTesting(port);
                transport.StartDropDetection();
                restarted = port;

                await Task.Run(() =>
                {
                    transport.PollLivenessForTesting();
                    transport.PollLivenessForTesting();
                }).WaitAsync(TimeSpan.FromSeconds(30));

                Assert.Equal(connection, drops.Count);
            }
        }
        finally
        {
            never.Set();
        }
    }

    [Fact]
    public async Task WhenTheCloseFails_DisconnectReportsTheFailure()
    {
        using var transport = CreatePresentPort(_ => true);
        transport.PortCloser = _ => throw new IOException("close failed");

        var error = await Assert.ThrowsAsync<IOException>(() => transport.DisconnectAsync());

        Assert.Equal("close failed", error.Message);
    }

    /// <summary>A port whose name is always there, polled only when the test says so.</summary>
    private static SerialStreamTransport CreatePresentPort(Func<SerialPort, bool> handleProbe)
    {
        var transport = new SerialStreamTransport("/dev/ttyTest1322", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.FromHours(1) })
        {
            PortPresenceProbe = _ => true,
            PortHandleProbe = handleProbe
        };
        transport.SetSerialPortForTesting(new SerialPort("COM-test"));
        return transport;
    }

    /// <summary>The error of every end of a connection the transport reports.</summary>
    private static System.Collections.Concurrent.ConcurrentQueue<Exception?> CountDrops(SerialStreamTransport transport)
    {
        var drops = new System.Collections.Concurrent.ConcurrentQueue<Exception?>();
        transport.StatusChanged += (_, e) =>
        {
            if (!e.IsConnected)
            {
                drops.Enqueue(e.Error);
            }
        };
        return drops;
    }

    [Fact]
    public void WhenThePresenceProbeStartsThrowing_NoDropIsReported()
    {
        // A probe that cannot answer is a failure to observe, not evidence the port went away.
        // Before this was fixed the default probe swallowed its own exceptions and returned
        // "absent", so two transient enumeration failures looked like two consecutive misses and
        // closed a healthy connection.
        var firstCall = true;
        using var transport = new SerialStreamTransport("/dev/ttyTest382", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.FromHours(1) })
        {
            PortPresenceProbe = _ =>
            {
                if (firstCall)
                {
                    firstCall = false;
                    return true;
                }

                throw new UnauthorizedAccessException("the probe could not run");
            }
        };

        var drops = 0;
        transport.StatusChanged += (_, e) =>
        {
            if (!e.IsConnected)
            {
                Interlocked.Increment(ref drops);
            }
        };

        transport.SetSerialPortForTesting(new SerialPort("COM-test"));

        transport.StartDropDetection();
        Assert.True(transport.IsLivenessMonitorActive);

        for (var i = 0; i < TransportConnectionWatchdog.PresenceMissThreshold * 5; i++)
        {
            transport.PollLivenessForTesting();
        }

        Assert.Equal(0, Volatile.Read(ref drops));
        Assert.True(transport.IsLivenessMonitorActive);
    }

    [Fact]
    public void WhenThePresenceProbeThrowsAtConnectTime_TheCheckIsNotArmedAndConnectStillSucceeds()
    {
        // No baseline observation means nothing to compare later polls against, so the check stays
        // off — and the failure must not escape into the caller's successful connect.
        using var transport = new SerialStreamTransport("/dev/ttyTest382", new SerialTransportOptions { LivenessCheckInterval = FastInterval })
        {
            PortPresenceProbe = _ => throw new UnauthorizedAccessException("the probe could not run")
        };

        var drops = 0;
        transport.StatusChanged += (_, e) =>
        {
            if (!e.IsConnected)
            {
                Interlocked.Increment(ref drops);
            }
        };

        transport.SetSerialPortForTesting(new SerialPort("COM-test"));

        transport.StartDropDetection();

        Assert.False(transport.IsLivenessMonitorActive);
        for (var i = 0; i < TransportConnectionWatchdog.PresenceMissThreshold * 5; i++)
        {
            transport.PollLivenessForTesting();
        }
        Assert.Equal(0, Volatile.Read(ref drops));

        // Fault escalation still covers the port.
        for (var i = 0; i < TransportConnectionWatchdog.ConsecutiveFaultThreshold; i++)
        {
            transport.ReportIoFault(new IOException("device gone"));
        }

        Assert.Equal(1, Volatile.Read(ref drops));
    }

    [Fact]
    public void WhenTheLivenessIntervalIsZero_TheCheckIsDisabled()
    {
        using var transport = new SerialStreamTransport("/dev/ttyTest382", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.Zero })
        {
            PortPresenceProbe = _ => true
        };

        transport.SetSerialPortForTesting(new SerialPort("COM-test"));

        transport.StartDropDetection();

        Assert.False(transport.IsLivenessMonitorActive);
    }

    [Fact]
    public async Task AfterAnIntentionalDisconnect_ThePortDisappearingReportsNothing()
    {
        // Releasing the port makes it stop being "ours"; that must never be re-reported as a loss
        // on top of the disconnect the caller asked for.
        var present = true;
        using var transport = new SerialStreamTransport("/dev/ttyTest382", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.FromHours(1) })
        {
            PortPresenceProbe = _ => Volatile.Read(ref present)
        };

        transport.SetSerialPortForTesting(new SerialPort("COM-test"));

        transport.StartDropDetection();
        Assert.True(transport.IsLivenessMonitorActive);

        await transport.DisconnectAsync();

        var drops = 0;
        transport.StatusChanged += (_, e) =>
        {
            if (!e.IsConnected)
            {
                Interlocked.Increment(ref drops);
            }
        };

        Volatile.Write(ref present, false);
        for (var i = 0; i < 10; i++)
        {
            transport.PollLivenessForTesting();
        }

        Assert.False(transport.IsLivenessMonitorActive);
        Assert.Equal(0, Volatile.Read(ref drops));
    }

    [Fact]
    public void PersistentIoFaults_ReportTheDrop_ButABlipDoesNot()
    {
        using var transport = new SerialStreamTransport("/dev/ttyTest382", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.Zero });

        var drops = 0;
        TransportStatusEventArgs? captured = null;
        transport.StatusChanged += (_, e) =>
        {
            if (e.IsConnected)
            {
                return;
            }

            captured = e;
            Interlocked.Increment(ref drops);
        };

        transport.SetSerialPortForTesting(new SerialPort("COM-test"));

        transport.StartDropDetection();

        // The blip: repeated failures that keep recovering must never disconnect.
        for (var round = 0; round < 10; round++)
        {
            for (var i = 0; i < TransportConnectionWatchdog.ConsecutiveFaultThreshold - 1; i++)
            {
                transport.ReportIoFault(new IOException("blip"));
            }

            transport.ReportIoSuccess();
        }

        Assert.Equal(0, Volatile.Read(ref drops));

        // The real thing: an unbroken run of failures.
        for (var i = 0; i < TransportConnectionWatchdog.ConsecutiveFaultThreshold; i++)
        {
            transport.ReportIoFault(new IOException("device gone"));
        }

        Assert.Equal(1, Volatile.Read(ref drops));
        Assert.IsType<TransportNotConnectedException>(captured!.Error);
    }

    [Fact]
    public void ReportIoFault_BeforeAnyConnection_IsIgnored()
    {
        using var transport = new SerialStreamTransport("/dev/ttyTest382");

        var drops = 0;
        transport.StatusChanged += (_, e) =>
        {
            if (!e.IsConnected)
            {
                Interlocked.Increment(ref drops);
            }
        };

        for (var i = 0; i < TransportConnectionWatchdog.ConsecutiveFaultThreshold * 3; i++)
        {
            transport.ReportIoFault(new IOException("no connection to lose"));
        }

        Assert.Equal(0, Volatile.Read(ref drops));
    }

    [Fact]
    public void ReportIoFault_WithNullError_Throws()
    {
        using var transport = new SerialStreamTransport("/dev/ttyTest382");

        Assert.Throws<ArgumentNullException>(() => transport.ReportIoFault(null!));
    }

    [Fact]
    public void Options_WithNegativeLivenessInterval_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SerialStreamTransport("/dev/ttyTest382", new SerialTransportOptions { LivenessCheckInterval = TimeSpan.FromSeconds(-1) }));
    }

    [Fact]
    public void IsPortEnumerated_ForAPortThatDoesNotExist_ReportsAbsent()
    {
        // The real probe, no substitution: neither the framework enumeration nor the filesystem
        // knows this port on any platform.
        Assert.False(SerialStreamTransport.IsPortEnumerated("COM-daqifi-382-does-not-exist"));
        Assert.False(SerialStreamTransport.IsPortEnumerated("/dev/daqifi-382-does-not-exist"));
    }

    [PlatformFact(
        TestPlatforms.Windows,
        "Windows COM names are not filesystem paths, so the device-node fallback cannot be observed there.")]
    public void IsPortEnumerated_ForAnExistingDeviceNodePath_ReportsPresent()
    {
        // The Unix fallback: a port the framework enumeration happens not to return is still
        // present if its device node exists.
        var path = Path.GetTempFileName();
        try
        {
            Assert.StartsWith("/", path);
            Assert.True(SerialStreamTransport.IsPortEnumerated(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
