using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Daqifi.Core.Device.SdCard;

/// <summary>Which file on the card a new log would replace.</summary>
internal static class SdCardLogNames
{
    /// <summary>
    /// The first of <paramref name="files"/> that a log called <paramref name="logName"/> would replace:
    /// a file of that name, or of one that the log goes on in when it gets too large, which is
    /// <c>test-1.bin</c> to <c>test-9999.bin</c> for <c>test.bin</c>. The folder does not count: the
    /// device picks a bucket folder itself.
    /// </summary>
    internal static SdCardFileInfo? FindFileALogWouldReplace(IEnumerable<SdCardFileInfo> files, string logName)
    {
        // The file system of the board drops dots and spaces at the end.
        var name = NameWithoutFolder(logName).TrimEnd('.', ' ');
        return files.FirstOrDefault(f =>
            string.Equals(f.FileName, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(LogOfPart(f.FileName), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The first file of the log that <paramref name="fileName"/> would be a later file of, as
    /// <c>test.bin</c> for <c>test-1.bin</c> to <c>test-9999.bin</c>, or <c>null</c> for another name.
    /// </summary>
    /// <param name="fileName">A file name without a folder.</param>
    internal static string? LogOfPart(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        var stem = fileName[..^extension.Length];
        var dash = stem.LastIndexOf('-');
        return dash > 0
            && stem[(dash + 1)..] is { Length: >= 1 and <= 4 } number
            && number[0] != '0'
            && number.All(char.IsAsciiDigit)
                ? stem[..dash] + extension
                : null;
    }

    /// <summary>The device picks a bucket folder for a file itself, so a log is known without one.</summary>
    internal static string NameWithoutFolder(string fileName)
    {
        var name = fileName.Trim();
        return name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
    }
}
