using System.Text;
using Daqifi.Core.Device;

namespace Daqifi.Core.Firmware;

/// <summary>
/// What a PIC32 firmware file (Intel HEX) says about itself: the board it was built for.
/// </summary>
/// <remarks>
/// <para>
/// The bootloader writes any image to any board. An image for other hardware drives pins that are wired
/// differently, so the firmware has the text <c>DAQIFI-IMAGE-BOARD:</c> in it, followed by the part number
/// of its board and a zero byte (ADR 0004).
/// </para>
/// <para>
/// Images from before that text name no board. All that DAQiFi published are for the Nyquist boards, so
/// such an image is refused only for a board that is not one.
/// </para>
/// </remarks>
public sealed class FirmwareImage
{
    private const string BoardMarker = "DAQIFI-IMAGE-BOARD:";

    /// <summary>The longest part number that fits the board's status message, without its zero byte.</summary>
    private const int MaximumPartNumberLength = 15;

    private FirmwareImage(string? boardPartNumber) => BoardPartNumber = boardPartNumber;

    /// <summary>
    /// Gets the part number of the board the image was built for, e.g. <c>"Nq1"</c>, or <c>null</c> when
    /// the image does not say.
    /// </summary>
    public string? BoardPartNumber { get; }

    /// <summary>Reads a firmware file. Nothing is sent to a device.</summary>
    /// <param name="hexFilePath">Path to an Intel HEX firmware file.</param>
    /// <returns>What the image says about itself.</returns>
    /// <exception cref="ArgumentException"><paramref name="hexFilePath"/> is empty.</exception>
    /// <exception cref="InvalidDataException">
    /// A record of the file is malformed, or the image names more than one board.
    /// </exception>
    public static FirmwareImage Read(string hexFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hexFilePath);
        return Parse(File.ReadAllLines(hexFilePath));
    }

    /// <summary>
    /// Whether the image may be written to a board: it names that board, or it names none and the board is
    /// a Nyquist.
    /// </summary>
    /// <param name="board">What the board reported about itself.</param>
    /// <returns>
    /// <c>true</c> as well for a board that has not reported a part number, for example one that waits in its
    /// bootloader: nothing is known against the image.
    /// </returns>
    public bool IsFor(DeviceMetadata board)
    {
        ArgumentNullException.ThrowIfNull(board);

        if (board.PartNumber.Length == 0)
        {
            return true;
        }

        return BoardPartNumber is null
            ? board.DeviceType != DeviceType.Unknown
            : string.Equals(BoardPartNumber, board.PartNumber, StringComparison.OrdinalIgnoreCase);
    }

    internal static FirmwareImage Parse(string[] hexLines)
    {
        // Without a protected range, so a marker is found wherever the linker put it.
        var records = new IntelHexParser(uint.MaxValue, uint.MaxValue).ParseRecords(hexLines);
        string? board = null;

        foreach (var run in ContiguousRuns(records))
        {
            foreach (var partNumber in PartNumbersIn(run))
            {
                if (board != null && !string.Equals(board, partNumber, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"The firmware image names two boards, '{board}' and '{partNumber}'.");
                }

                board ??= partNumber;
            }
        }

        return new FirmwareImage(board);
    }

    /// <summary>The bytes of the image, one array for each stretch of flash without a gap.</summary>
    private static IEnumerable<byte[]> ContiguousRuns(IEnumerable<HexFileRecord> records)
    {
        var run = new List<byte>();
        ulong end = 0;
        foreach (var record in records.Where(record => record.RecordType == 0x00).OrderBy(record => record.Address))
        {
            if (record.Address != end && run.Count > 0)
            {
                yield return run.ToArray();
                run.Clear();
            }

            // Byte count, address (2) and type come before the data, the checksum after it.
            run.AddRange(record.Data.AsSpan(4, record.Data.Length - 5));
            end = record.Address + (ulong)(record.Data.Length - 5);
        }

        if (run.Count > 0)
        {
            yield return run.ToArray();
        }
    }

    private static List<string> PartNumbersIn(byte[] bytes)
    {
        var marker = Encoding.ASCII.GetBytes(BoardMarker);
        var partNumbers = new List<string>();

        for (var start = 0; ;)
        {
            var found = bytes.AsSpan(start).IndexOf(marker);
            if (found < 0)
            {
                return partNumbers;
            }

            start += found + marker.Length;
            var length = 0;
            while (start + length < bytes.Length && char.IsAsciiLetterOrDigit((char)bytes[start + length]))
            {
                length++;
            }

            // The zero byte proves that the text was not cut.
            if (length is > 0 and <= MaximumPartNumberLength
                && start + length < bytes.Length
                && bytes[start + length] == 0)
            {
                partNumbers.Add(Encoding.ASCII.GetString(bytes, start, length));
            }
        }
    }
}
