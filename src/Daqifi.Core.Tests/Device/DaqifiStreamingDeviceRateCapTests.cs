using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Communication;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Tests for issue #899: a rate above what the enabled channels can sustain used to reach the
/// device, which answered it with SCPI <c>-222</c> and streamed nothing — a session that
/// reported itself as running and delivered no samples, with no exception and no error event.
/// </summary>
/// <remarks>
/// The bench figures quoted here are from an NQ1 on firmware 3.8.0 with two analog channels
/// enabled: the board ceiling is 22000 Hz, the cap for that channel set is 6924 Hz, 6924 Hz gave
/// 69,198 samples in 5 s and 10000 Hz gave none.
/// </remarks>
public class DaqifiStreamingDeviceRateCapTests
{
    private const int BoardCeilingHz = 22000;
    private const int TwoChannelCapHz = 6924;

    #region The cap is applied at the start, not left to the caller

    [Fact]
    public void StartStreaming_RateUnderTheCap_StreamsAtTheRateAsked()
    {
        var device = CreateDevice(currentMaximumRateHz: TwoChannelCapHz);
        device.SampleRateHz = 1000;

        device.StartStreaming();

        Assert.True(device.IsStreaming);
        Assert.Equal(1000, device.SampleRateHz);
        Assert.Equal(
            ScpiMessageProducer.StartStreaming(1000).Data,
            Assert.Single(device.SentMessages).Data);
    }

    [Fact]
    public void StartStreaming_RateAboveTheCap_LowersItBeforeSendingTheStart()
    {
        // The rate the device would refuse. The setter accepts it — 10000 is under the board
        // ceiling — so nothing before this point had any reason to complain.
        var device = CreateDevice(currentMaximumRateHz: TwoChannelCapHz);
        device.SampleRateHz = 10000;
        Assert.Equal(10000, device.SampleRateHz);

        device.StartStreaming();

        Assert.Equal(TwoChannelCapHz, device.SampleRateHz);
        Assert.Equal(
            ScpiMessageProducer.StartStreaming(TwoChannelCapHz).Data,
            Assert.Single(device.SentMessages).Data);
    }

    [Fact]
    public void StartStreaming_RateAtTheBoardCeilingWithChannelsEnabled_IsStillLowered()
    {
        // The exact case the issue measured: 22000 Hz is legal to set and produces no samples.
        var device = CreateDevice(currentMaximumRateHz: TwoChannelCapHz);
        device.SampleRateHz = BoardCeilingHz;

        device.StartStreaming();

        Assert.Equal(TwoChannelCapHz, device.SampleRateHz);
    }

    [Fact]
    public void StartStreaming_WithNothingEnabled_LeavesTheRateAlone()
    {
        // A cap of 0 is "no analog input is enabled", not "stream at 0 Hz". Driving the rate to
        // the cap here would reject every rate; the rate is stale, not invalid.
        var device = CreateDevice(currentMaximumRateHz: 0);
        device.SampleRateHz = 10000;

        device.StartStreaming();

        Assert.Equal(10000, device.SampleRateHz);
    }

    [Fact]
    public void StartStreaming_DeviceStatedNoCap_LeavesTheRateAlone()
    {
        // A device that has said nothing about how its channel set affects the rate reports the
        // board ceiling, so a rate under that ceiling must still go out unchanged.
        var device = CreateDevice(currentMaximumRateHz: null);
        device.SampleRateHz = 10000;

        device.StartStreaming();

        Assert.Equal(10000, device.SampleRateHz);
    }

    [Fact]
    public void StartStreaming_AlreadyStreaming_DoesNotTouchTheRate()
    {
        var device = CreateDevice(currentMaximumRateHz: TwoChannelCapHz);
        device.SampleRateHz = 1000;
        device.StartStreaming();
        device.SentMessages.Clear();

        // The cap dropped under the live rate, but a restart is not a session boundary and the
        // early return must stay an early return.
        device.UpdateMetadata(metadata => metadata.WithCapabilityDocument(BenchDocument(500)));
        device.StartStreaming();

        Assert.Equal(1000, device.SampleRateHz);
        Assert.Empty(device.SentMessages);
    }

    #endregion

    #region The rejection message quotes the limit that applies

    [Fact]
    public void SampleRateHz_AboveTheCeiling_NamesTheCeilingAndTheChannelSetCap()
    {
        var device = CreateDevice(currentMaximumRateHz: 5713);

        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => device.SampleRateHz = BoardCeilingHz + 1);

        Assert.Contains("at most 22000 Hz", exception.Message);
        Assert.Contains("5713 Hz", exception.Message);
    }

    [Fact]
    public void SampleRateHz_BelowOne_NamesOnlyTheLowerBound()
    {
        // The issue's exact complaint: "SampleRateHz = 0" reported
        // "must be between 1 and 22000 Hz (the device's maximum sampling rate)" while the live
        // cap was 5713 — a ceiling the value never approached, described as the limit a stream
        // is held to.
        var device = CreateDevice(currentMaximumRateHz: 5713);

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => device.SampleRateHz = 0);

        Assert.Contains("at least 1 Hz", exception.Message);
        Assert.DoesNotContain("22000", exception.Message);
        Assert.DoesNotContain("5713", exception.Message);
    }

    #endregion

    #region StartStreamingAsync reads the device's verdict on the start

    [Fact]
    public async Task StartStreamingAsync_RefusedStart_ReadsTheErrorQueueAndThrows()
    {
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.QueuedErrors.Add("-222,\"Data out of range\"");
        device.SampleRateHz = 1000;

        var exception = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => device.StartStreamingAsync());

        Assert.Equal(-222, exception.ErrorCode);
        Assert.Equal(new[] { "-222,\"Data out of range\"" }, exception.RawDeviceResponse);
        Assert.Contains("StartStreamData", exception.Command);

        // The queue was read, so the entry is no longer on the device to break the next connect
        // (#898) — and the session is not left claiming to stream.
        Assert.Equal(1, device.ErrorQueueReads);
        Assert.False(device.IsStreaming);
    }

    [Fact]
    public async Task StartStreamingAsync_DeviceSendsAFrame_NeverReadsTheErrorQueue()
    {
        // The queue read is a text exchange, which takes the protobuf consumer off the wire. A
        // stream that is delivering must never pay for it.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.QueuedErrors.Add("-222,\"Data out of range\"");
        device.SampleRateHz = 1000;
        device.SendFrameOnStart = true;

        await device.StartStreamingAsync();

        Assert.True(device.IsStreaming);
        Assert.Equal(0, device.ErrorQueueReads);
    }

    [Fact]
    public async Task StartStreamingAsync_RereadsTheCapabilityDocumentBeforeApplyingTheCap()
    {
        // The device computes its cap for the set enabled when the document was read, so the
        // figure from connect time describes a channel set that is no longer there.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.SampleRateHz = 10000;
        device.CapabilityDocumentOnRead = BenchDocument(TwoChannelCapHz);
        device.SendFrameOnStart = true;

        await device.StartStreamingAsync();

        Assert.Equal(1, device.CapabilityDocumentReads);
        Assert.Equal(TwoChannelCapHz, device.SampleRateHz);
    }

    [Fact]
    public async Task StartStreamingAsync_ChannelSetUnchanged_DoesNotPayForASecondCapabilityRead()
    {
        // A text exchange costs about a second on the bench device. The cap only falls as analog
        // inputs are enabled, so with none that was not enabled at the read it cannot be below the
        // known one, and there is nothing to learn by asking again.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.CapabilityDocumentOnRead = BenchDocument(TwoChannelCapHz);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 0, 1);

        await device.StartStreamingAsync();
        await device.StopStreamingAsync();
        await device.StartStreamingAsync();

        Assert.Equal(1, device.CapabilityDocumentReads);
    }

    [Fact]
    public async Task StartStreamingAsync_ChannelSetGrew_ReadsTheCapabilityDocumentAgain()
    {
        // The one direction that matters: more analog inputs means a lower cap, so the figure in
        // hand can now be too high — which is what produces a stream that sends nothing.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.CapabilityDocumentOnRead = BenchDocument(TwoChannelCapHz);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 0, 1);
        device.SampleRateHz = 10000;

        await device.StartStreamingAsync();
        Assert.Equal(TwoChannelCapHz, device.SampleRateHz);

        await device.StopStreamingAsync();
        EnableAnalog(device, 2);
        device.CapabilityDocumentOnRead = BenchDocument(3518);
        await device.StartStreamingAsync();

        Assert.Equal(2, device.CapabilityDocumentReads);
        Assert.Equal(3518, device.SampleRateHz);
    }

    [Theory]
    [InlineData(new[] { 4 }, new[] { 0 })]
    [InlineData(new[] { 4, 8, 10, 12, 14 }, new[] { 0 })]
    public async Task StartStreamingAsync_OtherInputsEnabledInsteadWithoutGrowingInNumber_ReadsTheCapabilityDocumentAgain(
        int[] dedicatedInputs, int[] sharedInputs)
    {
        // On an NQ1, AI4, 8, 10, 12 and 14 have a converter of their own and the other inputs share
        // one. A shared input lowers the cap more, so one of them can have a lower cap than several
        // dedicated ones.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.CapabilityDocumentOnRead = BenchDocument(8634);
        device.SendFrameOnStart = true;
        EnableAnalog(device, dedicatedInputs);
        device.SampleRateHz = 10000;

        await device.StartStreamingAsync();
        Assert.Equal(8634, device.SampleRateHz);

        await device.StopStreamingAsync();
        DisableAnalog(device, dedicatedInputs);
        EnableAnalog(device, sharedInputs);
        device.CapabilityDocumentOnRead = BenchDocument(7746);
        await device.StartStreamingAsync();

        Assert.Equal(7746, device.SampleRateHz);
        Assert.Equal(2, device.CapabilityDocumentReads);
    }

    [Fact]
    public async Task StartStreamingAsync_InputsOnlyDisabledAndTheRateFits_DoesNotPayForASecondCapabilityRead()
    {
        // The known cap is at worst lower than it has to be, and it lowers nothing here.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.CapabilityDocumentOnRead = BenchDocument(TwoChannelCapHz);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 0, 1);

        await device.StartStreamingAsync();
        await device.StopStreamingAsync();
        DisableAnalog(device, 0);
        await device.StartStreamingAsync();

        Assert.Equal(1, device.CapabilityDocumentReads);
    }

    /// <summary>The stream ran at the rate for the inputs that had been on before.</summary>
    [Fact]
    public async Task StartStreamingAsync_InputsOnlyDisabledAndAHigherRateAskedFor_RunsAtThatRate()
    {
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.CapabilityDocumentOnRead = BenchDocument(3518);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 0, 1, 2);
        device.SampleRateHz = 3000;

        await device.StartStreamingAsync();
        await device.StopStreamingAsync();
        DisableAnalog(device, 1, 2);
        device.SampleRateHz = 5000;
        device.CapabilityDocumentOnRead = BenchDocument(7746);
        await device.StartStreamingAsync();

        Assert.Equal(5000, device.SampleRateHz);
        Assert.Equal(2, device.CapabilityDocumentReads);

        // The figure is for exactly these inputs now, so a rate above it teaches nothing new.
        await device.StopStreamingAsync();
        device.SampleRateHz = 10000;
        await device.StartStreamingAsync();

        Assert.Equal(7746, device.SampleRateHz);
        Assert.Equal(2, device.CapabilityDocumentReads);
    }

    [Fact]
    public async Task StartStreamingAsync_AllAnalogInputsDisabled_KeepsTheRateAskedFor()
    {
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.CapabilityDocumentOnRead = BenchDocument(TwoChannelCapHz);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 0, 1);

        await device.StartStreamingAsync();
        await device.StopStreamingAsync();
        DisableAnalog(device, 0, 1);
        device.SampleRateHz = 10000;

        // The device's answer when no analog input is on: no cap at all.
        device.CapabilityDocumentOnRead = BenchDocument(0);
        await device.StartStreamingAsync();
        await device.StopStreamingAsync();
        await device.StartStreamingAsync();

        Assert.Equal(10000, device.SampleRateHz);
        Assert.Equal(2, device.CapabilityDocumentReads);
    }

    [Fact]
    public async Task StartStreamingAsync_SdCardAddedToTheStream_ReadsTheCapabilityDocumentAgain()
    {
        // Writing the card as well as USB lowers the cap of the same channel set.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.CapabilityDocumentOnRead = BenchDocument(8788);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 4);
        device.SampleRateHz = 10000;

        await device.StartStreamingAsync();
        Assert.Equal(8788, device.SampleRateHz);

        await device.StopStreamingAsync();
        device.SendThroughCore(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
        device.CapabilityDocumentOnRead = BenchDocument(6061);
        await device.StartStreamingAsync();

        Assert.Equal(6061, device.SampleRateHz);
        Assert.Equal(2, device.CapabilityDocumentReads);

        // The same stream again has nothing to learn.
        await device.StopStreamingAsync();
        await device.StartStreamingAsync();
        Assert.Equal(2, device.CapabilityDocumentReads);
    }

    [Fact]
    public async Task StartStreamingAsync_SdCardAddedWhileTheReadWasOut_ReadsAgainBeforeThisStartSends()
    {
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.CapabilityDocumentOnRead = BenchDocument(8788);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 4);
        device.SampleRateHz = 10000;
        device.DuringCapabilityRead = () =>
        {
            if (device.CapabilityDocumentReads == 1)
            {
                device.SendThroughCore(ScpiMessageProducer.SetStreamInterface(StreamInterface.All));
            }
            else
            {
                device.CapabilityDocumentOnRead = BenchDocument(6061);
            }
        };

        await device.StartStreamingAsync();

        Assert.Equal(6061, device.SampleRateHz);
        Assert.Equal(2, device.CapabilityDocumentReads);
    }

    [Fact]
    public async Task StartStreamingAsync_AfterAnotherReadReplacedTheCap_ReadsTheCapabilityDocumentAgain()
    {
        // A read the start did not make (a reconnect's initialization, or a caller's own) can
        // replace the cap with one computed for fewer channels. The channel set the start last
        // read for has not grown, but the cap in hand no longer describes it, and trusting it
        // starts a stream the device refuses.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 0, 1, 2);
        device.CapabilityDocumentOnRead = BenchDocument(3518);
        await device.StartStreamingAsync();
        await device.StopStreamingAsync();

        // Someone else reads with a smaller set and gets a higher cap.
        device.CapabilityDocumentOnRead = BenchDocument(TwoChannelCapHz);
        await device.ReadCapabilityDocumentAsync();

        device.CapabilityDocumentOnRead = BenchDocument(3518);
        device.SampleRateHz = 10000;
        await device.StartStreamingAsync();

        Assert.Equal(3, device.CapabilityDocumentReads);
        Assert.Equal(3518, device.SampleRateHz);
    }

    [Fact]
    public async Task StartStreamingAsync_AfterAReadThatReturnedNothing_ReadsAgainOnTheNextStart()
    {
        // A malformed or incomplete reply leaves the previous document, computed for a smaller
        // channel set, in the metadata. That read must not vouch for it under the larger set, or
        // every later start skips the query even once the device can answer again.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 0, 1);
        device.CapabilityDocumentOnRead = BenchDocument(TwoChannelCapHz);
        await device.StartStreamingAsync();
        await device.StopStreamingAsync();

        EnableAnalog(device, 2);
        device.CapabilityDocumentOnRead = null; // the reply did not parse
        await device.StartStreamingAsync();
        await device.StopStreamingAsync();

        device.CapabilityDocumentOnRead = BenchDocument(3518);
        device.SampleRateHz = 10000;
        await device.StartStreamingAsync();

        Assert.Equal(3, device.CapabilityDocumentReads);
        Assert.Equal(3518, device.SampleRateHz);
    }

    [Fact]
    public async Task StartStreamingAsync_ChannelDisabledAndReenabledAroundTheRead_ReadsAgainOnTheNextStart()
    {
        // Three inputs, one disabled while the read is out (the device answers with the higher
        // two-input cap), then re-enabled before the next start. The count taken before the read
        // says three, so only noticing that the set moved during the read keeps that two-input
        // cap from being trusted for three.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 0, 1, 2);
        var third = device.Channels.First(c => c.Type == ChannelType.Analog && c.ChannelNumber == 2);
        device.CapabilityDocumentOnRead = BenchDocument(TwoChannelCapHz);
        device.DuringCapabilityRead = () =>
        {
            device.DuringCapabilityRead = null;
            device.DisableChannel(third);
        };
        await device.StartStreamingAsync();
        await device.StopStreamingAsync();
        device.EnableChannel(third);

        device.CapabilityDocumentOnRead = BenchDocument(3518);
        device.SampleRateHz = 10000;
        await device.StartStreamingAsync();

        // The first start reads twice (the set moved under its first read), the second once
        // (the set grew back past what the first start's settled read covered).
        Assert.Equal(3, device.CapabilityDocumentReads);
        Assert.Equal(3518, device.SampleRateHz);
    }

    [Fact]
    public async Task StartStreamingAsync_ChannelEnabledWhileTheReadWasOut_ReadsAgainBeforeThisStartSends()
    {
        // A third input enabled after the device computed its two-input cap: this start, not just
        // the next one, must ask again before it sends, or its own command goes out at a rate
        // the device refuses.
        var device = CreateTransportDevice(currentMaximumRateHz: null);
        device.SendFrameOnStart = true;
        EnableAnalog(device, 0, 1);
        device.CapabilityDocumentOnRead = BenchDocument(TwoChannelCapHz);
        device.DuringCapabilityRead = () =>
        {
            if (device.CapabilityDocumentReads == 1)
            {
                EnableAnalog(device, 2);
            }
            else
            {
                device.CapabilityDocumentOnRead = BenchDocument(3518);
            }
        };
        device.SampleRateHz = 10000;

        await device.StartStreamingAsync();

        Assert.Equal(2, device.CapabilityDocumentReads);
        Assert.Equal(3518, device.SampleRateHz);
    }

    #endregion

    #region Helpers

    private static void EnableAnalog(DaqifiStreamingDevice device, params int[] channelNumbers)
    {
        foreach (var channelNumber in channelNumbers)
        {
            device.EnableChannel(device.Channels.First(
                c => c.Type == ChannelType.Analog && c.ChannelNumber == channelNumber));
        }
    }

    private static void DisableAnalog(DaqifiStreamingDevice device, params int[] channelNumbers)
    {
        foreach (var channelNumber in channelNumbers)
        {
            device.DisableChannel(device.Channels.First(
                c => c.Type == ChannelType.Analog && c.ChannelNumber == channelNumber));
        }
    }

    /// <summary>
    /// A connected NQ1 with sixteen analog and sixteen digital channels populated, the board
    /// ceiling at 22000 Hz, and the capability document stating
    /// <paramref name="currentMaximumRateHz"/> as the cap for the enabled set.
    /// </summary>
    private static CapturingStreamingDevice CreateDevice(int? currentMaximumRateHz)
    {
        var device = new CapturingStreamingDevice("BenchNq1");
        PrepareDevice(device, currentMaximumRateHz);
        device.Connect();
        device.SentMessages.Clear();
        return device;
    }

    /// <summary>
    /// The same device over a transport, which is what lets the start confirmation run: without
    /// one there is no error queue to read.
    /// </summary>
    private static ConfirmingStreamingDevice CreateTransportDevice(int? currentMaximumRateHz)
    {
        var device = new ConfirmingStreamingDevice("BenchNq1", new SinkTransport());
        PrepareDevice(device, currentMaximumRateHz);
        device.Connect();
        device.SentMessages.Clear();
        return device;
    }

    private static void PrepareDevice(DaqifiStreamingDevice device, int? currentMaximumRateHz)
    {
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1) with { MaximumSampleRateHz = BoardCeilingHz },
            FirmwareVersion = "3.8.0"
        });
        device.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = 16,
            AnalogInRes = 65535,
            DigitalPortNum = 16
        });

        if (currentMaximumRateHz.HasValue)
        {
            device.UpdateMetadata(metadata => metadata.WithCapabilityDocument(BenchDocument(currentMaximumRateHz.Value)));
        }
    }

    /// <summary>
    /// The bench NQ1's capability document, reduced to what the cap is computed from: the
    /// device's own answer for the enabled set.
    /// </summary>
    private static CapabilityDocument BenchDocument(int currentMaximumRateHz)
    {
        var channels = new List<CapabilityChannel>();
        for (var id = 0; id < 16; id++)
        {
            channels.Add(new CapabilityChannel { Id = id, Kind = CapabilityChannelKind.AnalogInput });
        }

        return new CapabilityDocument
        {
            SchemaVersion = 2,
            Channels = channels,
            Streaming = new CapabilityStreaming
            {
                MinimumSampleRateHz = 1,
                MaximumSampleRateHz = BoardCeilingHz,
                CurrentMaximumSampleRateHz = currentMaximumRateHz,
                RateValidation = "error"
            }
        };
    }

    /// <summary>A device that records what was sent instead of writing to hardware.</summary>
    private class CapturingStreamingDevice : DaqifiStreamingDevice
    {
        public CapturingStreamingDevice(string name)
            : base(name)
        {
        }

        public CapturingStreamingDevice(string name, IStreamTransport transport)
            : base(name, transport)
        {
        }

        public List<IOutboundMessage<string>> SentMessages { get; } = new();

        /// <summary>Sends through the production path, which is where Core tracks a raw command.</summary>
        public void SendThroughCore<T>(IOutboundMessage<T> message) => base.Send(message);

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentMessages.Add(stringMessage);
            }
        }
    }

    /// <summary>
    /// Adds the two device exchanges the start confirmation depends on, scripted: the capability
    /// re-read and the error-queue read. Both are <c>virtual</c> on the device precisely so a
    /// stand-in can answer them.
    /// </summary>
    private sealed class ConfirmingStreamingDevice : CapturingStreamingDevice
    {
        public ConfirmingStreamingDevice(string name, IStreamTransport transport)
            : base(name, transport)
        {
        }

        /// <summary>What the scripted error queue holds. Handed over once and then empty.</summary>
        public List<string> QueuedErrors { get; } = new();

        public int ErrorQueueReads { get; private set; }

        public int CapabilityDocumentReads { get; private set; }

        /// <summary>Runs inside the scripted capability read, before it returns.</summary>
        public Action? DuringCapabilityRead { get; set; }

        /// <summary>The document the scripted capability read applies, if any.</summary>
        public CapabilityDocument? CapabilityDocumentOnRead { get; set; }

        /// <summary>
        /// Whether the device answers the start command with a stream frame, as a device that
        /// accepted the start does.
        /// </summary>
        public bool SendFrameOnStart { get; set; }

        private uint _deviceTicks;

        public override void Send<T>(IOutboundMessage<T> message)
        {
            base.Send(message);

            if (SendFrameOnStart
                && message is IOutboundMessage<string> stringMessage
                && stringMessage.Data.Contains("StartStreamData", StringComparison.Ordinal))
            {
                // A device whose clock has moved on since the last session, so its first frame is
                // not mistaken for one left over from it.
                OnStreamMessageReceived(new DaqifiOutMessage { MsgTimeStamp = _deviceTicks += 50_000_000 });
            }
        }

        public override Task<IReadOnlyList<string>> DrainErrorQueueAsync(
            int maxIterations = 256,
            CancellationToken cancellationToken = default)
        {
            ErrorQueueReads++;
            var popped = QueuedErrors.ToList();
            QueuedErrors.Clear();
            return Task.FromResult<IReadOnlyList<string>>(popped);
        }

        /// <summary>No other client uses this device.</summary>
        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken) =>
            Task.FromResult(DeviceStreamOwner.None);

        /// <summary>The stops these tests make are incidental, so the device confirms each one.</summary>
        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            setupAction();
            return Task.FromResult<IReadOnlyList<string>>(["0"]);
        }

        public override Task<CapabilityDocument?> ReadCapabilityDocumentAsync(
            CancellationToken cancellationToken = default)
        {
            CapabilityDocumentReads++;
            DuringCapabilityRead?.Invoke();

            if (CapabilityDocumentOnRead != null)
            {
                UpdateMetadata(metadata => metadata.WithCapabilityDocument(CapabilityDocumentOnRead));
            }

            return Task.FromResult(CapabilityDocumentOnRead);
        }
    }

    /// <summary>A transport over a stream nothing ever arrives on.</summary>
    private sealed class SinkTransport : IStreamTransport
    {
        public bool IsUsbConnection => false;

        private readonly NullSinkStream _stream = new();
        private bool _isConnected;
        private bool _disposed;

        public Stream Stream => _disposed
            ? throw new ObjectDisposedException(nameof(SinkTransport))
            : _stream;

        public bool IsConnected => _isConnected && !_disposed;

        public string ConnectionInfo => _isConnected ? "Sink: Connected" : "Sink: Disconnected";

        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(SinkTransport));
            }

            _isConnected = true;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _isConnected = false;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _isConnected = false;
            _disposed = true;
            _stream.Dispose();
        }
    }

    private sealed class NullSinkStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            // Nothing ever arrives; back off so the consumer's reader loop does not spin a core.
            Thread.Sleep(5);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
        }
    }

    #endregion
}
