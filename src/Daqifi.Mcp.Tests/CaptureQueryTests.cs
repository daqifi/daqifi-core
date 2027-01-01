using Daqifi.Core.Channel;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// Tests for <c>measure_capture</c> and <c>find_capture_events</c>: what they say about a capture,
/// and what they refuse to say.
/// </summary>
public sealed class CaptureQueryTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Local);
    private readonly DaqifiAgent _agent = new(new ServerOptions());
    private readonly List<string> _files = [];

    public void Dispose() => _files.ForEach(File.Delete);

    [Fact]
    public async Task AWindow_HasItsOwnFiguresAndTimes()
    {
        var id = await StoreAsync([(0, 1), (1, 9), (2, 3), (3, -4), (4, 5), (5, 0)]);

        var measured = await _agent.Captures.MeasureCaptureAsync(id, ["ai0"], startMs: 2, endMs: 4, slices: 1);

        Assert.Equal((2, 4, 3), (measured.StartMs, measured.EndMs, measured.RowCount));
        var figures = Assert.Single(Assert.Single(measured.Slices).Statistics);
        Assert.Equal((-4, 3), (figures.Minimum, figures.MinimumAtMs));
        Assert.Equal((5, 4), (figures.Maximum, figures.MaximumAtMs));
        Assert.Equal(4 / 3.0, figures.Mean!.Value, 12);
        Assert.Equal("V", figures.Unit);
    }

    [Fact]
    public async Task Slices_CoverTheWindowOnceEach()
    {
        var id = await StoreAsync([.. Enumerable.Range(0, 101).Select(i => ((double)i, (double)i))]);

        var measured = await _agent.Captures.MeasureCaptureAsync(id, null, 0, null, slices: 4);

        Assert.Equal([0, 25, 50, 75], measured.Slices.Select(s => s.StartMs));
        Assert.Equal([25, 50, 75, 100], measured.Slices.Select(s => s.EndMs));
        Assert.Equal([25, 25, 25, 26], measured.Slices.Select(s => s.RowCount));
        Assert.Equal([0, 25, 50, 75], measured.Slices.Select(s => s.Statistics[0].Minimum!.Value));
        Assert.Equal(1, measured.LargestGapMs);
    }

    [Fact]
    public async Task ADigitalChannel_HasNoDeviationInAWindowEither()
    {
        var id = await StoreAsync([(0, 1), (1, 0), (2, 1), (3, 1)], new ChannelKey(ChannelType.Digital, 3));

        var figures = (await _agent.Captures.MeasureCaptureAsync(id, ["DIO3"], 0, null, 1)).Slices[0].Statistics[0];

        Assert.Equal(0.75, figures.Mean);
        Assert.Null(figures.StandardDeviation);
        Assert.Null(figures.Unit);
    }

    [Fact]
    public async Task Events_HaveTheirTimesAndTheQuestion()
    {
        var id = await StoreAsync([(0, 5), (1, 4), (2, 1), (3, 2), (4, 5), (5, 5), (6, 0.5), (7, 5)]);

        var found = await FindAsync(id, WireThresholdSide.Below, 4);

        Assert.Equal(("AI0", "V", WireThresholdSide.Below, 4d), (found.Column, found.Unit, found.Side, found.Threshold));
        Assert.Equal((0d, 7d), (found.StartMs, found.EndMs));
        Assert.Equal((2, 1d), (found.EventCount, found.TotalDurationMs));
        Assert.Equal(
            [new CaptureEvent(2, 3, 1, 1, 2, CutOff: false), new CaptureEvent(6, 6, 0, 0.5, 6, CutOff: false)],
            found.Events);
    }

    [Fact]
    public async Task AnEventAtAnEndOfTheWindow_IsMarkedAsCutOff()
    {
        var id = await StoreAsync([(0, 9), (1, 9), (2, 0), (3, 9), (4, 0), (5, 9)]);

        Assert.Equal([true, false, true], (await FindAsync(id, WireThresholdSide.Above, 5)).Events.Select(e => e.CutOff));
        Assert.True(Assert.Single((await FindAsync(id, WireThresholdSide.Above, 5, startMs: 3, endMs: 4)).Events).CutOff);
        Assert.False(Assert.Single((await FindAsync(id, WireThresholdSide.Above, 5, startMs: 2, endMs: 4)).Events).CutOff);
    }

    [Fact]
    public async Task ShortEvents_AreMergedBeforeTheyAreMeasured()
    {
        var id = await StoreAsync([(0, 0), (1, 9), (2, 0), (3, 9), (4, 0), (5, 0), (6, 0), (7, 9), (8, 0)]);

        Assert.Equal(3, (await FindAsync(id, WireThresholdSide.Above, 5)).EventCount);
        var merged = await FindAsync(id, WireThresholdSide.Above, 5, minDurationMs: 2, mergeGapMs: 2);

        Assert.Equal([(1d, 3d)], merged.Events.Select(e => (e.StartMs, e.EndMs)));
        Assert.Equal((1, 2d), (merged.EventCount, merged.TotalDurationMs));
    }

    [Fact]
    public async Task ALongList_IsCountedInFullAndReadOnWithSkip()
    {
        var id = await StoreAsync([.. Enumerable.Range(0, 20).Select(i => ((double)i, i % 2 == 1 ? 9.0 : 0))]);

        var first = await FindAsync(id, WireThresholdSide.Above, 5, maxEvents: 4);
        var next = await FindAsync(id, WireThresholdSide.Above, 5, skip: 8, maxEvents: 4);

        Assert.Equal((10, 4), (first.EventCount, first.Events.Count));
        Assert.Equal((10, 2), (next.EventCount, next.Events.Count));
        Assert.Equal(17, next.Events[0].StartMs);
    }

    [Fact]
    public async Task MissingRows_ShowAsAGap()
    {
        var id = await StoreAsync([(0, 1), (1, 1), (501, 1), (502, 1)]);

        Assert.Equal(500, (await _agent.Captures.MeasureCaptureAsync(id, null, 0, null, 1)).LargestGapMs);
        Assert.Equal(500, (await FindAsync(id, WireThresholdSide.Above, 5)).LargestGapMs);
        Assert.Equal(1, (await FindAsync(id, WireThresholdSide.Above, 5, startMs: 400)).LargestGapMs);
    }

    // 0.3 / 0.1 is less than 3 in floating point, and 0.3 - 0.2 is less than 0.1.
    [Fact]
    public async Task ARowExactlyOnAnEdge_IsNotMovedByRounding()
    {
        var id = await StoreAsync([(0, 0), (0.1, 0), (0.2, 9), (0.3, 9), (0.4, 0), (0.5, 0)]);

        var measured = await _agent.Captures.MeasureCaptureAsync(id, null, 0, null, 5);
        Assert.Equal([1L, 1, 1, 1, 2], measured.Slices.Select(s => s.RowCount));
        Assert.Equal(2, (await _agent.Captures.MeasureCaptureAsync(id, null, 0.2, 0.3, 1)).RowCount);

        Assert.Equal(1, (await FindAsync(id, WireThresholdSide.Above, 5, minDurationMs: 0.1)).EventCount);
        Assert.Equal(1, (await FindAsync(id, WireThresholdSide.Below, 5, mergeGapMs: 0.3)).EventCount);
    }

    // Rows count up in local time, so an hour that the clocks skip or repeat must not get into them. The
    // offset is written into the file by hand, because the test machine's time zone may never change its own.
    [Fact]
    public void ANightWhenTheClocksChange_KeepsItsTimes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daqifi_test_{Guid.NewGuid():N}.csv");
        _files.Add(path);
        File.WriteAllText(path, """
            Time,DeviceTimestampTicks,AI0 (V)
            2027-03-14T01:59:59.9990000-07:00,,1
            2027-03-14T02:00:00.0000000-07:00,,9
            2027-03-14T03:00:00.0000000-06:00,,1

            """);
        var capture = CaptureStatisticsTests.Result(new SampleRowSink([Ai0], maxRows: 1)) with
        {
            CaptureId = "cap-dst",
            CsvPath = path,
            Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))),
            RowSpanMs = 3_600_001,
        };

        var found = CaptureQueries.FindEvents(
            capture, "AI0", WireThresholdSide.Above, 5, 0, 0, 0, null, 0, 20, CancellationToken.None);

        Assert.Equal(1, Assert.Single(found.Events).StartMs);
        Assert.Equal(3_600_000, found.LargestGapMs);
    }

    // A row can lack a channel at either end of a capture.
    [Fact]
    public async Task ARowWithoutTheChannel_DoesNotEndAnEvent()
    {
        var sink = new SampleRowSink([Ai0, new ChannelKey(ChannelType.Digital, 0)], maxRows: 100);
        foreach (var (at, analog) in new (double, double?)[] { (0, 0), (1, 9), (2, null), (3, 9), (4, 0) })
        {
            if (analog is { } value)
            {
                Add(sink, Ai0, at, value);
            }

            Add(sink, new ChannelKey(ChannelType.Digital, 0), at, 1);
        }

        var id = await StoreAsync(sink);

        var found = await FindAsync(id, WireThresholdSide.Above, 5);
        Assert.Equal((1d, 3d), Assert.Single(found.Events.Select(e => (e.StartMs, e.EndMs))));

        // The rows have no gap, but this channel does.
        Assert.Equal(2, found.LargestGapMs);
        Assert.Equal(4, (await _agent.Captures.MeasureCaptureAsync(id, ["AI0"], 0, null, 1)).Slices[0].Statistics[0].SampleCount);
    }

    [Fact]
    public async Task ACaptureInAnotherUnit_IsAskedInThatUnit()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(AgentHarness.DeviceId, [0]);
        await agent.LabelAnalogChannelAsync(AgentHarness.DeviceId, 0, "supply current", "A, rms", 10, 0);
        ChannelLabelTests.Stream(device, 0, 0.1, 0.4, 0.1);
        var rows = await agent.Captures.CaptureSamplesAsync(AgentHarness.DeviceId, 60_000, 2, exportCsv: false, CancellationToken.None);
        var stored = await agent.Captures.MoveRowsToCsvAsync(rows, CancellationToken.None);
        _files.Add(stored.CsvPath!);

        var found = await agent.Captures.FindCaptureEventsAsync(stored.CaptureId!, "AI0", WireThresholdSide.Above, 3, 0, 0, 0, null, 0, 20);

        Assert.Equal("A, rms", found.Unit);
        Assert.Equal(4.0, Assert.Single(found.Events).Extreme, 9);
    }

    [Theory]
    [InlineData("0,", "7,")]
    [InlineData("AI0", "AI1")]
    [InlineData("2026", "x026")]
    public async Task AFileThatWasEdited_IsNotUsed(string was, string now)
    {
        var id = await StoreAsync([(0, 1), (1, 2), (2, 3)]);
        await File.WriteAllTextAsync(_files[0], (await File.ReadAllTextAsync(_files[0])).Replace(was, now));

        // A window of the first row only: the change behind it still counts.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _agent.Captures.MeasureCaptureAsync(id, null, 0, 0, 1));
        Assert.Contains("SHA-256", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => FindAsync(id, WireThresholdSide.Above, 5));
    }

    [Fact]
    public async Task AQuestionThatCannotBeAnswered_SaysWhatCan()
    {
        var id = await StoreAsync([(0, 1), (1, 2)]);

        Assert.Contains("It has: AI0", (await Fails(() => _agent.Captures.MeasureCaptureAsync(id, ["AI9"], 0, null, 1))).Message);
        Assert.Contains("0 to 1 ms", (await Fails(() => _agent.Captures.MeasureCaptureAsync(id, null, 2, null, 1))).Message);
        Assert.Contains("0 to 1 ms", (await Fails(() => _agent.Captures.MeasureCaptureAsync(id, null, double.NaN, null, 1))).Message);
        Assert.Contains("finite", (await Fails(() => FindAsync(id, WireThresholdSide.Above, double.NaN))).Message);
        Assert.Contains(id, (await Fails(() => _agent.Captures.MeasureCaptureAsync("cap-0", null, 0, null, 1))).Message);

        File.Delete(_files[0]);
        Assert.Contains("gone", (await Fails(() => _agent.Captures.MeasureCaptureAsync(id, null, 0, null, 1))).Message);
    }

    private static Task<InvalidOperationException> Fails(Func<Task> query) =>
        Assert.ThrowsAsync<InvalidOperationException>(query);

    private static readonly ChannelKey Ai0 = new(ChannelType.Analog, 0);

    private Task<CaptureEvents> FindAsync(
        string id, WireThresholdSide side, double threshold, double minDurationMs = 0, double mergeGapMs = 0,
        double startMs = 0, double? endMs = null, int skip = 0, int maxEvents = 20) =>
        _agent.Captures.FindCaptureEventsAsync(id, "AI0", side, threshold, minDurationMs, mergeGapMs, startMs, endMs, skip, maxEvents);

    private Task<string> StoreAsync((double AtMs, double Value)[] samples, ChannelKey? channel = null)
    {
        var sink = new SampleRowSink([channel ?? Ai0], maxRows: 1000);
        foreach (var (at, value) in samples)
        {
            Add(sink, channel ?? Ai0, at, value);
        }

        return StoreAsync(sink);
    }

    private async Task<string> StoreAsync(SampleRowSink sink)
    {
        var stored = await _agent.Captures.MoveRowsToCsvAsync(CaptureStatisticsTests.Result(sink), CancellationToken.None);
        _files.Add(stored.CsvPath!);
        return stored.CaptureId!;
    }

    private static void Add(SampleRowSink sink, ChannelKey channel, double atMs, double value) =>
        sink.Add(LiveSampleCaptureTests.Sample(channel.Type, channel.Number, value, T0.AddMilliseconds(atMs), null));
}
