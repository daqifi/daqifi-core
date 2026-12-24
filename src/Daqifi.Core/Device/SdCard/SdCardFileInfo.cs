using System;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Represents information about a file stored on the device's SD card.
/// </summary>
public sealed class SdCardFileInfo
{
    private readonly string _relativePath;
    private readonly string? _listedPath;

    /// <summary>
    /// Gets the name of the file, without the folder it is in. Use it to show the file to a
    /// user. To download or delete the file, use <see cref="RelativePath"/>.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// Gets the path of the file relative to the device's log directory, for example
    /// <c>log_20261211_140808.bin</c> for a file at the top of the directory, or
    /// <c>P001/log_20261211_140808.bin</c> for a file in a bucket folder. Give this value to
    /// <see cref="ISdCardOperations.DownloadSdCardFileAsync(string, System.IProgress{SdCardTransferProgress}?, System.Threading.CancellationToken)"/>
    /// and <see cref="ISdCardOperations.DeleteSdCardFileAsync"/>.
    /// </summary>
    /// <remarks>
    /// When the log directory holds its maximum number of entries, the firmware writes new files
    /// into bucket folders <c>P001</c>, <c>P002</c> and on (firmware #689). The device finds a file
    /// in a bucket only by its bucket path, so <see cref="FileName"/> alone gets
    /// <c>-256 "File name not found"</c> for it (issue #1174). Two buckets can also hold files
    /// with the same <see cref="FileName"/>; their relative paths are different.
    /// <para>
    /// Equal to <see cref="FileName"/> when not set, which is correct for a file at the top of
    /// the log directory.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <c>null</c>.</exception>
    public string RelativePath
    {
        get => _relativePath;
        init => _relativePath = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// The path from the card's root, the log directory included, as the listing gave it. Unlike
    /// <see cref="RelativePath"/> it is unambiguous for any log directory, which is what a file has to
    /// be told apart by (issue #1235). Equal to <see cref="RelativePath"/> when not set.
    /// </summary>
    internal string ListedPath
    {
        get => _listedPath ?? RelativePath;
        init => _listedPath = value;
    }

    /// <summary>
    /// Gets the date the file was created, parsed from the filename if available.
    /// </summary>
    public DateTime? CreatedDate { get; }

    /// <summary>
    /// Gets the file size in bytes as reported by the device's directory listing, or
    /// <c>null</c> when the listing entry carried no size, or when an SD log has been started under
    /// the file's name since the listing was read. Firmware emits
    /// <c>"&lt;path&gt; &lt;size&gt;"</c> per entry; a listing produced without a size token
    /// leaves this unset rather than guessing zero, because a real 0-byte size is meaningful
    /// (it is what distinguishes a legitimately empty file from a wedged SD subsystem during a
    /// download — see <see cref="SdCardEmptyTransferException"/>).
    /// </summary>
    public long? SizeInBytes { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="SdCardFileInfo"/> class.
    /// </summary>
    /// <param name="fileName">The name of the file. It is also the <see cref="RelativePath"/> until that is set.</param>
    /// <param name="createdDate">The date the file was created, if known.</param>
    /// <param name="sizeInBytes">The size in bytes reported by the directory listing, if known.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="sizeInBytes"/> is negative.
    /// </exception>
    public SdCardFileInfo(string fileName, DateTime? createdDate = null, long? sizeInBytes = null)
    {
        FileName = fileName ?? throw new ArgumentNullException(nameof(fileName));
        _relativePath = fileName;

        if (sizeInBytes is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sizeInBytes), sizeInBytes, "File size cannot be negative.");
        }

        CreatedDate = createdDate;
        SizeInBytes = sizeInBytes;
    }
}
