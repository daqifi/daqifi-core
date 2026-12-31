using System.Globalization;
using System.Text.RegularExpressions;
using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;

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
    /// serial, so its reply does not say which board it is, but it is the answer to the question. The
    /// answer to <see cref="ScpiMessageProducer.GetStreamState"/> is not one.
    /// </summary>
    internal static bool IsIn(string text) => AnyReplyPattern().IsMatch(text);

    /// <summary>
    /// Whether <paramref name="text"/> holds a reply that says that the board has no serial number: a
    /// <c>0</c>, or 16 of them. A serial that is damaged says nothing, so it is not one.
    /// </summary>
    internal static bool SaysNoSerial(string text) => NoSerialPattern().IsMatch(text);

    /// <summary>
    /// Whether <paramref name="text"/> holds the start of an answer to
    /// <see cref="ScpiMessageProducer.GetStreamState"/>. The rest can be missing: the firmware writes a
    /// reply in parts, and a line of a stream in CSV or JSON can come between two of them.
    /// </summary>
    internal static bool HasStart(string text) => text.Contains("DAQiFi", StringComparison.Ordinal);

    /// <summary>
    /// Reads a complete answer to <see cref="ScpiMessageProducer.GetStreamState"/>, or gives <c>null</c>.
    /// Firmware before 3.5.0 does not know the last question, and the first versions not the one before it.
    /// They end with an error, and that part is <c>null</c>.
    /// </summary>
    internal static (bool IsStreaming, StreamInterface? Interface, bool? SdLoggingIsOn)? TryReadStreamState(string text)
    {
        var match = StreamStatePattern().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var streamsTo = match.Groups["interface"].ValueSpan;
        var sdLogging = match.Groups["sd"].ValueSpan;
        return (
            match.Groups["streaming"].ValueSpan is "1",
            streamsTo.IsEmpty ? null : (StreamInterface)(streamsTo[0] - '0'),
            sdLogging.IsEmpty ? null : sdLogging is "1");
    }

    [GeneratedRegex("DAQiFi,[^,]{1,16},[0-9A-Fa-f]{1,16},[^;]*$", RegexOptions.CultureInvariant)]
    private static partial Regex AnyReplyPattern();

    // Nothing but the answer may be in it: printable text with no comma or semicolon in the free parts.
    // One that stops early, with no error, is one that a line of a stream has cut.
    [GeneratedRegex(
        "DAQiFi,[^,;\\x00-\\x1F\\x7F-\\uFFFF]{1,16},[0-9A-Fa-f]{1,16},[^,;\\x00-\\x1F\\x7F-\\uFFFF]{1,16};(?<streaming>[01])"
            + @"(;(?<interface>[0-3]);(?<sd>[01])\s*|(;(?<interface>[0-3]))?;?\*\*ERROR: -113.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex StreamStatePattern();

    [GeneratedRegex("DAQiFi,[A-Za-z0-9]{1,16},(0|0{16}),", RegexOptions.CultureInvariant)]
    private static partial Regex NoSerialPattern();

    // The comma after the serial is what shows that the serial is complete.
    [GeneratedRegex("DAQiFi,(?<model>[A-Za-z0-9]{1,16}),(?<serial>[0-9A-Fa-f]{16}),", RegexOptions.CultureInvariant)]
    private static partial Regex ReplyPattern();
}
