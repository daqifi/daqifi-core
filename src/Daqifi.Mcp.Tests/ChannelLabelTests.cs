using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// Tests for <c>label_analog_channel</c>: the name, unit and scale of what is wired to an input, in
/// every place a value is reported.
/// </summary>
public class ChannelLabelTests
{
    private const string Id = AgentHarness.DeviceId;
    private static readonly DateTime T0 = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Local);

    [Fact]
    public async Task ALabel_IsInTheChannelListing()
    {
        var (agent, _) = AgentHarness.WithConnectedDevice();

        var answer = await agent.LabelAnalogChannelAsync(Id, 1, " supply current ", "A", 10, -0.5);

        Assert.Equal(("supply current", "A", 10d, -0.5), (answer.Name, answer.Unit, answer.Gain!.Value, answer.Offset!.Value));
        var channels = agent.ListChannels(Id).Channels;
        Assert.Equal(answer, channels.Single(c => c.Type == WireChannelType.Analog && c.Channel == 1));
        Assert.All(
            channels.Where(c => c.Type == WireChannelType.Digital),
            c => Assert.Equal((null, null, null), (c.Unit, c.Gain, c.Offset)));
    }

    [Fact]
    public async Task ACapture_ReportsConvertedValuesAndTheUnitAndName()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(Id, [0, 1]);
        await agent.LabelAnalogChannelAsync(Id, 0, "supply current", "A", 10, -0.5);
        Stream(device, 0, 0.25, 0.35);

        var capture = await agent.Captures.CaptureSamplesAsync(Id, 60_000, 1, exportCsv: false, CancellationToken.None);

        var labelled = capture.Statistics[0];
        Assert.Equal(("AI0", "supply current", "A"), (labelled.Column, labelled.Name, labelled.Unit));
        Assert.Equal(2.0, labelled.Minimum!.Value, 9);
        Assert.Equal(3.0, labelled.Maximum!.Value, 9);
        Assert.Equal(2.0, capture.Rows[0].Values[0]!.Value, 9);
        Assert.Equal((null, "V"), (capture.Statistics[1].Name, capture.Statistics[1].Unit));
    }

    [Fact]
    public async Task ASpotReading_IsConvertedAndKeepsTheRawCount()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(Id, [0]);
        await agent.LabelAnalogChannelAsync(Id, 0, null, "degC", 100, 0);
        Stream(device, 0, 0.251);

        var reading = Assert.Single((await agent.Captures.ReadChannelValuesAsync(Id, 30_000, CancellationToken.None)).Channels);

        Assert.Equal(25.1, reading.Value!.Value, 9);
        Assert.Equal((null, "degC"), (reading.Name, reading.Unit));
    }

    [Fact]
    public async Task PassingOnlyTheChannel_GoesBackToVolts()
    {
        var (agent, _) = AgentHarness.WithConnectedDevice();
        var before = agent.ListChannels(Id).Channels[0];
        await agent.LabelAnalogChannelAsync(Id, 0, "pressure", "psi", 20, 0);

        var after = await agent.LabelAnalogChannelAsync(Id, 0, null, null, 1, 0);

        Assert.Equal((before.Name, "V", 1d, 0d), (after.Name, after.Unit, after.Gain!.Value, after.Offset!.Value));
    }

    [Fact]
    public async Task ALabel_SurvivesAChannelConfiguration()
    {
        var (agent, _) = AgentHarness.WithConnectedDevice();
        await agent.LabelAnalogChannelAsync(Id, 0, "pressure", "psi", 20, 0);

        await agent.ConfigureAnalogChannelsAsync(Id, [0, 1, 2]);

        Assert.Equal(("pressure", "psi"), (agent.ListChannels(Id).Channels[0].Name, agent.ListChannels(Id).Channels[0].Unit));
    }

    [Theory]
    [InlineData(10, 0, null, "needs a unit")]
    [InlineData(1, 0.5, " ", "needs a unit")]
    [InlineData(1, 0, "A\nB", "control characters")]
    public async Task ALabelThatWouldMisreportTheUnit_IsRefused(double gain, double offset, string? unit, string says)
    {
        var (agent, _) = AgentHarness.WithConnectedDevice();
        var before = agent.ListChannels(Id).Channels[0];

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.LabelAnalogChannelAsync(Id, 0, "x", unit, gain, offset));

        Assert.Contains(says, ex.Message);
        Assert.Equal(before, agent.ListChannels(Id).Channels[0]);
    }

    [Fact]
    public async Task AnUnknownChannel_NamesTheOnesThatExist()
    {
        var (agent, _) = AgentHarness.WithConnectedDevice(analogChannels: 2);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.LabelAnalogChannelAsync(Id, 7, "x", "A", 1, 0));

        Assert.Contains("0, 1", ex.Message);
    }

    // Values under one column must have one unit.
    [Fact]
    public async Task ALabel_WaitsForARunningCaptureToEnd()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(Id, [0]);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tearingDown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        device.BeforeLiveStreamTeardown = () =>
        {
            tearingDown.TrySetResult();
            return held.Task;
        };
        Stream(device, 0, 1.0, 2.0);
        var capture = agent.Captures.CaptureSamplesAsync(Id, 60_000, 1, exportCsv: false, CancellationToken.None);
        await tearingDown.Task.WaitAsync(TimeSpan.FromSeconds(60));

        var label = agent.LabelAnalogChannelAsync(Id, 0, "x", "A", 10, 0);

        Assert.False(label.IsCompleted);
        Assert.Equal("V", agent.ListChannels(Id).Channels[0].Unit ?? "V");
        held.SetResult();
        Assert.Equal("V", (await capture).Statistics[0].Unit);
        Assert.Equal("A", (await label).Unit);
    }

    [Fact]
    public async Task AUnitWithAComma_StaysOneCsvColumn()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(Id, [0]);
        await agent.LabelAnalogChannelAsync(Id, 0, null, "A, \"rms\"", 1, 0);
        Stream(device, 0, 1.0, 2.0);
        var capture = await agent.Captures.CaptureSamplesAsync(Id, 60_000, 1, exportCsv: false, CancellationToken.None);
        var path = Path.Combine(Path.GetTempPath(), $"daqifi_test_{Guid.NewGuid():N}.csv");

        await Captures.WriteCaptureCsvAsync(path, capture, CancellationToken.None);

        try
        {
            Assert.Equal("Time,DeviceTimestampTicks,\"AI0 (A, \"\"rms\"\")\"", (await File.ReadAllLinesAsync(path))[0]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Raises samples as the decoder does, with the channel's scaling, once the stream starts.</summary>
    internal static void Stream(FakeStreamingDevice device, int number, params double[] volts)
    {
        var channel = device.GetChannelsSnapshot().OfType<AnalogChannel>().Single(c => c.ChannelNumber == number);
        device.OnSend = command =>
        {
            if (command.StartsWith(ScpiMessageProducer.StartStreaming(1).Data[..^1], StringComparison.Ordinal))
            {
                for (var i = 0; i < volts.Length; i++)
                {
                    channel.SetActiveSample(new DataSample(T0.AddMilliseconds(i), volts[i]) { Scaling = channel.Scaling });
                }
            }
        };
    }
}
