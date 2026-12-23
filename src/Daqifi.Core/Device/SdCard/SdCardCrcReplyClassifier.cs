using Daqifi.Core.Device.Internal;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Decides what the replies about the SD card's CRC mode mean: the mode in a
/// <c>SYSTem:STORage:SD:INFO?</c> reply, and the outcome of <c>SYSTem:STORage:SD:PROTect</c>. Pure
/// functions over the reply's lines, moved out of <see cref="SdCardOperations"/>, which owns the
/// exchanges and the gate they run under (issue #1284).
/// </summary>
internal static class SdCardCrcReplyClassifier
{
    /// <summary>libscpi's <c>SCPI_ERROR_EXECUTION_ERROR</c>.</summary>
    private const int ScpiErrorCodeExecutionError = -200;

    /// <summary>libscpi's <c>SCPI_ERROR_SETTINGS_CONFLICT</c>.</summary>
    private const int ScpiErrorCodeSettingsConflict = -221;

    /// <summary>
    /// Reads the card's CRC mode from a <c>SYSTem:STORage:SD:INFO?</c> reply.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The reply is read by position from the front, and its field count picks the layout:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// 8 fields, firmware v3.9.x:
    /// <c>MID,"OID","PNM",major.minor,PSN,YYYY-MM,CrcOn,Resyncs</c> (CRC flag at index 6).
    /// </description></item>
    /// <item><description>
    /// 9 fields, firmware that reports the capacity:
    /// <c>MID,"OID","PNM",major.minor,PSN,YYYY-MM,CapacityBytes,CrcOn,Resyncs</c> (CRC flag at
    /// index 7).
    /// </description></item>
    /// </list>
    /// <para>
    /// Any other count, or a field that is not the shape its position calls for (a capacity of 0
    /// or 1, which is a CRC flag one place early, included), is unreadable:
    /// a layout Core does not know is never guessed at (#1179). Reading from the end instead
    /// misread the CRC mode on a pre-release firmware that appended the capacity last. The quoted
    /// OID and PNM are the card's own text, sent raw, so they are read at their fixed widths: a
    /// comma or a quote inside them does not move the fields after them.
    /// </para>
    /// </remarks>
    /// <param name="lines">Every line the exchange returned; the last readable one wins.</param>
    /// <param name="crcOn">Whether the card was initialized with CRC checking on.</param>
    /// <returns>Whether a line of a known layout was found.</returns>
    internal static bool TryReadCardCrcMode(IReadOnlyList<string> lines, out bool crcOn)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (TryReadCardInfoLine(lines[i], out crcOn))
            {
                return true;
            }
        }

        crcOn = false;
        return false;
    }

    /// <summary>Reads the CRC flag from one <c>SD:INFO?</c> line of a known layout.</summary>
    private static bool TryReadCardInfoLine(string line, out bool crcOn)
    {
        crcOn = false;

        if (!TrySplitCardInfoFields(line, out var fields))
        {
            return false;
        }

        // The CRC flag and the resync count are the two fields after the date; the capacity,
        // when present, sits between the date and them.
        int crcIndex;
        switch (fields.Count)
        {
            case 8:
                crcIndex = 6;
                break;
            case 9:
                // A capacity of 0 or 1 bytes is no card's: it is a CRC flag one place early,
                // which is what an 8-field reply with one more field appended after the resync
                // count looks like. Reading it as the capacity would take the resync count for
                // the CRC flag.
                crcIndex = 7;
                if (!ulong.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out var capacityBytes)
                    || capacityBytes <= 1)
                {
                    return false;
                }

                break;
            default:
                return false;
        }

        if (!IsUnsignedInteger(fields[0])
            || !IsUnsignedInteger(fields[crcIndex + 1]))
        {
            return false;
        }

        switch (fields[crcIndex])
        {
            case "1":
                crcOn = true;
                return true;
            case "0":
                return true;
            default:
                return false;
        }
    }

    /// <summary>The CID's OEM/application ID, as <c>SD:INFO?</c> quotes it: 2 characters.</summary>
    private const int CardOidLength = 2;

    /// <summary>The CID's product name, as <c>SD:INFO?</c> quotes it: 5 characters.</summary>
    private const int CardPnmLength = 5;

    /// <summary>
    /// Splits an <c>SD:INFO?</c> line into its fields, taking the card's OID and PNM at their
    /// fixed widths.
    /// </summary>
    /// <remarks>
    /// The firmware writes the CID's 2-character OID and 5-character PNM between quotes, raw: a
    /// quote or a comma in the card's text is sent as is, not escaped. So the two names are read
    /// by length, where any character is just data, and only the fields after them are split on
    /// commas. Each name comes back without its quotes.
    /// </remarks>
    /// <returns><see langword="false"/> when the line does not open with <c>MID,"OID","PNM",</c>.</returns>
    private static bool TrySplitCardInfoFields(string line, out List<string> fields)
    {
        fields = new List<string>();
        line = line.Trim();

        var midEnd = line.IndexOf(',', StringComparison.Ordinal);
        if (midEnd < 0)
        {
            return false;
        }

        // ,"OO","PPPPP", after the MID: each name's quotes, then the comma after it.
        var oidQuote = midEnd + 1;
        var pnmQuote = oidQuote + CardOidLength + 3;
        var tailStart = pnmQuote + CardPnmLength + 3;
        if (line.Length < tailStart
            || line[oidQuote] != '"'
            || line[oidQuote + CardOidLength + 1] != '"'
            || line[oidQuote + CardOidLength + 2] != ','
            || line[pnmQuote] != '"'
            || line[pnmQuote + CardPnmLength + 1] != '"'
            || line[pnmQuote + CardPnmLength + 2] != ',')
        {
            return false;
        }

        fields.Add(line[..midEnd].Trim());
        fields.Add(line.Substring(oidQuote + 1, CardOidLength));
        fields.Add(line.Substring(pnmQuote + 1, CardPnmLength));
        foreach (var field in line[tailStart..].Split(','))
        {
            fields.Add(field.Trim());
        }

        return true;
    }

    private static bool IsUnsignedInteger(string field) =>
        ulong.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>
    /// Turns the reply to <c>SYSTem:STORage:SD:PROTect n</c> + <c>SYSTem:ERRor?</c> into the
    /// documented outcome of <see cref="SdCardOperations.SetSdCardCrcProtectionAsync"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The codes are the ones <c>SCPI_StorageSDProtectSet</c> pushes at firmware v3.9.0:
    /// <c>-221</c> when SD storage is on or busy (the value is not stored), and <c>-200</c> when
    /// the value is stored but the driver has not applied it within the firmware's two-second
    /// wait, because the SD task is not running. <c>-113</c> is firmware that does not know the
    /// command at all, which the version gate should already have kept from being sent.
    /// </para>
    /// <para>
    /// The verdict is the queue reply's (issue #1170), the same on firmware that volunteers an
    /// <c>**ERROR</c> line and on strict-SCPI firmware that does not. A queued refusal that cannot
    /// be pinned on the set, because the read before it stopped early, may be an older command's
    /// or the set's own. With no volunteered refusal beside it to decide, the outcome is unknown
    /// and reported as such: the card-mode check cannot settle it, because a card already in the
    /// requested mode reads the same whether the set was accepted or refused (Codex review on
    /// #1173).
    /// </para>
    /// </remarks>
    /// <param name="lines">Every line the exchange returned.</param>
    /// <param name="queueWasEmpty">Whether the queue was read to "No error" just before the set.</param>
    /// <param name="createNotSupportedException">
    /// Builds the exception for firmware that does not know the command, from the reply's lines.
    /// </param>
    internal static SdCardCrcProtectionResult ClassifySdCrcProtectionReply(
        IReadOnlyList<string> lines,
        bool queueWasEmpty,
        Func<IReadOnlyList<string>, FeatureNotSupportedException> createNotSupportedException)
    {
        var verdict = ErrorQueueVerdict.ReadAfterDrain(lines, queueWasEmpty);

        if (!verdict.Answered)
        {
            if (lines.Any(ScpiResponseClassifier.IsSystemErrorReplyLine))
            {
                throw new SdCardOperationException(
                    "The device reported an error after the SD CRC protection command that may be left over from an earlier command, so whether the setting changed is unknown.",
                    lines);
            }

            throw new SdCardOperationException(
                "The device did not answer the SD CRC protection command, so whether the setting changed is unknown.",
                lines);
        }

        if (verdict.ErrorLine is not { } refusal)
        {
            return SdCardCrcProtectionResult.Applied;
        }

        switch (verdict.ErrorCode)
        {
            case ScpiErrorCodeExecutionError:
                return SdCardCrcProtectionResult.Pending;
            case ScpiErrorCodeSettingsConflict:
                throw new SdCardBusyException(lines, refusal);
            case SdCardOperations.ScpiErrorCodeUndefinedHeader:
                throw createNotSupportedException(lines);
        }

        throw new SdCardOperationException(
            "The device refused the SD CRC protection command: " + refusal,
            lines,
            refusal);
    }
}
