using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Internal;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Decides what the reply to a <c>SYSTem:STORage:SD:LISt?</c> exchange means: a whole listing, a
/// cut-off one, or an error the device reported. Pure functions over the reply's lines, moved out
/// of <see cref="SdCardOperations"/>, which owns the exchange itself (issue #1284).
/// </summary>
internal static class SdCardListReplyClassifier
{
    /// <summary>
    /// The text <see cref="GetSdCardListError"/> recognizes as a missing card.
    /// </summary>
    internal const string NoSdCardMarker = "No SD Card Detected";

    /// <summary>
    /// The firmware prefixes this text with <c>[Error:n]</c>, which the SCPI classifiers
    /// do not recognize, so directory errors need a substring match.
    /// </summary>
    private const string DirectoryOpenFailureMarker = "Failed to open directory";

    /// <summary>
    /// Splits a raw SD listing response at the <c>SYSTem:ERRor?</c> terminator reply that
    /// <see cref="SdCardOperations.GetSdCardFilesAsync"/> appends to the exchange.
    /// </summary>
    /// <param name="lines">The raw response lines captured from the device.</param>
    /// <param name="listingLines">
    /// The lines that precede the terminator — the directory listing proper — when the method
    /// returns <c>true</c>; otherwise the unmodified input.
    /// </param>
    /// <returns>
    /// <c>true</c> when the terminator was present, meaning the response is complete;
    /// <c>false</c> when it never arrived, meaning the response is missing or truncated.
    /// </returns>
    private static bool TrySplitAtSdListTerminator(
        IReadOnlyList<string> lines,
        out IReadOnlyList<string> listingLines)
    {
        // Scan from the end. A terminator reply from a PREVIOUS, timed-out exchange can still
        // be sitting in the transport buffer and lead this response; splitting at the first
        // match would then discard the listing that follows it and report an empty card —
        // exactly the failure this terminator exists to prevent.
        var terminatorIndex = -1;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (ScpiResponseClassifier.IsSystemErrorReplyLine(lines[i]))
            {
                terminatorIndex = i;
                break;
            }
        }

        if (terminatorIndex < 0)
        {
            listingLines = lines;
            return false;
        }

        var listing = new List<string>(terminatorIndex);
        for (var j = 0; j < terminatorIndex; j++)
        {
            // Any other terminator-shaped line is a stale reply of the same kind, not
            // directory content — no firmware listing entry can match that shape, since
            // entries are always "<path> <size>".
            if (ScpiResponseClassifier.IsSystemErrorReplyLine(lines[j]))
            {
                continue;
            }

            listing.Add(lines[j]);
        }

        listingLines = listing;
        return true;
    }

    /// <summary>
    /// What a reply to <c>SYSTem:STORage:SD:LISt?</c> turned out to be. One value per way
    /// a listing can be judged, in the order <see cref="ClassifySdListReply"/> tests them.
    /// </summary>
    internal enum SdListVerdictKind
    {
        /// <summary>The <c>SYSTem:ERRor?</c> terminator never arrived: the reply is missing or cut short.</summary>
        NoTerminator = 0,

        /// <summary>The device said there is no SD card.</summary>
        NoCard,

        /// <summary>The device said the directory is not on the card.</summary>
        DirectoryNotFound,

        /// <summary>The device could not open the directory for another reason.</summary>
        FilesystemError,

        /// <summary>The reply holds a device error and no listing entries.</summary>
        DeviceError,

        /// <summary>The device's end-of-listing marker says the walk failed.</summary>
        DeviceFailed,

        /// <summary>The device's end-of-listing marker says the walk stopped early.</summary>
        DeviceIncomplete,

        /// <summary>No end-of-listing marker on firmware that sends one.</summary>
        MarkerMissing,

        /// <summary>The listing is whole.</summary>
        Complete,
    }

    /// <summary>
    /// The verdict on one SD listing reply, as given by <see cref="ClassifySdListReply"/>.
    /// </summary>
    internal readonly struct SdListVerdict
    {
        internal SdListVerdict(
            SdListVerdictKind kind,
            IReadOnlyList<string> listing,
            bool hasScpiError,
            SdCardOperationException? error)
        {
            Kind = kind;
            Listing = listing;
            HasScpiError = hasScpiError;
            Error = error;
        }

        internal SdListVerdictKind Kind { get; }

        /// <summary>The reply's lines ahead of the transport terminator.</summary>
        internal IReadOnlyList<string> Listing { get; }

        /// <summary>Whether the listing holds a SCPI error line, with or without entries.</summary>
        internal bool HasScpiError { get; }

        /// <summary>
        /// The exception that reports this verdict; null only when <see cref="IsUsable"/>.
        /// </summary>
        internal SdCardOperationException? Error { get; }

        /// <summary>The listing is the card's contents and may be parsed and cached.</summary>
        internal bool IsUsable => Kind == SdListVerdictKind.Complete;

        /// <summary>
        /// The reply is of a kind that is often transient, so it is worth one more read before
        /// it is acted on: a reply that did not finish, a walk that did not reach its end, or a
        /// SCPI error (frequently the -200 of a bus that was still settling). An error can
        /// coexist with an otherwise complete listing, but cannot make a short walk usable.
        /// </summary>
        internal bool ShouldReadAgain =>
            Kind == SdListVerdictKind.NoTerminator
            || Kind == SdListVerdictKind.MarkerMissing
            || HasScpiError;
    }

    /// <summary>
    /// Examines the reply to an SD listing and gives the one verdict on it. The single place
    /// that decides whether a listing is good, used by <see cref="SdCardOperations.GetSdCardFilesAsync"/> and by
    /// the relist in <see cref="SdCardOperations.DeleteSdCardFileAsync"/> so a rule added here applies to both
    /// (#942; #887 had gone into one copy only).
    /// </summary>
    /// <param name="lines">
    /// The raw reply, including the <c>SYSTem:ERRor?</c> terminator the exchange asked for.
    /// </param>
    /// <param name="queueWasEmpty">Whether the queue was read empty before the exchange.</param>
    /// <param name="sendsEndMarker">
    /// Whether the firmware ends a listing with its own marker
    /// (<see cref="DeviceFeature.SdListingEndMarker"/>).
    /// </param>
    internal static SdListVerdict ClassifySdListReply(
        IReadOnlyList<string> lines,
        bool queueWasEmpty,
        bool sendsEndMarker)
    {
        // Prove the EXCHANGE finished before judging what it contained. A reply cut short by
        // the completion window loses the device's marker too, so nothing else in it can be
        // trusted (#396).
        if (!TrySplitAtSdListTerminator(lines, out var listing))
        {
            return new SdListVerdict(
                SdListVerdictKind.NoTerminator,
                listing,
                hasScpiError: false,
                new SdCardListIncompleteException(lines));
        }

        var hasScpiError = ScpiResponseClassifier.ContainsScpiError(listing);

        // What the device said in words comes next, because it is the more specific answer:
        // "no card" beats "incomplete".
        var deviceError = GetSdCardListError(listing);

        // Strict-SCPI firmware (daqifi-nyquist-firmware#1274) says none of that in words: a
        // refused listing is an empty one, and the refusal is only in the queue reply that ends
        // the exchange. So a reply with no entries is judged by that reply: -241 is no card, any
        // other code a failed listing (issue #1145). Only when the queue was read empty before
        // the listing: otherwise the reply can be an entry an earlier command left. And not a
        // reply WITH entries, or whose end marker says the walk finished, because those prove the
        // walk ran. Flagged as a SCPI error so the generic case is read again, like its in-band
        // twin.
        if (deviceError == null
            && queueWasEmpty
            && !HasListingContent(listing)
            && SdCardFileListParser.GetListingStatus(listing) != SdCardListingStatus.Complete)
        {
            var queueVerdict = ErrorQueueVerdict.Read(lines);
            if (queueVerdict.IsRefusal)
            {
                hasScpiError = true;
                deviceError = queueVerdict.ErrorCode == SdCardOperations.ScpiErrorCodeHardwareMissing
                    ? new SdCardNotPresentException(lines, queueVerdict.ErrorLine)
                    : new SdCardOperationException(
                        "The SD card list operation failed: " + queueVerdict.ErrorLine,
                        lines,
                        queueVerdict.ErrorLine);
            }
        }

        if (deviceError != null)
        {
            var kind = deviceError switch
            {
                SdCardNotPresentException => SdListVerdictKind.NoCard,
                SdCardDirectoryNotFoundException => SdListVerdictKind.DirectoryNotFound,
                SdCardFilesystemException => SdListVerdictKind.FilesystemError,
                _ => SdListVerdictKind.DeviceError,
            };
            return new SdListVerdict(kind, listing, hasScpiError, deviceError);
        }

        // The device's own end-of-listing marker (firmware #794), when it sends one. FAILED
        // means the walk could not open the directory at all; INCOMPLETE means it stopped
        // early. Either way the caller is about to cache this list and answer "is my file on
        // the card?" from it, and a device-truncated listing is the same class of wrong answer
        // as a transport-truncated one, so it raises the same exception.
        var status = SdCardFileListParser.GetListingStatus(listing);
        if (status == SdCardListingStatus.Failed || status == SdCardListingStatus.Incomplete)
        {
            return new SdListVerdict(
                status == SdCardListingStatus.Failed
                    ? SdListVerdictKind.DeviceFailed
                    : SdListVerdictKind.DeviceIncomplete,
                listing,
                hasScpiError,
                SdCardFileListParser.EndsWithIncompleteMarker(listing)
                    ? new SdCardListIncompleteException(lines, SdCardFileListParser.ParsePartialFileList(listing))
                    : new SdCardListIncompleteException(lines));
        }

        // Specific device errors have already returned above. A timeout can leave real
        // entries followed by **ERROR and no marker (#1180). The error explains why the
        // walk stopped, but only the marker proves it finished. Older firmware never sends
        // the marker, so keep the transport terminator sufficient there (#887).
        if (status == SdCardListingStatus.Unterminated && sendsEndMarker)
        {
            return new SdListVerdict(
                SdListVerdictKind.MarkerMissing,
                listing,
                hasScpiError,
                new SdCardListIncompleteException(lines));
        }

        return new SdListVerdict(SdListVerdictKind.Complete, listing, hasScpiError, error: null);
    }

    /// <summary>
    /// Harmony <c>SYS_FS_ERROR</c> codes meaning "that path is not on the card":
    /// <c>SYS_FS_ERROR_NO_FILE = 4</c> and <c>SYS_FS_ERROR_NO_PATH = 5</c>. The
    /// enum runs sequentially from <c>SYS_FS_ERROR_OK = 0</c> — see the
    /// firmware's <c>config/default/system/fs/sys_fs.h</c>.
    /// </summary>
    private static readonly int[] DirectoryNotFoundFsErrors = { 4, 5 };

    /// <summary>
    /// Reads the <c>N</c> out of a <c>"[Error:N]Failed to open directory [path]"</c>
    /// line and reports whether it is a not-found code. An unparsable or
    /// unrecognised code answers false, so anything unfamiliar keeps the broader
    /// <see cref="SdCardFilesystemException"/> rather than being narrowed on a guess.
    /// </summary>
    private static bool IsDirectoryNotFound(string deviceMessage)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            deviceMessage, @"^\[Error:(\d+)\]");
        if (!match.Success)
        {
            return false;
        }

        return int.TryParse(match.Groups[1].Value, out var code)
            && System.Array.IndexOf(DirectoryNotFoundFsErrors, code) >= 0;
    }

    /// <summary>
    /// Pulls the path out of the trailing <c>[path]</c> of a firmware directory
    /// error line, or null when there is none.
    /// </summary>
    /// <remarks>
    /// Searches only AFTER the leading <c>[Error:N]</c>. Taking the last bracket
    /// pair in the whole line looks equivalent and is not: on the older phrasing
    /// <c>"[Error:5]Failed to open directory /Daqifi"</c>, which has no bracketed
    /// path at all, the last pair IS the error prefix and the path comes back as
    /// <c>"Error:5"</c>. Caught by the test that pins that phrasing.
    /// </remarks>
    private static string? ExtractBracketedPath(string deviceMessage)
    {
        var prefixEnd = deviceMessage.IndexOf(']');
        var searchFrom = prefixEnd >= 0 ? prefixEnd + 1 : 0;
        if (searchFrom >= deviceMessage.Length)
        {
            return null;
        }

        var close = deviceMessage.LastIndexOf(']');
        if (close < searchFrom)
        {
            return null;
        }

        var open = deviceMessage.LastIndexOf('[', close - 1);
        if (open < searchFrom)
        {
            return null;
        }

        var path = deviceMessage.Substring(open + 1, close - open - 1).Trim();
        return path.Length == 0 ? null : path;
    }

    /// <summary>
    /// Inspects the final response from a <c>SYSTem:STORage:SD:LISt?</c> exchange
    /// and returns the typed <see cref="SdCardOperationException"/> for a real failure the
    /// device reported (no SD card, filesystem error, generic SCPI error), or null when
    /// there is none. Returned rather than thrown so <see cref="ClassifySdListReply"/> can
    /// rank it and each caller can decide what to do with it.
    /// A reply with entries and an interleaved SCPI error still has to pass the listing
    /// status and firmware checks in <see cref="ClassifySdListReply"/>.
    /// </summary>
    private static SdCardOperationException? GetSdCardListError(IReadOnlyList<string> lines)
    {
        // LastScpiError must only carry a real SCPI-formatted error so callers
        // can rely on its shape. Firmware status text ("Error !! ...") is
        // surfaced via the exception's Message and RawDeviceResponse instead.
        var lastScpiError = ScpiResponseClassifier.GetLastScpiErrorLine(lines);

        // Specific firmware-emitted error markers take precedence over generic
        // content/error checks. They're plain text (not SCPI-shaped), so a
        // simple "is there any content line?" check would otherwise miss them
        // and pass garbage to the parser.
        if (lines.Any(l => l.IndexOf(NoSdCardMarker, StringComparison.OrdinalIgnoreCase) >= 0))
        {
            return new SdCardNotPresentException(lines, lastScpiError);
        }

        var filesystemErrorLine = lines.FirstOrDefault(l =>
            l.IndexOf(DirectoryOpenFailureMarker, StringComparison.OrdinalIgnoreCase) >= 0);
        if (filesystemErrorLine != null)
        {
            var trimmed = filesystemErrorLine.Trim();

            // "The directory is not there" is a normal state, not a fault, and
            // it is worth telling apart: a freshly formatted card has no log
            // directory until the first capture writes one, so a caller that
            // renders every filesystem error identically shows a scary message
            // for "you have not logged anything yet". Firmware #798 is what
            // makes this observable at all -- before it, listing a directory
            // that did not exist created it and reported it empty.
            if (IsDirectoryNotFound(trimmed))
            {
                return new SdCardDirectoryNotFoundException(
                    lines, lastScpiError, trimmed, ExtractBracketedPath(trimmed));
            }

            return new SdCardFilesystemException(lines, lastScpiError, trimmed);
        }

        // If any line looks like a real result (non-empty, not an error or
        // firmware status line), let the marker checks decide. Stray interleaved
        // error lines are still parsed away by SdCardFileListParser.
        //
        // The end-of-listing marker is framing, not a result. Counting it as
        // content would let a stale marker -- one left in the buffer by an
        // earlier timed-out exchange, which is exactly what
        // TrySplitAtSdListTerminator warns about -- vouch for a reply whose
        // only other line is this request's SCPI error, and the caller would
        // be handed a confidently empty card.
        if (HasListingContent(lines))
        {
            return null;
        }

        if (lastScpiError != null)
        {
            return new SdCardOperationException(
                "The SD card list operation failed: " + lastScpiError,
                lines,
                lastScpiError);
        }

        // Defensive fallback: firmware status text ("Error !! ...") with no
        // SCPI error and no recognized marker. Shouldn't happen for known
        // firmware paths, but surfacing it as a typed exception is far
        // better than silently returning an empty list.
        var nonResultLine = lines.FirstOrDefault(l =>
            !string.IsNullOrWhiteSpace(l) && ScpiResponseClassifier.IsErrorResponseLine(l))?.Trim();
        if (nonResultLine != null)
        {
            return new SdCardOperationException(
                "The SD card list operation failed: " + nonResultLine,
                lines,
                lastScpiError: null);
        }

        // No error lines and no content lines — empty directory. Caller continues.
        // Safe to treat as empty rather than as a lost reply: GetSdCardFilesAsync only reaches
        // this point once the device has answered the end-of-listing terminator (#396).
        return null;
    }

    /// <summary>
    /// True when a listing holds a line that looks like a real result: not blank, not an error
    /// or firmware status line, not the end-of-listing marker, and not the device's echo of a
    /// command the SD exchanges send.
    /// </summary>
    private static bool HasListingContent(IReadOnlyList<string> listing) =>
        listing.Any(line =>
            !string.IsNullOrWhiteSpace(line)
            && !ScpiResponseClassifier.IsErrorResponseLine(line)
            && !SdCardFileListParser.IsListEndMarker(line, out _)
            && !IsSdCommandEcho(line));

    /// <summary>
    /// True when <paramref name="line"/> is the device echoing a command an SD listing exchange
    /// sends (<c>LIST?</c>, <c>DELete</c>, <c>SYSTem:ERRor?</c>), with or without the
    /// <c>DAQIFI&gt;</c> prompt ahead of it, or the bare prompt. A board reset turns echo back on,
    /// and an echo is not a listing entry: counted as one, it kept a no-card reply from being read
    /// as no card (issue #1145).
    /// </summary>
    private static bool IsSdCommandEcho(string line)
    {
        var text = line.Trim();
        if (text.StartsWith(EchoPromptPrefix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[EchoPromptPrefix.Length..].Trim();
        }

        return text.Length == 0
            || string.Equals(text, ScpiMessageProducer.GetSdFileList.Data, StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, ScpiMessageProducer.GetSystemError.Data, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(SdDeleteCommandPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The prompt the firmware prints ahead of a command it echoes.</summary>
    private const string EchoPromptPrefix = "DAQIFI>";

    /// <summary>The start of the <c>DELete</c> command, as <see cref="ScpiMessageProducer.DeleteSdFile"/> builds it.</summary>
    private const string SdDeleteCommandPrefix = "SYSTem:STORage:SD:DELete ";
}
