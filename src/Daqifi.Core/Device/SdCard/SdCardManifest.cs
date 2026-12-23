using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// The integrity manifests firmware v3.10.0 and later writes (daqifi-nyquist-firmware#1124), and
/// how they pair with the files of a directory listing (issue #1235).
/// </summary>
/// <remarks>
/// <para>
/// A recording gets one manifest, named <c>&lt;recording&gt;.mfst</c>, with one line per part:
/// <c>DAQiFi/exp.csv,15001,0x2E393DE0</c>. It covers every part of a split recording
/// (<c>exp.csv</c>, <c>exp-1.csv</c>). A recording started while the log directory holds 64 files
/// or more gets none.
/// </para>
/// <para>
/// A manifest is always in the log directory, also when parts are in a bucket folder (<c>P001/</c>,
/// firmware #689). That happens to the later parts of a recording that filled the log directory, and
/// to all of them when the log directory holds fewer than 64 files but 64 entries with its folders:
/// the firmware counts folders for the bucket and not for the manifest.
/// </para>
/// <para>
/// A name pairs a manifest only for display. What a file is about, and so whether it may be
/// deleted, is decided by its contents (<see cref="IsSpent"/>). Names are compared without case,
/// as the card's FAT filesystem does.
/// </para>
/// </remarks>
internal static partial class SdCardManifest
{
    /// <summary>What the firmware appends to a recording's full name to name its manifest.</summary>
    private const string Extension = ".mfst";

    /// <summary>
    /// The largest file read as a manifest. A line is about 100 bytes at most, so this is thousands
    /// of parts; a larger file with a manifest's name is not worth transferring to find out.
    /// </summary>
    internal const long MaxSizeInBytes = 1024 * 1024;

    internal static bool IsManifestName(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="files"/> without the manifests whose recording, or a part of it, is in it. A
    /// manifest with no part left stays: it makes the firmware refuse a new recording of that name,
    /// so it has to be seen to be deleted.
    /// </summary>
    internal static IReadOnlyList<SdCardFileInfo> WithoutPairedManifests(IReadOnlyList<SdCardFileInfo> files)
    {
        var pairs = PairByName(files);
        return pairs.Count == 0 ? files : files.Where(f => !pairs.ContainsKey(f.RelativePath)).ToArray();
    }

    /// <summary>
    /// The listed manifests by path, each with the first listed file it pairs with by name. A file
    /// pairs with the nearest name only: the firmware writes no manifest for a part, so
    /// <c>exp-1.csv</c> beside its own <c>exp-1.csv.mfst</c> is a recording and no part of
    /// <c>exp.csv</c>.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> PairByName(IReadOnlyList<SdCardFileInfo> files)
    {
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var manifests = files.Select(f => f.RelativePath).Where(IsManifestName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (manifests.Count > 0)
        {
            foreach (var file in files)
            {
                if (PossiblePaths(file.RelativePath).FirstOrDefault(manifests.Contains) is { } manifest)
                {
                    pairs.TryAdd(manifest, file.RelativePath);
                }
            }
        }

        return pairs;
    }

    /// <summary>
    /// Where the manifest of the file at <paramref name="path"/> can be, nearest name first: its own
    /// name and then, as it may be a part, its recording's name, each beside the file and in the
    /// folder its bucket folder is in. None for a manifest.
    /// </summary>
    internal static IEnumerable<string> PossiblePaths(string path)
    {
        if (IsManifestName(path))
        {
            return [];
        }

        var recording = PartNumberRegex().Replace(path, "$1$2");
        return new[] { path, WithoutBucketFolder(path), recording, WithoutBucketFolder(recording) }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => p + Extension);
    }

    /// <summary>
    /// Whether <paramref name="contents"/> are a valid manifest that describes
    /// <paramref name="deletedPath"/> and no file that is still in <paramref name="files"/>.
    /// </summary>
    internal static bool IsSpent(string contents, string deletedPath, IReadOnlyList<SdCardFileInfo> files)
    {
        // The firmware ends every line, so text after the last line end is not its own.
        var lines = contents.Split('\n');
        if (lines[^1].Length > 0)
        {
            return false;
        }

        var parts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines[..^1])
        {
            var record = RecordRegex().Match(line);
            if (!record.Success)
            {
                return false;
            }

            parts.Add(record.Groups[1].Value);
        }

        return parts.Contains(deletedPath) && !files.Any(f => parts.Contains(f.RelativePath));
    }

    private static string WithoutBucketFolder(string path) => BucketFolderRegex().Replace(path, "$1$2");

    [GeneratedRegex("^(.*/)?P[0-9]{3}/([^/]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BucketFolderRegex();

    /// <summary>A part's name: the recording's, with <c>-N</c> ahead of the extension.</summary>
    [GeneratedRegex(@"^(.*[^/])-[1-9][0-9]*(\.[^./]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PartNumberRegex();

    /// <summary>A manifest line. The path starts with the log directory, as in a listing.</summary>
    [GeneratedRegex(@"\ADAQiFi/([^,]+),[0-9]+,0x[0-9A-F]{8}(,PARTIAL)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RecordRegex();
}
