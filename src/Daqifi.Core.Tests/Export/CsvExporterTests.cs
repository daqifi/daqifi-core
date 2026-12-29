using System.Globalization;
using Daqifi.Core.Channel;
using Daqifi.Core.Export;

namespace Daqifi.Core.Tests.Export;

public class CsvExporterTests
{
    private static readonly ChannelDescriptor Ch1 = new("DevA", "SN001", "Channel1", ChannelType.Analog);
    private static readonly ChannelDescriptor Ch2 = new("DevA", "SN001", "Channel2", ChannelType.Analog);
    private static readonly ChannelDescriptor ChDig = new("DevB", "SN002", "Digital1", ChannelType.Digital);

    private static readonly long T0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly long T1 = T0 + TimeSpan.TicksPerSecond;
    private static readonly long T2 = T0 + 2 * TimeSpan.TicksPerSecond;

    private static async Task<(string[] lines, string header)> ExportToLinesAsync(
        ISampleSource source,
        CsvExportOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sw = new StringWriter();
        var exporter = new CsvExporter();
        await exporter.ExportAsync(source, sw, options, progress, cancellationToken);
        var content = sw.ToString();
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                           .Select(l => l.TrimEnd('\r'))
                           .ToArray();
        return (lines, lines.Length > 0 ? lines[0] : string.Empty);
    }

    // ── Argument validation ─────────────────────────────────────────────────

    [Fact]
    public async Task ExportAsync_NullSource_Throws()
    {
        var ex = await Assert.ThrowsAsync<ArgumentNullException>(
            () => new CsvExporter().ExportAsync(null!, new StringWriter(), new CsvExportOptions()));

        Assert.Equal("source", ex.ParamName);
    }

    [Fact]
    public async Task ExportAsync_NullWriter_Throws()
    {
        var source = new InMemorySampleSource([], []);

        var ex = await Assert.ThrowsAsync<ArgumentNullException>(
            () => new CsvExporter().ExportAsync(source, null!, new CsvExportOptions()));

        Assert.Equal("writer", ex.ParamName);
    }

    [Fact]
    public async Task ExportAsync_NullOptions_Throws()
    {
        var source = new InMemorySampleSource([], []);

        var ex = await Assert.ThrowsAsync<ArgumentNullException>(
            () => new CsvExporter().ExportAsync(source, new StringWriter(), null!));

        Assert.Equal("options", ex.ParamName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public async Task ExportAsync_SourceWithDuplicateChannelKeys_ThrowsBeforeWritingAnything(int? averageWindow)
    {
        // Values are joined to columns by key, so two columns sharing one would silently show the
        // same value — whichever channel arrived last. Refusing up front makes that loud, on both
        // the per-sample and the averaged path.
        var twin = new ChannelDescriptor("DevA", "SN001", "Channel1", ChannelType.Digital);
        var source = new InMemorySampleSource(
            [Ch1, Ch2, twin],
            [new SampleRow(T0, Ch1.Key, 1.0), new SampleRow(T0, Ch2.Key, 2.0)]);
        var writer = new StringWriter();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => new CsvExporter().ExportAsync(
            source, writer, new CsvExportOptions { AverageWindow = averageWindow }));

        Assert.Equal("source", ex.ParamName);
        Assert.Contains(Ch1.Key, ex.Message, StringComparison.Ordinal);
        Assert.Empty(writer.ToString());
    }

    // ── Header ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_AbsoluteTime_WritesTimeHeader()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.0)]);

        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());

        Assert.StartsWith("Time,", header);
    }

    [Fact]
    public async Task Export_RelativeTime_WritesRelativeTimeHeader()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.0)]);

        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.StartsWith("Relative Time (s),", header);
    }

    [Fact]
    public async Task Export_MultipleChannels_WritesAllChannelKeysInHeader()
    {
        var source = new InMemorySampleSource(
            [Ch1, Ch2],
            [new SampleRow(T0, Ch1.Key, 1.0)]);

        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());

        Assert.Contains(Ch1.Key, header);
        Assert.Contains(Ch2.Key, header);
    }

    [Fact]
    public async Task Export_NoChannels_WritesNothingAndReturns()
    {
        var source = new InMemorySampleSource([], []);
        var sw = new StringWriter();
        var exporter = new CsvExporter();
        await exporter.ExportAsync(source, sw, new CsvExportOptions());

        Assert.Empty(sw.ToString());
    }

    // ── Absolute vs relative timestamps ─────────────────────────────────────

    [Fact]
    public async Task Export_AbsoluteTime_FormatsAsIso8601RoundTrip()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 42.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { TimeZone = TimeZoneInfo.Utc });

        Assert.StartsWith("2024-01-01T00:00:00.0000000+00:00,", lines[1]);
    }

    [Fact]
    public async Task Export_RelativeTime_FirstRowIsZero()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.0), new SampleRow(T1, Ch1.Key, 2.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.StartsWith("0.0000000,", lines[1]);
    }

    [Fact]
    public async Task Export_RelativeTime_SecondRowIsCorrectOffset()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.0), new SampleRow(T1, Ch1.Key, 2.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.StartsWith("1.0000000,", lines[2]);
    }

    [Fact]
    public async Task Export_RelativeTime_SubSecondPrecision_SevenDecimalPlaces()
    {
        var halfSecond = T0 + TimeSpan.TicksPerSecond / 2;
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.0), new SampleRow(halfSecond, Ch1.Key, 2.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.StartsWith("0.5000000,", lines[2]);
    }

    // ── #1181 relative time resolution ───────────────────────────────────────

    [Theory]
    [InlineData(3518)]  // 16 analog inputs at the maximum rate
    [InlineData(22000)] // the Nyquist's top single-channel rate
    public async Task Export_RelativeTime_FastRate_EveryRowHasItsOwnExactTime(int rateHz)
    {
        // 2 s of samples, timestamped to the nearest tick as a device clock would give them.
        var count = 2 * rateHz;
        var ticks = Enumerable.Range(0, count)
            .Select(i => T0 + (long)Math.Round(i * (double)TimeSpan.TicksPerSecond / rateHz))
            .ToArray();
        var source = new InMemorySampleSource(
            [Ch1],
            ticks.Select(t => new SampleRow(t, Ch1.Key, 1.0)).ToList());

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        var times = lines.Skip(1).Select(l => l[..l.IndexOf(',')]).ToArray();
        Assert.Equal(count, times.Length);
        Assert.Equal(count, times.Distinct().Count());
        for (var i = 0; i < count; i++)
        {
            // Every value has 7 decimals and gives back the exact elapsed ticks.
            Assert.Equal(7, times[i].Length - times[i].IndexOf('.') - 1);
            Assert.Equal(ticks[i] - T0, long.Parse(times[i].Replace(".", ""), CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task Export_RelativeTime_3518Hz_IntervalIsTheSamplePeriod()
    {
        const long periodTicks = 2842; // 1 / 3518 Hz, rounded to a tick
        var source = new InMemorySampleSource(
            [Ch1],
            [
                new SampleRow(T0, Ch1.Key, 1.0),
                new SampleRow(T0 + periodTicks, Ch1.Key, 2.0),
                new SampleRow(T0 + 2 * periodTicks, Ch1.Key, 3.0),
            ]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.Equal("0.0000000,1", lines[1]);
        Assert.Equal("0.0002842,2", lines[2]);
        Assert.Equal("0.0005684,3", lines[3]);
    }

    [Fact]
    public async Task Export_RelativeTime_RateThatDoesNotDivide1kHz_IsNotRoundedToMilliseconds()
    {
        // 3 Hz: a period of 1/3 s is 3,333,333 ticks.
        var source = new InMemorySampleSource(
            [Ch1],
            [
                new SampleRow(T0, Ch1.Key, 1.0),
                new SampleRow(T0 + 3_333_333, Ch1.Key, 2.0),
                new SampleRow(T0 + 6_666_667, Ch1.Key, 3.0),
            ]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.StartsWith("0.3333333,", lines[2]);
        Assert.StartsWith("0.6666667,", lines[3]);
    }

    [Fact]
    public async Task Export_RelativeTime_LongRecording_KeepsTickResolution()
    {
        // 10 days and 1 tick: a double would still hold this, but the value must not lose the last tick.
        var late = T0 + 10 * TimeSpan.TicksPerDay + 1;
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.0), new SampleRow(late, Ch1.Key, 2.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.StartsWith("864000.0000001,", lines[2]);
    }

    [Fact]
    public async Task Export_RelativeTime_AveragedRows_UseTickResolution()
    {
        const long periodTicks = 2842;
        var source = new InMemorySampleSource(
            [Ch1],
            [
                new SampleRow(T0, Ch1.Key, 1.0),
                new SampleRow(T0 + periodTicks, Ch1.Key, 3.0),
                new SampleRow(T0 + 2 * periodTicks, Ch1.Key, 5.0),
                new SampleRow(T0 + 3 * periodTicks, Ch1.Key, 7.0),
            ]);

        var (lines, _) = await ExportToLinesAsync(
            source, new CsvExportOptions { UseRelativeTime = true, AverageWindow = 2 });

        // An averaged row carries the time of the last sample in its window.
        Assert.Equal("0.0002842,2", lines[1]);
        Assert.Equal("0.0008526,6", lines[2]);
    }

    // ── Invalid ticks fallback ───────────────────────────────────────────────

    [Fact]
    public async Task Export_ZeroTicks_FormatsAsDateTimeMinValue()
    {
        // ticks==0 is DateTime.MinValue (0001-01-01 00:00:00) — a legal
        // DateTime value. Pre-fix, FormatTimestamp's `ticks <= 0` check
        // rejected it as INVALID; post-fix, only negative ticks are
        // invalid and the formatter renders the absolute timestamp.
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(0L, Ch1.Key, 1.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions());

        Assert.StartsWith("0001-01-01T00:00:00", lines[1]);
        Assert.DoesNotContain("INVALID", lines[1]);
    }

    [Fact]
    public async Task Export_NegativeTicks_WritesInvalidToken()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(-1L, Ch1.Key, 1.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions());

        Assert.StartsWith("INVALID(-1),", lines[1]);
    }

    [Fact]
    public async Task Export_TicksBeyondMaxValue_WritesInvalidToken()
    {
        var overflowTicks = DateTime.MaxValue.Ticks + 1;
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(overflowTicks, Ch1.Key, 1.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions());

        Assert.StartsWith($"INVALID({overflowTicks}),", lines[1]);
    }

    [Fact]
    public async Task Export_RelativeTime_NegativeTicks_StillWritesInvalidToken()
    {
        // Use a genuinely invalid tick value (negative). Post-fix,
        // ticks==0 is now valid and would format as "0.0000000" relative
        // seconds, so the prior INVALID(0) expectation no longer holds.
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(-1L, Ch1.Key, 1.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.StartsWith("INVALID(-1),", lines[1]);
    }

    // ── Timestamp bucketing ──────────────────────────────────────────────────

    [Fact]
    public async Task Export_SameTimestamp_MultipleChannels_WritesOneRow()
    {
        var source = new InMemorySampleSource(
            [Ch1, Ch2],
            [new SampleRow(T0, Ch1.Key, 1.1), new SampleRow(T0, Ch2.Key, 2.2)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.Equal(2, lines.Length); // header + 1 data row
    }

    [Fact]
    public async Task Export_SameTimestamp_MultipleChannels_BothValuesInRow()
    {
        var source = new InMemorySampleSource(
            [Ch1, Ch2],
            [new SampleRow(T0, Ch1.Key, 1.1), new SampleRow(T0, Ch2.Key, 2.2)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        var dataLine = lines[1];
        Assert.Contains("1.1", dataLine);
        Assert.Contains("2.2", dataLine);
    }

    [Fact]
    public async Task Export_DuplicateChannelAtSameTimestamp_LastValueWins()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.1), new SampleRow(T0, Ch1.Key, 9.9)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        var dataLine = lines[1];
        Assert.EndsWith(",9.9", dataLine);
    }

    // ── Mixed-channel sessions (gaps) ────────────────────────────────────────

    [Fact]
    public async Task Export_ChannelMissingAtTimestamp_LeavesEmptyCell()
    {
        // Ch1 has a sample at T0, Ch2 does not
        var source = new InMemorySampleSource(
            [Ch1, Ch2],
            [new SampleRow(T0, Ch1.Key, 5.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        // Expected: "0.0000000,5,<empty>"
        var parts = lines[1].Split(',');
        Assert.Equal(3, parts.Length);
        Assert.Equal("0.0000000", parts[0]);
        Assert.Equal("5", parts[1]);
        Assert.Equal(string.Empty, parts[2]);
    }

    [Fact]
    public async Task Export_ThreeTimestamps_MixedChannelPresence_CorrectRowCount()
    {
        var samples = new[]
        {
            new SampleRow(T0, Ch1.Key, 1.0),
            new SampleRow(T0, Ch2.Key, 2.0),
            new SampleRow(T1, Ch1.Key, 3.0), // Ch2 missing at T1
            new SampleRow(T2, Ch2.Key, 4.0), // Ch1 missing at T2
        };
        var source = new InMemorySampleSource([Ch1, Ch2], samples);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.Equal(4, lines.Length); // header + 3 timestamps
    }

    // ── Custom delimiter ─────────────────────────────────────────────────────

    [Fact]
    public async Task Export_TabDelimiter_UsesTabInOutput()
    {
        var source = new InMemorySampleSource(
            [Ch1, Ch2],
            [new SampleRow(T0, Ch1.Key, 1.0), new SampleRow(T0, Ch2.Key, 2.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true, Delimiter = '\t' });

        Assert.Contains("\t", lines[0]);
        Assert.Contains("\t", lines[1]);
        Assert.DoesNotContain(",", lines[1]);
    }

    // ── All-samples value format ─────────────────────────────────────────────

    [Fact]
    public async Task Export_AllSamples_UsesGeneralFormat()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.23456789)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        var parts = lines[1].Split(',');
        Assert.Equal(1.23456789.ToString("G", CultureInfo.InvariantCulture), parts[1]);
    }

    // ── Averaging mode ───────────────────────────────────────────────────────

    [Fact]
    public async Task Export_AverageWindow2_SingleChannel_HalfTheRows()
    {
        var samples = Enumerable.Range(0, 6)
            .Select(i => new SampleRow(T0 + i * TimeSpan.TicksPerMillisecond, Ch1.Key, i + 1.0))
            .ToList();
        var source = new InMemorySampleSource([Ch1], samples);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true, AverageWindow = 2 });

        // 6 samples / window 2 = 3 data rows
        Assert.Equal(4, lines.Length); // header + 3
    }

    [Fact]
    public async Task Export_AverageWindow2_CorrectAverageValues()
    {
        // Values: 1, 2, 3, 4 → windows (1+2)/2=1.5 and (3+4)/2=3.5
        var samples = new[]
        {
            new SampleRow(T0, Ch1.Key, 1.0),
            new SampleRow(T1, Ch1.Key, 2.0),
            new SampleRow(T2, Ch1.Key, 3.0),
            new SampleRow(T2 + TimeSpan.TicksPerSecond, Ch1.Key, 4.0),
        };
        var source = new InMemorySampleSource([Ch1], samples);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true, AverageWindow = 2 });

        var row1Parts = lines[1].Split(',');
        var row2Parts = lines[2].Split(',');
        Assert.Equal("1.5", row1Parts[1]);
        Assert.Equal("3.5", row2Parts[1]);
    }

    [Fact]
    public async Task Export_AverageWindow_MultipleChannels_AveragedPerChannel()
    {
        // Window=2: timestamp T0 has ch1=10, timestamp T1 has ch2=20 → one averaged row
        var samples = new[]
        {
            new SampleRow(T0, Ch1.Key, 10.0),
            new SampleRow(T1, Ch2.Key, 20.0),
        };
        var source = new InMemorySampleSource([Ch1, Ch2], samples);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true, AverageWindow = 2 });

        Assert.Equal(2, lines.Length); // header + 1 averaged row
        var parts = lines[1].Split(',');
        Assert.Equal("10", parts[1]); // ch1: one sample, avg = 10
        Assert.Equal("20", parts[2]); // ch2: one sample, avg = 20
    }

    [Fact]
    public async Task Export_AverageWindow_ChannelWithNoSamplesInWindow_EmptyCell()
    {
        // Window=2: both samples are Ch1 only — Ch2 stays empty
        var samples = new[]
        {
            new SampleRow(T0, Ch1.Key, 5.0),
            new SampleRow(T1, Ch1.Key, 7.0),
        };
        var source = new InMemorySampleSource([Ch1, Ch2], samples);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true, AverageWindow = 2 });

        var parts = lines[1].Split(',');
        Assert.Equal(3, parts.Length);
        Assert.Equal(string.Empty, parts[2]); // Ch2 has no samples in window
    }

    // #1290: one NaN used to turn the whole window's average into NaN.
    [Theory]
    [InlineData(double.NaN, 4.0, 8.0, "6")]
    [InlineData(4.0, double.NaN, 8.0, "6")]
    [InlineData(4.0, 8.0, double.NaN, "6")]
    [InlineData(double.NaN, double.NaN, 8.0, "8")]
    [InlineData(double.NaN, double.NaN, double.NaN, "")]
    public async Task Export_AverageWindow_LeavesNaNOutOfTheAverage(double a, double b, double c, string expected)
    {
        var samples = new[]
        {
            new SampleRow(T0, Ch1.Key, a), new SampleRow(T0, Ch2.Key, 1.0),
            new SampleRow(T1, Ch1.Key, b), new SampleRow(T1, Ch2.Key, 2.0),
            new SampleRow(T2, Ch1.Key, c), new SampleRow(T2, Ch2.Key, 3.0),
        };
        var source = new InMemorySampleSource([Ch1, Ch2], samples);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true, AverageWindow = 3 });

        Assert.Equal(2, lines.Length); // a NaN still counts as a timestamp of the window
        var parts = lines[1].Split(',');
        Assert.Equal(expected, parts[1]);
        Assert.Equal("2", parts[2]);
    }

    [Fact]
    public async Task Export_AllSamples_StillWritesNaN()
    {
        var source = new InMemorySampleSource(
            [Ch1], [new SampleRow(T0, Ch1.Key, double.NaN), new SampleRow(T1, Ch1.Key, 4.0)]);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.Equal("NaN", lines[1].Split(',')[1]);
        Assert.Equal("4", lines[2].Split(',')[1]);
    }

    [Fact]
    public async Task Export_AverageWindow_FlushesPartialFinalWindow()
    {
        // 5 samples, window=2 → 2 complete windows + 1 trailing sample that must still appear.
        var samples = new[]
        {
            new SampleRow(T0, Ch1.Key, 2.0),
            new SampleRow(T1, Ch1.Key, 4.0),
            new SampleRow(T2, Ch1.Key, 6.0),
            new SampleRow(T2 + TimeSpan.TicksPerSecond, Ch1.Key, 8.0),
            new SampleRow(T2 + 2 * TimeSpan.TicksPerSecond, Ch1.Key, 10.0),
        };
        var source = new InMemorySampleSource([Ch1], samples);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true, AverageWindow = 2 });

        Assert.Equal(4, lines.Length); // header + 2 full windows + 1 partial
        Assert.Equal("3", lines[1].Split(',')[1]);  // (2+4)/2
        Assert.Equal("7", lines[2].Split(',')[1]);  // (6+8)/2
        Assert.Equal("10", lines[3].Split(',')[1]); // partial window holds only the 5th sample
    }

    [Fact]
    public async Task Export_AverageWindow_RelativeTime_UsesLastSampleTickInWindow()
    {
        // Two samples separated by 500ms — last tick should determine relative time
        var t500ms = T0 + TimeSpan.TicksPerSecond / 2;
        var samples = new[]
        {
            new SampleRow(T0, Ch1.Key, 1.0),
            new SampleRow(t500ms, Ch1.Key, 2.0),
        };
        var source = new InMemorySampleSource([Ch1], samples);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true, AverageWindow = 2 });

        Assert.StartsWith("0.5000000,", lines[1]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(13)]
    public async Task Export_AverageWindow_SixChannels_WritesOneRowPerNTimestamps(int window)
    {
        // Six channels sampled together at 12 timestamps, as one device frame gives them. N counts
        // timestamps: each averaged row is the mean of N rows of the all-samples export, with no
        // empty cell, whatever the channel count (daqifi-app#997: N counted samples of all channels).
        const int rowCount = 12;
        var channels = Enumerable.Range(0, 6)
            .Select(c => new ChannelDescriptor("DevA", "SN001", $"AI{c}", ChannelType.Analog))
            .ToList();
        static double Value(int row, int channel) => row * 10.0 + channel;
        var samples = Enumerable.Range(0, rowCount)
            .SelectMany(r => channels.Select((ch, c) =>
                new SampleRow(T0 + r * 10 * TimeSpan.TicksPerMillisecond, ch.Key, Value(r, c))))
            .ToList();
        var source = new InMemorySampleSource(channels, samples);
        var options = new CsvExportOptions { TimeZone = TimeZoneInfo.Utc };
        var (allLines, _) = await ExportToLinesAsync(source, options);

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { TimeZone = TimeZoneInfo.Utc, AverageWindow = window });

        var expectedRows = (rowCount + window - 1) / window;
        Assert.Equal(1 + expectedRows, lines.Length);
        for (var k = 0; k < expectedRows; k++)
        {
            var first = k * window;
            var last = Math.Min(rowCount, first + window) - 1;
            var parts = lines[1 + k].Split(',');
            Assert.Equal(1 + channels.Count, parts.Length);

            // The time of the last timestamp in the window, as the all-samples export writes it.
            Assert.Equal(allLines[1 + last].Split(',')[0], parts[0]);
            for (var c = 0; c < channels.Count; c++)
            {
                var mean = Enumerable.Range(first, last - first + 1).Average(r => Value(r, c));
                Assert.Equal(mean.ToString("G", CultureInfo.InvariantCulture), parts[1 + c]);
            }
        }
    }

    [Fact]
    public async Task Export_AverageWindow_NeverSplitsATimestamp()
    {
        // Ch2 has a sample only at T1. With N=2 the first window is T0 and T1 (Ch1 averaged, Ch2's
        // one sample), and the partial last window is T2 alone (Ch2 empty). A window of two SAMPLES
        // closed after Ch1@T1 and wrote Ch2@T1 in a second row with T2.
        var samples = new[]
        {
            new SampleRow(T0, Ch1.Key, 1.0),
            new SampleRow(T1, Ch1.Key, 3.0),
            new SampleRow(T1, Ch2.Key, 20.0),
            new SampleRow(T2, Ch1.Key, 5.0),
        };
        var source = new InMemorySampleSource([Ch1, Ch2], samples);
        var (allLines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true, AverageWindow = 2 });

        Assert.Equal(3, lines.Length);
        Assert.Equal([allLines[2].Split(',')[0], "2", "20"], lines[1].Split(','));
        Assert.Equal([allLines[3].Split(',')[0], "5", ""], lines[2].Split(','));
    }

    // ── Progress reporting ───────────────────────────────────────────────────

    [Fact]
    public async Task Export_ReportsProgressAt100OnCompletion()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.0)]);
        var report = new ListProgress<int>();

        await new CsvExporter().ExportAsync(source, new StringWriter(), new CsvExportOptions(), report);

        Assert.Contains(100, report.Reports);
    }

    [Theory]
    [InlineData(10_000L, new[] { 50, 99, 100 })]
    // A count past int.MaxValue is a real total, not an overflow. The second 0 is not reported
    // again: only a larger percentage is (#1213).
    [InlineData(5_000_000_000L, new[] { 0, 100 })]
    // No total, no percentage: only completion is reported.
    [InlineData(null, new[] { 100 })]
    [InlineData(0L, new[] { 100 })]
    public async Task Export_ProgressFollowsTheStatedCount(long? count, int[] expected)
    {
        var source = new CountedSource(count);
        var report = new ListProgress<int>();

        await new CsvExporter().ExportAsync(
            source, new StringWriter(), new CsvExportOptions { AverageWindow = 5_000 }, report);

        Assert.Equal(expected, report.Reports);
    }

    private sealed class CountedSource(long? count) : ISampleSource
    {
        public IReadOnlyList<ChannelDescriptor> Channels => [Ch1];

        public string? ValueUnit => null;

        public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(count);

        public async IAsyncEnumerable<SampleRow> StreamSamplesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            for (var i = 0; i < 10_000; i++)
            {
                yield return new SampleRow(T0 + i, Ch1.Key, 1.0);
            }
        }
    }

    // ── #1213 progress after a short timestamp row ───────────────────────────

    // A short row of a size that the old exact-multiple test could not recover from: after it,
    // the count is short + k * channels, and no k makes that a multiple of 5,000.
    [Theory]
    [InlineData(2, 1)]
    [InlineData(4, 3)]
    [InlineData(8, 5)]
    [InlineData(16, 11)]
    // All rows full: the case that already worked must keep working.
    [InlineData(2, null)]
    [InlineData(4, null)]
    [InlineData(8, null)]
    [InlineData(16, null)]
    public async Task Export_AllSamples_ProgressKeepsMovingAfterAShortRow(int channels, int? shortRow)
    {
        var source = new RowSource(channels, shortRow);
        var report = new ListProgress<int>();

        await new CsvExporter().ExportAsync(source, new StringWriter(), new CsvExportOptions(), report);

        AssertSteadyProgress(report.Reports, source.SampleCount);
    }

    [Theory]
    [InlineData(16, 11)]
    [InlineData(16, null)]
    public async Task Export_Averaged_ProgressKeepsMovingAfterAShortRow(int channels, int? shortRow)
    {
        var source = new RowSource(channels, shortRow);
        var report = new ListProgress<int>();

        await new CsvExporter().ExportAsync(
            source, new StringWriter(), new CsvExportOptions { AverageWindow = 10 }, report);

        AssertSteadyProgress(report.Reports, source.SampleCount);
    }

    private static void AssertSteadyProgress(List<int> reports, long sampleCount)
    {
        Assert.Equal(100, reports[^1]);
        var during = reports.Take(reports.Count - 1).ToList();

        // Rises through the export, not frozen at its first value until the final 100.
        Assert.True(during.Distinct().Count() >= 10, $"Progress values: {string.Join(", ", during)}");
        Assert.True(during.Max() >= 90, $"Progress values: {string.Join(", ", during)}");
        Assert.Equal(during.OrderBy(v => v), during);

        // At most once per 5,000 samples, and each report a larger percentage than the last.
        Assert.True(during.Count <= sampleCount / 5_000, $"{during.Count} reports for {sampleCount} samples");
        Assert.Equal(during.Distinct().Count(), during.Count);
    }

    /// <summary>
    /// 200,000 samples or close to it, one row of <c>channels</c> samples per timestamp, except the
    /// second timestamp, which holds only <c>shortRow</c> samples when that is given (a frame that
    /// lost channels at a stream gap).
    /// </summary>
    private sealed class RowSource(int channels, int? shortRow) : ISampleSource
    {
        private const int Rows = 200_000;

        private readonly ChannelDescriptor[] _channels = Enumerable.Range(0, channels)
            .Select(i => new ChannelDescriptor("DevA", "SN001", $"Channel{i}", ChannelType.Analog))
            .ToArray();

        private int RowCount => Rows / channels;

        public long SampleCount => (long)RowCount * channels - (shortRow is { } s ? channels - s : 0);

        public IReadOnlyList<ChannelDescriptor> Channels => _channels;

        public string? ValueUnit => null;

        public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<long?>(SampleCount);

        public async IAsyncEnumerable<SampleRow> StreamSamplesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            for (var row = 0; row < RowCount; row++)
            {
                var width = row == 1 && shortRow is { } s ? s : channels;
                for (var c = 0; c < width; c++)
                    yield return new SampleRow(T0 + row, _channels[c].Key, c);
            }
        }
    }

    [Fact]
    public async Task Export_Averaged_ReportsProgressAt100OnCompletion()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.0), new SampleRow(T1, Ch1.Key, 2.0)]);
        var report = new ListProgress<int>();

        await new CsvExporter().ExportAsync(
            source, new StringWriter(), new CsvExportOptions { AverageWindow = 2 }, report);

        Assert.Contains(100, report.Reports);
    }

    // ── AverageWindow validation ─────────────────────────────────────────────

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-100)]
    public async Task Export_AverageWindowZeroOrNegative_ThrowsArgumentOutOfRange(int window)
    {
        var source = new InMemorySampleSource([Ch1], [new SampleRow(T0, Ch1.Key, 1.0)]);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new CsvExporter().ExportAsync(source, new StringWriter(),
                new CsvExportOptions { AverageWindow = window }));
    }

    // ── Cancellation ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_CancelledBeforeStart_DoesNotWriteHeader()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 1.0)]);
        var writer = new StringWriter();

        var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new CsvExporter().ExportAsync(source, writer, new CsvExportOptions(), cancellationToken: cts.Token));

        Assert.Equal(string.Empty, writer.ToString());
    }

    [Fact]
    public async Task Export_DigitalChannel_IncludedInHeader()
    {
        var source = new InMemorySampleSource(
            [Ch1, ChDig],
            [new SampleRow(T0, Ch1.Key, 1.0), new SampleRow(T0, ChDig.Key, 1.0)]);

        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });

        Assert.Contains(ChDig.Key, header);
    }

    // ── #191 progress finalization on no-op export ───────────────────────────

    [Fact]
    public async Task Export_NoChannels_StillReports100ProgressOnCompletion()
    {
        var source = new InMemorySampleSource([], []);
        var report = new ListProgress<int>();
        var sw = new StringWriter();

        await new CsvExporter().ExportAsync(source, sw, new CsvExportOptions(), report);

        Assert.Contains(100, report.Reports);
    }

    private sealed class ListProgress<T> : IProgress<T>
    {
        public List<T> Reports { get; } = new();
        public void Report(T value) => Reports.Add(value);
    }

    // ── #193 CSV header escaping ─────────────────────────────────────────────

    [Fact]
    public async Task Export_ChannelNameContainingDelimiter_QuotesHeaderField()
    {
        var ch = new ChannelDescriptor("DevA", "SN001", "name,with,commas", ChannelType.Analog);
        var source = new InMemorySampleSource([ch], [new SampleRow(T0, ch.Key, 1.0)]);
        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());
        Assert.Contains("\"DevA:SN001:name,with,commas\"", header);
    }

    [Fact]
    public async Task Export_ChannelNameContainingQuote_DoublesAndQuotesField()
    {
        var ch = new ChannelDescriptor("DevA", "SN001", "name\"with\"quote", ChannelType.Analog);
        var source = new InMemorySampleSource([ch], [new SampleRow(T0, ch.Key, 1.0)]);
        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());
        Assert.Contains("\"DevA:SN001:name\"\"with\"\"quote\"", header);
    }

    [Fact]
    public async Task Export_DeviceNameStartingWithFormulaChar_GetsLeadingApostrophe()
    {
        // Channel keys starting with =/+/-/@ would be evaluated as
        // formulas by Excel/LibreOffice/Sheets. The mitigation prefixes
        // a literal ' to force text mode.
        var ch = new ChannelDescriptor("=DevA", "SN001", "Channel1", ChannelType.Analog);
        var source = new InMemorySampleSource([ch], [new SampleRow(T0, ch.Key, 1.0)]);
        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());
        Assert.Contains("'=DevA:SN001:Channel1", header);
    }

    [Fact]
    public async Task Export_WhitespacePrefixedFormulaChar_StillNeutralized()
    {
        // " =SUM(A1)" — leading whitespace bypasses a naive value[0]
        // check but spreadsheets still interpret it as a formula.
        var ch = new ChannelDescriptor(" =DevA", "SN001", "Channel1", ChannelType.Analog);
        var source = new InMemorySampleSource([ch], [new SampleRow(T0, ch.Key, 1.0)]);
        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());
        Assert.Contains("' =DevA:SN001:Channel1", header);
    }

    [Theory]
    [InlineData("\u00A0")] // NBSP
    [InlineData("\u2003")] // EM SPACE
    public async Task Export_UnicodeWhitespacePrefixedFormulaChar_StillNeutralized(string whitespace)
    {
        // Trim-based formula-injection mitigations that only strip ' '
        // and '\t' miss CSV PoCs that prepend NBSP / EM SPACE / line
        // separator before '='. char.IsWhiteSpace covers the full
        // Unicode whitespace set so the leading apostrophe still lands.
        var deviceName = whitespace + "=DevA";
        var ch = new ChannelDescriptor(deviceName, "SN001", "Channel1", ChannelType.Analog);
        var source = new InMemorySampleSource([ch], [new SampleRow(T0, ch.Key, 1.0)]);
        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());
        Assert.Contains("'" + deviceName + ":SN001:Channel1", header);
    }

    [Fact]
    public async Task Export_LeadingTrailingWhitespaceInDeviceName_QuotesField()
    {
        // Excel, Google Sheets, and pandas trim unquoted leading/trailing
        // whitespace in CSV fields; quoting preserves the exact value
        // through round-trip parsing.
        var deviceName = "  DevA  ";
        var ch = new ChannelDescriptor(deviceName, "SN001", "Channel1", ChannelType.Analog);
        var source = new InMemorySampleSource([ch], [new SampleRow(T0, ch.Key, 1.0)]);
        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());
        Assert.Contains("\"  DevA  :SN001:Channel1\"", header);
    }

    // ── #193 data-row escaping (timestamps + values) ─────────────────────────

    [Fact]
    public async Task Export_ColonDelimiter_QuotesIsoTimestamp()
    {
        // ISO 8601 absolute timestamps inherently contain ':'. With ':'
        // chosen as the delimiter, the timestamp field must be RFC 4180
        // quoted so it stays a single CSV field.
        var source = new InMemorySampleSource([Ch1], [new SampleRow(T0, Ch1.Key, 1.0)]);
        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { Delimiter = ':' });
        // Body row: "2024-...":1
        Assert.StartsWith("\"", lines[1]);
        Assert.Contains("\":", lines[1]);
    }

    [Fact]
    public async Task Export_DotDelimiter_QuotesRelativeTimestampAndValue()
    {
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, 0.5), new SampleRow(T0 + TimeSpan.TicksPerSecond, Ch1.Key, 1.5)]);
        var (lines, _) = await ExportToLinesAsync(
            source, new CsvExportOptions { Delimiter = '.', UseRelativeTime = true });
        // Both relative timestamps and float values contain '.' so both
        // get quoted under the '.' delimiter.
        Assert.Equal("\"0.0000000\".\"0.5\"", lines[1]);
        Assert.Equal("\"1.0000000\".\"1.5\"", lines[2]);
    }

    [Fact]
    public async Task Export_NegativeValue_NotApostrophePrefixed()
    {
        // Regression: data fields use formulaSafe=false so negative
        // numbers (whose leading '-' is a sign, not a formula char)
        // aren't clobbered into "'-1.5".
        var source = new InMemorySampleSource(
            [Ch1],
            [new SampleRow(T0, Ch1.Key, -1.5)]);
        var (lines, _) = await ExportToLinesAsync(source, new CsvExportOptions { UseRelativeTime = true });
        Assert.Equal("0.0000000,-1.5", lines[1]);
    }

    // ── #193 delimiter validation ────────────────────────────────────────────

    [Theory]
    [InlineData('\n')]
    [InlineData('\r')]
    [InlineData('"')]
    public async Task Export_InvalidDelimiter_ThrowsArgumentException(char bad)
    {
        var source = new InMemorySampleSource([Ch1], [new SampleRow(T0, Ch1.Key, 1.0)]);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await ExportToLinesAsync(source, new CsvExportOptions { Delimiter = bad }));
    }

    // ── #675 natural channel ordering ────────────────────────────────────────

    [Fact]
    public async Task Export_TwelveChannelsInDescriptorOrder_WritesColumnsInNaturalOrder()
    {
        // The bug needs a two-digit channel index to appear at all, so the existing suites — all
        // of which use one or two channels — could not have caught it. A 12-channel board exported
        // its columns as AI0, AI1, AI10, AI11, AI2, …, silently misaligning every reading from the
        // third column on while each value stayed individually correct.
        var channels = Enumerable.Range(0, 12)
            .Select(i => new ChannelDescriptor("Nq1", "SN001", $"AI{i}", ChannelType.Analog))
            .ToList();

        var source = new InMemorySampleSource(
            channels.OrderBy(c => c, ChannelDescriptorComparer.Default),
            channels.Select((c, i) => new SampleRow(T0, c.Key, i)));

        var (lines, header) = await ExportToLinesAsync(source, new CsvExportOptions { TimeZone = TimeZoneInfo.Utc });

        Assert.Equal(
            "Time," + string.Join(",", channels.Select(c => c.Key)),
            header);

        // And the values line up with the header they were written under.
        Assert.Equal(
            "2024-01-01T00:00:00.0000000+00:00," + string.Join(",", Enumerable.Range(0, 12)),
            lines[1]);
    }

    [Fact]
    public async Task Export_ChannelsSortedLexicographically_ShowsTheColumnOrderThisIssueIsAbout()
    {
        // Pins the old behaviour as the thing the comparer fixes: the exporter writes whatever
        // order the source hands it, so ordering the source lexicographically still misplaces
        // AI10 and AI11 — the fix has to live in the source, not in CsvExporter.
        var channels = Enumerable.Range(0, 12)
            .Select(i => new ChannelDescriptor("Nq1", "SN001", $"AI{i}", ChannelType.Analog))
            .OrderBy(c => c.ChannelName, StringComparer.Ordinal)
            .ToList();

        var source = new InMemorySampleSource(channels, [new SampleRow(T0, channels[0].Key, 1.0)]);

        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());

        Assert.Equal(
            "Time,Nq1:SN001:AI0,Nq1:SN001:AI1,Nq1:SN001:AI10,Nq1:SN001:AI11,Nq1:SN001:AI2,"
            + "Nq1:SN001:AI3,Nq1:SN001:AI4,Nq1:SN001:AI5,Nq1:SN001:AI6,Nq1:SN001:AI7,"
            + "Nq1:SN001:AI8,Nq1:SN001:AI9",
            header);
    }

    [Fact]
    public async Task Export_NineChannels_IsUnaffectedByTheOrderingChange()
    {
        // Backward compatibility: with a single digit, lexicographic and natural order are
        // identical, so no existing export's bytes move.
        var channels = Enumerable.Range(0, 9)
            .Select(i => new ChannelDescriptor("Nq1", "SN001", $"AI{i}", ChannelType.Analog))
            .ToList();

        var lexicographic = channels.OrderBy(c => c.ChannelName, StringComparer.Ordinal).ToList();
        var natural = channels.OrderBy(c => c, ChannelDescriptorComparer.Default).ToList();

        Assert.Equal(lexicographic, natural);

        var source = new InMemorySampleSource(natural, [new SampleRow(T0, channels[0].Key, 1.0)]);
        var (_, header) = await ExportToLinesAsync(source, new CsvExportOptions());

        Assert.Equal("Time," + string.Join(",", channels.Select(c => c.Key)), header);
    }

    /// <summary>
    /// The exporter keeps the texts of numbers for the next time. This has more different numbers than it
    /// keeps, some that come again, and pairs that differ only in the sign or the last bit.
    /// </summary>
    [Theory]
    [InlineData(',')]
    [InlineData('.')]
    [InlineData('-')]
    public async Task ExportAsync_WithManyRepeatedNumbers_WritesEachAsItIs(char delimiter)
    {
        var random = new Random(1);
        double[] close = [0.0, -0.0, 1.0, Math.BitIncrement(1.0), double.NaN, double.PositiveInfinity, double.Epsilon, -double.MaxValue];
        var values = Enumerable.Range(0, 100_000)
            .Select(i => (i % 4) switch
            {
                0 => close[random.Next(close.Length)],
                1 => random.Next(4_096) / 4_095.0 * 5.0,
                _ => random.NextDouble() - 0.5,
            })
            .ToArray();
        var channel = new ChannelDescriptor("Device", "SN", "AI0", ChannelType.Analog);
        var source = new InMemorySampleSource([channel], values.Select((value, i) => new SampleRow(i + 1L, channel.Key, value)));
        using var writer = new StringWriter();

        await new CsvExporter().ExportAsync(source, writer, new CsvExportOptions { Delimiter = delimiter, UseRelativeTime = true });

        var fields = writer.ToString().Split(Environment.NewLine).Skip(1).Take(values.Length)
            .Select(line => line[(line.IndexOf(delimiter, line.StartsWith('"') ? line.IndexOf('"', 1) : 0) + 1)..]);
        Assert.Equal(
            values.Select(value => value.ToString("G", CultureInfo.InvariantCulture))
                .Select(text => text.Contains(delimiter) ? $"\"{text}\"" : text),
            fields);
    }
}
