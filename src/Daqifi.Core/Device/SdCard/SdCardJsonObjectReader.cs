using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// What <see cref="SdCardJsonObjectReader"/> found at one place in a log file.
/// </summary>
internal enum SdCardJsonObjectKind
{
    /// <summary>An object with a closing brace for its opening one.</summary>
    Complete,

    /// <summary>An object the reader gave up on, with more of the file after it.</summary>
    Damaged,

    /// <summary>
    /// Text that is not a whole object and does not open like one. It may be a piece of an
    /// object already reported as lost.
    /// </summary>
    Fragment,

    /// <summary>An object the file ended inside.</summary>
    CutOff
}

/// <summary>
/// One top-level JSON object from a log file, or word that one was lost, together with how far
/// into the file reading it has got.
/// </summary>
/// <param name="Kind">Whether the object is complete. Only a complete one has any text.</param>
/// <param name="Text">
/// The object, from its opening brace to its closing brace, or empty when it was lost.
/// </param>
/// <param name="BytesRead">
/// Bytes consumed from the source up to and including the line the object ends on. Counted the
/// same way <see cref="SdCardLogLine.BytesRead"/> counts it.
/// </param>
internal readonly record struct SdCardJsonObject(SdCardJsonObjectKind Kind, string Text, long BytesRead);

/// <summary>
/// Streams the top-level JSON objects of a log file, one at a time, without holding the file
/// in memory.
/// </summary>
/// <remarks>
/// The DAQiFi firmware writes a JSON log as a stream of objects rather than one object per
/// line: a sample object opens with a bare <c>{</c> on its own line and spends one line on each
/// of its fields (<c>JSON_Encoder.c</c>). A line-at-a-time reader therefore sees no complete
/// object at all. This reader joins the lines back into objects by brace depth, so the same
/// file parses whether the firmware puts an object on one line or on twenty.
/// <para>
/// Joining lines by brace depth means a damaged line that opens a brace it never closes would
/// otherwise swallow every object after it. The reader therefore resynchronizes as soon as the
/// text in hand can no longer be the beginning of one object, and picks the log up again at the
/// next object boundary, so one bad line costs one object rather than the rest of the file.
/// </para>
/// </remarks>
internal static class SdCardJsonObjectReader
{
    /// <summary>
    /// The largest object text this reader will accumulate, in characters.
    /// </summary>
    /// <remarks>
    /// A log cut short mid-object, or corrupt text carrying a stray <c>{</c>, would otherwise
    /// make the accumulator grow until the end of the file. The firmware's own objects are
    /// bounded by its transmit buffer and are a few kilobytes at most, so this limit is far
    /// above anything a real log contains.
    /// </remarks>
    private const int MaxObjectLength = 1024 * 1024;

    /// <summary>
    /// Reads the top-level JSON objects of a log file, in order, and says where one was lost.
    /// </summary>
    /// <param name="openLines">Opens the file's non-blank lines from the start.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Each complete object, and an entry without text for each loss, in the order the file
    /// states them.
    /// </returns>
    /// <remarks>
    /// Text outside an object — whitespace, separators, or a line of something that is not JSON
    /// at all — is discarded. A quote there says the object it belongs to lost its opening brace,
    /// which is reported as a <see cref="SdCardJsonObjectKind.Fragment"/>. An object left unclosed
    /// at the end of the file is discarded too, as <see cref="SdCardJsonObjectKind.CutOff"/>: a
    /// log cut short by a power loss or by a failed transfer ends with a partial object, and half
    /// a sample is not a sample. An object left unclosed in the middle of the file is discarded
    /// as soon as the reader can tell, and reading carries on with the objects after it.
    /// </remarks>
    public static async IAsyncEnumerable<SdCardJsonObject> ReadObjectsAsync(
        Func<CancellationToken, IAsyncEnumerable<SdCardLogLine>> openLines,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var buffer = new StringBuilder();
        var depth = 0;
        var bracketDepth = 0;
        var inString = false;
        var escaped = false;
        var recoveryStart = -1;
        var recoveryParentDepth = 0;
        var bytesRead = 0L;

        // An object given up at the end of a line, held back until the next line says which loss
        // it was. With nothing after it, it is the cut tail of the file.
        SdCardJsonObjectKind? heldLoss = null;

        await foreach (var line in openLines(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            if (heldLoss is { } loss)
            {
                heldLoss = null;
                yield return new SdCardJsonObject(loss, string.Empty, bytesRead);
            }

            bytesRead = line.BytesRead;
            var sawFragment = false;

            // An unclosed array can make the next log object look like an array element.
            // Remember that candidate until its closing brace, then check its known log fields.
            // Real ai/di elements contain ch/val or ts/mask/val, not another log object.
            if (depth > 0 && bracketDepth > 0 && !inString
                && recoveryStart < 0 && StartsAnObject(line.Text))
            {
                recoveryStart = buffer.Length;
                recoveryParentDepth = depth;
            }

            // A line that opens a top-level object while one is already open, outside any array,
            // says the open one was damaged: the firmware writes a nested object either inside
            // an array ("ai", "di") or inline on one line ("meta"), never alone at the start of
            // a line. Abandoning the damaged text here resynchronizes on this line's object.
            if (depth > 0 && bracketDepth == 0 && !inString && StartsAnObject(line.Text))
            {
                yield return new SdCardJsonObject(KindOfLoss(buffer), string.Empty, bytesRead);
                buffer.Clear();
                depth = 0;
                escaped = false;
                recoveryStart = -1;
            }

            foreach (var character in line.Text)
            {
                if (depth == 0)
                {
                    // Between objects. Everything up to the next opening brace is not ours.
                    if (character != '{')
                    {
                        if (character == '"' && !sawFragment)
                        {
                            sawFragment = true;
                            yield return new SdCardJsonObject(
                                SdCardJsonObjectKind.Fragment, string.Empty, bytesRead);
                        }

                        continue;
                    }

                    buffer.Clear();
                    buffer.Append(character);
                    depth = 1;
                    bracketDepth = 0;
                    inString = false;
                    escaped = false;
                    recoveryStart = -1;
                    continue;
                }

                buffer.Append(character);

                if (inString)
                {
                    // Braces inside a string value are text, not structure. The firmware's
                    // device name and serial number are strings, so this has to hold.
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (character == '\\')
                    {
                        escaped = true;
                    }
                    else if (character == '"')
                    {
                        inString = false;
                    }

                    continue;
                }

                switch (character)
                {
                    case '"':
                        inString = true;
                        break;
                    case '{':
                        depth++;
                        break;
                    case '[':
                        bracketDepth++;
                        break;
                    case ']':
                        if (bracketDepth > 0)
                        {
                            bracketDepth--;
                        }

                        break;
                    case '}':
                        depth--;
                        if (recoveryStart >= 0 && depth == recoveryParentDepth)
                        {
                            var candidate = buffer.ToString(recoveryStart, buffer.Length - recoveryStart);
                            recoveryStart = -1;
                            if (IsLogObject(candidate))
                            {
                                // The object whose array was left open is lost.
                                yield return new SdCardJsonObject(
                                    KindOfLoss(buffer), string.Empty, bytesRead);
                                yield return new SdCardJsonObject(
                                    SdCardJsonObjectKind.Complete, candidate, bytesRead);
                                buffer.Clear();
                                depth = 0;
                                bracketDepth = 0;
                                break;
                            }
                        }

                        if (depth == 0)
                        {
                            yield return new SdCardJsonObject(
                                SdCardJsonObjectKind.Complete, buffer.ToString(), bytesRead);
                            buffer.Clear();
                            bracketDepth = 0;
                            recoveryStart = -1;
                        }

                        break;
                }
            }

            if (depth == 0)
            {
                continue;
            }

            // A line boundary inside an object has to fall between two JSON tokens: the firmware
            // breaks its objects after a brace, a bracket or a comma, and JSON has no multi-line
            // string. Text that ends anywhere else — a word, a half-written keyword, a string
            // left open — is damage, and waiting for a closing brace it will never see would
            // cost every object after it. The same goes for text past the length limit. Give up on
            // this object and resynchronize at the next opening brace.
            if (inString || !EndsBetweenTokens(buffer) || buffer.Length > MaxObjectLength)
            {
                if (HoldsAnotherObject(buffer, recoveryStart))
                {
                    yield return new SdCardJsonObject(KindOfLoss(buffer), string.Empty, bytesRead);
                    heldLoss = SdCardJsonObjectKind.Damaged;
                }
                else
                {
                    heldLoss = KindOfLoss(buffer);
                }

                buffer.Clear();
                depth = 0;
                bracketDepth = 0;
                inString = false;
                escaped = false;
                recoveryStart = -1;
                continue;
            }

            // The line terminator the reader stripped still separates two JSON tokens, so put a
            // newline back in its place.
            buffer.Append('\n');
        }

        if (depth > 0 && HoldsAnotherObject(buffer, recoveryStart))
        {
            yield return new SdCardJsonObject(KindOfLoss(buffer), string.Empty, bytesRead);
        }

        if (depth > 0 || heldLoss != null)
        {
            yield return new SdCardJsonObject(SdCardJsonObjectKind.CutOff, string.Empty, bytesRead);
        }
    }

    /// <summary>
    /// Whether the text opens the way a log object does: with a field only a log object has.
    /// Text that opens any other way, such as an <c>{"ch":0, ...}</c> array entry, may be a
    /// piece of a damaged object.
    /// </summary>
    /// <param name="text">Text whose first character of substance is an opening brace.</param>
    internal static bool StartsLikeALogObject(string text)
    {
        var firstField = text.AsSpan().TrimStart()[1..].TrimStart();

        return firstField.StartsWith("\"ts\"")
            || firstField.StartsWith("\"meta\"")
            || firstField.StartsWith("\"di\"")
            || firstField.StartsWith("\"ai\"")
            || firstField.StartsWith("\"analog\"")
            || firstField.StartsWith("\"digital\"");
    }

    /// <summary>
    /// What giving up on the text in hand loses: an object, or a piece of one that may be lost
    /// already.
    /// </summary>
    private static SdCardJsonObjectKind KindOfLoss(StringBuilder buffer) =>
        StartsLikeALogObject(buffer.ToString())
            ? SdCardJsonObjectKind.Damaged
            : SdCardJsonObjectKind.Fragment;

    /// <summary>
    /// Whether the text in hand is two objects: one whose array was left open, and the log
    /// object after it that this made look like an array element.
    /// </summary>
    private static bool HoldsAnotherObject(StringBuilder buffer, int recoveryStart) =>
        recoveryStart >= 0
        && StartsLikeALogObject(buffer.ToString(recoveryStart, buffer.Length - recoveryStart));

    private static bool IsLogObject(string candidate)
    {
        if (!candidate.Contains("\"analog\"", StringComparison.Ordinal)
            && !candidate.Contains("\"ai\"", StringComparison.Ordinal)
            && !candidate.Contains("\"di\"", StringComparison.Ordinal)
            && !candidate.Contains("\"meta\"", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(candidate);
            var root = document.RootElement;
            return root.TryGetProperty("analog", out _)
                || root.TryGetProperty("ai", out _)
                || root.TryGetProperty("di", out _)
                || root.TryGetProperty("meta", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a line's first character of substance opens a JSON object.
    /// </summary>
    private static bool StartsAnObject(string lineText)
    {
        foreach (var character in lineText)
        {
            if (char.IsWhiteSpace(character))
            {
                continue;
            }

            return character == '{';
        }

        return false;
    }

    /// <summary>
    /// Whether the text accumulated so far ends where one JSON token ends and the next may
    /// begin, which is the only place a line of a well-formed object can break.
    /// </summary>
    /// <remarks>
    /// Structure (<c>{ } [ ] , :</c>) ends a token. So does a closing quote, a digit or any of
    /// the characters a number may end on, and the last letter of <c>true</c>, <c>false</c> or
    /// <c>null</c>. Anything else — the <c>d</c> of a line reading <c>{bad</c>, say — cannot be
    /// the end of a JSON token, so the object is damaged.
    /// </remarks>
    private static bool EndsBetweenTokens(StringBuilder buffer)
    {
        for (var i = buffer.Length - 1; i >= 0; i--)
        {
            var character = buffer[i];
            if (char.IsWhiteSpace(character))
            {
                continue;
            }

            return character switch
            {
                '{' or '}' or '[' or ']' or ',' or ':' or '"' => true,
                '-' or '+' or '.' or 'e' or 'E' => true,
                'l' => true,
                _ => character >= '0' && character <= '9'
            };
        }

        return true;
    }
}
