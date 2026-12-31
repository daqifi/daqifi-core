using System;
using System.Collections.Generic;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Thrown when an SD card directory listing cannot be trusted as complete: the device never
/// answered the <c>SYSTem:STORage:SD:LISt?</c> query, stopped answering part-way through it, or
/// answered and reported the walk as incomplete or failed.
/// </summary>
/// <remarks>
/// <para>
/// An empty directory produces no file lines. Firmware before #794 sends nothing else, so on that
/// firmware a reply that never arrived is byte-for-byte identical to a healthy empty card; current
/// firmware sends an end-of-listing marker, but a missing marker is also what a lost or truncated
/// reply looks like, so the marker alone cannot prove the device answered. Core therefore appends a
/// <c>SYSTem:ERRor?</c> query to the same text exchange and uses its reply as a terminator: the
/// transport is ordered, so a terminator reply proves both that the device is answering and that
/// everything it had to say about the listing arrived first. This exception is raised when that
/// terminator never came back — which previously surfaced as a healthy-looking "empty SD card"
/// (closes #396).
/// </para>
/// <para>
/// It is also raised when the terminator did come back and the device's own end-of-listing
/// marker (<c>__END_OF_LIST__</c>, firmware #794) is anything but <c>OK</c>. <c>FAILED</c> means
/// the directory could not be opened. <c>INCOMPLETE</c>, and any other status word, means the
/// walk skipped entries — <see cref="SdCardFileListParser.GetListingStatus"/> treats an
/// unrecognized word as incomplete. On firmware v3.8.0 and later a missing marker can signal a
/// short walk, even when the reply includes entries and an error line. Earlier firmware never
/// sends the marker, so its absence alone cannot tell Core that the walk stopped early.
/// </para>
/// <para>
/// A caller seeing this should treat the listing as unknown, not empty. Typical causes of a
/// missing terminator are a silently dropped link, a device that is wedged or powered down, or
/// congestion severe enough to push the reply past the response window. Retrying once the link
/// is known good is reasonable; rendering "0 files" is not.
/// </para>
/// <para>
/// One case has something to show. A single damaged folder entry makes the device skip it and end
/// every listing with <c>INCOMPLETE</c>, so trying again never helps, although all other files are
/// in the reply. Then <see cref="IsReplyComplete"/> is <c>true</c> and
/// <see cref="ListedFiles"/> has those files, which can be downloaded as usual (issue #1435).
/// </para>
/// </remarks>
public class SdCardListIncompleteException : SdCardOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SdCardListIncompleteException"/> class.
    /// </summary>
    /// <param name="rawDeviceResponse">The raw response lines captured from the device, if any.</param>
    public SdCardListIncompleteException(IReadOnlyList<string> rawDeviceResponse)
        : base(
            "The SD card directory listing did not complete: the device did not finish "
            + "answering the file-list query, so the listing may be missing entries or be "
            + "absent entirely. This is not an empty SD card — check the connection and retry.",
            rawDeviceResponse)
    {
    }

    /// <summary>
    /// Initializes a new instance for a listing the device itself ended as <c>INCOMPLETE</c>.
    /// </summary>
    /// <param name="rawDeviceResponse">The raw response lines captured from the device.</param>
    /// <param name="files">Every file the device listed, manifests included.</param>
    internal SdCardListIncompleteException(
        IReadOnlyList<string> rawDeviceResponse,
        IReadOnlyList<SdCardFileInfo> files)
        : base(
            "The SD card directory listing is incomplete: the device read the card to the end but "
            + "skipped entries it could not read, so files may be missing from the listing. The "
            + "card may be damaged; copy its recordings before formatting it.",
            rawDeviceResponse)
    {
        IsReplyComplete = true;
        AllListedFiles = files;
        ListedFiles = SdCardManifest.WithoutPairedManifests(files);
    }

    /// <summary>
    /// Gets a value indicating whether the device's whole reply arrived, and the device itself said
    /// that it skipped entries (<c>__END_OF_LIST__ INCOMPLETE</c>). When <c>false</c>, the reply was
    /// cut off, the directory could not be opened, or the device gave a status Core does not know;
    /// nothing in it can be relied on, and <see cref="ListedFiles"/> is empty.
    /// </summary>
    public bool IsReplyComplete { get; }

    /// <summary>
    /// Gets the files the device did list, when <see cref="IsReplyComplete"/> is <c>true</c>;
    /// otherwise empty. The card can hold more files than these, so a name that is not here is not
    /// proof that the file is gone. Entries with a damaged name are left out.
    /// </summary>
    public IReadOnlyList<SdCardFileInfo> ListedFiles { get; } = Array.Empty<SdCardFileInfo>();

    /// <summary><see cref="ListedFiles"/> with the recordings' manifests.</summary>
    internal IReadOnlyList<SdCardFileInfo> AllListedFiles { get; } = Array.Empty<SdCardFileInfo>();
}
