using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Daqifi.Core.Device.SdCard;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

public class SdCardTimestampReconstructorTests
{
    [Fact]
    public void ForTimestampFrequency_WithKnownFrequency_ReportsADeviceClock()
    {
        var reconstructor = SdCardTimestampReconstructor.ForTimestampFrequency(50_000_000u);

        Assert.True(reconstructor.HasDeviceClock);
    }

    [Fact]
    public void ForTimestampFrequency_WithUnknownFrequency_ReportsNoDeviceClock()
    {
        // Zero means "the log never said" — it has to land on an unknown tick period rather than
        // dividing by zero and reconstructing every sample at an infinite offset.
        var reconstructor = SdCardTimestampReconstructor.ForTimestampFrequency(0u);

        Assert.False(reconstructor.HasDeviceClock);
        var anchor = DateTime.UnixEpoch;
        Assert.Equal(anchor, reconstructor.Advance(100, anchor));
        Assert.Equal(anchor, reconstructor.Advance(200, anchor));
    }

    [Fact]
    public void Advance_OneSecondOfDeviceTicks_AdvancesOneSecond()
    {
        var reconstructor = SdCardTimestampReconstructor.ForTimestampFrequency(50_000_000u);
        var baseTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(baseTime, reconstructor.Advance(0u, baseTime));

        // One second's worth of ticks at 50 MHz has to reconstruct as one second elapsed.
        var oneSecondLater = reconstructor.Advance(50_000_000u, baseTime);

        Assert.Equal(1.0, (oneSecondLater - baseTime).TotalSeconds, 6);
    }

    [Theory]
    [InlineData("bin")]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task ParseAsync_At100Hz_EverySampleIsExactlyTenMillisecondsApart(string extension)
    {
        // Generate the counter sequence from #1192 with synthetic readings.
        const uint frequency = 42_000_000;
        var counters = Enumerable.Range(0, 1_075).Select(i => 594_573_857u + (uint)i * 420_000u).ToArray();
        var anchor = DateTime.UnixEpoch.AddTicks(123);
        var options = new SdCardParseOptions
        {
            SessionStartTime = anchor,
            FallbackTimestampFrequencyHz = frequency
        };
        using var stream = extension switch
        {
            "csv" => SdCardTestCsvFileBuilder.BuildCsvFileSharedTimestamp("Test", "1", frequency,
                counters.Select(t => (t, new[] { 1.0 })).ToArray()),
            "json" => SdCardTestJsonFileBuilder.BuildJsonFile(
                counters.Select(t => (t, new[] { 1.0 }, "")).ToArray()),
            _ => BuildBinaryLog()
        };
        var session = await SdCardLogFile.ParseAsync(stream, $"test.{extension}", options);

        var index = 0;
        await foreach (var sample in session.Samples)
        {
            Assert.True(sample.HasDeviceTimestamp);
            Assert.Equal(anchor.Kind, sample.Timestamp.Kind);
            Assert.Equal(anchor.AddTicks(index * 100_000L), sample.Timestamp);
            index++;
        }
        Assert.Equal(counters.Length, index);

        MemoryStream BuildBinaryLog()
        {
            var builder = new SdCardTestFileBuilder()
                .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: frequency));
            foreach (var counter in counters)
            {
                builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(counter, analogIntValues: [1]));
            }
            return builder.Build();
        }
    }

    [Fact]
    public void Advance_FractionalPeriodsAcrossWrap_CarriesSubTickTime()
    {
        // A 42 MHz clock advances by 10 DateTime ticks in 42 device ticks.
        var clock = SdCardTimestampReconstructor.ForTimestampFrequency(42_000_000);
        var anchor = DateTime.UnixEpoch.AddTicks(123);
        for (uint i = 0; i <= 42; i++)
        {
            var raw = unchecked(uint.MaxValue - 20 + i);
            Assert.Equal(anchor.AddTicks(i * 10 / 42), clock.Advance(raw, anchor));
        }
    }

    [Fact]
    public void Advance_LongRecording_ConvertsWithoutOverflow()
    {
        // At 42 MHz, scaling the cumulative tick count by 10,000,000 overflows
        // even an unsigned 64-bit intermediate in less than a day.
        var clock = SdCardTimestampReconstructor.ForTimestampFrequency(42_000_000);
        var anchor = DateTime.UnixEpoch;
        uint raw = 1;
        for (var minute = 0; minute <= 24 * 60; minute++)
        {
            Assert.Equal(anchor.AddMinutes(minute), clock.Advance(raw, anchor));
            raw = unchecked(raw + 2_520_000_000u);
        }
    }
}
