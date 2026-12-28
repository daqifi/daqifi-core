namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Progress information for SD card file parsing.
/// </summary>
public sealed record SdCardParseProgress
{
    /// <summary>
    /// Total bytes read from the stream so far.
    /// </summary>
    public required long BytesRead { get; init; }

    /// <summary>
    /// Total bytes in the stream, or -1 if unknown.
    /// </summary>
    public required long TotalBytes { get; init; }

    /// <summary>
    /// Total protobuf messages parsed so far.
    /// </summary>
    public required int MessagesRead { get; init; }

    /// <summary>
    /// Gets how many data rows of a CSV log, or objects of a JSON log, the parser could not read
    /// and discarded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A row the parser cannot read is skipped so that the rest of the file still imports, and
    /// this count is what says it happened: readings a caller never receives, and until this
    /// existed there was no way to know they were missing (closes #884). A caller reporting
    /// "every reading imported" should check this first.
    /// </para>
    /// <para>
    /// Reported for CSV and JSON logs. The final progress report of an enumeration carries the
    /// total for the whole file.
    /// </para>
    /// <para>
    /// In a CSV log <see cref="MessagesRead"/> counts these rows too. In a JSON log it counts
    /// samples, so it does not include them. A JSON object counts once when any reading in it
    /// was lost, even if other readings in the same object could be read. It also counts when a
    /// reading is still reported but its time or its channel could not be read.
    /// </para>
    /// <para>
    /// Also reported by the binary path, for messages whose analog values were left out because
    /// nothing says which channels they belong to: fewer values than enabled channels, and no
    /// usable <c>analog_in_data_mask</c> (issue #1255). The digital state of such a message is
    /// still returned. Damage that hides the end of a message counts here too when it lies in the
    /// last 4 KB of the file and samples follow it.
    /// </para>
    /// </remarks>
    public int RowsSkipped { get; init; }

    /// <summary>
    /// Gets whether a CSV row, JSON object or binary protobuf frame at the end of the file was
    /// dropped as incomplete. Complete readings before it are still available.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A log that is stopped rather than closed can end part-way through a row: the device writes
    /// rows as it goes, so a stop command, a power loss, or a card pulled out leaves whatever had
    /// been written. That row used to pass as a sample with fewer values, and the export wrote it
    /// as a row with empty cells — which a reader that treats an empty cell as zero sees as every
    /// remaining channel dropping to zero for one sample (issue #905).
    /// </para>
    /// <para>
    /// A truncated tail is normal, not exceptional, so the row is dropped rather than thrown
    /// over. This is what tells a clean end from a cut one, which is the same distinction the
    /// live path draws between a recording that ran its duration and one that was cancelled.
    /// </para>
    /// <para>
    /// A binary log sets this when EOF leaves a partial length prefix or payload (#1194).
    /// If a terminal zero run starts inside the last frame and extends past its declared
    /// end, the parser also omits and flags that frame. A zero-filled cut and a genuine
    /// zero value with extra padding are indistinguishable. A complete frame with zeros
    /// ending exactly at EOF is kept. A cut precisely between frames cannot be detected.
    /// Read the final progress report after fully
    /// enumerating the samples, or after parsing a forward-only binary stream.
    /// </para>
    /// <para>
    /// For CSV this means the last row did not end with a newline, or did not match the header's
    /// column count.
    /// A short row in the middle of a file is a parse problem rather than a
    /// truncated tail, and is counted in <see cref="RowsSkipped"/> with the other rows the parser
    /// could not read.
    /// </para>
    /// <para>
    /// For JSON this means the file ended inside an object. A damaged object with more of the
    /// file after it is counted in <see cref="RowsSkipped"/> instead.
    /// </para>
    /// </remarks>
    public bool TruncatedFinalRow { get; init; }
}
