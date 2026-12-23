using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;

namespace Daqifi.Core.Tests.Device.Discovery;

/// <summary>
/// Issue #1210: on Linux a user who is not in <c>dialout</c> cannot open <c>/dev/ttyACM0</c>.
/// The probe gets the same <see cref="UnauthorizedAccessException"/> as for a port that another
/// program holds, so discovery reported the port as busy and the app told the user to close a
/// program that did not exist. A present port that refuses to open is now classified by asking
/// the OS whether the user may open it.
/// </summary>
[Collection("SerialDeviceFinder static port-claim state")]
public class SerialDeviceFinderAccessDeniedTests
{
    // On macOS and Linux, SerialPort.Open() reports a device path that does not exist as
    // UnauthorizedAccessException, the same exception as a refused open. An absent path that the
    // injected enumeration still lists therefore drives the real probe into its refused-open
    // branch without hardware (see SerialDeviceFinderTests). Windows reports an absent COM port as
    // a not-found IOException, which never reaches that branch.
    private const string AbsentPortIsNotRefusedOnWindows =
        "Windows reports an absent COM port as a not-found IOException, not the " +
        "UnauthorizedAccessException that reaches the refused-open branch.";

    [PlatformFact(TestPlatforms.Windows, because: AbsentPortIsNotRefusedOnWindows)]
    public async Task DiscoverAsync_ARefusedPortTheUserMayNotOpen_IsReportedAccessDenied()
    {
        var port = CreateAbsentDevicePath();
        var asked = new ConcurrentBag<string>();
        using var finder = NewFinder(port, p =>
        {
            asked.Add(p);
            return false;
        });

        await finder.DiscoverAsync();

        var busy = Assert.Single(((IBusyPortReporter)finder).TakeBusyPortsFromLastPass());
        Assert.Equal(port, busy.PortName);
        Assert.Equal(BusySerialPortReason.AccessDenied, busy.Reason);
        Assert.Equal(new[] { port }, asked);
    }

    [PlatformFact(TestPlatforms.Windows, because: AbsentPortIsNotRefusedOnWindows)]
    public async Task DiscoverAsync_ARefusedPortTheUserMayOpen_IsReportedInUse()
    {
        // The user may open the node, so the refusal is another program's lock.
        Assert.Equal(BusySerialPortReason.InUse, await ReasonForARefusedPortAsync(_ => true));
    }

    [PlatformFact(TestPlatforms.Windows, because: AbsentPortIsNotRefusedOnWindows)]
    public async Task DiscoverAsync_ARefusedPortTheOsCannotClassify_IsReportedInUse()
    {
        // No evidence of a permission gate: the report stays what it was before this check.
        Assert.Equal(BusySerialPortReason.InUse, await ReasonForARefusedPortAsync(_ => null));
    }

    [PlatformFact(TestPlatforms.Windows, because: AbsentPortIsNotRefusedOnWindows)]
    public async Task DiscoverAsync_AnAccessCheckThatThrows_KeepsTheBusyReportAsInUse()
    {
        Assert.Equal(
            BusySerialPortReason.InUse,
            await ReasonForARefusedPortAsync(_ => throw new InvalidOperationException("boom")));
    }

    private static async Task<BusySerialPortReason> ReasonForARefusedPortAsync(Func<string, bool?> portAccessProbe)
    {
        using var finder = NewFinder(CreateAbsentDevicePath(), portAccessProbe);

        await finder.DiscoverAsync();

        return Assert.Single(((IBusyPortReporter)finder).TakeBusyPortsFromLastPass()).Reason;
    }

    [PlatformFact(TestPlatforms.Windows, because: AbsentPortIsNotRefusedOnWindows)]
    public async Task ContinuousDiscovery_ARefusedPortTheUserMayNotOpen_IsAccessDeniedInThePassReport()
    {
        // What an app reads to say "add your user to dialout" instead of "close the other program".
        var port = CreateAbsentDevicePath();
        var reports = new BlockingCollection<DiscoveryPassReport>();
        var inner = NewFinder(port, _ => false);
        using var continuous = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            Interval = TimeSpan.FromMilliseconds(10),
            PassTimeout = TimeSpan.FromSeconds(5),
            Progress = new DirectProgress(reports.Add)
        });

        continuous.Start();
        Assert.True(reports.TryTake(out var report, TimeSpan.FromSeconds(10)), "no pass was reported");
        await continuous.StopAsync();

        var busy = Assert.Single(report.BusyPorts);
        Assert.Equal(port, busy.PortName);
        Assert.Equal(BusySerialPortReason.AccessDenied, busy.Reason);
        Assert.Empty(busy.Holders);
    }

    [Fact]
    public void ToPublicBusyPorts_CarriesTheReason()
    {
        var busy = ContinuousDeviceFinder.ToPublicBusyPorts(new[]
        {
            new BusyPort("/dev/ttyACM0", null, Reason: BusySerialPortReason.AccessDenied),
            new BusyPort("/dev/ttyACM1", null),
        });

        Assert.Equal(BusySerialPortReason.AccessDenied, busy[0].Reason);
        Assert.Equal(BusySerialPortReason.InUse, busy[1].Reason);
    }

    [Fact]
    public void ToPublicBusyPorts_OnePortReportedAsDeniedAndAsInUse_IsInUse()
    {
        // An entry that found the port held is positive evidence; "denied" is only reported when
        // every entry for the port agrees.
        var busy = ContinuousDeviceFinder.ToPublicBusyPorts(new[]
        {
            new BusyPort("/dev/ttyACM0", null, Reason: BusySerialPortReason.AccessDenied),
            new BusyPort("/dev/ttyACM0", null, Reason: BusySerialPortReason.InUse),
        });

        Assert.Equal(BusySerialPortReason.InUse, Assert.Single(busy).Reason);
    }

    [Fact]
    public void ToPublicBusyPorts_ADeniedEntryWithKnownHolders_IsInUse()
    {
        var cat = new SerialPortHolder { ProcessId = 4242, ProcessName = "cat" };
        var busy = ContinuousDeviceFinder.ToPublicBusyPorts(new[]
        {
            new BusyPort("/dev/ttyACM0", null, new[] { cat }, BusySerialPortReason.AccessDenied),
        });

        Assert.Equal(BusySerialPortReason.InUse, Assert.Single(busy).Reason);
    }

    [Fact]
    public void BusySerialPort_ByDefault_IsInUse()
    {
        // A consumer or test that builds one without a reason keeps the meaning the type had
        // before the reason existed.
        Assert.Equal(BusySerialPortReason.InUse, new BusySerialPort { PortName = "COM3" }.Reason);
    }

    [Theory]
    [InlineData(false, BusySerialPortReason.AccessDenied)]
    [InlineData(true, BusySerialPortReason.InUse)]
    [InlineData(null, BusySerialPortReason.InUse)]
    public void ClassifyRefusedOpen_IsAccessDeniedOnlyOnPositiveEvidence(bool? mayOpen, BusySerialPortReason expected)
    {
        Assert.Equal(expected, SerialPortAccess.ClassifyRefusedOpen(mayOpen));
    }

    // --- The real OS check -----------------------------------------------------------------

    private const string NoPermissionGateOnWindows =
        "Windows COM ports have no per-user permission gate, so the check is not made there.";

    [PlatformFact(TestPlatforms.Windows, because: NoPermissionGateOnWindows)]
    [UnsupportedOSPlatform("windows")]
    public void CurrentUserMayOpen_ANodeTheUserCanReadAndWrite_IsTrue()
    {
        WithTempFile(UnixFileMode.UserRead | UnixFileMode.UserWrite, path =>
            Assert.True(SerialPortAccess.CurrentUserMayOpen(path)));
    }

    [PlatformFact(TestPlatforms.Windows, because: NoPermissionGateOnWindows)]
    [UnsupportedOSPlatform("windows")]
    public void CurrentUserMayOpen_ANodeWithNoPermission_IsFalse()
    {
        // The dialout case: the node is there and this user may not read or write it. A
        // privileged process passes access(2) for any mode, which is also what its open would do.
        WithTempFile(UnixFileMode.None, path =>
            Assert.Equal(Environment.IsPrivilegedProcess, SerialPortAccess.CurrentUserMayOpen(path)));
    }

    [PlatformFact(TestPlatforms.Windows, because: NoPermissionGateOnWindows)]
    public void CurrentUserMayOpen_ANodeThatDoesNotExist_IsUnknown()
    {
        // ENOENT says nothing about permission, so it must not become AccessDenied.
        Assert.Null(SerialPortAccess.CurrentUserMayOpen(CreateAbsentDevicePath()));
    }

    [PlatformFact(TestPlatforms.Linux | TestPlatforms.MacOS, because: "This pins the Windows answer.")]
    public void CurrentUserMayOpen_OnWindows_IsUnknown()
    {
        Assert.Null(SerialPortAccess.CurrentUserMayOpen("COM3"));
    }

    [UnsupportedOSPlatform("windows")]
    private static void WithTempFile(UnixFileMode mode, Action<string> test)
    {
        var path = Path.Combine(Path.GetTempPath(), $"daqifi-core-access-{Guid.NewGuid():N}");
        File.WriteAllBytes(path, Array.Empty<byte>());
        try
        {
            File.SetUnixFileMode(path, mode);
            test(path);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(path);
        }
    }

    private static SerialDeviceFinder NewFinder(string port, Func<string, bool?> portAccessProbe)
        => new(
            9600,
            new NoDescriptorProvider(),
            portNameProvider: () => new[] { port },
            usbLocationProvider: new NoLocationProvider(),
            portAccessProbe: portAccessProbe);

    /// <summary>
    /// A POSIX device path checked to be absent, and shaped to survive the finder's name filter.
    /// </summary>
    private static string CreateAbsentDevicePath()
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = $"/dev/tty.daqifi-core-absent-access-{Guid.NewGuid():N}";
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not generate an absent device path.");
    }

    private sealed class NoDescriptorProvider : IUsbPortDescriptorProvider
    {
        // Unclassified, so the port falls through to the name filter and is probed.
        public UsbPortDescriptor? GetDescriptor(string portName) => null;
    }

    private sealed class NoLocationProvider : IUsbLocationProvider
    {
        public string? GetLocationKey(string portNameOrDevicePath) => null;
    }

    private sealed class DirectProgress(Action<DiscoveryPassReport> report) : IProgress<DiscoveryPassReport>
    {
        public void Report(DiscoveryPassReport value) => report(value);
    }
}
