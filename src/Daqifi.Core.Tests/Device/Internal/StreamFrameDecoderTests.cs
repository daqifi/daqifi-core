using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Export;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// Unit tests for <see cref="StreamFrameDecoder"/>, the streaming hot path extracted from
/// <see cref="DaqifiStreamingDevice"/> (#344).
/// </summary>
/// <remarks>
/// <para>
/// The end-to-end behavior of this pipeline is already pinned through the device by
/// <c>DaqifiStreamingDeviceDecodeTests</c>, and those tests are deliberately untouched — they are
/// the evidence that the extraction changed nothing. What these add is the part only a direct test
/// can see: the <b>order and multiplicity of the calls back into the host</b>. Through the device
/// those callbacks are invisible — a raw frame re-raised twice, or a discard counted after the
/// event rather than before, looks identical from the outside until a consumer trips over it.
/// </para>
/// </remarks>
public class StreamFrameDecoderTests
{
    private const uint TicksPerSecond = 1000;

    #region Raw-frame re-raise

    [Fact]
    public void FrameArrivingWhileNotStreaming_IsReRaisedOnce_AndNotDecoded()
    {
        var host = new FakeHost { IsStreaming = false };
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);

        decoder.ProcessFrame(AnalogFrame(1000, 1.5f));

        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Null(ai0.ActiveSample);
    }

    [Fact]
    public async Task LiveExport_OfTwoSessions_ConvertsEachWithTheUtcOffsetOfItsOwnStart()
    {
        // The clock of the host goes back an hour between the two sessions of one recording.
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var samples = Collect(ai0);
        var decoder = new StreamFrameDecoder(host);
        foreach (var firstTick in new uint[] { 1000, 60_000 })
        {
            decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1000);
            decoder.ProcessFrame(AnalogFrame(firstTick, 1f));
            decoder.ProcessFrame(AnalogFrame(firstTick + 1, 2f));
            await Task.Delay(20);
        }

        Assert.Equal(4, samples.Count);
        var secondStart = samples[2].Timestamp;
        int[] hours = [6, 6, 7, 7];
        Assert.Equal(
            samples.Zip(hours, (sample, h) => sample.Timestamp.AddHours(h).Ticks),
            await ExportAsync(samples, local => local.AddHours(local < secondStart ? 6 : 7)));

        // A recording that begins after the change, on a stream that began before it.
        var firstStart = samples[0].Timestamp;
        Assert.Equal(
            [samples[1].Timestamp.AddHours(6).Ticks],
            await ExportAsync([samples[1]], local => local.AddHours(local == firstStart ? 6 : 7)));

        async Task<List<long>> ExportAsync(List<IDataSample> recorded, Func<DateTime, DateTime> localToUtc)
        {
            var source = new LiveStreamSampleSource(
                Stream(recorded.Select(sample => new LiveSample(ai0, sample))), [ai0], "Nq1", "SN1")
            {
                LocalToUtc = localToUtc
            };

            var rows = new List<long>();
            await foreach (var row in source.StreamSamplesAsync())
            {
                rows.Add(row.TimestampTicks);
            }

            return rows;
        }

        static async IAsyncEnumerable<LiveSample> Stream(IEnumerable<LiveSample> live)
        {
            foreach (var sample in live)
            {
                await Task.Yield();
                yield return sample;
            }
        }
    }

    [Fact]
    public void DeliveredFrame_IsReRaisedExactlyOnce()
    {
        // The raw re-raise and the decode are two separate consumer paths off one frame. Re-raising
        // twice would double-count for every consumer that hand-demuxes the protobuf frame.
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 2.5f));

        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Equal(2.5, ai0.ActiveSample!.Value);
    }

    [Fact]
    public void SuppressedWarmupFrame_IsNotReRaised_AndYieldsNoSamples_DigitalIncluded()
    {
        // A short-analog leading frame is unusable to raw consumers (they read AnalogInData straight
        // off it), so it is withheld. Its digital payload is withheld too (#1093): decoding it alone
        // would start the session with a digital-only time point, and the same digital state
        // arrives one sample period later in the first full frame.
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var ai1 = host.AddAnalog(1, enabled: true);
        var di0 = host.AddDigital(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var frame = new DaqifiOutMessage { MsgTimeStamp = 1000, DigitalData = ByteString.CopyFrom(0x01) };
        frame.AnalogInDataFloat.Add(9f); // one value for two enabled analog channels
        decoder.ProcessFrame(frame);

        Assert.Equal(new[] { "discard" }, host.Calls); // no "raw"
        Assert.Null(ai0.ActiveSample);
        Assert.Null(ai1.ActiveSample);
        Assert.Null(di0.ActiveSample);
    }

    [Theory]
    [InlineData(250, 2, 2503)]
    [InlineData(1000, 4, 30016)]
    public void MixedStart_FirstFrameWithoutAnalog_IsCountedAndWithheld(int rate, int width, int fullFrames)
    {
        // Reconstruct #1175's Nq1 runs: DIO0 alone, then one sample per input per trigger.
        const uint clock = 42_000_000;
        uint period = clock / (uint)rate;
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        var analog = new List<List<IDataSample>>();
        for (var i = 0; i < width; i++)
        {
            analog.Add(Collect(host.AddAnalog(i, enabled: true)));
        }
        var digital = Collect(host.AddDigital(0, enabled: true));
        var decoder = new StreamFrameDecoder(host);
        var discards = new List<StreamFrameDiscardedEventArgs>();
        host.OnDiscard = discards.Add;
        decoder.BeginSession(clock, rate);

        var warmup = new DaqifiOutMessage { MsgTimeStamp = period, DigitalData = ByteString.CopyFrom(1, 0) };
        decoder.ProcessFrame(warmup);

        Assert.Equal(new[] { "discard" }, host.Calls);
        var discard = Assert.Single(discards);
        Assert.Equal(StreamFrameDiscardReason.PartialAnalogFrame, discard.Reason);
        Assert.Equal(period, discard.DeviceTimestamp);
        Assert.Equal(0, discard.AnalogValueCount);
        Assert.Equal(width, discard.EnabledAnalogChannelCount);
        Assert.Empty(digital);
        Assert.Empty(host.Decoded);

        var counts = new int[width];
        for (uint i = 1; i <= fullFrames; i++)
        {
            var frame = RawCountFrame((i + 1) * period, counts);
            frame.DigitalData = ByteString.CopyFrom(0, 0);
            decoder.ProcessFrame(frame);
        }

        Assert.Equal(1, decoder.DiscardedStreamFrameCount);
        Assert.Equal(fullFrames + 1, decoder.AdmittedStreamFrameCount);
        Assert.Equal(fullFrames, host.Decoded.Count);
        Assert.Equal(fullFrames, digital.Count);
        Assert.Equal(2 * period, digital[0].DeviceTimestamp);
        Assert.Equal(0, digital[0].Value);
        var times = digital.ConvertAll(sample => sample.DeviceTimestamp);
        Assert.All(analog, samples => Assert.Equal(times, samples.ConvertAll(sample => sample.DeviceTimestamp)));
        Assert.Null(host.LastGap);
    }

    [Theory]
    [InlineData(true, false)]  // Full first trigger, followed by a digital-only trigger.
    [InlineData(false, true)]  // Independent digital event, even before the first analog trigger.
    [InlineData(false, false)] // Only the first unmarked digital-only trigger is ambiguous.
    public void MixedStart_PreservesDigitalEventsAndSubsequentDigitalOnlyFrames(bool fullFirst, bool independent)
    {
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.AddAnalog(0, enabled: true);
        var digital = Collect(host.AddDigital(0, enabled: true));
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);

        var first = new DaqifiOutMessage { MsgTimeStamp = 100, DigitalData = ByteString.CopyFrom(1) };
        if (fullFirst)
        {
            first.AnalogInData.Add(150);
        }
        if (independent)
        {
            first.DigitalDataTs.Add(17);
        }
        decoder.ProcessFrame(first);
        decoder.ProcessFrame(new DaqifiOutMessage { MsgTimeStamp = 200, DigitalData = ByteString.CopyFrom(0) });
        var combined = RawCountFrame(300, 150);
        combined.DigitalData = ByteString.CopyFrom(1);
        decoder.ProcessFrame(combined);

        var expected = fullFirst || independent ? new uint[] { 100, 200, 300 } : new uint[] { 200, 300 };
        Assert.Equal(expected, digital.ConvertAll(sample => sample.DeviceTimestamp!.Value));
        Assert.Equal(expected, host.Decoded.ConvertAll(frame => frame.DeviceTimestamp));
        Assert.Equal(3 - expected.Length, decoder.DiscardedStreamFrameCount);
    }

    [Fact]
    public void StaleLeftoverFrame_IsNeitherReRaisedNorDecoded()
    {
        var host = new FakeHost { IsStreaming = false };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);

        // Seed the gate's counter reference with the trailing frame the device emits after the stop
        // command lands, then open a session whose first frame falls inside the leftover window.
        decoder.ProcessFrame(AnalogFrame(10_000, 1f));
        host.Calls.Clear();
        host.IsStreaming = true;
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(10_500, 99f));

        Assert.Equal(new[] { "discard" }, host.Calls);
        Assert.Null(ai0.ActiveSample);
        Assert.Equal(1, decoder.DiscardedStreamFrameCount);
    }

    #endregion

    #region Discard counting

    [Fact]
    public void DiscardIsCountedBeforeTheEventIsRaised()
    {
        // Documented guarantee on DiscardedStreamFrameCount: read inside a StreamFrameDiscarded
        // handler, the count already includes the frame being reported. The device raises the event,
        // so only a direct test can pin that the decoder increments first.
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        host.AddAnalog(1, enabled: true);
        StreamFrameDecoder? decoder = null;
        long countSeenByHandler = -1;
        host.OnDiscard = _ => countSeenByHandler = decoder!.DiscardedStreamFrameCount;

        decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var frame = new DaqifiOutMessage { MsgTimeStamp = 1000 };
        frame.AnalogInDataFloat.Add(9f);
        decoder.ProcessFrame(frame);

        Assert.Equal(1, countSeenByHandler);
    }

    [Fact]
    public void DiscardIsCountedEvenWhenTheHostRaisesNothing()
    {
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        host.AddAnalog(1, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var frame = new DaqifiOutMessage { MsgTimeStamp = 1000 };
        frame.AnalogInDataFloat.Add(9f);
        decoder.ProcessFrame(frame);

        Assert.Equal(1, decoder.DiscardedStreamFrameCount);
    }

    [Fact]
    public void DiscardEventCarriesTheCountsTheDecisionWasMadeOn()
    {
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        host.AddAnalog(1, enabled: true);
        host.AddAnalog(2, enabled: true);
        StreamFrameDiscardedEventArgs? reported = null;
        host.OnDiscard = e => reported = e;

        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var frame = new DaqifiOutMessage { MsgTimeStamp = 4242 };
        frame.AnalogInDataFloat.Add(1f);
        decoder.ProcessFrame(frame);

        Assert.NotNull(reported);
        Assert.Equal(StreamFrameDiscardReason.PartialAnalogFrame, reported!.Reason);
        Assert.Equal(4242u, reported.DeviceTimestamp);
        Assert.Equal(1, reported.AnalogValueCount);
        Assert.Equal(3, reported.EnabledAnalogChannelCount);
    }

    [Theory]
    // The masks and widths a bench Nq1 running firmware 3.7.2 actually emitted (#544). The channel
    // numbers are part of the observation, not filler: the enabled *mask* sets the width, not the
    // channel count, which is why {0,1,2} leads with 1 value and {0,1,10} with 2 despite both
    // being three channels. Before this test every discard-asserting test in the suite used a
    // one-value frame, which meant narrowing the guard to `analogValueCount == 1` passed the whole
    // suite while silently letting a wide capture's leading frame through (issue #351 again, at a
    // plausible-looking width).
    [InlineData(new[] { 0, 1, 2 }, 1)]
    [InlineData(new[] { 0, 1, 10 }, 2)]
    [InlineData(new[] { 0, 1, 2, 3, 4, 5, 6, 7 }, 2)]
    [InlineData(new[] { 8, 9, 10, 11, 12, 13, 14, 15 }, 5)]
    [InlineData(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, 7)]
    public void ShortLeadingFrame_IsDiscarded_AtEveryMaskTheFirmwareBreaksOn(
        int[] enabledChannelNumbers, int leadingValueCount)
    {
        var (host, channels) = MaskedAnalogHost(enabledChannelNumbers);

        StreamFrameDiscardedEventArgs? reported = null;
        host.OnDiscard = e => reported = e;

        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var frame = new DaqifiOutMessage { MsgTimeStamp = 1000 };
        for (var i = 0; i < leadingValueCount; i++)
        {
            frame.AnalogInDataFloat.Add(i + 1f);
        }
        decoder.ProcessFrame(frame);

        // Withheld from raw consumers too — they read AnalogInData straight off the frame, so a
        // 7-of-16 payload is exactly as unusable to them as a 1-of-3 one.
        Assert.Equal(new[] { "discard" }, host.Calls);
        Assert.Equal(1, decoder.DiscardedStreamFrameCount);

        Assert.NotNull(reported);
        Assert.Equal(StreamFrameDiscardReason.PartialAnalogFrame, reported!.Reason);
        Assert.Equal(leadingValueCount, reported.AnalogValueCount);
        Assert.Equal(enabledChannelNumbers.Length, reported.EnabledAnalogChannelCount);

        // No channel may take a sample from a short frame — not even the leading ones the payload
        // does cover, since the values are not guaranteed to belong to them.
        Assert.All(channels, channel => Assert.Null(channel.ActiveSample));
    }

    [Theory]
    // The bench counterpart to the theory above: on hardware the frame after the malformed one was
    // full width in every session, so the guard has to disarm and hand the whole payload over.
    // {8..15} is here because a mask that does not start at channel 0 is the only way to tell
    // "mapped in ascending channel-number order" apart from "mapped by array index" — under the
    // latter the first value would land on AI0, which is not even enabled.
    [InlineData(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, 7)]
    [InlineData(new[] { 8, 9, 10, 11, 12, 13, 14, 15 }, 5)]
    public void AfterAShortLeadingFrame_TheFirstFullWidthFrameLandsOnTheRightChannels(
        int[] enabledChannelNumbers, int leadingValueCount)
    {
        var (host, channels) = MaskedAnalogHost(enabledChannelNumbers);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var partial = new DaqifiOutMessage { MsgTimeStamp = 1000 };
        for (var i = 0; i < leadingValueCount; i++)
        {
            partial.AnalogInDataFloat.Add(99f);
        }
        decoder.ProcessFrame(partial);

        var full = new DaqifiOutMessage { MsgTimeStamp = 2000 };
        for (var i = 0; i < enabledChannelNumbers.Length; i++)
        {
            full.AnalogInDataFloat.Add(i * 0.5f);
        }
        decoder.ProcessFrame(full);

        Assert.Equal(new[] { "discard", "raw" }, host.Calls);
        Assert.Equal(1, decoder.DiscardedStreamFrameCount);

        // The rows list their channel numbers in ascending order, which is the order the device
        // streams values in, so the payload's i-th value belongs to the i-th listed channel.
        for (var i = 0; i < enabledChannelNumbers.Length; i++)
        {
            Assert.Equal(i * 0.5, channels[enabledChannelNumbers[i]].ActiveSample!.Value);
        }

        foreach (var channel in channels)
        {
            if (!channel.IsEnabled)
            {
                Assert.Null(channel.ActiveSample);
            }
        }
    }

    #endregion

    #region Decode-failure isolation

    [Fact]
    public void DecodeFailure_IsCountedAndReported_AndTheFrameStillReachedRawConsumers()
    {
        // Best-effort per frame (#378): a throwing decode must not tear down the stream, and the
        // raw re-raise has already happened by then — the ordering is what keeps a bad decode from
        // starving the other consumer path.
        var host = new FakeHost { IsStreaming = true };
        var channel = host.AddAnalog(0, enabled: true);
        var thrower = AttachThrowingSubscriber(channel);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));

        Assert.Equal(new[] { "raw", "decode-failure" }, host.Calls);
        Assert.Equal(1, decoder.DecodeFailureCount);
        Assert.Same(thrower.Error, host.LastDecodeFailure);
    }

    [Fact]
    public void DecodeFailure_DoesNotStopTheNextFrame()
    {
        var host = new FakeHost { IsStreaming = true };
        var channel = host.AddAnalog(0, enabled: true);
        var thrower = AttachThrowingSubscriber(channel);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        thrower.Error = null;
        decoder.ProcessFrame(AnalogFrame(2000, 7f));

        Assert.Equal(1, decoder.DecodeFailureCount);
        Assert.Equal(7.0, channel.ActiveSample!.Value);
    }

    #endregion

    #region Session reset

    [Fact]
    public void BeginSession_ResetsBothCounters()
    {
        var host = new FakeHost { IsStreaming = true };
        var channel = host.AddAnalog(0, enabled: true);
        host.AddAnalog(1, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var shortFrame = new DaqifiOutMessage { MsgTimeStamp = 1000 };
        shortFrame.AnalogInDataFloat.Add(1f);
        decoder.ProcessFrame(shortFrame);

        var thrower = AttachThrowingSubscriber(channel);
        decoder.ProcessFrame(FullAnalogFrame(2000, 1f, 2f));
        thrower.Error = null;

        Assert.Equal(1, decoder.DiscardedStreamFrameCount);
        Assert.Equal(1, decoder.DecodeFailureCount);

        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        Assert.Equal(0, decoder.DiscardedStreamFrameCount);
        Assert.Equal(0, decoder.DecodeFailureCount);
    }

    [Fact]
    public void BeginSession_LeavesTheWarmupGuardDisarmedForADigitalOnlyStart()
    {
        // No analog channel is enabled at session start, so a short analog frame arriving later
        // (analog enabled mid-stream) must not be mistaken for the firmware's warmup frame.
        var host = new FakeHost { IsStreaming = true };
        var decoder = new StreamFrameDecoder(host);
        host.AddDigital(0, enabled: true);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var ai0 = host.AddAnalog(0, enabled: true);
        host.AddAnalog(1, enabled: true);

        var frame = new DaqifiOutMessage { MsgTimeStamp = 1000 };
        frame.AnalogInDataFloat.Add(3f);
        decoder.ProcessFrame(frame);

        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Equal(0, decoder.DiscardedStreamFrameCount);
        Assert.Equal(3.0, ai0.ActiveSample!.Value);
    }

    [Fact]
    public void WarmupSuppression_IsBounded()
    {
        // A genuinely short stream must never be withheld forever: after the cap the frames flow.
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        var ai1 = host.AddAnalog(1, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        for (uint ts = 1000; ts <= 10_000; ts += 1000)
        {
            var frame = new DaqifiOutMessage { MsgTimeStamp = ts };
            frame.AnalogInDataFloat.Add(1f);
            decoder.ProcessFrame(frame);
        }

        Assert.Equal(5, decoder.DiscardedStreamFrameCount);
        Assert.Null(ai1.ActiveSample); // still only one value per frame
    }

    #endregion

    // #1186. Two USB reader holds produced valid protobuf with what looks like another
    // packet header halfway through the packed ADC values. These are the parser inputs.
    [Theory]
    [InlineData("1808A4D3E5D40D1210001808F4BB97D60D1210001600000000", 3_667_487_140u, 1_835_200_250)]
    [InlineData("1808AFB0D28A0E121000180897CBE58B0E1210001800000000", 3_780_417_583u, -1_891_414_732)]
    public void CorruptAnalog_CapturedNyquistFrameNeverReachesEitherConsumer_AndTheNextGoodFrameRecovers(
        string packet, uint timestamp, int impossibleCount)
    {
        using var bytes = new MemoryStream(Convert.FromHexString(packet));
        var damaged = DaqifiOutMessage.Parser.ParseDelimitedFrom(bytes);
        Assert.Equal(timestamp, damaged.MsgTimeStamp);
        Assert.Equal(12, damaged.AnalogInData.Count);
        Assert.Equal(impossibleCount, damaged.AnalogInData[3]);

        var (host, channels) = MaskedAnalogHost(Enumerable.Range(0, 16).ToArray());
        host.UpdateMetadata(m => m.WithStatus(new DaqifiOutMessage { DevicePn = "Nq1", AnalogInRes = 4096 }));
        host.HasStreamFrameDecodedSubscribers = true;
        StreamFrameDiscardedEventArgs? discarded = null;
        host.OnDiscard = e => discarded = e;
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(10_000_000, 3518);
        var protocol = new ProtobufProtocolHandler(streamMessageHandler: decoder.ProcessFrame);

        const uint period = 2842;
        for (uint i = 12; i > 0; i--)
        {
            protocol.Handle(RawCountFrame(damaged.MsgTimeStamp - i * period, new int[16]));
        }
        var before = channels[0].ActiveSample!;
        host.Calls.Clear();
        host.Decoded.Clear();

        protocol.Handle(damaged);

        Assert.Equal(new[] { "discard" }, host.Calls);
        Assert.Empty(host.Decoded);
        Assert.Equal(1, decoder.DiscardedStreamFrameCount);
        Assert.NotNull(discarded);
        Assert.Equal(StreamFrameDiscardReason.InvalidAnalogData, discarded.Reason);
        Assert.Equal(damaged.MsgTimeStamp, discarded.DeviceTimestamp);
        Assert.Equal(12, discarded.AnalogValueCount);
        Assert.Equal(16, discarded.EnabledAnalogChannelCount);
        Assert.All(channels, c => Assert.Equal(before.DeviceTimestamp, c.ActiveSample!.DeviceTimestamp));

        var next = damaged.MsgTimeStamp + 824_428;
        protocol.Handle(RawCountFrame(next, Enumerable.Repeat(12, 16).ToArray()));

        Assert.Equal(next, host.LastGap!.DeviceTimestamp);
        Assert.Equal((period + 824_428) / 10_000_000.0, host.LastGap.SecondsSincePreviousMessage, 7);
        var decoded = Assert.Single(host.Decoded);
        Assert.Equal(next, decoded.DeviceTimestamp);
        Assert.Equal(16, decoded.Samples.Count);
        Assert.Equal(period + 824_428, (decoded.Timestamp - before.Timestamp).Ticks);
        Assert.All(channels, c => Assert.Equal(12, c.ActiveSample!.RawValue));
    }

    [Fact]
    public void MaskedShortFrame_PutsEachValueOnItsOwnChannel()
    {
        // Firmware 3.10.0 says which enabled channels a short frame holds (#1255). Bit j is the
        // j-th enabled channel, so 0b110 of AI0, AI5 and AI7 is AI5 and AI7.
        var (host, channels) = MaskedAnalogHost([0, 5, 7]);
        host.HasStreamFrameDecodedSubscribers = true;
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 100);
        decoder.ProcessFrame(RawCountFrame(1000, 100, 200, 300));
        host.Calls.Clear();

        var frame = RawCountFrame(1010, 201, 301);
        frame.AnalogInDataMask = 0b110;
        decoder.ProcessFrame(frame);

        Assert.Equal(new[] { "raw", "decoded" }, host.Calls);
        Assert.Equal(100, channels[0].ActiveSample!.RawValue);
        Assert.Equal(201, channels[5].ActiveSample!.RawValue);
        Assert.Equal(301, channels[7].ActiveSample!.RawValue);
        Assert.Equal(2, host.Decoded[^1].Samples.Count);
    }

    [Theory]
    [InlineData(0b111u)]  // three channels named, two values held
    [InlineData(0b010u)]  // one channel named, two values held
    [InlineData(0b1010u)] // names a fourth enabled channel; there are three
    public void MaskThatDisagreesWithTheFrame_AssignsNoAnalog_AndKeepsTheDigitalPort(uint mask)
    {
        var (host, channels) = MaskedAnalogHost([0, 5, 7]);
        var di1 = host.AddDigital(1, enabled: true);
        StreamFrameDiscardedEventArgs? discarded = null;
        host.OnDiscard = e => discarded = e;
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 100);
        decoder.ProcessFrame(RawCountFrame(1000, 100, 200, 300));

        var frame = RawCountFrame(1010, 201, 301);
        frame.AnalogInDataMask = mask;
        frame.DigitalData = ByteString.CopyFrom(0x02, 0x00);
        decoder.ProcessFrame(frame);

        Assert.Equal(StreamFrameDiscardReason.InvalidAnalogData, discarded!.Reason);
        Assert.Equal(2, discarded.AnalogValueCount);
        Assert.Equal(3, discarded.EnabledAnalogChannelCount);
        Assert.Equal(100, channels[0].ActiveSample!.RawValue);
        Assert.Equal(200, channels[5].ActiveSample!.RawValue);
        Assert.Equal(300, channels[7].ActiveSample!.RawValue);
        Assert.Equal(1.0, di1.ActiveSample!.Value);
        Assert.Equal(2, frame.AnalogInData.Count); // the caller's frame is not edited
    }

    [Fact]
    public void MaskedShortFrame_AtTheStartOfASession_IsStillWithheld()
    {
        // The mask makes the values safe to assign, but a consumer that takes its layout from the
        // first frame would still lose the channel that is missing from it (#425).
        var (host, channels) = MaskedAnalogHost([0, 5, 7]);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 100);

        var frame = RawCountFrame(1000, 201, 301);
        frame.AnalogInDataMask = 0b110;
        decoder.ProcessFrame(frame);

        Assert.Equal(new[] { "discard" }, host.Calls);
        Assert.All(channels, channel => Assert.Null(channel.ActiveSample));
    }

    [Fact]
    public void CorruptAnalog_ZeroTimestampFragmentFromTheSameCaptureIsNotAStreamFrame()
    {
        using var bytes = new MemoryStream(Convert.FromHexString("08B08F98C50D121000"));
        var fragment = DaqifiOutMessage.Parser.ParseDelimitedFrom(bytes);
        Assert.Equal(0u, fragment.MsgTimeStamp);
        Assert.Single(fragment.AnalogInData);
        Assert.Equal(ProtobufMessageType.Unknown, ProtobufProtocolHandler.DetectMessageType(fragment));
    }

    [Theory]
    [InlineData(DeviceType.Nyquist1, 0, 4095, -88671)]
    [InlineData(DeviceType.Nyquist1, 0, 4095, 4096)]
    [InlineData(DeviceType.Nyquist3, -131072, 262143, -131073)]
    [InlineData(DeviceType.Nyquist3, -88671, 131071, 262144)]
    [InlineData(DeviceType.Nyquist2, -8388608, 16777215, int.MinValue)]
    [InlineData(DeviceType.Unknown, -8388608, 16777215, int.MaxValue)]
    public void CorruptAnalog_UsesTheWireCodeSpaceBeforeAnyScaling(
        DeviceType board, int minimum, int maximum, int invalid)
    {
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(m => m with { DeviceType = board });
        var ai = host.AddAnalog(7, enabled: true);
        ai.Scaling = new ChannelScaling(gain: 10000, unit: "PSI");
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 1);
        decoder.ProcessFrame(RawCountFrame(1000, minimum));
        Assert.Equal(minimum, ai.ActiveSample!.RawValue);
        decoder.ProcessFrame(RawCountFrame(2000, maximum));
        var before = ai.ActiveSample!;
        Assert.Equal(maximum, before.RawValue);
        Assert.Equal(ai.GetScaledValue(maximum) * 10000, before.ScaledValue);

        decoder.ProcessFrame(RawCountFrame(3000, invalid));

        Assert.Equal(1, decoder.DiscardedStreamFrameCount);
        Assert.Same(before, ai.ActiveSample);
        decoder.ProcessFrame(AnalogFrame(4000, -1.25f));
        Assert.Equal(-1.25, ai.ActiveSample!.Value);
    }

    [Fact]
    public void CorruptAnalog_WithholdsWholeListButKeepsDigitalDataWithoutMutatingTheInput()
    {
        var (host, channels) = MaskedAnalogHost(Enumerable.Range(0, 16).ToArray());
        host.UpdateMetadata(m => m with { DeviceType = DeviceType.Nyquist1 });
        host.HasStreamFrameDecodedSubscribers = true;
        var digital = host.AddDigital(1, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 1);
        decoder.ProcessFrame(RawCountFrame(1000, new int[16]));
        host.Decoded.Clear();
        host.Calls.Clear();

        // The 14-of-16 shape of the first report. At 5 V / 4096 the inferred count
        // -88671 would put -108.240966796875 V on AI10. That is a plausible AD7609
        // count but not one that the Nyquist 1's MC12b can produce.
        var frame = RawCountFrame(2000, 0, 11, 0, 0, 0, 0, 8, 0, 0, 8, -88671, 9, 8, 0);
        frame.AnalogInDataTs.Add(42);
        frame.DigitalData = ByteString.CopyFrom(2);
        frame.DigitalDataTs.Add(17);
        var original = frame.Clone();
        decoder.ProcessFrame(frame);

        Assert.Equal(new[] { "discard", "raw", "decoded" }, host.Calls);
        Assert.Equal(original, frame);
        var raw = host.LastRaw!;
        Assert.Empty(raw.AnalogInData);
        Assert.Empty(raw.AnalogInDataTs);
        Assert.Equal(frame.MsgTimeStamp, raw.MsgTimeStamp);
        Assert.Equal(frame.DigitalData, raw.DigitalData);
        Assert.Equal(frame.DigitalDataTs, raw.DigitalDataTs);
        Assert.All(channels, c => Assert.Equal(1000u, c.ActiveSample!.DeviceTimestamp));
        var only = Assert.Single(Assert.Single(host.Decoded).Samples);
        Assert.Same(digital, only.Channel);
        Assert.Equal(1.0, only.Sample.Value);
        Assert.Equal(2000u, only.Sample.DeviceTimestamp);
    }

    [Fact]
    public void CorruptAnalog_ShortLeadingFrameStillWithholdsDigitalDuringWarmup()
    {
        // #1093 takes precedence while waiting for a full-width analog frame.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.AddAnalog(0, enabled: true);
        host.AddAnalog(1, enabled: true);
        var digital = host.AddDigital(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 1);
        var frame = RawCountFrame(1000, int.MaxValue);
        frame.DigitalData = ByteString.CopyFrom(1);

        decoder.ProcessFrame(frame);

        Assert.Equal(new[] { "discard" }, host.Calls);
        Assert.Null(digital.ActiveSample);
        Assert.Equal(1, decoder.DiscardedStreamFrameCount);
    }

    [Fact]
    public void CorruptAnalog_RestartFromTheDiscardHandlerDoesNotLeakDigitalDataToTheNextRun()
    {
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.AddAnalog(0, enabled: true);
        var digital = host.AddDigital(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 1);
        host.OnDiscard = _ => decoder.BeginSession(TicksPerSecond, 1);
        var frame = RawCountFrame(1000, int.MaxValue);
        frame.DigitalData = ByteString.CopyFrom(1);

        decoder.ProcessFrame(frame);

        Assert.Equal(new[] { "discard" }, host.Calls);
        Assert.Null(digital.ActiveSample);
        Assert.Equal(0, decoder.DiscardedStreamFrameCount);
    }

    [Fact]
    public void CorruptAnalog_StillAcceptsShortRawFramesAndChannelMaskChanges()
    {
        var (host, channels) = MaskedAnalogHost([0, 3, 10]);
        host.UpdateMetadata(m => m with { DeviceType = DeviceType.Nyquist1 });
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 1);
        decoder.ProcessFrame(RawCountFrame(1000, 1, 2, 3));
        decoder.ProcessFrame(RawCountFrame(2000, 4, 5));
        Assert.Equal(4, channels[0].ActiveSample!.RawValue);
        Assert.Equal(5, channels[3].ActiveSample!.RawValue);
        Assert.Equal(3, channels[10].ActiveSample!.RawValue);

        channels[3].IsEnabled = false;
        decoder.ProcessFrame(RawCountFrame(3000, 6, 7));
        Assert.Equal(7, channels[10].ActiveSample!.RawValue);
        Assert.Equal(0, decoder.DiscardedStreamFrameCount);
    }

    #region Gap detection

    [Fact]
    public void GapDetected_IsRaisedThroughTheHost_OnADeviceClockJump()
    {
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        for (uint ts = 1000; ts <= 11_000; ts += 1000)
        {
            decoder.ProcessFrame(AnalogFrame(ts, 1f));
        }
        Assert.Null(host.LastGap);

        decoder.ProcessFrame(AnalogFrame(16_000, 1f));

        Assert.NotNull(host.LastGap);
        Assert.Equal(16_000u, host.LastGap!.DeviceTimestamp);
    }

    [Theory]
    [InlineData(15.0)]
    [InlineData(70.0)]
    public void GapDetected_IsRaised_ForARealGapAcrossTheCounterWrap_At42MHz(double gapSeconds)
    {
        // Issue #1090: at 42 MHz the counter wraps every 102.26 s. A real stall across the wrap
        // used to read as a step back of a period minus the stall, so no gap was raised and every
        // later sample was stamped a full period early. 70 s is more than half a period, so that
        // case also proves that the decoder gives the processor the host clock.
        const uint ticksPerMillisecond = 42_000;
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var clock = new FakeTimeProvider();
        var decoder = new StreamFrameDecoder(host, clock);
        decoder.BeginSession(42_000_000, streamingFrequencyHz: 1000);

        var ts = uint.MaxValue - 20 * ticksPerMillisecond;
        for (var i = 0; i < 10; i++)
        {
            ts += ticksPerMillisecond;
            clock.Advance(TimeSpan.FromMilliseconds(1));
            decoder.ProcessFrame(AnalogFrame(ts, 1f));
        }
        Assert.Null(host.LastGap);
        var beforeGap = ai0.ActiveSample!.Timestamp;

        ts = unchecked(ts + (uint)(gapSeconds * 1000) * ticksPerMillisecond);
        clock.Advance(TimeSpan.FromSeconds(gapSeconds));
        decoder.ProcessFrame(AnalogFrame(ts, 1f));

        Assert.True(ts < 20 * ticksPerMillisecond + (uint)(gapSeconds * 1000) * ticksPerMillisecond,
            "The gap must cross the counter wrap.");
        Assert.NotNull(host.LastGap);
        Assert.Equal(ts, host.LastGap!.DeviceTimestamp);
        Assert.InRange(host.LastGap.SecondsSincePreviousMessage, gapSeconds - 0.001, gapSeconds + 0.001);
        Assert.InRange(
            (ai0.ActiveSample!.Timestamp - beforeGap).TotalSeconds, gapSeconds - 0.001, gapSeconds + 0.001);
    }

    [Theory]
    [InlineData(300.0, 0, true)]
    [InlineData(300.0, 50, true)]            // buffered frames from before the gap arrive first
    [InlineData(CounterPeriod42MHz + 0.01, 0, false)]  // the counter moved by one usual step
    [InlineData(CounterPeriod42MHz + 0.01, 50, false)]
    public void GapDetected_PauseLongerThanTheCounterPeriod_IsRaisedOnce(double gapSeconds, int buffered, bool isInTheCounter)
    {
        const uint step = 420_000;
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var clock = new FakeTimeProvider();
        var decoder = new StreamFrameDecoder(host, clock);
        decoder.BeginSession(42_000_000, streamingFrequencyHz: 100);
        uint counter = 1_000_000;
        var gaps = new List<TimestampGapEventArgs>();
        host.OnGap = () => gaps.Add(host.LastGap!);
        void Next(double hostSeconds, double deviceSeconds)
        {
            clock.Advance(TimeSpan.FromSeconds(hostSeconds));
            counter = unchecked(counter + (uint)(ulong)Math.Round(deviceSeconds * 42_000_000));
            decoder.ProcessFrame(AnalogFrame(counter, 1f));
        }

        for (var i = 0; i < 100; i++) Next(0.01, 0.01);
        var before = ai0.ActiveSample!.Timestamp;
        for (var i = 0; i < buffered; i++) Next(i == 0 ? gapSeconds + buffered * 0.01 : 0, 0.01);
        Next(buffered == 0 ? gapSeconds : 0, gapSeconds);
        var afterGap = counter;
        for (var i = 0; i < 400; i++) Next(0.01, 0.01);

        var gap = Assert.Single(gaps);
        Assert.Equal(isInTheCounter, gap.DeviceTimestamp == afterGap);
        Assert.Equal(isInTheCounter ? gapSeconds % CounterPeriod42MHz : gapSeconds, gap.SecondsSincePreviousMessage, 3);
        // In the second case, at the frame at which the time moves.
        Assert.InRange((counter - gap.DeviceTimestamp) / (double)step, isInTheCounter ? 400 : 1, 400);
        Assert.Equal(gapSeconds + buffered * 0.01 + 4, (ai0.ActiveSample!.Timestamp - before).TotalSeconds, 3);

        // The next gap is one of its own.
        Next(1, 1);
        Assert.Equal(2, gaps.Count);
    }

    [Theory]
    [InlineData(300.0, 3, true)]
    [InlineData(300.0, 50, true)]
    [InlineData(300.0, null, true)]     // the loss is at the frame at which the time moves
    [InlineData(CounterPeriod42MHz + 0.01, 3, false)]
    [InlineData(CounterPeriod42MHz + 0.01, 50, false)]
    [InlineData(CounterPeriod42MHz + 0.01, null, false)]
    public void GapDetected_FramesLostSoonAfterALongPause_AreAGapOfTheirOwn(double pauseSeconds, int? lossAt, bool isInTheCounter)
    {
        // Without a loss, the time moves at the hundredth frame after the pause.
        const int correctionAt = 100;
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var clock = new FakeTimeProvider();
        var decoder = new StreamFrameDecoder(host, clock);
        decoder.BeginSession(42_000_000, streamingFrequencyHz: 100);
        uint counter = 1_000_000;
        var gaps = new List<double>();
        host.OnGap = () => gaps.Add(Math.Round(host.LastGap!.SecondsSincePreviousMessage, 3));
        var jump = 0;
        void Next(double seconds)
        {
            clock.Advance(TimeSpan.FromSeconds(seconds));
            counter = unchecked(counter + (uint)(ulong)Math.Round(seconds * 42_000_000));
            decoder.ProcessFrame(AnalogFrame(counter, 1f));
        }

        for (var i = 0; i < 100; i++) Next(0.01);
        var before = ai0.ActiveSample!.Timestamp;
        Next(pauseSeconds);
        // A loss of 50 ms brings the correction forward by four frames.
        var loss = lossAt ?? correctionAt - 4;
        for (var i = 1; i <= 400; i++)
        {
            var last = ai0.ActiveSample!.Timestamp;
            Next(i == loss ? 0.05 : 0.01);
            if ((ai0.ActiveSample!.Timestamp - last).TotalSeconds > 1) jump = i;
        }

        var counted = Math.Round(pauseSeconds % CounterPeriod42MHz, 3);
        var whole = Math.Round(pauseSeconds, 3);
        Assert.Equal(lossAt is null, jump == loss);
        Assert.Equal(
            isInTheCounter ? [counted, 0.05] : lossAt is null ? [Math.Round(pauseSeconds + 0.04, 3)] : [0.05, whole], gaps);
        Assert.Equal(pauseSeconds + 4.04, (ai0.ActiveSample!.Timestamp - before).TotalSeconds, 3);
    }

    private const double CounterPeriod42MHz = 4_294_967_296.0 / 42_000_000;

    [Theory]
    [InlineData(4_014_321_321u, "1808D3FA0E1210001600000000100000100000000000001808")] // captured on USB
    [InlineData(3_661_123_120u, "18089DD20D12100018000000001000000E0000000000001808")] // original #1187, reconstructed
    public void WireFrame_MissingTwoCounterBytes_DoesNotInsertAnExtraCounterPeriod(uint before, string hex)
    {
        // #1187: the reader stalls, then receives a burst. The torn frame's declared length
        // covers the first two bytes of the next frame. Google.Protobuf accepts its full row
        // of 16 valid readings and quietly treats the extra varint as an unknown field.
        const uint period = 11_940;
        var (host, channels) = MaskedAnalogHost(Enumerable.Range(0, 16).ToArray());
        var clock = new FakeTimeProvider();
        var decoder = new StreamFrameDecoder(host, clock);
        decoder.BeginSession(42_000_000, streamingFrequencyHz: 3518);
        var samples = Collect(channels[0]);
        int[] row = new int[16];
        decoder.ProcessFrame(RawCountFrame(before - period, row));
        decoder.ProcessFrame(RawCountFrame(before, row));
        clock.Advance(TimeSpan.FromSeconds(20));

        var torn = Convert.FromHexString(hex);
        var after = before + 84 * period;
        using var burst = new MemoryStream();
        burst.Write(torn.AsSpan(0, torn.Length - 2));
        RawCountFrame(after, row).WriteDelimitedTo(burst);
        RawCountFrame(after + period, row).WriteDelimitedTo(burst);
        var data = burst.ToArray();
        Assert.Equal(torn, data[..torn.Length]);
        var parser = new DeviceWireParser();
        var frames = parser.ParseMessages(data, out var consumed);
        foreach (var parsed in frames)
        {
            if (parsed.Data.Frame is { } good)
            {
                decoder.ProcessFrame(good);
            }
        }

        Assert.Equal(data.Length, consumed);
        Assert.Equal(new uint?[] { before - period, before, after, after + period }, samples.Select(s => s.DeviceTimestamp));
        Assert.Equal(after, host.LastGap!.DeviceTimestamp);
        Assert.Equal(84 * period / 42_000_000d, host.LastGap.SecondsSincePreviousMessage, 7);
        Assert.InRange((samples[^1].Timestamp - samples[1].Timestamp).TotalSeconds, 0.02416, 0.02417);
    }

    [Theory]
    [InlineData(1, 15, 0)] // a real wrap delivered in one burst
    [InlineData(1000, 15, 15)]
    [InlineData(1, 70, 70)] // more than half a 42 MHz counter period
    [InlineData(1000, -1, 0)] // an out-of-order frame
    public void WireFrame_TheSameSmallCounterInAnIntactFrame_KeepsItsTiming(
        int rateHz, int stepSeconds, int hostSeconds)
    {
        const uint counter = 245_075;
        const uint frequency = 42_000_000;
        var before = unchecked(counter - (uint)(stepSeconds * frequency));
        var (host, channels) = MaskedAnalogHost(Enumerable.Range(0, 16).ToArray());
        var clock = new FakeTimeProvider();
        var decoder = new StreamFrameDecoder(host, clock);
        decoder.BeginSession(frequency, rateHz);
        int[] row = new int[16];
        decoder.ProcessFrame(RawCountFrame(before - frequency / (uint)rateHz, row));
        decoder.ProcessFrame(RawCountFrame(before, row));
        var previous = channels[0].ActiveSample!.Timestamp;
        clock.Advance(TimeSpan.FromSeconds(hostSeconds));

        using var buffer = new MemoryStream();
        RawCountFrame(counter, row).WriteDelimitedTo(buffer);
        var data = buffer.ToArray();
        var message = Assert.Single(new DeviceWireParser().ParseMessages(data, out var consumed));
        Assert.Equal(data.Length, consumed);
        decoder.ProcessFrame(message.Data.Frame!);

        var sample = channels[0].ActiveSample!;
        Assert.Equal(counter, sample.DeviceTimestamp);
        Assert.Equal(stepSeconds, (sample.Timestamp - previous).TotalSeconds, 5);
        Assert.Equal(stepSeconds > 0, host.LastGap is not null);
    }

    [Fact]
    public void BeginSession_ResetsTheGapDetector()
    {
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);

        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        for (uint ts = 1000; ts <= 11_000; ts += 1000)
        {
            decoder.ProcessFrame(AnalogFrame(ts, 1f));
        }

        // A slower session: were the EMA carried over, the first 3000-tick delta would false-trip.
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        host.LastGap = null;
        decoder.ProcessFrame(AnalogFrame(100_000, 1f));
        decoder.ProcessFrame(AnalogFrame(103_000, 1f));
        decoder.ProcessFrame(AnalogFrame(106_000, 1f));

        Assert.Null(host.LastGap);
    }

    #endregion

    #region Channel caching (#490)

    /// <summary>
    /// The point of the cache: a stream that nobody reconfigures asks the device for its channels
    /// once, not once per frame. Every snapshot is an array copy taken under the device's channels
    /// lock, so at kilohertz rates this was both garbage and lock traffic against the configuration
    /// path.
    /// </summary>
    [Fact]
    public void SteadyStateFrames_AskTheDeviceForChannelsOnlyOnce()
    {
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        host.AddAnalog(1, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        var afterBeginSession = host.SnapshotChannelsCallCount;

        for (uint ts = 1000; ts <= 100_000; ts += 1000)
        {
            decoder.ProcessFrame(FullAnalogFrame(ts, 1.0f, 2.0f));
        }

        Assert.Equal(1, host.SnapshotChannelsCallCount - afterBeginSession);
    }

    /// <summary>
    /// The cache is only sound if it is rebuilt when the device says the channel state moved —
    /// once, not on every subsequent frame.
    /// </summary>
    [Fact]
    public void AChannelStateChange_RebuildsTheCacheExactlyOnce()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(AnalogFrame(1000, 1.0f));
        var baseline = host.SnapshotChannelsCallCount;

        ai0.IsEnabled = false;

        for (uint ts = 2000; ts <= 10_000; ts += 1000)
        {
            decoder.ProcessFrame(AnalogFrame(ts, 1.0f));
        }

        Assert.Equal(1, host.SnapshotChannelsCallCount - baseline);
    }

    /// <summary>
    /// Enabling a channel by writing <c>IsEnabled</c> straight onto it — which
    /// <see cref="IChannel"/> permits and which no device API sees — must reach the decoder. This
    /// is the failure the cache invalidation exists for: without it the frame's values keep being
    /// mapped onto the previously active channels, so AI1's reading is silently filed under AI0.
    /// </summary>
    [Fact]
    public void EnablingAChannelDirectly_TakesEffectOnTheNextFrame()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: false);
        var ai1 = host.AddAnalog(1, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(AnalogFrame(1000, 5.0f));
        Assert.Equal(5.0, ai1.ActiveSample!.Value, 3);
        Assert.Null(ai0.ActiveSample);

        ai0.IsEnabled = true;
        decoder.ProcessFrame(FullAnalogFrame(2000, 1.0f, 2.0f));

        Assert.Equal(1.0, ai0.ActiveSample!.Value, 3);
        Assert.Equal(2.0, ai1.ActiveSample!.Value, 3);
    }

    /// <summary>
    /// The same in the other direction: a channel disabled mid-stream must stop consuming a
    /// position in the frame, or every channel after it is read one slot out.
    /// </summary>
    [Fact]
    public void DisablingAChannelDirectly_TakesEffectOnTheNextFrame()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var ai1 = host.AddAnalog(1, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(FullAnalogFrame(1000, 1.0f, 2.0f));
        Assert.Equal(1.0, ai0.ActiveSample!.Value, 3);
        Assert.Equal(2.0, ai1.ActiveSample!.Value, 3);

        ai0.IsEnabled = false;
        decoder.ProcessFrame(AnalogFrame(2000, 7.0f));

        // AI1 is now the only active analog channel, so the frame's single value is its reading.
        Assert.Equal(7.0, ai1.ActiveSample!.Value, 3);
        Assert.Equal(1.0, ai0.ActiveSample!.Value, 3); // unchanged from the first frame
    }

    /// <summary>
    /// The device streams analog values ordered by channel number, not by the order the channels
    /// were enabled in — so the cached array has to stay sorted, not merely filtered.
    /// </summary>
    [Fact]
    public void CachedChannels_StayInAscendingChannelOrder_WhateverOrderTheyWereEnabledIn()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai2 = host.AddAnalog(2, enabled: true);
        var ai0 = host.AddAnalog(0, enabled: true);
        var ai1 = host.AddAnalog(1, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(FullAnalogFrame(1000, 10.0f, 11.0f, 12.0f));

        Assert.Equal(10.0, ai0.ActiveSample!.Value, 3);
        Assert.Equal(11.0, ai1.ActiveSample!.Value, 3);
        Assert.Equal(12.0, ai2.ActiveSample!.Value, 3);
    }

    /// <summary>
    /// The warmup-frame guard (#351) counts enabled analog channels to decide whether a leading
    /// frame is short. It now reads that count from the cache, so it has to see enablement changes
    /// too — a guard working from a stale count would either suppress good frames or let malformed
    /// ones through.
    /// </summary>
    [Fact]
    public void TheWarmupGuard_SeesEnablementChangesThroughTheCache()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var ai1 = host.AddAnalog(1, enabled: false);
        var decoder = new StreamFrameDecoder(host);

        // One enabled analog channel at session start: a one-value frame is full, not short.
        decoder.BeginSession(TicksPerSecond, 100);
        decoder.ProcessFrame(AnalogFrame(1000, 1.0f));
        Assert.DoesNotContain("discard", host.Calls);

        // Re-arm the guard with two channels enabled; now a one-value frame *is* short.
        ai1.IsEnabled = true;
        decoder.BeginSession(TicksPerSecond, 100);
        decoder.ProcessFrame(AnalogFrame(2000, 9.0f));

        Assert.Contains("discard", host.Calls);
        Assert.Equal(1.0, ai0.ActiveSample!.Value, 3); // the short frame's value was withheld
    }

    #endregion

    #region Engineering units (#501)

    /// <summary>
    /// The pre-scaled float frame bypasses <see cref="IAnalogChannel.GetScaledValue"/> entirely —
    /// the frame already carries volts — so it is the branch an engineering-unit conversion is most
    /// easily forgotten on.
    /// </summary>
    [Fact]
    public void PreScaledFloatSample_CarriesTheChannelsScaling()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        ai0.Scaling = new ChannelScaling(gain: 20.0, offset: 1.0, unit: "PSI");
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(AnalogFrame(1000, 2.5f));

        var sample = ai0.ActiveSample!;
        Assert.Equal(2.5, sample.Value, 3);   // the volts the device reported, untouched
        Assert.Equal(51.0, sample.ScaledValue, 3);
        Assert.Equal("PSI", sample.Unit);
    }

    /// <summary>
    /// The raw-count frame — what every supported firmware sends — where the calibration conversion
    /// runs first. Both conversions must apply, in that order.
    /// </summary>
    [Fact]
    public void RawCountSample_IsCalibratedThenScaled()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        ai0.PortRange = 10.0;
        ai0.Scaling = new ChannelScaling(gain: 2.0, unit: "PSI");
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(RawCountFrame(1000, 32768));

        var sample = ai0.ActiveSample!;
        var volts = ai0.GetScaledValue(32768);
        Assert.Equal(volts, sample.Value, 6);
        Assert.Equal(32768, sample.RawValue);
        Assert.Equal(volts * 2.0, sample.ScaledValue, 6);
    }

    [Fact]
    public void WithNoScalingConfigured_SamplesReportTheirValueUnchanged()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(AnalogFrame(1000, 2.5f));

        Assert.Null(ai0.ActiveSample!.Scaling);
        Assert.Equal(2.5, ai0.ActiveSample.ScaledValue, 3);
        Assert.Null(ai0.ActiveSample.Unit);
    }

    /// <summary>
    /// Scaling is per channel, and the decoder reads it per channel. One channel's transducer
    /// conversion leaking onto its neighbours would be the worst kind of silent error.
    /// </summary>
    [Fact]
    public void ScalingIsAppliedPerChannel()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var ai1 = host.AddAnalog(1, enabled: true);
        ai0.Scaling = new ChannelScaling(gain: 10.0, unit: "PSI");
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(FullAnalogFrame(1000, 1.0f, 2.0f));

        Assert.Equal(10.0, ai0.ActiveSample!.ScaledValue, 3);
        Assert.Equal(2.0, ai1.ActiveSample!.ScaledValue, 3);
        Assert.Null(ai1.ActiveSample.Unit);
    }

    /// <summary>
    /// Scaling can be reconfigured at any time, and unlike enablement it does not bump the channel
    /// state version the decoder's channel cache keys off — so reading it once per cache rebuild
    /// would leave the change invisible until something else happened to invalidate the cache.
    /// </summary>
    [Fact]
    public void ScalingChangedMidStream_TakesEffectOnTheNextFrame_WithoutAChannelStateChange()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(AnalogFrame(1000, 2.0f));
        Assert.Equal(2.0, ai0.ActiveSample!.ScaledValue, 3);
        var versionBefore = host.ChannelStateVersion;

        ai0.Scaling = new ChannelScaling(gain: 100.0, unit: "PSI");
        decoder.ProcessFrame(AnalogFrame(2000, 2.0f));

        Assert.Equal(versionBefore, host.ChannelStateVersion); // nothing invalidated the cache
        Assert.Equal(200.0, ai0.ActiveSample!.ScaledValue, 3);
    }

    /// <summary>
    /// Decoding runs on the consumer thread, where a throw is a dropped stream. A scaling whose
    /// arithmetic overflows for a reading has to degrade to that reading, not blow up the frame.
    /// </summary>
    [Fact]
    public void AnOverflowingScaling_DoesNotDisturbTheDecode()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        ai0.Scaling = new ChannelScaling(gain: 1e308, unit: "PSI");
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        decoder.ProcessFrame(AnalogFrame(1000, 1e10f));

        Assert.Null(host.LastDecodeFailure);
        Assert.Equal(1e10, ai0.ActiveSample!.ScaledValue, 0);
    }

    [Fact]
    public void DigitalSamples_CarryNoScaling()
    {
        // A pin's 0/1 state has no engineering quantity to convert, so DigitalChannel deliberately
        // does not implement IScaledChannel and its samples stay bare.
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        var di0 = host.AddDigital(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        var frame = AnalogFrame(1000, 1.0f);
        frame.DigitalData = ByteString.CopyFrom(0x01);
        decoder.ProcessFrame(frame);

        Assert.Null(di0.ActiveSample!.Scaling);
        Assert.Equal(1.0, di0.ActiveSample.ScaledValue);
    }

    [Theory]
    [InlineData(ChannelDirection.Input)]
    [InlineData(ChannelDirection.Output)]
    public void DigitalChannels_AreDecodedWhicheverWayThePinIsSet(ChannelDirection direction)
    {
        // #901. The firmware reads the pin back, not the direction register, so the bit in the
        // frame is the pin's true state for a driven output as well as for an input. Measured on
        // an Nq1 (fw 3.8.0): all 16 pins driven to 0xAAAA streamed 0101010101010101 both ways.
        // Before this fix an output-direction channel was skipped and got no sample at all, so a
        // caller who drove a pin high could not see it.
        var host = new FakeHost { IsStreaming = true };
        var low = host.AddDigital(0, enabled: true, direction);
        var high = host.AddDigital(1, enabled: true, direction);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        var frame = new DaqifiOutMessage { MsgTimeStamp = 1000 };
        frame.DigitalData = ByteString.CopyFrom(0b0000_0010); // bit 0 low, bit 1 high

        decoder.ProcessFrame(frame);

        Assert.Equal(0.0, low.ActiveSample!.Value);
        Assert.Equal(1.0, high.ActiveSample!.Value);
        Assert.False(((IDigitalChannel)low).IsHigh);
        Assert.True(((IDigitalChannel)high).IsHigh);
    }

    [Fact]
    public void DigitalChannels_DisabledOutput_GetsNoSample()
    {
        // Direction no longer decides this; IsEnabled still does.
        var host = new FakeHost { IsStreaming = true };
        var disabled = host.AddDigital(0, enabled: false, ChannelDirection.Output);
        var enabled = host.AddDigital(1, enabled: true, ChannelDirection.Output);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        var frame = new DaqifiOutMessage { MsgTimeStamp = 1000 };
        frame.DigitalData = ByteString.CopyFrom(0b0000_0011);

        decoder.ProcessFrame(frame);

        Assert.Null(disabled.ActiveSample);
        Assert.Equal(1.0, enabled.ActiveSample!.Value);
    }

    [Theory]
    [InlineData(ChannelDirection.Input)]
    [InlineData(ChannelDirection.Output)]
    public void DigitalChannels_BeyondThePayload_GetNoSample(ChannelDirection direction)
    {
        // A one-byte payload describes pins 0-7 only. Pin 8 must get no sample rather than a
        // false "low" — true for an output pin as it already was for an input pin.
        var host = new FakeHost { IsStreaming = true };
        var inPayload = host.AddDigital(7, enabled: true, direction);
        var beyondPayload = host.AddDigital(8, enabled: true, direction);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, 100);

        var frame = new DaqifiOutMessage { MsgTimeStamp = 1000 };
        frame.DigitalData = ByteString.CopyFrom(0b1000_0000); // bit 7 high; no byte 1 at all

        decoder.ProcessFrame(frame);

        Assert.Equal(1.0, inPayload.ActiveSample!.Value);
        Assert.Null(beyondPayload.ActiveSample);
        Assert.False(((IDigitalChannel)beyondPayload).IsHigh);
    }

    #endregion

    #region First session of a device instance (#773)

    /// <summary>
    /// Firmware that still latches the last frame of a stopped session and emits it into the
    /// next one. The firmware fix (daqifi-nyquist-firmware #535) shipped in v3.6.0, and v3.5.0
    /// is the oldest firmware this library supports, so this is a supported device.
    /// </summary>
    private const string LatchingFirmware = "3.5.0";

    /// <summary>
    /// How far the device clock ran on between the previous session and this one, in ticks —
    /// 66.841 s at 1000 ticks per second, the gap the desktop app measured on the bench when it
    /// caught this frame (daqifi-desktop #584).
    /// </summary>
    private const uint StopToStartGapTicks = 66_841;

    /// <summary>
    /// The frame the device latched before the first session of this instance began must not
    /// anchor the session clock. This is the whole harm in issue #773: the stale frame arrives
    /// first, so every sample after it is stamped a stop-to-start gap into the future.
    /// </summary>
    [Fact]
    public void FirstSession_ALatchedFrame_DoesNotAnchorTheSessionClock()
    {
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var samples = Collect(ai0);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1); // 1000-tick sample period

        var sessionStart = DateTime.Now;
        decoder.ProcessFrame(AnalogFrame(10_000, 99f)); // latched before this session began
        decoder.ProcessFrame(AnalogFrame(10_000u + StopToStartGapTicks, 1f));
        decoder.ProcessFrame(AnalogFrame(11_000u + StopToStartGapTicks, 2f));

        // Every sample is stamped at about the time it arrived. Anchored on the latched frame
        // instead, the session's own first sample reads 66.841 s into the future.
        Assert.All(samples, sample => Assert.InRange(sample.Timestamp, sessionStart, sessionStart.AddSeconds(5)));

        // One sample period between consecutive samples, not a stop-to-start gap.
        Assert.Equal(1.0, (samples[^1].Timestamp - samples[0].Timestamp).TotalSeconds, 3);

        // The session's own first frame is the anchor, and the latched frame never becomes a sample.
        Assert.Equal(
            new[] { 10_000u + StopToStartGapTicks, 11_000u + StopToStartGapTicks },
            samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
    }

    /// <summary>
    /// The latched frame is dropped for every consumer, raw-frame consumers included, and the
    /// drop is reported — the same treatment the second session of an instance already gives it.
    /// </summary>
    [Fact]
    public void FirstSession_ALatchedFrame_IsReportedAndWithheldFromRawConsumers()
    {
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        host.AddAnalog(0, enabled: true);
        StreamFrameDiscardedEventArgs? reported = null;
        host.OnDiscard = e => reported = e;
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(10_000, 99f));
        decoder.ProcessFrame(AnalogFrame(10_000u + StopToStartGapTicks, 1f));
        decoder.ProcessFrame(AnalogFrame(11_000u + StopToStartGapTicks, 2f));

        Assert.Equal(new[] { "discard", "raw", "raw" }, host.Calls);
        Assert.Equal(1, decoder.DiscardedStreamFrameCount);
        Assert.Equal(StreamFrameDiscardReason.StaleLeftoverFrame, reported!.Reason);
        Assert.Equal(10_000u, reported.DeviceTimestamp);
    }

    /// <summary>
    /// A first session with nothing latched keeps the behavior it always had: its own first
    /// frame anchors the clock, every frame is delivered, and nothing is discarded.
    /// </summary>
    [Fact]
    public void FirstSession_WithNothingLatched_AnchorsOnItsOwnFirstFrame()
    {
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var samples = Collect(ai0);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var sessionStart = DateTime.Now;
        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        decoder.ProcessFrame(AnalogFrame(2000, 2f));
        decoder.ProcessFrame(AnalogFrame(3000, 3f));

        Assert.Equal(
            new[] { 1000u, 2000u, 3000u },
            samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
        Assert.Equal(new[] { "raw", "raw", "raw" }, host.Calls);
        Assert.Equal(0, decoder.DiscardedStreamFrameCount);
        Assert.InRange(samples[0].Timestamp, sessionStart, sessionStart.AddSeconds(5));
        Assert.Equal(2.0, (samples[2].Timestamp - samples[0].Timestamp).TotalSeconds, 3);
    }

    /// <summary>
    /// The second session of an instance is the path that already worked, and it has to keep
    /// working: the counter value this instance carries over from the first session is what
    /// recognizes the latched frame there.
    /// </summary>
    [Fact]
    public void SecondSession_ALatchedFrame_StillDoesNotAnchorTheSessionClock()
    {
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);

        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        decoder.ProcessFrame(AnalogFrame(2000, 2f));

        // The stream stops, and the device emits one more frame after the stop command lands.
        host.IsStreaming = false;
        decoder.ProcessFrame(AnalogFrame(3000, 3f));

        // The second session starts a stop-to-start gap later. The device emits the frame it
        // latched at the stop, one sample period past the last frame of the previous session.
        host.IsStreaming = true;
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        var samples = Collect(ai0);
        host.Calls.Clear();

        var sessionStart = DateTime.Now;
        decoder.ProcessFrame(AnalogFrame(4000, 99f));
        decoder.ProcessFrame(AnalogFrame(4000u + StopToStartGapTicks, 1f));
        decoder.ProcessFrame(AnalogFrame(5000u + StopToStartGapTicks, 2f));

        Assert.Equal(
            new[] { 4000u + StopToStartGapTicks, 5000u + StopToStartGapTicks },
            samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
        Assert.Equal(new[] { "discard", "raw", "raw" }, host.Calls);
        Assert.All(samples, sample => Assert.InRange(sample.Timestamp, sessionStart, sessionStart.AddSeconds(5)));
        Assert.Equal(1.0, (samples[1].Timestamp - samples[0].Timestamp).TotalSeconds, 3);
    }

    /// <summary>
    /// A stream at a low rate is stopped and started again within its sample period, which an SD
    /// card listing or a changed setting does. Firmware that latches nothing sends only samples of
    /// the new session, so none of them may be taken for a leftover.
    /// </summary>
    [Fact]
    public void QuickRestart_OnFirmwareThatLatchesNothing_LosesNoSample()
    {
        var clock = new FakeTimeProvider();
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host, clock);

        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        clock.Advance(TimeSpan.FromMilliseconds(200));

        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        var samples = Collect(ai0);
        decoder.ProcessFrame(AnalogFrame(2200, 2f));
        decoder.ProcessFrame(AnalogFrame(3200, 3f));

        Assert.Equal(
            new uint[] { 2200, 3200 },
            samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
        Assert.Equal(0, decoder.DiscardedStreamFrameCount);
    }

    /// <summary>
    /// A stream at 1 Hz is started again at 10 Hz, and a frame arrives one second after the last one.
    /// The old stream can have sent it, or it is the first one of the new stream. The next frame shows
    /// which it is, and only then is it delivered or reported as dropped.
    /// </summary>
    [Theory]
    [InlineData(2100, new uint[] { 2000, 2100, 2200 })]
    [InlineData(2350, new uint[] { 2350, 2450 })]
    public void RestartAtAFasterRate_AFrameThatFitsBothSessions_IsJudgedByTheNextOne(uint second, uint[] expected)
    {
        var clock = new FakeTimeProvider();
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host, clock);

        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        clock.Advance(TimeSpan.FromMilliseconds(900));

        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);
        var samples = Collect(ai0);
        decoder.ProcessFrame(AnalogFrame(2000, 2f));
        Assert.Empty(samples);
        decoder.ProcessFrame(AnalogFrame(second, 3f));
        decoder.ProcessFrame(AnalogFrame(second + 100, 4f));

        Assert.Equal(expected, samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
        Assert.Equal(3 - expected.Length, decoder.DiscardedStreamFrameCount);
    }

    /// <summary>
    /// A reconnect builds a new device instance, and with it a new decoder that has seen no
    /// frames — but the device still holds the frame it latched before the connection dropped.
    /// </summary>
    [Fact]
    public void NewInstanceAfterAReconnect_IsGuardedLikeAnyOtherFirstSession()
    {
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        var ai0 = host.AddAnalog(0, enabled: true);

        var beforeTheDrop = new StreamFrameDecoder(host);
        beforeTheDrop.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        beforeTheDrop.ProcessFrame(AnalogFrame(500_000, 1f));
        beforeTheDrop.ProcessFrame(AnalogFrame(501_000, 2f));

        // The connection drops and the app reconnects. The counter reference the first instance
        // built is gone with it; the device's latched frame is not.
        var reconnected = new StreamFrameDecoder(host);
        var samples = Collect(ai0);
        reconnected.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var sessionStart = DateTime.Now;
        reconnected.ProcessFrame(AnalogFrame(502_000, 99f));
        reconnected.ProcessFrame(AnalogFrame(502_000u + StopToStartGapTicks, 1f));
        reconnected.ProcessFrame(AnalogFrame(503_000u + StopToStartGapTicks, 2f));

        Assert.Equal(
            new[] { 502_000u + StopToStartGapTicks, 503_000u + StopToStartGapTicks },
            samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
        Assert.All(samples, sample => Assert.InRange(sample.Timestamp, sessionStart, sessionStart.AddSeconds(5)));
        Assert.Equal(1, reconnected.DiscardedStreamFrameCount);
    }

    /// <summary>
    /// Firmware from v3.6.0 on does not latch a frame, so its first session is not held back:
    /// the first frame is delivered as it arrives, and the guard costs it nothing.
    /// </summary>
    [Theory]
    [InlineData("3.6.0")]
    [InlineData("3.8.0")]
    [InlineData("v4.0.0")]
    public void FirstSession_OnFirmwareWithoutTheLatch_DeliversItsFirstFrameImmediately(string firmware)
    {
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = firmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 7f));

        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Equal(7.0, ai0.ActiveSample!.Value);
    }

    /// <summary>
    /// Every firmware below v3.6.0 latches, so every one of them is guarded.
    /// </summary>
    [Theory]
    [InlineData("3.5.0")]
    [InlineData("3.5.1")]
    [InlineData("v3.5.2b1")]
    public void FirstSession_OnFirmwareWithTheLatch_HoldsItsFirstFrame(string firmware)
    {
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = firmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 7f));

        Assert.Empty(host.Calls);
        Assert.Null(ai0.ActiveSample);
    }

    /// <summary>
    /// A device whose counter jumps on every frame must lose a bounded prefix of one session,
    /// never the stream: after the cap the gate gives up and the frames flow.
    /// </summary>
    [Fact]
    public void FirstSession_DiscardsAreBounded()
    {
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var samples = Collect(ai0);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        // Seven frames, each a full gap past the last: the first six are held and dropped one by
        // one, and the seventh releases the sixth because the cap has been reached.
        for (uint ts = 100_000; ts <= 700_000; ts += 100_000)
        {
            decoder.ProcessFrame(AnalogFrame(ts, 1f));
        }

        Assert.Equal(StreamFrameGate.MaxDiscardedFrames, decoder.DiscardedStreamFrameCount);
        Assert.Equal(new[] { 600_000u, 700_000u }, samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
    }

    #endregion

    #region Frame decoded (#1107)

    [Fact]
    public void FrameDecoded_IsRaisedOnce_AfterEverySampleOfTheFrame()
    {
        // The acceptance case of #1107: three analog values and a digital port. The event comes once,
        // after the three analog SampleReceived events and the digital ones, and carries exactly the
        // samples those events carried, in the same order.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var ai1 = host.AddAnalog(1, enabled: true);
        var ai2 = host.AddAnalog(2, enabled: true);
        var di0 = host.AddDigital(0, enabled: true);
        var di1 = host.AddDigital(1, enabled: true);
        var received = new List<(IChannel Channel, IDataSample Sample)>();
        foreach (var channel in new IChannel[] { ai0, ai1, ai2, di0, di1 })
        {
            channel.SampleReceived += (_, e) =>
            {
                host.Calls.Add("sample");
                received.Add((e.Channel, e.Sample));
            };
        }

        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        var frame = FullAnalogFrame(1000, 1f, 2f, 3f);
        frame.DigitalData = ByteString.CopyFrom(0x02);
        decoder.ProcessFrame(frame);

        Assert.Equal(new[] { "raw", "sample", "sample", "sample", "sample", "sample", "decoded" }, host.Calls);
        var decoded = Assert.Single(host.Decoded);
        Assert.Equal(new IChannel[] { ai0, ai1, ai2, di0, di1 }, decoded.Samples.Select(s => s.Channel));
        Assert.Equal(received.Select(r => r.Sample), decoded.Samples.Select(s => s.Sample));
        Assert.Equal(new[] { 1.0, 2.0, 3.0, 0.0, 1.0 }, decoded.Samples.Select(s => s.Sample.Value));
        Assert.Equal(1000u, decoded.DeviceTimestamp);
        Assert.All(decoded.Samples, s => Assert.Equal(decoded.Timestamp, s.Sample.Timestamp));
    }

    [Fact]
    public void FrameDecoded_CarriesTheHealthTheDeviceKnows()
    {
        // Stream frames carry no health, so the event reports the device's last reading.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.AddAnalog(0, enabled: true);
        var health = new DeviceHealth { BatteryPercent = 87, PowerStatus = 3, DeviceStatus = 5 };
        host.UpdateMetadata(metadata => metadata with { Health = health });
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));

        Assert.Same(health, Assert.Single(host.Decoded).Health);
    }

    [Fact]
    public void FrameDecoded_SamplesCannotBeChangedByASubscriber()
    {
        // Every subscriber gets the same list; one must not be able to change what the next sees.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));

        var samples = Assert.Single(host.Decoded).Samples;
        Assert.False(samples is ICollection<LiveSample> { IsReadOnly: false });
    }

    [Fact]
    public void FrameDecoded_WithNoSubscriber_IsNotRaised()
    {
        var host = new FakeHost { IsStreaming = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 4f));

        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Equal(4.0, ai0.ActiveSample!.Value);
    }

    [Fact]
    public void FrameDecoded_ForAFrameNoEnabledChannelHasAValueIn_IsRaisedWithNoSamples()
    {
        // Still a frame Core decoded: a consumer counting frames must see it.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.AddAnalog(0, enabled: false);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));

        Assert.Empty(Assert.Single(host.Decoded).Samples);
    }

    [Fact]
    public void FrameDecoded_IsNotRaised_ForTheWarmupFrame()
    {
        // The warmup frame yields no samples (#351, #1093), so it is not a decoded frame.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.AddAnalog(0, enabled: true);
        host.AddAnalog(1, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 9f)); // one value for two enabled analog channels
        decoder.ProcessFrame(FullAnalogFrame(2000, 1f, 2f));

        Assert.Equal(new[] { "discard", "raw", "decoded" }, host.Calls);
        Assert.Equal(2000u, Assert.Single(host.Decoded).DeviceTimestamp);
    }

    [Fact]
    public void FrameDecoded_IsNotRaised_WhenTheDecodeFails_ButIsForTheNextFrame()
    {
        // Not every sample of a frame whose decode threw was published, so it is not reported.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.AddAnalog(0, enabled: true);
        host.DecodeError = new InvalidOperationException("the decode itself failed");
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        host.DecodeError = null;
        decoder.ProcessFrame(AnalogFrame(2000, 7f));

        Assert.Equal(new[] { "raw", "decode-failure", "raw", "decoded" }, host.Calls);
        Assert.Equal(2000u, Assert.Single(host.Decoded).DeviceTimestamp);
    }

    [Fact]
    public void DecodeFailure_OfAFrameWhoseSessionWasReplaced_IsNeitherCountedNorReported()
    {
        // The same as for a handler that threw, when the decode itself fails after a restart.
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        host.DecodeError = new InvalidOperationException("the decode itself failed");
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        host.OnDecodeError = () => decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));

        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Equal(0, decoder.DecodeFailureCount);

        // A frame of the new session that fails is that session's own. Far enough on that the
        // leftover guard does not take it for the old session's.
        host.OnDecodeError = null;
        decoder.ProcessFrame(AnalogFrame(1_000_000, 1f));

        Assert.Equal(new[] { "raw", "raw", "decode-failure" }, host.Calls);
        Assert.Equal(1, decoder.DecodeFailureCount);
    }

    [Fact]
    public void DecodeFailure_AfterAStop_IsStillCountedAndReported()
    {
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        host.DecodeError = new InvalidOperationException("the decode itself failed");
        host.OnDecodeError = () => host.IsStreaming = false;
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));

        Assert.Equal(new[] { "raw", "decode-failure" }, host.Calls);
        Assert.Equal(1, decoder.DecodeFailureCount);
    }

    [Fact]
    public void DecodeFailure_IsCountedInOneStep_AgainstARestartFromAnotherThread()
    {
        var host = new FakeHost { IsStreaming = true };
        host.AddAnalog(0, enabled: true);
        host.DecodeError = new InvalidOperationException("the decode itself failed");
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        var restarted = false;
        var restart = new Thread(() =>
        {
            decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
            Volatile.Write(ref restarted, true);
        })
        { IsBackground = true };
        var restartedDuringTheStep = false;
        host.OnPrepareDecodeFailure = () =>
        {
            restart.Start();

            // Until the restart has either got through or has to wait for this step to end.
            SpinWait.SpinUntil(
                () => Volatile.Read(ref restarted) || restart.ThreadState.HasFlag(ThreadState.WaitSleepJoin),
                TimeSpan.FromSeconds(30));
            restartedDuringTheStep = Volatile.Read(ref restarted);
        };

        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        Assert.True(restart.Join(TimeSpan.FromSeconds(30)));

        Assert.False(restartedDuringTheStep);
        Assert.Equal(0, decoder.DecodeFailureCount);
    }

    [Fact]
    public void ReleasedPair_StopFromTheFirstFramesCallback_SecondFrameIsNotDecoded()
    {
        // On firmware that latches a frame across sessions the first session's first frame is held
        // and released together with the next one. A subscriber that stops streaming from the first
        // frame's callback must not see the second one decoded after its stop returned.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var samples = Collect(ai0);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10); // 100-tick sample period
        host.OnDecoded = _ =>
        {
            host.OnDecoded = null;
            host.IsStreaming = false;
        };

        decoder.ProcessFrame(AnalogFrame(1000, 1f)); // held
        decoder.ProcessFrame(AnalogFrame(1100, 2f)); // releases both

        Assert.Equal(new[] { "raw", "decoded", "raw" }, host.Calls);
        Assert.Equal(new[] { 1000u }, samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
        Assert.Equal(1000u, Assert.Single(host.Decoded).DeviceTimestamp);
    }

    [Fact]
    public void ReleasedPair_RestartFromTheFirstFramesCallback_SecondFrameIsWithheldFromTheNewSession()
    {
        // A subscriber that stops and starts a new acquisition from the first frame's callback must
        // not get the old acquisition's second frame as the new one's first reading.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var samples = Collect(ai0);
        var discards = new List<StreamFrameDiscardedEventArgs>();
        host.OnDiscard = discards.Add;
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);
        host.OnDecoded = _ =>
        {
            host.OnDecoded = null;
            decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);
        };

        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        decoder.ProcessFrame(AnalogFrame(1100, 2f));

        Assert.Equal(new[] { "raw", "decoded", "discard" }, host.Calls);
        Assert.Equal(new[] { 1000u }, samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
        var discard = Assert.Single(discards);
        Assert.Equal(StreamFrameDiscardReason.StaleLeftoverFrame, discard.Reason);
        Assert.Equal(1100u, discard.DeviceTimestamp);
        Assert.Equal(1, decoder.DiscardedStreamFrameCount);
    }

    [Fact]
    public void ReleasedPair_StopFromASampleHandlerOfTheFirstFrame_SecondFrameIsNotDecoded()
    {
        // The same boundary through the per-channel event, which needs no frame subscriber at all.
        var host = new FakeHost { IsStreaming = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        var ai0 = host.AddAnalog(0, enabled: true);
        var samples = Collect(ai0);
        ai0.SampleReceived += (_, _) => host.IsStreaming = false;
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        decoder.ProcessFrame(AnalogFrame(1100, 2f));

        Assert.Equal(new[] { "raw", "raw" }, host.Calls);
        Assert.Equal(new[] { 1000u }, samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
    }

    [Fact]
    public void ReleasedPair_WithNoSessionChange_DeliversBothFrames()
    {
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        host.UpdateMetadata(metadata => metadata with { FirmwareVersion = LatchingFirmware });
        host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        decoder.ProcessFrame(AnalogFrame(1100, 2f));

        Assert.Equal(new[] { "raw", "decoded", "raw", "decoded" }, host.Calls);
        Assert.Equal(new[] { 1000u, 1100u }, host.Decoded.ConvertAll(e => e.DeviceTimestamp));
    }

    [Fact]
    public void FrameDecoded_IsNotRaised_WhileNotStreaming()
    {
        var host = new FakeHost { IsStreaming = false, HasStreamFrameDecodedSubscribers = true };
        host.AddAnalog(0, enabled: true);
        var decoder = new StreamFrameDecoder(host);

        decoder.ProcessFrame(AnalogFrame(1000, 1f));

        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Empty(host.Decoded);
    }

    [Fact]
    public void SingleFrame_RestartFromASampleHandler_RestOfTheFrameIsNotDelivered()
    {
        // Fixed firmware, so no first-frame hold: one frame, and the session ends inside it.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var ai1 = host.AddAnalog(1, enabled: true);
        var dio0 = host.AddDigital(0, enabled: true);
        var ai1Samples = Collect(ai1);
        var dio0Samples = Collect(dio0);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);
        ai0.SampleReceived += (_, _) => decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);

        var frame = FullAnalogFrame(1000, 1f, 2f);
        frame.DigitalData = Google.Protobuf.ByteString.CopyFrom(0x01);
        decoder.ProcessFrame(frame);

        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Empty(ai1Samples);
        Assert.Empty(dio0Samples);
    }

    [Fact]
    public void SingleFrame_StopFromADigitalSampleHandler_NoDecodedEvent()
    {
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        var dio0 = host.AddDigital(0, enabled: true);
        var dio1 = host.AddDigital(1, enabled: true);
        var dio1Samples = Collect(dio1);
        dio0.SampleReceived += (_, _) => host.IsStreaming = false;
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);

        decoder.ProcessFrame(new DaqifiOutMessage
        {
            MsgTimeStamp = 1000,
            DigitalData = Google.Protobuf.ByteString.CopyFrom(0x03),
        });

        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Empty(dio1Samples);
    }

    [Fact]
    public void SingleFrame_RestartFromARawFrameHandler_FrameIsNotDecodedIntoTheNewSession()
    {
        // A raw-frame subscriber runs before the decode. A restart there must not let the old
        // frame anchor the new session's clock or reach its sample subscribers.
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var samples = Collect(ai0);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);
        host.OnRaw = () =>
        {
            host.OnRaw = null;
            decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 10);
        };

        decoder.ProcessFrame(AnalogFrame(1000, 1f));
        Assert.Equal(new[] { "raw" }, host.Calls);
        Assert.Empty(samples);

        // The new session's first frame anchors its clock, not the old one: no gap is reported
        // for the jump from 1000 to 50_000 ticks.
        decoder.ProcessFrame(AnalogFrame(50_000, 2f));
        Assert.Equal(new[] { "raw", "raw", "decoded" }, host.Calls);
        Assert.Equal(new[] { 50_000u }, samples.ConvertAll(sample => sample.DeviceTimestamp!.Value));
    }

    [Fact]
    public void SingleFrame_RestartFromAGapHandler_NoSamplesAndNoDecodedEvent()
    {
        var host = new FakeHost { IsStreaming = true, HasStreamFrameDecodedSubscribers = true };
        var ai0 = host.AddAnalog(0, enabled: true);
        var samples = Collect(ai0);
        var decoder = new StreamFrameDecoder(host);
        decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        for (uint ts = 1000; ts <= 11_000; ts += 1000)
        {
            decoder.ProcessFrame(AnalogFrame(ts, 1f));
        }
        host.OnGap = () => decoder.BeginSession(TicksPerSecond, streamingFrequencyHz: 1);
        host.Calls.Clear();
        samples.Clear();

        decoder.ProcessFrame(AnalogFrame(16_000, 2f)); // a gap: four periods missing

        Assert.Equal(new[] { "raw", "gap" }, host.Calls);
        Assert.Empty(samples);
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Records every sample the channel receives, in order, so a test can read the session clock
    /// off them. <see cref="IChannel.ActiveSample"/> only keeps the last one.
    /// </summary>
    private static List<IDataSample> Collect(IChannel channel)
    {
        var samples = new List<IDataSample>();
        channel.SampleReceived += (_, e) => samples.Add(e.Sample);
        return samples;
    }

    private static ThrowSwitch AttachThrowingSubscriber(IChannel channel)
    {
        var thrower = new ThrowSwitch();
        channel.SampleReceived += (_, _) =>
        {
            if (thrower.Error != null)
            {
                throw thrower.Error;
            }
        };
        return thrower;
    }

    /// <summary>
    /// A full sixteen-channel analog device with only <paramref name="enabledChannelNumbers"/>
    /// enabled — the shape the bench observations in #544 were taken against.
    /// </summary>
    /// <remarks>
    /// The disabled channels are the point. Adding only the enabled ones would make every mask
    /// contiguous from zero, which cannot distinguish "the decoder counted and ordered the enabled
    /// channels" from "the decoder used the array index as the channel number" — the two agree for
    /// {0..N-1} and disagree for every real mask that skips a channel.
    /// </remarks>
    private static (FakeHost Host, AnalogChannel[] Channels) MaskedAnalogHost(int[] enabledChannelNumbers)
    {
        var host = new FakeHost { IsStreaming = true };
        var enabled = new HashSet<int>(enabledChannelNumbers);
        var channels = new AnalogChannel[16];
        for (var i = 0; i < channels.Length; i++)
        {
            channels[i] = host.AddAnalog(i, enabled: enabled.Contains(i));
        }
        return (host, channels);
    }

    private static DaqifiOutMessage AnalogFrame(uint timestamp, float value)
    {
        var frame = new DaqifiOutMessage { MsgTimeStamp = timestamp };
        frame.AnalogInDataFloat.Add(value);
        return frame;
    }

    /// <summary>
    /// A frame carrying raw ADC counts rather than pre-scaled floats — the shape every supported
    /// firmware sends, and the branch that runs the per-channel calibration.
    /// </summary>
    private static DaqifiOutMessage RawCountFrame(uint timestamp, params int[] counts)
    {
        var frame = new DaqifiOutMessage { MsgTimeStamp = timestamp };
        foreach (var count in counts)
        {
            frame.AnalogInData.Add(count);
        }
        return frame;
    }

    private static DaqifiOutMessage FullAnalogFrame(uint timestamp, params float[] values)
    {
        var frame = new DaqifiOutMessage { MsgTimeStamp = timestamp };
        foreach (var value in values)
        {
            frame.AnalogInDataFloat.Add(value);
        }
        return frame;
    }

    /// <summary>
    /// An <see cref="IDeviceOperationHost"/> that records the decoder's calls back into the device
    /// in order. Only the members the decoder uses are implemented; the rest throw, so a future
    /// change that makes the decoder reach for device I/O fails loudly instead of quietly.
    /// </summary>
    private sealed class FakeHost : IDeviceOperationHost
    {
        private readonly List<IChannel> _channels = new();
        private long _channelStateVersion;

        public List<string> Calls { get; } = new();

        public Action<StreamFrameDiscardedEventArgs>? OnDiscard { get; set; }

        public TimestampGapEventArgs? LastGap { get; set; }

        public Exception? LastDecodeFailure { get; private set; }

        public bool IsStreaming { get; set; }
        public bool SendStreamStop() => throw new NotSupportedException();

        /// <summary>
        /// The device's reported metadata. The firmware version defaults to one that does not
        /// latch a frame across sessions (the firmware fix shipped in v3.6.0), because that is
        /// what every test that is not about the latch wants: no first-frame hold, so a session's
        /// first frame is delivered as it arrives. A test about the latch sets it lower.
        /// </summary>
        public DeviceMetadata Metadata { get; private set; } = new() { FirmwareVersion = "3.8.0" };

        public void UpdateMetadata(Func<DeviceMetadata, DeviceMetadata> change) => Metadata = change(Metadata);

        public AnalogChannel AddAnalog(int number, bool enabled)
        {
            var channel = new AnalogChannel(number) { IsEnabled = enabled };
            Track(channel);
            return channel;
        }

        public IChannel AddDigital(
            int number, bool enabled, ChannelDirection direction = ChannelDirection.Input)
        {
            var channel = new DigitalChannel(number) { IsEnabled = enabled };
            channel.ApplyDirection(direction);
            Track(channel);
            return channel;
        }

        /// <summary>
        /// Adds a channel and wires up change tracking exactly as <c>DaqifiDevice</c> does, so the
        /// decoder's cache invalidation is exercised against the real contract: membership changes
        /// bump the version, and so does a direct write to <see cref="IChannel.IsEnabled"/>.
        /// </summary>
        private void Track(IChannel channel)
        {
            _channels.Add(channel);
            ((IChannelEnablementNotifier)channel).EnablementChanged += BumpChannelStateVersion;
            BumpChannelStateVersion();
        }

        private void BumpChannelStateVersion() => Interlocked.Increment(ref _channelStateVersion);

        /// <summary>
        /// How many times the decoder has asked for a channel snapshot. Counted rather than
        /// appended to <see cref="Calls"/> so the existing call-order assertions are unaffected.
        /// </summary>
        public int SnapshotChannelsCallCount { get; private set; }

        public IReadOnlyList<IChannel> SnapshotChannels()
        {
            SnapshotChannelsCallCount++;
            return _channels.ToArray();
        }

        public long ChannelStateVersion => Interlocked.Read(ref _channelStateVersion);

        public void RaiseStreamFrameDiscarded(StreamFrameDiscardedEventArgs e)
        {
            Calls.Add("discard");
            OnDiscard?.Invoke(e);
        }

        public void RaiseGapDetected(TimestampGapEventArgs e)
        {
            Calls.Add("gap");
            LastGap = e;
            OnGap?.Invoke();
        }

        public Action? OnRaw { get; set; }

        public Action? OnGap { get; set; }

        public DaqifiOutMessage? LastRaw { get; private set; }

        public void RaiseRawStreamFrame(DaqifiOutMessage message)
        {
            LastRaw = message;
            Calls.Add("raw");
            OnRaw?.Invoke();
        }

        /// <summary>Thrown from the middle of every decode while set.</summary>
        public Exception? DecodeError { get; set; }

        /// <summary>Runs just before <see cref="DecodeError"/> is thrown.</summary>
        public Action? OnDecodeError { get; set; }

        public bool HasStreamFrameDecodedSubscribers
        {
            get
            {
                if (DecodeError is null)
                {
                    return field;
                }

                OnDecodeError?.Invoke();
                throw DecodeError;
            }
            set;
        }

        public List<StreamFrameDecodedEventArgs> Decoded { get; } = new();

        public Action<StreamFrameDecodedEventArgs>? OnDecoded { get; set; }

        public void RaiseStreamFrameDecoded(StreamFrameDecodedEventArgs e)
        {
            Calls.Add("decoded");
            Decoded.Add(e);
            OnDecoded?.Invoke(e);
        }

        /// <summary>Runs while a decode failure is being counted, before it is reported.</summary>
        public Action? OnPrepareDecodeFailure { get; set; }

        public Action? PrepareStreamDecodeFailure(Exception error)
        {
            OnPrepareDecodeFailure?.Invoke();
            return () =>
            {
                Calls.Add("decode-failure");
                LastDecodeFailure = error;
            };
        }

        // Not part of the decode path.
        public bool IsConnected => throw new NotSupportedException();
        public int SampleRateHz => throw new NotSupportedException();
        public void StopStreaming() => throw new NotSupportedException();
        public void StartStreaming() => throw new NotSupportedException();
        public void Disconnect() => throw new NotSupportedException();
        public void Send<T>(IOutboundMessage<T> message) => throw new NotSupportedException();
        public void WithChannelsLock(Action action) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> DrainErrorQueueAsync(
            int maxIterations = 256,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RunExclusiveAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool Supports(DeviceFeature feature) => throw new NotSupportedException();
        public void EnsureSupported(DeviceFeature feature) => throw new NotSupportedException();
        public FeatureNotSupportedException CreateFeatureNotSupportedException(DeviceFeature feature, IReadOnlyList<string> rawDeviceResponse)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// A switch for a <see cref="IChannel.SampleReceived"/> subscriber that throws while
    /// <see cref="Error"/> is set. A throwing subscriber is the realistic shape of a decode that
    /// fails — it propagates out of the per-channel push and into the frame's catch — and is the
    /// same lever <c>DeviceErrorSurfaceTests</c> uses.
    /// </summary>
    private sealed class ThrowSwitch
    {
        public Exception? Error { get; set; } = new InvalidOperationException("decode consumer is broken");
    }

    #endregion
}
