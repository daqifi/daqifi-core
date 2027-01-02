using System.Runtime.CompilerServices;
using System.Text;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Daqifi.Core.Tests.Device.SdCard;
using Google.Protobuf;

namespace Daqifi.Core.Tests.Export;

/// <summary>
/// An exported SD card log names each analog column after the channel its values came from, not
/// after its position (issue #1122). A log of AI5 alone used to export one column called AI0.
/// </summary>
public class SdCardLogExportChannelNumberTests
{
    private static readonly DateTime T0 = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // ── The parse names the channels; the export uses the names ─────────────

    [Fact]
    public async Task Bin_OneValuePerEntry_WithChannelNumberFive_ExportsColumnAi5()
    {
        using var stream = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(analogPortNum: 1, timestampFreq: 1000, serialNumber: 42))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogIntValues: [400]))
            .Build();

        var session = await new SdCardFileParser().ParseAsync(
            stream, "log.bin", new SdCardParseOptions { AnalogChannelNumbers = [5] });
        var source = session.AsSampleSource();

        Assert.Equal(new[] { "AI5", "DIO" }, source.Channels.Select(c => c.ChannelName).ToArray());

        var rows = await Collect(source);
        Assert.Equal(400.0, rows.Single(r => r.ChannelKey == "DAQiFi Device:42:AI5").Value);
    }

    [Fact]
    public async Task Csv_Ain2AndAin7Columns_ExportsAi2AndAi7()
    {
        using var stream = Text("ain2_ts,ain2_val,ain7_ts,ain7_val", "1000,400,1000,700");

        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv");
        var source = session.AsSampleSource();

        Assert.Equal(new[] { "AI2", "AI7", "DIO" }, source.Channels.Select(c => c.ChannelName).ToArray());

        var rows = await Collect(source);
        Assert.Equal(
            new[] { ("AI2", 400.0), ("AI7", 700.0) },
            rows.Where(r => !r.ChannelKey.EndsWith(":DIO", StringComparison.Ordinal))
                .Select(r => (r.ChannelKey[(r.ChannelKey.LastIndexOf(':') + 1)..], r.Value))
                .ToArray());
    }

    [Fact]
    public async Task NonContiguousChannels_TheCsvHeaderNamesAi1AndAi5()
    {
        var session = new SdCardLogSession("log.bin", null, Config(analogPorts: 2), Entries(EntryWith([1, 5], 0, 1.5, 5.5)))
        {
            AnalogChannelNumbers = [1, 5]
        };

        var writer = new StringWriter();
        await new CsvExporter().ExportAsync(session.AsSampleSource(), writer, new CsvExportOptions { UseRelativeTime = true });

        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            "Relative Time (s),DAQiFi Device:SN:AI1 (unscaled),DAQiFi Device:SN:AI5 (unscaled),DAQiFi Device:SN:DIO",
            lines[0].TrimEnd('\r'));
        Assert.Equal("0.0000000,1.5,5.5,0", lines[1].TrimEnd('\r'));
    }

    [Fact]
    public async Task Bin_TheFileNamesTwoInputsOfSixteen_ExportsOnlyThoseTwo()
    {
        // The status message states the ports of the board. The other fourteen were empty columns, and
        // two of them had the name of a recorded input: AI1, AI3, AI2, "AI3 2", AI4…
        var status = SdCardTestFileBuilder.CreateStatusMessage(analogPortNum: 16, timestampFreq: 1000, serialNumber: 42);
        status.AnalogInPortEnabled = ByteString.CopyFrom(0b0000_1010, 0);
        using var stream = new SdCardTestFileBuilder()
            .AddMessage(status)
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogIntValues: [400, 700]))
            .Build();

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin");
        var source = session.AsSampleSource();

        Assert.Equal(new[] { "AI1", "AI3", "DIO" }, source.Channels.Select(c => c.ChannelName).ToArray());

        var rows = await Collect(source);
        Assert.Equal(700.0, rows.Single(r => r.ChannelKey == "DAQiFi Device:42:AI3").Value);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Bin_ALaterMessageHoldsMoreThanTheCallersList_ExportsEveryValue(int valuesInFirstMessage)
    {
        // The parse stops reading ahead at the first full message, so it can't know that the list is short.
        using var stream = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(analogPortNum: 16, timestampFreq: 1000, serialNumber: 42))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                1000, analogIntValues: new[] { 400, 600 }.Take(valuesInFirstMessage).ToArray()))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1001, analogIntValues: [450, 700]))
            .Build();

        var session = await new SdCardFileParser().ParseAsync(
            stream, "log.bin", new SdCardParseOptions { AnalogChannelNumbers = [5] });
        var source = session.AsSampleSource();
        var values = (await Collect(source))
            .Where(r => !r.ChannelKey.EndsWith(":DIO", StringComparison.Ordinal)).Select(r => r.Value).ToList();

        Assert.Equal(valuesInFirstMessage, session.ObservedAnalogValueCount);
        Assert.Contains(450.0, values);
        Assert.Contains(700.0, values);
        Assert.Equal(0, source.DroppedAnalogColumns);
    }

    [Fact]
    public void NoChannelNumbers_KeepsThePositionalNames()
    {
        var session = new SdCardLogSession("log.bin", null, Config(analogPorts: 2), Entries());

        Assert.Equal(
            new[] { "AI0", "AI1", "DIO" },
            session.AsSampleSource().Channels.Select(c => c.ChannelName).ToArray());
    }

    // ── The source's own naming rule ─────────────────────────────────────────

    [Fact]
    public void ColumnPastTheEndOfTheList_IsNamedByItsPosition()
    {
        var source = Source(columns: 3, numbers: [5, 7]);

        Assert.Equal(new[] { "AI5", "AI7", "AI2", "DIO" }, Names(source));
    }

    [Fact]
    public void ColumnPastTheEnd_WhosePositionIsAListedChannel_IsThatChannelsSecondColumn()
    {
        // [5] over eight columns: the parse scales a sixth value as AI5, so its column is "AI5 2".
        // No column is named after a channel no value came from.
        var source = Source(columns: 8, numbers: [5]);

        Assert.Equal(new[] { "AI5", "AI1", "AI2", "AI3", "AI4", "AI5 2", "AI6", "AI7", "DIO" }, Names(source));
    }

    [Fact]
    public void RepeatedListedNumber_GetsASecondColumnOfThatChannel_SoEveryKeyIsUnique()
    {
        var source = Source(columns: 3, numbers: [3, 3, 0]);

        Assert.Equal(new[] { "AI3", "AI3 2", "AI0", "DIO" }, Names(source));
        Assert.Equal(source.Channels.Count, source.Channels.Select(c => c.Key).Distinct().Count());
    }

    [Fact]
    public void ListLongerThanTheColumns_NamesOnlyTheColumnsThatExist()
    {
        var source = Source(columns: 1, numbers: [4, 9]);

        Assert.Equal(new[] { "AI4", "DIO" }, Names(source));
    }

    [Fact]
    public async Task Values_StayInTheColumnOfTheirChannel()
    {
        var source = Source(columns: 2, numbers: [6, 3], EntryWith([6, 3], 0, 1.0, 2.0));

        var rows = await Collect(source);

        Assert.Equal(
            new[] { ("DAQiFi Device:SN:AI6", 1.0), ("DAQiFi Device:SN:AI3", 2.0), ("DAQiFi Device:SN:DIO", 0.0) },
            rows.Select(r => (r.ChannelKey, r.Value)).ToArray());
    }

    [Fact]
    public async Task Bin_TwoValuesWithOneChannelNamed_NamesNoInventedChannel()
    {
        // The parse scales [100, 200] with AnalogChannelNumbers = [1] as AI1 and AI1 (the second
        // by position). The export must not claim either value came from AI0.
        using var stream = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(analogPortNum: 2, timestampFreq: 1000, serialNumber: 42))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogIntValues: [100, 200]))
            .Build();

        var session = await new SdCardFileParser().ParseAsync(
            stream, "log.bin", new SdCardParseOptions { AnalogChannelNumbers = [1] });
        var source = session.AsSampleSource();

        Assert.Equal(new[] { "AI1", "AI1 2", "DIO" }, Names(source));

        var rows = await Collect(source);
        Assert.Equal(100.0, rows.Single(r => r.ChannelKey == "DAQiFi Device:42:AI1").Value);
        Assert.Equal(200.0, rows.Single(r => r.ChannelKey == "DAQiFi Device:42:AI1 2").Value);
        Assert.DoesNotContain(rows, r => r.ChannelKey.EndsWith(":AI0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Json_LaterReadingInAnotherOrder_WritesEachValueToItsOwnChannel()
    {
        // The first reading lists AI1 then AI0, so the columns are AI1, AI0. The second lists AI0
        // then AI1; writing it by position would swap the two pins.
        using var stream = Text(
            "{\"ts\":1000,\"ai\":[{\"ch\":1,\"val\":10},{\"ch\":0,\"val\":20}]}",
            "{\"ts\":1010,\"ai\":[{\"ch\":0,\"val\":30},{\"ch\":1,\"val\":40}]}");

        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json");
        var source = session.AsSampleSource();

        Assert.Equal(new[] { "AI1", "AI0", "DIO" }, Names(source));

        var analog = (await Collect(source))
            .Where(r => !r.ChannelKey.EndsWith(":DIO", StringComparison.Ordinal))
            .Select(r => (r.ChannelKey[(r.ChannelKey.LastIndexOf(':') + 1)..], r.Value))
            .ToArray();
        Assert.Equal(new[] { ("AI1", 10.0), ("AI0", 20.0), ("AI0", 30.0), ("AI1", 40.0) }, analog);
        Assert.Equal(0, source.UnmappedAnalogValueCount);
    }

    [Fact]
    public async Task Json_LaterReadingWithoutChannelNumbers_IsWrittenToChannelsByPosition()
    {
        // The second reading names no channels, so the parse took its values as AI0, AI1. Writing
        // it in column order (AI1, AI0) would swap the pins.
        using var stream = Text(
            "{\"ts\":1000,\"ai\":[{\"ch\":1,\"val\":10},{\"ch\":0,\"val\":20}]}",
            "{\"ts\":2000,\"analog\":[30,40]}");

        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json");
        var source = session.AsSampleSource();

        var analog = (await Collect(source))
            .Where(r => !r.ChannelKey.EndsWith(":DIO", StringComparison.Ordinal))
            .Select(r => (r.ChannelKey[(r.ChannelKey.LastIndexOf(':') + 1)..], r.Value))
            .ToArray();
        Assert.Equal(new[] { ("AI1", 10.0), ("AI0", 20.0), ("AI0", 30.0), ("AI1", 40.0) }, analog);
        Assert.Equal(0, source.UnmappedAnalogValueCount);
    }

    [Fact]
    public async Task Json_LaterReadingOfAChannelWithNoColumn_IsCountedNotWrittenUnderAnotherPin()
    {
        // The parse looks for channels in the first reading and the 512 after it.
        using var stream = Text(
        [
            .. Enumerable.Range(1, 513).Select(i => $"{{\"ts\":{i * 1000},\"ai\":[{{\"ch\":0,\"val\":10}}]}}"),
            "{\"ts\":514000,\"ai\":[{\"ch\":5,\"val\":4567}]}"
        ]);

        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json");
        var source = session.AsSampleSource();

        var rows = await Collect(source);

        Assert.Equal(new[] { "AI0", "DIO" }, Names(source));
        Assert.DoesNotContain(rows, r => r.Value == 4567.0);
        Assert.Equal(1, source.UnmappedAnalogValueCount);
        Assert.Equal(0, source.DroppedAnalogColumns);
    }

    [Fact]
    public async Task FourArgumentConstructor_KeepsWritingByPosition_ForASparseLog()
    {
        // A caller of the original constructor gives no layout, so it keeps the positional
        // columns and must keep getting the values in them.
        using var stream = Text("ain5_ts,ain5_val", "1000,4567");
        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv");

        var source = new SdCardLogSampleSource(session.Samples, 1, "Bench", "42");
        var rows = await Collect(source);

        Assert.Equal(
            new[] { ("Bench:42:AI0", 4567.0) },   // the log has no digital columns
            rows.Select(r => (r.ChannelKey, r.Value)).ToArray());
        Assert.Equal(0, source.UnmappedAnalogValueCount);
    }

    [Fact]
    public async Task EntryNamingAChannelWithNoColumn_IsLeftOutAndCounted()
    {
        var source = Source(
            columns: 2,
            numbers: [1, 0],
            EntryWith([0, 4], 0, 30.0, 40.0));

        var rows = await Collect(source);

        Assert.Equal(
            new[] { ("DAQiFi Device:SN:AI0", 30.0), ("DAQiFi Device:SN:DIO", 0.0) },
            rows.Select(r => (r.ChannelKey, r.Value)).ToArray());
        Assert.Equal(1, source.UnmappedAnalogValueCount);
    }

    [Fact]
    public async Task EntryWithARepeatedChannel_FillsThatChannelsColumnsInOrder()
    {
        var source = Source(columns: 3, numbers: [1, 1, 0], EntryWith([0, 1, 1], 0, 5.0, 6.0, 7.0));

        var rows = await Collect(source);

        Assert.Equal(
            new[]
            {
                ("DAQiFi Device:SN:AI0", 5.0), ("DAQiFi Device:SN:AI1", 6.0), ("DAQiFi Device:SN:AI1 2", 7.0),
                ("DAQiFi Device:SN:DIO", 0.0),
            },
            rows.Select(r => (r.ChannelKey, r.Value)).ToArray());
        Assert.Equal(0, source.UnmappedAnalogValueCount);
    }

    [Fact]
    public async Task AveragedExport_WithRepeatedListedNumbers_DoesNotThrow()
    {
        // The averaged export builds a dictionary of channel keys, so two columns with one key
        // would throw there; unique names keep it working.
        var source = Source(columns: 2, numbers: [2, 2], EntryWith([2, 2], 0, 1.0, 2.0), EntryWith([2, 2], 1, 3.0, 4.0));

        var writer = new StringWriter();
        await new CsvExporter().ExportAsync(
            source, writer, new CsvExportOptions { AverageWindow = 6 });

        Assert.Contains("DAQiFi Device:SN:AI2,", writer.ToString(), StringComparison.Ordinal);
        Assert.Contains("DAQiFi Device:SN:AI2 2", writer.ToString(), StringComparison.Ordinal);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static SdCardLogEntry EntryWith(int[] channelNumbers, int secondsFromT0, params double[] analog) =>
        new()
        {
            Timestamp = T0.AddSeconds(secondsFromT0),
            AnalogValues = analog,
            AnalogChannelNumbers = channelNumbers,
            DigitalData = 0,
            HasDigitalData = true,
            AnalogTimestamps = null
        };

    private static SdCardLogSampleSource Source(int columns, int[] numbers, params SdCardLogEntry[] entries) =>
        new(Entries(entries), columns, deviceName: null, "SN", numbers);

    private static string[] Names(SdCardLogSampleSource source) =>
        source.Channels.Select(c => c.ChannelName).ToArray();

    private static SdCardLogEntry Entry(int secondsFromT0, params double[] analog) =>
        new()
        {
            Timestamp = T0.AddSeconds(secondsFromT0),
            AnalogValues = analog,
            DigitalData = 0,
            HasDigitalData = true,
            AnalogTimestamps = null
        };

    private static SdCardDeviceConfiguration Config(int analogPorts) =>
        new()
        {
            AnalogPortCount = analogPorts,
            DigitalPortCount = 1,
            TimestampFrequencyHz = 1000,
            DeviceSerialNumber = "SN",
            DevicePartNumber = null,
            FirmwareVersion = null,
            CalibrationValues = null
        };

    private static MemoryStream Text(params string[] lines) =>
        new(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));

    private static async IAsyncEnumerable<SdCardLogEntry> Stream(
        SdCardLogEntry[] entries,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return entry;
        }
    }

    private static IAsyncEnumerable<SdCardLogEntry> Entries(params SdCardLogEntry[] entries) =>
        Stream(entries);

    private static async Task<List<SampleRow>> Collect(SdCardLogSampleSource source)
    {
        var rows = new List<SampleRow>();
        await foreach (var row in source.StreamSamplesAsync())
        {
            rows.Add(row);
        }

        return rows;
    }
}
