using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// Finds the processes that have a serial port open, so discovery can leave a port alone that
/// another program uses (issue #1098).
/// </summary>
/// <remarks>
/// On Windows an open serial port cannot be opened a second time: the open throws, and
/// <see cref="SerialDeviceFinder"/> already records the port as busy from that. On macOS and Linux
/// a second open succeeds unless the first program asked for exclusive use (TIOCEXCL), and
/// <c>cat</c>, <c>screen</c> and most serial terminals do not ask for it. The probe then shares the
/// port with that program and each gets only part of the bytes. So on those platforms the holders
/// must be found BEFORE the open.
/// </remarks>
internal interface ISerialPortHolderProvider
{
    /// <summary>
    /// Returns the processes that have <paramref name="portName"/> open: an empty list when no
    /// process does, or <see langword="null"/> when this provider cannot tell. Must not throw.
    /// </summary>
    IReadOnlyList<SerialPortHolder>? GetHolders(string portName);
}

/// <summary>
/// A provider that never knows. Used on Windows, where the open itself reports a busy port, and
/// on platforms with no holder lookup.
/// </summary>
internal sealed class NullSerialPortHolderProvider : ISerialPortHolderProvider
{
    public static readonly NullSerialPortHolderProvider Instance = new();

    private NullSerialPortHolderProvider()
    {
    }

    public IReadOnlyList<SerialPortHolder>? GetHolders(string portName) => null;
}

/// <summary>
/// Finds port holders with <c>lsof</c> on macOS.
/// </summary>
internal sealed class MacOsSerialPortHolderProvider : ISerialPortHolderProvider
{
    private const string LsofPath = "/usr/sbin/lsof";

    // Measured 0.1-0.25 s on a laptop. The lookup runs inside the per-port probe, under
    // SerialDeviceFinder's hard per-port timeout, so a stuck lsof must give up well before that.
    private static readonly TimeSpan LsofTimeout = TimeSpan.FromSeconds(1);

    private readonly TimeSpan _lsofTimeout;

    public MacOsSerialPortHolderProvider() : this(LsofTimeout)
    {
    }

    // Tests of the real lsof pass a longer limit: a busy CI runner can need more than 1 s.
    internal MacOsSerialPortHolderProvider(TimeSpan lsofTimeout)
    {
        _lsofTimeout = lsofTimeout;
    }

    public IReadOnlyList<SerialPortHolder>? GetHolders(string portName)
    {
        var output = RunLsof(DevicePathsFor(portName));
        return output == null ? null : ParseLsofOutput(output);
    }

    /// <summary>
    /// The device nodes that share bytes with <paramref name="portName"/>. macOS makes two nodes for
    /// each serial device, <c>/dev/cu.X</c> and <c>/dev/tty.X</c>; a program on either one reads
    /// from the same port.
    /// </summary>
    internal static IReadOnlyList<string> DevicePathsFor(string portName)
    {
        const string calloutPrefix = "/dev/cu.";
        const string dialInPrefix = "/dev/tty.";

        if (portName.StartsWith(calloutPrefix, StringComparison.Ordinal))
        {
            return new[] { portName, dialInPrefix + portName.Substring(calloutPrefix.Length) };
        }

        if (portName.StartsWith(dialInPrefix, StringComparison.Ordinal))
        {
            return new[] { portName, calloutPrefix + portName.Substring(dialInPrefix.Length) };
        }

        return new[] { portName };
    }

    /// <summary>
    /// Parses the output of <c>lsof -F pc</c>: one <c>p&lt;pid&gt;</c> line per process, then its
    /// <c>c&lt;command&gt;</c> line, then lines for its file descriptors, which are ignored. A process
    /// that has both nodes of one port open is listed once.
    /// </summary>
    internal static IReadOnlyList<SerialPortHolder> ParseLsofOutput(string output)
    {
        var holders = new List<SerialPortHolder>();
        int? processId = null;
        var processName = string.Empty;

        void Flush()
        {
            if (processId is { } id && !holders.Exists(h => h.ProcessId == id))
            {
                holders.Add(new SerialPortHolder { ProcessId = id, ProcessName = processName });
            }
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            switch (line[0])
            {
                case 'p':
                    Flush();
                    processId = int.TryParse(line.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                        ? id
                        : null;
                    processName = string.Empty;
                    break;
                case 'c':
                    processName = line.Substring(1);
                    break;
            }
        }

        Flush();
        return holders;
    }

    private string? RunLsof(IReadOnlyList<string> devicePaths)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = LsofPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // -w: no warnings. +c 0: the whole command name, not the first 9 characters.
            // -F pc: machine-readable process ID and command name.
            foreach (var argument in new[] { "-w", "+c", "0", "-F", "pc", "--" })
            {
                startInfo.ArgumentList.Add(argument);
            }

            foreach (var path in devicePaths)
            {
                startInfo.ArgumentList.Add(path);
            }

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            // Read both streams asynchronously so WaitForExit can enforce the timeout; a full pipe
            // buffer would otherwise block lsof. lsof writes "No such file" for a node that does
            // not exist and exits 1 when no process has any of the files open, so neither the
            // exit code nor stderr means failure: stdout alone is the answer.
            var readStdout = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (process.WaitForExit(_lsofTimeout) && readStdout.Wait(_lsofTimeout))
            {
                return readStdout.Result;
            }

            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            return null;
        }
        catch
        {
            // lsof missing or not runnable: the holders are unknown, and the probe goes on as it
            // did before this check existed.
            return null;
        }
    }
}

/// <summary>
/// Finds port holders on Linux by reading each process's open file descriptors under
/// <c>/proc</c>. Needs no external program.
/// </summary>
/// <remarks>
/// Without root, the file descriptors of another user's processes cannot be read, so their holds
/// are not seen. The probe then goes on as it did before this check existed.
/// </remarks>
internal sealed class LinuxSerialPortHolderProvider : ISerialPortHolderProvider
{
    private readonly string _procRoot;

    public LinuxSerialPortHolderProvider() : this("/proc")
    {
    }

    internal LinuxSerialPortHolderProvider(string procRoot)
    {
        _procRoot = procRoot;
    }

    public IReadOnlyList<SerialPortHolder>? GetHolders(string portName)
    {
        try
        {
            return FindHolders(_procRoot, DevicePathsFor(portName));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The port name and, when it is a symbolic link (for example under
    /// <c>/dev/serial/by-id</c>), the device node it points at. A file descriptor's link target
    /// is always the device node.
    /// </summary>
    private static HashSet<string> DevicePathsFor(string portName)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal) { portName };
        try
        {
            var target = new FileInfo(portName).ResolveLinkTarget(returnFinalTarget: true);
            if (target != null)
            {
                paths.Add(target.FullName);
            }
        }
        catch
        {
            // Not a link, or not readable: the name alone is still a valid match.
        }

        return paths;
    }

    /// <summary>
    /// Scans <paramref name="procRoot"/> for processes with a file descriptor whose link target is
    /// one of <paramref name="devicePaths"/>. A process that cannot be read is skipped.
    /// </summary>
    internal static IReadOnlyList<SerialPortHolder> FindHolders(string procRoot, IReadOnlySet<string> devicePaths)
    {
        var holders = new List<SerialPortHolder>();

        foreach (var processDirectory in Directory.EnumerateDirectories(procRoot))
        {
            if (!int.TryParse(Path.GetFileName(processDirectory), NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
            {
                continue;
            }

            if (HasOpen(processDirectory, devicePaths))
            {
                holders.Add(new SerialPortHolder { ProcessId = processId, ProcessName = ReadProcessName(processDirectory) });
            }
        }

        return holders;
    }

    private static bool HasOpen(string processDirectory, IReadOnlySet<string> devicePaths)
    {
        try
        {
            foreach (var descriptor in Directory.EnumerateFileSystemEntries(Path.Combine(processDirectory, "fd")))
            {
                var target = new FileInfo(descriptor).LinkTarget;
                if (target != null && devicePaths.Contains(target))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Another user's process, or one that exited during the scan.
        }

        return false;
    }

    private static string ReadProcessName(string processDirectory)
    {
        try
        {
            return File.ReadAllText(Path.Combine(processDirectory, "comm")).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }
}

/// <summary>
/// Picks the platform's <see cref="ISerialPortHolderProvider"/>: macOS → <c>lsof</c>, Linux →
/// <c>/proc</c>, others (Windows included) → none.
/// </summary>
internal static class SerialPortHolderProviderFactory
{
    public static ISerialPortHolderProvider CreateForCurrentPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return new MacOsSerialPortHolderProvider();
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return new LinuxSerialPortHolderProvider();
        }

        return NullSerialPortHolderProvider.Instance;
    }
}
