using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Internal;
using System.Collections.Concurrent;
using System.Text;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A channel command held back behind another caller's operation and then dropped from the backlog
/// must not leave Core showing state the device was never sent (issue #1034).
/// </summary>
public class ChannelCommandDroppedTests
{
    public static TheoryData<string> Commands() => new(Cases.Keys);

    /// <summary>A command, and how to read the state it changes.</summary>
    private static readonly Dictionary<string, (Action<HeldDevice> Send, Func<HeldDevice, object?> State)> Cases = new()
    {
        ["enable analog"] = (d => d.EnableChannel(d.Analog(1)), d => d.Enabled),
        ["disable analog"] = (d => d.DisableChannel(d.Analog(0)), d => d.Enabled),
        ["enable digital"] = (d => d.EnableChannel(d.Digital(3)), d => d.Enabled),
        ["enable both"] = (d => d.EnableChannels([d.Analog(1), d.Digital(3)]), d => d.Enabled),
        ["disable all"] = (d => d.DisableAllChannels(), d => d.Enabled),
        ["direction"] = (d => d.SetDioDirection(d.Digital(3), ChannelDirection.Output), d => d.Digital(3).Direction),
        ["PWM on"] = (d => d.SetPwmEnabled(d.Digital(3), true), d => d.Digital(3).Mode),
        ["PWM off"] = (d => d.SetPwmEnabled(d.Digital(4), false), d => d.Digital(4).Mode),
        ["duty cycle"] = (d => d.SetPwmDutyCycle(d.Digital(3), 30), d => d.Digital(3).PwmDutyCyclePercent),
        ["frequency"] = (d => d.SetPwmFrequency(2000), d => d.PwmFrequencyHz),
        ["analog output"] = (d => d.SetAnalogOutput(d.Output, 2.5), d => (d.Output.PendingVoltage, d.Output.OutputVoltage)),
    };

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task Dropped_LeavesTheStateTheDeviceHas(string command)
    {
        using var device = await HeldDevice.CreateAsync();
        var (send, state) = Cases[command];
        var before = state(device);

        await device.WhileHeldAsync(() =>
        {
            send(device);
            device.DropWhatIsHeldBack();
        });

        Assert.Equal(before, state(device));
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task HeldBackAndSent_IsRecorded(string command)
    {
        using var device = await HeldDevice.CreateAsync();
        var (send, state) = Cases[command];
        var before = state(device);

        await device.WhileHeldAsync(() => send(device));

        Assert.NotEqual(before, state(device));
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task HeldBackWhenTheDeviceIsDisconnected_LeavesTheStateTheDeviceHad(string command)
    {
        if (command == "PWM off")
        {
            // A disconnect turns PWM off whatever was commanded (#945).
            return;
        }

        using var device = await HeldDevice.CreateAsync();
        var (send, state) = Cases[command];
        var before = state(device);

        await device.WhileHeldAsync(() =>
        {
            send(device);
            device.DisconnectNow();
        });

        Assert.Equal(before, state(device));
    }

    [Fact]
    public async Task HeldBackPwmOff_WhenTheDeviceIsDisconnected_LeavesPwmOff()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.SetPwmEnabled(device.Digital(4), false);
            device.DisconnectNow();
        });

        Assert.False(device.Digital(4).IsPwmEnabled);
    }

    [Fact]
    public async Task TwoDropped_GoBackToWhatTheDeviceHas()
    {
        // Not to what the first one recorded: that never went out either.
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.EnableChannel(device.Analog(1));
            device.EnableChannel(device.Analog(2));
            device.DropWhatIsHeldBack();
        });

        Assert.Equal("AI0", device.Enabled);
    }

    [Fact]
    public async Task OnlyTheFirstOfTwoDropped_KeepsTheSecond()
    {
        // The second mask names the first one's channel too.
        using var device = await HeldDevice.CreateAsync(backlogCap: 1);

        await device.WhileHeldAsync(() =>
        {
            device.EnableChannel(device.Analog(1));
            device.EnableChannel(device.Analog(2));
        });

        Assert.Equal("AI0 AI1 AI2", device.Enabled);
    }

    [Fact]
    public async Task Dropped_AfterSomethingElseMovedTheState_LeavesThat()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.EnableChannel(device.Analog(1));
            device.PopulateChannelsFromStatus(HeldDevice.Status(analogEnabled: 0b100));
            device.DropWhatIsHeldBack();
        });

        Assert.Equal("AI2", device.Enabled);
    }

    [Fact]
    public async Task NotSentAtAll_LeavesTheStateTheDeviceHas()
    {
        using var device = await HeldDevice.CreateAsync();
        device.FailNextSend = true;

        Assert.Throws<IOException>(() => device.EnableChannel(device.Analog(1)));

        Assert.Equal("AI0", device.Enabled);
    }

    [Fact]
    public async Task ALatchedOutput_RaisesItsSampleWhenTheLatchGoesOut()
    {
        using var device = await HeldDevice.CreateAsync();
        var samples = new List<double>();
        device.Output.SampleReceived += (_, e) => samples.Add(e.Sample.Value);

        await device.WhileHeldAsync(() =>
        {
            device.SetAnalogOutput(device.Output, 2.5);
            Assert.Empty(samples);
        });

        Assert.Equal([2.5], samples);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALatchThatIsNotSent_LeavesTheOutputStaged(bool heldBackAndDropped)
    {
        using var device = await HeldDevice.CreateAsync();
        var samples = 0;
        device.Output.SampleReceived += (_, _) => samples++;
        device.StageAnalogOutput(device.Output, 2.5);

        if (heldBackAndDropped)
        {
            await device.WhileHeldAsync(() =>
            {
                device.LatchAnalogOutputs();
                device.DropWhatIsHeldBack();
            });
        }
        else
        {
            device.FailNextSend = true;
            Assert.Throws<IOException>(device.LatchAnalogOutputs);
        }

        Assert.Equal(2.5, device.Output.PendingVoltage);
        Assert.Null(device.Output.OutputVoltage);
        Assert.Equal(0, samples);
    }

    [Fact]
    public async Task AValueStagedWhileALatchIsHeldBack_WaitsForTheNextLatch()
    {
        using var device = await HeldDevice.CreateAsync();
        device.StageAnalogOutput(device.Output, 2.5);

        await device.WhileHeldAsync(() =>
        {
            device.LatchAnalogOutputs();
            device.StageAnalogOutput(device.Output, 4.0);
        });

        // The latch that went out carried 2.5; the pin never got 4.0.
        Assert.Equal(2.5, device.Output.OutputVoltage);
        Assert.Equal(4.0, device.Output.PendingVoltage);
    }

    [Fact]
    public async Task ALatchBehindAHeldBackDirectWrite_DoesNotSendTheVoltageThatWasReplaced()
    {
        using var device = await HeldDevice.CreateAsync();
        device.StageAnalogOutput(device.Output, 1.5);

        await device.WhileHeldAsync(() =>
        {
            device.SetAnalogOutput(device.Output, 2.5);
            device.LatchAnalogOutputs();
            Assert.Equal(1.5, device.Output.PendingVoltage); // nothing has gone out yet
        });

        Assert.Equal(["SOURce:VOLTage:LEVel 0,2.5", "CONFigure:DAC:UPDATE", "CONFigure:DAC:UPDATE"], device.DacCommandsSent());
        Assert.Equal(2.5, device.Output.OutputVoltage);
        Assert.Null(device.Output.PendingVoltage);
    }

    [Fact]
    public async Task TheSameVoltageStagedAgainBehindAHeldBackWrite_WaitsForTheNextLatch()
    {
        using var device = await HeldDevice.CreateAsync();
        device.StageAnalogOutput(device.Output, 1.5);

        await device.WhileHeldAsync(() =>
        {
            device.SetAnalogOutput(device.Output, 2.5);
            device.StageAnalogOutput(device.Output, 1.5);
        });

        Assert.Equal(2.5, device.Output.OutputVoltage);
        Assert.Equal(1.5, device.Output.PendingVoltage);

        device.LatchAnalogOutputs();

        Assert.Equal(
            ["SOURce:VOLTage:LEVel 0,2.5", "CONFigure:DAC:UPDATE", "SOURce:VOLTage:LEVel 0,1.5", "CONFigure:DAC:UPDATE"],
            device.DacCommandsSent());
        Assert.Equal(1.5, device.Output.OutputVoltage);
        Assert.Null(device.Output.PendingVoltage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteThatIsDropped_GivesTheStagedVoltageBackToTheNextLatch(bool direct)
    {
        using var device = await HeldDevice.CreateAsync();
        device.StageAnalogOutput(device.Output, 1.5);

        await device.WhileHeldAsync(() =>
        {
            if (direct)
            {
                device.SetAnalogOutput(device.Output, 2.5);
            }
            else
            {
                device.LatchAnalogOutputs();
            }

            device.DropWhatIsHeldBack();
        });
        Assert.Equal(1.5, device.Output.PendingVoltage);

        device.LatchAnalogOutputs();

        Assert.Equal(["SOURce:VOLTage:LEVel 0,1.5", "CONFigure:DAC:UPDATE"], device.DacCommandsSent());
        Assert.Equal(1.5, device.Output.OutputVoltage);
        Assert.Null(device.Output.PendingVoltage);
    }

    [Fact]
    public async Task AWriteThatIsDropped_DoesNotReplaceAVoltageStagedSince()
    {
        using var device = await HeldDevice.CreateAsync();
        device.StageAnalogOutput(device.Output, 1.5);

        await device.WhileHeldAsync(() =>
        {
            device.LatchAnalogOutputs();
            device.StageAnalogOutput(device.Output, 4.0);
            device.DropWhatIsHeldBack();
        });
        Assert.Equal(4.0, device.Output.PendingVoltage);

        device.LatchAnalogOutputs();

        Assert.Equal(["SOURce:VOLTage:LEVel 0,4", "CONFigure:DAC:UPDATE"], device.DacCommandsSent());
        Assert.Null(device.Output.PendingVoltage);
    }

    [Fact]
    public async Task ALatchThatIsDropped_DoesNotGiveBackAVoltageThatADirectWriteReplaced()
    {
        // The two commands of the direct write push the two of the latch out.
        using var device = await HeldDevice.CreateAsync(backlogCap: 2);
        device.StageAnalogOutput(device.Output, 1.5);

        await device.WhileHeldAsync(() =>
        {
            device.LatchAnalogOutputs();
            device.SetAnalogOutput(device.Output, 2.5);
        });
        Assert.Null(device.Output.PendingVoltage);

        device.LatchAnalogOutputs();

        Assert.Equal(["SOURce:VOLTage:LEVel 0,2.5", "CONFigure:DAC:UPDATE", "CONFigure:DAC:UPDATE"], device.DacCommandsSent());
        Assert.Equal(2.5, device.Output.OutputVoltage);
    }

    [Fact]
    public async Task AVoltageThatIsDroppedWithoutItsLatch_IsStagedAgain()
    {
        using var device = await HeldDevice.CreateAsync(backlogCap: 1);
        device.StageAnalogOutput(device.Output, 1.5);

        await device.WhileHeldAsync(device.LatchAnalogOutputs);
        Assert.Equal(1.5, device.Output.PendingVoltage);
        Assert.Null(device.Output.OutputVoltage);

        device.LatchAnalogOutputs();

        Assert.Equal(["CONFigure:DAC:UPDATE", "SOURce:VOLTage:LEVel 0,1.5", "CONFigure:DAC:UPDATE"], device.DacCommandsSent());
        Assert.Equal(1.5, device.Output.OutputVoltage);
    }

    [Fact]
    public async Task ALatchHeldBack_WithAHandlerThatThrows_StillReachesTheOtherHandlers()
    {
        using var device = await HeldDevice.CreateAsync();
        var samples = new List<double>();
        device.Output.SampleReceived += (_, _) => throw new InvalidOperationException("broken handler");
        device.Output.SampleReceived += (_, e) => samples.Add(e.Sample.Value);

        await device.WhileHeldAsync(() => device.SetAnalogOutput(device.Output, 2.5));

        Assert.Equal(2.5, device.Output.OutputVoltage);
        Assert.Equal([2.5], samples);
    }

    [Fact]
    public async Task EnableWhileStreaming_IsRefused_SoFramesKeepTheirChannels()
    {
        // A frame has one value per channel the device streams, so counting a channel it does not
        // stream gives it another channel's reading. The device refuses an enable while streaming,
        // so Core refuses it too rather than recording it (#1079).
        using var device = await HeldDevice.CreateAsync();
        device.DisableChannel(device.Analog(0));
        device.EnableChannel(device.Analog(1));
        device.StartStreaming();
        var sampled = new List<int>();
        foreach (var number in new[] { 0, 1 })
        {
            device.Analog(number).SampleReceived += (_, e) => sampled.Add(e.Channel.ChannelNumber);
        }

        Assert.Throws<InvalidOperationException>(() => device.EnableChannel(device.Analog(0)));
        device.DeliverFrame(1000);

        Assert.Equal([1], sampled);
    }

    [Fact]
    public async Task AHeldBackEnable_ThatAStartOvertakes_IsNotRecorded()
    {
        // Review on #1081: the enable passed the check while idle, but went out after a start the
        // operation it waited behind sent. The device refuses it then, so Core must not record it.
        using var device = await HeldDevice.CreateAsync();
        device.DisableChannel(device.Analog(0));
        device.EnableChannel(device.Analog(1));
        var sampled = new List<int>();
        foreach (var number in new[] { 0, 1 })
        {
            device.Analog(number).SampleReceived += (_, e) => sampled.Add(e.Channel.ChannelNumber);
        }

        await device.WhileHeldAsync(
            () => device.EnableChannel(device.Analog(0)),
            inOperation: device.StartStreaming);
        device.DeliverFrame(1000);

        Assert.Equal("AI1", device.Enabled);
        Assert.Equal([1], sampled);
    }

    [Fact]
    public async Task AHeldBackRawAdcMask_ThatGoesOutAfterAStop_IsRecorded()
    {
        // Review on #1081: sent while streaming, but held back behind an operation that stopped
        // the stream, the mask reaches an idle device, which takes it.
        using var device = await HeldDevice.CreateAsync();
        device.StartStreaming();

        await device.WhileHeldAsync(
            () => device.Send(ScpiMessageProducer.EnableAdcChannels(0b0010)),
            inOperation: device.StopStreaming);

        Assert.Equal("AI1", device.Enabled);
    }

    [Fact]
    public async Task AnEnableQueuedBehindARefusedRawMask_IsWorkedOutWithoutIt()
    {
        // Review on #1081: the raw mask was refused (the device was still streaming when it went
        // out), so the enable queued after the stop must not carry the mask's channels with it.
        using var device = await HeldDevice.CreateAsync();
        device.StartStreaming();

        await device.WhileHeldAsync(() =>
        {
            device.Send(ScpiMessageProducer.EnableAdcChannels(0b0010));
            device.StopStreaming();
            device.EnableChannel(device.Analog(2));
        });

        Assert.Equal("AI0 AI2", device.Enabled);
    }

    [Fact]
    public async Task TheOperationOwner_EnablesAheadOfAStartHeldBehindIt()
    {
        // Review on #1081: the owner's command goes out before another caller's held-back start,
        // so the device takes it, and refusing it would block a valid configuration.
        using var device = await HeldDevice.CreateAsync();
        Exception? thrown = null;

        await device.WhileHeldAsync(
            device.StartStreaming,
            inOperation: () => thrown = Record.Exception(() => device.EnableChannel(device.Analog(1))));

        Assert.Null(thrown);
        Assert.Equal("AI0 AI1", device.Enabled);
    }

    [Fact]
    public async Task TheOperationOwner_IsRefusedWhileAStopIsHeldBehindIt()
    {
        // Review on #1081: the device is still acquiring when the owner's command goes out, ahead
        // of another caller's held-back stop, so it refuses it; the owner must hear that.
        using var device = await HeldDevice.CreateAsync();
        device.StartStreaming();
        Exception? thrown = null;

        await device.WhileHeldAsync(
            device.StopStreaming,
            inOperation: () => thrown = Record.Exception(() => device.EnableChannel(device.Analog(1))));

        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Equal("AI0", device.Enabled);
    }

    [Fact]
    public async Task RawAdcMask_WhileStreaming_GoesOutButIsNotRecorded()
    {
        // A raw command is still the caller's to send, but the device refuses it while streaming
        // (#1079), so Core keeps decoding against the channels the device actually streams.
        using var device = await HeldDevice.CreateAsync();
        device.StartStreaming();
        var sampled = new List<int>();
        foreach (var number in new[] { 0, 1 })
        {
            device.Analog(number).SampleReceived += (_, e) => sampled.Add(e.Channel.ChannelNumber);
        }

        device.Send(ScpiMessageProducer.EnableAdcChannels(0b0010));
        device.DeliverFrame(1000);

        Assert.Equal("AI0", device.Enabled);
        Assert.Equal([0], sampled);
    }

    [Fact]
    public async Task HeldBackEnables_BuildOnOneAnother()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.Send(ScpiMessageProducer.EnableAdcChannels(0b0011));
            device.EnableChannel(device.Analog(2));
            device.DisableChannel(device.Analog(0));
            Assert.Equal("AI0", device.Enabled);
        });

        Assert.Equal("AI1 AI2", device.Enabled);
    }

    [Fact]
    public async Task NotSentAtAll_LeavesTheOtherChannelTypesItWasForToo()
    {
        using var device = await HeldDevice.CreateAsync();
        device.FailNextSend = true;

        Assert.Throws<IOException>(() => device.EnableChannels([device.Analog(1), device.Digital(3)]));

        Assert.Equal("AI0", device.Enabled);
    }

    [Fact]
    public async Task Dropped_AfterAStatusReportedTheSame_LeavesThat()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.EnableChannel(device.Analog(1));
            device.PopulateChannelsFromStatus(HeldDevice.Status(analogEnabled: 0b011));
            device.DropWhatIsHeldBack();
        });

        Assert.Equal("AI0 AI1", device.Enabled);
    }

    [Fact]
    public async Task ADirection_WhosePwmOffWasDropped_IsNotRecorded()
    {
        // The firmware ignores a direction write while PWM drives the pin.
        using var device = await HeldDevice.CreateAsync(backlogCap: 1);

        await device.WhileHeldAsync(() =>
        {
            device.SetPwmEnabled(device.Digital(4), false);
            device.SetDioDirection(device.Digital(4), ChannelDirection.Output);
        });
        Assert.True(device.Digital(4).IsPwmEnabled);
        device.SetPwmEnabled(device.Digital(4), false);

        Assert.Equal(ChannelDirection.Input, device.Digital(4).Direction);
    }

    [Fact]
    public async Task ADigitalWrite_BehindAHeldBackPwmOff_IsAccepted()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.SetPwmEnabled(device.Digital(4), false);
            device.SetDioDirection(device.Digital(4), ChannelDirection.Output);
            device.SetDioValue(device.Digital(4), true);
            device.SetPwmEnabled(device.Digital(4), true);
            Assert.Throws<InvalidOperationException>(() => device.SetDioValue(device.Digital(4), true));
        });

        Assert.True(device.Digital(4).IsPwmEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOperationThatHasTheDevice_GoesByThePwmModeThePinIsIn(bool pwmOn)
    {
        // Its own write goes out ahead of what it holds back.
        using var device = await HeldDevice.CreateAsync();
        var pin = device.Digital(pwmOn ? 4 : 3);

        await device.WhileHeldAsync(
            () => device.SetPwmEnabled(pin, !pwmOn),
            inOperation: () =>
            {
                if (pwmOn)
                {
                    Assert.Throws<InvalidOperationException>(() => device.SetDioValue(pin, true));
                    Assert.Throws<InvalidOperationException>(() => device.SetDioDirection(pin, ChannelDirection.Output));
                }
                else
                {
                    device.SetDioValue(pin, true);
                    device.SetDioDirection(pin, ChannelDirection.Output);
                    Assert.Equal(ChannelDirection.Output, pin.Direction);
                }
            });
    }

    [Fact]
    public async Task TheOperationThatHasTheDevice_EnablesOnlyWhatItAsksFor()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(
            () => device.EnableChannel(device.Analog(1)),
            inOperation: () =>
            {
                device.EnableChannel(device.Analog(2));
                Assert.Equal("AI0 AI2", device.Enabled);
            });
    }

    /// <summary>What the operation that has the device does, and what is enabled once it has ended.</summary>
    private static readonly Dictionary<string, (Action<HeldDevice> Owner, string Enabled)> OwnerCases = new()
    {
        ["enables one that is on"] = (d => d.EnableChannel(d.Analog(0)), "AI0 AI1 AI2"),
        ["enables another"] = (d => d.EnableChannel(d.Analog(3)), "AI0 AI1 AI2 AI3"),
        ["disables one"] = (d => d.DisableChannel(d.Analog(0)), "AI1 AI2"),
        ["disables all"] = (d => d.DisableAllChannels(), "AI2"),
        ["sends a raw mask"] = (d => d.Send(ScpiMessageProducer.EnableAdcChannels(0b1000)), "AI2 AI3"),
    };

    public static TheoryData<string> OwnerCommands() => new(OwnerCases.Keys);

    [Theory]
    [MemberData(nameof(OwnerCommands))]
    public async Task AnEnable_BuildsOnWhatIsHeldBack_AndOnWhatTheOperationSentMeanwhile(string owner)
    {
        using var device = await HeldDevice.CreateAsync();
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = Task.Run(() => device.RunExclusiveAsync(async cancellation =>
        {
            queued.SetResult();
            await sent.Task;
            OwnerCases[owner].Owner(device);
            var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(() =>
                {
                    device.EnableChannel(device.Analog(2));
                    last.SetResult();
                });
            }

            await last.Task;
        }));

        await queued.Task;
        device.EnableChannel(device.Analog(1));
        sent.SetResult();
        await operation;

        Assert.Equal(OwnerCases[owner].Enabled, device.Enabled);
    }

    [Fact]
    public async Task AHeldBackDisable_KeepsTheDigitalChannelTheOperationEnabledMeanwhile()
    {
        // One command enables every digital channel or none.
        using var device = await HeldDevice.CreateAsync();
        device.DisableAllChannels();
        device.EnableChannel(device.Digital(0));

        await device.WhileHeldAsync(
            () => device.DisableChannel(device.Digital(0)),
            inOperation: () => device.EnableChannel(device.Digital(3)));

        Assert.Equal(device.Digital(3).Name, device.Enabled);
    }

    [Fact]
    public async Task AnEnableBehindARawAdcMask_KeepsAChannelThatBecomesKnownMeanwhile()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.Send(ScpiMessageProducer.EnableAdcChannels(0b1_0000));
            device.EnableChannel(device.Analog(1));
            device.PopulateChannelsFromStatus(HeldDevice.Status(analogEnabled: 0b001, analogCount: 5));
        });

        Assert.Equal("AI1 AI4", device.Enabled);
    }

    [Fact]
    public async Task DisableAllChannels_BehindARawAdcMask_DisablesAChannelThatBecomesKnownMeanwhile()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.Send(ScpiMessageProducer.EnableAdcChannels(0b1_0000));
            device.DisableAllChannels();
            device.PopulateChannelsFromStatus(HeldDevice.Status(analogEnabled: 0b001, analogCount: 5));
        });

        Assert.Equal("", device.Enabled);
    }

    [Fact]
    public async Task ADroppedRawAdcMask_LeavesTheChannelsTheDeviceStreams()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.Send(ScpiMessageProducer.EnableAdcChannels(0b0110));
            device.DropWhatIsHeldBack();
        });

        Assert.Equal("AI0", device.Enabled);
    }

    [Fact]
    public async Task AStartBehindAHeldBackEnable_IsLimitedByTheChannelsItWillUse()
    {
        // 110 kHz per (6 + channels) ticks: 15,714 Hz with one channel and 13,750 Hz with two.
        using var device = await HeldDevice.CreateAsync();
        device.UpdateMetadata(metadata => metadata with
        {
            Capabilities = metadata.Capabilities with { MaximumSampleRateHz = 22_000 }
        });
        device.SampleRateHz = 15_000;

        await device.WhileHeldAsync(() =>
        {
            device.EnableChannel(device.Analog(1));
            device.StartStreaming();
        });

        Assert.Equal(13_750, device.SampleRateHz);
        Assert.Equal(device.CurrentMaximumSampleRateHz, device.SampleRateHz);
    }

    [Fact]
    public async Task AHeldBackEnable_SurvivesALaterOneThatCannotBeSent()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.EnableChannel(device.Analog(1));
            device.FailNextSend = true;
            Assert.Throws<IOException>(() => device.EnableChannel(device.Analog(2)));
            device.EnableChannel(device.Analog(3));
        });

        Assert.Equal("AI0 AI1 AI3", device.Enabled);
    }

    [Fact]
    public async Task AHeldBackRawAdcMask_EnablesAChannelThatBecomesKnownMeanwhile()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.Send(ScpiMessageProducer.EnableAdcChannels(0b1_0000));
            device.PopulateChannelsFromStatus(HeldDevice.Status(analogEnabled: 0b001, analogCount: 5));
        });

        Assert.Equal("AI4", device.Enabled);
    }

    [Fact]
    public async Task AHeldBackEnable_IsRestoredWhenTheConnectionDropsAndComesBack()
    {
        using var device = await HeldDevice.CreateAsync();

        await device.WhileHeldAsync(() =>
        {
            device.EnableChannel(device.Analog(1));
            device.CaptureNow();
            device.DisconnectNow();
        });
        Assert.Equal("AI0", device.Enabled);

        await device.ConnectAsync();
        await device.RestoreNowAsync();

        Assert.Equal("AI0 AI1", device.Enabled);
    }

    [Fact]
    public async Task Reboot_AnotherOperationKeepsTheDevice_ThrowsAndLeavesTheConnectionOpen()
    {
        using var device = await HeldDevice.CreateAsync();
        device.StartStreaming();
        device.BusyWait = TimeSpan.FromMilliseconds(200);

        Exception? error = null;
        await device.WhileHeldAsync(() => error = Record.Exception(device.Reboot));

        Assert.IsType<TimeoutException>(error);
        Assert.True(device.IsConnected);
        Assert.True(device.IsStreaming);
        device.Send(new ScpiMessage("MARKER"));
        Assert.DoesNotContain(
            ScpiMessageProducer.RebootDevice.Data.Trim(), device.SentUpTo(new ScpiMessage("MARKER")));
    }

    [Fact]
    public async Task Reboot_AnotherOperationEndsInTime_SendsTheStopAndTheRebootBeforeTheDisconnect()
    {
        using var device = await HeldDevice.CreateAsync();
        device.StartStreaming();

        Task? reboot = null;
        await device.WhileHeldAsync(() =>
        {
            reboot = Task.Run(device.Reboot);
            Assert.False(reboot.Wait(TimeSpan.FromMilliseconds(100)));
        });
        await reboot!.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(
            ScpiMessageProducer.StopStreaming.Data.Trim(),
            device.SentUpTo(ScpiMessageProducer.RebootDevice)[^1]);
        Assert.False(device.IsConnected);
    }

    [Fact]
    public async Task AnalogOutputSetDuringAReadback_IsRecordedAfterWhatWasRead()
    {
        using var device = await HeldDevice.CreateAsync();
        var values = new List<double>();
        device.Output.SampleReceived += (_, e) => values.Add(e.Sample.Value);

        // The pin is still at 0 V when it is read, and another caller sets it before the readback ends.
        var isSet = false;
        device.Answer = () =>
        {
            if (!isSet)
            {
                isSet = true;
                CallerContextFree.Run(() =>
                {
                    device.SetAnalogOutput(device.Output, 5);
                    return Task.CompletedTask;
                }).Wait();
            }

            return ["0.000", "0,\"No error\""];
        };

        Assert.Equal(0, await device.GetAnalogOutputAsync(device.Output));

        Assert.Equal(5, device.Output.OutputVoltage);
        Assert.Equal([0, 5], values);
    }

    /// <summary>
    /// A connected device with analog channel 0 enabled and PWM running on digital channel 4, whose
    /// operation lock a test can hold.
    /// </summary>
    private sealed class HeldDevice : DaqifiStreamingDevice
    {
        private readonly int _backlogCap;
        private readonly WrittenCommands _written;

        private HeldDevice(int backlogCap, WrittenCommands written)
            : base("Held", new NullTransport(written))
        {
            _backlogCap = backlogCap;
            _written = written;
        }

        internal override int MaxDeferredSends => _backlogCap;

        internal override TimeSpan RebootBusyWait => BusyWait;

        public TimeSpan BusyWait { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>The commands that reached the wire up to <paramref name="last"/>, in order.</summary>
        public List<string> SentUpTo(IOutboundMessage<string> last) => _written.UpTo(last.Data.Trim());

        public bool FailNextSend { get; set; }

        /// <summary>What the device answers to each text query. Without it, nothing answers.</summary>
        public Func<IReadOnlyList<string>>? Answer { get; set; }

        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            if (Answer is null)
            {
                return base.ExecuteTextCommandAsync(
                    setupAction, responseTimeout, completionTimeout, prepareAsync, finalizeAsync, keepBlankLines, cancellationToken);
            }

            setupAction();
            return Task.FromResult(Answer());
        }

        public IAnalogOutputChannel Output => Channels.OfType<IAnalogOutputChannel>().Single();

        /// <summary>The names of the enabled channels.</summary>
        public string Enabled => string.Join(' ', Channels.Where(c => c.IsEnabled).Select(c => c.Name));

        public IAnalogChannel Analog(int number) =>
            Channels.OfType<IAnalogChannel>().Single(c => c.ChannelNumber == number);

        public IDigitalChannel Digital(int number) =>
            Channels.OfType<IDigitalChannel>().Single(c => c.ChannelNumber == number);

        public void CaptureNow() => CaptureSessionSnapshot();

        public Task RestoreNowAsync() => RestoreSessionSnapshotAsync(new ReconnectOptions(), CancellationToken.None);

        public static DaqifiOutMessage Status(byte analogEnabled, uint analogCount = 4) => new()
        {
            AnalogInPortNum = analogCount,
            AnalogInRes = 65535,
            AnalogInPortEnabled = Google.Protobuf.ByteString.CopyFrom(analogEnabled),
            DigitalPortNum = 8,
        };

        public static async Task<HeldDevice> CreateAsync(int backlogCap = 4)
        {
            Assert.True(CapabilityDocumentParser.TryParse(
                """
                {"schema_version":2,"channels":[
                  {"id":0,"kind":"analog-output","unit":"V","resolution_bits":12,"ranges":[{"min":0.000,"max":10.000}],"extensions":{}}
                ],"streaming":{"rate_model":{"absolute_max_hz":22000,"type1_aggregate_max_hz":55000,"per_tick_budget_hz":110000,"per_tick_overhead":6}}}
                """,
                out var document));

            var device = new HeldDevice(backlogCap, new WrittenCommands());
            await device.ConnectAsync();
            device.UpdateMetadata(metadata => metadata.WithCapabilityDocument(document!));
            device.SyncAnalogOutputChannelsFromCapabilities();
            device.PopulateChannelsFromStatus(Status(analogEnabled: 0b001));
            device.SetPwmEnabled(device.Digital(4), true);
            return device;
        }

        /// <summary>
        /// Runs <paramref name="action"/> while an operation on another flow has the device, and then
        /// <paramref name="inOperation"/> in that operation.
        /// </summary>
        public async Task WhileHeldAsync(Action action, Action? inOperation = null)
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = Task.Run(() => RunExclusiveAsync(async _ =>
            {
                held.SetResult();
                await release.Task;
                inOperation?.Invoke();
            }));

            await held.Task;
            if (!Task.Run(action).Wait(TimeSpan.FromSeconds(20)))
            {
                Assert.Fail("The action did not return.");
            }

            release.SetResult();
            await operation;
        }

        /// <summary>The analog output commands that reached the wire, in order.</summary>
        public string[] DacCommandsSent()
        {
            Send(new ScpiMessage("MARKER"));
            return [.. _written.UpTo("MARKER").Where(c => c.Contains("VOLTage:LEVel") || c.Contains(":DAC:"))];
        }

        /// <summary>Delivers a stream frame with these analog counts.</summary>
        public void DeliverFrame(params int[] counts)
        {
            var frame = new DaqifiOutMessage { MsgTimeStamp = 50_000_000 };
            frame.AnalogInData.AddRange(counts);
            OnStreamMessageReceived(frame);
        }

        /// <summary>Disconnects without waiting for the operation that has the device.</summary>
        public void DisconnectNow() => DisconnectAsync(new CancellationToken(canceled: true)).GetAwaiter().GetResult();

        /// <summary>Fills the backlog until none of what was held back is left in it.</summary>
        public void DropWhatIsHeldBack()
        {
            for (var i = 0; i < _backlogCap; i++)
            {
                Send(new ScpiMessage("FILLER"));
            }
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (FailNextSend)
            {
                FailNextSend = false;
                throw new IOException("gone");
            }

            base.Send(message);
        }
    }

    /// <summary>Keeps the commands written, in place of a device. There is never anything to read.</summary>
    private sealed class WrittenCommands : MemoryStream
    {
        private readonly BlockingCollection<string> _commands = [];

        /// <summary>Takes the commands written up to <paramref name="marker"/>, and waits for it.</summary>
        public List<string> UpTo(string marker)
        {
            var commands = new List<string>();
            while (true)
            {
                Assert.True(_commands.TryTake(out var command, TimeSpan.FromSeconds(20)), "The marker was not written.");
                if (command == marker)
                {
                    return commands;
                }

                commands.Add(command);
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
            => _commands.Add(Encoding.ASCII.GetString(buffer, offset, count).Trim());
    }

    private sealed class NullTransport(Stream stream) : IStreamTransport
    {
        public bool IsUsbConnection => false;

        public Stream Stream => stream;

        public bool IsConnected { get; private set; }

        public string ConnectionInfo => "Null";

        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
