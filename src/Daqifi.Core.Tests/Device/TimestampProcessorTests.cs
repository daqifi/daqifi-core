using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Microsoft.Extensions.Time.Testing;

namespace Daqifi.Core.Tests.Device;

public class TimestampProcessorTests
{
    private const string TestDeviceId = "test-device-001";

    #region Constructor Tests

    [Fact]
    public void Constructor_Default_UsesDefaultTickPeriod()
    {
        // Arrange & Act
        var processor = new TimestampProcessor();

        // Assert
        Assert.Equal(TimestampProcessor.DefaultTickPeriod, processor.TickPeriod);
    }

    [Fact]
    public void Constructor_WithCustomTickPeriod_SetsTickPeriod()
    {
        // Arrange
        const double customTickPeriod = 10E-9;

        // Act
        var processor = new TimestampProcessor(customTickPeriod);

        // Assert
        Assert.Equal(customTickPeriod, processor.TickPeriod);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1E-9)]
    [InlineData(-100)]
    public void Constructor_WithInvalidTickPeriod_ThrowsException(double invalidTickPeriod)
    {
        // Arrange, Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimestampProcessor(invalidTickPeriod));
    }

    #endregion

    #region First Message Tests

    [Fact]
    public void ProcessTimestamp_FirstMessage_ReturnsIsFirstMessage()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act
        var result = processor.ProcessTimestamp(TestDeviceId, 1000);

        // Assert
        Assert.True(result.IsFirstMessage);
        Assert.False(result.WasRollover);
        Assert.Equal(0u, result.ClockCyclesBetweenMessages);
        Assert.Equal(0.0, result.SecondsBetweenMessages);
    }

    [Fact]
    public void ProcessTimestamp_FirstMessage_TimestampIsNow()
    {
        // Arrange
        var processor = new TimestampProcessor();
        var before = DateTime.Now;

        // Act
        var result = processor.ProcessTimestamp(TestDeviceId, 1000);
        var after = DateTime.Now;

        // Assert
        Assert.InRange(result.Timestamp, before, after);
    }

    #endregion

    #region Normal Timestamp Processing Tests

    [Fact]
    public void ProcessTimestamp_SecondMessage_CalculatesElapsedTimeCorrectly()
    {
        // Arrange
        var processor = new TimestampProcessor();
        const uint firstTimestamp = 1000;
        const uint secondTimestamp = 50_000_000; // 50 million cycles = 1 second at 20ns tick

        // Act
        var firstResult = processor.ProcessTimestamp(TestDeviceId, firstTimestamp);
        var secondResult = processor.ProcessTimestamp(TestDeviceId, secondTimestamp);

        // Assert
        Assert.False(secondResult.IsFirstMessage);
        Assert.False(secondResult.WasRollover);
        Assert.Equal(secondTimestamp - firstTimestamp, secondResult.ClockCyclesBetweenMessages);

        // Calculate expected seconds: (50_000_000 - 1000) * 20E-9 ≈ 0.99998 seconds
        var expectedSeconds = (secondTimestamp - firstTimestamp) * TimestampProcessor.DefaultTickPeriod;
        Assert.Equal(expectedSeconds, secondResult.SecondsBetweenMessages, precision: 6);
    }

    [Fact]
    public void ProcessTimestamp_MultipleMessages_AccumulatesTimeCorrectly()
    {
        // Arrange
        var processor = new TimestampProcessor();
        const uint ticksPerSecond = 50_000_000; // 1 second at 20ns

        // Act
        var first = processor.ProcessTimestamp(TestDeviceId, 0);
        var second = processor.ProcessTimestamp(TestDeviceId, ticksPerSecond);
        var third = processor.ProcessTimestamp(TestDeviceId, ticksPerSecond * 2);

        // Assert
        var elapsed1to2 = (second.Timestamp - first.Timestamp).TotalSeconds;
        var elapsed2to3 = (third.Timestamp - second.Timestamp).TotalSeconds;

        Assert.Equal(1.0, elapsed1to2, precision: 2);
        Assert.Equal(1.0, elapsed2to3, precision: 2);
    }

    #endregion

    #region Rollover Detection Tests

    [Fact]
    public void ProcessTimestamp_DetectsRollover_WhenTimestampWrapsAround()
    {
        // Arrange
        var processor = new TimestampProcessor();
        const uint nearMax = uint.MaxValue - 1_000_000; // Just under max
        const uint afterRollover = 1_000_000; // Just after rollover

        // Act
        processor.ProcessTimestamp(TestDeviceId, nearMax);
        var result = processor.ProcessTimestamp(TestDeviceId, afterRollover);

        // Assert
        Assert.True(result.WasRollover);
    }

    [Theory]
    [InlineData(uint.MaxValue, 0u, 1u)]
    [InlineData(uint.MaxValue - 1000u, 1000u, 2001u)]
    public void ProcessTimestamp_Rollover_CalculatesCorrectClockCycles(uint previous, uint current, uint expectedCycles)
    {
        var processor = new TimestampProcessor();
        processor.ProcessTimestamp(TestDeviceId, previous);
        var result = processor.ProcessTimestamp(TestDeviceId, current);

        Assert.True(result.WasRollover);
        Assert.Equal(expectedCycles, result.ClockCyclesBetweenMessages);
        Assert.Equal(expectedCycles * TimestampProcessor.DefaultTickPeriod, result.SecondsBetweenMessages);
    }

    [Fact]
    public void ProcessTimestamp_At100Hz_StaysExactlyTenMillisecondsApartAcrossTwoWraps()
    {
        // #1190: the Galaxy A16 capture held 11,869 frames. Choose a starting phase that
        // crosses zero at the same two intervals as the capture (after frames 1,380 and 11,606).
        const uint period = Clock42MHz / 100;
        var counter = uint.MaxValue - 1_379 * period - 100_000u;
        var (processor, _) = Create42MHzProcessor();
        var previous = processor.ProcessTimestamp(TestDeviceId, counter);
        var wraps = 0;
        for (var i = 1; i < 11_869; i++)
        {
            counter = unchecked(counter + period);
            var current = processor.ProcessTimestamp(TestDeviceId, counter);
            if (current.WasRollover) wraps++;
            Assert.Equal(period, current.ClockCyclesBetweenMessages);
            Assert.Equal(TimeSpan.FromMilliseconds(10), current.Timestamp - previous.Timestamp);
            previous = current;
        }
        Assert.Equal(2, wraps);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(3_000)]
    [InlineData(22_000)]
    public void ProcessTimestamp_FractionalIntervals_MatchCumulativeCyclesAcrossWrap(int rate)
    {
        var (processor, _) = Create42MHzProcessor();
        const uint start = uint.MaxValue - 2_000;
        var first = processor.ProcessTimestamp(TestDeviceId, start);
        long previous = 0;
        for (var i = 1; i <= rate; i++)
        {
            // A 42 MHz counter alternates 1909 and 1910 cycles at 22 kHz.
            var cycles = (long)i * Clock42MHz / rate;
            var frame = processor.ProcessTimestamp(TestDeviceId, unchecked((uint)(start + cycles)));
            Assert.Equal(cycles * TimeSpan.TicksPerSecond / Clock42MHz, (frame.Timestamp - first.Timestamp).Ticks);
            Assert.Equal((uint)(cycles - previous), frame.ClockCyclesBetweenMessages);
            Assert.Equal((cycles - previous) / (double)Clock42MHz, frame.SecondsBetweenMessages, 14);
            previous = cycles;
        }
    }

    [Fact]
    public void ProcessTimestamp_LiveAndCardOffsetsAgreeAcrossAWrap()
    {
        var (processor, _) = Create42MHzProcessor();
        var card = SdCardTimestampReconstructor.ForTimestampFrequency(Clock42MHz);
        const uint start = uint.MaxValue - 5_000;
        var anchor = processor.ProcessTimestamp(TestDeviceId, start).Timestamp;
        card.Advance(start, anchor);
        // Start with the longer 22 kHz step and compare fractional offsets on either side
        // of zero. The exact-tick boundary in the SD parser is covered separately by #1192.
        for (var frame = 1; frame <= 10; frame++)
        {
            var cycles = (uint)(frame * 1909 + 1);
            var counter = unchecked(start + cycles);
            var live = processor.ProcessTimestamp(TestDeviceId, counter);
            Assert.Equal(card.Advance(counter, anchor), live.Timestamp);
        }
    }

    [Fact]
    public void ProcessTimestamp_LargeCumulativeCycleCount_DoesNotOverflowTheTickConversion()
    {
        // Seven hours at 42 MHz exceeds long.MaxValue when scaled by TicksPerSecond.
        var (processor, _) = Create42MHzProcessor();
        const int seconds = 7 * 3600;
        var first = processor.ProcessTimestamp(TestDeviceId, 0);
        for (long i = 1; i <= seconds; i++)
        {
            var frame = processor.ProcessTimestamp(TestDeviceId, unchecked((uint)(Clock42MHz * i)));
            Assert.Equal(i * TimeSpan.TicksPerSecond, (frame.Timestamp - first.Timestamp).Ticks);
        }
    }

    [Fact]
    public void ProcessTimestamp_FractionalOutOfOrderStep_RestoresTheEarlierTimestamp()
    {
        var (processor, _) = Create42MHzProcessor();
        var anchor = processor.ProcessTimestamp(TestDeviceId, 100).Timestamp;
        var earlier = processor.ProcessTimestamp(TestDeviceId, 106).Timestamp;
        var later = processor.ProcessTimestamp(TestDeviceId, 109).Timestamp;
        Assert.Equal(anchor.AddTicks(1), earlier);
        Assert.Equal(anchor.AddTicks(2), later);

        var reordered = processor.ProcessTimestamp(TestDeviceId, 106);
        Assert.Equal(earlier, reordered.Timestamp);
        Assert.Equal(3u, reordered.ClockCyclesBetweenMessages);
        Assert.Equal(-3.0 / Clock42MHz, reordered.SecondsBetweenMessages, 14);
        Assert.Equal(anchor.AddTicks(-1), processor.ProcessTimestamp(TestDeviceId, 95).Timestamp);
        Assert.Equal(later, processor.ProcessTimestamp(TestDeviceId, 109).Timestamp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reset_DiscardsFractionalTimeAndKeepsClock(bool allDevices)
    {
        var (processor, _) = Create42MHzProcessor();
        processor.ProcessTimestamp(TestDeviceId, 0);
        processor.ProcessTimestamp(TestDeviceId, 4);
        if (allDevices) processor.ResetAll();
        else processor.Reset(TestDeviceId);

        var start = processor.ProcessTimestamp(TestDeviceId, 100);
        Assert.True(start.IsFirstMessage);
        Assert.False(start.UsedFallbackTickPeriod);
        Assert.Equal(start.Timestamp, processor.ProcessTimestamp(TestDeviceId, 101).Timestamp);
        Assert.Equal(start.Timestamp.AddTicks(1), processor.ProcessTimestamp(TestDeviceId, 105).Timestamp);
    }

    [Theory]
    [InlineData(TimestampProcessor.DefaultTickPeriod, 5, 1)]
    [InlineData(1.25e-7, 4, 5)]
    [InlineData(1.625e-7, 8, 13)]
    public void ProcessTimestamp_FallbackAlsoAccumulatesFractions(double period, int steps, int ticks)
    {
        var processor = new TimestampProcessor(period);
        var first = processor.ProcessTimestamp(TestDeviceId, 0);
        for (uint i = 1; i < steps; i++) processor.ProcessTimestamp(TestDeviceId, i);
        var last = processor.ProcessTimestamp(TestDeviceId, (uint)steps);
        Assert.True(last.UsedFallbackTickPeriod);
        Assert.Equal(first.Timestamp.AddTicks(ticks), last.Timestamp);
    }

    [Fact]
    public void SetTimestampFrequency_ReanchorsOnlyWhenTheClockChanges()
    {
        var processor = new TimestampProcessor();
        var first = processor.ProcessTimestamp(TestDeviceId, 0);
        var fallback = processor.ProcessTimestamp(TestDeviceId, 100);
        Assert.Equal(first.Timestamp.AddTicks(20), fallback.Timestamp);
        processor.SetTimestampFrequency(TestDeviceId, Clock42MHz);
        processor.ProcessTimestamp(TestDeviceId, 104);
        processor.SetTimestampFrequency(TestDeviceId, Clock42MHz);
        var configured = processor.ProcessTimestamp(TestDeviceId, 121);
        Assert.Equal(fallback.Timestamp.AddTicks(5), configured.Timestamp);
        processor.SetTimestampFrequency(TestDeviceId, 0);
        Assert.Equal(configured.Timestamp.AddTicks(1), processor.ProcessTimestamp(TestDeviceId, 126).Timestamp);
    }

    [Fact]
    public void ProcessTimestamp_Rollover_CalculatesCorrectTime()
    {
        // Arrange
        var processor = new TimestampProcessor();
        const uint nearMax = uint.MaxValue - 25_000_000; // 0.5 seconds before max
        const uint afterRollover = 25_000_000; // 0.5 seconds after rollover
        // Total: ~1 second

        // Act
        processor.ProcessTimestamp(TestDeviceId, nearMax);
        var result = processor.ProcessTimestamp(TestDeviceId, afterRollover);

        // Assert
        // Expected: (uint.MaxValue - nearMax + afterRollover + 1) * 20E-9 ≈ 1.0 seconds
        Assert.True(result.WasRollover);
        Assert.InRange(result.SecondsBetweenMessages, 0.9, 1.1);
    }

    #endregion

    #region Forward Step Or Out-Of-Order Frame Across The Wrap

    [Fact]
    public void ProcessTimestamp_OutOfOrderFrame_NoHostTime_GivesNegativeStep()
    {
        // At 20ns tick, one counter period is ~85.9 s. Going from 1B to 100M "forward" across
        // the wrap would be ~67.9 s, which is more than half a period. With no host time between
        // the frames, the step back (~18 s) is the closer reading.
        var clock = new FakeTimeProvider();
        var processor = new TimestampProcessor(TimestampProcessor.DefaultTickPeriod, clock);
        const uint firstTimestamp = 1_000_000_000u;
        const uint secondTimestamp = 100_000_000u;

        processor.ProcessTimestamp(TestDeviceId, firstTimestamp);
        var result = processor.ProcessTimestamp(TestDeviceId, secondTimestamp);

        Assert.True(result.WasRollover);
        Assert.Equal(-(firstTimestamp - secondTimestamp) * TimestampProcessor.DefaultTickPeriod,
            result.SecondsBetweenMessages, 9);
    }

    [Fact]
    public void ProcessTimestamp_ValidRollover_PositiveTimeWhenUnder10Seconds()
    {
        // Arrange
        var processor = new TimestampProcessor();
        // Set up a valid rollover scenario that yields < 10 seconds
        const uint nearMax = uint.MaxValue - 50_000_000; // 1 second before max
        const uint afterRollover = 50_000_000; // 1 second after rollover

        // Act
        processor.ProcessTimestamp(TestDeviceId, nearMax);
        var result = processor.ProcessTimestamp(TestDeviceId, afterRollover);

        // Assert
        Assert.True(result.WasRollover);
        Assert.True(result.SecondsBetweenMessages > 0);
        Assert.InRange(result.SecondsBetweenMessages, 1.5, 2.5); // Approximately 2 seconds
    }

    // Issue #1090. At the 42 MHz clock of current firmware one counter period is
    // 2^32 / 42e6 = 102.26 s. A real 15 s gap across the wrap used to read as a step back of
    // 102.26 - 15.05 = 87.21 s, and every later sample was a full period early.
    private const uint Clock42MHz = 42_000_000;

    private static uint Ticks42MHz(double seconds) => (uint)Math.Round(seconds * Clock42MHz);

    private static (TimestampProcessor Processor, FakeTimeProvider Clock) Create42MHzProcessor()
    {
        var clock = new FakeTimeProvider();
        var processor = new TimestampProcessor(TimestampProcessor.DefaultTickPeriod, clock);
        processor.SetTimestampFrequency(TestDeviceId, Clock42MHz);
        return (processor, clock);
    }

    [Fact]
    public void ProcessTimestamp_RealFifteenSecondGapAcrossWrap_At42MHz_GivesForwardStep()
    {
        var (processor, clock) = Create42MHzProcessor();
        var beforeWrap = uint.MaxValue - Ticks42MHz(0.05);
        var afterWrap = Ticks42MHz(15.0);

        var first = processor.ProcessTimestamp(TestDeviceId, beforeWrap);
        clock.Advance(TimeSpan.FromSeconds(15.05));
        var second = processor.ProcessTimestamp(TestDeviceId, afterWrap);

        Assert.True(second.WasRollover);
        Assert.InRange(second.SecondsBetweenMessages, 15.04, 15.06);
        Assert.InRange((second.Timestamp - first.Timestamp).TotalSeconds, 15.04, 15.06);
    }

    [Fact]
    public void ProcessTimestamp_FifteenSecondGapAcrossWrap_FramesInOneBurst_StillGivesForwardStep()
    {
        // The frames on both sides of a device-side gap can reach the host in one burst (for
        // example, from a transmit buffer), so the host time between them is about zero. A
        // forward step of less than half a period is still the closer reading.
        var (processor, _) = Create42MHzProcessor();

        processor.ProcessTimestamp(TestDeviceId, uint.MaxValue - Ticks42MHz(0.05));
        var second = processor.ProcessTimestamp(TestDeviceId, Ticks42MHz(15.0));

        Assert.True(second.WasRollover);
        Assert.InRange(second.SecondsBetweenMessages, 15.04, 15.06);
    }

    [Fact]
    public void ProcessTimestamp_SeventySecondGapAcrossWrap_HostTimeAgrees_GivesForwardStep()
    {
        // 70 s is more than half the 102.26 s period, so only the host clock can show that
        // this is a real forward step and not a 32.26 s step back.
        var (processor, clock) = Create42MHzProcessor();

        processor.ProcessTimestamp(TestDeviceId, uint.MaxValue - Ticks42MHz(1.0));
        clock.Advance(TimeSpan.FromSeconds(70));
        var second = processor.ProcessTimestamp(TestDeviceId, Ticks42MHz(69.0));

        Assert.True(second.WasRollover);
        Assert.Equal(Ticks42MHz(70) + 1, second.ClockCyclesBetweenMessages);
        Assert.InRange(second.SecondsBetweenMessages, 69.99, 70.01);
    }

    [Fact]
    public void ProcessTimestamp_SeventySecondForwardReading_NoHostTime_GivesNegativeStep()
    {
        // The same counter values with no host time between the frames: the step back of
        // 102.26 - 70 = 32.26 s is the closer reading, so this is an out-of-order frame.
        var (processor, _) = Create42MHzProcessor();

        processor.ProcessTimestamp(TestDeviceId, uint.MaxValue - Ticks42MHz(1.0));
        var second = processor.ProcessTimestamp(TestDeviceId, Ticks42MHz(69.0));

        Assert.True(second.WasRollover);
        Assert.InRange(second.SecondsBetweenMessages, -32.27, -32.25);
    }

    /// <summary>
    /// A stream at 100 Hz, then a stall of the transport of <paramref name="stallSeconds"/>, then
    /// the frames the board had buffered, which arrive in one burst. Leaves the counter
    /// <paramref name="beforeWrapSeconds"/> before its wrap.
    /// </summary>
    private static (TimestampProcessor Processor, TimestampResult Last, uint Counter) StallThenBurst(
        double stallSeconds, double beforeWrapSeconds)
    {
        var (processor, clock) = Create42MHzProcessor();
        var step = Ticks42MHz(0.01);
        var counter = uint.MaxValue - Ticks42MHz(beforeWrapSeconds) - 150 * step + 1;
        var last = processor.ProcessTimestamp(TestDeviceId, counter);
        for (var i = 0; i < 150; i++)
        {
            clock.Advance(i < 100 ? TimeSpan.FromSeconds(0.01) : i == 100 ? TimeSpan.FromSeconds(stallSeconds) : TimeSpan.Zero);
            last = processor.ProcessTimestamp(TestDeviceId, counter += step);
            Assert.InRange(last.SecondsBetweenMessages, 0.0099, 0.0101);
        }

        return (processor, last, counter);
    }

    [Theory]
    [InlineData(52)]
    [InlineData(70)]
    [InlineData(100)]
    public void ProcessTimestamp_GapAcrossWrapInTheBurstAfterALongStall_GivesForwardStep(double gapSeconds)
    {
        // The board drops frames while the transport is stalled, and the frames on both sides of
        // that gap arrive in one burst, with no host time between them. The host time shows in the
        // stall before the burst: the device time is 180 s behind it, so the counter went on.
        var (processor, last, counter) = StallThenBurst(stallSeconds: 180, beforeWrapSeconds: 1);

        var afterGap = processor.ProcessTimestamp(TestDeviceId, unchecked(counter + Ticks42MHz(gapSeconds)));

        Assert.True(afterGap.WasRollover);
        Assert.InRange((afterGap.Timestamp - last.Timestamp).TotalSeconds, gapSeconds - 0.001, gapSeconds + 0.001);
        Assert.InRange(afterGap.SecondsBetweenMessages, gapSeconds - 0.001, gapSeconds + 0.001);
    }

    [Theory]
    [InlineData(110, 0)]       // the first frame after the pause is a live one
    [InlineData(110, 50)]      // buffered frames from before the gap arrive first
    [InlineData(300, 50)]
    [InlineData(28_800, 0)]    // a computer that slept for a night
    [InlineData(28_800, 50)]
    public void ProcessTimestamp_PauseLongerThanTheCounterPeriod_KeepsTheLaterSamplesAtTheirTime(double pauseSeconds, int buffered)
    {
        var (processor, clock) = Create42MHzProcessor();
        var step = Ticks42MHz(0.01);
        uint counter = 1_000_000;
        var first = processor.ProcessTimestamp(TestDeviceId, counter);
        var last = first;

        TimestampResult Next(double hostSeconds, double deviceSeconds)
        {
            clock.Advance(TimeSpan.FromSeconds(hostSeconds));
            counter = unchecked(counter + (uint)(ulong)(deviceSeconds * 42_000_000));
            return last = processor.ProcessTimestamp(TestDeviceId, counter);
        }

        for (var i = 0; i < 100; i++) Next(0.01, 0.01);
        for (var i = 0; i < buffered; i++) Next(i == 0 ? pauseSeconds : 0, 0.01);
        Next(buffered == 0 ? pauseSeconds : 0, pauseSeconds - buffered * 0.01);
        for (var i = 0; i < 300; i++) Next(0.01, 0.01);

        Assert.InRange((last.Timestamp - first.Timestamp).TotalSeconds, pauseSeconds + 3.999, pauseSeconds + 4.001);
    }

    [Theory]
    [InlineData(1.0, 4, 103.0)]  // the counter moved by 0.74 s, less than a usual step
    [InlineData(1.0, 0, 110.0)]  // the pause comes right after the first frame, so no step is usual yet
    [InlineData(0.01, 100, 102.3)]
    public void ProcessTimestamp_LongPauseWithASmallRemainder_KeepsTheLaterSamplesAtTheirTime(double stepSeconds, int framesBefore, double pauseSeconds)
    {
        var (processor, clock) = Create42MHzProcessor();
        uint counter = 1_000_000;
        var first = processor.ProcessTimestamp(TestDeviceId, counter);
        TimestampResult Next(double seconds)
        {
            clock.Advance(TimeSpan.FromSeconds(seconds));
            counter = unchecked(counter + (uint)(ulong)(seconds * 42_000_000));
            return processor.ProcessTimestamp(TestDeviceId, counter);
        }

        for (var i = 0; i < framesBefore; i++) Next(stepSeconds);
        var last = Next(pauseSeconds);
        for (var i = 0; i < 300; i++) last = Next(stepSeconds);

        var all = pauseSeconds + (framesBefore + 300) * stepSeconds;
        Assert.InRange((last.Timestamp - first.Timestamp).TotalSeconds, all - 0.001, all + 0.001);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]   // with buffered frames before the gap
    public void ProcessTimestamp_LongPauseThatLooksLikeAUsualStep_KeepsTheLaterSamplesAtTheirTime(int buffered)
    {
        var (processor, clock) = Create42MHzProcessor();
        uint counter = 1_000_000;
        var first = processor.ProcessTimestamp(TestDeviceId, counter);
        var last = first;
        var gapSeconds = 4_294_967_296.0 / 42_000_000 + 1.0;
        void Next(double hostSeconds)
        {
            clock.Advance(TimeSpan.FromSeconds(hostSeconds));
            counter = unchecked(counter + Ticks42MHz(1.0));
            last = processor.ProcessTimestamp(TestDeviceId, counter);
        }

        for (var i = 0; i < 5; i++) Next(1.0);
        for (var i = 0; i < buffered; i++) Next(i == 0 ? gapSeconds + buffered : 0);
        Next(buffered == 0 ? gapSeconds : 0);
        for (var i = 0; i < 10; i++) Next(1.0);

        Assert.InRange((last.Timestamp - first.Timestamp).TotalSeconds, gapSeconds + buffered + 14.999, gapSeconds + buffered + 15.001);
    }

    [Theory]
    [InlineData(51, 47)]   // after the first gap, the rest of the pause looks like one counter period
    [InlineData(47, 51)]
    [InlineData(100.7, 48)]
    public void ProcessTimestamp_PauseInSeveralGaps_AddsNoPeriods(double firstGapSeconds, double secondGapSeconds)
    {
        // Seen on a board: the program stood still for 150 s, and the computer and the board let small pieces through.
        var (processor, clock) = Create42MHzProcessor();
        uint counter = 1_000_000;
        var first = processor.ProcessTimestamp(TestDeviceId, counter);
        var last = first;
        void Next(double hostSeconds, double deviceSeconds)
        {
            clock.Advance(TimeSpan.FromSeconds(hostSeconds));
            counter = unchecked(counter + (uint)(ulong)(deviceSeconds * 42_000_000));
            last = processor.ProcessTimestamp(TestDeviceId, counter);
        }

        for (var i = 0; i < 100; i++) Next(0.01, 0.01);
        Next(150, firstGapSeconds);
        for (var i = 0; i < 20; i++) Next(0, 0.01);
        Next(0, secondGapSeconds);
        var rest = 150 - firstGapSeconds - secondGapSeconds - 0.2;
        for (var i = 0; i < 100; i++) Next(0, rest / 100);
        for (var i = 0; i < 500; i++) Next(0.01, 0.01);

        Assert.InRange((last.Timestamp - first.Timestamp).TotalSeconds, 155.999, 156.001);
    }

    [Fact]
    public void ProcessTimestamp_TwoPausesBeforeTheBufferedFrames_AddNoPeriods()
    {
        // After the second pause, about one counter period is missing. The board has all of it in its buffer.
        var (processor, clock) = Create42MHzProcessor();
        uint counter = 1_000_000;
        var first = processor.ProcessTimestamp(TestDeviceId, counter);
        var last = first;
        for (var i = 0; i < 400; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(i switch { 5 => 60, 6 => 45, < 110 and > 6 => 0, _ => 1 }));
            last = processor.ProcessTimestamp(TestDeviceId, counter = unchecked(counter + Ticks42MHz(1.0)));
        }

        Assert.InRange((last.Timestamp - first.Timestamp).TotalSeconds, 399.999, 400.001);
    }

    [Fact]
    public void ProcessTimestamp_SleepThatTheMonotonicClockMissed_KeepsTheLaterSamplesAtTheirTime()
    {
        // The monotonic clock of a Mac or a Linux computer stands still while the computer sleeps.
        var clock = new SteppedClock();
        var processor = new TimestampProcessor(TimestampProcessor.DefaultTickPeriod, clock);
        processor.SetTimestampFrequency(TestDeviceId, 42_000_000);
        uint counter = 1_000_000;
        var first = processor.ProcessTimestamp(TestDeviceId, counter);
        var last = first;
        for (var i = 1; i <= 600; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(0.01));
            var seconds = 0.01;
            if (i == 200) (clock.Step, seconds) = (TimeSpan.FromSeconds(600), 600.01);
            last = processor.ProcessTimestamp(TestDeviceId, counter = unchecked(counter + (uint)(ulong)(seconds * 42_000_000)));
        }

        Assert.InRange((last.Timestamp - first.Timestamp).TotalSeconds, 605.999, 606.001);
    }

    [Theory]
    [InlineData(1, 0.01, 0)]
    [InlineData(1, 0.05, 101)]    // some frames are lost right after the clock was set
    [InlineData(1, 0.05, 200)]
    [InlineData(1, 0.05, 1_500)]
    [InlineData(10, 0.05, 200)]   // the transport delivers ten frames at a time
    public void ProcessTimestamp_StepOfTheWallClock_IsNoPause(int batch, double lossSeconds, int lossAt)
    {
        // A computer without a clock battery gets its time from the network some time after the start. The step is chosen
        // so that it fits whole counter periods.
        var clock = new SteppedClock();
        var processor = new TimestampProcessor(TimestampProcessor.DefaultTickPeriod, clock);
        processor.SetTimestampFrequency(TestDeviceId, 42_000_000);
        uint counter = 1_000_000;
        var first = processor.ProcessTimestamp(TestDeviceId, counter);
        var last = first;
        var (waiting, all) = (0.0, 0.0);
        for (var i = 1; i <= 2_000; i++)
        {
            if (i == 105) clock.Step = TimeSpan.FromSeconds(10 * 4_294_967_296.0 / 42_000_000);
            var seconds = i == lossAt ? lossSeconds : 0.01;
            (waiting, all) = (waiting + seconds, all + seconds);
            if (i % batch == 0)
            {
                clock.Advance(TimeSpan.FromSeconds(waiting));
                waiting = 0;
            }

            last = processor.ProcessTimestamp(TestDeviceId, counter += Ticks42MHz(seconds));
        }

        Assert.InRange((last.Timestamp - first.Timestamp).TotalSeconds, all - 0.001, all + 0.001);
    }

    /// <summary>A wall clock that can be set while the monotonic one runs on.</summary>
    private sealed class SteppedClock : FakeTimeProvider
    {
        public TimeSpan Step { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Step;

        // The base class takes its time stamps from GetUtcNow.
        public override long GetTimestamp() => base.GetUtcNow().Ticks;
    }

    [Theory]
    [InlineData(180, 0.002)] // an old frame in the burst after a long stall
    [InlineData(180, 0.9)]
    [InlineData(5, 20.0)]    // a short stall cannot hide a gap of 82 s
    [InlineData(0, 20.0)]
    public void ProcessTimestamp_OlderFrameInABurst_StillGivesNegativeStep(double stallSeconds, double olderSeconds)
    {
        var (processor, last, counter) = StallThenBurst(stallSeconds, beforeWrapSeconds: 1);

        var older = processor.ProcessTimestamp(TestDeviceId, counter - Ticks42MHz(olderSeconds));

        Assert.InRange((older.Timestamp - last.Timestamp).TotalSeconds, -olderSeconds - 0.001, -olderSeconds + 0.001);
    }

    [Fact]
    public void ProcessTimestamp_OlderFrame_LongAfterTheStart_StillGivesNegativeStep()
    {
        // The time that the stream already lasts is no lag: the host and the device both saw it pass.
        var (processor, clock) = Create42MHzProcessor();
        var counter = 2_000_000_000u;
        var last = processor.ProcessTimestamp(TestDeviceId, counter);
        for (var i = 0; i < 20; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            last = processor.ProcessTimestamp(TestDeviceId, unchecked(counter += Ticks42MHz(10)));
        }

        var older = processor.ProcessTimestamp(TestDeviceId, unchecked(counter - Ticks42MHz(20)));

        Assert.InRange((older.Timestamp - last.Timestamp).TotalSeconds, -20.001, -19.999);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.001)]
    [InlineData(1.0)]
    public void ProcessTimestamp_OutOfOrderFrame_At42MHz_GivesNegativeStep(double hostElapsedSeconds)
    {
        // This frame is 2 ms older than the previous one: it arrived out of order. The lower
        // counter value looks like a wrap, and the forward reading would be 102.26 s.
        var (processor, clock) = Create42MHzProcessor();
        const uint previous = 2_000_000_000;

        processor.ProcessTimestamp(TestDeviceId, previous);
        clock.Advance(TimeSpan.FromSeconds(hostElapsedSeconds));
        var second = processor.ProcessTimestamp(TestDeviceId, previous - Ticks42MHz(0.002));

        Assert.True(second.WasRollover);
        Assert.Equal(Ticks42MHz(0.002), second.ClockCyclesBetweenMessages);
        Assert.InRange(second.SecondsBetweenMessages, -0.0021, -0.0019);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProcessTimestamp_ReplayOfIssue1090Session_GivesMonotonicTimes(bool hostSeesTheStalls)
    {
        // The issue's sequence at 1000 Hz: a 15.054 s stall that does not wrap, 202 frames,
        // then a 15.05 s stall across the wrap. The counter starts 20 s of device time before
        // the wrap, so the wrap falls inside the second stall. Run once with the host clock
        // following the stalls and once with every frame arriving with no host time between.
        var (processor, clock) = Create42MHzProcessor();
        var counter = uint.MaxValue - Ticks42MHz(20.0) + 1;
        var deviceSeconds = 0.0;
        var hostSeconds = 0.0;
        var results = new List<TimestampResult>();

        void Step(double seconds)
        {
            counter = unchecked(counter + Ticks42MHz(seconds));
            deviceSeconds += seconds;
            if (hostSeesTheStalls || seconds < 1)
            {
                clock.Advance(TimeSpan.FromSeconds(seconds));
                hostSeconds += seconds;
            }

            results.Add(processor.ProcessTimestamp(TestDeviceId, counter));
        }

        results.Add(processor.ProcessTimestamp(TestDeviceId, counter));
        for (var i = 0; i < 200; i++) Step(0.001);
        Step(15.054);
        for (var i = 0; i < 202; i++) Step(0.001);
        Step(15.05);
        for (var i = 0; i < 200; i++) Step(0.001);

        Assert.Contains(results, r => r.WasRollover);
        for (var i = 1; i < results.Count; i++)
        {
            Assert.True(results[i].SecondsBetweenMessages >= 0,
                $"Frame {i} stepped back by {results[i].SecondsBetweenMessages} s.");
            Assert.True(results[i].Timestamp >= results[i - 1].Timestamp, $"Frame {i} is not monotonic.");
        }

        var span = (results[^1].Timestamp - results[0].Timestamp).TotalSeconds;
        Assert.InRange(span, deviceSeconds * 0.99, deviceSeconds * 1.01);
        if (hostSeesTheStalls)
        {
            // The acceptance figure in the issue: the session span equals the wall-clock span
            // within 1 %.
            Assert.InRange(span, hostSeconds * 0.99, hostSeconds * 1.01);
        }
    }

    [Theory]
    [InlineData(10.0, 0.0, true)]       // under half a period: forward even with no host time
    [InlineData(51.0, 0.0, true)]
    [InlineData(52.0, 0.0, false)]      // over half a period with no host time: out of order
    [InlineData(52.0, 2.0, true)]       // host time makes the forward reading the closer one
    [InlineData(102.0, 0.5, false)]     // a 0.26 s step back beats a 102 s step forward
    [InlineData(102.0, 102.0, true)]    // a real gap of almost a full period
    [InlineData(30.0, 500.0, true)]     // host time past the forward step always favours forward
    [InlineData(60.0, -5.0, false)]     // a negative host elapsed time counts as zero
    public void IsForwardStepAcrossWrap_PicksTheReadingCloserToHostTime(
        double forwardSeconds, double hostElapsedSeconds, bool expectedForward)
    {
        const double period = 102.0;

        Assert.Equal(expectedForward,
            TimestampProcessor.IsForwardStepAcrossWrap(forwardSeconds, period, hostElapsedSeconds));
    }

    #endregion

    #region Multi-Device Tests

    [Fact]
    public void ProcessTimestamp_MultipleDevices_TrackedIndependently()
    {
        // Arrange
        var processor = new TimestampProcessor();
        const string device1 = "device-001";
        const string device2 = "device-002";

        // Act
        var device1First = processor.ProcessTimestamp(device1, 1000);
        var device2First = processor.ProcessTimestamp(device2, 2000);
        var device1Second = processor.ProcessTimestamp(device1, 50_000_000);
        var device2Second = processor.ProcessTimestamp(device2, 100_000_000);

        // Assert
        Assert.True(device1First.IsFirstMessage);
        Assert.True(device2First.IsFirstMessage);
        Assert.False(device1Second.IsFirstMessage);
        Assert.False(device2Second.IsFirstMessage);

        // Device 1: 50M - 1K cycles
        Assert.Equal(50_000_000u - 1000u, device1Second.ClockCyclesBetweenMessages);
        // Device 2: 100M - 2K cycles
        Assert.Equal(100_000_000u - 2000u, device2Second.ClockCyclesBetweenMessages);
    }

    [Fact]
    public void ProcessTimestamp_MultipleDevices_ResetOneDoesNotAffectOther()
    {
        // Arrange
        var processor = new TimestampProcessor();
        const string device1 = "device-001";
        const string device2 = "device-002";

        processor.ProcessTimestamp(device1, 1000);
        processor.ProcessTimestamp(device2, 2000);

        // Act
        processor.Reset(device1);
        var device1AfterReset = processor.ProcessTimestamp(device1, 5000);
        var device2AfterReset = processor.ProcessTimestamp(device2, 50_000_000);

        // Assert
        Assert.True(device1AfterReset.IsFirstMessage); // Reset, so first message
        Assert.False(device2AfterReset.IsFirstMessage); // Not reset, continues
    }

    #endregion

    #region Reset Tests

    [Fact]
    public void Reset_ClearsDeviceState()
    {
        // Arrange
        var processor = new TimestampProcessor();
        processor.ProcessTimestamp(TestDeviceId, 1000);
        processor.ProcessTimestamp(TestDeviceId, 2000);

        // Act
        processor.Reset(TestDeviceId);
        var resultAfterReset = processor.ProcessTimestamp(TestDeviceId, 3000);

        // Assert
        Assert.True(resultAfterReset.IsFirstMessage);
    }

    [Fact]
    public void Reset_NonExistentDevice_DoesNotThrow()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act & Assert
        var exception = Record.Exception(() => processor.Reset("non-existent-device"));
        Assert.Null(exception);
    }

    [Fact]
    public void ResetAll_ClearsAllDeviceStates()
    {
        // Arrange
        var processor = new TimestampProcessor();
        processor.ProcessTimestamp("device-001", 1000);
        processor.ProcessTimestamp("device-002", 2000);
        processor.ProcessTimestamp("device-003", 3000);

        // Act
        processor.ResetAll();

        // Assert
        Assert.True(processor.ProcessTimestamp("device-001", 4000).IsFirstMessage);
        Assert.True(processor.ProcessTimestamp("device-002", 5000).IsFirstMessage);
        Assert.True(processor.ProcessTimestamp("device-003", 6000).IsFirstMessage);
    }

    #endregion

    #region Thread Safety Tests

    [Fact]
    public async Task ProcessTimestamp_IsThreadSafe()
    {
        // Arrange
        var processor = new TimestampProcessor();
        var tasks = new List<Task>();
        var results = new System.Collections.Concurrent.ConcurrentBag<TimestampResult>();

        // Act - Process 100 timestamps in parallel on the same device
        for (int i = 0; i < 100; i++)
        {
            var timestamp = (uint)(i * 1000);
            tasks.Add(Task.Run(() =>
            {
                var result = processor.ProcessTimestamp(TestDeviceId, timestamp);
                results.Add(result);
            }));
        }

        await Task.WhenAll(tasks.ToArray());

        // Assert - All tasks completed without exception
        Assert.Equal(100, results.Count);
        Assert.Single(results, r => r.IsFirstMessage); // Only one first message
    }

    [Fact]
    public async Task ProcessTimestamp_MultipleDevicesInParallel_IsThreadSafe()
    {
        // Arrange
        var processor = new TimestampProcessor();
        var tasks = new List<Task>();
        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, List<TimestampResult>>();

        // Act - Process timestamps for 10 devices in parallel
        for (int deviceNum = 0; deviceNum < 10; deviceNum++)
        {
            var deviceId = $"device-{deviceNum:D3}";
            results[deviceId] = new List<TimestampResult>();

            for (int msgNum = 0; msgNum < 10; msgNum++)
            {
                var timestamp = (uint)(msgNum * 1_000_000);
                var localDeviceId = deviceId;
                tasks.Add(Task.Run(() =>
                {
                    var result = processor.ProcessTimestamp(localDeviceId, timestamp);
                    lock (results[localDeviceId])
                    {
                        results[localDeviceId].Add(result);
                    }
                }));
            }
        }

        await Task.WhenAll(tasks.ToArray());

        // Assert - All devices have 10 results
        Assert.Equal(10, results.Count);
        foreach (var deviceResults in results.Values)
        {
            Assert.Equal(10, deviceResults.Count);
        }
    }

    #endregion

    #region Null Parameter Tests

    [Fact]
    public void ProcessTimestamp_NullDeviceId_ThrowsArgumentNullException()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => processor.ProcessTimestamp(null!, 1000));
    }

    [Fact]
    public void Reset_NullDeviceId_ThrowsArgumentNullException()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => processor.Reset(null!));
    }

    #endregion

    #region Device Timestamp Frequency Tests

    [Fact]
    public void DefaultTimestampFrequencyHz_MatchesDefaultTickPeriod()
    {
        Assert.Equal(TimestampProcessor.DefaultTickPeriod, 1.0 / TimestampProcessor.DefaultTimestampFrequencyHz);
    }

    [Fact]
    public void SetTimestampFrequency_NonDefaultFrequency_ScalesElapsedTimeCorrectly()
    {
        // Arrange - a device whose timestamp timer runs at 10MHz instead of 50MHz
        var processor = new TimestampProcessor();
        const uint deviceFrequency = 10_000_000;
        processor.SetTimestampFrequency(TestDeviceId, deviceFrequency);

        // Act - 10 million cycles at 10MHz = exactly 1 second
        processor.ProcessTimestamp(TestDeviceId, 0);
        var result = processor.ProcessTimestamp(TestDeviceId, deviceFrequency);

        // Assert - at the hardcoded 50MHz default this would (incorrectly) be 0.2 seconds
        Assert.Equal(1.0, result.SecondsBetweenMessages, precision: 6);
    }

    [Fact]
    public void SetTimestampFrequency_ZeroFrequency_RevertsToFallbackTickPeriod()
    {
        // Arrange
        var processor = new TimestampProcessor();
        processor.SetTimestampFrequency(TestDeviceId, 10_000_000);

        // Act - zero means unknown/unreported (e.g., older firmware)
        processor.SetTimestampFrequency(TestDeviceId, 0);

        // Assert
        Assert.Equal(TimestampProcessor.DefaultTickPeriod, processor.GetTickPeriod(TestDeviceId));
    }

    [Fact]
    public void GetTickPeriod_NoFrequencySet_ReturnsFallbackTickPeriod()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act & Assert
        Assert.Equal(processor.TickPeriod, processor.GetTickPeriod(TestDeviceId));
    }

    [Fact]
    public void SetTimestampFrequency_OnlyAffectsSpecifiedDevice()
    {
        // Arrange
        var processor = new TimestampProcessor();
        const string device1 = "device-001";
        const string device2 = "device-002";

        // Act - device1 runs at 1MHz, device2 stays at the 50MHz default
        processor.SetTimestampFrequency(device1, 1_000_000);

        processor.ProcessTimestamp(device1, 0);
        processor.ProcessTimestamp(device2, 0);
        var result1 = processor.ProcessTimestamp(device1, 1_000_000);
        var result2 = processor.ProcessTimestamp(device2, 1_000_000);

        // Assert
        Assert.Equal(1.0, result1.SecondsBetweenMessages, precision: 6);
        Assert.Equal(1_000_000 * TimestampProcessor.DefaultTickPeriod, result2.SecondsBetweenMessages, precision: 6);
    }

    [Fact]
    public void SetTimestampFrequency_MidStream_AppliesToSubsequentMessages()
    {
        // Arrange
        var processor = new TimestampProcessor();
        processor.ProcessTimestamp(TestDeviceId, 0);
        var beforeResult = processor.ProcessTimestamp(TestDeviceId, 1_000_000);

        // Act - frequency arrives (e.g., system info response parsed after first messages)
        processor.SetTimestampFrequency(TestDeviceId, 1_000_000);
        var afterResult = processor.ProcessTimestamp(TestDeviceId, 2_000_000);

        // Assert
        Assert.Equal(1_000_000 * TimestampProcessor.DefaultTickPeriod, beforeResult.SecondsBetweenMessages, precision: 6);
        Assert.Equal(1.0, afterResult.SecondsBetweenMessages, precision: 6);
    }

    [Fact]
    public void SetTimestampFrequency_Rollover_UsesDeviceTickPeriod()
    {
        // Arrange - 10MHz device
        var processor = new TimestampProcessor();
        processor.SetTimestampFrequency(TestDeviceId, 10_000_000);
        const uint nearMax = uint.MaxValue - 5_000_000; // 0.5 seconds before max at 10MHz
        const uint afterRollover = 5_000_000; // 0.5 seconds after rollover at 10MHz

        // Act
        processor.ProcessTimestamp(TestDeviceId, nearMax);
        var result = processor.ProcessTimestamp(TestDeviceId, afterRollover);

        // Assert - ~1 second total at 10MHz (would be ~0.2 seconds at the 50MHz default)
        Assert.True(result.WasRollover);
        Assert.InRange(result.SecondsBetweenMessages, 0.9, 1.1);
    }

    [Fact]
    public void Reset_PreservesDeviceTimestampFrequency()
    {
        // Arrange
        var processor = new TimestampProcessor();
        processor.SetTimestampFrequency(TestDeviceId, 10_000_000);
        processor.ProcessTimestamp(TestDeviceId, 1000);

        // Act - new streaming session; the device's clock frequency hasn't changed
        processor.Reset(TestDeviceId);

        // Assert
        Assert.Equal(1.0 / 10_000_000, processor.GetTickPeriod(TestDeviceId));
    }

    [Fact]
    public void ResetAll_PreservesDeviceTimestampFrequencies()
    {
        // The device's clock frequency is static configuration, not session state. Dropping it
        // on ResetAll used to be silent: GetTickPeriod fell back to the 50MHz default while
        // firmware clocks at 42MHz, scaling every reconstructed timestamp by ~1.19 (#398 gap 3).
        // Arrange
        var processor = new TimestampProcessor();
        processor.SetTimestampFrequency(TestDeviceId, 10_000_000);
        processor.SetTimestampFrequency("second-device", 42_000_000);

        // Act
        processor.ResetAll();

        // Assert
        Assert.Equal(1.0 / 10_000_000, processor.GetTickPeriod(TestDeviceId));
        Assert.Equal(1.0 / 42_000_000, processor.GetTickPeriod("second-device"));
        Assert.True(processor.HasTimestampFrequency(TestDeviceId));
        Assert.True(processor.HasTimestampFrequency("second-device"));
    }

    [Fact]
    public void ResetAll_ClearsSessionBaselines()
    {
        // ResetAll must still do its actual job: the next message for every device starts a
        // fresh session rather than continuing from the previous baseline.
        // Arrange
        var processor = new TimestampProcessor();
        processor.SetTimestampFrequency(TestDeviceId, 10_000_000);
        processor.ProcessTimestamp(TestDeviceId, 1000);
        processor.ProcessTimestamp(TestDeviceId, 2000);

        // Act
        processor.ResetAll();
        var result = processor.ProcessTimestamp(TestDeviceId, 9999);

        // Assert
        Assert.True(result.IsFirstMessage);
        Assert.False(result.UsedFallbackTickPeriod);
    }

    [Fact]
    public void ResetAll_AfterClearingAFrequency_RevertsThatDeviceToFallback()
    {
        // The explicit way to drop a device's frequency is SetTimestampFrequency(id, 0);
        // ResetAll must not resurrect it, and must not be needed to apply it.
        // Arrange
        var processor = new TimestampProcessor();
        processor.SetTimestampFrequency(TestDeviceId, 10_000_000);
        processor.SetTimestampFrequency(TestDeviceId, 0);

        // Act
        processor.ResetAll();

        // Assert
        Assert.Equal(TimestampProcessor.DefaultTickPeriod, processor.GetTickPeriod(TestDeviceId));
        Assert.False(processor.HasTimestampFrequency(TestDeviceId));
    }

    [Fact]
    public void HasTimestampFrequency_UnconfiguredDevice_ReturnsFalse()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act & Assert
        Assert.False(processor.HasTimestampFrequency(TestDeviceId));
        Assert.Equal(TimestampProcessor.DefaultTickPeriod, processor.GetTickPeriod(TestDeviceId));
    }

    [Fact]
    public void HasTimestampFrequency_FrequencyMatchingTheFallback_ReturnsTrue()
    {
        // A device that genuinely reports the fallback frequency is configured, even though
        // GetTickPeriod alone cannot tell it apart from an unconfigured device — which is
        // exactly why the silent fallback needed its own signal.
        // Arrange
        var processor = new TimestampProcessor();
        processor.SetTimestampFrequency(TestDeviceId, TimestampProcessor.DefaultTimestampFrequencyHz);

        // Act & Assert
        Assert.True(processor.HasTimestampFrequency(TestDeviceId));
        Assert.Equal(TimestampProcessor.DefaultTickPeriod, processor.GetTickPeriod(TestDeviceId));
    }

    [Fact]
    public void HasTimestampFrequency_NullDeviceId_ThrowsArgumentNullException()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => processor.HasTimestampFrequency(null!));
    }

    [Fact]
    public void ProcessTimestamp_WithoutConfiguredFrequency_ReportsFallbackUsage()
    {
        // The fallback used to be invisible — no exception, no log, just every timestamp
        // scaled by defaultFrequency/actualFrequency (#398 gap 3).
        // Arrange
        var processor = new TimestampProcessor();

        // Act
        var first = processor.ProcessTimestamp(TestDeviceId, 1000);
        var second = processor.ProcessTimestamp(TestDeviceId, 2000);

        // Assert
        Assert.True(first.UsedFallbackTickPeriod);
        Assert.True(second.UsedFallbackTickPeriod);
    }

    [Fact]
    public void ProcessTimestamp_WithConfiguredFrequency_DoesNotReportFallbackUsage()
    {
        // Arrange
        var processor = new TimestampProcessor();
        processor.SetTimestampFrequency(TestDeviceId, 42_000_000);

        // Act
        var first = processor.ProcessTimestamp(TestDeviceId, 1000);
        var second = processor.ProcessTimestamp(TestDeviceId, 42_001_000);

        // Assert
        Assert.False(first.UsedFallbackTickPeriod);
        Assert.False(second.UsedFallbackTickPeriod);

        // Exactly 42,000,000 cycles = 1 second at 42MHz; the 50MHz fallback would say 0.84s.
        Assert.InRange(second.SecondsBetweenMessages, 0.999, 1.001);
    }

    [Fact]
    public void SetTimestampFrequency_NullDeviceId_ThrowsArgumentNullException()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => processor.SetTimestampFrequency(null!, 50_000_000));
    }

    [Fact]
    public void GetTickPeriod_NullDeviceId_ThrowsArgumentNullException()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => processor.GetTickPeriod(null!));
    }

    #endregion

    #region Edge Case Tests

    [Fact]
    public void ProcessTimestamp_SameTimestampTwice_ZeroElapsedTime()
    {
        // Arrange
        var processor = new TimestampProcessor();
        const uint timestamp = 50_000_000;

        // Act
        processor.ProcessTimestamp(TestDeviceId, timestamp);
        var result = processor.ProcessTimestamp(TestDeviceId, timestamp);

        // Assert
        Assert.Equal(0u, result.ClockCyclesBetweenMessages);
        Assert.Equal(0.0, result.SecondsBetweenMessages);
    }

    [Fact]
    public void ProcessTimestamp_EmptyDeviceId_HandledCorrectly()
    {
        // Arrange
        var processor = new TimestampProcessor();

        // Act
        var result = processor.ProcessTimestamp("", 1000);

        // Assert
        Assert.True(result.IsFirstMessage);
    }

    #endregion
}
