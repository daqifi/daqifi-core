using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Producers;

namespace Daqifi.Mcp.Tests;

/// <summary>Tests that a capture whose data stopped does not look complete.</summary>
public class CaptureSilenceTests
{
    private static readonly DateTime T0 = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Local);

    // The rates are measured from the first sample to the last, so without this a stream that ended
    // early looks complete.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACaptureOfAStreamThatStops_SaysSo(bool withAnEdge)
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(AgentHarness.DeviceId, [0]);
        RaiseWhenTheStreamStarts(device, 1.0, 2.0, 3.0);

        var capture = withAnEdge
            ? (await agent.Captures.DriveAndCaptureAsync(
                AgentHarness.DeviceId, 0, high: true, delayMs: 0, pulseWidthMs: 0, durationMs: 1200, maxRows: 100,
                CancellationToken.None)).Capture
            : await agent.Captures.CaptureSamplesAsync(
                AgentHarness.DeviceId, 1200, maxRows: 100, exportCsv: false, CancellationToken.None);

        Assert.StartsWith("No data arrived in the last", capture.Warning);
        Assert.InRange(capture.LongestSilenceMs, 500, capture.DurationMs);
    }

    [Theory]
    [InlineData(1000, 3, 400, null)]
    [InlineData(1000, 3, 600, "No data arrived in the last 600 ms of the capture.")]
    [InlineData(1, 3, 6000, null)]
    [InlineData(1000, 0, 250, "No data arrived during the capture.")]
    public void TheWarning_IsForASilenceLongerThanTheRateExplains(
        int sampleRateHz, long sampleCount, int silentMs, string? expected)
    {
        var silence = TimeSpan.FromMilliseconds(silentMs);

        Assert.Equal(
            expected,
            LiveCaptureRunner.SilenceWarning(new(sampleCount, silence, default, silence, silence), sampleRateHz));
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
