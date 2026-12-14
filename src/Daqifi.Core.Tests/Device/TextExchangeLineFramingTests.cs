using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using System.Text;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Coverage for how the SCPI text exchange frames the device's reply (issue #538).
/// </summary>
/// <remarks>
/// The exchange decides that the device has answered by counting the lines its parser produces, so
/// a reply the parser cannot turn into a line is a reply the exchange cannot see: it waits out its
/// whole first-response timeout for an answer that is already in the buffer, holding the device
/// operation lock the entire time. The DAQiFi firmware sends two such shapes — a bare-LF reply
/// (<c>SYSTem:LOG:CLEar</c>, <c>SYSTem:LOG:TEST</c>) and a blank line (the terminator of a
/// <c>SYSTem:LOG?</c> dump, which is the whole reply when the log is empty). Measured on a bench
/// Nq1 running firmware 3.7.2: both cost 1.5-2.0 s on top of the ~1.05 s a CRLF reply takes.
/// </remarks>
public class TextExchangeLineFramingTests
{
    /// <summary>
    /// First-response timeout used by the timing assertions. Large enough that "recognised the
    /// reply" and "waited the timeout out" are far apart even on a loaded CI machine.
    /// </summary>
    private const int ResponseTimeoutMs = 3000;

    private const int CompletionTimeoutMs = 150;

    /// <summary>
    /// Completion timeout for the fragmented-reply test, on the device's stepped clock. The two
    /// constants below it are sized against it, and two things have to be true at once:
    /// </summary>
    /// <remarks>
    /// <para>
    /// One fragment gap must stay inside this window, or a wait loop that DOES restart its window
    /// looks like one that cut the reply short. And the fragments must span longer than the window
    /// in total, or the test passes for a loop that never restarts anything:
    /// (<see cref="StagedFragmentCount"/> - 1) x <see cref="StageGapMs"/> = 15 x 400 ms = 6 s,
    /// against a 500 ms window.
    /// </para>
    /// <para>
    /// Both used to be wall-clock quantities, and the first kept failing on the macOS runner: the
    /// gap was paced by a stopwatch in the stream, so a single scheduling stall of ~450 ms inside one
    /// 50 ms gap was a reply that really did go quiet for longer than the window, and the exchange
    /// correctly returned what it had (issues #666, #702, #1128). Every widening of the margin only
    /// moved the stall it took. Now the test owns the device's clock and moves it exactly
    /// <see cref="StageGapMs"/> between fragments, and only after the reader has delivered the
    /// previous one and the exchange has seen it and armed its next wait, so a stall on the runner
    /// costs real time and no device time at all. That is why the gap can sit at 80% of the window:
    /// nothing can stretch it.
    /// </para>
    /// </remarks>
    private const int StagedCompletionTimeoutMs = 500;

    /// <summary>
    /// Device time the test steps the clock between fragments; see
    /// <see cref="StagedCompletionTimeoutMs"/>.
    /// </summary>
    private const int StageGapMs = 400;

    /// <summary>
    /// How many fragments the staged reply is dribbled out in. Enough that the fragments outlast
    /// one completion window many times over, even though each gap is inside it.
    /// </summary>
    private const int StagedFragmentCount = 16;

    /// <summary>
    /// How long an idle read parks the consumer thread for, in real time. Only the polling
    /// interval: it decides how soon the reader notices a fragment the test has handed over, and
    /// plays no part in the gaps the exchange measures.
    /// </summary>
    private const int IdleReadSleepMs = 10;

    [Fact]
    public async Task ExecuteTextCommand_WhenTheDeviceAnswersWithABareLineFeed_ReturnsTheLine()
    {
        // The firmware's ack for SYSTem:LOG:CLEar, byte for byte. A CRLF-only parser never finds a
        // terminator, so before the fix this line was not merely late — it was lost entirely, and
        // the caller got an empty response after the full timeout.
        using var transport = new ScriptedReplyTransport("Log cleared\n");
        using var device = new LineFramingTestableDevice("Bare LF Device", transport);

        device.Connect();

        var lines = await device.CallAsync(() => transport.Release());

        Assert.Equal(new[] { "Log cleared" }, lines);

        device.Disconnect();
    }

    [Fact]
    public async Task ExecuteTextCommand_WhenTheDeviceAnswersWithABareLineFeed_DoesNotWaitOutTheTimeout()
    {
        // The half of #538 that is about time rather than content: the reply arrives immediately,
        // so the exchange must finish in roughly the completion timeout, not the response timeout.
        using var transport = new ScriptedReplyTransport("Added test log messages\n");
        using var device = new LineFramingTestableDevice("Prompt Ack Device", transport);

        device.Connect();

        var lines = await device.CallAsync(() => transport.Release());

        Assert.Equal(new[] { "Added test log messages" }, lines);
        AssertRecognisedTheReply(device);

        device.Disconnect();
    }

    [Fact]
    public async Task ExecuteTextCommand_WhenTheDeviceAnswersWithOnlyABlankLine_DoesNotWaitOutTheTimeout()
    {
        // An empty SYSTem:LOG? answers with a lone CRLF and nothing else — measured on the bench,
        // three trials, every one 2 bytes in 6 ms. It carries no content, but it is proof that the
        // device answered, and treating it as silence cost the caller the full 2 s response
        // timeout on what is the normal case for a healthy device.
        using var transport = new ScriptedReplyTransport("\r\n");
        using var device = new LineFramingTestableDevice("Empty Log Device", transport);

        device.Connect();

        var lines = await device.CallAsync(() => transport.Release());

        AssertRecognisedTheReply(device);

        // ...and the blank line stays out of the caller's result. It is evidence for the wait
        // loop, not content: every caller of this seam parses lines, and none of them ever saw a
        // blank one before.
        Assert.Empty(lines);

        device.Disconnect();
    }

    [Fact]
    public async Task ExecuteTextCommand_WhenTheDeviceSaysNothingAtAll_StillWaitsForTheFullTimeout()
    {
        // The control that keeps the fix honest. Counting blank lines as an answer must not turn
        // an unresponsive device into one that answered quickly — a silent link is still a silent
        // link, and the caller is entitled to the full first-response window before it gives up.
        // On a stepped clock (issue #637). The window this asserts is three seconds long, and it
        // used to be three seconds of the suite's wall time — for a test whose whole point is that
        // nothing happens during them. Stepping the device's clock instead measures the same
        // property more precisely: the old bound allowed the exchange to give up half a second
        // early, because that slack was what kept a loaded runner from failing a correct
        // implementation. A clock nobody else can move needs no slack.
        var clock = new FakeTimeProvider();
        using var transport = new ScriptedReplyTransport("\r\n");
        using var device = new LineFramingTestableDevice("Silent Device", transport);
        device.SetTimeProviderForTesting(clock);

        device.Connect();

        var call = device.CallAsync(() => { /* never released: nothing reaches the stream */ });

        // Advance in slices and count them, rather than jumping straight to the deadline: the
        // quantity under test is how much device time the exchange consumed before it gave up, and
        // a single jump past the deadline would prove only that it finished eventually.
        //
        // Over-advancing is safe in the direction that matters. The exchange registers its wait
        // when it reaches it, so a slice that lands before the registration just moves the clock
        // on — which can only make the total larger, never smaller. An exchange that gave up early
        // therefore still shows up as a total short of the timeout.
        var advanced = await FakeClockPump.UntilAsync(
            clock,
            call,
            TimeSpan.FromMilliseconds(250),
            "the exchange never finished waiting out its response window.");

        var lines = await call;
        Assert.Empty(lines);

        // The mirror of AssertRecognisedTheReply: silence must leave the exchange with nothing it
        // would keep as an answer. If counting blank lines ever started counting a device that sent
        // none, this flips to true here while the elapsed check below stays happily green.
        Assert.False(
            device.RecognisedTheReply,
            "A silent device left the exchange believing it had been answered.");

        Assert.True(
            advanced >= TimeSpan.FromMilliseconds(ResponseTimeoutMs),
            $"A silent device should have used the whole {ResponseTimeoutMs}ms response window, "
            + $"but the exchange gave up after {advanced.TotalMilliseconds:F0}ms of device time.");

        device.Disconnect();
    }

    [Fact]
    public async Task ExecuteTextCommand_WhenTheDeviceAnswersWithCarriageReturnLineFeed_IsUnchanged()
    {
        // The shape almost every reply uses. This is the check that actually matters, because the
        // risk of splitting on LF instead of CRLF is that the carriage return leaks into the line.
        using var transport = new ScriptedReplyTransport("0,\"No error\"\r\n");
        using var device = new LineFramingTestableDevice("CRLF Device", transport);

        device.Connect();

        var lines = await device.CallAsync(() => transport.Release());

        Assert.Equal(new[] { "0,\"No error\"" }, lines);

        device.Disconnect();
    }

    [Fact]
    public async Task ExecuteTextCommand_WhenTheReplyMixesBothLineEndings_ReturnsEveryLineInOrder()
    {
        // A multi-line dump terminated by the firmware's trailing blank line, with a bare-LF ack
        // in the middle for good measure. The blank is consumed by the exchange; everything else
        // reaches the caller in the order the device sent it.
        using var transport = new ScriptedReplyTransport(
            "Sample queue resize skipped\r\nLog cleared\ndiag: mask=0x0001\r\n\r\n");
        using var device = new LineFramingTestableDevice("Mixed Device", transport);

        device.Connect();

        var lines = await device.CallAsync(() => transport.Release());

        Assert.Equal(
            new[] { "Sample queue resize skipped", "Log cleared", "diag: mask=0x0001" },
            lines);

        device.Disconnect();
    }

    [Fact]
    public async Task ExecuteTextCommand_WhenTheDeviceAnswersInFragmentsSpacedApart_ReturnsEveryLine()
    {
        // The property the inactivity tail exists for, and the one an event-driven wait loop is
        // most likely to get wrong: every line must restart the completion window, so a device
        // that dribbles its answer out over more than one completion timeout in total is never cut
        // off part-way. A loop that instead measured its deadline from when it started waiting
        // would return the first few lines here and drop the rest.
        //
        // Paced on a stepped clock (issue #1128). The test hands each fragment over, waits until
        // the reader has delivered it AND the exchange has seen it and armed its next wait, and
        // only then moves the device's clock on by StageGapMs. Both waits matter: the reader and
        // the exchange run on different threads, and a stall on either one (PR #1133 review) would
        // otherwise let the test step the clock past a line the exchange had not yet seen. With
        // both, every gap the exchange can measure is exactly StageGapMs whatever the runner is
        // doing. The sizing is in the note on StagedCompletionTimeoutMs.
        var expected = Enumerable.Range(1, StagedFragmentCount).Select(i => $"line{i}").ToArray();

        var clock = new FakeTimeProvider();
        var deviceClock = new CompletionWaitObservingClock(
            clock,
            TimeSpan.FromMilliseconds(StagedCompletionTimeoutMs));
        using var transport = new ScriptedReplyTransport(
            clock,
            expected.Select(line => $"{line}\r\n").ToArray());
        using var device = new LineFramingTestableDevice("Fragmented Device", transport);
        device.SetTimeProviderForTesting(deviceClock);

        device.Connect();

        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = device.CallAsync(
            () =>
            {
                transport.Release();
                released.TrySetResult();
            },
            completionTimeoutMs: StagedCompletionTimeoutMs);

        // The exchange lets the reader settle on the device clock before it sends anything. Still
        // in the first-response phase, so stepping past that costs the reply nothing.
        await FakeClockPump.UntilAsync(
            clock,
            released.Task,
            TimeSpan.FromMilliseconds(10),
            "the exchange never reached its setup action.");

        for (var i = 0; i < expected.Length && !call.IsCompleted; i++)
        {
            if (i > 0)
            {
                clock.Advance(TimeSpan.FromMilliseconds(StageGapMs));
            }

            // Taken before the hand-over. The exchange's previous wait was armed before this, and it
            // can only wake from that wait for the new fragment: its deadline is still ahead of the
            // clock, which nothing moves until the next arm is seen. So the next completion-phase
            // arm is the exchange coming back for more after this fragment, having read the clock
            // the test is holding still. A first-response arm (before line 1) is longer than the
            // window and does not count.
            var armedBefore = deviceClock.CompletionWaitsArmed;

            await transport.HandOverNextFragmentAsync().WaitAsync(FakeClockPump.DefaultRealTimeBound);

            // Also released by the call finishing, so an exchange that wrongly gave up shows up
            // as a short line list below rather than as a hang.
            await Task.WhenAny(deviceClock.WhenCompletionWaitArmedAfterAsync(armedBefore), call)
                .WaitAsync(FakeClockPump.DefaultRealTimeBound);
        }

        // Only now can the reply go quiet for a whole window.
        await FakeClockPump.UntilAsync(
            clock,
            call,
            TimeSpan.FromMilliseconds(50),
            "the exchange never finished after the last fragment.");

        var lines = await call;

        Assert.Equal(expected, lines);
        AssertRecognisedTheReply(device);

        // Without this the test would still pass if the pacing ever collapsed to nothing — every
        // line would arrive inside a single completion window and a wait loop that never restarted
        // its window would look correct. Asserting the reply really did outlast one window is what
        // makes the collection assertion above evidence for the property in the comment.
        //
        // Asked of the stream, on the device's clock, rather than worked out from the constants:
        // the call cannot return until a whole completion window has passed with no new line, so
        // its own elapsed time proves nothing. The span between the first and last fragment
        // reaching the reader is the quantity that has to outlast the window.
        var stagedSpanMs = transport.StagedSpan.TotalMilliseconds;
        Assert.True(stagedSpanMs > StagedCompletionTimeoutMs,
            $"The staged reply was handed over across {stagedSpanMs:F0} ms, which is inside one " +
            $"{StagedCompletionTimeoutMs} ms completion window: the fragments were not spaced apart, " +
            "so this test no longer exercises the window restarting on each line.");

        device.Disconnect();
    }

    [Fact]
    public async Task ExecuteTextCommand_WhenTheCallerCancelsWhileWaitingForAReply_ThrowsOperationCanceled()
    {
        // The wait for the device's reply is cancellable, and must stay cancellable however it is
        // implemented. A silent device would otherwise hold the operation lock for the whole
        // first-response window with nothing the caller could do about it.
        using var transport = new ScriptedReplyTransport("\r\n");
        using var device = new LineFramingTestableDevice("Cancelled Device", transport);

        device.Connect();

        using var cancellation = new CancellationTokenSource();

        // Armed from inside the setup action so it fires while the exchange is waiting for a reply
        // that is never released, rather than racing the validation that runs before it.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => device.CallAsync(
                () => cancellation.CancelAfter(50),
                cancellationToken: cancellation.Token));

        device.Disconnect();
    }

    private static void AssertRecognisedTheReply(LineFramingTestableDevice device)
    {
        // The exchange reports which branch its reply wait loop left by, so this asks it rather
        // than inferring the answer from a stopwatch.
        //
        // The bound this replaces was `elapsed < ResponseTimeoutMs - 1000`, i.e. "it finished well
        // inside the response timeout, so it must have recognised the reply". That inference
        // measures the runner as much as the exchange: the wait loop polls with
        // `await Task.Delay(50)`, and on a thread-pool-starved CI agent each of those continuations
        // can take a second to be scheduled — so an exchange that recognised the reply on its very
        // first poll still returns seconds later, and the stopwatch calls a fast path a timed-out
        // one. That is issue #634: 2129ms observed against a 2000ms bound, on a run where the
        // reply was recognised correctly the whole time, and green again on a re-run of the same
        // SHA. Reproduced here 10/10 under a starved pool, at 2.1-2.7s.
        //
        // Nothing is weakened by asking instead. The failure this guards against — a reply shape
        // the line framing cannot see, which is the whole of #538 — leaves the loop in its
        // first-response phase, so it still lands here as false. So does the #592 regression of a
        // reply that arrived before the loop's first poll going unnoticed. What the stopwatch
        // added on top of that was the machine's load, and that is all this drops.
        Assert.True(
            device.RecognisedTheReply,
            "The exchange never saw the reply as an answer, so it waited out its "
            + $"{ResponseTimeoutMs}ms first-response timeout instead of recognising it.");
    }

    /// <summary>Exposes the protected text-exchange entry point with the timeouts these tests need.</summary>
    private sealed class LineFramingTestableDevice : DaqifiDevice
    {
        public LineFramingTestableDevice(string name, IStreamTransport transport)
            : base(name, transport)
        {
        }

        /// <summary>
        /// What the last exchange's reply wait loop concluded: <c>true</c> if it found evidence the
        /// device answered, <c>false</c> if it sat out its whole first-response timeout, and
        /// <c>null</c> if no exchange has finished waiting yet — which is itself a failure for
        /// every caller of it here, and reads as one.
        /// </summary>
        public bool? RecognisedTheReply { get; private set; }

        /// <summary>
        /// Records <see cref="DaqifiDevice.OnReplyWaitCompleted"/> so a test can assert on the
        /// branch the exchange took rather than on how long it took to get there. Written on the
        /// exchange's own task and read only after awaiting it, so the await orders the two.
        /// </summary>
        internal override void OnReplyWaitCompleted(bool sawResponse) => RecognisedTheReply = sawResponse;

        public Task<IReadOnlyList<string>> CallAsync(
            Action setupAction,
            int? completionTimeoutMs = null,
            CancellationToken cancellationToken = default)
        {
            return ExecuteTextCommandAsync(
                setupAction,
                responseTimeout: TimeSpan.FromMilliseconds(ResponseTimeoutMs),
                completionTimeout: TimeSpan.FromMilliseconds(completionTimeoutMs ?? CompletionTimeoutMs),
                cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// The device's clock for the fragmented-reply test: a <see cref="FakeTimeProvider"/> that also
    /// counts the waits the exchange arms in its completion phase, so the test can tell when the
    /// exchange has come back for more after a fragment.
    /// </summary>
    /// <remarks>
    /// A completion-phase wait is any timer due within the completion window. The exchange arms one
    /// each time it goes back to waiting after a line, due exactly one window out when it has just
    /// restarted that window. First-response waits are due further out and are not counted.
    /// </remarks>
    private sealed class CompletionWaitObservingClock : TimeProvider
    {
        private readonly FakeTimeProvider _inner;
        private readonly TimeSpan _completionWindow;
        private readonly object _gate = new();
        private int _armed;
        private TaskCompletionSource? _nextArm;

        public CompletionWaitObservingClock(FakeTimeProvider inner, TimeSpan completionWindow)
        {
            _inner = inner;
            _completionWindow = completionWindow;
        }

        /// <summary>How many completion-phase waits have been armed so far.</summary>
        public int CompletionWaitsArmed
        {
            get
            {
                lock (_gate)
                {
                    return _armed;
                }
            }
        }

        /// <summary>Completes once more than <paramref name="count"/> completion-phase waits have been armed.</summary>
        public async Task WhenCompletionWaitArmedAfterAsync(int count)
        {
            while (true)
            {
                Task next;
                lock (_gate)
                {
                    if (_armed > count)
                    {
                        return;
                    }

                    _nextArm ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    next = _nextArm.Task;
                }

                await next.ConfigureAwait(false);
            }
        }

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);

            if (dueTime > TimeSpan.Zero && dueTime <= _completionWindow)
            {
                TaskCompletionSource? toSignal;
                lock (_gate)
                {
                    _armed++;
                    toSignal = _nextArm;
                    _nextArm = null;
                }

                toSignal?.TrySetResult();
            }

            return timer;
        }
    }

    /// <summary>
    /// Transport whose stream withholds one canned reply — raw bytes, so the line endings under
    /// test survive — until the setup action releases it.
    /// </summary>
    private sealed class ScriptedReplyTransport : IStreamTransport
    {
        public bool IsUsbConnection => false;

        private readonly ScriptedReplyStream _stream;
        private bool _isConnected;
        private bool _disposed;

        public ScriptedReplyTransport(string reply)
        {
            _stream = new ScriptedReplyStream(new[] { reply }, TimeProvider.System, handOverOnRequest: false);
        }

        /// <summary>
        /// A reply the device sends in fragments, each handed over only when the test asks for it
        /// with <see cref="HandOverNextFragmentAsync"/>. <paramref name="clock"/> is the device's,
        /// and is what <see cref="StagedSpan"/> is measured on.
        /// </summary>
        public ScriptedReplyTransport(TimeProvider clock, params string[] stages)
        {
            _stream = new ScriptedReplyStream(stages, clock, handOverOnRequest: true);
        }

        /// <summary>
        /// How long the stream took to hand over every stage, on the clock it was given: from the
        /// first fragment draining to the last one draining, or <see cref="TimeSpan.Zero"/> if
        /// fewer than two fragments were ever handed over. This is what the fragmented-reply test
        /// asserts is longer than one completion window.
        /// </summary>
        public TimeSpan StagedSpan => _stream.StagedSpan;

        /// <summary>
        /// Lets the next fragment reach the reader, and completes once the reader has come back for
        /// more after draining it. The reader parses and delivers what it read before it reads
        /// again, so by then the fragment's line has reached the exchange.
        /// </summary>
        public Task HandOverNextFragmentAsync() => _stream.HandOverNextStageAsync();

        public Stream Stream => _disposed
            ? throw new ObjectDisposedException(nameof(ScriptedReplyTransport))
            : _stream;

        public bool IsConnected => _isConnected && !_disposed;

        public string ConnectionInfo => _isConnected ? "Scripted: Connected" : "Scripted: Disconnected";

        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        /// <summary>Lets the canned reply reach the stream, as a device answering would.</summary>
        public void Release() => _stream.Release();

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ScriptedReplyTransport));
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
            if (_disposed) return;
            _isConnected = false;
            _disposed = true;
        }

        private sealed class ScriptedReplyStream : Stream
        {
            private readonly byte[][] _stages;
            private readonly TimeProvider _clock;
            private readonly object _gate = new();
            private bool _released;
            private int _permitted;
            private int _handedOver;
            private int _position;
            private TaskCompletionSource? _readerCameBack;
            private long _firstStageDrainedAt;
            private long _lastStageDrainedAt;

            public ScriptedReplyStream(string[] stages, TimeProvider clock, bool handOverOnRequest)
            {
                _stages = new byte[stages.Length][];
                for (var i = 0; i < stages.Length; i++)
                {
                    _stages[i] = Encoding.ASCII.GetBytes(stages[i]);
                }

                _clock = clock;
                _permitted = handOverOnRequest ? 0 : _stages.Length;
            }

            /// <summary>See <see cref="ScriptedReplyTransport.StagedSpan"/>.</summary>
            public TimeSpan StagedSpan
            {
                get
                {
                    lock (_gate)
                    {
                        return _handedOver < 2
                            ? TimeSpan.Zero
                            : _clock.GetElapsedTime(_firstStageDrainedAt, _lastStageDrainedAt);
                    }
                }
            }

            /// <summary>See <see cref="ScriptedReplyTransport.HandOverNextFragmentAsync"/>.</summary>
            public Task HandOverNextStageAsync()
            {
                lock (_gate)
                {
                    if (_permitted >= _stages.Length)
                    {
                        throw new InvalidOperationException("Every fragment has already been handed over.");
                    }

                    _permitted++;
                    _readerCameBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    return _readerCameBack.Task;
                }
            }

            public void Release()
            {
                lock (_gate)
                {
                    _released = true;
                }
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                lock (_gate)
                {
                    // Everything handed over so far is drained and the reader is asking for more:
                    // it parses and delivers what it read before it reads again, so the last
                    // fragment's line has reached the exchange by now.
                    if (_readerCameBack != null && _handedOver == _permitted)
                    {
                        _readerCameBack.TrySetResult();
                        _readerCameBack = null;
                    }

                    if (_released && _handedOver < _permitted)
                    {
                        var current = _stages[_handedOver];
                        var toCopy = Math.Min(count, current.Length - _position);
                        Array.Copy(current, _position, buffer, offset, toCopy);
                        _position += toCopy;

                        if (_position == current.Length)
                        {
                            var drainedAt = _clock.GetTimestamp();
                            if (_handedOver == 0)
                            {
                                _firstStageDrainedAt = drainedAt;
                            }

                            _lastStageDrainedAt = drainedAt;
                            _handedOver++;
                            _position = 0;
                        }

                        return toCopy;
                    }
                }

                // Idle link: nothing to hand over, and no busy-spin in the reader thread.
                Thread.Sleep(IdleReadSleepMs);
                return 0;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) { }
        }
    }
}
