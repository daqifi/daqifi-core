using System;
using System.Collections.Generic;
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

    [Theory]
    [InlineData(100_000_000, 10)] // one byte lost or changed: later than the truth
    [InlineData(-100_000_000, 10)] // earlier
    [InlineData(-1_000_000, 10)]
    [InlineData(2_000_000_000, 10)]
    [InlineData(100_000_000, 49)] // the counter wraps at the sample after the damaged one
    [InlineData(-100_000_000, 50)]
    public void Advance_OneDamagedTickCount_LeavesTheTimeOfEveryOtherSampleRight(int error, int damaged)
    {
        const uint period = 420_000; // 100 Hz at 42 MHz
        var clock = SdCardTimestampReconstructor.ForTimestampFrequency(42_000_000);
        var anchor = DateTime.UnixEpoch;
        const uint first = unchecked(0u - (50 * period) + 1000);

        for (var i = 0; i < 200; i++)
        {
            var raw = unchecked(first + ((uint)i * period) + (i == damaged ? (uint)error : 0u));
            var time = clock.Advance(raw, anchor);
            if (i != damaged)
            {
                Assert.Equal(anchor.AddMilliseconds(i * 10), time);
            }
        }
    }

    [Theory]
    [InlineData(4_294_000_000L)] // ends less than one sample before the counter has gone round
    [InlineData(4_294_967_296L - 1)]
    [InlineData(2_520_000_000L)]
    public void Advance_OneLongPause_IsKept(long pause)
    {
        const uint period = 4_200_000; // 10 Hz at 42 MHz
        var clock = SdCardTimestampReconstructor.ForTimestampFrequency(42_000_000);
        var anchor = DateTime.UnixEpoch;
        for (var i = 0; i < 20; i++)
        {
            var ticks = (i * (long)period) + (i >= 10 ? pause - period : 0);
            Assert.Equal(anchor.AddTicks(ticks * 10 / 42), clock.Advance(unchecked((uint)ticks), anchor));
        }
    }

    [Theory]
    [InlineData("bin", 1, 28)] // no step before it says how long a sample is
    [InlineData("bin", 1, 31)]
    [InlineData("bin", 2, 28)]
    [InlineData("bin", 40, 28)]
    [InlineData("bin", 98, 28)] // one sample from the end
    [InlineData("csv", 1, 28)] // no step before it says how long a sample is
    [InlineData("csv", 1, 31)]
    [InlineData("csv", 2, 28)]
    [InlineData("csv", 40, 28)]
    [InlineData("csv", 98, 28)] // one sample from the end
    [InlineData("json", 1, 28)] // no step before it says how long a sample is
    [InlineData("json", 1, 31)]
    [InlineData("json", 2, 28)]
    [InlineData("json", 40, 28)]
    [InlineData("json", 98, 28)] // one sample from the end
    public async Task ParseAsync_OneDamagedTickCount_DoesNotMoveTheRestOfTheLog(string extension, int damaged, int bit)
    {
        var counters = CountersAt100Hz();
        counters[damaged] ^= 1u << bit;

        var times = await ParseTimesAsync(extension, counters);

        Assert.Equal(100, times.Count);
        for (var i = 0; i < 100; i++)
        {
            if (i != damaged)
            {
                Assert.Equal(DateTime.UnixEpoch.AddMilliseconds(i * 10), times[i]);
            }
        }
    }

    [Theory]
    [InlineData("bin")]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task ParseAsync_DamagedTickCountAfterAMissingSample_DoesNotMoveTheRestOfTheLog(string extension)
    {
        // Damage often costs one sample as a whole and the next one its time.
        var counters = CountersAt100Hz();
        counters[41] ^= 1u << 28;

        var times = await ParseTimesAsync(extension, counters.Where((_, i) => i != 40).ToArray());

        Assert.Equal(DateTime.UnixEpoch.AddMilliseconds(390), times[39]);
        Assert.Equal(DateTime.UnixEpoch.AddMilliseconds(420), times[41]);
        Assert.Equal(DateTime.UnixEpoch.AddMilliseconds(990), times[98]);
    }

    [Theory]
    [InlineData("bin", 1)]
    [InlineData("csv", 1)]
    [InlineData("json", 1)]
    [InlineData("bin", 2)] // the pause is the second step, as after a damaged second count
    [InlineData("csv", 2)]
    [InlineData("json", 2)]
    [InlineData("bin", 50)]
    [InlineData("csv", 50)]
    [InlineData("json", 50)]
    public async Task ParseAsync_PauseThatEndsJustBeforeTheCounterWraps_IsKept(string extension, int firstAfterPause)
    {
        const uint pause = uint.MaxValue - 209_999; // half a sample less than one turn
        var counters = CountersAt100Hz()
            .Select((t, i) => i < firstAfterPause ? t : unchecked(t - 420_000 + pause)).ToArray();

        var times = await ParseTimesAsync(extension, counters);

        for (var i = 0; i < 100; i++)
        {
            var ticks = (i * 420_000L) + (i < firstAfterPause ? 0 : pause - 420_000L);
            Assert.Equal(DateTime.UnixEpoch.AddTicks(ticks * 10 / 42), times[i]);
        }
    }

    [Theory]
    [InlineData("bin", new long[] { 0, 10, 20, 60_020, 120_020, 120_030, 120_040 })] // two pauses that together pass one turn (102 s)
    [InlineData("csv", new long[] { 0, 10, 20, 60_020, 120_020, 120_030, 120_040 })]
    [InlineData("json", new long[] { 0, 10, 20, 60_020, 120_020, 120_030, 120_040 })]
    [InlineData("bin", new long[] { 0, 60_000, 120_000, 120_010, 120_020 })] // at the start, where no step before them is known
    [InlineData("csv", new long[] { 0, 60_000, 120_000, 120_010, 120_020 })]
    [InlineData("json", new long[] { 0, 60_000, 120_000, 120_010, 120_020 })]
    [InlineData("bin", new long[] { 0, 10, 20, 20_020, 80_020, 155_020, 155_030, 155_040 })] // the step before the two is a pause as well
    [InlineData("csv", new long[] { 0, 10, 20, 20_020, 80_020, 155_020, 155_030, 155_040 })]
    [InlineData("json", new long[] { 0, 10, 20, 20_020, 80_020, 155_020, 155_030, 155_040 })]
    [InlineData("bin", new long[] { 0, 10, 20, 60_020, 120_020, 140_020, 140_030, 140_040 })] // the step after them is
    [InlineData("csv", new long[] { 0, 10, 20, 60_020, 120_020, 140_020, 140_030, 140_040 })]
    [InlineData("json", new long[] { 0, 10, 20, 60_020, 120_020, 140_020, 140_030, 140_040 })]
    [InlineData("bin", new long[] { 0, 10, 20, 60_020, 120_020 })] // the log ends with them
    [InlineData("csv", new long[] { 0, 10, 20, 60_020, 120_020 })]
    [InlineData("json", new long[] { 0, 10, 20, 60_020, 120_020 })]
    public async Task ParseAsync_PausesShorterThanATurnOfTheCounter_AreKept(string extension, long[] milliseconds)
    {
        var counters = milliseconds.Select(ms => unchecked((uint)(594_573_857L + (42_000L * ms)))).ToArray();

        var times = await ParseTimesAsync(extension, counters);

        Assert.Equal(milliseconds.Select(ms => DateTime.UnixEpoch.AddMilliseconds(ms)), times);
    }

    [Fact]
    public async Task ParseAsync_OnlySamplesWithoutATickCountAfterADamagedOne_AreNotAllReadAhead()
    {
        const int untimed = 50_000;
        var counters = CountersAt100Hz().Take(3).ToArray();
        counters[1] ^= 1u << 28;
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 42_000_000));
        for (var i = 0; i < counters.Length + untimed; i++)
        {
            var counter = i < counters.Length ? counters[i] : 0;
            builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(counter, analogIntValues: [i % 4_000 + 1]));
        }

        using var stream = builder.Build();
        var session = await SdCardLogFile.ParseAsync(stream, "test.bin", new SdCardParseOptions
        {
            SessionStartTime = DateTime.UnixEpoch,
            BufferSize = 64
        });

        var count = 0;
        await foreach (var sample in session.Samples)
        {
            Assert.Equal(count % 4_000 + 1, sample.AnalogValues[0]);
            count++;
            if (count == 3)
            {
                Assert.True(stream.Position < 2_000, $"{stream.Position} of {stream.Length} bytes were read.");
            }
        }

        Assert.Equal(counters.Length + untimed, count);
    }

    private static uint[] CountersAt100Hz() =>
        Enumerable.Range(0, 100).Select(i => 594_573_857u + ((uint)i * 420_000u)).ToArray();

    private static async Task<List<DateTime>> ParseTimesAsync(string extension, uint[] counters)
    {
        const uint frequency = 42_000_000;
        using var stream = extension switch
        {
            "csv" => SdCardTestCsvFileBuilder.BuildCsvFileSharedTimestamp("Test", "1", frequency,
                counters.Select(t => (t, new[] { 1.0 })).ToArray()),
            "json" => SdCardTestJsonFileBuilder.BuildJsonFile(
                counters.Select(t => (t, new[] { 1.0 }, "")).ToArray()),
            _ => counters.Aggregate(
                new SdCardTestFileBuilder().AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: frequency)),
                (builder, t) => builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(t, analogIntValues: [1]))).Build()
        };
        var session = await SdCardLogFile.ParseAsync(stream, $"test.{extension}", new SdCardParseOptions
        {
            SessionStartTime = DateTime.UnixEpoch,
            FallbackTimestampFrequencyHz = frequency
        });

        var times = new List<DateTime>();
        await foreach (var sample in session.Samples)
        {
            times.Add(sample.Timestamp);
        }

        return times;
    }
}
