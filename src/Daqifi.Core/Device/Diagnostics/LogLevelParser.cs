using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Daqifi.Core.Device;

namespace Daqifi.Core.Device.Diagnostics;

/// <summary>
/// Parses the <c>MODULE: &lt;level&gt; (ceiling &lt;ceiling&gt;)</c> echo returned by the
/// <c>SYSTem:LOG:LEVel module,level</c> command into a <see cref="LogLevelSetting"/>.
/// </summary>
internal static partial class LogLevelParser
{
    // e.g. "STREAM: 2 (ceiling 3)". Tolerant of surrounding/internal whitespace.
    private static readonly Regex LevelRegex = BuildLevelRegex();

    /// <summary>
    /// Attempts to parse a single echo line into a <see cref="LogLevelSetting"/>.
    /// </summary>
    /// <param name="line">A response line, e.g. <c>"STREAM: 2 (ceiling 3)"</c>.</param>
    /// <param name="result">The parsed setting, or <see langword="null"/> if parsing failed.</param>
    /// <returns><see langword="true"/> if parsing succeeded; otherwise <see langword="false"/>.</returns>
    public static bool TryParse(string? line, [NotNullWhen(true)] out LogLevelSetting? result)
    {
        result = null;

        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var match = LevelRegex.Match(line.Trim());
        if (!match.Success)
        {
            return false;
        }

        // The numeric groups are bounded by \d+ (any run of digits, no magnitude
        // bound), so a match can still carry a value that overflows Int32. Use
        // TryParse and treat an out-of-range group as an unparseable line —
        // honoring this Try* method's "return false, never throw" contract
        // rather than letting an OverflowException escape.
        if (!int.TryParse(match.Groups["level"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var level)
            || !int.TryParse(match.Groups["ceiling"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ceiling))
        {
            return false;
        }

        result = new LogLevelSetting
        {
            Module = match.Groups["module"].Value,
            Level = (DeviceLogLevel)level,
            Ceiling = (DeviceLogLevel)ceiling,
        };
        return true;
    }

    /// <summary>
    /// Attempts to parse a <see cref="LogLevelSetting"/> from a sequence of response lines,
    /// trying each non-empty line in order until one succeeds.
    /// </summary>
    /// <param name="lines">Response lines from the device.</param>
    /// <param name="result">The parsed setting, or <see langword="null"/> if no line could be parsed.</param>
    /// <returns><see langword="true"/> if any line was successfully parsed; otherwise <see langword="false"/>.</returns>
    public static bool TryParseLines(IEnumerable<string> lines, [NotNullWhen(true)] out LogLevelSetting? result) =>
        LineParsing.TryParseFirst(lines, TryParse, out result);

    /// <summary>
    /// Attempts to find the setting for one module among response lines, picking the line by its
    /// shape and module name rather than its position: the last line that parses and names
    /// <paramref name="module"/> (case-insensitively, as the firmware matches module names) wins.
    /// </summary>
    /// <remarks>
    /// Last rather than first because a set followed by a <c>SYSTem:LOG:LEVel?</c> read-back
    /// answers the module twice on today's firmware (the set's echo, then the read-back) and once
    /// on firmware that drops the echo; the read-back is the authoritative one either way. Lines
    /// for other modules, and leftover text from an earlier command, are skipped.
    /// </remarks>
    /// <param name="lines">Response lines from the device.</param>
    /// <param name="module">The module to look for.</param>
    /// <param name="result">The parsed setting, or <see langword="null"/> if no line names the module.</param>
    /// <returns><see langword="true"/> if a line for the module was parsed; otherwise <see langword="false"/>.</returns>
    public static bool TryParseModule(IEnumerable<string> lines, string module, [NotNullWhen(true)] out LogLevelSetting? result)
    {
        result = null;
        foreach (var line in lines)
        {
            if (TryParse(line, out var candidate)
                && string.Equals(candidate.Module, module, System.StringComparison.OrdinalIgnoreCase))
            {
                result = candidate;
            }
        }

        return result != null;
    }

    [GeneratedRegex(@"^(?<module>\S+):\s*(?<level>\d+)\s*\(ceiling\s*(?<ceiling>\d+)\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BuildLevelRegex();
}
