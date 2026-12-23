using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Daqifi.Core.Device.SdCard;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// A JSON log that lost samples says so, as a CSV or a binary log does (issue #1253).
/// </summary>
/// <remarks>
/// Every fixture uses the text <c>JSON_Encoder.c</c> writes: a one-line metadata header, then
/// objects that spend one line on each field and one on each channel.
/// </remarks>
public class SdCardJsonLossReportingTests
{
    private const string Meta =
        "{\"meta\":{\"dev\":\"Nyquist 1\",\"sn\":\"7E2815916200E898\",\"tick_hz\":42000000,\"units\":\"V\"}}\n";

    private static string Analog(uint tick) =>
        $"{{\n\"ts\":{tick},\n\"ai\":[\n{{\"ch\":0, \"val\":1.5000}},\n{{\"ch\":1, \"val\":-0.2500}},\n{{\"ch\":2, \"val\":0.0012}}\n]\n}}\n";

    private static string Digital(uint tick) =>
        $"{{\n\"ts\":{tick},\n\"di\":[{{\"ts\":0, \"mask\":65535, \"val\":1}}]\n}}\n";

    [Fact]
    public async Task ACleanLog_ReportsNoLoss()
    {
        var (samples, progress) = await ParseAsync(
            Meta + Digital(900) + Analog(1000) + Digital(1900) + Analog(2000));

        Assert.Equal(4, samples);
        AssertLoss(progress, skipped: 0, truncated: false);
    }

    [Theory]
    // Firmware 3.9.1 and older: no "units", and several readings in one object.
    [InlineData(
        "{\"meta\":{\"dev\":\"Nyquist 1\",\"sn\":\"7E2815916200E898\",\"tick_hz\":42000000}}\n"
        + "{\n\"ts\":1000,\n\"di\":[{\"ts\":4294965890, \"mask\":65535, \"val\":0},{\"ts\":4294965891, \"mask\":65535, \"val\":1}],\n"
        + "\"ts\":1100,\n\"ai\":[\n{\"ch\":0, \"val\":12}\n],\n\"ts\":1200,\n\"ai\":[\n{\"ch\":0, \"val\":13}\n]\n}\n",
        4)]
    // An object that states a time and no reading lost nothing.
    [InlineData("{\n\"ts\":1000\n}\n{\n\n}\n{\"ts\":100,\"analog\":[1.0],\"digital\":\"01\"}\n", 1)]
    // The one-line legacy shape, and the same wrapped in a JSON array.
    [InlineData("{\"ts\":100,\"analog\":[1.0],\"digital\":\"\"}\n{\"ts\":200,\"analog\":[2.0]}\n", 2)]
    [InlineData("[\n{\"ts\":100,\"analog\":[1.0]},\n{\"ts\":200,\"analog\":[2.0]}\n]\n", 2)]
    // The time may come after the digital array.
    [InlineData("{\n\"di\":[{\"ts\":7, \"mask\":65535, \"val\":0}],\n\"ts\":1100,\n\"ai\":[\n{\"ch\":0, \"val\":12}\n]\n}\n", 1)]
    // Zero padding and an erased tail are not data.
    [InlineData("{\"ts\":100,\"analog\":[1.0]}\n\0\0\0\0", 1)]
    [InlineData("{\"ts\":100,\"analog\":[1.0]}\n\uFFFD\uFFFD\uFFFD", 1)]
    public async Task AnIntactLogOfAnyShape_ReportsNoLoss(string text, int expectedSamples)
    {
        var (samples, progress) = await ParseAsync(text);

        Assert.Equal(expectedSamples, samples);
        AssertLoss(progress, skipped: 0, truncated: false);
    }

    [Fact]
    public async Task ALogSplitOverFiles_ReportsNoLossInAnyPart()
    {
        // The firmware drains whole packets before it opens the next file, and writes the
        // metadata header at the top of every part.
        foreach (var part in new[] { Meta + Analog(1000) + Analog(2000), Meta + Analog(3000), Meta })
        {
            var (_, progress) = await ParseAsync(part);

            AssertLoss(progress, skipped: 0, truncated: false);
        }
    }

    [Theory]
    // The brackets still balance: only the value is unreadable.
    [InlineData("1.5000}", "1.5x00}")]
    // The line ends inside a token.
    [InlineData("1.5000},", "1.5x")]
    [InlineData("\"ts\":2000,", "\"ts\":2000,\"")]
    // Structure is missing, so the text no longer balances.
    [InlineData("{\n\"ts\":2000", "\n\"ts\":2000")]
    [InlineData("{\"ch\":1", "\"ch\":1")]
    [InlineData("-0.2500},", "-0.2500,")]
    [InlineData("\"ai\":[", "\"ai\":")]
    [InlineData("]\n}\n", "\n}\n")]
    [InlineData("]\n}\n", "]\n")]
    // Valid JSON, but the reading or its time is not a number.
    [InlineData("1.5000}", "\"1.5\"}")]
    [InlineData("\"ts\":2000", "\"ts\":-2000")]
    public async Task ADamagedObjectInTheMiddle_CountsOnce(string intact, string damaged)
    {
        var broken = Analog(2000).Replace(intact, damaged, StringComparison.Ordinal);
        Assert.NotEqual(Analog(2000), broken);

        var (samples, progress) = await ParseAsync(Meta + Analog(1000) + broken + Analog(3000));

        Assert.Equal(2, samples);
        AssertLoss(progress, skipped: 1, truncated: false);
    }

    [Fact]
    public async Task ANullValue_IsAReadingAndNotALoss()
    {
        // Firmware writes null for a value that is not finite (issue #1282).
        var nonFinite = Analog(2000).Replace("1.5000}", "null}", StringComparison.Ordinal);

        var (samples, progress) = await ParseAsync(Meta + Analog(1000) + nonFinite + Analog(3000));

        Assert.Equal(3, samples);
        AssertLoss(progress, skipped: 0, truncated: false);
    }

    [Theory]
    // The digital reading's time or offset, with the analog reading's own time intact.
    [InlineData("\"ts\":1000,\"di\"", "\"ts\":-1000,\"di\"", 1)]
    [InlineData("\"ts\":7", "\"ts\":-7", 1)]
    [InlineData("\"ts\":7", "\"t\":7", 1)]
    // The mirror case.
    [InlineData("\"ts\":1000,\"ai\"", "\"ts\":-1000,\"ai\"", 1)]
    [InlineData("\"val\":1}", "\"val\":-1}", 1)]
    // The value survives, but not the channel it belongs to.
    [InlineData("\"ch\":3", "\"ch\":-3", 2)]
    [InlineData("\"ch\":3", "\"c\":3", 2)]
    public async Task ADamagedFieldInAMixedObject_CountsTheObjectAndKeepsTheOtherReading(
        string intact,
        string damaged,
        int expectedSamples)
    {
        const string mixed =
            "{\"ts\":1000,\"di\":[{\"ts\":7,\"mask\":65535,\"val\":1}],\"ts\":1000,\"ai\":[{\"ch\":3,\"val\":1.5}]}\n";
        var broken = mixed.Replace(intact, damaged, StringComparison.Ordinal);
        Assert.NotEqual(mixed, broken);

        var (intactSamples, intactProgress) = await ParseAsync(Meta + mixed);
        Assert.Equal(2, intactSamples);
        AssertLoss(intactProgress, skipped: 0, truncated: false);

        var (samples, progress) = await ParseAsync(Meta + broken);
        Assert.Equal(expectedSamples, samples);
        AssertLoss(progress, skipped: 1, truncated: false);
    }

    [Theory]
    [InlineData("\"0Z\"", 1)]
    [InlineData("\"01-\\u0000\"", 1)]
    [InlineData("5", 1)]
    [InlineData("\"01-02\"", 0)]
    [InlineData("\"\"", 0)]
    [InlineData("null", 0)]
    public async Task ALegacyDigitalField_CountsOnlyWhenItCannotBeRead(string digital, int skipped)
    {
        var (samples, progress) = await ParseAsync($"{{\"ts\":100,\"analog\":[1.0],\"digital\":{digital}}}\n");

        Assert.Equal(1, samples);
        AssertLoss(progress, skipped, truncated: false);
    }

    [Theory]
    [InlineData("#", false)]
    [InlineData("#", true)]
    [InlineData("{", false)]
    [InlineData("{", true)]
    [InlineData("}", false)]
    [InlineData("}", true)]
    [InlineData("\"", false)]
    [InlineData("\"", true)]
    [InlineData("\n", false)]
    [InlineData("\n", true)]
    [InlineData("", false)]
    [InlineData("", true)]
    public async Task OneBadByteAnywhereInAnObject_NeverLosesASampleSilently(string replacement, bool digital)
    {
        var intact = digital ? Digital(2000) : Analog(2000);
        var arrayName = intact.IndexOf(digital ? "di" : "ai", StringComparison.Ordinal);

        // The object ends at its closing brace; the newline after it is not part of it.
        for (var i = 0; i < intact.Length - 1; i++)
        {
            // Under another name the array is a field this version does not know, not a reading.
            if (i == arrayName || i == arrayName + 1)
            {
                continue;
            }

            var broken = intact[..i] + replacement + intact[(i + 1)..];

            var (samples, progress) = await ParseAsync(Meta + Analog(1000) + broken + Analog(3000));

            var skipped = progress[^1].RowsSkipped;
            Assert.True(
                skipped is 0 or 1 && 3 - samples <= skipped,
                $"byte {i}: {samples} samples, {skipped} skipped");
            Assert.False(progress[^1].TruncatedFinalRow, $"byte {i}");
        }
    }

    [Fact]
    public async Task DamagedObjectsNextToEachOther_CountOneEach()
    {
        var broken = Analog(2000).Replace("1.5000},", "1.5x", StringComparison.Ordinal);

        var (samples, progress) = await ParseAsync(Meta + broken + broken + broken + Analog(3000));

        Assert.Equal(1, samples);
        AssertLoss(progress, skipped: 3, truncated: false);
    }

    [Fact]
    public async Task ADamagedDigitalReading_IsCounted()
    {
        var broken = Digital(2000).Replace("\"val\":1", "\"val\":-1", StringComparison.Ordinal);

        var (samples, progress) = await ParseAsync(Meta + Digital(1000) + broken + Digital(3000));

        Assert.Equal(2, samples);
        AssertLoss(progress, skipped: 1, truncated: false);
    }

    [Fact]
    public async Task OneUnreadableReadingOfSeveralInAnObject_CountsTheObject()
    {
        const string text =
            "{\n\"ts\":1000,\n\"ai\":[\n{\"ch\":0, \"val\":1.0}\n],\n\"ts\":2000,\n\"ai\":[\n{\"ch\":0, \"val\":\"x\"}\n]\n}\n";

        var (samples, progress) = await ParseAsync(Meta + text);

        Assert.Equal(1, samples);
        AssertLoss(progress, skipped: 1, truncated: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALogCutAtAnyByte_IsTruncatedUnlessTheCutFallsBetweenObjects(bool digitalLast)
    {
        var objects = new[] { Meta, Analog(1000), digitalLast ? Digital(2000) : Analog(2000) };
        var text = string.Concat(objects);

        // An object is whole from its closing brace on, with or without the newline after it.
        var wholeAt = new HashSet<int>();
        var end = 0;
        foreach (var item in objects)
        {
            end += item.Length;
            wholeAt.Add(end - 1);
            wholeAt.Add(end);
        }

        for (var cut = 1; cut <= text.Length; cut++)
        {
            var (_, progress) = await ParseAsync(text[..cut]);

            Assert.True(
                progress[^1].TruncatedFinalRow == !wholeAt.Contains(cut),
                $"cut at {cut}: truncated = {progress[^1].TruncatedFinalRow}");
            Assert.True(progress[^1].RowsSkipped == 0, $"cut at {cut}: skipped = {progress[^1].RowsSkipped}");
            Assert.DoesNotContain(progress.SkipLast(1), p => p.TruncatedFinalRow);
        }
    }

    [Theory]
    [InlineData("1.5000}", "1.5x00}")]
    [InlineData("1.5000},", "1.5x")]
    // An array left open, so the cut object after it looks like one of its elements.
    [InlineData("]\n}\n", "")]
    public async Task ADamagedObjectAndACutTail_ReportBoth(string intact, string damaged)
    {
        var broken = Analog(2000).Replace(intact, damaged, StringComparison.Ordinal);

        foreach (var tail in new[] { "{\n\"ts\":43000,\n\"ai\":[\n{\"ch\":0, \"va", "{\n\"ts\":43000,\n" })
        {
            var (samples, progress) = await ParseAsync(Meta + Analog(1000) + broken + tail);

            Assert.Equal(1, samples);
            AssertLoss(progress, skipped: 1, truncated: true);
        }
    }

    [Fact]
    public async Task ALogWithNoCompleteObject_StillSaysWhy()
    {
        var (samples, progress) = await ParseAsync("{\"meta\":{\"dev\":\"Nyqu");

        Assert.Equal(0, samples);
        AssertLoss(progress, skipped: 0, truncated: true);
    }

    [Fact]
    public async Task ProgressDuringTheRead_CarriesTheRunningCount()
    {
        var text = new StringBuilder(Meta);
        text.Append(Analog(1).Replace("1.5000}", "1.5x}", StringComparison.Ordinal));
        for (var i = 1u; i <= 150; i++)
        {
            text.Append(Analog(i * 1000));
        }

        var (samples, progress) = await ParseAsync(text.ToString());

        Assert.Equal(150, samples);
        Assert.Equal(2, progress.Count);
        Assert.Equal(1, progress[0].RowsSkipped);
        Assert.Equal(100, progress[0].MessagesRead);
        Assert.Equal(1, progress[1].RowsSkipped);
        Assert.Equal(150, progress[1].MessagesRead);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondEnumerationOfOneSession_CountsFromZeroAgain(bool seekable)
    {
        var text = Meta
            + Analog(1000)
            + Analog(2000).Replace("1.5000},", "1.5x", StringComparison.Ordinal)
            + "{\n\"ts\":3000,\n";
        var progress = new List<SdCardParseProgress>();
        await using var stream = Open(text, seekable);
        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json", Options(progress));

        // Opening the session reads the preamble, which reports nothing.
        Assert.Empty(progress);

        for (var pass = 0; pass < 2; pass++)
        {
            progress.Clear();
            await foreach (var _ in session.Samples)
            {
            }

            AssertLoss(progress, skipped: 1, truncated: true);
        }
    }

    private static void AssertLoss(List<SdCardParseProgress> progress, int skipped, bool truncated)
    {
        Assert.Equal((skipped, truncated), (progress[^1].RowsSkipped, progress[^1].TruncatedFinalRow));
    }

    private static async Task<(int Samples, List<SdCardParseProgress> Progress)> ParseAsync(string text)
    {
        var progress = new List<SdCardParseProgress>();
        await using var stream = Open(text, seekable: true);
        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json", Options(progress));

        var samples = 0;
        await foreach (var _ in session.Samples)
        {
            samples++;
        }

        return (samples, progress);
    }

    private static SdCardParseOptions Options(List<SdCardParseProgress> progress) => new()
    {
        SessionStartTime = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc),
        IntegerValueUnits = SdCardIntegerValueUnits.Millivolts,
        Progress = new SynchronousProgress<SdCardParseProgress>(progress.Add)
    };

    private static Stream Open(string text, bool seekable)
    {
        var bytes = new UTF8Encoding(false).GetBytes(text);
        return seekable ? new MemoryStream(bytes) : new ForwardOnlyStream(bytes);
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
