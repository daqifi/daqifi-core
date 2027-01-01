using Daqifi.Core.Channel;

namespace Daqifi.Mcp.Tests;

/// <summary>Tests for <c>test_capture</c>: when a capture passes, and what the report says of it.</summary>
public sealed class CaptureTestTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Local);
    private static readonly ChannelKey Ai0 = new(ChannelType.Analog, 0);
    private readonly DaqifiAgent _agent = new(new ServerOptions());
    private readonly List<string> _files = [];

    public void Dispose() => _files.ForEach(File.Delete);

    [Fact]
    public async Task ValuesOnTheLimits_Pass()
    {
        var test = await RunAsync(await StoreAsync([5, 4.75, 5.25]), new CaptureLimit("ai0", 4.75, 5.25, "V"));

        Assert.Equal(WireTestVerdict.Pass, test.Verdict);
        Assert.Empty(test.Warnings);
        var limit = Assert.Single(test.Limits);
        Assert.Equal(("AI0", "V", 0L, null), (limit.Column, limit.Unit, limit.PastCount, limit.Problem));
        Assert.Equal((0d, 2d), (limit.StartMs, limit.EndMs));
    }

    [Fact]
    public async Task OneSamplePastALimit_Fails()
    {
        var test = await RunAsync(await StoreAsync([5, 5, 5.2500001, 5]), new CaptureLimit("AI0", High: 5.25));

        Assert.Equal(WireTestVerdict.Fail, test.Verdict);
        var limit = Assert.Single(test.Limits);
        Assert.Equal((1L, 2d, 0d), (limit.PastCount, limit.FirstPastAtMs, limit.PastDurationMs));

        // Six digits would show 5.25 beside the word Fail.
        Assert.Contains("5 to 5.2500001 V", await ReportAsync(test));
    }

    // Straight from below the low limit to above the high one is two times past them, as in the app.
    [Fact]
    public async Task EachTimePastALimit_IsCountedAndTimed()
    {
        var test = await RunAsync(await StoreAsync([0, 0, 9, 9, 9, 5, 0, 5]), new CaptureLimit("AI0", 4, 6));

        var limit = Assert.Single(test.Limits);
        Assert.Equal((3L, 6L, 0d, 3d), (limit.PastCount, limit.PastSampleCount, limit.FirstPastAtMs, limit.PastDurationMs));
    }

    // Each time past the limit is one sample here, and lasts 0 ms by the capture's times.
    [Fact]
    public async Task ASignalThatJumpsPastALimitAtEveryOtherSample_LooksAsBadAsItIs()
    {
        var test = await RunAsync(await StoreAsync([5, 9, 5, 9, 5, 9]), new CaptureLimit("AI0", High: 6));

        Assert.Contains("5 to 9 V, 3 of 6 samples past the limit, first at 1 ms", await ReportAsync(test));
    }

    [Fact]
    public async Task OneFailedLimit_FailsTheTest()
    {
        var test = await RunAsync(
            await StoreAsync([1, 2, 3]),
            new CaptureLimit("AI0", High: 3),
            new CaptureLimit("AI0", High: 1, Figure: WireTestFigure.PeakToPeak),
            new CaptureLimit("AI0", High: 9, EndMs: 5000));

        Assert.Equal([WireTestVerdict.Pass, WireTestVerdict.Fail, WireTestVerdict.Incomplete], test.Limits.Select(l => l.Verdict));
        Assert.Equal(WireTestVerdict.Fail, test.Verdict);
    }

    [Theory]
    [InlineData(WireTestFigure.Mean, 2)]
    [InlineData(WireTestFigure.PeakToPeak, 2)]
    [InlineData(WireTestFigure.StandardDeviation, 1)]
    public async Task AFigure_IsComparedInsteadOfEachSample(WireTestFigure figure, double expected)
    {
        var id = await StoreAsync([1, 2, 3]);

        var pass = Assert.Single((await RunAsync(id, new CaptureLimit("AI0", expected, expected, Figure: figure))).Limits);
        var fail = Assert.Single((await RunAsync(id, new CaptureLimit("AI0", High: expected - 0.1, Figure: figure))).Limits);

        Assert.Equal((WireTestVerdict.Pass, expected), (pass.Verdict, pass.Measured));
        Assert.Equal((WireTestVerdict.Fail, null), (fail.Verdict, fail.FirstPastAtMs));
    }

    [Fact]
    public async Task ALimitWithATime_LeavesTheRestAlone()
    {
        var id = await StoreAsync([9, 9, 5, 5, 9]);

        Assert.Equal(WireTestVerdict.Pass, (await RunAsync(id, new CaptureLimit("AI0", High: 6, StartMs: 2, EndMs: 3))).Verdict);
        Assert.Equal(WireTestVerdict.Fail, (await RunAsync(id, new CaptureLimit("AI0", High: 6, StartMs: 2))).Verdict);
    }

    [Theory]
    [InlineData(null, 10_000d)]
    [InlineData(5_000d, null)]
    public async Task ATimeThatTheCaptureDoesNotHave_IsNoPass(double? startMs, double? endMs)
    {
        var test = await RunAsync(await StoreAsync([5, 5, 5]), new CaptureLimit("AI0", 4, 6, StartMs: startMs, EndMs: endMs));

        Assert.Equal(WireTestVerdict.Incomplete, test.Verdict);
        Assert.Contains("the capture ends at 2 ms", test.Limits[0].Problem);
        Assert.Contains("INCOMPLETE", await ReportAsync(test));
    }

    [Fact]
    public async Task ASampleThatIsNotANumber_IsNoPass()
    {
        var test = await RunAsync(await StoreAsync([5, double.NaN, 5]), new CaptureLimit("AI0", 4, 6));

        Assert.Equal(WireTestVerdict.Incomplete, test.Verdict);
        Assert.Contains("not a number", test.Limits[0].Problem);
    }

    // Everything it has is good, but it does not have everything.
    [Fact]
    public async Task ACaptureWhoseDataStopped_IsNoPass()
    {
        var id = await StoreAsync([5, 5], c => c with { Warning = "No data arrived in the last 900 ms of the capture.", DroppedSampleCount = 7 });

        var test = await RunAsync(id, new CaptureLimit("AI0", 4, 6));

        Assert.Equal((WireTestVerdict.Incomplete, WireTestVerdict.Incomplete), (test.Verdict, test.Limits[0].Verdict));
        Assert.Equal(2, test.Warnings.Count);
        Assert.Contains("dropped 7 samples", await ReportAsync(test));
        Assert.Equal(WireTestVerdict.Fail, (await RunAsync(id, new CaptureLimit("AI0", High: 4))).Verdict);
    }

    // Two more samples of 4 would bring the mean of 8, 8 to the limit. Nothing undoes a sample past it.
    [Theory]
    [InlineData(WireTestFigure.EverySample, null, 6d, WireTestVerdict.Fail)]
    [InlineData(WireTestFigure.Mean, null, 6d, WireTestVerdict.Incomplete)]
    [InlineData(WireTestFigure.Mean, 10d, null, WireTestVerdict.Incomplete)]
    [InlineData(WireTestFigure.StandardDeviation, null, 0.1, WireTestVerdict.Incomplete)]
    [InlineData(WireTestFigure.StandardDeviation, 5d, null, WireTestVerdict.Incomplete)]
    [InlineData(WireTestFigure.PeakToPeak, null, 1d, WireTestVerdict.Fail)]
    [InlineData(WireTestFigure.PeakToPeak, 5d, null, WireTestVerdict.Incomplete)]
    public async Task MissingData_DecidesOnlyWhatItCannotChange(
        WireTestFigure figure, double? low, double? high, WireTestVerdict expected)
    {
        var tooShort = await StoreAsync([7, 9]);
        var stopped = await StoreAsync([7, 9], c => c with { Warning = "No data arrived in the last 900 ms of the capture." });

        Assert.Equal(expected, (await RunAsync(tooShort, new CaptureLimit("AI0", low, high, Figure: figure, EndMs: 3))).Limits[0].Verdict);
        Assert.Equal(expected, (await RunAsync(stopped, new CaptureLimit("AI0", low, high, Figure: figure))).Limits[0].Verdict);

        // All of the time that this one is about is there.
        Assert.Equal(WireTestVerdict.Fail, (await RunAsync(stopped, new CaptureLimit("AI0", low, high, Figure: figure, EndMs: 1))).Limits[0].Verdict);
    }

    // The file has no value for it, and so no time either.
    [Fact]
    public async Task ASampleThatIsNotANumber_CountsAgainstEachPartOfItsChannel()
    {
        var test = await RunAsync(await StoreAsync([double.NaN, 5, 5]), new CaptureLimit("AI0", High: 6, StartMs: 1, EndMs: 2));

        Assert.Equal(WireTestVerdict.Incomplete, test.Limits[0].Verdict);
    }

    [Fact]
    public async Task ADigitalChannel_CanHaveToStayHigh()
    {
        var id = await StoreAsync([1, 1, 0, 1], channel: new ChannelKey(ChannelType.Digital, 3));

        var limit = Assert.Single((await RunAsync(id, new CaptureLimit("DIO3", Low: 1))).Limits);

        Assert.Equal((WireTestVerdict.Fail, 2d, null), (limit.Verdict, limit.FirstPastAtMs, limit.Unit));
        Assert.Contains("digital", (await Refused(id, new CaptureLimit("DIO3", High: 1, Figure: WireTestFigure.StandardDeviation))).Message);
        Assert.Contains("no unit", (await Refused(id, new CaptureLimit("DIO3", High: 1, Unit: "V"))).Message);
    }

    [Fact]
    public async Task ALimitThatMakesNoSense_IsRefusedAndSaysWhy()
    {
        var id = await StoreAsync([5, 5]);

        Assert.Contains("low or a high", (await Refused(id, new CaptureLimit("AI0"))).Message);
        Assert.Contains("above its high", (await Refused(id, new CaptureLimit("AI0", 6, 4))).Message);
        Assert.Contains("finite", (await Refused(id, new CaptureLimit("AI0", double.NaN))).Message);
        Assert.Contains("before the capture", (await Refused(id, new CaptureLimit("AI0", High: 6, StartMs: -500, EndMs: 1))).Message);
        Assert.Contains("before the capture", (await Refused(id, new CaptureLimit("AI0", High: 6, EndMs: -1))).Message);
        Assert.Contains("ends before", (await Refused(id, new CaptureLimit("AI0", 1, StartMs: 1, EndMs: 0))).Message);
        Assert.Contains("It has: AI0", (await Refused(id, new CaptureLimit("AI7", 1))).Message);
        Assert.Contains("is in A, and the capture has it in V", (await Refused(id, new CaptureLimit("AI0", 1, Unit: "A"))).Message);
        Assert.Contains("1 to 50 limits", (await Refused(id)).Message);
    }

    [Fact]
    public async Task AFileThatWasEdited_IsNotTested()
    {
        var id = await StoreAsync([5, 9, 5]);
        await File.WriteAllTextAsync(_files[0], (await File.ReadAllTextAsync(_files[0])).Replace(",9", ",5"));

        Assert.Contains("SHA-256", (await Refused(id, new CaptureLimit("AI0", 4, 6))).Message);
    }

    [Fact]
    public async Task TheReport_NamesTheDataAndShowsACallersTextAsText()
    {
        var id = await StoreAsync([5, 5, 5]);

        var test = await _agent.Captures.TestCaptureAsync(id, "<script>5 V</script>", [new CaptureLimit("AI0", 4.75, 5.25)], "Load: 10 Ω & a <b>fan</b>");
        var report = await ReportAsync(test);

        Assert.Contains("&lt;script&gt;5 V&lt;/script&gt;: PASS", report);
        Assert.DoesNotContain("<script", report);
        Assert.Contains("&amp; a &lt;b&gt;fan", report);
        Assert.Contains(test.Sha256, report);
        Assert.Contains("limit 4.75", report);
    }

    [Fact]
    public async Task TheReport_NamesTheDeviceOnlyWhenAsked()
    {
        var id = await StoreAsync([5, 5]);
        CaptureLimit[] limits = [new("AI0", 4, 6)];

        var plain = await ReportAsync(await _agent.Captures.TestCaptureAsync(id, "Supply", limits, null));
        var named = await ReportAsync(await _agent.Captures.TestCaptureAsync(id, "Supply", limits, null, withDeviceId: true));

        Assert.DoesNotContain(AgentHarness.DeviceId, plain);
        Assert.DoesNotContain(Path.GetTempPath(), plain);
        Assert.Contains(AgentHarness.DeviceId, named);
    }

    // One sample in half a million: thinning the plot out must not lose the one that failed.
    [Fact]
    public void ThePlot_KeepsASingleSpike()
    {
        var capture = CaptureStatisticsTests.Result(new SampleRowSink([Ai0], 1)) with { RowSpanMs = 499_999 };
        var plot = new SignalPlot(capture, 0);
        for (var i = 0; i < 500_000; i++)
        {
            plot.Add(i * TimeSpan.TicksPerMillisecond, [i == 123_456 ? 9 : 5]);
        }

        Assert.Equal((5d, 9d), Assert.Single(plot.Values, v => v!.Value.High > 5));
        Assert.All(plot.Values, v => Assert.NotNull(v));
    }

    // A flat signal, one row, and values whose difference is not a finite number.
    [Theory]
    [InlineData(0d, 0d)]
    [InlineData(5d)]
    [InlineData(-1.7e308, 1.7e308)]
    public async Task AnUnusualSignal_StillHasAPlot(params double[] values)
    {
        var report = await ReportAsync(await RunAsync(await StoreAsync(values), new CaptureLimit("AI0", Low: 0)));

        Assert.Contains("<path", report);
        Assert.DoesNotContain("NaN", report);
        Assert.DoesNotContain("Infinity", report);
    }

    private Task<CaptureTestResult> RunAsync(string id, params CaptureLimit[] limits) =>
        _agent.Captures.TestCaptureAsync(id, "Supply", limits, conditions: null);

    private Task<InvalidOperationException> Refused(string id, params CaptureLimit[] limits) =>
        Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(id, limits));

    private async Task<string> ReportAsync(CaptureTestResult test)
    {
        Assert.Null(test.ReportError);
        _files.Add(test.ReportPath!);
        return await File.ReadAllTextAsync(test.ReportPath!);
    }

    private async Task<string> StoreAsync(double[] values, Func<CaptureResult, CaptureResult>? change = null, ChannelKey? channel = null)
    {
        var key = channel ?? Ai0;
        var sink = new SampleRowSink([key], maxRows: 1000);
        for (var i = 0; i < values.Length; i++)
        {
            sink.Add(LiveSampleCaptureTests.Sample(key.Type, key.Number, values[i], T0.AddMilliseconds(i), null));
        }

        var result = CaptureStatisticsTests.Result(sink);
        var stored = await _agent.Captures.MoveRowsToCsvAsync(change?.Invoke(result) ?? result, CancellationToken.None);
        _files.Add(stored.CsvPath!);
        return stored.CaptureId!;
    }
}
