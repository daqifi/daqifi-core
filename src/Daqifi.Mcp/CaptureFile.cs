using System.Globalization;
using System.Security.Cryptography;

namespace Daqifi.Mcp;

/// <summary>
/// The CSV file of a capture, written row by row: one line per row, and the hash of the bytes that
/// went into it. Not Core's <see cref="Daqifi.Core.Export.CsvExporter"/>, which merges rows that
/// share a timestamp and would drop samples the rows keep apart (see <see cref="SampleRowSink"/>).
/// </summary>
internal sealed class CaptureFile : IDisposable
{
    /// <summary>
    /// Write buffer. A capture is a row per tick and a column per channel, so it is worth more than
    /// the 4 KB a <see cref="FileStream"/> defaults to.
    /// </summary>
    private const int BufferBytes = 64 * 1024;

    private readonly SHA256 _sha256 = SHA256.Create();
    private readonly StreamWriter _writer;

    /// <param name="path">A path with no file: one that is there is somebody else's, and is refused.</param>
    /// <param name="columns">Each column's label and unit, in the order of the values of a row.</param>
    internal CaptureFile(string path, IEnumerable<(string Column, string? Unit)> columns)
    {
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, BufferBytes);
        _writer = new StreamWriter(new CryptoStream(file, _sha256, CryptoStreamMode.Write));
        var headers = columns.Select(c => Cell(c.Unit is null ? c.Column : $"{c.Column} ({c.Unit})"));
        _writer.WriteLine($"Time,DeviceTimestampTicks,{string.Join(',', headers)}");
    }

    internal void Write(CaptureRow row)
    {
        var cells = row.Values.Select(v => v?.ToString(CultureInfo.InvariantCulture));
        _writer.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{row.Timestamp:O},{row.DeviceTimestampTicks},{string.Join(',', cells)}"));
    }

    /// <summary>Closes the file.</summary>
    /// <returns>The SHA-256 of what is in it, in lowercase hex.</returns>
    internal string Finish()
    {
        _writer.Dispose();
        return Convert.ToHexStringLower(_sha256.Hash!);
    }

    public void Dispose()
    {
        _writer.Dispose();
        _sha256.Dispose();
    }

    /// <summary>A header as one CSV cell. The unit in it is a caller's text.</summary>
    private static string Cell(string text) =>
        text.AsSpan().IndexOfAny(",\"\r\n") < 0 ? text : $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
