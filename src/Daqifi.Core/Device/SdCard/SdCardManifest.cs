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
/// deleted, is decided by its contents (<see cref="IsSpent"/>). Both go by the path from the card's
/// root (<see cref="SdCardFileInfo.ListedPath"/>), as the records do, because the log directory need
/// not be <c>DAQiFi</c>. Names are compared without case, as the card's FAT filesystem does.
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
        return pairs.Count == 0 ? files : files.Where(f => !pairs.ContainsKey(f.ListedPath)).ToArray();
    }

    /// <summary>
    /// The listed file that the manifest called <paramref name="relativePath"/> pairs with by name, or
    /// <c>null</c>. Where several manifests share that path, one that has a file is enough.
    /// </summary>
    internal static SdCardFileInfo? FindRecordingOf(string relativePath, IReadOnlyList<SdCardFileInfo> files)
    {
        var pairs = PairByName(files);
        return files
            .Where(f => string.Equals(f.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
            .Select(f => pairs.GetValueOrDefault(f.ListedPath))
            .FirstOrDefault(f => f != null);
    }

    /// <summary>
    /// The listed manifests by path, each with the first listed file it pairs with by name. A file
    /// pairs with the nearest name only: the firmware writes no manifest for a part, so
    /// <c>exp-1.csv</c> beside its own <c>exp-1.csv.mfst</c> is a recording and no part of
    /// <c>exp.csv</c>.
    /// </summary>
    private static Dictionary<string, SdCardFileInfo> PairByName(IReadOnlyList<SdCardFileInfo> files)
    {
        var pairs = new Dictionary<string, SdCardFileInfo>(StringComparer.OrdinalIgnoreCase);
        var manifests = files.Select(f => f.ListedPath).Where(IsManifestName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (manifests.Count > 0)
        {
            foreach (var file in files)
            {
                if (PossiblePaths(file.ListedPath).FirstOrDefault(manifests.Contains) is { } manifest)
                {
                    pairs.TryAdd(manifest, file);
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
    /// Whether the file at <paramref name="path"/> has the name of the recording
    /// <paramref name="recording"/> or of a part of it, in its folder or in a bucket folder there.
    /// </summary>
    internal static bool IsOfRecording(string path, string recording) =>
        PossiblePaths(path).Contains(recording + Extension, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The one listed manifest the device opens for <paramref name="relativePath"/>, or <c>null</c>.
    /// Two entries can share that path when the log directory is not <c>DAQiFi</c>, because it is then
    /// the file name alone; which of them the device opens is not known.
    /// </summary>
    internal static SdCardFileInfo? FindOnly(string relativePath, IReadOnlyList<SdCardFileInfo> files)
    {
        var named = files
            .Where(f => string.Equals(f.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToArray();
        return named.Length == 1 ? named[0] : null;
    }

    /// <summary>
    /// Whether <paramref name="contents"/>, read from <paramref name="manifest"/>, are a valid
    /// manifest that describes <paramref name="deletedPath"/> and no file that is still in
    /// <paramref name="files"/>.
    /// </summary>
    /// <param name="contents">What the device sent for the manifest's relative path.</param>
    /// <param name="manifest">The manifest, from <see cref="FindOnly"/>.</param>
    /// <param name="deletedPath">The path the delete named, relative to the log directory.</param>
    /// <param name="files">The listing read after the delete.</param>
    internal static bool IsSpent(
        string contents, SdCardFileInfo manifest, string deletedPath, IReadOnlyList<SdCardFileInfo> files)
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

        // The device opened the manifest by its relative path, so what the listing has ahead of that
        // is the log directory, and the delete named a path in the same one.
        var logDirectory = manifest.ListedPath[..^manifest.RelativePath.Length];

        return parts.Contains(logDirectory + deletedPath) && !files.Any(f => parts.Contains(f.ListedPath));
    }

    private static string WithoutBucketFolder(string path) => BucketFolderRegex().Replace(path, "$1$2");

    [GeneratedRegex("^(.*/)?P[0-9]{3}/([^/]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BucketFolderRegex();

    /// <summary>A part's name: the recording's, with <c>-N</c> ahead of the extension.</summary>
    [GeneratedRegex(@"^(.*[^/])-[1-9][0-9]*(\.[^./]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PartNumberRegex();

    /// <summary>A manifest line. The path starts with the log directory, as in a listing.</summary>
    [GeneratedRegex(@"\A([^,]+),[0-9]+,0x[0-9A-F]{8}(,PARTIAL)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RecordRegex();
}
