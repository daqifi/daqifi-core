using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Tests.TestSupport;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Daqifi.Core.Tests.Communication.Consumers;

/// <summary>
/// Regression coverage for issue #383 — a consumer whose reader thread is parked in a slow
/// blocking read must still refuse a second reader on the same stream, and a read that merely
/// hits the stream's configured timeout must not be reported as an error.
/// </summary>
public class StreamMessageConsumerStallingReaderTests
{
    [Fact]
    public void Start_WhenStoppedReaderExitsWithinGrace_WaitsAndRestartsSameInstance()
    {
        QuickestRun.UntilNot<ConsumerThreadNotExitedException>(() =>
        {
            // The #383 recovery: a reader that outlives the stop budget but does return is absorbed by
            // Start()'s grace period, so the restart succeeds on the SAME instance. That is what makes
            // a bounded read timeout sufficient, and it means no second reader is ever put on the
            // stream. Release() lands while Start() is already waiting.
            using var stream = new StallingStream(Timeout.InfiniteTimeSpan);
            using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());

            consumer.Start();
            Assert.True(stream.WaitForReadEntered(TimeSpan.FromSeconds(15)));
            Assert.False(consumer.StopSafely(timeoutMs: 200));

            // A dedicated thread, not a System.Threading.Timer callback, releases the stale reader
            // while Start() is parked in its grace-period join below. A Timer callback is queued onto
            // the shared ThreadPool, which under CI load (many test classes running in parallel) can
            // be starved well past its 200ms due time — long enough to blow the join's 1000ms grace
            // and turn this into a flaky ConsumerThreadNotExitedException. A dedicated background
            // thread's Sleep is not subject to that queuing delay.
            var releaser = new Thread(() =>
            {
                Thread.Sleep(200);
                stream.Release();
            })
            {
                IsBackground = true,
                Name = "TestReleaser"
            };
            releaser.Start();

            // Join in `finally` — including when consumer.Start() itself throws — before the test's
            // `using` disposals run: a still-alive releaser calling stream.Release() after the stream
            // is disposed would throw ObjectDisposedException on a background thread, which is
            // process-terminating rather than a clean test failure. The join result is checked
            // afterward (rather than asserted inside `finally`) so it never masks a genuine exception
            // from consumer.Start().
            bool releaserJoined;
            try
            {
                consumer.Start();
            }
            finally
            {
                releaserJoined = releaser.Join(TimeSpan.FromSeconds(15));
            }

            Assert.True(releaserJoined, "releaser thread did not finish in time");
            Assert.True(consumer.IsRunning);
            Assert.True(consumer.StopSafely(timeoutMs: 15_000));
        });
    }

    [Fact]
    public void Start_WhenStoppedReaderNeverExits_StillRefusesASecondReader()
    {
        // A read that never returns means the stream is stuck. The guard must outlast the grace
        // period — a second reader on that stream is exactly the framing corruption it prevents.
        using var stream = new StallingStream(Timeout.InfiniteTimeSpan);
        using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());

        consumer.Start();
        Assert.True(stream.WaitForReadEntered(TimeSpan.FromSeconds(15)));
        Assert.False(consumer.StopSafely(timeoutMs: 200));

        Assert.Throws<ConsumerThreadNotExitedException>(() => consumer.Start());
        Assert.False(consumer.IsRunning);
        Assert.Equal(1, stream.ReadCount);

        stream.Release();
        WaitUntil.That(
            () => !IsConsumerThreadAlive(consumer),
            "the stalled reader never exited after Release",
            TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void ProcessMessages_WhenReadTimesOutWithSocketTimeout_DoesNotReportError()
    {
        // A synchronous NetworkStream read that expires on SO_RCVTIMEO surfaces as
        // IOException(SocketException TimedOut), not TimeoutException. With the short
        // operational receive timeout now applied to TCP connections, treating that as an
        // error would raise ErrorOccurred on every idle interval.
        using var stream = new TimingOutStream(
            () => new IOException("read timed out", new SocketException((int)SocketError.TimedOut)));
        using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());

        var errors = 0;
        consumer.ErrorOccurred += (_, _) => Interlocked.Increment(ref errors);

        consumer.Start();
        WaitUntil.That(
            () => stream.ReadCount >= 3,
            "the reader never issued timeout reads",
            TimeSpan.FromSeconds(15));
        Assert.True(consumer.StopSafely(timeoutMs: 15_000));

        Assert.Equal(0, Volatile.Read(ref errors));
    }

    [Fact]
    public void ProcessMessages_WhenReadFailsWithNonTimeoutIoError_StillReportsError()
    {
        // The benign-timeout carve-out must not swallow real I/O faults such as a reset peer.
        using var stream = new TimingOutStream(
            () => new IOException("connection reset", new SocketException((int)SocketError.ConnectionReset)));
        using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());

        Exception? captured = null;
        consumer.ErrorOccurred += (_, e) => captured ??= e.Error;

        consumer.Start();
        WaitUntil.That(
            () => captured != null,
            "the non-timeout I/O fault never reached ErrorOccurred",
            TimeSpan.FromSeconds(15));
        Assert.True(consumer.StopSafely(timeoutMs: 15_000));

        Assert.IsType<IOException>(captured);
    }

    [Fact]
    public void Start_RacedByTwoCallersDuringGrace_SpawnsOnlyOneReader()
    {
        // The grace period widened an existing window: two callers restarting concurrently could
        // both observe a cleared running flag, both wait out the grace, and then each spawn a
        // reader — two Stream.Read loops on one stream. Start() serializes the whole transition,
        // so exactly one replacement reader may exist.
        //
        // Driven through the grace window deliberately: both callers are parked in the stale-thread
        // join when that thread is released, which is the widest the race ever gets.
        using var stream = new ThreadCountingStallingStream();
        using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());

        consumer.Start();
        Assert.True(stream.WaitForReadEntered(TimeSpan.FromSeconds(15)));
        Assert.False(consumer.StopSafely(timeoutMs: 100));

        using var bothInStart = new CountdownEvent(2);
        var failures = new List<Exception>();
        var starters = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
        {
            bothInStart.Signal();
            try
            {
                consumer.Start();
            }
            catch (Exception ex)
            {
                lock (failures) { failures.Add(ex); }
            }
        })).ToArray();

        foreach (var t in starters) t.Start();
        Assert.True(bothInStart.Wait(TimeSpan.FromSeconds(15)));

        // Release the stale reader so both racers' grace joins complete at essentially the same
        // moment — the worst case for the race.
        Thread.Sleep(50);
        stream.Release();

        foreach (var t in starters) Assert.True(t.Join(TimeSpan.FromSeconds(10)));
        Assert.True(consumer.StopSafely(timeoutMs: 15_000));

        // One original reader plus at most one replacement. Three distinct reader threads means
        // two were spawned concurrently against the same stream.
        Assert.True(
            stream.DistinctReaderCount <= 2,
            $"{stream.DistinctReaderCount} distinct reader threads touched the stream; at most 2 (original + one replacement) is correct. Failures: {failures.Count}");
    }

    [Fact]
    public void Dispose_AfterATimedOutStop_StillJoinsTheSurvivingReader()
    {
        // StopSafely short-circuits when the consumer is already stopped, which is precisely the
        // state a timed-out stop leaves: running flag cleared, reader still alive in its read. So
        // Dispose() must wait on that thread itself, or it returns while a reader still holds the
        // stream — the owner believes teardown is complete when it isn't.
        var stream = new ThreadCountingStallingStream();
        var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());
        try
        {
            consumer.Start();
            Assert.True(stream.WaitForReadEntered(TimeSpan.FromSeconds(15)));

            // Timed-out stop: _isRunning is now false but the reader is still parked in Read().
            Assert.False(consumer.StopSafely(timeoutMs: 100));
            Assert.True(IsConsumerThreadAlive(consumer), "precondition: the reader should still be alive");

            // Let the read return, then dispose immediately — no sleep, so Dispose only sees an
            // exited thread if it actually waited for one.
            stream.Release();
            consumer.Dispose();

            Assert.False(
                IsConsumerThreadAlive(consumer),
                "Dispose() returned while the previously-stopped reader was still alive.");
        }
        finally
        {
            stream.Release();
            consumer.Dispose();
            stream.Dispose();
        }
    }

    [Fact]
    public void Dispose_RacingAStartInItsGraceWindow_LeavesNoReaderRunning()
    {
        // Start() checks disposal, then can sit in the grace join for up to a second before
        // spawning. If Dispose() slips through in between, a reader outlives the Dispose() call —
        // callbacks firing after teardown, against a stream the owner considers released.
        // Dispose() marks disposal under the same lock Start() holds, so that cannot happen
        // whichever side wins the race.
        var stream = new ThreadCountingStallingStream();
        var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());
        try
        {
            consumer.Start();
            Assert.True(stream.WaitForReadEntered(TimeSpan.FromSeconds(15)));
            Assert.False(consumer.StopSafely(timeoutMs: 100));

            // Parks inside Start()'s grace join, holding the lock.
            Exception? starterFailure = null;
            var starter = new Thread(() =>
            {
                try { consumer.Start(); }
                catch (Exception ex) { starterFailure = ex; }
            });
            starter.Start();

            // Wait for the starter to actually block rather than sleeping a guessed interval: its
            // only work is Start(), so WaitSleepJoin means it has reached the lock or the grace
            // join. Deterministic, and fails fast if it never gets there.
            WaitUntil.That(
                () => starter.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin),
                "starter thread never reached the grace join",
                TimeSpan.FromSeconds(15));

            stream.Release();            // its join can now complete
            consumer.Dispose();          // races the starter's publish

            Assert.True(starter.Join(TimeSpan.FromSeconds(10)));

            // The invariant, regardless of who won: nothing is still reading once Dispose returned.
            // Assert the thread itself is gone, not merely that the running flag was cleared — a
            // flag says nothing about whether the reader actually let go of the stream.
            var outcome = starterFailure?.GetType().Name ?? "started";
            Assert.False(consumer.IsRunning, $"IsRunning was still set after Dispose() (starter outcome: {outcome}).");
            Assert.False(
                IsConsumerThreadAlive(consumer),
                $"A reader thread was still alive after Dispose() returned (starter outcome: {outcome}).");
        }
        finally
        {
            stream.Release();
            consumer.Dispose();
            stream.Dispose();
        }
    }

    [Fact]
    public async Task Start_CalledFromMessageReceivedCallbackAfterStop_RefusesWithoutSelfJoin()
    {
        var limit = TimeSpan.FromMilliseconds(500);
        var quickest = await QuickestRun.OfAsync(limit, () =>
        {
            // MessageReceived callbacks run on the consumer thread, so a handler can call Start() after
            // another thread has already cleared the running flag. The stale thread is then *us*:
            // joining it would block for the whole grace period and refuse anyway. Refuse immediately
            // instead, matching the self-join guard ClearBuffer already has.
            // CRLF: LineBasedMessageParser's default line ending.
            using var stream = new SingleLineThenIdleStream("hello\r\n");
            using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());

            using var handlerEntered = new ManualResetEventSlim(false);
            using var proceed = new ManualResetEventSlim(false);
            using var finished = new ManualResetEventSlim(false);
            Exception? captured = null;
            var elapsedMs = -1L;

            consumer.MessageReceived += (_, _) =>
            {
                if (!handlerEntered.IsSet)
                {
                    handlerEntered.Set();
                    proceed.Wait(TimeSpan.FromSeconds(15));

                    var stopwatch = Stopwatch.StartNew();
                    try
                    {
                        consumer.Start();
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }

                    stopwatch.Stop();
                    elapsedMs = stopwatch.ElapsedMilliseconds;
                    finished.Set();
                }
            };

            consumer.Start();
            Assert.True(handlerEntered.Wait(TimeSpan.FromSeconds(15)));

            // Another thread stops the consumer while the callback is parked, so the callback's
            // Start() sees a cleared running flag and a still-alive consumer thread — itself.
            Assert.False(consumer.StopSafely(timeoutMs: 100));
            proceed.Set();

            Assert.True(finished.Wait(TimeSpan.FromSeconds(15)));
            Assert.IsType<ConsumerThreadNotExitedException>(captured);
            return Task.FromResult(TimeSpan.FromMilliseconds(elapsedMs));
        });

        Assert.True(
            quickest < limit,
            $"Start() self-joined for {quickest.TotalMilliseconds:0} ms; it must refuse immediately rather than wait out the grace period.");
    }

    [Theory]
    [InlineData("Stop")]
    [InlineData("StopSafely")]
    [InlineData("Dispose")]
    public async Task Stopping_FromAMessageHandler_DoesNotWaitForItsOwnThread(string how)
    {
        var limit = TimeSpan.FromMilliseconds(500);
        var quickest = await QuickestRun.OfAsync(limit, () =>
        {
            // "Stop after this message" is an ordinary thing for a handler to do, and it runs on the
            // consumer thread, which cannot exit before the handler returns.
            using var stream = new SingleLineThenIdleStream("hello\r\n");
            using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());
            using var finished = new ManualResetEventSlim(false);
            var elapsedMs = -1L;

            consumer.MessageReceived += (_, _) =>
            {
                var stopwatch = Stopwatch.StartNew();
                switch (how)
                {
                    case "Stop":
                        consumer.Stop();
                        break;
                    case "StopSafely":
                        consumer.StopSafely();
                        break;
                    default:
                        consumer.Dispose();
                        break;
                }

                elapsedMs = stopwatch.ElapsedMilliseconds;
                finished.Set();
            };

            consumer.Start();
            Assert.True(finished.Wait(TimeSpan.FromSeconds(15)));

            Assert.False(consumer.IsRunning);
            WaitUntil.That(
                () => !IsConsumerThreadAlive(consumer),
                "the reader did not exit after its handler stopped it",
                TimeSpan.FromSeconds(15));
            return Task.FromResult(TimeSpan.FromMilliseconds(elapsedMs));
        });

        Assert.True(
            quickest < limit,
            $"{how}() waited {quickest.TotalMilliseconds:0} ms for the thread it was called on.");
    }

    [Fact]
    public async Task ProcessMessages_OverIdleTcpConnection_IsSilentAndStopsPromptly()
    {
        // End-to-end over a real socket rather than a hand-rolled exception: this pins down how
        // *this* platform surfaces an expired SO_RCVTIMEO read, so the benign-timeout carve-out
        // can't silently stop matching. Both halves of the #383 fix are asserted here — the idle
        // connection must stay quiet, and the reader must be joinable well inside the 1s budget
        // the consumer-swap path allows.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var transport = new TcpStreamTransport(IPAddress.Loopback, port);
            await transport.ConnectAsync(new ConnectionRetryOptions
            {
                Enabled = false,
                MaximumAttempts = 1,
                ConnectionTimeout = TimeSpan.FromSeconds(10)
            });
            // Bounded so a fixture failure fails fast instead of hanging the suite.
            using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));

            using var consumer = new StreamMessageConsumer<string>(transport.Stream, new LineBasedMessageParser());
            var errors = new List<Exception>();
            consumer.ErrorOccurred += (_, e) =>
            {
                lock (errors) { errors.Add(e.Error); }
            };

            consumer.Start();
            // Long enough for several receive timeouts to expire with the peer sending nothing.
            await Task.Delay(TcpStreamTransport.OperationalReceiveTimeoutMs * 3);

            // Generous, for a busy machine: without the receive timeout the read never returns at all.
            var stopped = consumer.StopSafely(timeoutMs: 30_000);

            lock (errors)
            {
                Assert.True(
                    errors.Count == 0,
                    $"Idle TCP reads must not raise ErrorOccurred; got: {string.Join("; ", errors.Select(e => $"{e.GetType().Name}/{(e as IOException)?.InnerException?.GetType().Name}: {e.Message}"))}");
            }

            Assert.True(stopped, "The receive timeout did not end the read of an idle TCP connection.");
            Assert.True(
                TcpStreamTransport.OperationalReceiveTimeoutMs < 1000,
                "The receive timeout must leave the reader joinable within the swap's 1s budget.");
        }
        finally
        {
            listener.Stop();
        }
    }

    private static bool IsConsumerThreadAlive<T>(StreamMessageConsumer<T> consumer)
    {
        var thread = (Thread?)typeof(StreamMessageConsumer<T>)
            .GetField("_consumerThread", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(consumer);
        return thread is { IsAlive: true };
    }

    /// <summary>
    /// A stream whose <see cref="Read(byte[], int, int)"/> blocks until released or until the
    /// supplied stall elapses — stands in for a reader parked in a blocking socket read.
    /// </summary>
    private sealed class StallingStream : Stream
    {
        private readonly TimeSpan _stall;
        private readonly ManualResetEventSlim _release = new(false);
        private readonly ManualResetEventSlim _readEntered = new(false);
        private int _readCount;

        public StallingStream(TimeSpan stall) => _stall = stall;

        public int ReadCount => Volatile.Read(ref _readCount);

        public bool WaitForReadEntered(TimeSpan timeout) => _readEntered.Wait(timeout);

        public void Release() => _release.Set();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref _readCount);
            _readEntered.Set();
            _release.Wait(_stall);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _release.Set();
                _release.Dispose();
                _readEntered.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Blocks the first reader until released, and records how many distinct threads have entered
    /// <see cref="Read(byte[], int, int)"/> — the observable signature of a double-start.
    /// </summary>
    private sealed class ThreadCountingStallingStream : Stream
    {
        private readonly ManualResetEventSlim _release = new(false);
        private readonly ManualResetEventSlim _readEntered = new(false);
        private readonly HashSet<int> _readerThreadIds = [];

        public int DistinctReaderCount
        {
            get { lock (_readerThreadIds) { return _readerThreadIds.Count; } }
        }

        public bool WaitForReadEntered(TimeSpan timeout) => _readEntered.Wait(timeout);

        public void Release() => _release.Set();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (_readerThreadIds)
            {
                _readerThreadIds.Add(Environment.CurrentManagedThreadId);
            }

            _readEntered.Set();
            if (!_release.IsSet)
            {
                _release.Wait(TimeSpan.FromSeconds(10));
            }
            else
            {
                Thread.Sleep(10);
            }

            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _release.Set();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Emits one payload on the first read so exactly one MessageReceived callback fires, then
    /// idles. Used to drive a handler that runs on the consumer thread.
    /// </summary>
    private sealed class SingleLineThenIdleStream : Stream
    {
        private readonly byte[] _payload;
        private int _offset;

        public SingleLineThenIdleStream(string text) => _payload = Encoding.UTF8.GetBytes(text);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = _payload.Length - _offset;
            if (remaining <= 0)
            {
                Thread.Sleep(10);
                return 0;
            }

            // Honor count: Stream.Read may never return more than the caller asked for, so serve
            // the payload across as many partial reads as it takes.
            var toCopy = Math.Min(count, remaining);
            Array.Copy(_payload, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A stream whose <see cref="Read(byte[], int, int)"/> always throws the exception produced by
    /// the supplied factory, used to model socket read outcomes.
    /// </summary>
    private sealed class TimingOutStream : Stream
    {
        private readonly Func<Exception> _exceptionFactory;
        private int _readCount;

        public TimingOutStream(Func<Exception> exceptionFactory) => _exceptionFactory = exceptionFactory;

        public int ReadCount => Volatile.Read(ref _readCount);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref _readCount);
            // A real socket read would block for the timeout interval before failing; pace the
            // loop so the test doesn't spin a core while it waits.
            Thread.Sleep(5);
            throw _exceptionFactory();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
