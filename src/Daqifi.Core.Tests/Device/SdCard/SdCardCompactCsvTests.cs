using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Reads the firmware's compact CSV log (<c>SYSTem:STReam:FORmat 3</c>, firmware 3.8.0 and newer):
/// one <c>timestamp</c> column for the row, then one value per channel, then the digital pair
/// (issue #1289).
/// </summary>
/// <remarks>
/// The rows are the shapes <c>csv_encoder.c</c> writes. A compact log was read as time and value
/// pairs, which gave wrong values or no samples, without an error.
/// </remarks>
public sealed class SdCardCompactCsvTests
{
    private const uint TickRate = 1000u;
    private static readonly DateTime Start = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>One tick of a recording of AI0, AI2 and AI5: the values as the file writes them.</summary>
    private sealed record Tick(uint Time, string[] Values, uint Digital);

    private static readonly int[] Channels = [0, 2, 5];

    [Theory]
    [InlineData("V", SdCardAnalogValueUnit.Volts)]
    [InlineData("mV", SdCardAnalogValueUnit.Millivolts)]
    [InlineData("raw", SdCardAnalogValueUnit.RawAdcCodes)]
    public async Task SameRecording_ReadsTheSameAsANormalCsvLogAndAJsonLog(string unitName, SdCardAnalogValueUnit unit)
    {
        string[] first = unitName == "V" ? ["0.1000", "-0.2000", "0.3000"] : ["100", "-200", "300"];
        string[] second = unitName == "V" ? ["0.4000", "0.5000", "0.6000"] : ["400", "500", "600"];
        Tick[] ticks = [new(1000, first, 7), new(2000, second, 0), new(3500, first, 65535)];
        var options = Options() with
        {
            ConfigurationOverride = Calibration(),
            IntegerValueUnits = unitName == "mV" ? SdCardIntegerValueUnits.Millivolts : null
        };

        // Firmware 3.10.0 states the unit in the header; older firmware does not.
        foreach (var statedUnit in new[] { unitName, null })
        {
            foreach (var digital in new[] { true, false })
            {
                var (compact, compactSession) = await ParseAsync(Compact(ticks, digital, statedUnit), "log.csv", options);
                var (normal, normalSession) = await ParseAsync(Normal(ticks, digital, statedUnit), "log.csv", options);
                var (json, _) = await ParseAsync(Json(ticks, digital, statedUnit), "log.json", options);

                Assert.Equal(3, compact.Count);
                Assert.All(compact, entry => Assert.Equal(unit, entry.SourceAnalogValueUnit));
                Assert.All(compact, entry => Assert.Equal(digital, entry.HasDigitalData));
                Assert.Equal(normal.Select(Describe), compact.Select(Describe));
                Assert.Equal(json.Select(Describe), compact.Select(Describe));
                Assert.Equal(normal.Select(entry => entry.AnalogTimestamps), compact.Select(entry => entry.AnalogTimestamps));

                Assert.Equal(Channels, compactSession.AnalogChannelNumbers);
                Assert.Equal(3, compactSession.ObservedAnalogValueCount);
                Assert.Equal(normalSession.DeviceConfig!.AnalogPortCount, compactSession.DeviceConfig!.AnalogPortCount);
                Assert.Equal(normalSession.DeviceConfig.DigitalPortCount, compactSession.DeviceConfig.DigitalPortCount);
                Assert.Equal(normalSession.DeviceConfig.DeviceSerialNumber, compactSession.DeviceConfig.DeviceSerialNumber);
                Assert.Equal(await ExportAsync(normalSession), await ExportAsync(compactSession));
            }
        }
    }

    [Theory]
    [InlineData("timestamp,ain5_val", "1000,123", new[] { 5 }, new[] { 123.0 })]
    [InlineData("timestamp,ain0_val,ain5_val", "1000,100,200", new[] { 0, 5 }, new[] { 100.0, 200.0 })]
    [InlineData("timestamp,ain0_val,ain1_val,ain5_val", "1000,100,200,300", new[] { 0, 1, 5 }, new[] { 100.0, 200.0, 300.0 })]
    [InlineData("Timestamp, ch1_val , ch4_val", "1000,100,200", new[] { 1, 4 }, new[] { 100.0, 200.0 })]
    public async Task ChannelNumbers_ComeFromTheHeader(string header, string row, int[] channels, double[] values)
    {
        // The issue's own examples: [100, 300] for three channels, AI5 as AI0, and no sample at all.
        var (samples, _) = await ParseAsync(Log(header, row), "log.csv");

        var sample = Assert.Single(samples);
        Assert.Equal(channels, sample.AnalogChannelNumbers);
        Assert.Equal(values, sample.AnalogValues);
    }

    // A blank value is a channel with no sample, or from 3.9.0 a non-finite one; the row does not say
    // which. The channel is absent either way.
    [Theory]
    [InlineData("1000,1.5,,1000,7", new[] { 1 }, new[] { 1.5 }, 0.0)]
    [InlineData("1000,,2.5,1000,7", new[] { 5 }, new[] { 2.5 }, 0.0)]
    [InlineData("1000,nan,2.5,1000,7", new[] { 1, 5 }, new[] { double.NaN, 2.5 }, 0.0)] // 3.8.0
    [InlineData("1000,,,1003,7", new int[0], new double[0], 0.0)] // the row has a time of its own
    [InlineData(",,,1003,7", new int[0], new double[0], 0.003)]   // no analog sample, so no time
    public async Task BlankCells_CostOnlyTheirOwnReading(string row, int[] channels, double[] values, double seconds)
    {
        SdCardParseProgress? progress = null;

        var (samples, _) = await ParseAsync(
            Log("timestamp,ain1_val,ain5_val,dio_ts,dio_val", "1000,1.5,2.5,1000,1", row, "2000,1.5,2.5,2000,1"),
            "log.csv",
            Options() with { Progress = new SynchronousProgress<SdCardParseProgress>(p => progress = p) });

        Assert.Equal(3, samples.Count);
        Assert.Equal(channels, samples[1].AnalogChannelNumbers);
        Assert.Equal(values, samples[1].AnalogValues);
        Assert.Equal(channels.Select(_ => 1000u), samples[1].AnalogTimestamps);
        Assert.Equal(7u, samples[1].DigitalData);
        Assert.Equal(Start.AddSeconds(seconds), samples[1].Timestamp);
        Assert.Equal(SdCardAnalogValueUnit.Volts, samples[1].SourceAnalogValueUnit);
        Assert.Equal(Start.AddSeconds(1), samples[2].Timestamp);
        Assert.Equal(0, progress!.RowsSkipped);
    }

    [Theory]
    [InlineData("1500,,,,")]            // a time and nothing else
    [InlineData(",,,,")]
    [InlineData(",1.5,2.5,1500,7")]     // values with no time, which firmware never writes
    [InlineData("x,,,1500,7")]
    [InlineData("1500,1.5,x,1500,7")]
    [InlineData("1500,1.5,1500,7")]     // a column short
    [InlineData("1500,1.5,1500,2.5,1500,7")] // a normal row
    public async Task RowWithNoReadingOrDamaged_IsSkippedAndCounted(string row)
    {
        SdCardParseProgress? progress = null;

        var (samples, _) = await ParseAsync(
            Log("timestamp,ain1_val,ain5_val,dio_ts,dio_val", "1000,1.5,2.5,1000,1", row, "2000,1.5,2.5,2000,1"),
            "log.csv",
            Options() with { Progress = new SynchronousProgress<SdCardParseProgress>(p => progress = p) });

        Assert.Equal(new[] { Start, Start.AddSeconds(1) }, samples.Select(s => s.Timestamp));
        Assert.Equal(1, progress!.RowsSkipped);
        Assert.False(progress.TruncatedFinalRow);
    }

    [Theory]
    [InlineData("timestamp,ain0_val,ain1_val", "2000,12.3456,1.2345")]
    [InlineData("timestamp,ain0_val,dio_ts,dio_val", "2000,12.3456,2000,65535")]
    public async Task LastRowCutAnywhere_IsDroppedAndReported(string header, string lastRow)
    {
        var first = lastRow.Replace("2000", "1000", StringComparison.Ordinal);
        for (var length = 1; length <= lastRow.Length; length++)
        {
            SdCardParseProgress? progress = null;
            var (samples, _) = await ParseAsync(
                Log(header, first) + lastRow[..length],
                "log.csv",
                Options() with { Progress = new SynchronousProgress<SdCardParseProgress>(p => progress = p) });

            Assert.Equal(12.3456, Assert.Single(samples).AnalogValues[0]);
            Assert.True(progress!.TruncatedFinalRow);
            Assert.Equal(0, progress.RowsSkipped);
        }
    }

    [Fact]
    public async Task CounterWraparound_AndADigitalOnlyRowReadLate_KeepTheTimeOfTheLog()
    {
        // As in a normal log: the digital sample of a dropped analog tick is left over, and can be a
        // little older than the row before it.
        var (samples, _) = await ParseAsync(
            Log(
                "timestamp,ain0_val,dio_ts,dio_val",
                "4294966796,1.5,4294966797,1",
                "500,1.6,501,2",
                ",,499,3",
                ",,1501,4",
                "1500,1.7,,",
                "2500,1.8,2501,5"),
            "log.csv");

        Assert.Equal(
            new[] { 0.0, 1.0, 0.999, 2.001, 2.0, 3.0 },
            samples.Select(s => Math.Round((s.Timestamp - Start).TotalSeconds, 4)));
    }

    [Theory]
    [InlineData("timestamp,ain0_val,ain1_val,dio_ts,dio_val", ",,,{0},1", ",,")]
    [InlineData("timestamp,ain0_val,ain1_val", "{0},nan,nan", "")]
    public async Task UnitAndWidth_AreThoseOfTheLog_AfterManyRowsWithNoFiniteValue(string header, string leading, string noDigital)
    {
        string[] lead = [.. Enumerable.Range(1, 600).Select(i => string.Format(CultureInfo.InvariantCulture, leading, i))];

        var (samples, session) = await ParseAsync(
            Log(header, [.. lead, "6000,,2.5" + noDigital, "7000,1.5,2.5" + noDigital]), "log.csv");

        Assert.Equal(602, samples.Count);
        Assert.All(samples, s => Assert.Equal(SdCardAnalogValueUnit.Volts, s.SourceAnalogValueUnit));
        Assert.Equal(2, session.ObservedAnalogValueCount);
    }

    [Fact]
    public async Task DigitalOnlyLog_IsRead()
    {
        var (samples, session) = await ParseAsync(Log("timestamp,dio_ts,dio_val", ",1000,1", ",2000,2"), "log.csv");

        Assert.Equal(new[] { 0.0, 1.0 }, samples.Select(s => (s.Timestamp - Start).TotalSeconds));
        Assert.Equal(new uint[] { 1, 2 }, samples.Select(s => s.DigitalData));
        Assert.All(samples, s => Assert.Empty(s.AnalogValues));
        Assert.Equal(0, session.ObservedAnalogValueCount);
        Assert.Equal(1, session.DeviceConfig!.DigitalPortCount);
    }

    [Fact]
    public async Task RawCodesAfterABlankChannel_AreScaledWithTheirOwnCalibration()
    {
        var (samples, _) = await ParseAsync(
            Log("timestamp,ain0_val,ain5_val", "1000,,500"),
            "log.csv",
            Options() with { ConfigurationOverride = Calibration() });

        // AI5 has slope 6.
        Assert.Equal(3.0, Assert.Single(Assert.Single(samples).AnalogValues), 9);
    }

    [Theory]
    [InlineData("timestamp", "1000")]                                       // names no column to read
    [InlineData("timestamp,volts", "1000,1.5")]                             // names no channel
    [InlineData("timestamp,ain0_val,", "1000,1.5,")]
    [InlineData("timestamp,ain0_ts,ain0_val", "1000,1000,1.5")]             // two layouts in one header
    [InlineData("timestamp,ain0,ain5_val", "1000,1.5,2.5")]                 // not a value column
    [InlineData("timestamp,ain0_value", "1000,1.5")]
    [InlineData("timestamp,ain0_x_val", "1000,1.5")]
    [InlineData("timestamp,ain5_val,ain5_val", "1000,1.5,2.5")]             // one channel twice
    [InlineData("timestamp,ain5_val,AIN05_val", "1000,1.5,2.5")]
    [InlineData("timestamp,ain0_val,dio_val,dio_ts", "1000,1.5,7,1003")]    // time read as digital data
    [InlineData("timestamp,ain0_val,dio_ts,ain5_val", "1000,1.5,1003,777")] // AI5 read as digital data
    [InlineData("timestamp,ain0_val,dio_ts,dio_ts", "1000,1.5,1003,1003")]
    [InlineData("timestamp,ain0_val,dio_val,dio_val", "1000,1.5,7,7")]
    [InlineData("timestamp,ain0_val,dio_ts,dio_value", "1000,1.5,1003,7")]
    [InlineData("timestamp,ain0_val,dio0_ts,dio0_val", "1000,1.5,1003,7")]
    [InlineData("timestamp,ain0_val,dio_ts,", "1000,1.5,1003,7")]
    [InlineData("timestamp,ain0_val,dio_ts", "1000,1.5,1003")]
    [InlineData("timestamp,ain0_val,dio_val", "1000,1.5,7")]
    [InlineData("timestamp,dio_ts,dio_val,ain0_val", "1000,1003,7,1.5")]    // the pair is not last
    [InlineData("timestamp,dio_ts,dio_val,dio_ts,dio_val", "1000,1003,7,1003,7")]
    public async Task HeaderThatStatesNoKnownLayout_IsRefused(string header, string row)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ParseAsync(Log(header, row), "log.csv"));
    }

    [Fact]
    public async Task DigitalPair_IsReadWithSpacesAndAnyCase()
    {
        var (samples, _) = await ParseAsync(Log("timestamp, AIN5_VAL , DIO_TS , Dio_Val ", "1000,1.5,1003,7"), "log.csv");

        var sample = Assert.Single(samples);
        Assert.Equal(new[] { 5 }, sample.AnalogChannelNumbers);
        Assert.Equal(7u, sample.DigitalData);
    }

    [Fact]
    public async Task LogCutInsideItsColumnHeader_HasNoSamples()
    {
        const string header = "timestamp,ain0_val,ain5_val,dio_ts,dio_val";
        for (var length = "timestamp".Length; length <= header.Length; length++)
        {
            var (samples, _) = await ParseAsync(Header(null) + header[..length], "log.csv");

            Assert.Empty(samples);
        }
    }

    private static string Describe(SdCardLogEntry entry) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{entry.Timestamp:O} {entry.SourceAnalogValueUnit} [{string.Join(" ", entry.AnalogValues)}] of [{string.Join(" ", entry.AnalogChannelNumbers!)}] digital {entry.HasDigitalData} {entry.DigitalData}");

    private static string Compact(Tick[] ticks, bool digital, string? unit) =>
        Header(unit) + "timestamp," + string.Join(",", Channels.Select(c => $"ain{c}_val")) + (digital ? ",dio_ts,dio_val\n" : "\n")
        + string.Concat(ticks.Select(t =>
            $"{t.Time},{string.Join(",", t.Values)}" + (digital ? $",{t.Time},{t.Digital}\n" : "\n")));

    private static string Normal(Tick[] ticks, bool digital, string? unit) =>
        Header(unit) + string.Join(",", Channels.Select(c => $"ain{c}_ts,ain{c}_val")) + (digital ? ",dio_ts,dio_val\n" : "\n")
        + string.Concat(ticks.Select(t =>
            string.Join(",", t.Values.Select(v => $"{t.Time},{v}")) + (digital ? $",{t.Time},{t.Digital}\n" : "\n")));

    private static string Json(Tick[] ticks, bool digital, string? unit) =>
        "{\"meta\":{\"dev\":\"Nyquist 1\",\"sn\":\"7E2815916200E898\",\"tick_hz\":1000" + (unit == null ? "" : $",\"units\":\"{unit}\"") + "}}\n"
        + string.Concat(ticks.Select(t =>
            $"{{\"ts\":{t.Time}," + (digital ? $"\"di\":[{{\"ts\":0,\"mask\":65535,\"val\":{t.Digital}}}]," : "")
            + "\"ai\":[" + string.Join(",", t.Values.Zip(Channels, (v, c) => $"{{\"ch\":{c}, \"val\":{v}}}")) + "]}\n"));

    private static string Header(string? unit) =>
        $"# Device: Nyquist 1\n# Serial Number: 7E2815916200E898\n# Timestamp Tick Rate: {TickRate} Hz\n"
        + (unit == null ? "" : $"# Units: {unit}\n");

    private static string Log(string columnHeader, params string[] rows) =>
        Header(null) + columnHeader + "\n" + string.Concat(rows.Select(row => row + "\n"));

    private static SdCardParseOptions Options() => new() { SessionStartTime = Start };

    private static SdCardDeviceConfiguration Calibration() => new()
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
    };

    private static async Task<(List<SdCardLogEntry> Samples, SdCardLogSession Session)> ParseAsync(
        string text, string fileName, SdCardParseOptions? options = null)
    {
        // Left open for the session, which reads it again.
        var stream = new MemoryStream(Encoding.ASCII.GetBytes(text));
        var session = await SdCardLogFile.ParseAsync(stream, fileName, options ?? Options());
        var samples = new List<SdCardLogEntry>();
        await foreach (var sample in session.Samples)
        {
            samples.Add(sample);
        }

        return (samples, session);
    }

    private static async Task<string> ExportAsync(SdCardLogSession session)
    {
        await using var writer = new StringWriter();
        await new CsvExporter().ExportAsync(session.AsSampleSource(), writer, new CsvExportOptions());
        return writer.ToString();
    }
}
