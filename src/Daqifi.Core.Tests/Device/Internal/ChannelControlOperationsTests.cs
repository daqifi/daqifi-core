using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Device.Internal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// Unit tests that drive <see cref="ChannelControlOperations"/> directly through its
/// <see cref="IDeviceOperationHost"/> seam, rather than through the
/// <see cref="DaqifiStreamingDevice"/> facade it was extracted from (#344, per the remaining
/// collaborators named in #464).
/// </summary>
/// <remarks>
/// <para>
/// The <c>DaqifiStreamingDevice*</c> test files already cover what each channel command puts on
/// the wire end-to-end through a testable device subclass, and are deliberately left untouched —
/// that is the evidence the extraction changed nothing observable. What a direct test adds is
/// everything that facade hides behind a single virtual <c>Send</c>: that validation runs, and in
/// what order, before any device state or channel mutation happens; that the ADC/DIO masks are
/// computed and sent only for channel types actually touched by a call; that the PWM
/// "already-sent" cache is consulted and only cleared by <see cref="ChannelControlOperations.ResetSentPwmFrequency"/>;
/// and that a channel not belonging to the device's snapshot is rejected before any command reaches
/// the host.
/// </para>
/// <para>
/// The fake host below throws <see cref="NotSupportedException"/> for every member outside this
/// collaborator's remit (the text-exchange engine, raw capture, streaming control, feature gates),
/// so a change that reaches for one of those fails loudly instead of passing quietly.
/// </para>
/// </remarks>
public class ChannelControlOperationsTests
{
    #region EnableChannel / DisableChannel — single channel, ADC mask

    [Fact]
    public void EnableChannel_AnalogChannel_SendsAdcMaskForItAlone()
    {
        var channel = new AnalogChannel(channelNumber: 3, fullScaleCount: 65535);
        var host = new FakeHost(channel);
        var ops = new ChannelControlOperations(host);

        ops.EnableChannel(channel);

        Assert.True(channel.IsEnabled);
        Assert.Equal(new[] { "send:ENAble:VOLTage:DC 8" }, host.Calls); // 1u << 3 = 8
    }

    [Fact]
    public void DisableChannel_AnalogChannel_SendsUpdatedMask()
    {
        var enabled = new AnalogChannel(channelNumber: 0, fullScaleCount: 65535) { IsEnabled = true };
        var stillEnabled = new AnalogChannel(channelNumber: 1, fullScaleCount: 65535) { IsEnabled = true };
        var host = new FakeHost(enabled, stillEnabled);
        var ops = new ChannelControlOperations(host);

        ops.DisableChannel(enabled);

        Assert.False(enabled.IsEnabled);
        Assert.True(stillEnabled.IsEnabled);
        Assert.Equal(new[] { "send:ENAble:VOLTage:DC 2" }, host.Calls); // only channel 1 remains
    }

    [Fact]
    public void EnableChannel_NullChannel_Throws()
    {
        var host = new FakeHost();
        var ops = new ChannelControlOperations(host);

        Assert.Throws<ArgumentNullException>(() => ops.EnableChannel(null!));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void EnableChannel_NotConnected_ThrowsAndSendsNothing()
    {
        var channel = new AnalogChannel(channelNumber: 0, fullScaleCount: 65535);
        var host = new FakeHost(channel) { IsConnected = false };
        var ops = new ChannelControlOperations(host);

        Assert.Throws<DeviceNotConnectedException>(() => ops.EnableChannel(channel));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void EnableChannel_ChannelNotBelongingToDevice_ThrowsAndSendsNothing()
    {
        var owned = new AnalogChannel(channelNumber: 0, fullScaleCount: 65535);
        var stray = new AnalogChannel(channelNumber: 1, fullScaleCount: 65535);
        var host = new FakeHost(owned);
        var ops = new ChannelControlOperations(host);

        Assert.Throws<ArgumentException>(() => ops.EnableChannel(stray));
        Assert.Empty(host.Calls);
        Assert.False(stray.IsEnabled);
    }

    [Fact]
    public void EnableChannel_AnalogOutputChannel_Throws()
    {
        // Not an acquisition channel — enabling it would set a flag no command ever reads.
        var output = new AnalogOutputChannel(0);
        var host = new FakeHost(output);
        var ops = new ChannelControlOperations(host);

        var ex = Assert.Throws<ArgumentException>(() => ops.EnableChannel(output));
        Assert.Contains("not an acquisition channel", ex.Message);
        Assert.Empty(host.Calls);
    }

    #endregion

    #region EnableChannels — mixed analog/digital, digital-only send behavior

    [Fact]
    public void EnableChannels_MixedAnalogAndDigital_SendsOneCommandPerType()
    {
        var analog = new AnalogChannel(channelNumber: 0, fullScaleCount: 65535);
        var digital = new DigitalChannel(channelNumber: 0);
        var host = new FakeHost(analog, digital);
        var ops = new ChannelControlOperations(host);

        ops.EnableChannels(new IChannel[] { analog, digital });

        Assert.True(analog.IsEnabled);
        Assert.True(digital.IsEnabled);
        Assert.Equal(
            new[] { "send:ENAble:VOLTage:DC 1", "send:DIO:PORt:ENAble 1" },
            host.Calls);
    }

    [Fact]
    public void EnableChannels_DigitalOnly_SendsOnlyDioCommand()
    {
        var digital = new DigitalChannel(channelNumber: 2);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        ops.EnableChannels(new IChannel[] { digital });

        Assert.Equal(new[] { "send:DIO:PORt:ENAble 1" }, host.Calls);
    }

    [Fact]
    public void EnableChannels_NullCollection_Throws()
    {
        var host = new FakeHost();
        var ops = new ChannelControlOperations(host);

        Assert.Throws<ArgumentNullException>(() => ops.EnableChannels(null!));
    }

    [Fact]
    public void EnableChannels_NullEntryInCollection_ThrowsBeforeMutatingAnything()
    {
        var real = new AnalogChannel(channelNumber: 0, fullScaleCount: 65535);
        var host = new FakeHost(real);
        var ops = new ChannelControlOperations(host);

        Assert.Throws<ArgumentException>(() => ops.EnableChannels(new IChannel?[] { real, null }!));

        // Validation runs before mutation: the first (valid) entry must not have been enabled.
        Assert.False(real.IsEnabled);
        Assert.Empty(host.Calls);
    }

    #endregion

    #region DisableAllChannels

    [Fact]
    public void DisableAllChannels_ClearsEveryChannelAndSendsBothMasks()
    {
        var analog = new AnalogChannel(channelNumber: 4, fullScaleCount: 65535) { IsEnabled = true };
        var digital = new DigitalChannel(channelNumber: 0) { IsEnabled = true };
        var host = new FakeHost(analog, digital);
        var ops = new ChannelControlOperations(host);

        ops.DisableAllChannels();

        Assert.False(analog.IsEnabled);
        Assert.False(digital.IsEnabled);
        Assert.Equal(
            new[] { "send:ENAble:VOLTage:DC 0", "send:DIO:PORt:ENAble 0" },
            host.Calls);
    }

    [Fact]
    public void DisableAllChannels_AnalogOutputChannelPresent_IsIgnored()
    {
        // Neither an ADC-mask channel nor a DIO channel; must not affect either send.
        var output = new AnalogOutputChannel(0);
        var digital = new DigitalChannel(channelNumber: 0) { IsEnabled = true };
        var host = new FakeHost(output, digital);
        var ops = new ChannelControlOperations(host);

        ops.DisableAllChannels();

        Assert.Equal(new[] { "send:DIO:PORt:ENAble 0" }, host.Calls);
    }

    [Fact]
    public void DisableAllChannels_NotConnected_Throws()
    {
        var host = new FakeHost { IsConnected = false };
        var ops = new ChannelControlOperations(host);

        Assert.Throws<DeviceNotConnectedException>(() => ops.DisableAllChannels());
        Assert.Empty(host.Calls);
    }

    #endregion

    #region SetDioDirection / SetDioValue

    [Fact]
    public void SetDioDirection_ValidDigitalChannel_SendsAndMutates()
    {
        var digital = new DigitalChannel(channelNumber: 5);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        ops.SetDioDirection(digital, ChannelDirection.Output);

        Assert.Equal(ChannelDirection.Output, digital.Direction);
        Assert.Equal(new[] { "send:DIO:PORt:DIRection 5,1" }, host.Calls);
    }

    [Fact]
    public void SetDioDirection_CommandWins_WhenAStatusFrameLandsWhileItIsInFlight()
    {
        // Qodo, PR #686. A status frame the device encoded before it applied this command can
        // land while the command is in flight and revert Core's view. Nothing would repair that:
        // this device sends no unsolicited status frames (bench-measured), so there may be no
        // later frame at all, and Core would report the pin backwards indefinitely while the
        // device sat in the commanded direction. The command has to have the last word.
        var digital = new DigitalChannel(channelNumber: 5);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        // A stale status frame resyncing Direction back to Input, mid-command.
        host.OnSend = () => digital.ApplyDirection(ChannelDirection.Input);

        ops.SetDioDirection(digital, ChannelDirection.Output);

        Assert.Equal(ChannelDirection.Output, digital.Direction);
        Assert.Equal(new[] { "send:DIO:PORt:DIRection 5,1" }, host.Calls);
    }

    [Fact]
    public void SetDioDirection_FailedSend_LeavesCoreDirectionUntouched()
    {
        // Recording a direction the pin never took would tell every caller the pin is doing
        // something it is not — the same principle as the PWM guard (#449).
        var digital = new DigitalChannel(channelNumber: 5);
        var host = new FakeHost(digital) { SendFailure = new IOException("cable pulled") };
        var ops = new ChannelControlOperations(host);

        Assert.Throws<IOException>(() => ops.SetDioDirection(digital, ChannelDirection.Output));

        Assert.Equal(ChannelDirection.Input, digital.Direction);
    }

    [Theory]
    [InlineData((ChannelDirection)2)]
    public void SetDioDirection_InvalidDirection_Throws(ChannelDirection direction)
    {
        var digital = new DigitalChannel(channelNumber: 0);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        Assert.Throws<ArgumentOutOfRangeException>(() => ops.SetDioDirection(digital, direction));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void SetDioDirection_PwmEnabledChannel_Throws()
    {
        var digital = new DigitalChannel(channelNumber: 0, isPwmCapable: true);
        digital.EnterPwm();
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        Assert.Throws<InvalidOperationException>(() => ops.SetDioDirection(digital, ChannelDirection.Output));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void SetDioValue_ValidDigitalChannel_Sends()
    {
        var digital = new DigitalChannel(channelNumber: 2);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        ops.SetDioValue(digital, true);

        Assert.Equal(new[] { "send:DIO:PORt:STATe 2,1" }, host.Calls);
    }

    [Fact]
    public void SetDioValue_PwmEnabledChannel_Throws()
    {
        var digital = new DigitalChannel(channelNumber: 0, isPwmCapable: true);
        digital.EnterPwm();
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        Assert.Throws<InvalidOperationException>(() => ops.SetDioValue(digital, true));
        Assert.Empty(host.Calls);
    }

    #endregion

    #region PWM enable / duty cycle

    [Fact]
    public void SetPwmEnabled_PwmCapableChannel_SendsAndMutates()
    {
        var digital = new DigitalChannel(channelNumber: 4, isPwmCapable: true);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        ops.SetPwmEnabled(digital, true);

        Assert.True(digital.IsPwmEnabled);
        Assert.Equal(new[] { "send:PWM:CHannel:ENable 4,1" }, host.Calls);
    }

    [Fact]
    public void SetPwmEnabled_Disabling_KeepsDirection()
    {
        var digital = new DigitalChannel(channelNumber: 0, isPwmCapable: true);
        digital.ApplyDirection(ChannelDirection.Output);
        digital.EnterPwm();
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        ops.SetPwmEnabled(digital, false);

        Assert.False(digital.IsPwmEnabled);
        Assert.Equal(ChannelDirection.Output, digital.Direction);
    }

    [Fact]
    public void SetPwmEnabled_NonPwmCapableChannel_EnablingThrowsWithCapableChannelList()
    {
        var incapable = new DigitalChannel(channelNumber: 0, isPwmCapable: false);
        var capable = new DigitalChannel(channelNumber: 3, isPwmCapable: true);
        var host = new FakeHost(incapable, capable);
        var ops = new ChannelControlOperations(host);

        var ex = Assert.Throws<ArgumentException>(() => ops.SetPwmEnabled(incapable, true));
        Assert.Contains("3", ex.Message);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void SetPwmEnabled_NonPwmCapableChannel_DisablingIsAllowed()
    {
        // Disabling is the only recovery from a stuck-PWM-active firmware state, so it must be
        // accepted even on a channel this model doesn't think is PWM-capable.
        var incapable = new DigitalChannel(channelNumber: 1, isPwmCapable: false);
        var host = new FakeHost(incapable);
        var ops = new ChannelControlOperations(host);

        ops.SetPwmEnabled(incapable, false);

        Assert.Equal(new[] { "send:PWM:CHannel:ENable 1,0" }, host.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SetPwmEnabled_FailedSend_LeavesTheChannelAsItWas(bool enabled)
    {
        // The command never reached the device, so the pin is where it was. A channel left
        // marked PWM here would make Core refuse every digital command for it (#945).
        var digital = new DigitalChannel(channelNumber: 4, isPwmCapable: true);
        digital.ApplyDirection(ChannelDirection.Output);
        if (!enabled)
        {
            digital.EnterPwm();
        }

        var modeBefore = digital.Mode;
        var host = new FakeHost(digital) { SendFailure = new IOException("cable pulled") };
        var ops = new ChannelControlOperations(host);

        Assert.Throws<IOException>(() => ops.SetPwmEnabled(digital, enabled));

        Assert.Equal(modeBefore, digital.Mode);
        Assert.Equal(!enabled, digital.IsPwmEnabled);
        Assert.Equal(ChannelDirection.Output, digital.Direction);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void SetPwmEnabled_FailedSend_DoesNotBlockTheNextDigitalCommand()
    {
        var digital = new DigitalChannel(channelNumber: 4, isPwmCapable: true);
        var host = new FakeHost(digital) { SendFailure = new IOException("cable pulled") };
        var ops = new ChannelControlOperations(host);
        Assert.Throws<IOException>(() => ops.SetPwmEnabled(digital, true));

        host.SendFailure = null;
        ops.SetDioValue(digital, true);

        Assert.Equal(new[] { "send:DIO:PORt:STATe 4,1" }, host.Calls);
    }

    [Fact]
    public void SetDioValue_FailedSend_LeavesTheChannelAsItWas()
    {
        var digital = new DigitalChannel(channelNumber: 2);
        digital.ApplyDirection(ChannelDirection.Output);
        var host = new FakeHost(digital) { SendFailure = new IOException("cable pulled") };
        var ops = new ChannelControlOperations(host);

        Assert.Throws<IOException>(() => ops.SetDioValue(digital, true));

        Assert.Equal(DigitalPinMode.Output, digital.Mode);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void SetPwmDutyCycle_FailedSend_LeavesTheChannelAsItWas()
    {
        var digital = new DigitalChannel(channelNumber: 1, isPwmCapable: true) { PwmDutyCyclePercent = 30 };
        var host = new FakeHost(digital) { SendFailure = new IOException("cable pulled") };
        var ops = new ChannelControlOperations(host);

        Assert.Throws<IOException>(() => ops.SetPwmDutyCycle(digital, 75));

        Assert.Equal(30, digital.PwmDutyCyclePercent);
        Assert.Equal(DigitalPinMode.Input, digital.Mode);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void SetPwmEnabled_LinkDropsWhileTheEnableIsInFlight_DoesNotUndoTheReset()
    {
        // The send returns, the link drops and the status handler resets PWM, and only then
        // does the enable reach its record step. Recording it would leave the channel in PWM
        // mode on a disconnected device, and across the reconnect (#945).
        var digital = new DigitalChannel(channelNumber: 4, isPwmCapable: true);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);
        host.OnSend = () =>
        {
            host.IsConnected = false;
            ops.ResetPwmEnabled();
        };

        ops.SetPwmEnabled(digital, true);

        Assert.False(digital.IsPwmEnabled);
        Assert.Equal(DigitalPinMode.Input, digital.Mode);
    }

    [Fact]
    public void ResetPwmEnabled_TakesEveryChannelOutOfPwmModeAndKeepsItsDirection()
    {
        var pwmOverOutput = new DigitalChannel(channelNumber: 0, isPwmCapable: true);
        pwmOverOutput.ApplyDirection(ChannelDirection.Output);
        pwmOverOutput.EnterPwm();
        var pwmOverInput = new DigitalChannel(channelNumber: 3, isPwmCapable: true);
        pwmOverInput.EnterPwm();
        var plainOutput = new DigitalChannel(channelNumber: 1);
        plainOutput.ApplyDirection(ChannelDirection.Output);
        var host = new FakeHost(pwmOverOutput, pwmOverInput, plainOutput);
        var ops = new ChannelControlOperations(host);

        ops.ResetPwmEnabled();

        Assert.Equal(DigitalPinMode.Output, pwmOverOutput.Mode);
        Assert.Equal(DigitalPinMode.Input, pwmOverInput.Mode);
        // A channel that was not in PWM mode is not touched.
        Assert.Equal(DigitalPinMode.Output, plainOutput.Mode);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void SetPwmDutyCycle_ValidRange_SendsAndMutates()
    {
        var digital = new DigitalChannel(channelNumber: 1, isPwmCapable: true);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        ops.SetPwmDutyCycle(digital, 75);

        Assert.Equal(75, digital.PwmDutyCyclePercent);
        Assert.Equal(new[] { "send:PWM:CHannel:DUTY 1,75" }, host.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(-5)]
    public void SetPwmDutyCycle_OutOfRange_Throws(int dutyCycle)
    {
        var digital = new DigitalChannel(channelNumber: 0, isPwmCapable: true);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        Assert.Throws<ArgumentOutOfRangeException>(() => ops.SetPwmDutyCycle(digital, dutyCycle));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void SetPwmDutyCycle_NonPwmCapableChannel_Throws()
    {
        var digital = new DigitalChannel(channelNumber: 0, isPwmCapable: false);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        Assert.Throws<ArgumentException>(() => ops.SetPwmDutyCycle(digital, 50));
        Assert.Empty(host.Calls);
    }

    #endregion

    #region PWM frequency — the skip-if-unchanged cache

    [Fact]
    public void SetPwmFrequency_FirstCall_Sends()
    {
        var host = new FakeHost();
        var ops = new ChannelControlOperations(host);

        ops.SetPwmFrequency(2000);

        Assert.Equal(2000, ops.PwmFrequencyHz);
        Assert.Equal(new[] { "send:PWM:CHannel:FREQuency 0,2000" }, host.Calls);
    }

    [Fact]
    public void SetPwmFrequency_SameValueTwice_SecondCallSkipsTheSend()
    {
        var host = new FakeHost();
        var ops = new ChannelControlOperations(host);

        ops.SetPwmFrequency(1500);
        ops.SetPwmFrequency(1500);

        Assert.Single(host.Calls);
    }

    [Fact]
    public void SetPwmFrequency_AfterResetSentPwmFrequency_SendsAgainEvenIfUnchanged()
    {
        var host = new FakeHost();
        var ops = new ChannelControlOperations(host);

        ops.SetPwmFrequency(1500);
        ops.ResetSentPwmFrequency();
        ops.SetPwmFrequency(1500);

        Assert.Equal(2, host.Calls.Count);
    }

    [Fact]
    public void SetPwmFrequency_WhileParkedSendsAreWaiting_DoesNotTrustTheCache()
    {
        // A parked send can replay after this one and change the frequency again (#342), so the
        // device is not known to be on this value: the next call for it must still go out. The
        // device-level interleaving is in DaqifiDeviceOperationSerializationTests.
        var host = new FakeHost { HasDeferredSends = true };
        var ops = new ChannelControlOperations(host);

        ops.SetPwmFrequency(1500);

        host.HasDeferredSends = false;
        ops.SetPwmFrequency(1500);
        ops.SetPwmFrequency(1500);

        Assert.Equal(2, host.Calls.Count);
    }

    [Fact]
    public void SetPwmFrequency_LinkDropsWhileTheSendIsInFlight_DoesNotUndoTheReset()
    {
        // The send returns, the link drops and the status handler clears the cache, and only
        // then does the call reach its record step. Recording it would make the first call
        // after the reconnect skip a frequency the device may no longer have (#345).
        var host = new FakeHost();
        var ops = new ChannelControlOperations(host);
        host.OnSend = () =>
        {
            host.IsConnected = false;
            ops.ResetSentPwmFrequency();
        };

        ops.SetPwmFrequency(1500);

        host.OnSend = null;
        host.IsConnected = true;
        ops.SetPwmFrequency(1500);

        Assert.Equal(2, host.Calls.Count);
    }

    [Fact]
    public void SetPwmFrequency_DifferentValue_SendsAgain()
    {
        var host = new FakeHost();
        var ops = new ChannelControlOperations(host);

        ops.SetPwmFrequency(1000);
        ops.SetPwmFrequency(2000);

        Assert.Equal(
            new[]
            {
                "send:PWM:CHannel:FREQuency 0,1000",
                "send:PWM:CHannel:FREQuency 0,2000"
            },
            host.Calls);
    }

    [Fact]
    public void SetPwmFrequency_OutOfRange_ThrowsWithoutTouchingConnectionOrCache()
    {
        var host = new FakeHost { IsConnected = false };
        var ops = new ChannelControlOperations(host);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => ops.SetPwmFrequency(DaqifiStreamingDevice.MinimumPwmFrequencyHz - 1));
        Assert.Empty(host.Calls);
    }

    #endregion

    #region PWM frequency — the floor the device advertises (#958)

    /// <summary>
    /// A host whose capability document puts <paramref name="floorHz"/> on every PWM-capable pin
    /// (0, 3, 4, 5, 6 and 7), the shape firmware v3.9.0 emits, with the
    /// <see cref="DeviceFeature.PwmFrequencyFloor"/> gate open or shut.
    /// </summary>
    private static FakeHost HostAdvertisingPwmFloor(int? floorHz, bool floorTrusted)
    {
        var host = new FakeHost();
        if (floorTrusted)
        {
            host.SupportedFeatures.Add(DeviceFeature.PwmFrequencyFloor);
        }

        host.UpdateMetadata(metadata => metadata.WithCapabilityDocument(DocumentWithPwmFloors(
            new[] { 0, 3, 4, 5, 6, 7 }.Select(id => (id, floorHz)).ToArray())));
        return host;
    }

    private static CapabilityDocument DocumentWithPwmFloors(params (int Id, int? FloorHz)[] pins) =>
        new()
        {
            SchemaVersion = 2,
            Channels = pins
                .Select(pin => new CapabilityChannel
                {
                    Id = pin.Id,
                    Kind = CapabilityChannelKind.DigitalIo,
                    SupportsPwm = true,
                    PwmMinimumFrequencyHz = pin.FloorHz,
                    PwmMaximumFrequencyHz = DaqifiStreamingDevice.MaximumPwmFrequencyHz
                })
                .ToArray()
        };

    [Theory]
    [InlineData(8)] // a unit whose clock puts the floor above the fixed 6 Hz
    [InlineData(4)] // and one whose clock puts it below
    public void SetPwmFrequency_TrustedAdvertisedFloor_IsTheFloorEnforced(int floorHz)
    {
        var host = HostAdvertisingPwmFloor(floorHz, floorTrusted: true);
        var ops = new ChannelControlOperations(host);

        Assert.Equal(floorHz, ops.PwmFrequencyFloorHz);

        var refused = Assert.Throws<ArgumentOutOfRangeException>(() => ops.SetPwmFrequency(floorHz - 1));
        Assert.Contains($"{floorHz}-{DaqifiStreamingDevice.MaximumPwmFrequencyHz} Hz", refused.Message);
        Assert.Empty(host.Calls);

        ops.SetPwmFrequency(floorHz);

        Assert.Equal(new[] { $"send:PWM:CHannel:FREQuency 0,{floorHz}" }, host.Calls);
    }

    [Fact]
    public void SetPwmFrequency_FloorNotTrusted_KeepsTheFixedFloorDespiteTheDocument()
    {
        // Firmware before v3.9.0 advertises 1 Hz on every PWM pin; believing it would let a
        // frequency through that the 16-bit timer wraps into the kilohertz range.
        var host = HostAdvertisingPwmFloor(1, floorTrusted: false);
        var ops = new ChannelControlOperations(host);

        Assert.Equal(DaqifiStreamingDevice.MinimumPwmFrequencyHz, ops.PwmFrequencyFloorHz);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ops.SetPwmFrequency(DaqifiStreamingDevice.MinimumPwmFrequencyHz - 1));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public void PwmFrequencyFloorHz_TrustedButNoDocument_IsTheFixedFloor()
    {
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.PwmFrequencyFloor);
        var ops = new ChannelControlOperations(host);

        Assert.Equal(DaqifiStreamingDevice.MinimumPwmFrequencyHz, ops.PwmFrequencyFloorHz);
    }

    [Fact]
    public void PwmFrequencyFloorHz_TrustedDocumentWithNoFloorStated_IsTheFixedFloor()
    {
        var host = HostAdvertisingPwmFloor(null, floorTrusted: true);
        var ops = new ChannelControlOperations(host);

        Assert.Equal(DaqifiStreamingDevice.MinimumPwmFrequencyHz, ops.PwmFrequencyFloorHz);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(DaqifiStreamingDevice.MaximumPwmFrequencyHz + 1)]
    public void PwmFrequencyFloorHz_AdvertisedValueCoreCannotCommand_IsIgnored(int advertised)
    {
        var host = HostAdvertisingPwmFloor(advertised, floorTrusted: true);
        var ops = new ChannelControlOperations(host);

        Assert.Equal(DaqifiStreamingDevice.MinimumPwmFrequencyHz, ops.PwmFrequencyFloorHz);
    }

    [Fact]
    public void PwmFrequencyFloorHz_PinsDisagree_TakesTheHighestFloor()
    {
        // The firmware states one device-wide floor today. Should two pins ever differ, only the
        // higher one is accepted by both.
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.PwmFrequencyFloor);
        host.UpdateMetadata(metadata => metadata.WithCapabilityDocument(DocumentWithPwmFloors((0, 5), (3, 9), (4, 7))));
        var ops = new ChannelControlOperations(host);

        Assert.Equal(9, ops.PwmFrequencyFloorHz);
    }

    [Fact]
    public void PwmFrequencyFloorHz_IgnoresFloorsOnPinsWithoutPwm()
    {
        var host = new FakeHost();
        host.SupportedFeatures.Add(DeviceFeature.PwmFrequencyFloor);
        host.UpdateMetadata(metadata => metadata.WithCapabilityDocument(new CapabilityDocument
        {
            SchemaVersion = 2,
            Channels = new[]
            {
                new CapabilityChannel
                {
                    Id = 0, Kind = CapabilityChannelKind.DigitalIo, SupportsPwm = true,
                    PwmMinimumFrequencyHz = 7
                },
                // A stray floor on a pin that is not PWM-capable must not raise the device's.
                new CapabilityChannel
                {
                    Id = 1, Kind = CapabilityChannelKind.DigitalIo, SupportsPwm = false,
                    PwmMinimumFrequencyHz = 40
                }
            }
        }));
        var ops = new ChannelControlOperations(host);

        Assert.Equal(7, ops.PwmFrequencyFloorHz);
    }

    #endregion

    #region Analog output — staging, latching, readback

    [Fact]
    public void SetAnalogOutput_InRange_StagesThenLatches()
    {
        var output = new AnalogOutputChannel(0, minimumVoltage: 0.0, maximumVoltage: 5.0);
        var host = new FakeHost(output);
        var ops = new ChannelControlOperations(host);

        ops.SetAnalogOutput(output, 3.3);

        Assert.Equal(
            new[] { "send:SOURce:VOLTage:LEVel 0,3.3", "send:CONFigure:DAC:UPDATE" },
            host.Calls);
        Assert.Equal(3.3, output.OutputVoltage);
    }

    [Fact]
    public void StageAnalogOutput_OutOfRange_ThrowsAndDoesNotSend()
    {
        var output = new AnalogOutputChannel(0, minimumVoltage: 0.0, maximumVoltage: 5.0);
        var host = new FakeHost(output);
        var ops = new ChannelControlOperations(host);

        Assert.Throws<ArgumentOutOfRangeException>(() => ops.StageAnalogOutput(output, 10.0));
        Assert.Empty(host.Calls);
        Assert.Null(output.PendingVoltage);
    }

    [Fact]
    public void LatchAnalogOutputs_LatchesEveryStagedChannel()
    {
        var a = new AnalogOutputChannel(0, minimumVoltage: 0.0, maximumVoltage: 5.0);
        var b = new AnalogOutputChannel(1, minimumVoltage: 0.0, maximumVoltage: 5.0);
        var host = new FakeHost(a, b);
        var ops = new ChannelControlOperations(host);

        ops.StageAnalogOutput(a, 1.0);
        ops.StageAnalogOutput(b, 2.0);
        ops.LatchAnalogOutputs();

        Assert.Equal(1.0, a.OutputVoltage);
        Assert.Equal(2.0, b.OutputVoltage);
        Assert.Null(a.PendingVoltage);
        Assert.Null(b.PendingVoltage);
    }

    [Fact]
    public void LatchAnalogOutputs_ThatFailsHalfWay_LeavesEveryVoltageStaged()
    {
        var a = new AnalogOutputChannel(0);
        var b = new AnalogOutputChannel(1);
        var host = new FakeHost(a, b);
        var ops = new ChannelControlOperations(host);
        ops.StageAnalogOutput(a, 1.0);
        ops.StageAnalogOutput(b, 2.0);

        host.OnSend = () => host.SendFailure = new IOException("gone");
        Assert.Throws<IOException>(ops.LatchAnalogOutputs);

        Assert.Equal(1.0, a.PendingVoltage);
        Assert.Equal(2.0, b.PendingVoltage);

        host.OnSend = null;
        host.SendFailure = null;
        ops.LatchAnalogOutputs();

        Assert.Equal(
            ["send:SOURce:VOLTage:LEVel 0,1", "send:SOURce:VOLTage:LEVel 1,2", "send:CONFigure:DAC:UPDATE"],
            host.Calls.Skip(1));
        Assert.Equal(1.0, a.OutputVoltage);
        Assert.Equal(2.0, b.OutputVoltage);
    }

    [Fact]
    public async Task GetAnalogOutputAsync_ParsesVoltageAndUpdatesModelledChannel()
    {
        var output = new AnalogOutputChannel(2, minimumVoltage: 0.0, maximumVoltage: 5.0);
        var host = new FakeHost(output);
        host.EnqueueResponse("3.30", "0,\"No error\"");
        var ops = new ChannelControlOperations(host);

        var volts = await ops.GetAnalogOutputAsync(output);

        Assert.Equal(3.30, volts);
        Assert.Equal(3.30, output.OutputVoltage);
        Assert.Equal(TimeSpan.FromSeconds(1), host.LastCompletionTimeout);
        Assert.Equal(
            new[]
            {
                "exclusive:begin",
                "drain",
                "send:SOURce:VOLTage:LEVel? 2",
                "send:SYSTem:ERRor?",
                "exclusive:end",
            },
            host.Calls);
    }

    /// <summary>
    /// The two shapes of reply a refused readback gets: today's firmware volunteers a
    /// <c>**ERROR</c> line as well as queueing the error, and strict-SCPI firmware
    /// (daqifi-nyquist-firmware#1274, #991) only queues it, so the <c>SYSTem:ERRor?</c> reply is
    /// the only sign of the refusal.
    /// </summary>
    public static TheoryData<string, string[]> RefusedReadbackReplies => new()
    {
        { "today", new[] { "**ERROR: -224, \"Illegal parameter value\"", "-224,\"Illegal parameter value\"" } },
        { "queue only", new[] { "-224,\"Illegal parameter value\"" } },
    };

    [Theory]
    [MemberData(nameof(RefusedReadbackReplies))]
    public async Task GetAnalogOutputAsync_DeviceRefusesTheQuery_ReportsTheRefusalOnBothFirmwareShapes(
        string firmware, string[] reply)
    {
        var output = new AnalogOutputChannel(0);
        var host = new FakeHost(output);
        host.EnqueueResponse(reply);
        var ops = new ChannelControlOperations(host);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ops.GetAnalogOutputAsync(output));

        Assert.True(ex.Message.Contains("rejected", StringComparison.Ordinal), $"{firmware}: {ex.Message}");
        Assert.Contains("-224", ex.Message);
    }

    /// <summary>
    /// A number in the reply is not an answer the device stands behind when the queue says it
    /// refused the query. Without the queue check, the queue-only shape reported the number.
    /// </summary>
    public static TheoryData<string, string[]> RefusedReadbackRepliesCarryingAValue => new()
    {
        { "today", new[] { "**ERROR: -200, \"Execution error\"", "0.0000", "-200,\"Execution error\"" } },
        { "queue only", new[] { "0.0000", "-200,\"Execution error\"" } },
    };

    [Theory]
    [MemberData(nameof(RefusedReadbackRepliesCarryingAValue))]
    public async Task GetAnalogOutputAsync_RefusedWithANumberInTheReply_ThrowsAndRecordsNothing(
        string firmware, string[] reply)
    {
        var output = new AnalogOutputChannel(0);
        var host = new FakeHost(output);
        host.EnqueueResponse(reply);
        var ops = new ChannelControlOperations(host);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ops.GetAnalogOutputAsync(output));

        Assert.True(ex.Message.Contains("-200", StringComparison.Ordinal), $"{firmware}: {ex.Message}");
        Assert.Null(output.OutputVoltage);
    }

    [Fact]
    public async Task GetAnalogOutputAsync_QueueReportsNoError_ReturnsTheVoltage()
    {
        var output = new AnalogOutputChannel(1, minimumVoltage: 0.0, maximumVoltage: 5.0);
        var host = new FakeHost(output);
        host.EnqueueResponse("1.25", "0,\"No error\"");
        var ops = new ChannelControlOperations(host);

        Assert.Equal(1.25, await ops.GetAnalogOutputAsync(output));
        Assert.Equal(1.25, output.OutputVoltage);
    }

    [Fact]
    public async Task GetAnalogOutputAsync_ScpiError_Throws()
    {
        var output = new AnalogOutputChannel(0);
        var host = new FakeHost(output);
        host.EnqueueResponse("-113,\"Undefined header\"");
        var ops = new ChannelControlOperations(host);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ops.GetAnalogOutputAsync(output));
    }

    [Fact]
    public async Task GetAnalogOutputAsync_NonNumericResponse_ThrowsDescribingWhatCameBack()
    {
        var output = new AnalogOutputChannel(0);
        var host = new FakeHost(output);
        host.EnqueueResponse("not-a-voltage", "0,\"No error\"");
        var ops = new ChannelControlOperations(host);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ops.GetAnalogOutputAsync(output));
        Assert.Contains("not a voltage", ex.Message);
        Assert.Contains("not-a-voltage", ex.Message);
    }

    /// <summary>
    /// Replies that carry a number but no usable error-queue verdict: the queue query went
    /// unanswered, stream frames mangled the verdict (#537), or the verdict arrived after the
    /// exchange ended. Whether the device stands behind the number is unknown.
    /// </summary>
    public static TheoryData<string, string[]> ReadbackRepliesWithoutAVerdict => new()
    {
        { "number only", new[] { "3.30" } },
        { "verdict mangled by stream frames", new[] { "3.30", "\u00000,\"No error\"" } },
        { "nothing at all", Array.Empty<string>() },
    };

    [Theory]
    [MemberData(nameof(ReadbackRepliesWithoutAVerdict))]
    public async Task GetAnalogOutputAsync_NoVerdict_ReportsTheOutcomeAsUnknownAndKeepsTheLastValue(
        string shape, string[] reply)
    {
        var output = new AnalogOutputChannel(2, minimumVoltage: 0.0, maximumVoltage: 5.0);
        output.SetOutputVoltage(1.0, DateTime.Now);
        var host = new FakeHost(output);
        host.EnqueueResponse(reply);
        var ops = new ChannelControlOperations(host);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ops.GetAnalogOutputAsync(output));

        Assert.True(ex.Message.Contains("did not confirm", StringComparison.Ordinal), $"{shape}: {ex.Message}");
        Assert.Equal(1.0, output.OutputVoltage);
        Assert.Single(host.Calls, call => call == "send:SOURce:VOLTage:LEVel? 2");
    }

    [Fact]
    public async Task GetAnalogOutputAsync_DelayedErrorLineAheadOfANoErrorVerdict_ReturnsTheVoltage()
    {
        // An earlier command's **ERROR line arriving late does not overrule this query's own
        // "no error" verdict: the queue reply decides (same rule as #1147's diagnostics settings).
        var output = new AnalogOutputChannel(1, minimumVoltage: 0.0, maximumVoltage: 5.0);
        var host = new FakeHost(output);
        host.EnqueueResponse("**ERROR: -200, \"Execution error\"", "1.25", "0,\"No error\"");
        var ops = new ChannelControlOperations(host);

        Assert.Equal(1.25, await ops.GetAnalogOutputAsync(output));
        Assert.Equal(1.25, output.OutputVoltage);
    }

    [Fact]
    public async Task GetAnalogOutputAsync_AlreadyCancelled_ThrowsWithoutSending()
    {
        var output = new AnalogOutputChannel(0);
        var host = new FakeHost(output);
        var ops = new ChannelControlOperations(host);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => ops.GetAnalogOutputAsync(output, cts.Token));

        Assert.Empty(host.Calls);
    }

    #endregion

    #region A handler of an earlier change is still running — a latch is raised as a whole

    [Fact]
    public void LatchAnalogOutputs_WhileAnotherThreadIsRaisingChanges_ShowsNoHalfAppliedLatch()
    {
        // Review on #1316: that thread takes what is queued as soon as it is there, so it must not be
        // able to get at the first output's change while the last output is still to be updated.
        var outputs = new[] { new AnalogOutputChannel(0), new AnalogOutputChannel(1), new AnalogOutputChannel(2) };
        var host = new FakeHost(outputs);
        var ops = new ChannelControlOperations(host);
        using var earlierIsRunning = new ManualResetEventSlim();
        using var letEarlierGo = new ManualResetEventSlim();
        var raised = new List<(int Channel, double Voltage, double? LastPending, double? LastOutput)>();
        foreach (var output in outputs)
        {
            output.SampleReceived += (_, e) =>
            {
                if (e.Sample.Value == 1.0)
                {
                    earlierIsRunning.Set();
                    letEarlierGo.Wait(TimeSpan.FromSeconds(30));
                    return;
                }

                lock (raised)
                {
                    raised.Add((e.Channel.ChannelNumber, e.Sample.Value, outputs[2].PendingVoltage, outputs[2].OutputVoltage));
                }
            };
        }

        var earlier = new Thread(() => ops.SetAnalogOutput(outputs[0], 1.0)) { IsBackground = true };
        earlier.Start();
        Assert.True(earlierIsRunning.Wait(TimeSpan.FromSeconds(30)));
        ops.StageAnalogOutput(outputs[0], 2.0);
        ops.StageAnalogOutput(outputs[1], 3.0);
        ops.StageAnalogOutput(outputs[2], 4.0);

        // The first two outputs are updated, the last is not. The earlier thread raises whatever it
        // can get at now, and is done.
        var earlierFinished = false;
        host.BeforeChannel = (2, () =>
        {
            letEarlierGo.Set();
            earlierFinished = earlier.Join(TimeSpan.FromSeconds(30));
        });
        ops.LatchAnalogOutputs();

        Assert.True(earlierFinished);
        Assert.Equal([(0, 2.0, null, 4.0), (1, 3.0, null, 4.0), (2, 4.0, null, 4.0)], raised);
    }

    #endregion

    #region Two calls at once — the last command sent matches the state Core records

    [Fact]
    public async Task EnableChannel_TwoCallsAtOnce_LastMaskSentCoversBothChannels()
    {
        // Each call computes the ADC mask from every channel's IsEnabled and then sends it. The
        // first call computes {1}, the second {1,2}; if the first call's send lands last, the
        // device ends on {1} while Core says channel 2 is on too.
        var ch1 = new AnalogChannel(channelNumber: 1, fullScaleCount: 65535);
        var ch2 = new AnalogChannel(channelNumber: 2, fullScaleCount: 65535);
        var host = new FakeHost(ch1, ch2);
        var ops = new ChannelControlOperations(host);

        await RunWithFirstSendHeldAsync(
            host, holdAfterTheCommandIsSent: false,
            () => ops.EnableChannel(ch1),
            () => ops.EnableChannel(ch2));

        Assert.True(ch1.IsEnabled);
        Assert.True(ch2.IsEnabled);
        Assert.Equal("send:ENAble:VOLTage:DC 6", host.Calls[^1]); // (1u << 1) | (1u << 2)
    }

    [Fact]
    public async Task DisableAllChannels_RacingAnEnable_LastMaskSentMatchesTheChannels()
    {
        var ch1 = new AnalogChannel(channelNumber: 1, fullScaleCount: 65535) { IsEnabled = true };
        var ch2 = new AnalogChannel(channelNumber: 2, fullScaleCount: 65535);
        var host = new FakeHost(ch1, ch2);
        var ops = new ChannelControlOperations(host);

        await RunWithFirstSendHeldAsync(
            host, holdAfterTheCommandIsSent: false,
            ops.DisableAllChannels,
            () => ops.EnableChannel(ch2));

        Assert.False(ch1.IsEnabled);
        Assert.True(ch2.IsEnabled);
        Assert.Equal("send:ENAble:VOLTage:DC 4", host.Calls[^1]); // 1u << 2
    }

    [Fact]
    public async Task DisableChannel_RacingAnEnableOfAnotherDigitalChannel_LeavesDioEnabled()
    {
        // The DIO enable is one global switch: disabling the last enabled digital channel turns
        // it off, enabling any turns it on. The disable's "off" must not land after the
        // enable's "on".
        var d0 = new DigitalChannel(channelNumber: 0) { IsEnabled = true };
        var d1 = new DigitalChannel(channelNumber: 1);
        var host = new FakeHost(d0, d1);
        var ops = new ChannelControlOperations(host);

        await RunWithFirstSendHeldAsync(
            host, holdAfterTheCommandIsSent: false,
            () => ops.DisableChannel(d0),
            () => ops.EnableChannel(d1));

        Assert.False(d0.IsEnabled);
        Assert.True(d1.IsEnabled);
        Assert.Equal("send:DIO:PORt:ENAble 1", host.Calls[^1]);
    }

    [Fact]
    public async Task SetDioDirection_TwoCallsAtOnce_RecordsTheDirectionSentLast()
    {
        // Send, then record: the first call's command goes out, the second call sends and records
        // its own, and only then does the first record — leaving Core on Output while the device
        // took Input last.
        var digital = new DigitalChannel(channelNumber: 5);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        await RunWithFirstSendHeldAsync(
            host, holdAfterTheCommandIsSent: true,
            () => ops.SetDioDirection(digital, ChannelDirection.Output),
            () => ops.SetDioDirection(digital, ChannelDirection.Input));

        Assert.Equal("send:DIO:PORt:DIRection 5,0", host.Calls[^1]);
        Assert.Equal(ChannelDirection.Input, digital.Direction);
    }

    [Fact]
    public async Task SetPwmEnabled_TwoCallsAtOnce_RecordsTheStateSentLast()
    {
        var digital = new DigitalChannel(channelNumber: 4, isPwmCapable: true);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        await RunWithFirstSendHeldAsync(
            host, holdAfterTheCommandIsSent: true,
            () => ops.SetPwmEnabled(digital, true),
            () => ops.SetPwmEnabled(digital, false));

        Assert.Equal("send:PWM:CHannel:ENable 4,0", host.Calls[^1]);
        Assert.False(digital.IsPwmEnabled);
    }

    [Fact]
    public async Task SetDioValue_WhilePwmIsBeingEnabled_IsRefusedOnceTheEnableLands()
    {
        // The PWM guard on digital writes (#449) read the channel before the enable in flight had
        // recorded PWM, so the write went out to a pin the firmware was about to ignore it on.
        var digital = new DigitalChannel(channelNumber: 4, isPwmCapable: true);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        var secondError = await RunWithFirstSendHeldAsync(
            host, holdAfterTheCommandIsSent: true,
            () => ops.SetPwmEnabled(digital, true),
            () => ops.SetDioValue(digital, true));

        Assert.IsType<InvalidOperationException>(secondError);
        Assert.Equal(new[] { "send:PWM:CHannel:ENable 4,1" }, host.Calls);
        Assert.True(digital.IsPwmEnabled);
    }

    [Fact]
    public async Task SetPwmDutyCycle_TwoCallsAtOnce_RecordsTheDutySentLast()
    {
        var digital = new DigitalChannel(channelNumber: 4, isPwmCapable: true);
        var host = new FakeHost(digital);
        var ops = new ChannelControlOperations(host);

        await RunWithFirstSendHeldAsync(
            host, holdAfterTheCommandIsSent: true,
            () => ops.SetPwmDutyCycle(digital, 25),
            () => ops.SetPwmDutyCycle(digital, 75));

        Assert.Equal("send:PWM:CHannel:DUTY 4,75", host.Calls[^1]);
        Assert.Equal(75, digital.PwmDutyCyclePercent);
    }

    [Fact]
    public async Task SetPwmFrequency_TwoCallsAtOnce_RemembersTheFrequencySentLast()
    {
        // A wrong "already sent" value is worse than a wrong property: the skip-if-unchanged
        // guard (#345) would then drop a later call for the frequency Core believes is set.
        var host = new FakeHost();
        var ops = new ChannelControlOperations(host);

        await RunWithFirstSendHeldAsync(
            host, holdAfterTheCommandIsSent: true,
            () => ops.SetPwmFrequency(1000),
            () => ops.SetPwmFrequency(2000));

        Assert.Equal("send:PWM:CHannel:FREQuency 0,2000", host.Calls[^1]);
        Assert.Equal(2000, ops.PwmFrequencyHz);

        ops.SetPwmFrequency(1000);

        Assert.Equal("send:PWM:CHannel:FREQuency 0,1000", host.Calls[^1]);
    }

    [Fact]
    public async Task SetAnalogOutput_TwoCallsAtOnce_RecordsTheVoltageSentLast()
    {
        var output = new AnalogOutputChannel(0, minimumVoltage: 0.0, maximumVoltage: 5.0);
        var host = new FakeHost(output);
        var ops = new ChannelControlOperations(host);

        await RunWithFirstSendHeldAsync(
            host, holdAfterTheCommandIsSent: true,
            () => ops.SetAnalogOutput(output, 1.5),
            () => ops.SetAnalogOutput(output, 2.5));

        Assert.Equal("send:SOURce:VOLTage:LEVel 0,2.5", host.Calls.Last(c => c.Contains("LEVel")));
        Assert.Equal(2.5, output.OutputVoltage);
    }

    /// <summary>
    /// Runs <paramref name="first"/> until its first command reaches the host and holds it
    /// there, starts <paramref name="second"/> on another thread and gives it time to run, then
    /// lets <paramref name="first"/> go and waits for both. Holding before the command is
    /// recorded models the second call's command reaching the device first; holding after it
    /// models the second call sending and recording while the first has sent but not recorded.
    /// </summary>
    /// <returns>What <paramref name="second"/> threw, or <c>null</c>.</returns>
    /// <remarks>
    /// Before the fix the second call ran to completion inside the hold. With it, the second
    /// call waits for the first, so the grace period below simply elapses — the test passes
    /// either way it is scheduled, and can only miss the bug on a machine too loaded to run the
    /// second call within it.
    /// </remarks>
    private static async Task<Exception?> RunWithFirstSendHeldAsync(
        FakeHost host, bool holdAfterTheCommandIsSent, Action first, Action second)
    {
        var firstIsHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var held = 0;
        Action hold = () =>
        {
            if (Interlocked.Exchange(ref held, 1) == 0)
            {
                firstIsHeld.SetResult();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };

        if (holdAfterTheCommandIsSent)
        {
            host.OnSend = hold;
        }
        else
        {
            host.BeforeSend = hold;
        }

        var firstTask = Task.Run(first);
        await firstIsHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var secondTask = Task.Run(second);
        await Task.WhenAny(secondTask, Task.Delay(TimeSpan.FromMilliseconds(250)));

        release.Set();
        await firstTask.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            await secondTask.WaitAsync(TimeSpan.FromSeconds(10));
            return null;
        }
        catch (TimeoutException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    #endregion

    #region Fake host

    /// <summary>
    /// Minimal <see cref="IDeviceOperationHost"/> double scoped to what
    /// <see cref="ChannelControlOperations"/> actually uses: channel snapshot/lock, connection
    /// state, <see cref="Send{T}"/>, one text exchange for the analog-output readback, and the
    /// feature gate and capability document behind the PWM frequency floor. Every other member
    /// throws <see cref="NotSupportedException"/> so a change that reaches outside this
    /// collaborator's remit fails loudly.
    /// </summary>
    private sealed class FakeHost : IDeviceOperationHost
    {
        private readonly List<string> _calls = new();
        private readonly List<IChannel> _channels;
        private readonly Queue<IReadOnlyList<string>> _responses = new();
        private readonly object _channelsLockObj = new();

        /// <summary>
        /// Whether the calling thread is inside a <see cref="WithChannelsLock"/> callback, so a test
        /// can assert that a mutation happens inside the critical section rather than beside it.
        /// Also lets <see cref="Send{T}"/> catch the exact regression
        /// <see cref="IDeviceOperationHost.WithChannelsLock"/> forbids — blocking I/O issued from
        /// inside the critical section. Asked per thread, so a test that runs two calls at once
        /// does not mistake the other thread's critical section for its own.
        /// </summary>
        public bool InChannelsLock => Monitor.IsEntered(_channelsLockObj);

        public FakeHost(params IChannel[] channels)
        {
            _channels = channels.ToList();
        }

        public IReadOnlyList<string> Calls
        {
            get { lock (_calls) { return _calls.ToArray(); } }
        }

        public bool IsConnected { get; set; } = true;
        public bool IsStreaming { get; set; }
        public bool SendStreamStop() => throw new NotSupportedException();
        public int SampleRateHz { get; set; } = 100;
        public long ChannelStateVersion { get; set; }

        public void EnqueueResponse(params string[] lines) => _responses.Enqueue(lines);

        /// <summary>The inactivity window the last text exchange asked for.</summary>
        public TimeSpan? LastCompletionTimeout { get; private set; }

        private void Record(string call)
        {
            lock (_calls) { _calls.Add(call); }
        }

        /// <summary>
        /// Runs at the moment of a <see cref="Send{T}"/>, so a test can simulate something landing
        /// while a command is in flight — a status frame resyncing channel state, say.
        /// </summary>
        public Action? OnSend { get; set; }

        /// <summary>
        /// When set, <see cref="Send{T}"/> throws this instead of recording, so a test can check
        /// what local state a failed command leaves behind.
        /// </summary>
        public Exception? SendFailure { get; set; }

        /// <summary>
        /// Runs at the start of a <see cref="Send{T}"/>, before the command is recorded, so a test
        /// can hold one call's command back while a second call runs.
        /// </summary>
        public Action? BeforeSend { get; set; }

        /// <summary>
        /// What the host reports about sends parked behind an exclusive operation, so a test can
        /// stand in for a delivery order that no longer matches call order.
        /// </summary>
        public bool HasDeferredSends { get; set; }

        public void Send<T>(IOutboundMessage<T> message)
        {
            if (InChannelsLock)
            {
                throw new InvalidOperationException(
                    "Send was called from inside WithChannelsLock — blocking I/O must stay outside " +
                    "the channels lock (see IDeviceOperationHost.WithChannelsLock).");
            }

            BeforeSend?.Invoke();

            if (SendFailure is not null)
            {
                throw SendFailure;
            }

            Record("send:" + message.Data);
            OnSend?.Invoke();
        }

        /// <summary>
        /// When set, runs as the next snapshot is walked to this index, so a test can stop a command
        /// between two channels.
        /// </summary>
        public (int Index, Action Run)? BeforeChannel { get; set; }

        public IReadOnlyList<IChannel> SnapshotChannels()
        {
            var channels = _channels.ToArray();
            if (BeforeChannel is not { } hook)
            {
                return channels;
            }

            BeforeChannel = null;
            return new HookedList(channels, hook.Index, hook.Run);
        }

        private sealed class HookedList(IChannel[] channels, int index, Action run) : IReadOnlyList<IChannel>
        {
            public int Count => channels.Length;

            public IChannel this[int i] => channels[i];

            public IEnumerator<IChannel> GetEnumerator()
            {
                for (var i = 0; i < channels.Length; i++)
                {
                    if (i == index)
                    {
                        run();
                    }

                    yield return channels[i];
                }
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public void WithChannelsLock(Action action)
        {
            lock (_channelsLockObj)
            {
                action();
            }
        }

        public Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastCompletionTimeout = completionTimeout;
            setupAction();
            var lines = _responses.Count > 0 ? _responses.Dequeue() : Array.Empty<string>();
            return Task.FromResult<IReadOnlyList<string>>(lines);
        }

        /// <summary>
        /// Recorded, and answers an already-empty queue, so a test can see that the analog-output
        /// readback drains before it asks (#991) without spending a canned response on it.
        /// </summary>
        public Task<IReadOnlyList<string>> DrainErrorQueueAsync(
            int maxIterations = 256, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Record("drain");
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        /// <summary>
        /// Runs the operation inline, bracketed in <see cref="Calls"/>, so a test can see what ran
        /// inside the exclusive section and what did not.
        /// </summary>
        public async Task RunExclusiveAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Record("exclusive:begin");
            await operation(cancellationToken).ConfigureAwait(false);
            Record("exclusive:end");
        }

        /// <summary>
        /// The features <see cref="Supports"/> reports. Empty by default, the same answer a device
        /// with no reported firmware version gets, so the PWM floor stays the fixed constant
        /// unless a test opts in.
        /// </summary>
        public HashSet<DeviceFeature> SupportedFeatures { get; } = new();

        public bool Supports(DeviceFeature feature)
        {
            // The PWM floor is the only branch this collaborator takes on a feature.
            Assert.Equal(DeviceFeature.PwmFrequencyFloor, feature);
            return SupportedFeatures.Contains(feature);
        }

        public void EnsureSupported(DeviceFeature feature)
            => Assert.Equal(DeviceFeature.AnalogOutput, feature);

        /// <summary>
        /// Real metadata, read only for the capability document that carries the PWM floor.
        /// </summary>
        public DeviceMetadata Metadata { get; private set; } = new();

        public void UpdateMetadata(Func<DeviceMetadata, DeviceMetadata> change) => Metadata = change(Metadata);

        // Outside this collaborator's remit — reaching for any of these is a regression.
        public void StopStreaming() => throw new NotSupportedException();
        public void StartStreaming() => throw new NotSupportedException();
        public void Disconnect() => throw new NotSupportedException();
        public Task ExecuteRawCaptureAsync(
            Func<System.IO.Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public FeatureNotSupportedException CreateFeatureNotSupportedException(DeviceFeature feature, IReadOnlyList<string> rawDeviceResponse)
            => throw new NotSupportedException();
        public void RaiseStreamFrameDiscarded(StreamFrameDiscardedEventArgs e) => throw new NotSupportedException();
        public void RaiseGapDetected(TimestampGapEventArgs e) => throw new NotSupportedException();
        public void RaiseRawStreamFrame(DaqifiOutMessage message) => throw new NotSupportedException();
        public Action? PrepareStreamDecodeFailure(Exception error) => throw new NotSupportedException();
    }

    #endregion
}
