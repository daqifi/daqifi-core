using System.Globalization;
using System.Text.RegularExpressions;
using Daqifi.Core.Communication.Messages;

namespace Daqifi.Core.Device;

/// <summary>
/// Reads which board is on the line from its <c>*IDN?</c> reply,
/// <c>DAQiFi,&lt;model&gt;,&lt;serial as 16 hex digits&gt;,01-02</c>.
/// </summary>
/// <remarks>
/// The fallback for a board that does not answer <c>SYSTem:SYSInfoPB?</c>. Firmware 3.10.0 refuses
/// that query while a session is live, a recording to the SD card included, and answers
/// <c>*IDN?</c> in every state (issues #1232 and #1233).
/// </remarks>
internal static partial class IdentificationReply
{
    /// <summary>
    /// More characters than a reply has up to and including the comma after its serial, so a reader
    /// that keeps this many of the latest ones never cuts a reply in two.
    /// </summary>
    internal const int MaxLength = 64;

    /// <summary>
    /// Finds a reply in <paramref name="text"/> and gives what it says as a status message that
    /// carries a part number and a serial number and nothing else.
    /// </summary>
    /// <param name="text">
    /// Text from the wire. The reply may have anything before it: the echoed query, a console
    /// prompt, or the bytes of stream frames when the board streams on the same connection.
    /// </param>
    /// <returns>The partial status, or <c>null</c> when there is no complete reply.</returns>
    internal static DaqifiOutMessage? TryRead(string text)
    {
        var match = ReplyPattern().Match(text);

        // Always read as hex, also when all 16 digits are 0-9.
        return match.Success
            ? new DaqifiOutMessage
            {
                DevicePn = match.Groups["model"].Value,
                DeviceSn = ulong.Parse(
                    match.Groups["serial"].ValueSpan, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)
            }
            : null;
    }

    /// <summary>
    /// Whether <paramref name="text"/> holds a reply at all. Firmware before 3.5.0 has a <c>0</c> for the
    /// serial, so its reply does not say which board it is, but it is the answer to the question.
    /// </summary>
    internal static bool IsIn(string text) => AnyReplyPattern().IsMatch(text);

    [GeneratedRegex("DAQiFi,[^,]{1,16},[0-9A-Fa-f]{1,16},", RegexOptions.CultureInvariant)]
    private static partial Regex AnyReplyPattern();

    // The comma after the serial is what shows that the serial is complete.
    [GeneratedRegex("DAQiFi,(?<model>[A-Za-z0-9]{1,16}),(?<serial>[0-9A-Fa-f]{16}),", RegexOptions.CultureInvariant)]
    private static partial Regex ReplyPattern();
}
