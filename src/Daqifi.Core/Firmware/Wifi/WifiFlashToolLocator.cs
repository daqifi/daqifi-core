using System.Diagnostics.CodeAnalysis;

namespace Daqifi.Core.Firmware.Wifi;

/// <summary>
/// Finds Microchip's external WINC flash tool under a firmware path, so a caller can answer
/// "can this machine flash the WiFi module?" before starting an update rather than discovering the
/// answer partway through.
/// </summary>
/// <remarks>
/// This is the check that separates Windows from Linux/macOS: Microchip ships the flash tool as a
/// Windows <c>.cmd</c>/<c>.exe</c>, so on other platforms <see cref="IsAvailable"/> answers
/// <c>false</c> even when the package holds the file. It locates the tool; it does not run it — the WiFi update flow owns that,
/// including the interactive prompt handshake and output-based success verification.
/// </remarks>
public sealed class WifiFlashToolLocator
{
    /// <summary>File extensions only Windows can run.</summary>
    private static readonly string[] WindowsOnlyExtensions = [".cmd", ".bat", ".exe"];

    private readonly string _toolFileName;
    private readonly bool _isWindows;

    /// <summary>
    /// Creates a locator that searches for <paramref name="toolFileName"/> (e.g.
    /// <c>winc_flash_tool.cmd</c>).
    /// </summary>
    public WifiFlashToolLocator(string toolFileName)
        : this(toolFileName, OperatingSystem.IsWindows())
    {
    }

    /// <summary>
    /// Creates a locator for a given platform, so tests can check both answers on any machine.
    /// </summary>
    internal WifiFlashToolLocator(string toolFileName, bool isWindows)
    {
        if (string.IsNullOrWhiteSpace(toolFileName))
        {
            throw new ArgumentException("Tool file name cannot be empty.", nameof(toolFileName));
        }

        _toolFileName = toolFileName;
        _isWindows = isWindows;
    }

    /// <summary>
    /// Whether the flash tool is present for the given firmware path and can run on this machine.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the tool was found and this platform can run it; <c>false</c> for every
    /// other outcome, including a path that does not exist, a malformed or too-long path, a tree
    /// that exists but cannot be read, and a Windows-only tool (<c>.cmd</c>, <c>.bat</c>,
    /// <c>.exe</c>) found on macOS or Linux.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Total by design, and the implementation matches: a capability probe answers yes or no, and
    /// callers reach for it precisely when they do not want to reason about filesystem failure
    /// modes. Catching narrowly would leave a UI or a decision path crashing on a malformed string.
    /// </para>
    /// <para>
    /// Microchip's WINC flash tool is a Windows program, and Core's own WiFi firmware download
    /// ships it as <c>winc_flash_tool.cmd</c> on every platform. Finding the file is therefore not
    /// the same as being able to flash, so a Windows-only tool off Windows answers <c>false</c>: a
    /// UI that trusts this must not offer a WiFi flash that cannot run (#1113, #271). A tool of
    /// another kind, such as a host-supplied script, is judged on presence alone.
    /// </para>
    /// <para>
    /// Because it cannot distinguish "not there" from "could not look", use
    /// <see cref="TryResolveToolPath"/> when a caller is about to act on the answer and needs the
    /// real reason. <see cref="TryResolveToolPath"/> only locates the tool and does not judge the
    /// platform.
    /// </para>
    /// </remarks>
    public bool IsAvailable(string firmwarePath)
    {
        try
        {
            return TryResolveToolPath(firmwarePath, out var toolPath) && CanRunOnThisPlatform(toolPath);
        }
        catch (Exception)
        {
            // Deliberately broad: the documented contract is that this never throws. Narrowing it
            // to the IO family would let an ArgumentException from a malformed path escape a probe
            // whose whole purpose is to be safe to call with anything.
            return false;
        }
    }

    private bool CanRunOnThisPlatform(string toolPath)
    {
        if (_isWindows)
        {
            return true;
        }

        var extension = Path.GetExtension(toolPath);
        return !WindowsOnlyExtensions.Any(
            windowsOnly => extension.Equals(windowsOnly, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Resolves the flash tool for a firmware path: the path itself when it is the tool, otherwise
    /// the first match found beneath it.
    /// </summary>
    /// <returns><c>true</c> when the tool was found.</returns>
    /// <exception cref="IOException">The directory tree could not be searched.</exception>
    /// <exception cref="UnauthorizedAccessException">The directory tree could not be read.</exception>
    /// <remarks>
    /// A tree that exists but cannot be read propagates rather than returning <c>false</c>.
    /// Collapsing it into "not found" is what produces the genuinely misleading
    /// "could not locate the tool — WiFi flashing is Windows-only" message on a machine where the
    /// tool is sitting right there behind a permissions problem.
    /// </remarks>
    public bool TryResolveToolPath(string firmwarePath, [NotNullWhen(true)] out string? toolPath)
    {
        toolPath = null;

        if (string.IsNullOrWhiteSpace(firmwarePath))
        {
            return false;
        }

        if (File.Exists(firmwarePath))
        {
            toolPath = firmwarePath;
            return true;
        }

        if (!Directory.Exists(firmwarePath))
        {
            return false;
        }

        var matches = Directory.GetFiles(firmwarePath, _toolFileName, SearchOption.AllDirectories);
        if (matches.Length == 0)
        {
            return false;
        }

        toolPath = matches[0];
        return true;
    }
}
