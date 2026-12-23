using System;
using System.Collections.Generic;
using System.IO;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Tests.TestSupport;

namespace Daqifi.Core.Tests.Device.Discovery;

/// <summary>
/// Tests for the lookups that find which processes have a serial port open (issue #1098).
/// </summary>
public class SerialPortHolderProviderTests
{
    private const string NeedsLsof = "lsof at /usr/sbin/lsof is the macOS lookup.";
    private const string NeedsProc = "/proc is the Linux lookup.";
    private const string NeedsSymlinks =
        "The fake /proc tree is built from symbolic links, which Windows creates only with extra privileges.";

    // A hang detector, not a speed check: the product's own 1 s limit is too short for a busy CI
    // runner, and GetHolders then correctly returns null (issue #1244).
    private static readonly TimeSpan RealLsofBound = TimeSpan.FromSeconds(60);

    #region macOS: lsof output

    [Fact]
    public void ParseLsofOutput_ReadsEachProcessIdAndName()
    {
        // The shape `lsof -w +c 0 -F pc -- <files>` prints, measured on macOS: a p line, a c line,
        // then one f line per descriptor. Names can contain spaces.
        var output = string.Join('\n',
            "p4242",
            "ccat",
            "f3",
            "p501",
            "cArduino IDE Helper",
            "f12",
            "f13",
            "");

        var holders = MacOsSerialPortHolderProvider.ParseLsofOutput(output);

        Assert.Equal(
            new[] { new SerialPortHolder { ProcessId = 4242, ProcessName = "cat" }, new SerialPortHolder { ProcessId = 501, ProcessName = "Arduino IDE Helper" } },
            holders);
    }

    [Fact]
    public void ParseLsofOutput_AProcessOnBothNodesOfOnePort_IsListedOnce()
    {
        // The holder list is per process, so a process that appears twice in the output (for
        // example after opening both nodes of one port) must be listed once.
        var output = "p77\r\ncscreen\r\nf5\r\np77\r\ncscreen\r\nf6\r\n";

        var holders = MacOsSerialPortHolderProvider.ParseLsofOutput(output);

        Assert.Equal(new[] { new SerialPortHolder { ProcessId = 77, ProcessName = "screen" } }, holders);
    }

    [Fact]
    public void ParseLsofOutput_WithNoOutput_ReturnsNoHolders()
    {
        // lsof prints nothing (and exits 1) when no process has the file open.
        Assert.Empty(MacOsSerialPortHolderProvider.ParseLsofOutput(string.Empty));
    }

    [Fact]
    public void ParseLsofOutput_AProcessLineWithoutANumber_IsSkipped()
    {
        var output = "pnot-a-pid\ncbroken\np9\ncminicom\n";

        var holders = MacOsSerialPortHolderProvider.ParseLsofOutput(output);

        Assert.Equal(new[] { new SerialPortHolder { ProcessId = 9, ProcessName = "minicom" } }, holders);
    }

    [Fact]
    public void ParseLsofOutput_AProcessWithNoCommandLine_HasAnEmptyName()
    {
        var holders = MacOsSerialPortHolderProvider.ParseLsofOutput("p12\nf3\n");

        Assert.Equal(new[] { new SerialPortHolder { ProcessId = 12, ProcessName = string.Empty } }, holders);
    }

    [Theory]
    [InlineData("/dev/cu.usbmodem1101", "/dev/cu.usbmodem1101", "/dev/tty.usbmodem1101")]
    [InlineData("/dev/tty.usbmodem1101", "/dev/tty.usbmodem1101", "/dev/cu.usbmodem1101")]
    public void DevicePathsFor_AMacOsNode_AlsoChecksItsSiblingNode(string port, string first, string second)
    {
        // A program on /dev/tty.X reads the same bytes as the probe on /dev/cu.X, so a check of
        // one node alone would miss it.
        Assert.Equal(new[] { first, second }, MacOsSerialPortHolderProvider.DevicePathsFor(port));
    }

    [Fact]
    public void DevicePathsFor_AnyOtherName_ChecksOnlyThatName()
    {
        Assert.Equal(new[] { "/dev/ttyACM0" }, MacOsSerialPortHolderProvider.DevicePathsFor("/dev/ttyACM0"));
    }

    [PlatformFact(TestPlatforms.Windows | TestPlatforms.Linux, because: NeedsLsof)]
    public void MacOsGetHolders_AFileThisProcessHoldsOpen_ReportsThisProcess()
    {
        // The real lsof, end to end. A regular file stands in for the device node: lsof treats
        // them the same, and a test cannot rely on a serial port being attached.
        var path = Path.GetTempFileName();
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var holders = new MacOsSerialPortHolderProvider(RealLsofBound).GetHolders(path);

                Assert.NotNull(holders);
                Assert.Contains(holders, h => h.ProcessId == Environment.ProcessId);
            }

            Assert.Empty(new MacOsSerialPortHolderProvider(RealLsofBound).GetHolders(path)!);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [PlatformFact(TestPlatforms.Windows | TestPlatforms.Linux, because: NeedsLsof)]
    public void MacOsGetHolders_APortThatDoesNotExist_ReportsNoHolders()
    {
        // lsof writes an error and exits 1 for a missing file. That is "no holder", not "unknown":
        // the probe then goes on and its own open reports the missing port.
        var holders = new MacOsSerialPortHolderProvider(RealLsofBound).GetHolders($"/dev/cu.daqifi-absent-{Guid.NewGuid():N}");

        Assert.NotNull(holders);
        Assert.Empty(holders);
    }

    #endregion

    #region Linux: /proc

    [PlatformFact(TestPlatforms.Windows, because: NeedsSymlinks)]
    public void LinuxFindHolders_AProcessWithADescriptorOnThePort_IsReportedWithItsName()
    {
        var root = CreateFakeProcRoot();
        try
        {
            AddProcess(root, 4242, "cat", "/dev/null", "/dev/ttyACM0");
            AddProcess(root, 77, "bash", "/dev/pts/0");
            Directory.CreateDirectory(Path.Combine(root, "self"));     // not a process ID
            Directory.CreateDirectory(Path.Combine(root, "9999"));     // no fd directory: skipped

            var holders = LinuxSerialPortHolderProvider.FindHolders(
                root, new HashSet<string>(StringComparer.Ordinal) { "/dev/ttyACM0" });

            Assert.Equal(new[] { new SerialPortHolder { ProcessId = 4242, ProcessName = "cat" } }, holders);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [PlatformFact(TestPlatforms.Windows, because: NeedsSymlinks)]
    public void LinuxFindHolders_WhenNoProcessHasThePortOpen_ReturnsNoHolders()
    {
        var root = CreateFakeProcRoot();
        try
        {
            AddProcess(root, 77, "bash", "/dev/pts/0");

            var holders = LinuxSerialPortHolderProvider.FindHolders(
                root, new HashSet<string>(StringComparer.Ordinal) { "/dev/ttyACM0" });

            Assert.Empty(holders);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [PlatformFact(TestPlatforms.Windows | TestPlatforms.MacOS, because: NeedsProc)]
    public void LinuxGetHolders_AFileThisProcessHoldsOpen_ReportsThisProcess()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var holders = new LinuxSerialPortHolderProvider().GetHolders(path);

                Assert.NotNull(holders);
                Assert.Contains(holders, h => h.ProcessId == Environment.ProcessId);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LinuxGetHolders_WhenTheProcRootCannotBeRead_ReportsUnknown()
    {
        // Unknown, not "nobody": the probe must then go on as it did before the check existed.
        var provider = new LinuxSerialPortHolderProvider(
            Path.Combine(Path.GetTempPath(), $"daqifi-no-proc-{Guid.NewGuid():N}"));

        Assert.Null(provider.GetHolders("/dev/ttyACM0"));
    }

    private static string CreateFakeProcRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"daqifi-fake-proc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void AddProcess(string root, int processId, string name, params string[] openFiles)
    {
        var processDirectory = Path.Combine(root, processId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var fdDirectory = Path.Combine(processDirectory, "fd");
        Directory.CreateDirectory(fdDirectory);
        File.WriteAllText(Path.Combine(processDirectory, "comm"), name + "\n");

        for (var fd = 0; fd < openFiles.Length; fd++)
        {
            File.CreateSymbolicLink(
                Path.Combine(fdDirectory, fd.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                openFiles[fd]);
        }
    }

    #endregion

    [PlatformFact(TestPlatforms.Linux | TestPlatforms.MacOS, because: "Windows reports a busy port from the failed open.")]
    public void Factory_OnWindows_ChecksNoHolders()
    {
        Assert.Same(NullSerialPortHolderProvider.Instance, SerialPortHolderProviderFactory.CreateForCurrentPlatform());
    }
}
