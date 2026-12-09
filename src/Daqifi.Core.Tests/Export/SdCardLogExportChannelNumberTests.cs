using System.Runtime.CompilerServices;
using System.Text;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Daqifi.Core.Tests.Device.SdCard;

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
        var session = new SdCardLogSession("log.bin", null, Config(analogPorts: 2), Entries(Entry(0, 1.5, 5.5)))
        {
            AnalogChannelNumbers = [1, 5]
        };

        var writer = new StringWriter();
        await new CsvExporter().ExportAsync(session.AsSampleSource(), writer, new CsvExportOptions { UseRelativeTime = true });

        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            "Relative Time (s),DAQiFi Device:SN:AI1 (unscaled),DAQiFi Device:SN:AI5 (unscaled),DAQiFi Device:SN:DIO",
            lines[0].TrimEnd('\r'));
        Assert.Equal("0.000,1.5,5.5,0", lines[1].TrimEnd('\r'));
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
    public void ColumnPastTheEnd_WhosePositionIsAListedChannel_TakesTheLowestFreeNumber()
    {
        // [5] over eight columns: position 5 is AI5 already, so that column becomes AI0.
        var source = Source(columns: 8, numbers: [5]);

        Assert.Equal(new[] { "AI5", "AI1", "AI2", "AI3", "AI4", "AI0", "AI6", "AI7", "DIO" }, Names(source));
    }

    [Fact]
    public void RepeatedOrNegativeListedNumber_TakesTheLowestFreeNumber_SoEveryKeyIsUnique()
    {
        var source = Source(columns: 4, numbers: [3, 3, -1, 0]);

        Assert.Equal(new[] { "AI3", "AI1", "AI2", "AI0", "DIO" }, Names(source));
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
        var source = Source(columns: 2, numbers: [6, 3], Entry(0, 1.0, 2.0));

        var rows = await Collect(source);

        Assert.Equal(
            new[] { ("DAQiFi Device:SN:AI6", 1.0), ("DAQiFi Device:SN:AI3", 2.0), ("DAQiFi Device:SN:DIO", 0.0) },
            rows.Select(r => (r.ChannelKey, r.Value)).ToArray());
    }

    [Fact]
    public async Task AveragedExport_WithRepeatedListedNumbers_DoesNotThrow()
    {
        // The averaged export builds a dictionary of channel keys, so two columns with one key
        // would throw there; unique names keep it working.
        var source = Source(columns: 2, numbers: [2, 2], Entry(0, 1.0, 2.0), Entry(1, 3.0, 4.0));

        var writer = new StringWriter();
        await new CsvExporter().ExportAsync(
            source, writer, new CsvExportOptions { AverageWindow = 6 });

        Assert.Contains("DAQiFi Device:SN:AI2", writer.ToString(), StringComparison.Ordinal);
        Assert.Contains("DAQiFi Device:SN:AI0", writer.ToString(), StringComparison.Ordinal);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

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
