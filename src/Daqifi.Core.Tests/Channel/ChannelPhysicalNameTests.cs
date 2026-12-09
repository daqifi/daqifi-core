using System;
using Daqifi.Core.Channel;
using Xunit;

namespace Daqifi.Core.Tests.Channel;

/// <summary>
/// <see cref="IChannel.PhysicalName"/>: the pin name a rename does not change (issue #1104).
/// </summary>
public class ChannelPhysicalNameTests
{
    [Theory]
    [InlineData(0, "AI0")]
    [InlineData(5, "AI5")]
    [InlineData(15, "AI15")]
    public void AnalogChannel_PhysicalName_IsAiAndTheChannelNumber(int number, string expected)
    {
        var channel = new AnalogChannel(number);

        Assert.Equal(expected, channel.PhysicalName);
        Assert.Equal(expected, ((IChannel)channel).PhysicalName);
    }

    [Theory]
    [InlineData(0, "DIO0")]
    [InlineData(3, "DIO3")]
    [InlineData(15, "DIO15")]
    public void DigitalChannel_PhysicalName_IsDioAndTheChannelNumber(int number, string expected)
    {
        var channel = new DigitalChannel(number);

        Assert.Equal(expected, channel.PhysicalName);
        Assert.Equal(expected, ((IChannel)channel).PhysicalName);
    }

    [Theory]
    [InlineData(0, "AO0")]
    [InlineData(7, "AO7")]
    public void AnalogOutputChannel_PhysicalName_IsAoAndTheChannelNumber(int number, string expected)
    {
        var channel = new AnalogOutputChannel(number);

        Assert.Equal(expected, channel.PhysicalName);
        Assert.Equal(expected, ((IChannel)channel).PhysicalName);
    }

    [Fact]
    public void PhysicalName_IsNotChangedByARename()
    {
        IChannel analog = new AnalogChannel(5);
        IChannel digital = new DigitalChannel(3);
        IChannel output = new AnalogOutputChannel(1);

        analog.Name = "Light";
        digital.Name = "Door";
        output.Name = "Heater";

        Assert.Equal("AI5", analog.PhysicalName);
        Assert.Equal("DIO3", digital.PhysicalName);
        Assert.Equal("AO1", output.PhysicalName);
    }

    [Theory]
    [InlineData(ChannelType.Analog, 2, "AI2")]
    [InlineData(ChannelType.Digital, 9, "DIO9")]
    [InlineData(ChannelType.AnalogOutput, 0, "AO0")]
    public void DefaultImplementation_CalculatesTheNameFromTypeAndNumber(ChannelType type, int number, string expected)
    {
        // An implementation written before PhysicalName existed does not declare it.
        IChannel channel = new LegacyChannel(type, number);

        Assert.Equal(expected, channel.PhysicalName);
    }

    /// <summary>
    /// An <see cref="IChannel"/> implementation that does not implement <see cref="IChannel.PhysicalName"/>.
    /// </summary>
    private sealed class LegacyChannel(ChannelType type, int number) : IChannel
    {
        public int ChannelNumber => number;

        public string Name { get; set; } = "Legacy";

        public bool IsEnabled => false;

        public ChannelType Type => type;

        public ChannelDirection Direction => ChannelDirection.Input;

        public IDataSample? ActiveSample => null;

        public event EventHandler<SampleReceivedEventArgs>? SampleReceived
        {
            add { }
            remove { }
        }
    }
}
