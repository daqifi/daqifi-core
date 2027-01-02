using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Tests.TestSupport;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A board that is not a Nyquist works with no code for it: everything it has of its own comes from what
/// it says about itself (ADR 0004).
/// </summary>
public class CustomBoardTests
{
    [Fact]
    public async Task ACustomBoard_ConnectsStreamsAndDrives_ByItsOwnDescription()
    {
        await using var board = new CustomBoard();
        await using var device = await DaqifiDeviceFactory.ConnectTcpAsync(IPAddress.Loopback, board.Port);

        Assert.Equal(DeviceType.Unknown, device.Metadata.DeviceType);
        Assert.Equal("Pump rig", device.Metadata.ProductName);

        var channels = device.GetChannelsSnapshot();
        Assert.Equal(20, channels.Count(c => c.Type == ChannelType.Analog));
        Assert.Equal(["AI0", "Pump pressure"], channels.Where(c => c.Type == ChannelType.Analog && c.ChannelNumber is (0 or 19)).Select(c => c.Name));
        Assert.Equal(["Valve 1", "Valve 2"], channels.Where(c => c.Type == ChannelType.AnalogOutput).Select(c => c.Name));
        Assert.Equal([1, 2], channels.OfType<IDigitalChannel>().Where(c => c.IsPwmCapable).Select(c => c.ChannelNumber));

        Assert.False(device.Supports(DeviceFeature.SdStorageQuery));
        Assert.True(device.Supports(DeviceFeature.AnalogOutput));

        var samples = new ConcurrentQueue<(int Channel, double Volts, double Reading, string? Unit)>();
        foreach (var number in new[] { 0, 1, 19 })
        {
            var input = channels.OfType<AnalogChannel>().Single(c => c.ChannelNumber == number);
            device.EnableChannel(input);
            input.SampleReceived += (_, e) => samples.Enqueue(
                (number, e.Sample.Value, e.Sample.ScaledValue, e.Sample.Unit));
        }

        device.StartStreaming();
        await WaitUntil.ThatAsync(
            () => samples.Select(s => s.Channel).Distinct().Count() == 3, "every enabled input delivers samples");

        // 2.5 V on all of them: on the coarse converter, on the fine one, and behind the sensor.
        Assert.All(samples, s => Assert.Equal(2.5, s.Volts, 6));
        Assert.Contains((0, 2.5, 2.5, "V"), samples);
        Assert.Contains((19, 2.5, 50.0, "psi"), samples);

        device.StopStreaming();
        device.SetPwmFrequency(2000);
        await WaitUntil.ThatAsync(
            () => board.Commands.Any(c => c.StartsWith("PWM:", StringComparison.Ordinal)
                && c.EndsWith(" 1,2000", StringComparison.Ordinal)),
            "the frequency goes to a pin that can do PWM");
    }

    [Fact]
    public void WhatTheCallerSet_StaysWhenTheBoardIsReadAgain()
    {
        var device = DescribedBoard();
        var pressure = device.GetChannelsSnapshot().OfType<AnalogChannel>().Single(c => c.ChannelNumber == 19);
        var mine = new ChannelScaling(1000, 0, "mV");
        pressure.Name = "My sensor";
        pressure.Scaling = mine;

        device.Read(CustomBoard.Document);

        Assert.Equal("My sensor", pressure.Name);
        Assert.Same(mine, pressure.Scaling);
    }

    [Fact]
    public void AUnitTheCallerCleared_StaysClearedAfterAStatus()
    {
        var device = DescribedBoard();
        var pressure = device.GetChannelsSnapshot().OfType<AnalogChannel>().Single(c => c.ChannelNumber == 19);
        pressure.Scaling = null;

        device.Status("PumpRig1");

        Assert.Null(pressure.Scaling);
    }

    [Fact]
    public void AnotherCustomBoardOnTheSameDevice_HasNothingOfTheFirst()
    {
        // Both have DeviceType.Unknown, so only the part number tells that the board was changed.
        var device = DescribedBoard();
        device.GetChannelsSnapshot().OfType<AnalogChannel>().Single(c => c.ChannelNumber == 1).Name = "My input";

        device.Status("OtherRig");

        Assert.Null(device.Metadata.CapabilityDocument);
        Assert.Equal("OtherRig", device.Metadata.ProductName);
        Assert.Equal(new DeviceCapabilities().MaximumSampleRateHz, device.Metadata.Capabilities.MaximumSampleRateHz);
        var pressure = device.GetChannelsSnapshot().OfType<AnalogChannel>().Single(c => c.ChannelNumber == 19);
        Assert.Equal("AI19", pressure.Name);
        Assert.Null(pressure.Scaling);
        Assert.Equal("My input", device.GetChannelsSnapshot().OfType<AnalogChannel>().Single(c => c.ChannelNumber == 1).Name);
    }

    [Fact]
    public void ANyquistAfterACustomBoard_HasNothingOfIt()
    {
        var device = DescribedBoard();

        device.Status("Nq1");

        Assert.Equal("Nyquist 1", device.Metadata.ProductName);
        var channels = device.GetChannelsSnapshot();
        var pressure = channels.OfType<AnalogChannel>().Single(c => c.ChannelNumber == 19);
        Assert.Equal("AI19", pressure.Name);
        Assert.Null(pressure.Scaling);
        Assert.Equal(
            [0, 3, 4, 5, 6, 7],
            channels.OfType<IDigitalChannel>().Where(c => c.IsPwmCapable).Select(c => c.ChannelNumber));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(0)]
    public async Task ABoardWithoutPwm_RefusesAFrequency_AndNothingIsSent(int pinCount)
    {
        await using var board = new CustomBoard(pwmPins: [], pinCount);
        await using var device = await DaqifiDeviceFactory.ConnectTcpAsync(IPAddress.Loopback, board.Port);
        Assert.Equal(pinCount, device.GetChannelsSnapshot().OfType<IDigitalChannel>().Count());
        var before = device.PwmFrequencyHz;

        Assert.Throws<InvalidOperationException>(() => device.SetPwmFrequency(2000));

        Assert.Equal(before, device.PwmFrequencyHz);

        // A later command that arrives proves that the refused one was not on its way.
        device.EnableChannel(device.GetChannelsSnapshot().OfType<AnalogChannel>().First());
        await WaitUntil.ThatAsync(
            () => board.Commands.Any(c => c.StartsWith("ENAble:VOLTage:DC ", StringComparison.Ordinal)),
            "the input is switched on");
        Assert.DoesNotContain(board.Commands, c => c.StartsWith("PWM:CHannel:FREQuency", StringComparison.Ordinal));
    }

    [Fact]
    public void AChannelThatAppearsAfterTheDocument_IsDescribedToo()
    {
        var device = new ScriptedDevice();
        device.Status("PumpRig1", analogInputs: 2);
        device.Read(CustomBoard.Document);

        device.Status("PumpRig1");

        var pressure = device.GetChannelsSnapshot().OfType<AnalogChannel>().Single(c => c.ChannelNumber == 19);
        Assert.Equal("Pump pressure", pressure.Name);
        Assert.Equal("psi", pressure.Scaling?.Unit);
    }

    [Fact]
    public void PwmPinsOfANyquist_DoNotComeFromTheDocument()
    {
        var device = new ScriptedDevice();
        device.Status("Nq1");

        device.Read(CustomBoard.Document);

        Assert.Equal(
            [0, 3, 4, 5, 6, 7],
            device.GetChannelsSnapshot().OfType<IDigitalChannel>().Where(c => c.IsPwmCapable).Select(c => c.ChannelNumber));
    }

    [Theory]
    [InlineData("""{"schema_version":2}""", true, true)]
    [InlineData("""{"schema_version":2,"storage":{"sd_supported":false}}""", false, true)]
    [InlineData("""{"schema_version":2,"channels":[{"id":0,"kind":"analog-input"}]}""", true, false)]
    public void Supports_RefusesOnlyWhatTheBoardSaysItLacks(string document, bool sdCard, bool analogOutput)
    {
        var device = new ScriptedDevice();
        device.Status("PumpRig1");

        device.Read(document);

        Assert.Equal(sdCard, device.Supports(DeviceFeature.SdStorageQuery));
        Assert.Equal(analogOutput, device.Supports(DeviceFeature.AnalogOutput));
    }

    [Theory]
    [InlineData("""{"unit":"psi","slope":25,"intercept":-12.5}""", true)]
    [InlineData("""{"unit":"psi","slope":25}""", true)]
    [InlineData("""{"slope":25,"intercept":-12.5}""", false)]
    [InlineData("""{"unit":"psi","intercept":-12.5}""", false)]
    [InlineData("""{"unit":"psi","slope":0,"intercept":1}""", false)]
    [InlineData("""{"unit":"psi","slope":25,"intercept":null}""", false)]
    [InlineData("\"psi\"", false)]
    public void ASensorThatIsNotComplete_IsNotUsed(string sensor, bool isUsed)
    {
        Assert.True(CapabilityDocumentParser.TryParse(
            $$"""{"schema_version":2,"channels":[{"id":0,"kind":"analog-input","unit":"V","sensor":{{sensor}}}]}""",
            out var document));

        Assert.Equal(isUsed, document.Channels[0].Sensor is not null);
    }

    [Theory]
    [InlineData("  Pump rig ", "Pump rig")]
    [InlineData("   ", null)]
    [InlineData("two\\nlines", null)]
    public void ANameThatCannotBeShown_IsNotUsed(string stated, string? expected)
    {
        Assert.True(CapabilityDocumentParser.TryParse(
            $$$"""{"schema_version":2,"identity":{"product_name":"{{{stated}}}"}}""", out var document));

        Assert.Equal(expected, document.Identity!.ProductName);
    }

    [Theory]
    [InlineData("Nq1", "Nyquist 1")]
    [InlineData("OtherRig", "OtherRig")]
    [InlineData("", "")]
    public void ProductName_OfABoardThatStatesNone(string partNumber, string expected)
    {
        var device = new ScriptedDevice();
        device.Status(partNumber);

        Assert.Equal(expected, device.Metadata.ProductName);
    }

    private static ScriptedDevice DescribedBoard()
    {
        var device = new ScriptedDevice();
        device.Status("PumpRig1");
        device.Read(CustomBoard.Document);
        return device;
    }

    /// <summary>A device that is given status messages and documents without a connection.</summary>
    private sealed class ScriptedDevice() : DaqifiDevice("Scripted")
    {
        public void Status(string partNumber, uint analogInputs = 20)
        {
            var status = new DaqifiOutMessage
            {
                DevicePn = partNumber,
                DeviceFwRev = "3.10.1",
                AnalogInPortNum = analogInputs,
                DigitalPortNum = 8,
            };
            UpdateMetadata(metadata => metadata.WithStatus(status));
            PopulateChannelsFromStatus(status);
        }

        public void Read(string json)
        {
            Assert.True(CapabilityDocumentParser.TryParse(json, out var document));
            UpdateMetadata(metadata => metadata.WithCapabilityDocument(document));
            ((Daqifi.Core.Device.Internal.ICapabilityDocumentHost)this).ApplyChannelDescriptions();
        }
    }
}
