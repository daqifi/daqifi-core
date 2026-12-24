using Daqifi.Core.Device.Internal;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// The console keep-alive loop on its own (issue #1105): when it sends, when it does not, and that
/// it never outlives the session it was started for. Driven on a fake clock against a host that
/// records what it was asked to do.
/// </summary>
/// <remarks>
/// The clock is stepped in slices while the loop runs on the thread pool, so every timing
/// assertion here is one-sided: a keep-alive never goes out before the link has been quiet for the
/// interval, and two never go out closer together than the interval.
/// </remarks>
public class ConsoleKeepAliveTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task QuietLink_SendsOneKeepAlivePerInterval()
    {
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        await FakeClockPump.ForAsync(host.Clock, Interval - Slice, Slice);
        Assert.Empty(host.Queries);

        await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(3), Slice);

        var sent = host.Queries.ToArray();
        Assert.True(sent[0] >= Interval, $"The first keep-alive went out after {sent[0]}, before the link had been quiet for {Interval}.");
        AssertSpacedByAtLeast(Interval, sent);

        keepAlive.Stop();
        await keepAlive.Loop.WaitAsync(FakeClockPump.DefaultRealTimeBound);
    }

    [Fact]
    public async Task TrafficOnTheLink_PushesTheKeepAliveBack()
    {
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        await FakeClockPump.ForAsync(host.Clock, TimeSpan.FromSeconds(50), Slice);
        host.NoteSend();
        var sentAt = host.Elapsed;

        await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(1), Slice);

        Assert.True(
            host.Queries.Single() - sentAt >= Interval,
            $"The keep-alive went out {host.Queries.Single() - sentAt} after a command, inside the {Interval} interval.");

        keepAlive.Stop();
    }

    [Fact]
    public async Task WhileNotAllowed_SendsNothing()
    {
        // The host says no while streaming, initializing or tearing down.
        var host = new FakeHost { Allowed = false };
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        await AdvanceUntilAsync(host, () => host.AllowedChecks >= 5, "the loop to look once per interval");

        Assert.Empty(host.Queries);
        Assert.Equal(0, host.ExclusiveRequests);

        keepAlive.Stop();
    }

    [Fact]
    public async Task WhileFramesArrive_SendsNothing()
    {
        // A session that observes a stream another session started gets frames with IsStreaming
        // false; the frames keep the console alive, and a query would cost them.
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        await AdvanceUntilAsync(
            host,
            () => host.FrameChecks >= 5,
            "the loop to look at the frames once per interval",
            afterEachStep: () => host.Frames++);

        Assert.Empty(host.Queries);

        keepAlive.Stop();
    }

    [Fact]
    public async Task DueWhileAnotherOperationHoldsTheLock_WaitsForIt()
    {
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);
        await host.Lock.WaitAsync();

        keepAlive.Start(Interval);
        await host.LoopHasLooked;
        await AdvanceUntilAsync(host, () => host.ExclusiveRequests == 1, "the keep-alive to ask for the lock");

        Assert.Empty(host.Queries);

        host.Lock.Release();
        await host.QueryNumber(1).WaitAsync(FakeClockPump.DefaultRealTimeBound);

        keepAlive.Stop();
    }

    [Fact]
    public async Task DueWhileAStreamStarts_IsDroppedOnceTheStreamRuns()
    {
        // The stream start held the lock; by the time the keep-alive gets it, a stream is running.
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);
        await host.Lock.WaitAsync();

        keepAlive.Start(Interval);
        await host.LoopHasLooked;
        await AdvanceUntilAsync(host, () => host.ExclusiveRequests == 1, "the keep-alive to ask for the lock");

        host.Allowed = false;
        host.Lock.Release();
        await WaitUntil.ThatAsync(() => host.ExclusiveRuns == 1, "the keep-alive to get the lock");

        Assert.Empty(host.Queries);

        keepAlive.Stop();
    }

    [Fact]
    public async Task DueWhileACommandWaitsForTheLock_IsDroppedOnceTheCommandWentOut()
    {
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);
        await host.Lock.WaitAsync();

        keepAlive.Start(Interval);
        await host.LoopHasLooked;
        await AdvanceUntilAsync(host, () => host.ExclusiveRequests == 1, "the keep-alive to ask for the lock");

        host.Clock.Advance(Slice);
        host.NoteSend();
        host.Lock.Release();
        await WaitUntil.ThatAsync(() => host.ExclusiveRuns == 1, "the keep-alive to get the lock");

        Assert.Empty(host.Queries);

        keepAlive.Stop();
    }

    [Fact]
    public async Task Stop_EndsTheLoop_AndNothingIsSentAfterIt()
    {
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;
        keepAlive.Stop();

        await keepAlive.Loop.WaitAsync(FakeClockPump.DefaultRealTimeBound);
        Assert.False(keepAlive.IsRunning);

        await FakeClockPump.ForAsync(host.Clock, Interval * 3, TimeSpan.FromSeconds(5));
        Assert.Empty(host.Queries);
        Assert.Equal(0, host.ExclusiveRequests);
    }

    [Fact]
    public async Task Stop_CancelsAKeepAliveInFlight()
    {
        var host = new FakeHost { QueryBlocksUntilCancelled = true };
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;
        await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(1), Slice);

        keepAlive.Stop();

        await keepAlive.Loop.WaitAsync(FakeClockPump.DefaultRealTimeBound);
        Assert.Equal(1, host.CancelledQueries);
        Assert.Equal(1, host.Lock.CurrentCount);
    }

    [Fact]
    public async Task Stop_CancelsAKeepAliveWaitingForTheLock()
    {
        // A keep-alive parked behind a long exclusive operation (an SD download) must not run on
        // whatever session follows once the operation ends.
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);
        await host.Lock.WaitAsync();

        keepAlive.Start(Interval);
        await host.LoopHasLooked;
        await AdvanceUntilAsync(host, () => host.ExclusiveRequests == 1, "the keep-alive to ask for the lock");

        keepAlive.Stop();
        await keepAlive.Loop.WaitAsync(FakeClockPump.DefaultRealTimeBound);
        host.Lock.Release();

        await FakeClockPump.ForAsync(host.Clock, Interval * 2, TimeSpan.FromSeconds(5));
        Assert.Equal(0, host.ExclusiveRuns);
        Assert.Empty(host.Queries);
    }

    [Fact]
    public async Task Start_EndsTheLoopItReplaces()
    {
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        var first = keepAlive.Loop;
        keepAlive.Start(Interval);

        await first.WaitAsync(FakeClockPump.DefaultRealTimeBound);
        await host.LoopHasLooked;

        await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(3), Slice);

        // Two loops would both send at every due point.
        AssertSpacedByAtLeast(Interval, host.Queries.ToArray());

        keepAlive.Stop();
    }

    [Fact]
    public async Task AFailedKeepAlive_WaitsAWholeIntervalBeforeTheNext()
    {
        // The query throws before anything reaches the wire, so nothing resets the quiet; without
        // its own pause the loop would retry at once, forever.
        var host = new FakeHost { QueryFailure = new InvalidOperationException("not connected") };
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        try
        {
            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(3), Slice);

            AssertSpacedByAtLeast(Interval, host.Queries.ToArray());
            Assert.False(keepAlive.Loop.IsCompleted);
        }
        finally
        {
            // Also on failure: a loop that retries at once never yields, and would spin forever.
            keepAlive.Stop();
        }

        await keepAlive.Loop.WaitAsync(FakeClockPump.DefaultRealTimeBound);
    }

    [Fact]
    public async Task OneMissedReply_IsLoggedOnly_AndAnAnswerResetsTheCount()
    {
        // Misses at 1, 3 and 5, answers between them: never two in a row.
        var host = new FakeHost { Answers = number => number % 2 == 0 };
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(6), Slice);
        await FakeClockPump.ForAsync(host.Clock, Interval, Slice);

        Assert.Contains(host.Logger.Warnings, w => w.Contains("did not answer the console keep-alive", StringComparison.Ordinal));
        Assert.Empty(host.Reports);
        Assert.True(keepAlive.IsRunning);
        keepAlive.Stop();
    }

    [Fact]
    public async Task MissedRepliesInARow_ReportTheConsoleUnresponsive_OutsideTheLock()
    {
        var host = new FakeHost { Answers = _ => false };
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(1), Slice);
        await WaitUntil.ThatAsync(() => host.ExclusiveRuns == 1 && host.Lock.CurrentCount == 1, "the first keep-alive to finish");
        Assert.Empty(host.Reports);

        await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(2), Slice);
        await WaitUntil.ThatAsync(() => !host.Reports.IsEmpty, "the second miss in a row to be reported");

        Assert.Equal([ConsoleKeepAlive.MissedRepliesBeforeLost], host.Reports);
        Assert.False(host.ReportedUnderTheLock);
        keepAlive.Stop();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABoardThatSentSomethingBetweenTwoMisses_IsNotReportedLost(bool frames)
    {
        // Misses at 1 and 2, with a stream or an answered command between them: the board was
        // alive meanwhile, so the second is the first of a new row. The third is the second in it.
        var host = new FakeHost { Answers = _ => false };
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        try
        {
            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(1), Slice);
            await WaitUntil.ThatAsync(() => host.ExclusiveRuns == 1 && host.Lock.CurrentCount == 1, "the first keep-alive to finish");
            await FakeClockPump.ForAsync(host.Clock, Slice * 5, Slice);

            if (frames)
            {
                Interlocked.Increment(ref host.Frames);
            }
            else
            {
                host.NoteSend();
            }

            Interlocked.Increment(ref host.Received);

            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(2), Slice);
            await WaitUntil.ThatAsync(() => host.ExclusiveRuns == 2 && host.Lock.CurrentCount == 1, "the second keep-alive to finish");
            await FakeClockPump.ForAsync(host.Clock, Slice * 5, Slice);
            Assert.Empty(host.Reports);

            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(3), Slice);
            await WaitUntil.ThatAsync(() => !host.Reports.IsEmpty, "the second miss in a row to be reported");
            Assert.Equal([ConsoleKeepAlive.MissedRepliesBeforeLost], host.Reports);
        }
        finally
        {
            keepAlive.Stop();
        }
    }

    [Fact]
    public async Task ACommandThatGotNoAnswerBetweenTwoMisses_DoesNotStartTheCountAgain()
    {
        // A send proves nothing about the board.
        var host = new FakeHost { Answers = _ => false };
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        try
        {
            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(1), Slice);
            await WaitUntil.ThatAsync(() => host.ExclusiveRuns == 1 && host.Lock.CurrentCount == 1, "the first keep-alive to finish");
            host.Clock.Advance(Slice);
            host.NoteSend();

            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(2), Slice);
            await WaitUntil.ThatAsync(() => !host.Reports.IsEmpty, "the second miss in a row to be reported");
        }
        finally
        {
            keepAlive.Stop();
        }
    }

    [Fact]
    public async Task AConnectionReplacedAfterTheLastMiss_IsNotTheOneReportedLost()
    {
        // Owner review on #1140: the report names the connection the unanswered keep-alives went
        // to, not whichever is up when it is delivered, so a replacement that arrives after the
        // last miss is not taken down for it.
        FakeHost? host = null;
        host = new FakeHost
        {
            Answers = number =>
            {
                if (number == 2)
                {
                    host!.Session = new object();
                }

                return false;
            }
        };
        var probed = host.Session!;
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        try
        {
            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(2), Slice);
            await WaitUntil.ThatAsync(() => !host.ReportedSessions.IsEmpty, "the second miss in a row to be reported");

            Assert.Same(probed, Assert.Single(host.ReportedSessions));
            Assert.NotSame(probed, host.Session);
        }
        finally
        {
            keepAlive.Stop();
        }
    }

    [Fact]
    public async Task MissesOnTwoDifferentConnections_DoNotAddUp()
    {
        // One miss on the old connection and one on its replacement are not two in a row on
        // either: the replacement is reported only after its own second miss.
        FakeHost? host = null;
        host = new FakeHost
        {
            Answers = number =>
            {
                if (number == 1)
                {
                    host!.Session = new object();
                }

                return false;
            }
        };
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        try
        {
            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(2), Slice);
            await WaitUntil.ThatAsync(() => host.ExclusiveRuns == 2 && host.Lock.CurrentCount == 1, "the second keep-alive to finish");
            Assert.Empty(host.Reports);

            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(3), Slice);
            await WaitUntil.ThatAsync(() => !host.ReportedSessions.IsEmpty, "the replacement's second miss to be reported");

            Assert.Same(host.Session, Assert.Single(host.ReportedSessions));
        }
        finally
        {
            keepAlive.Stop();
        }
    }

    [Fact]
    public async Task AFailedKeepAlive_IsNotCountedAsAMissedReply()
    {
        // A query that throws (the session going away) says nothing about the console.
        var host = new FakeHost { QueryFailure = new InvalidOperationException("shutting down") };
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;

        try
        {
            await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(3), Slice);
            await FakeClockPump.ForAsync(host.Clock, Slice * 5, Slice);

            Assert.Empty(host.Reports);
        }
        finally
        {
            keepAlive.Stop();
        }
    }

    [Fact]
    public async Task AStoppedLoop_DoesNotReportItsLastMiss()
    {
        // The session ended while the second unanswered keep-alive was out: it is not this loop's to
        // report, and the session that follows must not be taken down for it.
        ConsoleKeepAlive? keepAlive = null;
        var host = new FakeHost
        {
            Answers = number =>
            {
                if (number == 2)
                {
                    keepAlive!.Stop();
                }

                return false;
            }
        };
        keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(Interval);
        await host.LoopHasLooked;
        await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(2), Slice);

        await keepAlive.Loop.WaitAsync(FakeClockPump.DefaultRealTimeBound);
        Assert.Empty(host.Reports);
    }

    [Fact]
    public async Task FramesThatArriveWhileTheKeepAliveWaitsForTheLock_DropIt()
    {
        // An observe session's frames arrive with IsStreaming false. The keep-alive was due before
        // they started, but by the time it gets the lock a stream is flowing.
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);
        await host.Lock.WaitAsync();

        keepAlive.Start(Interval);
        await host.LoopHasLooked;
        await AdvanceUntilAsync(host, () => host.ExclusiveRequests == 1, "the keep-alive to ask for the lock");

        Interlocked.Increment(ref host.Frames);
        host.Lock.Release();
        await WaitUntil.ThatAsync(() => host.ExclusiveRuns == 1, "the keep-alive to get the lock");

        Assert.Empty(host.Queries);
        keepAlive.Stop();
    }

    [Fact]
    public async Task Start_FromABlockedSynchronizationContext_StillSendsTheKeepAlive()
    {
        // Start runs from a state change or the interval setter, possibly on a UI thread. Nothing
        // the loop needs may be posted back to that thread's context.
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);
        var blocked = new NeverRunsContext();

        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(blocked);
        try
        {
            keepAlive.Start(Interval);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        await host.LoopHasLooked.WaitAsync(FakeClockPump.DefaultRealTimeBound);
        await FakeClockPump.UntilAsync(host.Clock, host.QueryNumber(1), Slice);

        Assert.Equal(0, blocked.Posts);
        keepAlive.Stop();
    }

    /// <summary>A context that queues everything posted to it and never runs any of it.</summary>
    private sealed class NeverRunsContext : SynchronizationContext
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);

        public override void Send(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Start_WithNoPositiveInterval_RunsNothing(int seconds)
    {
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);

        keepAlive.Start(TimeSpan.FromSeconds(seconds));

        Assert.False(keepAlive.IsRunning);
        Assert.True(keepAlive.Loop.IsCompleted);
    }

    [Fact]
    public async Task Start_WithZero_EndsTheRunningLoop()
    {
        var host = new FakeHost();
        var keepAlive = new ConsoleKeepAlive(host);
        keepAlive.Start(Interval);
        var running = keepAlive.Loop;

        keepAlive.Start(TimeSpan.Zero);

        await running.WaitAsync(FakeClockPump.DefaultRealTimeBound);
        Assert.False(keepAlive.IsRunning);
    }

    /// <summary>
    /// Steps the clock until the loop has done what <paramref name="condition"/> looks for. The loop
    /// runs on the thread pool and sets each timer from the time it reads then, so one that fell
    /// behind waits for a time that a clock advanced by a fixed amount never reaches.
    /// </summary>
    private static async Task AdvanceUntilAsync(
        FakeHost host, Func<bool> condition, string because, Action? afterEachStep = null)
    {
        var reached = WaitUntil.ThatAsync(condition, because);
        while (!reached.IsCompleted)
        {
            host.Clock.Advance(Slice);
            afterEachStep?.Invoke();
            await Task.Delay(1);
        }

        await reached;
    }

    private static void AssertSpacedByAtLeast(TimeSpan interval, TimeSpan[] times)
    {
        for (var i = 1; i < times.Length; i++)
        {
            Assert.True(
                times[i] - times[i - 1] >= interval,
                $"Keep-alives {i} and {i + 1} went out {times[i] - times[i - 1]} apart, closer than {interval}.");
        }
    }

    private sealed class FakeHost : IConsoleKeepAliveHost
    {
        private readonly long _start;
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _queryWaiters = new();
        private readonly TaskCompletionSource _looked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _lastSend;
        private int _allowedChecks;
        private int _frameChecks;
        private int _exclusiveRequests;
        private int _exclusiveRuns;
        private int _cancelledQueries;

        public FakeHost()
        {
            _start = Clock.GetTimestamp();
        }

        public FakeTimeProvider Clock { get; } = new();

        public RecordingLogger Logger { get; } = new();

        public SemaphoreSlim Lock { get; } = new(1, 1);

        public volatile bool Allowed = true;

        /// <summary>Whether the query with this number (from 1) is answered.</summary>
        public Func<int, bool> Answers { get; init; } = _ => true;

        public ConcurrentQueue<int> Reports { get; } = new();

        public bool QueryBlocksUntilCancelled { get; init; }

        public Exception? QueryFailure { get; init; }

        public long Frames;

        /// <summary>How often the board sent anything at all, frames and answers.</summary>
        public long Received;

        public long InboundReadCount => Interlocked.Read(ref Received);

        public ConcurrentQueue<TimeSpan> Queries { get; } = new();

        public Task LoopHasLooked => _looked.Task;

        public int AllowedChecks => Volatile.Read(ref _allowedChecks);

        public int FrameChecks => Volatile.Read(ref _frameChecks);

        public int ExclusiveRequests => Volatile.Read(ref _exclusiveRequests);

        public int ExclusiveRuns => Volatile.Read(ref _exclusiveRuns);

        public int CancelledQueries => Volatile.Read(ref _cancelledQueries);

        public TimeSpan Elapsed => Clock.GetElapsedTime(_start);

        public void NoteSend() => Volatile.Write(ref _lastSend, Clock.GetTimestamp());

        /// <summary>Completes when the <paramref name="number"/>th query has been made.</summary>
        public Task QueryNumber(int number)
        {
            var waiter = _queryWaiters.GetOrAdd(number, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (Queries.Count >= number)
            {
                waiter.TrySetResult();
            }

            return waiter.Task;
        }

        TimeProvider IConsoleKeepAliveHost.Clock => Clock;

        ILogger IConsoleKeepAliveHost.Logger => Logger;

        string IConsoleKeepAliveHost.Name => "Fake";

        long IConsoleKeepAliveHost.LastSendTimestamp
        {
            get
            {
                _looked.TrySetResult();
                return Volatile.Read(ref _lastSend);
            }
        }

        long IConsoleKeepAliveHost.InboundFrameCount
        {
            get
            {
                Interlocked.Increment(ref _frameChecks);
                return Volatile.Read(ref Frames);
            }
        }

        bool IConsoleKeepAliveHost.KeepAliveAllowed
        {
            get
            {
                Interlocked.Increment(ref _allowedChecks);
                return Allowed;
            }
        }

        void IConsoleKeepAliveHost.ReportUnresponsive(int missedReplies, object session)
        {
            if (Lock.CurrentCount == 0)
            {
                ReportedUnderTheLock = true;
            }

            ReportedSessions.Enqueue(session);
            Reports.Enqueue(missedReplies);
        }

        /// <summary>The connection a keep-alive sent now would go to. Replaced to simulate a reconnect.</summary>
        public volatile object? Session = new();

        object? IConsoleKeepAliveHost.KeepAliveSession => Session;

        public ConcurrentQueue<object> ReportedSessions { get; } = new();

        public volatile bool ReportedUnderTheLock;

        async Task IConsoleKeepAliveHost.RunExclusiveAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _exclusiveRequests);
            await Lock.WaitAsync(cancellationToken);
            try
            {
                Interlocked.Increment(ref _exclusiveRuns);
                await operation(cancellationToken);
            }
            finally
            {
                Lock.Release();
            }
        }

        async Task<bool> IConsoleKeepAliveHost.SendKeepAliveQueryAsync(CancellationToken cancellationToken)
        {
            Queries.Enqueue(Elapsed);
            var count = Queries.Count;
            foreach (var (number, waiter) in _queryWaiters)
            {
                if (number <= count)
                {
                    waiter.TrySetResult();
                }
            }

            if (QueryFailure != null)
            {
                throw QueryFailure;
            }

            NoteSend();

            if (QueryBlocksUntilCancelled)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref _cancelledQueries);
                    throw;
                }
            }

            return Answers(count);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Enqueue(formatter(state, exception));
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();

            public void Dispose()
            {
            }
        }
    }
}
