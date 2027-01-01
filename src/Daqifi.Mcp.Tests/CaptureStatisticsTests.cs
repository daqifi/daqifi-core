using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Producers;
using Daqifi.Mcp.Tools;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// Tests for what makes a capture usable when its rows are too long to read (#1260): the statistics
/// per channel, and the rows as a CSV file.
/// </summary>
public class CaptureStatisticsTests
{
    private static readonly DateTime T0 = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Local);
    private static readonly ChannelKey Ai0 = new(ChannelType.Analog, 0);
    private static readonly ChannelKey Dio0 = new(ChannelType.Digital, 0);

    [Fact]
    public void AnAnalogChannel_ReportsItsFiguresInVolts()
    {
        var statistics = Assert.Single(Capture([Ai0], 1.0, 2.0, 3.0, 6.0).Statistics());

        Assert.Equal("AI0", statistics.Column);
        Assert.Equal("V", statistics.Unit);
        Assert.Equal(4, statistics.SampleCount);
        Assert.Equal(0, statistics.NonFiniteSampleCount);
        Assert.Equal(1.0, statistics.Minimum);
        Assert.Equal(6.0, statistics.Maximum);
        Assert.Equal((0, 3), (statistics.MinimumAtMs, statistics.MaximumAtMs));
        Assert.Equal(3.0, statistics.Mean!.Value, 12);
        Assert.Equal(Math.Sqrt(14.0 / 3), statistics.StandardDeviation!.Value, 12);
    }

    // A sum of squares loses all of this noise to rounding: 1e9 squared leaves no digits for it.
    [Fact]
    public void SmallNoiseOnALargeOffset_KeepsItsStandardDeviation()
    {
        var statistics = Capture([Ai0], 1e9 + 4, 1e9 + 7, 1e9 + 13, 1e9 + 16).Statistics()[0];

        Assert.Equal(1e9 + 10, statistics.Mean!.Value, 6);
        Assert.Equal(Math.Sqrt(30), statistics.StandardDeviation!.Value, 6);
    }

    [Fact]
    public void ADigitalChannel_ReportsTheFractionHighAndNoDeviation()
    {
        var statistics = Capture([Dio0], 1, 0, 1, 1).Statistics()[0];

        Assert.Null(statistics.Unit);
        Assert.Equal(0, statistics.Minimum);
        Assert.Equal(1, statistics.Maximum);
        Assert.Equal(0.75, statistics.Mean);
        Assert.Null(statistics.StandardDeviation);
    }

    [Fact]
    public void AChannelWithNoOrOneSample_HasNoInventedFigures()
    {
        var statistics = Capture([Ai0, Dio0], 2.5).Statistics();

        Assert.Equal(2.5, statistics[0].Mean);
        Assert.Null(statistics[0].StandardDeviation);

        Assert.Equal("DIO0", statistics[1].Column);
        Assert.Equal(0, statistics[1].SampleCount);
        Assert.Null(statistics[1].Minimum);
        Assert.Null(statistics[1].Maximum);
        Assert.Null(statistics[1].Mean);
    }

    [Fact]
    public void TheSampleThatFindsTheRowLimitReached_IsInTheStatistics()
    {
        var sink = new SampleRowSink([Ai0], maxRows: 2);
        Add(sink, Ai0, 0, 1.0);
        Add(sink, Ai0, 1, 2.0);
        Add(sink, Ai0, 2, 9.0);

        Assert.Equal(2, sink.Complete().Count);
        Assert.Equal(3, sink.Statistics()[0].SampleCount);
        Assert.Equal(9.0, sink.Statistics()[0].Maximum);
    }

    // JSON has no NaN or infinity, so one in a row or in a figure used to fail the whole result.
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void ANonFiniteValue_IsCountedLeftOutAndStillSerializes(double bad)
    {
        var sink = Capture([Ai0], 1.0, bad, 3.0);
        var capture = Result(sink);

        var statistics = capture.Statistics[0];
        Assert.Equal(3, statistics.SampleCount);
        Assert.Equal(1, statistics.NonFiniteSampleCount);
        Assert.Equal(1.0, statistics.Minimum);
        Assert.Equal(3.0, statistics.Maximum);
        Assert.Equal(2.0, statistics.Mean);
        Assert.Equal(Math.Sqrt(2), statistics.StandardDeviation!.Value, 12);
        Assert.Equal(new double?[] { 1.0, null, 3.0 }, capture.Rows.Select(r => r.Values[0]));

        var json = JsonSerializer.Serialize(capture, ToolRegistration.SerializerOptions);

        // Ahead of the rows, so a client that cuts a long result short still shows them.
        Assert.InRange(
            json.IndexOf("\"statistics\"", StringComparison.Ordinal),
            0,
            json.IndexOf("\"rows\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RowsAsCsv_KeepEveryRowAndLeaveTheResult()
    {
        // The second and third rows share a timestamp, which the device's clock can do and Core's
        // own CSV exporter would merge.
        var sink = new SampleRowSink([Ai0, Dio0], maxRows: 10);
        Add(sink, Ai0, 0, 1.5, deviceTimestamp: 42);
        Add(sink, Dio0, 0, 1);
        Add(sink, Ai0, 1, -2.5);
        Add(sink, Ai0, 1, 3.0);
        var captured = Result(sink);

        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        CaptureResult result;
        try
        {
            result = await NewAgent().Captures.MoveRowsToCsvAsync(captured, CancellationToken.None);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }

        Assert.Null(result.CsvError);
        Assert.Empty(result.Rows);
        Assert.Equal(3, result.RowCount);
        Assert.Equal(captured.Statistics, result.Statistics);
        Assert.Equal(Path.GetTempPath(), Path.GetDirectoryName(result.CsvPath) + Path.DirectorySeparatorChar);
        try
        {
            Assert.Equal(
                new[]
                {
                    "Time,DeviceTimestampTicks,AI0 (V),DIO0",
                    $"{T0:O},42,1.5,1",
                    $"{T0.AddMilliseconds(1):O},,-2.5,",
                    $"{T0.AddMilliseconds(1):O},,3,",
                },
                await File.ReadAllLinesAsync(result.CsvPath!));
        }
        finally
        {
            File.Delete(result.CsvPath!);
        }
    }

    [Fact]
    public async Task RowsAsCsv_WhenNothingArrived_SaysSoAndWritesNothing()
    {
        var result = await NewAgent().Captures.MoveRowsToCsvAsync(
            Result(new SampleRowSink([Ai0], maxRows: 10)), CancellationToken.None);

        Assert.Null(result.CsvPath);
        Assert.Null(result.CaptureId);
        Assert.Contains("No samples", result.CsvError);
    }

    [Fact]
    public async Task ACancelledCsv_LeavesNoFileBehind()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daqifi_test_{Guid.NewGuid():N}.csv");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Captures.WriteCaptureCsvAsync(path, Result(Capture([Ai0], 1.0)), new CancellationToken(canceled: true)));

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task CaptureSamples_WritesNoFileUnlessAsked()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(AgentHarness.DeviceId, [0]);
        RaiseWhenTheStreamStarts(device, 1.0, 2.0, 3.0);

        // Ended by the row limit; the window is only a hang guard.
        var result = await agent.Captures.CaptureSamplesAsync(
            AgentHarness.DeviceId, 60_000, maxRows: 2, exportCsv: false, CancellationToken.None);

        Assert.True(result.RowLimitReached);
        Assert.Equal(2, result.Rows.Count);
        Assert.Null(result.CsvPath);
        Assert.Null(result.CsvError);
        Assert.Equal(3, Assert.Single(result.Statistics).SampleCount);
    }

    [Fact]
    public async Task CaptureSamples_ToCsv_IsNotEndedByTheRowLimit()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(AgentHarness.DeviceId, [0]);
        RaiseWhenTheStreamStarts(device, 1.0, 2.0, 3.0);

        var result = await agent.Captures.CaptureSamplesAsync(
            AgentHarness.DeviceId, Captures.MinCaptureDurationMs, maxRows: 1, exportCsv: true, CancellationToken.None);

        // How many samples are read before the window ends is up to the machine, so the file is
        // checked against what the result says rather than against three.
        Assert.False(result.RowLimitReached);
        Assert.Empty(result.Rows);
        Assert.Equal(result.RowCount == 0, result.CsvPath is null);
        if (result.CsvPath is { } path)
        {
            Assert.Equal(result.RowCount + 1, (await File.ReadAllLinesAsync(path)).Length);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ACsv_CanBeFoundAgainAndCheckedAgainstItsHash()
    {
        var agent = NewAgent();
        var written = await agent.Captures.MoveRowsToCsvAsync(Result(Capture([Ai0], 1.0, 2.0)), CancellationToken.None);
        var other = await agent.Captures.MoveRowsToCsvAsync(Result(Capture([Ai0], 1.0, 2.0)), CancellationToken.None);

        Assert.NotEqual(written.CaptureId, other.CaptureId);
        Assert.Equal(written.Sha256, other.Sha256);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(written.CsvPath!))), written.Sha256);
        Assert.Contains(written.CaptureId!, written.CsvPath);
        Assert.Equal(new StoredCapture(written.CaptureId!, WireCaptureState.Complete, null, WireCaptureFile.Unchanged, written), await agent.Captures.GetCaptureAsync(written.CaptureId!));

        await File.AppendAllTextAsync(written.CsvPath!, "x");
        Assert.Equal(WireCaptureFile.Changed, (await agent.Captures.GetCaptureAsync(written.CaptureId!)).File);

        File.Delete(written.CsvPath!);
        File.Delete(other.CsvPath!);
        Assert.Equal(new StoredCapture(written.CaptureId!, WireCaptureState.Complete, null, WireCaptureFile.Missing, written), await agent.Captures.GetCaptureAsync(written.CaptureId!));
    }

    [Fact]
    public async Task AnUnknownCapture_NamesTheOnesThatExist()
    {
        var agent = NewAgent();
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => agent.Captures.GetCaptureAsync("cap-0"));
        Assert.Contains("exportCsv", none.Message);

        var written = await agent.Captures.MoveRowsToCsvAsync(Result(Capture([Ai0], 1.0)), CancellationToken.None);
        File.Delete(written.CsvPath!);

        var some = await Assert.ThrowsAsync<InvalidOperationException>(() => agent.Captures.GetCaptureAsync("cap-0"));
        Assert.Contains(written.CaptureId!, some.Message);
    }

    [Fact]
    public async Task ACsv_NeverOverwritesAFileThatIsThere()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daqifi_test_{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(path, "mine");

        await Assert.ThrowsAsync<IOException>(
            () => Captures.WriteCaptureCsvAsync(path, Result(Capture([Ai0], 1.0)), CancellationToken.None));

        Assert.Equal("mine", await File.ReadAllTextAsync(path));
        File.Delete(path);
    }

    private static DaqifiAgent NewAgent() => new(new ServerOptions());

    /// <summary>A sink that was given <paramref name="values"/> on its first column, one per tick.</summary>
    private static SampleRowSink Capture(ChannelKey[] columns, params double[] values)
    {
        var sink = new SampleRowSink(columns, maxRows: 100);
        for (var i = 0; i < values.Length; i++)
        {
            Add(sink, columns[0], i, values[i]);
        }

        return sink;
    }

    private static void Add(SampleRowSink sink, ChannelKey channel, int tick, double value, uint? deviceTimestamp = null) =>
        sink.Add(LiveSampleCaptureTests.Sample(
            channel.Type, channel.Number, value, T0.AddMilliseconds(tick), deviceTimestamp));

    internal static CaptureResult Result(SampleRowSink sink)
    {
        var rows = sink.Complete();
        var statistics = sink.Statistics();
        return new CaptureResult(
            AgentHarness.DeviceId, 1000, true, 1000, rows.Count, sink.SampleCount, 0, 0, 0, 0,
            rows.Count > 1 ? (rows[^1].Timestamp - rows[0].Timestamp).TotalMilliseconds : 0, false,
            statistics, null, null, null, null, statistics.Select(s => s.Column).ToList(), rows);
    }

    /// <summary>Raises AI0 samples from inside the stream start, which the capture sends once it is subscribed.</summary>
    private static void RaiseWhenTheStreamStarts(FakeStreamingDevice device, params double[] values)
    {
        var channel = device.GetChannelsSnapshot().OfType<AnalogChannel>().Single(c => c.ChannelNumber == 0);
        device.OnSend = command =>
        {
            if (command.StartsWith(ScpiMessageProducer.StartStreaming(1).Data[..^1], StringComparison.Ordinal))
            {
                for (var i = 0; i < values.Length; i++)
                {
                    channel.SetActiveSample(new DataSample(T0.AddMilliseconds(i), values[i]));
                }
            }
        };
    }
}
