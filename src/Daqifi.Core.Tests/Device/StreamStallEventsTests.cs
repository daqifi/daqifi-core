using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.Device.SdCard;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A stream that stops sending frames while its connection stays open, and what
/// <see cref="DaqifiStreamingDevice"/> says about it (#1207).
/// </summary>
public class StreamStallEventsTests
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    private readonly FakeTimeProvider _clock = new();
    private readonly List<string> _events = [];
    private TaskCompletionSource _awaited = new();
    private int _awaitedCount;
    private TimeSpan _lastSilentTime;

    [Fact]
    public async Task FramesStopAndComeBack_RaisesStalledOnceAndThenResumedOnce()
    {
        using var device = StreamingDevice(rateHz: 100);
        device.SendFrame();
        await PumpAsync(seconds: 3);
        Assert.Empty(Events());

        await PumpUntilEventsAsync(1);
        Assert.Equal(["stalled"], Events());
        Assert.True(_lastSilentTime >= TimeSpan.FromSeconds(5), $"Reported after {_lastSilentTime}.");
        Assert.True(device.IsStreaming);
        Assert.True(device.IsConnected);

        // Still silent: it is the same silence, and it is not reported again.
        await PumpAsync(seconds: 30);
        Assert.Equal(["stalled"], Events());

        device.SendFrame();
        await PumpUntilEventsAsync(2);
        Assert.Equal(["stalled", "resumed"], Events());
        Assert.True(_lastSilentTime >= TimeSpan.FromSeconds(30), $"Resumed after {_lastSilentTime}.");

        // The next silence is a new one.
        await PumpUntilEventsAsync(3);
        Assert.Equal(["stalled", "resumed", "stalled"], Events());
    }

    [Fact]
    public async Task StreamAtOneHertz_IsNotStalledBeforeTwentyPeriods()
    {
        using var device = StreamingDevice(rateHz: 1);

        await PumpAsync(seconds: 19);
        Assert.Empty(Events());

        // The first frame never came, and that is reported too.
        await PumpUntilEventsAsync(1);
        Assert.Equal(["stalled"], Events());
        Assert.True(_lastSilentTime >= TimeSpan.FromSeconds(20), $"Reported after {_lastSilentTime}.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamThatIsStoppedOrDisconnected_RaisesNothing(bool stop)
    {
        using var device = StreamingDevice(rateHz: 100);
        device.SendFrame();
        if (stop)
        {
            device.StopStreaming();
        }
        else
        {
            device.Disconnect();
        }

        await FakeClockPump.UntilAsync(_clock, device.StallWatch.Loop, OneSecond, "The watch outlived its stream.");
        Assert.Empty(Events());
    }

    [Fact]
    public async Task StartSentAgainDuringTheStream_IsStillOneSilence()
    {
        using var device = new BoardDevice(new SdBoardDouble { IsUsbConnection = false });
        Watch(device);
        device.StartStreaming();
        device.SendFrame();

        // What a caller can do to wake a board that went mute: the typed start does nothing then.
        device.Send(ScpiMessageProducer.StartStreaming(50));
        await PumpUntilEventsAsync(1);
        device.Send(ScpiMessageProducer.StartStreaming(50));
        await PumpAsync(seconds: 30);
        Assert.Equal(["stalled"], Events());

        device.SendFrame();
        await PumpUntilEventsAsync(2);

        // The clock can have run ahead of the watch, and a new silence would soon count from there.
        device.SendFrame();
        await PumpAsync(seconds: 3);
        Assert.Equal(["stalled", "resumed"], Events());
    }

    [Fact]
    public async Task StartSentAgainEachSecond_DoesNotHideTheStallOrItsEnd()
    {
        using var device = new BoardDevice(new SdBoardDouble { IsUsbConnection = false });
        Watch(device);
        device.StartStreaming();
        device.SendFrame();

        await RetryAsync(seconds: 30);
        Assert.Equal(["stalled"], Events());

        device.SendFrame();
        await RetryAsync(seconds: 3);
        Assert.Equal(["stalled", "resumed"], Events());

        async Task RetryAsync(int seconds)
        {
            for (var second = 0; second < seconds; second++)
            {
                device.Send(ScpiMessageProducer.StartStreaming(100));
                await PumpAsync(seconds: 1);
            }
        }
    }

    [Fact]
    public async Task StartSentAgainAtASlowRate_GivesTheSlowStreamItsTime()
    {
        using var device = new BoardDevice(new SdBoardDouble { IsUsbConnection = false });
        Watch(device);
        device.StartStreaming();
        device.Send(ScpiMessageProducer.StartStreaming(1));

        await PumpAsync(seconds: 19);
        Assert.Empty(Events());

        await PumpUntilEventsAsync(1);
        Assert.True(_lastSilentTime >= TimeSpan.FromSeconds(20), $"Reported after {_lastSilentTime}.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlersOfAStreamStartedInAnExclusiveOperation_WaitForTheOperationThatRunsThen(bool flowSuppressed)
    {
        using var device = new SilentDevice { SampleRateHz = 100 };
        device.SetTimeProviderForTesting(_clock);
        device.Connect();
        await device.RunExclusiveAsync(_ =>
        {
            if (flowSuppressed)
            {
                using (ExecutionContext.SuppressFlow())
                {
                    device.StartStreaming();
                }
            }
            else
            {
                device.StartStreaming();
            }

            return Task.CompletedTask;
        });

        await AssertHandlerWaitsAsync(device, handler => device.StreamStalled += handler);
        await AssertHandlerWaitsAsync(device, handler => device.StreamResumed += handler, device.SendFrame);
    }

    /// <summary>
    /// Raises an event while another operation holds the device, and checks that what its handler
    /// asks of the device runs after that operation.
    /// </summary>
    private async Task AssertHandlerWaitsAsync(
        DaqifiStreamingDevice device, Action<EventHandler<StreamSilenceEventArgs>> subscribe, Action? cause = null)
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe((_, _) => asked.TrySetResult(device.RunExclusiveAsync(_ => Task.FromResult(release.Task.IsCompleted))));

        var other = device.RunExclusiveAsync(async _ =>
        {
            holding.SetResult();
            await release.Task;
        });
        await holding.Task;

        try
        {
            cause?.Invoke();
            await FakeClockPump.UntilAsync(_clock, asked.Task, OneSecond, "The event never came.");
        }
        finally
        {
            release.SetResult();
        }

        await other;
        Assert.True(await await asked.Task, "The handler's operation ran while another one held the device.");
    }

    private SilentDevice StreamingDevice(int rateHz)
    {
        var device = new SilentDevice { SampleRateHz = rateHz };
        Watch(device);
        device.StartStreaming();
        return device;
    }

    private void Watch(DaqifiStreamingDevice device)
    {
        device.SetTimeProviderForTesting(_clock);
        device.StreamStalled += (_, args) => Note("stalled", args);
        device.StreamResumed += (_, args) => Note("resumed", args);
        device.Connect();
    }

    private void Note(string name, StreamSilenceEventArgs args)
    {
        lock (_events)
        {
            _events.Add(name);
            _lastSilentTime = args.SilentTime;
            if (_events.Count == _awaitedCount)
            {
                _awaited.TrySetResult();
            }
        }
    }

    private string[] Events()
    {
        lock (_events)
        {
            return [.. _events];
        }
    }

    private async Task PumpAsync(int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            _clock.Advance(OneSecond);
            await Task.Delay(1);
        }
    }

    private Task PumpUntilEventsAsync(int count) =>
        FakeClockPump.UntilAsync(_clock, EventsAsync(count), OneSecond, $"Event {count} never came.");

    /// <summary>
    /// Done in the moment that the event comes. A look from time to time would see it late, and the
    /// clock runs on until then: on a busy computer far enough for the next stall.
    /// </summary>
    private Task EventsAsync(int count)
    {
        lock (_events)
        {
            _awaitedCount = count;
            _awaited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_events.Count >= count)
            {
                _awaited.SetResult();
            }

            return _awaited.Task;
        }
    }

    /// <summary>A connected device that sends a frame only when the test says so.</summary>
    private sealed class SilentDevice() : DaqifiStreamingDevice("Silent")
    {
        private uint _ticks;

        public override void Send<T>(IOutboundMessage<T> message)
        {
        }

        public void SendFrame() =>
            OnStreamMessageReceived(new DaqifiOutMessage { MsgTimeStamp = _ticks += 500_000 });
    }

    /// <summary>A device on a link, which a raw command goes out on.</summary>
    private sealed class BoardDevice(SdBoardDouble board) : DaqifiStreamingDevice("Board", board)
    {
        private uint _ticks;

        public void SendFrame() =>
            OnStreamMessageReceived(new DaqifiOutMessage { MsgTimeStamp = _ticks += 500_000 });
    }
}
