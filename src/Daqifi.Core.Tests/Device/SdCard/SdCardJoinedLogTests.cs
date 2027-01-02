using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Google.Protobuf;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>The files of one recording that the board split, joined by its tick counter.</summary>
public sealed class SdCardJoinedLogTests
{
    private const uint Hz = 42_000_000;
    private const uint Step = Hz / 10;

    // The counter turns over inside of the first file.
    private const uint FirstTick = uint.MaxValue - Hz / 5;
    private static readonly DateTime Start = new(2027, 1, 1, 8, 0, 0);

    [Theory]
    [InlineData(".bin")]
    [InlineData(".csv")]
    [InlineData(".json")]
    public async Task A_later_file_begins_where_the_counter_puts_it(string extension)
    {
        var joined = SdCardLogFile.Join(
        [
            await PartAsync(extension, FirstTick, 4),
            await PartAsync(extension, TickAt(5.0), 3),
            await PartAsync(extension, TickAt(5.3), 2), // right behind the file before it
        ]);

        // Read two times: the samples of a log can be read again.
        for (var i = 0; i < 2; i++)
        {
            var entries = await joined.Samples.ToListAsync();
            Assert.Equal([0, 0.1, 0.2, 0.3, 5, 5.1, 5.2, 5.3, 5.4], Seconds(entries));
            Assert.Equal([1, 2, 3, 4, 1, 2, 3, 1, 2], entries.Select(entry => entry.AnalogValues[0]));
        }

        Assert.Equal("log_20270101_080000" + extension, joined.FileName);
        Assert.Equal(Start, joined.CreatedDate);
        Assert.Equal(Hz, joined.TimestampFrequencyHz);
    }

    /// <summary>The time of a long recording comes from the samples and not from one turn of the counter.</summary>
    [Fact]
    public async Task A_first_file_of_more_than_one_turn_of_the_counter_keeps_its_length()
    {
        var first = new SdCardTestFileBuilder().AddMessage(Status());
        for (var second = 0; second <= 300; second += 50)
        {
            first.AddMessage(Sample(TickAt(second), 1));
        }

        var joined = SdCardLogFile.Join([await ParseAsync(first.Build(), ".bin"), await PartAsync(".bin", TickAt(304), 2)]);

        Assert.Equal([0, 50, 100, 150, 200, 250, 300, 304, 304.1], Seconds(await joined.Samples.ToListAsync()));
    }

    /// <summary>The cut record of the first file must not take the start of the second one with it.</summary>
    [Fact]
    public async Task A_cut_end_of_a_file_costs_only_its_own_sample()
    {
        SdCardParseProgress? firstProgress = null;
        var first = await ParseAsync(new MemoryStream(Bin(FirstTick, 4).ToArray()[..^2]), ".bin", progress => firstProgress = progress);

        var joined = SdCardLogFile.Join([first, await PartAsync(".bin", TickAt(5), 3)]);

        Assert.Equal([0, 0.1, 0.2, 5, 5.1, 5.2], Seconds(await joined.Samples.ToListAsync()));
        Assert.True(firstProgress!.TruncatedFinalRow);
    }

    [Fact]
    public async Task A_file_without_samples_changes_nothing()
    {
        var joined = SdCardLogFile.Join(
            [await PartAsync(".bin", FirstTick, 2), await PartAsync(".bin", 0, 0), await PartAsync(".bin", TickAt(3), 1)]);

        Assert.Equal([0, 0.1, 3], Seconds(await joined.Samples.ToListAsync()));
    }

    /// <summary>Firmware 3.10.0 often leaves the first file of a split recording with 0 bytes, also more than one file.</summary>
    [Fact]
    public async Task A_recording_with_an_empty_first_file_begins_in_the_next_one()
    {
        var empty = await ParseAsync(new MemoryStream(), ".bin");

        var status = Status();
        status.AnalogInPortEnabled = ByteString.CopyFrom(1);

        var joined = SdCardLogFile.Join(
            [empty, await ParseAsync(Bin(FirstTick, 2, status), ".bin"), await ParseAsync(new MemoryStream(), ".bin"), await PartAsync(".bin", TickAt(3), 1)]);

        Assert.Equal([0, 0.1, 3], Seconds(await joined.Samples.ToListAsync()));
        Assert.Equal("log_20270101_080000.bin", joined.FileName);
        Assert.NotNull(joined.DeviceConfig);
        Assert.Equal(SdCardTimestampSource.LogFile, joined.TimestampFrequencySource);
        Assert.Equal([0], joined.AnalogChannelNumbers);
    }

    /// <summary>Firmware 3.9.1 and older writes late digital samples with an earlier time.</summary>
    [Fact]
    public async Task A_late_digital_sample_at_the_start_of_a_file_is_no_turn_of_the_counter()
    {
        var second = new SdCardTestFileBuilder().AddMessage(Status())
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(TickAt(0.05), digitalData: [1]))
            .AddMessage(Sample(TickAt(0.2), 3));

        var joined = SdCardLogFile.Join([await PartAsync(".bin", FirstTick, 2), await ParseAsync(second.Build(), ".bin")]);

        Assert.Equal([0, 0.1, 0.05, 0.2], Seconds(await joined.Samples.ToListAsync()));
    }

    /// <summary>A pause of more than half a turn of the counter is no late sample.</summary>
    [Theory]
    [InlineData(60)]
    [InlineData(100)]
    [InlineData(101.7)] // as a step back, this would be before the recording began
    public async Task A_long_pause_before_a_digital_sample_is_a_pause(double pause)
    {
        var second = new SdCardTestFileBuilder().AddMessage(Status())
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(TickAt(pause), digitalData: [1]))
            .AddMessage(Sample(TickAt(pause + 0.1), 3));

        var joined = SdCardLogFile.Join([await PartAsync(".bin", FirstTick, 2), await ParseAsync(second.Build(), ".bin")]);

        Assert.Equal([0, 0.1, pause, pause + 0.1], Seconds(await joined.Samples.ToListAsync()));
    }

    /// <summary>After a pause of almost one turn, the counter looks as if it had gone back a little.</summary>
    [Theory]
    [InlineData(5, true)] // further back than a late digital sample is
    [InlineData(0.5, false)] // no analog sample comes late
    public async Task A_pause_of_almost_one_turn_of_the_counter_is_a_pause(double lessThanATurn, bool isDigital)
    {
        const double end = 9.9;
        var next = Math.Round(end + 4294967296.0 / Hz - lessThanATurn, 3);
        var second = new SdCardTestFileBuilder().AddMessage(Status())
            .AddMessage(isDigital
                ? SdCardTestFileBuilder.CreateStreamMessage(TickAt(next), digitalData: [1])
                : Sample(TickAt(next), 3));

        var joined = SdCardLogFile.Join([await PartAsync(".bin", FirstTick, 100), await ParseAsync(second.Build(), ".bin")]);

        Assert.Equal([end, next], Seconds(await joined.Samples.ToListAsync()).TakeLast(2));
    }

    [Fact]
    public async Task One_log_stays_as_it_is()
    {
        var log = await PartAsync(".bin", FirstTick, 2);

        Assert.Same(log, SdCardLogFile.Join([log]));
    }

    [Fact]
    public async Task Logs_that_cannot_be_one_recording_are_refused()
    {
        var log = await PartAsync(".bin", FirstTick, 2);
        var otherDevice = await ParseAsync(Bin(FirstTick, 2, SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: Hz, serialNumber: 999)), ".bin");
        var otherClock = await ParseAsync(Bin(FirstTick, 2, SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: Hz / 2)), ".bin");
        var counts = new SdCardLogSession("log.bin", Start, null, log.Samples) { TimestampFrequencyHz = Hz, RawAdcCodesScaled = !log.RawAdcCodesScaled };
        var noClock = new SdCardLogSession("log.bin", Start, null, log.Samples);

        Assert.Throws<ArgumentNullException>(() => SdCardLogFile.Join(null!));
        Assert.Throws<ArgumentException>(() => SdCardLogFile.Join([]));
        Assert.Throws<ArgumentException>(() => SdCardLogFile.Join([log, null!]));
        Assert.Throws<ArgumentException>(() => SdCardLogFile.Join([log, otherDevice]));
        Assert.Throws<ArgumentException>(() => SdCardLogFile.Join([log, otherClock]));
        Assert.Throws<ArgumentException>(() => SdCardLogFile.Join([log, counts]));
        Assert.Throws<ArgumentException>(() => SdCardLogFile.Join([noClock, noClock]));
    }

    private static uint TickAt(double seconds) => unchecked(FirstTick + (uint)(ulong)Math.Round(seconds * Hz));

    private static IEnumerable<double> Seconds(IEnumerable<SdCardLogEntry> entries) =>
        entries.Select(entry => Math.Round((entry.Timestamp - Start).TotalSeconds, 5));

    private static DaqifiOutMessage Status() => SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: Hz);

    private static DaqifiOutMessage Sample(uint tick, float value) =>
        SdCardTestFileBuilder.CreateStreamMessage(tick, analogFloatValues: [value]);

    private static MemoryStream Bin(uint first, int samples, DaqifiOutMessage? status = null)
    {
        var file = new SdCardTestFileBuilder().AddMessage(status ?? Status());
        for (var i = 0; i < samples; i++)
        {
            file.AddMessage(Sample(unchecked(first + (uint)i * Step), i + 1));
        }

        return file.Build();
    }

    private static Task<SdCardLogSession> PartAsync(string extension, uint first, int samples)
    {
        var ticks = Enumerable.Range(0, samples).Select(i => (Tick: unchecked(first + (uint)i * Step), Value: i + 1));
        return ParseAsync(
            extension switch
            {
                ".bin" => Bin(first, samples),
                ".csv" => Text($"# Device: Nyquist 1\n# Serial Number: 3039\n# Timestamp Tick Rate: {Hz} Hz\nain0_ts,ain0_val\n"
                    + string.Concat(ticks.Select(row => $"{row.Tick},{row.Value}.0\n"))),
                _ => Text(string.Concat(ticks.Select(row => $"{{\"ts\":{row.Tick},\"ai\":[{{\"ch\":0,\"val\":{row.Value}.0}}]}}\n"))),
            },
            extension);

        static MemoryStream Text(string text) => new(Encoding.ASCII.GetBytes(text));
    }

    private static Task<SdCardLogSession> ParseAsync(Stream file, string extension, Action<SdCardParseProgress>? progress = null) =>
        SdCardLogFile.ParseAsync(file, "log_20270101_080000" + extension, new SdCardParseOptions
        {
            FallbackTimestampFrequencyHz = Hz,
            Progress = progress == null ? null : new SynchronousProgress<SdCardParseProgress>(progress),
        });
}
