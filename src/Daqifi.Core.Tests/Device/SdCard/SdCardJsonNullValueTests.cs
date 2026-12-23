using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Firmware 3.9.0 and newer write <c>"val":null</c> for a sample that was taken and read non-finite.
/// It is NaN, costs no other channel its reading, and says nothing about the log's unit (issue #1282).
/// </summary>
public class SdCardJsonNullValueTests
{
    private const string MetaWithoutUnits =
        "{\"meta\":{\"dev\":\"Nyquist 1\",\"sn\":\"7E2815916200E898\",\"tick_hz\":42000000}}\n";

    private static string Meta(string? units) => units == null
        ? MetaWithoutUnits
        : MetaWithoutUnits.Replace("}}", $",\"units\":\"{units}\"}}}}", StringComparison.Ordinal);

    private static string Sample(uint tick, params (int Channel, string Value)[] values) =>
        $"{{\n\"ts\":{tick},\n\"ai\":[\n"
        + string.Join(",\n", values.Select(v => $"{{\"ch\":{v.Channel}, \"val\":{v.Value}}}"))
        + "\n]\n}\n";

    private static string Digital(uint tick) =>
        $"{{\n\"ts\":{tick},\n\"di\":[{{\"ts\":0, \"mask\":65535, \"val\":1}}]\n}}\n";

    [Fact]
    public async Task ANullValue_IsNaNAndTheOtherChannelsStay()
    {
        var log = await ReadAsync(
            Meta("V")
            + Sample(1000, (0, "1.5000"), (3, "2.5000"), (7, "3.5000"))
            + Sample(2000, (0, "1.6000"), (3, "null"), (7, "3.6000"))
            + Sample(3000, (0, "1.7000"), (3, "2.7000"), (7, "3.7000")));

        Assert.Equal(3, log.Entries.Count);
        Assert.Equal([1.6, double.NaN, 3.6], log.Entries[1].AnalogValues);
        Assert.All(log.Entries, e => Assert.Equal([0, 3, 7], e.AnalogChannelNumbers));

        // The device took the sample, so nothing is lost.
        Assert.Equal(0, log.Progress[^1].RowsSkipped);
        Assert.False(log.Progress[^1].TruncatedFinalRow);
    }

    [Fact]
    public async Task ANullInTheOlderShape_IsNaNToo()
    {
        var log = await ReadAsync("{\"ts\":100,\"analog\":[1.0,null],\"digital\":\"01\"}\n");

        var entry = Assert.Single(log.Entries);
        Assert.Equal([1.0, double.NaN], entry.AnalogValues);
        Assert.Equal(SdCardAnalogValueUnit.Volts, entry.SourceAnalogValueUnit);
        Assert.Equal(1u, entry.DigitalData);
        Assert.Equal(0, log.Progress[^1].RowsSkipped);
    }

    [Theory]
    [InlineData(null, "2.0000", null, SdCardAnalogValueUnit.Volts)]
    [InlineData(null, "2048", null, SdCardAnalogValueUnit.RawAdcCodes)]
    [InlineData(null, "2048", SdCardIntegerValueUnits.Millivolts, SdCardAnalogValueUnit.Millivolts)]
    [InlineData("V", "2.0000", null, SdCardAnalogValueUnit.Volts)]
    [InlineData("raw", "2048", SdCardIntegerValueUnits.Millivolts, SdCardAnalogValueUnit.RawAdcCodes)]
    [InlineData("mV", "2048", null, SdCardAnalogValueUnit.Millivolts)]
    public async Task LeadingEntriesWithNoFiniteValue_HaveTheUnitAndWidthOfTheLog(
        string? units,
        string value,
        SdCardIntegerValueUnits? option,
        SdCardAnalogValueUnit expected)
    {
        foreach (var leading in new[] { 1, 511, 512, 513, 5000 })
        {
            foreach (var seekable in new[] { true, false })
            {
                var text = new StringBuilder(Meta(units));
                for (var i = 1u; i <= leading; i++)
                {
                    text.Append(Sample(i * 1000, (0, "null"), (1, "null")));
                }

                text.Append(Digital((uint)leading * 1000 + 500));
                text.Append(Sample((uint)leading * 1000 + 1000, (0, value), (1, value)));
                text.Append(Sample((uint)leading * 1000 + 2000, (0, "null"), (1, "null")));

                var log = await ReadAsync(text.ToString(), option, seekable);

                Assert.Equal(leading + 3, log.Entries.Count);
                Assert.All(log.Entries, e => Assert.Equal(expected, e.SourceAnalogValueUnit));
                Assert.Equal(expected, log.Session.FirstAnalogValueUnit);
                Assert.Equal(2, log.Session.ObservedAnalogValueCount);
                Assert.Equal([0, 1], log.Session.AnalogChannelNumbers);
                Assert.Equal(0, log.Progress[^1].RowsSkipped);
            }
        }
    }

    [Theory]
    [InlineData(null, null, SdCardAnalogValueUnit.RawAdcCodes)]
    [InlineData(null, SdCardIntegerValueUnits.Millivolts, SdCardAnalogValueUnit.Millivolts)]
    [InlineData("V", null, SdCardAnalogValueUnit.Volts)]
    [InlineData("raw", SdCardIntegerValueUnits.Millivolts, SdCardAnalogValueUnit.RawAdcCodes)]
    public async Task ALogWithNoFiniteValueAtAll_KeepsItsEntriesAndStatesOnlyWhatItsHeaderDoes(
        string? units,
        SdCardIntegerValueUnits? option,
        SdCardAnalogValueUnit expected)
    {
        var log = await ReadAsync(
            Meta(units) + Sample(1000, (0, "null"), (1, "null")) + Sample(2000, (0, "null"), (1, "null")),
            option);

        Assert.Equal(2, log.Entries.Count);
        Assert.All(log.Entries, e => Assert.Equal([double.NaN, double.NaN], e.AnalogValues));
        Assert.All(log.Entries, e => Assert.Equal(expected, e.SourceAnalogValueUnit));
        Assert.Equal(units == null ? null : expected, log.Session.FirstAnalogValueUnit);
        Assert.Equal(2, log.Session.ObservedAnalogValueCount);
        Assert.Equal(0, log.Progress[^1].RowsSkipped);
    }

    [Theory]
    // An entry leaves out a channel that had no sample on that tick.
    [InlineData("1:null", "0:1.5000,1:2.5000,2:3.5000")]
    [InlineData("0:null,1:null", "2:3.5000")]
    [InlineData("2:null", "0:1.5000,1:2.5000")]
    public async Task ASparseFirstEntryWithNoFiniteValue_DoesNotNarrowTheLog(string first, string second)
    {
        foreach (var repeats in new[] { 1, 513 })
        {
            var text = new StringBuilder(MetaWithoutUnits);
            for (var i = 1u; i <= repeats; i++)
            {
                text.Append(Sample(i * 1000, Values(first)));
            }

            text.Append(Sample(9_000_000, Values(second)));
            text.Append(Sample(9_001_000, Values("0:1.5000,1:2.5000,2:3.5000")));

            var log = await ReadAsync(text.ToString());

            Assert.Equal([0, 1, 2], log.Session.AnalogChannelNumbers);
            Assert.Equal(3, log.Session.ObservedAnalogValueCount);
            Assert.Equal(3, log.Session.DeviceConfig!.AnalogPortCount);
            Assert.Equal(Values(first).Select(v => v.Channel), log.Entries[0].AnalogChannelNumbers);
        }
    }

    [Theory]
    [InlineData("1:2.0", false)]
    [InlineData("2:2.0,1:4.0", false)]
    [InlineData("1:null,2:2.0", true)]
    [InlineData("1:null", true)]
    public async Task ChannelsTheFirstReadingsLeaveOut_AreExportedOrCounted(string sparse, bool hasNull)
    {
        foreach (var leading in new[] { 1, 511, 512, 513, 5000 })
        {
            var text = new StringBuilder(MetaWithoutUnits);
            for (var i = 1u; i <= leading; i++)
            {
                text.Append(Sample(i * 1000, Values(sparse)));
            }

            text.Append(Sample(10_000_000, Values("0:3.0,1:4.0,2:5.0")));
            text.Append(Sample(20_000_000, Values("0:3.0,1:4.0,2:5.0")));

            var log = await ReadAsync(text.ToString());
            var source = log.Session.AsSampleSource();
            var exported = 0;
            await foreach (var row in source.StreamSamplesAsync())
            {
                exported += row.ChannelKey.EndsWith(":DIO", StringComparison.Ordinal) ? 0 : 1;
            }

            // The limit is 512 readings after the first with no null, however far in that one is.
            var found = hasNull || leading <= 512;
            int[] channels = found ? [0, 1, 2] : [.. Values(sparse).Select(v => v.Channel)];
            Assert.Equal(channels, log.Session.AnalogChannelNumbers);
            Assert.Equal(channels.Length, log.Session.ObservedAnalogValueCount);
            Assert.Equal(channels.Length, source.Channels.Count(c => c.ChannelName != "DIO"));

            // A value with no column is counted.
            Assert.Equal(2 * (3 - channels.Length), source.UnmappedAnalogValueCount);
            Assert.Equal(log.Entries.Sum(e => e.AnalogValues.Count), exported + source.UnmappedAnalogValueCount);
            Assert.Equal(3 - channels.Length, source.DroppedAnalogColumns);
        }
    }

    [Fact]
    public async Task ALaterHeader_DoesNotEndTheSearchBeforeAReadingWithoutNull()
    {
        var log = await ReadAsync(
            Meta("V") + Sample(1000, (1, "null"), (2, "1.5000"))
            + "{\"meta\":{\"dev\":\"Other 3\",\"sn\":\"1\",\"tick_hz\":5,\"units\":\"raw\"}}\n"
            + Sample(2000, (0, "100"), (1, "100"), (2, "100")));

        Assert.Equal([0, 1, 2], log.Session.AnalogChannelNumbers);
        Assert.Equal("Nyquist 1", log.Session.DeviceConfig!.DevicePartNumber);
        Assert.Equal(42_000_000u, log.Session.TimestampFrequencyHz);
        Assert.Equal(SdCardAnalogValueUnit.Volts, log.Session.FirstAnalogValueUnit);
    }

    [Fact]
    public async Task ALaterHeader_EndsTheSearchForChannelsAndStatesNothingForTheFirstPart()
    {
        // Two recordings joined into one file.
        var log = await ReadAsync(
            Meta("V") + Sample(1000, (0, "1.5000"))
            + "{\"meta\":{\"dev\":\"Other 3\",\"sn\":\"1\",\"tick_hz\":5,\"units\":\"raw\"}}\n"
            + Sample(2000, (4, "100")));

        Assert.Equal([0], log.Session.AnalogChannelNumbers);
        Assert.Equal("Nyquist 1", log.Session.DeviceConfig!.DevicePartNumber);
        Assert.Equal(42_000_000u, log.Session.TimestampFrequencyHz);
        Assert.Equal(SdCardAnalogValueUnit.Volts, log.Session.FirstAnalogValueUnit);
    }

    [Theory]
    [InlineData(null, "2.0000")]
    [InlineData(null, "2048")]
    [InlineData("mV", "2048")]
    [InlineData(null, "nan")]
    [InlineData("V", "nan")]
    public async Task TheSameLogAsCsv_HasTheSameUnitsWidthAndChannels(string? units, string value)
    {
        // The first entry has no sample of AI0, and none of the first two has a finite value.
        var jsonValue = value == "nan" ? "null" : value;
        var json = await ReadAsync(
            Meta(units)
            + Sample(1000, (2, "null"))
            + Sample(2000, (0, "null"), (2, "null"))
            + Sample(3000, (0, jsonValue), (2, jsonValue))
            + Sample(4000, (0, "null"), (2, "null")));

        var csvText = "# Device: Nyquist 1\n"
            + (units == null ? "" : $"# Units: {units}\n")
            + "# Timestamp Tick Rate: 42000000 Hz\n"
            + "ain0_ts,ain0_val,ain2_ts,ain2_val\n"
            + ",,1000,nan\n2000,nan,2000,nan\n"
            + $"3000,{value},3000,{value}\n4000,nan,4000,nan\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csvText));
        var csv = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv");
        var rows = new List<SdCardLogEntry>();
        await foreach (var row in csv.Samples)
        {
            rows.Add(row);
        }

        Assert.Equal(rows.Select(e => e.SourceAnalogValueUnit), json.Entries.Select(e => e.SourceAnalogValueUnit));
        Assert.Equal(rows.Select(e => e.AnalogValues), json.Entries.Select(e => e.AnalogValues));
        Assert.Equal(rows.Select(e => e.AnalogChannelNumbers), json.Entries.Select(e => e.AnalogChannelNumbers));
        Assert.Equal(csv.ObservedAnalogValueCount, json.Session.ObservedAnalogValueCount);
        Assert.Equal(csv.AnalogChannelNumbers, json.Session.AnalogChannelNumbers);
    }

    [Fact]
    public async Task ALogWithNoNull_IsNotReadThroughByTheParse()
    {
        var bytes = LongLog("2.5000");
        long furthest = 0;
        await using var watched = new WatchedStream(bytes, position => furthest = Math.Max(furthest, position));

        var session = await new SdCardJsonFileParser().ParseAsync(watched, "log.json", new SdCardParseOptions());

        Assert.Equal(SdCardAnalogValueUnit.Volts, session.FirstAnalogValueUnit);
        Assert.Equal(2, session.ObservedAnalogValueCount);
        Assert.InRange(furthest, 1, bytes.Length / 2);
    }

    [Fact]
    public async Task AChannelThatIsAlwaysNull_IsReadThroughByTheParse_WhichACancelStops()
    {
        // The search for a reading with no null has no limit, so the caller must be able to stop it.
        var bytes = LongLog("null");
        using var cancel = new System.Threading.CancellationTokenSource();
        long furthest = 0;
        await using var watched = new WatchedStream(bytes, position =>
        {
            furthest = Math.Max(furthest, position);
            if (position > bytes.Length / 4)
            {
                cancel.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new SdCardJsonFileParser().ParseAsync(watched, "log.json", new SdCardParseOptions(), cancel.Token));

        Assert.InRange(furthest, bytes.Length / 4, bytes.Length / 2);
    }

    private static byte[] LongLog(string secondValue)
    {
        var text = new StringBuilder(MetaWithoutUnits);
        for (var i = 1u; i <= 20_000; i++)
        {
            text.Append(Sample(i * 1000, (0, "1.5000"), (1, secondValue)));
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    [Fact]
    public async Task RawCodesBesideANull_AreScaledWithTheirOwnChannelsCalibration()
    {
        var config = new SdCardDeviceConfiguration
        {
            AnalogPortCount = 3,
            DigitalPortCount = 0,
            TimestampFrequencyHz = 42_000_000,
            DeviceSerialNumber = null,
            DevicePartNumber = null,
            FirmwareVersion = null,
            FullScaleCount = 4095,
            PortRange = [5.0, 5.0, 5.0],
            CalibrationValues = [(1.0, 0.0), (2.0, 0.0), (3.0, 0.0)],
            InternalScaleM = [1.0, 1.0, 1.0]
        };

        var log = await ReadAsync(
            MetaWithoutUnits + Sample(1000, (0, "null"), (2, "819")),
            config: config);

        var entry = Assert.Single(log.Entries);
        Assert.True(double.IsNaN(entry.AnalogValues[0]));
        Assert.Equal(3.0, entry.AnalogValues[1], 9);
    }

    [Fact]
    public async Task TheExport_KeepsEveryValueInItsOwnColumn()
    {
        var log = await ReadAsync(
            MetaWithoutUnits
            + Sample(42_000_000, (1, "null"))
            + Sample(84_000_000, (0, "1.5"), (1, "null"), (2, "3.5"))
            + Sample(126_000_000, (0, "1.6"), (1, "2.6"), (2, "3.6")));

        await using var writer = new StringWriter();
        var source = log.Session.AsSampleSource();
        await new CsvExporter().ExportAsync(source, writer, new CsvExportOptions());

        var rows = writer.ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(line => line.Split(',')[1..4])
            .ToArray();

        Assert.Equal(["", "NaN", ""], rows[0]);
        Assert.Equal(["1.5", "NaN", "3.5"], rows[1]);
        Assert.Equal(["1.6", "2.6", "3.6"], rows[2]);
        Assert.Equal(0, source.UnmappedAnalogValueCount);
        Assert.Equal(0, source.DroppedAnalogColumns);
    }

    [Fact]
    public async Task AWholeNumberAndADecimalBesideANull_AreStillRefused()
    {
        await Assert.ThrowsAsync<InvalidDataException>(
            () => ReadAsync(MetaWithoutUnits + Sample(1000, (0, "null"), (1, "2"), (2, "2.5"))));
    }

    private static (int Channel, string Value)[] Values(string text) =>
        text.Split(',').Select(pair => (pair[0] - '0', pair[2..])).ToArray();

    private sealed record Log(
        SdCardLogSession Session,
        List<SdCardLogEntry> Entries,
        List<SdCardParseProgress> Progress);

    private static async Task<Log> ReadAsync(
        string text,
        SdCardIntegerValueUnits? option = null,
        bool seekable = true,
        SdCardDeviceConfiguration? config = null)
    {
        var bytes = new UTF8Encoding(false).GetBytes(text);
        Stream stream = seekable ? new MemoryStream(bytes) : new ForwardOnlyStream(bytes);
        var progress = new List<SdCardParseProgress>();
        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json", new SdCardParseOptions
        {
            SessionStartTime = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc),
            IntegerValueUnits = option,
            ConfigurationOverride = config,
            Progress = new SynchronousProgress<SdCardParseProgress>(progress.Add)
        });

        var entries = new List<SdCardLogEntry>();
        await foreach (var entry in session.Samples)
        {
            entries.Add(entry);
        }

        return new Log(session, entries, progress);
    }

    /// <summary>Reports how far it has been read.</summary>
    private sealed class WatchedStream(byte[] bytes, Action<long> onRead) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, System.Threading.CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            onRead(Position);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            onRead(Position);
            return read;
        }
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
