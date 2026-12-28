using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Internal;
using Microsoft.Extensions.Time.Testing;
using System;
using System.Collections.Generic;
using Xunit;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// Unit tests for <see cref="StreamFrameGate"/>, the cross-session leftover-frame guard
/// (daqifi-nyquist-firmware #533). A tick frequency of 1000 Hz is used throughout so one tick is
/// one millisecond and the window arithmetic can be read off the timestamps directly.
/// </summary>
public class StreamFrameGateTests
{
    private const uint TicksPerSecond = 1000;

    [Fact]
    public void IsValidating_FalseWithoutACounterReference()
    {
        // Nothing was ever seen, so there is nothing to compare a first frame against: the gate
        // stands aside rather than guessing.
        var gate = new StreamFrameGate();
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        Assert.False(gate.IsValidating);
    }

    [Fact]
    public void IsValidating_TrueOnceAFrameHasBeenSeen()
    {
        var gate = new StreamFrameGate();
        gate.TrackFrame(1000);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        Assert.True(gate.IsValidating);
    }

    [Fact]
    public void LeftoverInsideTheWindow_IsRejected_AndAGenuineFrameOpensTheGate()
    {
        // 1 Hz -> 1000-tick sample period -> 2500-tick window.
        var gate = new StreamFrameGate();
        gate.TrackFrame(10_000);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        // Latched frame: one sample period past the previous session's last frame.
        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(11_000)));
        Assert.Equal(1, gate.DiscardedFrameCount);
        Assert.True(gate.IsValidating);

        // Genuine first frame: a full stop-to-start gap on.
        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(40_000)));
        Assert.False(gate.IsValidating); // gate steps aside for the rest of the session
    }

    [Fact]
    public void CounterWrap_GenuineFrameAfterTheWrapIsNotMistakenForALeftover()
    {
        // The counter is a uint that wraps. Measured with modular subtraction this frame is 11_001
        // ticks past the reference and therefore genuine; measured naively it looks like a large
        // negative delta, which would put it inside the window and drop real data.
        var gate = new StreamFrameGate();
        gate.TrackFrame(uint.MaxValue - 1000);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(10_000)));
        Assert.Equal(0, gate.DiscardedFrameCount);
    }

    [Fact]
    public void CounterWrap_LeftoverStraddlingTheWrapIsStillRejected()
    {
        // Reference sits 1001 ticks below the wrap; the latched frame lands 500 ticks past it,
        // 1501 ticks on in modular terms — inside the 2500-tick window.
        var gate = new StreamFrameGate();
        gate.TrackFrame(uint.MaxValue - 1000);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(500)));
        Assert.Equal(1, gate.DiscardedFrameCount);
    }

    [Fact]
    public void WindowScalesWithTheSampleRate()
    {
        // The same 300-tick delta is well inside one sample period at 1 Hz and several periods on
        // at 10 Hz. A fixed seconds-based window would drop the second case.
        var slow = new StreamFrameGate();
        slow.TrackFrame(10_000);
        slow.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true); // window 2500 ticks
        Assert.True(slow.IsLeftoverFromPreviousSession(Frame(10_300)));

        var fast = new StreamFrameGate();
        fast.TrackFrame(10_000);
        fast.BeginSession(TicksPerSecond, streamingFrequencyHz: 10, deviceLatchesFrames: true); // window 250 ticks
        Assert.False(fast.IsLeftoverFromPreviousSession(Frame(10_300)));
    }

    [Fact]
    public void UnknownRate_FallsBackToTheWidestWindow()
    {
        // A session started without a usable rate assumes the device's slowest, which is the
        // conservative choice: the widest window.
        var gate = new StreamFrameGate();
        gate.TrackFrame(10_000);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 0, deviceLatchesFrames: true);

        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(12_000)));  // inside 2500
        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(13_000))); // 3000 ticks on: genuine
    }

    [Fact]
    public void UnknownTickFrequency_FallsBackToTheDefault()
    {
        // 50 MHz default tick rate at 1 Hz -> a 125_000_000-tick window.
        var gate = new StreamFrameGate();
        gate.TrackFrame(0);
        gate.BeginSession(timestampFrequency: 0, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(100_000_000)));
        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(130_000_000)));
    }

    [Fact]
    public void QuickRestart_DiscardsABoundedPrefixInsteadOfCascading()
    {
        // Worst case for the heuristic: a restart so fast that genuine frames land inside the
        // window. Because every frame is measured against the counter fixed at session start, the
        // deltas grow by one period each time and the run ends on its own — two discards here, not
        // an unbounded cascade. (Measuring against the *previous* frame instead would discard every
        // frame in the session, each sitting one period from its discarded predecessor.)
        var gate = new StreamFrameGate();
        gate.TrackFrame(0);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true); // window 2500 ticks

        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(1000)));
        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(2000)));
        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(3000)));
        Assert.Equal(2, gate.DiscardedFrameCount);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 200)]
    [InlineData(1, 999)]
    [InlineData(10, 20)]
    [InlineData(10, 500)]
    public void QuickRestart_OnFirmwareThatLatchesNothing_KeepsEverySampleOfTheNewSession(int rateHz, int pauseMs)
    {
        // The device is stopped and started again shortly after its last frame, and its counter
        // went on meanwhile. Its first frame comes one sample period after the start.
        var clock = new FakeTimeProvider();
        var gate = new StreamFrameGate(clock);
        gate.TrackFrame(1000);
        clock.Advance(TimeSpan.FromMilliseconds(pauseMs));

        gate.BeginSession(TicksPerSecond, rateHz, deviceLatchesFrames: false);

        Assert.False(gate.IsLeftoverFromPreviousSession(Frame((uint)(1000 + pauseMs + (1000 / rateHz)))));
        Assert.Equal(0, gate.DiscardedFrameCount);
    }

    [Theory]
    [InlineData(200, 1300)]
    [InlineData(95, 1205)] // the last frame arrived 10 ms late, and the new session began at tick 1105
    [InlineData(60, 1210)] // 50 ms late, and it began at tick 1110
    public void FrameSentBeforeTheRestart_OnFirmwareThatLatchesNothing_IsStillRejected(int pauseMs, uint firstOfNewSession)
    {
        // The frame of tick 1100 was on its way when the new session began.
        var clock = new FakeTimeProvider();
        var gate = new StreamFrameGate(clock);
        gate.TrackFrame(1000);
        clock.Advance(TimeSpan.FromMilliseconds(pauseMs));

        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 10, deviceLatchesFrames: false);

        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(1100)));
        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(firstOfNewSession)));
    }

    [Theory]
    [InlineData(1000, 1000)]
    [InlineData(1000, 1)] // the old samples must not get into a stream at another rate either
    public void ManyFramesOnTheirWay_OnFirmwareThatLatchesNothing_AreAllRejected(int oldRateHz, int newRateHz)
    {
        // Seen on a Nyquist 1 with firmware 3.10.0 over USB: stopped and started again at once at
        // 1,000 Hz, it still delivers old frames, and its new ones begin some 20 ms later.
        const uint clockHz = 42_000_000;
        var oldPeriod = clockHz / (uint)oldRateHz;
        var newPeriod = clockHz / (uint)newRateHz;
        var clock = new FakeTimeProvider();
        var gate = new StreamFrameGate(clock);
        gate.BeginSession(clockHz, oldRateHz, deviceLatchesFrames: false);
        gate.TrackFrame(5000);

        gate.BeginSession(clockHz, newRateHz, deviceLatchesFrames: false);

        for (uint i = 1; i <= 20; i++)
        {
            Assert.True(gate.IsLeftoverFromPreviousSession(Frame(5000 + (i * oldPeriod))), $"old frame {i}");
        }

        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(5000 + (20 * oldPeriod) + 900_000 + newPeriod)));
        Assert.False(gate.IsValidating);
        Assert.Equal(20, gate.DiscardedFrameCount);
    }

    [Fact]
    public void FirstFrameOfAFasterSession_AtTheStepOfTheOldOne_IsKept()
    {
        // 1 Hz, stopped 900 ms after its last frame and started at 10 Hz: the first new frame is due
        // at the very tick at which the old stream would have sent its next one.
        var clock = new FakeTimeProvider();
        var gate = new StreamFrameGate(clock);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: false);
        gate.TrackFrame(1000);
        clock.Advance(TimeSpan.FromMilliseconds(900));
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 10, deviceLatchesFrames: false);

        Assert.Equal([2000u, 2100u, 2200u], Deliver(gate, 2000, 2100, 2200));
        Assert.Equal(0, gate.DiscardedFrameCount);
    }

    [Theory]
    [InlineData(2350)] // the new session begins after a gap
    [InlineData(2200)] // its first frame is at the step of the old one
    public void ManyFramesOnTheirWay_IntoAFasterSession_AreAllRejected(uint firstOfNewSession)
    {
        var gate = new StreamFrameGate(new FakeTimeProvider());
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 10, deviceLatchesFrames: false);
        gate.TrackFrame(1500);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 100, deviceLatchesFrames: false);

        var delivered = Deliver(
            gate,
            1600, 1700, 1800, 1900, 2000, 2100,
            firstOfNewSession, firstOfNewSession + 10, firstOfNewSession + 20);

        Assert.Equal([firstOfNewSession, firstOfNewSession + 10, firstOfNewSession + 20], delivered);
        Assert.Equal(6, gate.DiscardedFrameCount);
        Assert.False(gate.IsAwaitingFirstFramePair);
    }

    [Fact]
    public void FramesAtTheStepOfTheOldSession_AreKeptOnceTheyAreTooNewToBeOld()
    {
        // The device cannot have stamped a frame more than a second after the last one before the
        // new session began, so a stream is never withheld for longer.
        var gate = new StreamFrameGate(new FakeTimeProvider());
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 10, deviceLatchesFrames: false);
        gate.TrackFrame(1000);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 10, deviceLatchesFrames: false);

        for (uint i = 1; i <= 10; i++)
        {
            Assert.True(gate.IsLeftoverFromPreviousSession(Frame(1000 + (i * 100))));
        }

        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(2100)));
    }

    [Fact]
    public void CounterThatWrappedDuringThePause_OnFirmwareThatLatchesNothing_IsNotALeftover()
    {
        // The counter wraps once in the pause, so the first frame is 100 ticks past the last one.
        var clock = new FakeTimeProvider();
        var gate = new StreamFrameGate(clock);
        gate.TrackFrame(1000);
        clock.Advance(TimeSpan.FromMilliseconds(uint.MaxValue));

        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: false);

        Assert.False(gate.IsValidating);
    }

    [Fact]
    public void DiscardsAreCappedSoAStreamCanNeverBeWithheldIndefinitely()
    {
        // A device whose counter barely advances would otherwise be discarded forever. After the
        // cap the gate gives up and lets everything through.
        var gate = new StreamFrameGate();
        gate.TrackFrame(0);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        for (uint ts = 1; ts <= StreamFrameGate.MaxDiscardedFrames; ts++)
        {
            Assert.True(gate.IsLeftoverFromPreviousSession(Frame(ts)));
        }

        Assert.Equal(StreamFrameGate.MaxDiscardedFrames, gate.DiscardedFrameCount);
        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(StreamFrameGate.MaxDiscardedFrames + 1)));
        Assert.False(gate.IsValidating);
    }

    [Fact]
    public void BeginSession_ResetsTheDiscardCountAndRe_AnchorsTheReference()
    {
        var gate = new StreamFrameGate();
        gate.TrackFrame(0);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);
        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(1000)));
        Assert.Equal(1, gate.DiscardedFrameCount);

        // The next session is anchored to the last frame seen (1000), not to the old reference.
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);
        Assert.Equal(0, gate.DiscardedFrameCount);
        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(2000)));  // 1000 ticks past 1000
        Assert.False(gate.IsLeftoverFromPreviousSession(Frame(60_000)));
    }

    // The guard for a session with no counter reference of its own — the first session of a
    // device instance. It holds the first frame and judges it against the next one, because on
    // its own there is nothing to judge it against.
    #region The first session of a device instance (#773)

    [Fact]
    public void BeginSession_ArmsTheHoldInsteadOfTheReferencePath()
    {
        var gate = new StreamFrameGate();
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        Assert.True(gate.IsAwaitingFirstFramePair);
        Assert.False(gate.IsValidating); // the two paths are mutually exclusive
    }

    [Fact]
    public void BeginSession_LeavesTheHoldDisarmedUnlessTheCallerAsksForIt()
    {
        // The hold costs a sample period of latency, so the caller turns it on only for the
        // firmware that latches a frame across sessions.
        var gate = new StreamFrameGate();
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: false);

        Assert.False(gate.IsAwaitingFirstFramePair);
    }

    [Fact]
    public void BeginSession_LeavesTheHoldDisarmedOnceTheInstanceHasAReference()
    {
        // From the second session on, the reference path recognizes the latched frame on
        // arrival and nothing has to be held.
        var gate = new StreamFrameGate();
        gate.TrackFrame(1000);
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        Assert.False(gate.IsAwaitingFirstFramePair);
        Assert.True(gate.IsValidating);
    }

    [Fact]
    public void TheFirstFrameIsHeld()
    {
        var gate = new StreamFrameGate();
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        Assert.Equal(StreamFrameAdmission.Hold, gate.AdmitFirstFrameOfSession(Frame(1000), out var held));
        Assert.Null(held);
        Assert.True(gate.IsAwaitingFirstFramePair);
    }

    [Fact]
    public void AFrameWhoseSuccessorIsASamplePeriodOn_IsReleasedBeforeIt()
    {
        // 1 Hz -> 1000-tick sample period -> 2500-tick window. Two frames one period apart
        // belong to the same session, and the held one is the session's anchor.
        var gate = new StreamFrameGate();
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);
        gate.AdmitFirstFrameOfSession(Frame(1000), out _);

        var admission = gate.AdmitFirstFrameOfSession(Frame(2000), out var held);

        Assert.Equal(StreamFrameAdmission.ReleaseHeldFrameThenThisOne, admission);
        Assert.Equal(1000u, held!.MsgTimeStamp);
        Assert.Equal(0, gate.DiscardedFrameCount);
        Assert.False(gate.IsAwaitingFirstFramePair); // the gate steps aside for the session
    }

    [Fact]
    public void AFrameWhoseSuccessorIsAWholeGapOn_IsDiscarded_AndTheSuccessorIsHeldInstead()
    {
        var gate = new StreamFrameGate();
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);
        gate.AdmitFirstFrameOfSession(Frame(10_000), out _);

        // 66.841 s on: the latched frame and the session's own first frame.
        var admission = gate.AdmitFirstFrameOfSession(Frame(76_841), out var held);

        Assert.Equal(StreamFrameAdmission.DiscardHeldFrame, admission);
        Assert.Equal(10_000u, held!.MsgTimeStamp);
        Assert.Equal(1, gate.DiscardedFrameCount);
        Assert.True(gate.IsAwaitingFirstFramePair); // still holding, now the frame at 76_841

        // The pair that follows is coherent, so the session's own frame is released first.
        Assert.Equal(
            StreamFrameAdmission.ReleaseHeldFrameThenThisOne,
            gate.AdmitFirstFrameOfSession(Frame(77_841), out var anchor));
        Assert.Equal(76_841u, anchor!.MsgTimeStamp);
    }

    [Fact]
    public void CounterWrap_AFramePairStraddlingTheWrapIsStillCoherent()
    {
        // Modular subtraction keeps the pair one sample period apart across the counter's
        // wrap; measured naively the successor would look like a huge jump back and the
        // session's own first frame would be thrown away.
        var gate = new StreamFrameGate();
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);
        gate.AdmitFirstFrameOfSession(Frame(uint.MaxValue - 400), out _);

        var admission = gate.AdmitFirstFrameOfSession(Frame(599), out var held);

        Assert.Equal(StreamFrameAdmission.ReleaseHeldFrameThenThisOne, admission);
        Assert.Equal(uint.MaxValue - 400, held!.MsgTimeStamp);
        Assert.Equal(0, gate.DiscardedFrameCount);
    }

    [Fact]
    public void FirstFramePair_DiscardsAreCapped()
    {
        // A device whose counter jumps on every frame would otherwise hold back the whole
        // session, one frame at a time.
        var gate = new StreamFrameGate();
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);
        gate.AdmitFirstFrameOfSession(Frame(100_000), out _);

        for (uint ts = 200_000; ts <= 600_000; ts += 100_000)
        {
            Assert.Equal(
                StreamFrameAdmission.DiscardHeldFrame,
                gate.AdmitFirstFrameOfSession(Frame(ts), out _));
        }

        Assert.Equal(StreamFrameGate.MaxDiscardedFrames, gate.DiscardedFrameCount);
        Assert.Equal(
            StreamFrameAdmission.ReleaseHeldFrameThenThisOne,
            gate.AdmitFirstFrameOfSession(Frame(700_000), out var held));
        Assert.Equal(600_000u, held!.MsgTimeStamp);
    }

    [Fact]
    public void BeginSession_DropsAFrameThePreviousSessionHeld()
    {
        // The stream stopped while a frame was held. That frame belongs to the session that
        // ended, so the next session must not release it into its own data.
        var gate = new StreamFrameGate();
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);
        gate.AdmitFirstFrameOfSession(Frame(1000), out _);

        // The held frame was seen, so the next session has a counter reference and uses the
        // reference path — which recognizes a latched frame one sample period past it.
        gate.BeginSession(TicksPerSecond, streamingFrequencyHz: 1, deviceLatchesFrames: true);

        Assert.False(gate.IsAwaitingFirstFramePair);
        Assert.True(gate.IsValidating);
        Assert.True(gate.IsLeftoverFromPreviousSession(Frame(2000)));
    }

    #endregion

    private static DaqifiOutMessage Frame(uint timestamp) => new() { MsgTimeStamp = timestamp };

    /// <summary>Offers frames to the gate as the decoder does, and returns those it lets through.</summary>
    private static List<uint> Deliver(StreamFrameGate gate, params uint[] ticks)
    {
        var delivered = new List<uint>();
        foreach (var tick in ticks)
        {
            var frame = Frame(tick);
            if (gate.IsValidating && (gate.HoldIfAmbiguous(frame) || gate.IsLeftoverFromPreviousSession(frame)))
            {
                continue;
            }

            if (!gate.IsAwaitingFirstFramePair)
            {
                gate.TrackFrame(tick);
                delivered.Add(tick);
                continue;
            }

            var admission = gate.AdmitFirstFrameOfSession(frame, out var held);
            if (admission == StreamFrameAdmission.ReleaseHeldFrameThenThisOne)
            {
                delivered.Add(held!.MsgTimeStamp);
            }

            if (admission is StreamFrameAdmission.ReleaseHeldFrameThenThisOne
                or StreamFrameAdmission.DiscardHeldFrameAndReleaseThisOne)
            {
                delivered.Add(tick);
            }
        }

        return delivered;
    }
}
