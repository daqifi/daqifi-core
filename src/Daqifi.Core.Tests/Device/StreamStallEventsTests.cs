using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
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

    private SilentDevice StreamingDevice(int rateHz)
    {
        var device = new SilentDevice { SampleRateHz = rateHz };
        device.SetTimeProviderForTesting(_clock);
        device.StreamStalled += (_, args) => Note("stalled", args);
        device.StreamResumed += (_, args) => Note("resumed", args);
        device.Connect();
        device.StartStreaming();
        return device;
    }

    private void Note(string name, StreamSilenceEventArgs args)
    {
        lock (_events)
        {
            _events.Add(name);
            _lastSilentTime = args.SilentTime;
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

    private async Task EventsAsync(int count)
    {
        while (Events().Length < count)
        {
            await Task.Delay(1);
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
}
