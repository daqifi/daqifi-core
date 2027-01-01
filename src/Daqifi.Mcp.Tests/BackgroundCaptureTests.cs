using System.Security.Cryptography;
using System.Text.Json;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Producers;
using Daqifi.Mcp.Tools;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// Tests for <c>start_capture</c>, <c>stop_capture</c> and what <c>get_capture</c> says in between:
/// a capture nobody waits for has to be found, stopped and trusted afterwards.
/// </summary>
public sealed class BackgroundCaptureTests : IAsyncLifetime
{
    private const string Id = AgentHarness.DeviceId;
    private const int AnHourMs = 3_600_000;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private static readonly DateTime T0 = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Local);

    private readonly DaqifiAgent _agent;
    private readonly FakeStreamingDevice _device;
    private readonly List<string> _files = [];

    public BackgroundCaptureTests()
    {
        (_agent, _device) = AgentHarness.WithConnectedDevice();
        ChannelLabelTests.Stream(_device, 0, 1.0, 5.0);
    }

    public async Task InitializeAsync() => await _agent.ConfigureAnalogChannelsAsync(Id, [0]);

    public async Task DisposeAsync()
    {
        await _agent.ShutdownAsync();
        _files.ForEach(File.Delete);
    }

    [Fact]
    public async Task ACapture_GoesOnAfterTheCallAndShowsWhatItHasSoFar()
    {
        var started = await StartAsync();
        Assert.Equal((WireCaptureState.Running, null, null), (started.State, started.Error, started.File));
        Assert.Null(started.Capture!.Sha256);

        Send(2, 9.0);
        Send(3, 1.0);

        // The samples are read on the capture's own flow, so its count is waited for.
        var soFar = await UntilAsync(started, c => c.Statistics[0].SampleCount == 4);
        Assert.Equal((9.0, 2.0), (soFar.Statistics[0].Maximum!.Value, soFar.Statistics[0].MaximumAtMs!.Value));
        Assert.Equal(3, soFar.RowCount);
    }

    // The lowest and highest value so far cannot show that a voltage was high, dropped, and stayed down.
    [Fact]
    public async Task TheNewestValue_IsShownOnlyWhileItRuns()
    {
        await _agent.LabelAnalogChannelAsync(Id, 0, "fan current", "A", 1, 0);
        var started = await StartAsync();
        Send(2, 9.0);
        Send(3, 1.5);
        await UntilAsync(started, c => c.Statistics[0].SampleCount == 4);

        var newest = Assert.Single((await _agent.Captures.GetCaptureAsync(started.CaptureId)).Latest!);
        Assert.Equal(("fan current", "A", 1.5), (newest.Name, newest.Unit, newest.Value));
        Assert.Equal(T0.AddMilliseconds(3), newest.Timestamp);

        Assert.Null((await _agent.Captures.StopCaptureAsync(started.CaptureId).WaitAsync(Bound)).Latest);
    }

    // JSON has no NaN, and one bad channel must not hide how the others are doing.
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task AValueThatIsNotANumber_StillGivesAnAnswer(double value)
    {
        var started = await StartAsync();
        Send(2, value);
        await UntilAsync(started, c => c.Statistics[0].SampleCount == 3);

        var running = await _agent.Captures.GetCaptureAsync(started.CaptureId);

        JsonSerializer.Serialize(running, ToolRegistration.SerializerOptions);
        var newest = Assert.Single(running.Latest!);
        Assert.Null(newest.Value);
        Assert.Equal(T0.AddMilliseconds(2), newest.Timestamp);
    }

    [Fact]
    public async Task OneAnswer_DescribesOneMoment()
    {
        var started = await StartAsync();
        using var stop = new CancellationTokenSource();
        var ramp = Task.Run(() =>
        {
            for (var i = 2; !stop.IsCancellationRequested; i++)
            {
                Send(i, i);
            }
        });

        for (var i = 0; i < 500; i++)
        {
            var running = await _agent.Captures.GetCaptureAsync(started.CaptureId);
            if (running.Latest![0].Value is { } newest)
            {
                Assert.InRange(newest, running.Capture!.Statistics[0].Minimum!.Value, running.Capture.Statistics[0].Maximum!.Value);
            }
        }

        await stop.CancelAsync();
        await ramp;
    }

    [Fact]
    public async Task Stop_KeepsEveryRowWithItsHash()
    {
        var started = await StartAsync();
        Send(2, 9.0);
        await UntilAsync(started, c => c.Statistics[0].SampleCount == 3);

        var stopped = await _agent.Captures.StopCaptureAsync(started.Capture!.CaptureId!).WaitAsync(Bound);

        Assert.Equal((WireCaptureState.Stopped, WireCaptureFile.Unchanged), (stopped.State, stopped.File));
        Assert.Equal(3, stopped.Capture!.RowCount);
        var bytes = await File.ReadAllBytesAsync(stopped.Capture.CsvPath!);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), stopped.Capture.Sha256);
        Assert.Equal(
            new[]
            {
                "Time,DeviceTimestampTicks,AI0 (V)",
                $"{T0:O},,1",
                $"{T0.AddMilliseconds(1):O},,5",
                $"{T0.AddMilliseconds(2):O},,9",
            },
            await File.ReadAllLinesAsync(stopped.Capture.CsvPath!));
        Assert.Equal(ScpiMessageProducer.StopStreaming.Data, _device.Sent[^1]);

        // Again changes nothing, and the device is free.
        Assert.Equal(WireCaptureState.Stopped, (await _agent.Captures.StopCaptureAsync(started.Capture.CaptureId!)).State);
        await _agent.SetSampleRateAsync(Id, 100);
    }

    [Fact]
    public async Task ACaptureThatRunsItsTime_IsCompleteAndCanBeQueried()
    {
        var started = await StartAsync(Captures.MinCaptureDurationMs);
        var id = started.Capture!.CaptureId!;

        var ended = await EndedAsync(id);

        Assert.Equal(WireCaptureState.Complete, ended.State);
        var found = await _agent.Captures.FindCaptureEventsAsync(id, "AI0", WireThresholdSide.Above, 4, 0, 0, 0, null, 0, 20);
        Assert.Equal(1, found.EventCount);
    }

    [Fact]
    public async Task WhileItRuns_TheDeviceIsRefusedNotQueuedFor_AndCanStillBeLookedAt()
    {
        var id = (await StartAsync()).Capture!.CaptureId!;

        foreach (var call in new Func<Task>[]
        {
            () => _agent.Captures.StartCaptureAsync(Id, 1000),
            () => _agent.Captures.CaptureSamplesAsync(Id, 1000, 1, false, CancellationToken.None),
            () => _agent.Captures.ReadChannelValuesAsync(Id, 1000, CancellationToken.None),
            () => _agent.ConfigureAnalogChannelsAsync(Id, [0, 1]),
            () => _agent.LabelAnalogChannelAsync(Id, 0, "x", "A", 1, 0),
            () => _agent.SetSampleRateAsync(Id, 10),
            () => _agent.SetDigitalOutputAsync(Id, 0, true),
            () => _agent.SdLogs.ListSdFilesAsync(Id, CancellationToken.None),
        })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(call).WaitAsync(Bound);
            Assert.Contains(id, ex.Message);
            Assert.Contains("stop_capture", ex.Message);
        }

        Assert.True(_agent.GetStatus(Id).Streaming);
        Assert.NotEmpty(_agent.ListChannels(Id).Channels);

        var early = await Assert.ThrowsAsync<InvalidOperationException>(() => _agent.Captures.MeasureCaptureAsync(id, null, 0, null, 1));
        Assert.Contains("still running", early.Message);
    }

    [Fact]
    public async Task Disconnecting_StopsTheCaptureAndFinishesItsFile()
    {
        var id = (await StartAsync()).Capture!.CaptureId!;

        await _agent.DisconnectAsync(Id).WaitAsync(Bound);

        var ended = await _agent.Captures.GetCaptureAsync(id);
        Assert.Equal((WireCaptureState.Stopped, WireCaptureFile.Unchanged), (ended.State, ended.File));
        Assert.Equal(2, ended.Capture!.RowCount);
    }

    [Fact]
    public async Task ACaptureThatFails_KeepsItsRowsAndSaysTheyAreNotAll()
    {
        var id = (await StartAsync()).Capture!.CaptureId!;
        _device.BeforeLiveStreamTeardown = () => throw new IOException("unplugged");

        await _agent.Captures.StopCaptureAsync(id).WaitAsync(Bound);

        var ended = await EndedAsync(id);
        Assert.Equal((WireCaptureState.Failed, WireCaptureFile.Unchanged), (ended.State, ended.File));
        Assert.Equal("unplugged", ended.Error);
        Assert.Equal(2, ended.Capture!.RowCount);
        Assert.Equal(2, (await _agent.Captures.MeasureCaptureAsync(id, null, 0, null, 1)).RowCount);
    }

    [Fact]
    public async Task ADiskThatIsNearlyFull_RefusesTheStart()
    {
        _agent.Captures.FreeDiskBytes = _ => BackgroundCapture.DiskReserveBytes - 1;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _agent.Captures.StartCaptureAsync(Id, AnHourMs));

        Assert.Contains("999 MB free", refused.Message);
        Assert.Contains("was not started", refused.Message);
        Assert.DoesNotContain(_device.Sent, c => c.StartsWith(ScpiMessageProducer.StartStreaming(1).Data[..^1], StringComparison.Ordinal));
    }

    // A capture that nobody watches must not take the last of the disk.
    [Fact]
    public async Task ADiskThatFillsUp_EndsTheCaptureAndKeepsItsRows()
    {
        long? free = null;
        _agent.Captures.FreeDiskBytes = _ => free;
        var id = (await StartAsync()).Capture!.CaptureId!;
        free = 0;
        await Task.Delay(1100); // the disk is looked at once a second
        Send(2, 9.0);

        var ended = await EndedAsync(id);

        Assert.Equal((WireCaptureState.Failed, WireCaptureFile.Unchanged), (ended.State, ended.File));
        Assert.Contains("ended early", ended.Error);
        Assert.Equal(2, ended.Capture!.RowCount);
    }

    [Fact]
    public void TheDiskOfTheCaptures_CanBeRead() =>
        Assert.True(BackgroundCapture.FreeDiskBytes(Path.GetDirectoryName(Captures.CapturePath("x"))!) > 0);

    // A device that lets go ends the stream without an exception. The capture had an hour to go.
    [Fact]
    public async Task AStreamThatEndsByItself_IsNotACompleteCapture()
    {
        var id = (await StartAsync()).Capture!.CaptureId!;

        _device.Disconnect();

        var ended = await EndedAsync(id);
        Assert.Equal(WireCaptureState.Failed, ended.State);
        Assert.Contains("stream ended", ended.Error);
        Assert.Equal(2, ended.Capture!.RowCount);
    }

    // The link stays up and the data stops. Rates, gaps and drops all look perfect then.
    [Fact]
    public async Task DataThatStopsBeforeTheEnd_IsNotACompleteCapture()
    {
        var id = (await StartAsync(2500)).Capture!.CaptureId!;

        var ended = await EndedAsync(id);

        Assert.Equal((WireCaptureState.Failed, WireCaptureFile.Unchanged), (ended.State, ended.File));
        Assert.Contains("No data arrived in the last", ended.Error);
        Assert.InRange(ended.Capture!.LongestSilenceMs, 2000, ended.Capture.DurationMs);
        Assert.Equal(2, ended.Capture.RowCount);
    }

    // The row of the first sample is not finished yet, which is not the same as no data.
    [Fact]
    public async Task TheFirstAnswer_DoesNotSayThatNothingArrived()
    {
        ChannelLabelTests.Stream(_device, 0, 1.0);

        var capture = (await StartAsync()).Capture!;

        Assert.Equal((1, 0), (capture.SampleCount, capture.RowCount));
        Assert.Null(capture.CsvError);
        Assert.NotNull(capture.CsvPath);
    }

    [Fact]
    public async Task ACaptureThatCannotStart_FailsTheCallAndHoldsNothing()
    {
        await _agent.ConfigureAnalogChannelsAsync(Id, []);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _agent.Captures.StartCaptureAsync(Id, 1000));

        Assert.Contains("No channels are enabled", ex.Message);
        await _agent.ConfigureAnalogChannelsAsync(Id, [0]);
    }

    [Fact]
    public async Task ASilentDevice_IsStartedAndSaysSo()
    {
        _device.OnSend = null;

        var started = await StartAsync();
        Assert.Equal((WireCaptureState.Running, 0), (started.State, started.Capture!.RowCount));
        var stopped = await _agent.Captures.StopCaptureAsync(started.Capture.CaptureId!).WaitAsync(Bound);

        Assert.Null(stopped.Capture!.CsvPath);
        Assert.Contains("No samples", stopped.Capture.CsvError);
        Assert.False(File.Exists(Captures.CapturePath(stopped.Capture.CaptureId!)));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _agent.Captures.MeasureCaptureAsync(stopped.Capture.CaptureId!, null, 0, null, 1));
    }

    // Shorter than any silence that counts as "the data stopped", and still not a measurement.
    [Fact]
    public async Task ATimedCaptureWithoutAnySample_IsNotComplete()
    {
        _device.OnSend = null;

        // One that is over before start_capture answers is refused there; a longer one says it afterwards.
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(300));
        Assert.Contains("No data arrived", refused.Message);

        var ended = await EndedAsync((await StartAsync(2200)).CaptureId);
        Assert.Equal(WireCaptureState.Failed, ended.State);
        Assert.Contains("No data arrived during", ended.Error);
    }

    // Unix lets a file be deleted while it is written, and the writer does not notice.
    [Fact]
    public async Task AFileThatIsGoneWhenTheCaptureStops_IsReportedMissing()
    {
        var capture = (await StartAsync()).Capture!;
        try
        {
            File.Delete(capture.CsvPath!);
        }
        catch (IOException)
        {
            return; // Windows does not
        }

        Assert.Equal(WireCaptureFile.Missing, (await _agent.Captures.StopCaptureAsync(capture.CaptureId!).WaitAsync(Bound)).File);
    }

    // Until the device is free the capture has nothing to show, but it has its id and can be stopped.
    [Fact]
    public async Task ACaptureThatStillWaitsForTheDevice_CanBeStopped()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = _device.RunExclusiveAsync(async _ =>
        {
            held.SetResult();
            await release.Task;
            return 0;
        });
        await held.Task;

        var waiting = await _agent.Captures.StartCaptureAsync(Id, AnHourMs);
        Assert.Equal((WireCaptureState.Running, null), (waiting.State, waiting.Capture));
        Assert.StartsWith("cap-", waiting.CaptureId);
        _files.Add(Captures.CapturePath(waiting.CaptureId));
        var stopping = _agent.Captures.StopCaptureAsync(waiting.CaptureId);
        release.SetResult();
        await other;

        Assert.Equal(WireCaptureState.Stopped, (await stopping.WaitAsync(Bound)).State);
    }

    // Another call can hold the device for half an hour. Letting go of the device cannot wait for that.
    [Fact]
    public async Task DisconnectingWhileACaptureStillWaits_DoesNotWaitWithIt()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = _device.RunExclusiveAsync(async _ =>
        {
            held.SetResult();
            await release.Task;
            return 0;
        });
        await held.Task;
        await StartAsync();

        await _agent.DisconnectAsync(Id).WaitAsync(Bound);

        Assert.False(other.IsCompleted);
        release.SetResult();
        await other.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Theory]
    [InlineData(0, Captures.MinCaptureDurationMs)]
    [InlineData(AnHourMs, AnHourMs)]
    [InlineData(int.MaxValue, 86_400_000)]
    public void TheDuration_IsClampedToADay(int requestedMs, int expectedMs) =>
        Assert.Equal(
            expectedMs,
            Captures.ClampLiveWindow(
                requestedMs, Captures.MinCaptureDurationMs, Captures.MaxBackgroundCaptureDurationMs).TotalMilliseconds);

    private async Task<StoredCapture> StartAsync(int durationMs = AnHourMs)
    {
        var started = await _agent.Captures.StartCaptureAsync(Id, durationMs).WaitAsync(Bound);
        _files.Add(Captures.CapturePath(started.CaptureId));
        return started;
    }

    private void Send(int atMs, double volts) =>
        _device.GetChannelsSnapshot().OfType<AnalogChannel>().Single(c => c.ChannelNumber == 0)
            .SetActiveSample(new DataSample(T0.AddMilliseconds(atMs), volts));

    private async Task<CaptureResult> UntilAsync(StoredCapture capture, Func<CaptureResult, bool> has)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (true)
        {
            var now = (await _agent.Captures.GetCaptureAsync(capture.CaptureId, bound.Token)).Capture!;
            if (has(now))
            {
                return now;
            }

            await Task.Delay(5, bound.Token);
        }
    }

    private async Task<StoredCapture> EndedAsync(string id)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (true)
        {
            var now = await _agent.Captures.GetCaptureAsync(id, bound.Token);
            if (now.State != WireCaptureState.Running)
            {
                return now;
            }

            await Task.Delay(5, bound.Token);
        }
    }
}
