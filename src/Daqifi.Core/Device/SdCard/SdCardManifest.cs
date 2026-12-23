using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Pairs the integrity manifests firmware v3.10.0 and later writes (daqifi-nyquist-firmware#1124)
/// with the recordings they belong to, by name, from one directory listing (issue #1235).
/// </summary>
/// <remarks>
/// Each recording gets one manifest, <c>&lt;recording name&gt;.mfst</c>, in the log directory. It
/// stays in the log directory even when the firmware puts the recording in a bucket folder
/// (firmware #689), so <c>exp.csv.mfst</c> is the manifest of <c>exp.csv</c> or of
/// <c>P001/exp.csv</c>. The firmware records no file whose own name ends in <c>.mfst</c>, so such a
/// file is never taken for a recording. Names are compared without case, as the card's FAT
/// filesystem does. Nothing depends on the firmware version: a card with no manifests has no pairs.
/// </remarks>
internal static partial class SdCardManifest
{
    /// <summary>What the firmware appends to a recording's full name to name its manifest.</summary>
    internal const string Extension = ".mfst";

    /// <summary>
    /// <paramref name="files"/> without the manifest of any recording that is in it. A manifest
    /// whose recording is gone stays: it makes the firmware refuse a new recording of that name,
    /// so it has to be seen to be deleted.
    /// </summary>
    internal static IReadOnlyList<SdCardFileInfo> WithoutPairedManifests(IReadOnlyList<SdCardFileInfo> files)
    {
        if (!files.Any(IsManifest))
        {
            return files;
        }

        var recordings = files
            .Where(f => !IsManifest(f))
            .SelectMany(f => new[] { f.RelativePath, WithoutBucketFolder(f.RelativePath) })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return files
            .Where(f => !IsManifest(f) || !recordings.Contains(f.RelativePath[..^Extension.Length]))
            .ToArray();
    }

    /// <summary>
    /// The manifest that the deleted recording <paramref name="deletedPath"/> left in
    /// <paramref name="files"/>, a listing read after the delete; <c>null</c> when there is none, or
    /// when a recording of the same name that is still listed may be the one it describes.
    /// </summary>
    internal static SdCardFileInfo? FindLeftBehindBy(string deletedPath, IReadOnlyList<SdCardFileInfo> files)
    {
        if (IsManifest(deletedPath))
        {
            return null;
        }

        // Beside the recording first, then where the firmware puts a bucket file's manifest.
        var manifest = Find(deletedPath + Extension) ?? Find(WithoutBucketFolder(deletedPath) + Extension);

        return manifest != null && WithoutPairedManifests(files).Contains(manifest) ? manifest : null;

        SdCardFileInfo? Find(string path) => files.FirstOrDefault(
            f => string.Equals(f.RelativePath, path, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsManifest(SdCardFileInfo file) => IsManifest(file.RelativePath);

    private static bool IsManifest(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="path"/> without the bucket folder (<c>P001/</c>) the file is directly in, if
    /// it is in one: the path the recording was started under.
    /// </summary>
    private static string WithoutBucketFolder(string path) => BucketFolderRegex().Replace(path, "$1$2");

    [GeneratedRegex("^(.*/)?P[0-9]{3}/([^/]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BucketFolderRegex();
}
