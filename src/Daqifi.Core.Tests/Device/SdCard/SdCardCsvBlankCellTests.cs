using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// A blank cell in an SD CSV row costs only the reading it stands for (issues #1252 and #1208).
/// </summary>
/// <remarks>
/// The rows are the shapes <c>csv_encoder.c</c> writes: both cells blank for a channel with no
/// sample, the value alone blank for a non-finite reading, and the digital pair blank when there is
/// no digital sample. One blank analog cell used to drop the whole row.
/// </remarks>
public sealed class SdCardCsvBlankCellTests
{
    private const uint TickRate = 1000u;
    private const string TwoChannelHeader = "ain1_ts,ain1_val,ain5_ts,ain5_val,dio_ts,dio_val";
    private static readonly DateTime Start = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("1000,1.5,,,1000,7", new[] { 1 }, new[] { 1.5 })]
    [InlineData(",,1000,2.5,1000,7", new[] { 5 }, new[] { 2.5 })]
    [InlineData("1000,1.5,1000,,1000,7", new[] { 1, 5 }, new[] { 1.5, double.NaN })]
    [InlineData("1000,,1000,2.5,1000,7", new[] { 1, 5 }, new[] { double.NaN, 2.5 })]
    [InlineData(",,1000,,1000,7", new[] { 5 }, new[] { double.NaN })]
    [InlineData(",,,,1000,7", new int[0], new double[0])]
    public async Task BlankAnalogCells_CostOnlyTheirOwnReading(string row, int[] channels, double[] values)
    {
        var (samples, progress) = await ParseAsync(Log(TwoChannelHeader, row));

        var sample = Assert.Single(samples);
        Assert.Equal(channels, sample.AnalogChannelNumbers);
        Assert.Equal(values, sample.AnalogValues);
        Assert.Equal(channels.Select(_ => 1000u), sample.AnalogTimestamps);
        Assert.True(sample.HasDigitalData);
        Assert.Equal(7u, sample.DigitalData);
        Assert.Equal(0, progress.RowsSkipped);
        Assert.False(progress.TruncatedFinalRow);
    }

    [Theory]
    [InlineData(",,,,,")]              // nothing at all
    [InlineData(",,,,1000,")]          // a digital time with no digital value
    [InlineData(",,,,,7")]             // a digital value with no time
    [InlineData(",1.5,1000,2.5,1000,7")] // an analog value with no time, which firmware never writes
    public async Task RowWithNoReadingOrADamagedPair_IsSkippedAndCounted(string row)
    {
        var (samples, progress) = await ParseAsync(Log(TwoChannelHeader, "500,1,500,2,500,3", row, "1500,1,1500,2,1500,3"));

        Assert.Equal(new[] { Start, Start.AddSeconds(1) }, samples.Select(s => s.Timestamp));
        Assert.Equal(1, progress.RowsSkipped);
    }

    [Fact]
    public async Task RawCodesAfterABlankChannel_AreScaledWithTheirOwnCalibration()
    {
        var options = new SdCardParseOptions
        {
            SessionStartTime = Start,
            ConfigurationOverride = new SdCardDeviceConfiguration
            {
                AnalogPortCount = 6,
                DigitalPortCount = 16,
                TimestampFrequencyHz = TickRate,
                DeviceSerialNumber = null,
                DevicePartNumber = null,
                FirmwareVersion = null,
                CalibrationValues = Enumerable.Range(0, 6).Select(i => (i + 1.0, 0.0)).ToArray(),
                FullScaleCount = 1000,
                PortRange = Enumerable.Repeat(1.0, 6).ToArray(),
                InternalScaleM = Enumerable.Repeat(1.0, 6).ToArray()
            }
        };

        var (samples, _) = await ParseAsync(Log(TwoChannelHeader, ",,1000,500,1000,7"), options);

        // AI5 has slope 6. AI1, which the first position belongs to, has slope 2.
        Assert.Equal(3.0, Assert.Single(Assert.Single(samples).AnalogValues), 9);
    }

    [Fact]
    public async Task LogWithNoColumnHeader_NamesTheChannelsThatAreThereByPosition()
    {
        var (samples, _) = await ParseAsync("1000,1.5,1000,2.5\n,,2000,2.6\n");

        Assert.Null(samples[0].AnalogChannelNumbers);
        Assert.Equal(new[] { 1 }, samples[1].AnalogChannelNumbers);
        Assert.Equal(new[] { 2.6 }, samples[1].AnalogValues);
    }

    [Fact]
    public async Task DigitalOnlyRow_OlderThanTheRowBeforeIt_DoesNotMoveTheRestOfTheLog()
    {
        // The analog samples of the ticks at 4000 and 5000 were dropped. Firmware pairs the queues by
        // position, so the digital samples of 5000 and 6000 are left over when the analog queue is
        // empty. The last one was read late, after the analog tick at 7000. A step back read as a
        // wraparound of the counter moved every later row by 2^32 ticks.
        var (samples, _) = await ParseAsync(Log(
            "ain0_ts,ain0_val,dio_ts,dio_val",
            "3000,1.5,3001,1",
            "6000,1.6,4001,2",
            ",,5001,3",
            ",,7002,4",
            "7000,1.7,,",
            "8000,1.8,8001,5"));

        Assert.Equal(
            new[] { 0.0, 3.0, 2.001, 4.002, 4.0, 5.0 },
            samples.Select(s => (s.Timestamp - Start).TotalSeconds));
    }

    [Fact]
    public async Task CounterWraparound_AtADigitalOnlyRow_IsStillElapsedTime()
    {
        var (samples, _) = await ParseAsync(Log(
            "ain0_ts,ain0_val,dio_ts,dio_val",
            "4294966796,1.5,4294966797,1",
            ",,500,2",
            "1500,1.6,1501,3"));

        Assert.Equal(new[] { 0.0, 1.0, 2.0 }, samples.Select(s => (s.Timestamp - Start).TotalSeconds));
    }

    [Fact]
    public async Task Export_PutsEveryValueInItsOwnColumn()
    {
        await using var stream = new MemoryStream(Encoding.ASCII.GetBytes(Log(
            TwoChannelHeader,
            "1000,1.5,1000,2.5,1000,1",
            "2000,1.6,,,2000,2",
            ",,3000,2.7,3000,3",
            "4000,,4000,2.8,4000,4",
            ",,,,5000,5")));
        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv", new SdCardParseOptions { SessionStartTime = Start });
        await using var writer = new StringWriter();
        var source = session.AsSampleSource();

        await new CsvExporter().ExportAsync(source, writer, new CsvExportOptions { UseRelativeTime = true });

        var lines = writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Matches(":AI1 .*:AI5 .*:DIO", lines[0]);
        Assert.Equal(
            new[]
            {
                "0.0000000,1.5,2.5,1",
                "1.0000000,1.6,,2",
                "2.0000000,,2.7,3",
                "3.0000000,NaN,2.8,4",
                "4.0000000,,,5"
            },
            lines.Skip(1));
        Assert.Equal(0, source.UnmappedAnalogValueCount);
        Assert.Equal(0, source.DroppedAnalogColumns);
    }

    // A row with no finite value says nothing about the unit. An app that takes the unit of a log
    // from its first entry refused every later row when such a row was always called raw codes.
    [Theory]
    [InlineData("1000,,1000,,1000,1")]     // 3.9.0 and newer
    [InlineData("1000,nan,1000,inf,1000,1")] // 3.8.0 and older
    [InlineData(",,1000,,1000,1")]
    [InlineData(",,,,1000,1")]
    public async Task LeadingRowsWithNoFiniteValue_HaveTheUnitOfTheFirstRowThatHasOne(string leading)
    {
        string[] volts = [leading, leading, "3000,1.5,3000,2.5,3000,2"];
        string[] whole = [leading, leading, "3000,1500,3000,2500,3000,2"];

        Assert.Equal(Enumerable.Repeat(SdCardAnalogValueUnit.Volts, 3), await UnitsAsync(volts));
        Assert.Equal(Enumerable.Repeat(SdCardAnalogValueUnit.RawAdcCodes, 3), await UnitsAsync(whole));
        Assert.Equal(
            Enumerable.Repeat(SdCardAnalogValueUnit.Millivolts, 3),
            await UnitsAsync(whole, new SdCardParseOptions { IntegerValueUnits = SdCardIntegerValueUnits.Millivolts }));
    }

    [Fact]
    public async Task LeadingRowsWithNoFiniteValue_AreKeptWithTheirTimesDigitalStateAndProgress()
    {
        var (samples, progress) = await ParseAsync(Log(
            TwoChannelHeader, "1000,,1000,,1000,7", "2000,,,,2000,8", "3000,1.5,3000,2.5,3000,9"));

        Assert.Equal(new[] { 0.0, 1.0, 2.0 }, samples.Select(s => (s.Timestamp - Start).TotalSeconds));
        Assert.Equal(new uint[] { 7, 8, 9 }, samples.Select(s => s.DigitalData));
        Assert.Equal(new[] { double.NaN, double.NaN }, samples[0].AnalogValues);
        Assert.Equal(new[] { 1 }, samples[1].AnalogChannelNumbers);
        Assert.Equal(3, progress.MessagesRead);
        Assert.Equal(0, progress.RowsSkipped);
        Assert.Equal(progress.TotalBytes, progress.BytesRead);
    }

    [Fact]
    public async Task LaterRowsWithNoFiniteValue_HaveTheUnitOfTheRowBeforeThem()
    {
        var units = await UnitsAsync(["1000,1.5,1000,2.5,1000,1", "2000,,2000,,2000,1", ",,,,3000,1"]);

        Assert.Equal(Enumerable.Repeat(SdCardAnalogValueUnit.Volts, 3), units);
    }

    [Fact]
    public async Task LogWithNoFiniteValueAtAll_HasTheUnitOfWholeNumbers()
    {
        string[] rows = ["1000,,1000,,1000,1", "2000,,2000,,2000,1"];

        Assert.Equal(Enumerable.Repeat(SdCardAnalogValueUnit.RawAdcCodes, 2), await UnitsAsync(rows));
        Assert.Equal(
            Enumerable.Repeat(SdCardAnalogValueUnit.Millivolts, 2),
            await UnitsAsync(rows, new SdCardParseOptions { IntegerValueUnits = SdCardIntegerValueUnits.Millivolts }));
    }

    // The .bin parser's scan limit is 512 messages. It does not apply here: a wrong unit or width at
    // the start would cost an importer the rest of the log.
    [Theory]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(513)]
    [InlineData(5000)]
    public async Task ManyLeadingRowsWithNoFiniteValue_StillHaveTheUnitAndWidthOfTheLog(int count)
    {
        foreach (var leading in new[] { "{0},,{0},,{0},1", ",,,,{0},1" })
        {
            string[] lead = [.. Enumerable.Range(1, count).Select(i => string.Format(CultureInfo.InvariantCulture, leading, i))];

            // The first row with a value holds one channel only.
            await CheckAsync([.. lead, ",,6000,2.5,,", "7000,1.5,7000,2.5,,"], SdCardAnalogValueUnit.Volts, forwardOnly: false);
            await CheckAsync([.. lead, ",,6000,2.5,,", "7000,1.5,7000,2.5,,"], SdCardAnalogValueUnit.Volts, forwardOnly: true);
            await CheckAsync([.. lead, ",,6000,25,,", "7000,15,7000,25,,"], SdCardAnalogValueUnit.RawAdcCodes, forwardOnly: false);
        }

        async Task CheckAsync(string[] rows, SdCardAnalogValueUnit unit, bool forwardOnly)
        {
            await using var stream = new HighWaterStream(Encoding.ASCII.GetBytes(Log(TwoChannelHeader, rows)), !forwardOnly);
            var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv");
            var units = new List<SdCardAnalogValueUnit>();
            await foreach (var entry in session.Samples)
            {
                units.Add(entry.SourceAnalogValueUnit);
            }

            Assert.Equal(Enumerable.Repeat(unit, count + 2), units);
            Assert.Equal(2, session.ObservedAnalogValueCount);
        }
    }

    [Fact]
    public async Task OpeningANormalLog_ReadsNoFurtherThanItsFirstRow()
    {
        // Far longer than one read buffer, so reading on would show.
        var text = Log(TwoChannelHeader, [.. Enumerable.Repeat("1000,1.5,1000,2.5,1000,1", 40_000)]);
        await using var stream = new HighWaterStream(Encoding.ASCII.GetBytes(text));

        await new SdCardCsvFileParser().ParseAsync(stream, "log.csv");

        Assert.InRange(stream.HighWater, 1, stream.Length / 4);
    }

    [Fact]
    public async Task LogThatStatesItsUnit_IsNotReadOnForIt()
    {
        var text = "# Units: V\n" + Log(TwoChannelHeader, [.. Enumerable.Repeat("1000,,,,1000,1", 40_000)]);
        await using var stream = new HighWaterStream(Encoding.ASCII.GetBytes(text));

        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv");

        Assert.InRange(stream.HighWater, 1, stream.Length / 4);
        Assert.Equal(2, session.ObservedAnalogValueCount);
        await foreach (var entry in session.Samples)
        {
            Assert.Equal(SdCardAnalogValueUnit.Volts, entry.SourceAnalogValueUnit);
            break;
        }
    }

    [Fact]
    public async Task ReadingOnForTheUnit_CanBeCancelled()
    {
        using var cts = new CancellationTokenSource();
        var text = Log(TwoChannelHeader, [.. Enumerable.Repeat("1000,,1000,,1000,1", 40_000)]);
        await using var stream = new HighWaterStream(Encoding.ASCII.GetBytes(text)) { OnRead = cts.Cancel };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new SdCardCsvFileParser().ParseAsync(stream, "log.csv", ct: cts.Token));

        Assert.InRange(stream.HighWater, 1, stream.Length / 4);
    }

    [Fact]
    public async Task LeadingInfinity_InAVoltsLog_IsNotRunThroughTheCalibration()
    {
        // A negative slope would turn it into the other infinity.
        var options = new SdCardParseOptions
        {
            SessionStartTime = Start,
            ConfigurationOverride = new SdCardDeviceConfiguration
            {
                AnalogPortCount = 1,
                DigitalPortCount = 0,
                TimestampFrequencyHz = TickRate,
                DeviceSerialNumber = null,
                DevicePartNumber = null,
                FirmwareVersion = null,
                CalibrationValues = [(-1.0, 0.0)],
                FullScaleCount = 1000,
                PortRange = [1.0],
                InternalScaleM = [1.0]
            }
        };

        var (samples, _) = await ParseAsync(Log("ain0_ts,ain0_val", "1000,inf", "2000,1.5"), options);

        Assert.Equal(double.PositiveInfinity, samples[0].AnalogValues[0]);
        Assert.Equal(1.5, samples[1].AnalogValues[0]);
    }

    [Fact]
    public async Task RowWithTwoForms_AfterALeadingBlankRow_StillFailsWhenItIsRead()
    {
        await using var stream = new MemoryStream(Encoding.ASCII.GetBytes(
            Log(TwoChannelHeader, "1000,,1000,,1000,1", "2000,1.5,2000,2,2000,1")));
        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv");

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in session.Samples)
            {
            }
        });
    }

    // An app checks its own record of a recording against this width.
    [Theory]
    [InlineData("1000,1.5,1000,2.5,1000,1", 2)]
    [InlineData(",,1000,2.5,1000,1", 2)]
    [InlineData("1000,,,,1000,1", 2)]
    [InlineData(",,,,1000,1", 0)] // no entry holds an analog value
    public async Task ObservedAnalogValueCount_IsTheWidthOfTheHeader_WhenAnEntryHoldsAValue(string row, int expected)
    {
        foreach (var numbers in new int[]?[] { null, [1, 5, 6] })
        {
            await using var stream = new MemoryStream(Encoding.ASCII.GetBytes(Log(TwoChannelHeader, row)));

            var session = await new SdCardCsvFileParser().ParseAsync(
                stream, "log.csv", new SdCardParseOptions { AnalogChannelNumbers = numbers });

            Assert.Equal(expected, session.ObservedAnalogValueCount);
        }
    }

    [Fact]
    public async Task ObservedAnalogValueCount_OfALogWithNoColumnHeader_IsZero()
    {
        await using var stream = new MemoryStream(Encoding.ASCII.GetBytes("1000,1.5,1000,2.5\n"));

        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv");

        Assert.Equal(0, session.ObservedAnalogValueCount);
    }

    /// <summary>Records how far into it a reader got, and can refuse to seek.</summary>
    private sealed class HighWaterStream(byte[] data, bool canSeek = true) : MemoryStream(data)
    {
        public long HighWater { get; private set; }

        public Action? OnRead { get; init; }

        public override bool CanSeek => canSeek;

        public override int Read(byte[] buffer, int offset, int count) => Note(base.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Note(base.Read(buffer));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Note(await base.ReadAsync(buffer, ct));

        private int Note(int read)
        {
            HighWater = Math.Max(HighWater, Position);
            OnRead?.Invoke();
            return read;
        }
    }

    private static async Task<IEnumerable<SdCardAnalogValueUnit>> UnitsAsync(string[] rows, SdCardParseOptions? options = null)
    {
        var (samples, _) = await ParseAsync(Log(TwoChannelHeader, rows), options);
        return samples.Select(s => s.SourceAnalogValueUnit);
    }

    private static string Log(string columnHeader, params string[] rows) =>
        $"# Device: Nyquist 1\n# Serial Number: 7E2815916200E898\n# Timestamp Tick Rate: {TickRate} Hz\n"
        + $"{columnHeader}\n" + string.Concat(rows.Select(row => row + "\n"));

    private static async Task<(List<SdCardLogEntry> Samples, SdCardParseProgress Progress)> ParseAsync(
        string text, SdCardParseOptions? options = null)
    {
        SdCardParseProgress? last = null;
        options = (options ?? new SdCardParseOptions { SessionStartTime = Start, FallbackTimestampFrequencyHz = TickRate })
            with { Progress = new SynchronousProgress<SdCardParseProgress>(p => last = p) };

        await using var stream = new MemoryStream(Encoding.ASCII.GetBytes(text));
        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv", options);
        var samples = new List<SdCardLogEntry>();
        await foreach (var sample in session.Samples)
        {
            samples.Add(sample);
        }

        return (samples, last!);
    }
}
