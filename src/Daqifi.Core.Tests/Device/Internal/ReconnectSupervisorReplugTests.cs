using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// A USB board unplugged and plugged back in (issue #1110): the reconnect loop can wait for the
/// serial port to come back instead of failing attempts against a port that is not there, and can
/// refuse a board that is not the one that was lost.
/// </summary>
public class ReconnectSupervisorReplugTests
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(10);

    private static readonly DeviceIdentity LostBoard = DeviceIdentity.Create("9090539562006014104");
    private static readonly DeviceIdentity OtherBoard = DeviceIdentity.Create("1234567890");

    #region RequireSameIdentity

    [Fact]
    public async Task TheSameBoardComingBack_IsReconnected()
    {
        var host = new ReplugHost(LostBoard) { BoardOnConnect = _ => LostBoard, ExpectIdentityReadFirst = true };
        var supervisor = NewSupervisor(host, requireSameIdentity: true);

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var reconnected = await host.Reconnected.Task.WaitAsync(EventTimeout);
        Assert.Equal(1, reconnected.AttemptNumber);
        Assert.Equal(1, host.IdentityReads);
        Assert.Equal(1, host.InitializeCount);
        Assert.Equal(1, host.RestoreCount);
        Assert.False(host.Failed.Task.IsCompleted);
    }

    [Fact]
    public async Task AnotherBoardOnThePort_FailsWithAnIdentityMismatch_AndIsNeverRestored()
    {
        var host = new ReplugHost(LostBoard) { BoardOnConnect = _ => OtherBoard };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 2);

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.False(failed.WasCanceled);
        Assert.Equal(2, failed.AttemptsMade);

        var mismatch = Assert.IsType<DeviceIdentityMismatchException>(failed.LastError);
        Assert.Same(LostBoard, mismatch.ExpectedIdentity);
        Assert.True(OtherBoard.Matches(mismatch.ActualIdentity));
        Assert.Equal("FakeNq1", mismatch.DeviceName);
        Assert.Contains("1234567890", mismatch.Message);

        // The other board was never initialized, so nothing on it was changed, and the
        // connection to it was closed rather than left up behind the terminal state.
        Assert.Equal(0, host.InitializeCount);
        Assert.Equal(0, host.RestoreCount);
        Assert.False(host.Reconnected.Task.IsCompleted);
        Assert.Equal(DeviceState.Failed, host.LastDisconnectState);
        Assert.IsType<DeviceReconnectFailedException>(host.DeviceError);
        Assert.Same(mismatch, host.DeviceError!.InnerException);
    }

    [Fact]
    public async Task TheRightBoardPutBackAfterTheWrongOne_IsReconnectedOnTheNextAttempt()
    {
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = attempt => attempt == 1 ? OtherBoard : LostBoard,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true);

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var reconnected = await host.Reconnected.Task.WaitAsync(EventTimeout);
        Assert.Equal(2, reconnected.AttemptNumber);
        Assert.Equal(1, host.RestoreCount);

        // The second attempt was told why the first one failed.
        var second = host.Attempts.Single(a => a.AttemptNumber == 2);
        Assert.IsType<DeviceIdentityMismatchException>(second.PreviousError);
    }

    [Fact]
    public async Task TheIdentityToMatch_IsTheOneFromTheDrop_NotWhatAnEarlierAttemptLeftBehind()
    {
        // A refused board has been through initialization, so the device now describes it. A
        // second attempt that compared against the device's current identity would match the
        // wrong board against itself and accept it.
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => OtherBoard,
            ConnectedBoardBecomesCurrent = true,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 3);

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.IsType<DeviceIdentityMismatchException>(failed.LastError);
        Assert.Equal(3, host.ConnectCount);
        Assert.Equal(0, host.RestoreCount);
    }

    [Fact]
    public async Task WithTheCheckOff_AnotherBoardIsStillAccepted()
    {
        // The default is unchanged: the check has to be asked for.
        var host = new ReplugHost(LostBoard) { BoardOnConnect = _ => OtherBoard };
        var supervisor = NewSupervisor(host, requireSameIdentity: false);

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        await host.Reconnected.Task.WaitAsync(EventTimeout);
        Assert.Equal(1, host.RestoreCount);
    }

    [Fact]
    public async Task AnIdentityThatWasNeverKnown_CannotBeConfirmed_SoTheAttemptFails()
    {
        var host = new ReplugHost(DeviceIdentity.Empty) { BoardOnConnect = _ => LostBoard };
        var supervisor = NewSupervisor(host, requireSameIdentity: true);

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        var mismatch = Assert.IsType<DeviceIdentityMismatchException>(failed.LastError);
        Assert.True(mismatch.ExpectedIdentity.IsEmpty);
        Assert.Contains("not known", mismatch.Message);
        Assert.Equal(0, host.RestoreCount);
    }

    [Fact]
    public async Task ABoardThatReportsNoIdentity_CannotBeConfirmed_SoTheAttemptFails()
    {
        var host = new ReplugHost(LostBoard) { BoardOnConnect = _ => DeviceIdentity.Empty };
        var supervisor = NewSupervisor(host, requireSameIdentity: true);

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        var mismatch = Assert.IsType<DeviceIdentityMismatchException>(failed.LastError);
        Assert.True(mismatch.ActualIdentity.IsEmpty);
        Assert.Equal(0, host.RestoreCount);
    }

    #endregion

    #region ReplugTimeout

    [Fact]
    public async Task APortThatIsGone_IsWaitedFor_AndNoAttemptIsSpentOnIt()
    {
        // Gone for the first three looks, then back.
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            Presence = probe => probe > 3,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, replugTimeout: TimeSpan.FromSeconds(30));

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var reconnected = await host.Reconnected.Task.WaitAsync(EventTimeout);

        // One connect, made once the port was back, and it was the first attempt.
        Assert.Equal(1, reconnected.AttemptNumber);
        Assert.Equal(1, host.ConnectCount);
        Assert.Equal(4, host.ProbeCount);
        Assert.Equal(4, host.ProbeCountAtFirstConnect);
    }

    [Fact]
    public async Task APortThatNeverComesBack_EndsTheLoopWhenTheWaitRunsOut()
    {
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            Presence = _ => false,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, replugTimeout: TimeSpan.FromMilliseconds(600));

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.False(failed.WasCanceled);
        Assert.IsType<TimeoutException>(failed.LastError);

        // Nothing was opened, so no attempt was made.
        Assert.Equal(0, failed.AttemptsMade);
        Assert.Equal(0, host.ConnectCount);
        Assert.Equal(DeviceState.Failed, host.LastDisconnectState);
        Assert.True(host.ProbeCount >= 2, $"the port was looked for {host.ProbeCount} time(s)");
    }

    [Fact]
    public async Task APortThatCannotBeObserved_IsNotWaitedFor()
    {
        // A TCP transport, or a probe that fails: no evidence the port is gone, so no wait.
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            Presence = _ => null,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, replugTimeout: TimeSpan.FromSeconds(30));

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        await host.Reconnected.Task.WaitAsync(EventTimeout);
        Assert.Equal(1, host.ConnectCount);
        Assert.Equal(1, host.ProbeCount);
    }

    [Fact]
    public async Task WithNoReplugWait_AGonePortIsAttemptedAsBefore()
    {
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            Presence = _ => false,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, replugTimeout: TimeSpan.Zero);

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        await host.Reconnected.Task.WaitAsync(EventTimeout);
        Assert.Equal(1, host.ConnectCount);
        Assert.Equal(0, host.ProbeCount);
    }

    [Fact]
    public async Task APortThatStaysGone_EndsTheLoopAtTheDeadline_NotAfterTheBackoff()
    {
        // The backoff (1 s) is longer than the whole replug budget (60 ms). Waiting for the port
        // first means the deadline is what ends the loop.
        var clock = new FakeTimeProvider();
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            Presence = _ => false,
            Clock = clock,
        };
        var supervisor = new ReconnectSupervisor(host)
        {
            Options = new ReconnectOptions
            {
                Enabled = true,
                MaximumAttempts = 3,
                InitialDelay = TimeSpan.FromSeconds(1),
                RequireSameIdentity = true,
                ReplugTimeout = TimeSpan.FromMilliseconds(60),
            },
        };
        var startedAt = clock.GetUtcNow();

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var deadline = DateTime.UtcNow + EventTimeout;
        while (!host.Failed.Task.IsCompleted && DateTime.UtcNow < deadline)
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            await Task.Delay(5);
        }

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.IsType<TimeoutException>(failed.LastError);
        Assert.Equal(0, host.ConnectCount);
        Assert.True(
            clock.GetUtcNow() - startedAt < TimeSpan.FromSeconds(1),
            $"gave up {(clock.GetUtcNow() - startedAt).TotalMilliseconds} ms after the drop");
    }

    [Fact]
    public async Task APortThatVanishesDuringTheLastAttempt_IsStillWaitedFor()
    {
        // The system reported the drop before it removed the port: it is listed at the first
        // look, gone by the open, then back. The failed open never reached a board, so it does
        // not use up the only attempt.
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            ConnectFailure = attempt => attempt == 1 ? new IOException("the port is gone") : null,
            Presence = probe => probe switch
            {
                1 => true,   // before the first open
                2 or 3 => false, // after it failed, and the next look
                _ => true,
            },
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 1, replugTimeout: TimeSpan.FromSeconds(30));

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var reconnected = await host.Reconnected.Task.WaitAsync(EventTimeout);
        Assert.Equal(1, reconnected.AttemptNumber);
        Assert.Equal(2, host.ConnectCount);
        Assert.False(host.Failed.Task.IsCompleted);
    }

    [Fact]
    public async Task AFailureOnAPortThatIsStillThere_StillUsesUpTheAttempt()
    {
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            InitializeFailure = new TimeoutException("the board did not answer"),
            Presence = _ => true,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 2, replugTimeout: TimeSpan.FromSeconds(30));

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.Equal(2, failed.AttemptsMade);
        Assert.Equal(2, host.ConnectCount);
    }

    [Fact]
    public async Task AListedPortThatCannotBeOpened_IsTriedUntilTheBoardIsBack()
    {
        // Windows keeps the name of an unplugged port in its list (issue #1227).
        var clock = new FakeTimeProvider();
        var startedAt = clock.GetUtcNow();
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            ConnectFailure = _ => clock.GetUtcNow() - startedAt < TimeSpan.FromSeconds(60)
                ? new IOException("the port does not exist")
                : null,
            Presence = _ => true,
            Clock = clock,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 2, replugTimeout: TimeSpan.FromMinutes(2));

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());
        await AdvanceUntilAsync(clock, host.Reconnected.Task);

        var reconnected = await host.Reconnected.Task.WaitAsync(EventTimeout);
        Assert.Equal(1, reconnected.AttemptNumber);
        Assert.Equal(1, host.InitializeCount);
        Assert.False(host.Failed.Task.IsCompleted);
    }

    [Fact]
    public async Task AListedPortThatNeverOpens_EndsTheLoopAtTheDeadline()
    {
        var clock = new FakeTimeProvider();
        var startedAt = clock.GetUtcNow();
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            ConnectFailure = _ => new IOException("the port does not exist"),
            Presence = _ => true,
            Clock = clock,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 2, replugTimeout: TimeSpan.FromSeconds(30));

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());
        await AdvanceUntilAsync(clock, host.Failed.Task);

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.Equal(2, failed.AttemptsMade);
        Assert.IsType<IOException>(failed.LastError);
        Assert.False(failed.WasCanceled);

        Assert.True(clock.GetUtcNow() - startedAt >= TimeSpan.FromSeconds(30));

        // More opens than the policy has attempts, and paced: at most one for each second.
        Assert.InRange(host.ConnectCount, 3, 31);
    }

    [Fact]
    public async Task ABackoffThatReachesPastTheDeadline_DoesNotGiveOneMoreOpen()
    {
        // The only open fails at 5 s and its pause ends at 6 s; the next would come at 11 s.
        var clock = new FakeTimeProvider();
        var startedAt = clock.GetUtcNow();
        var host = new ReplugHost(LostBoard)
        {
            ConnectFailure = _ => new IOException("the port does not exist"),
            Presence = _ => true,
            Clock = clock,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 1, replugTimeout: TimeSpan.FromSeconds(8));
        supervisor.Options.InitialDelay = TimeSpan.FromSeconds(5);

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());
        await AdvanceUntilAsync(clock, host.Failed.Task);

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.Equal(1, failed.AttemptsMade);
        Assert.Equal(1, host.ConnectCount);
        Assert.IsType<IOException>(failed.LastError);
        Assert.True(clock.GetUtcNow() - startedAt >= TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task APortThatVanishesDuringTheInitialization_IsStillWaitedFor()
    {
        // A loose cable: the port opened and then went away again, so the board was not refused.
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            InitializeFailure = new IOException("the port is gone"),
            InitializeFailures = 1,
            Presence = probe => probe != 2,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 1, replugTimeout: TimeSpan.FromSeconds(30));

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var reconnected = await host.Reconnected.Task.WaitAsync(EventTimeout);
        Assert.Equal(1, reconnected.AttemptNumber);
        Assert.Equal(2, host.InitializeCount);
    }

    [Fact]
    public async Task AListedPortThatNeverOpens_StillGetsEveryAttemptOfALongerPolicy()
    {
        // The wait (2 s) is shorter than the ten attempts take, so it must not cut them short.
        var clock = new FakeTimeProvider();
        var host = new ReplugHost(LostBoard)
        {
            ConnectFailure = _ => new IOException("the port does not exist"),
            Presence = _ => true,
            Clock = clock,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 10, replugTimeout: TimeSpan.FromSeconds(2));

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());
        await AdvanceUntilAsync(clock, host.Failed.Task);

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.Equal(10, failed.AttemptsMade);
        Assert.Equal(10, host.ConnectCount);
    }

    [Fact]
    public async Task CancellingBetweenOpensOfAListedPort_StopsTheLoopAsCancelled()
    {
        var host = new ReplugHost(LostBoard)
        {
            ConnectFailure = _ => new IOException("the port does not exist"),
            Presence = _ => true,
            Clock = new FakeTimeProvider(),
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, maxAttempts: 2, replugTimeout: TimeSpan.FromMinutes(5));

        // The second look follows the failed open; the fake clock then holds the loop in its pause.
        host.OnProbe = probe =>
        {
            if (probe == 2)
            {
                supervisor.Cancel();
            }
        };

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.True(failed.WasCanceled);
        Assert.Equal(1, host.ConnectCount);
        Assert.Equal(DeviceState.Lost, host.LastDisconnectState);
    }

    [Fact]
    public async Task CancellingWhileWaitingForThePort_StopsTheLoopAsCancelled()
    {
        var host = new ReplugHost(LostBoard)
        {
            BoardOnConnect = _ => LostBoard,
            Presence = _ => false,
        };
        var supervisor = NewSupervisor(host, requireSameIdentity: true, replugTimeout: TimeSpan.FromMinutes(5));
        host.OnProbe = probe =>
        {
            if (probe == 2)
            {
                supervisor.Cancel();
            }
        };

        supervisor.BeginIfEnabled(supervisor.PrepareForDrop());

        var failed = await host.Failed.Task.WaitAsync(EventTimeout);
        Assert.True(failed.WasCanceled);
        Assert.Equal(0, host.ConnectCount);
        Assert.Equal(DeviceState.Lost, host.LastDisconnectState);
    }

    #endregion

    /// <summary>Runs the fake clock in half-second steps until the task ends.</summary>
    private static async Task AdvanceUntilAsync(FakeTimeProvider clock, Task task)
    {
        var deadline = DateTime.UtcNow + EventTimeout;
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            clock.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(5);
        }
    }

    private static ReconnectSupervisor NewSupervisor(
        ReplugHost host,
        bool requireSameIdentity,
        int maxAttempts = 4,
        TimeSpan? replugTimeout = null) => new(host)
    {
        Options = new ReconnectOptions
        {
            Enabled = true,
            MaximumAttempts = maxAttempts,
            InitialDelay = TimeSpan.Zero,
            RequireSameIdentity = requireSameIdentity,
            ReplugTimeout = replugTimeout ?? TimeSpan.Zero,
        },
    };

    /// <summary>
    /// A device whose port can be gone or back, and whose connects reach whichever board the test
    /// puts on the port for that attempt.
    /// </summary>
    private sealed class ReplugHost(DeviceIdentity identityBeforeDrop) : IReconnectHost
    {
        private readonly List<ReconnectAttemptEventArgs> _attempts = new();
        private DeviceIdentity _current = identityBeforeDrop;
        private int _identityReads;
        private int _initializeCount;
        private int _connectCount;
        private int _probeCount;
        private int _probeCountAtFirstConnect = -1;
        private int _restoreCount;
        private int _lastDisconnectState = -1;
        private Exception? _deviceError;

        /// <summary>The board each 1-based connect reaches.</summary>
        public Func<int, DeviceIdentity> BoardOnConnect { get; init; } = _ => DeviceIdentity.Empty;

        /// <summary>What each 1-based connect throws, if anything.</summary>
        public Func<int, Exception?>? ConnectFailure { get; init; }

        /// <summary>What an initialization throws, if anything.</summary>
        public Exception? InitializeFailure { get; init; }

        /// <summary>How many initializations, from the first, throw it.</summary>
        public int InitializeFailures { get; init; } = int.MaxValue;

        /// <summary>
        /// Whether the board a connect reached becomes what the device describes, as anything that
        /// rewrote the metadata from it would.
        /// </summary>
        public bool ConnectedBoardBecomesCurrent { get; init; }

        /// <summary>Whether an initialization with no identity read before it is a failure.</summary>
        public bool ExpectIdentityReadFirst { get; init; }

        /// <summary>The port's presence at each 1-based look.</summary>
        public Func<int, bool?> Presence { get; init; } = _ => true;

        public Action<int>? OnProbe { get; set; }

        public TimeProvider Clock { get; init; } = TimeProvider.System;

        public int ConnectCount => Volatile.Read(ref _connectCount);

        public int InitializeCount => Volatile.Read(ref _initializeCount);

        public int IdentityReads => Volatile.Read(ref _identityReads);

        public int ProbeCount => Volatile.Read(ref _probeCount);

        public int ProbeCountAtFirstConnect => Volatile.Read(ref _probeCountAtFirstConnect);

        public int RestoreCount => Volatile.Read(ref _restoreCount);

        public DeviceState? LastDisconnectState
        {
            get
            {
                var state = Volatile.Read(ref _lastDisconnectState);
                return state < 0 ? null : (DeviceState)state;
            }
        }

        public Exception? DeviceError => Volatile.Read(ref _deviceError);

        public IReadOnlyList<ReconnectAttemptEventArgs> Attempts
        {
            get
            {
                lock (_attempts)
                {
                    return _attempts.ToArray();
                }
            }
        }

        public TaskCompletionSource<ReconnectedEventArgs> Reconnected { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<ReconnectFailedEventArgs> Failed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger Logger => NullLogger.Instance;

        public string Name => "FakeNq1";

        public TimeProvider TimeProvider => Clock;

        public DeviceState State => DeviceState.Lost;

        public bool IsDisposed => false;

        public bool IsDisconnecting => false;

        public bool HasTransport => true;

        public bool CallerWantsDisconnected => false;

        public DeviceIdentity CurrentIdentity => Volatile.Read(ref _current);

        public Task<DeviceIdentity> ReadIdentityAsync(DeviceIdentity identityAtDrop, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _identityReads);
            var board = BoardOnConnect(ConnectCount);
            if (ConnectedBoardBecomesCurrent)
            {
                Volatile.Write(ref _current, board);
            }

            return Task.FromResult(board);
        }

        public bool? IsEndpointPresent()
        {
            var probe = Interlocked.Increment(ref _probeCount);
            OnProbe?.Invoke(probe);
            return Presence(probe);
        }

        public void ConnectCore(int sessionEpoch, Func<bool> isStillWanted)
        {
            var attempt = Interlocked.Increment(ref _connectCount);
            Interlocked.CompareExchange(ref _probeCountAtFirstConnect, ProbeCount, -1);
            if (ConnectFailure?.Invoke(attempt) is { } failure)
            {
                throw failure;
            }
        }

        public void DisconnectCore(DeviceState finalState, Func<bool> isStillWanted) =>
            Volatile.Write(ref _lastDisconnectState, (int)finalState);

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            // Initialization must never run before the identity has been read.
            if (Volatile.Read(ref _identityReads) == 0 && ExpectIdentityReadFirst)
            {
                throw new InvalidOperationException("initialized before the board was identified");
            }

            var count = Interlocked.Increment(ref _initializeCount);
            return InitializeFailure is null || count > InitializeFailures ? Task.CompletedTask : Task.FromException(InitializeFailure);
        }

        public void CaptureSessionSnapshot()
        {
        }

        public Task<bool> RestoreSessionSnapshotAsync(ReconnectOptions options, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _restoreCount);
            return Task.FromResult(false);
        }

        public void RaiseReconnectAttempt(ReconnectAttemptEventArgs args)
        {
            lock (_attempts)
            {
                _attempts.Add(args);
            }
        }

        public void RaiseReconnected(ReconnectedEventArgs args) => Reconnected.TrySetResult(args);

        public void RaiseReconnectFailed(ReconnectFailedEventArgs args) => Failed.TrySetResult(args);

        public void RaiseDeviceError(DeviceErrorSource source, Exception error) =>
            Volatile.Write(ref _deviceError, error);
    }
}
