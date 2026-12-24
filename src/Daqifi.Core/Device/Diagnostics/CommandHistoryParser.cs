using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Daqifi.Core.Device.Diagnostics;

/// <summary>
/// Parses the response from the <c>SYSTem:LOG:CMDHistory?</c> SCPI query into a list of commands.
/// </summary>
/// <remarks>
/// The firmware returns a <c>Last N commands:</c> header followed by one <c>&lt;n&gt;: &lt;command&gt;</c>
/// line per remembered command, or the single line <c>No command history</c> when the buffer is empty.
/// The <c>&lt;n&gt;</c> prefix counts backwards from the present — <c>1:</c> is the most recent command —
/// and the firmware prints the lines in descending order, so the newest command comes last. This parser
/// strips the header and the numeric prefix, returning just the command text in the order the device
/// reported it: oldest first.
/// </remarks>
internal static class CommandHistoryParser
{
    private const string NoHistoryMarker = "No command history";

    /// <summary>
    /// Parses command-history response lines into command strings.
    /// </summary>
    /// <param name="lines">The raw response lines from the device.</param>
    /// <returns>The remembered commands (oldest first); empty when there is no history.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="lines"/> is null.</exception>
    public static IReadOnlyList<string> Parse(IEnumerable<string> lines)
    {
        if (lines == null)
        {
            throw new ArgumentNullException(nameof(lines));
        }

        var commands = new List<string>();

        foreach (var rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                continue;
            }

            var line = rawLine.Trim();

            if (IsNoHistoryMarker(line))
            {
                return Array.Empty<string>();
            }

            // Each command line is "<index>: <command>". Lines that don't match
            // (e.g. the "Last N commands:" header) are skipped: the header's
            // numeric portion is absent, so the index parse fails.
            var colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
            {
                continue;
            }

            var indexSpan = line.AsSpan(0, colonIndex).Trim();
            if (!int.TryParse(indexSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            var command = line.Substring(colonIndex + 1).Trim();
            if (command.Length > 0)
            {
                commands.Add(command);
            }
        }

        return commands;
    }

    /// <summary>
    /// Whether a reply contains the line the device answers when it remembers no commands. It is
    /// what tells an empty history from a reply that never came.
    /// </summary>
    /// <param name="lines">Raw response lines from the device.</param>
    /// <returns><c>true</c> when the device said that it has no history.</returns>
    internal static bool HasNoHistoryMarker(IEnumerable<string> lines) =>
        lines.Any(static line => IsNoHistoryMarker(line));

    private static bool IsNoHistoryMarker(string? line) =>
        line != null && line.Trim().Equals(NoHistoryMarker, StringComparison.OrdinalIgnoreCase);
}
