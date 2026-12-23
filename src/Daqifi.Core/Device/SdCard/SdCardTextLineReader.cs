using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// A non-blank line of a text log, together with how far into the file reading it has got.
/// </summary>
/// <param name="Text">The line, without its terminator.</param>
/// <param name="BytesRead">
/// Bytes consumed from the source so far. For a seekable source this is the stream's real
/// position, which advances a read buffer at a time and lands exactly on the file length at the
/// end; for a source that has already been read into memory it is the running total of the line
/// lengths, which is the same figure the parsers reported before they became lazy.
/// </param>
/// <param name="IsTerminated">
/// Whether the line ended with a line ending. Only the last line of a file can lack one. Firmware
/// ends every CSV row with a newline, so a last row without one was cut off part-way.
/// </param>
internal readonly record struct SdCardLogLine(string Text, long BytesRead, bool IsTerminated);

/// <summary>
/// Streams the non-blank lines of a text log, one at a time, without holding the file in memory.
/// </summary>
internal static class SdCardTextLineReader
{
    private const int BufferLength = 1024;

    /// <summary>
    /// Reads the non-blank lines of the source, re-opening it from the start on each enumeration.
    /// </summary>
    /// <param name="source">The rewindable source to read.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The file's non-blank lines, in order.</returns>
    public static async IAsyncEnumerable<SdCardLogLine> ReadLinesAsync(
        SdCardParseSource source,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var lease = source.Open();
        await using (lease.ConfigureAwait(false))
        {
            await foreach (var line in ReadLinesAsync(lease.Stream, ct).ConfigureAwait(false))
            {
                yield return line;
            }
        }
    }

    /// <summary>
    /// Reads the non-blank lines of a stream from its current position.
    /// </summary>
    /// <param name="stream">The stream to read. It is left open.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stream's non-blank lines, in order.</returns>
    public static async IAsyncEnumerable<SdCardLogLine> ReadLinesAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);

        var seekable = stream.CanSeek;
        var estimatedBytes = 0L;

        // Split here rather than with ReadLineAsync, which does not say whether the last line had a
        // line ending. The line endings are the ones it takes: \n, \r and \r\n.
        var buffer = new char[BufferLength];
        var unfinished = new StringBuilder();
        var skipLineFeed = false;

        int length;
        while ((length = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            // The \r of a \r\n was the last character of the previous buffer.
            var start = skipLineFeed && buffer[0] == '\n' ? 1 : 0;
            skipLineFeed = false;

            int lineLength;
            while ((lineLength = buffer.AsSpan(start, length - start).IndexOfAny('\r', '\n')) >= 0)
            {
                ct.ThrowIfCancellationRequested();

                var line = unfinished.Append(buffer, start, lineLength).ToString();
                unfinished.Clear();

                var end = start + lineLength;
                start = end + 1;
                if (buffer[end] == '\r')
                {
                    if (start == length)
                    {
                        skipLineFeed = true;
                    }
                    else if (buffer[start] == '\n')
                    {
                        start++;
                    }
                }

                // +1 for the terminator, matching what the parsers counted before they became lazy.
                estimatedBytes += line.Length + 1;

                if (!string.IsNullOrWhiteSpace(line))
                {
                    yield return new SdCardLogLine(line, seekable ? stream.Position : estimatedBytes, IsTerminated: true);
                }
            }

            unfinished.Append(buffer, start, length - start);
        }

        var lastLine = unfinished.ToString();
        if (!string.IsNullOrWhiteSpace(lastLine))
        {
            estimatedBytes += lastLine.Length + 1;
            yield return new SdCardLogLine(lastLine, seekable ? stream.Position : estimatedBytes, IsTerminated: false);
        }
    }

    /// <summary>
    /// Presents an already-materialized sequence as an async sequence, so the streaming and
    /// forward-only-stream code paths can share one sample producer.
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="items">The materialized items.</param>
    /// <returns>The same items, as an async sequence.</returns>
#pragma warning disable CS1998 // Async iterator: yield return requires async; nothing here awaits.
    public static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            yield return item;
        }
    }
#pragma warning restore CS1998
}
