using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Google.Protobuf;
using System.Text;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// A connect goes on as soon as it has the reply it asked for, and still waits out the quiet
/// window when that reply could be a late one to an earlier question (issue #1263).
/// </summary>
/// <remarks>
/// Driven through the real connect, reader, writer and text exchanges. The board writes down what it
/// was sent and which waits ran out, in order, so a test reads whether there was a wait and measures
/// nothing. See <see cref="Board"/> for how time passes.
/// </remarks>
public class InitializeEndsOnRepliesTests
{
    private const string AskSdState = "SYSTem:STORage:SD:ENAble?";
    private const string AskErrorQueue = "SYSTem:ERRor?";
    private const string NoError = "0,\"No error\"";
    private const string QuietWindow = "waited 250 ms";

    /// <summary>Long enough that only a hang reaches it.</summary>
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ACleanBoard_IsNotWaitedForAfterItsReplies()
    {
        using var rig = new Rig();

        await rig.ConnectAndInitializeAsync();

        Assert.Equal(DeviceState.Ready, rig.Device.State);
        Assert.Equal([AskSdState, AskErrorQueue, "SYSTem:ECHO -1"], rig.Board.JournalFrom(AskSdState).Take(3));
    }

    [Fact]
    public async Task QueuedErrors_AreAllReadWithoutAWaitForEach()
    {
        using var rig = new Rig();
        rig.Board.QueueErrors("-200,\"Execution error\"", "-113,\"Undefined header\"", "-222,\"Data out of range\"");

        await rig.ConnectAndInitializeAsync();

        Assert.Equal(DeviceState.Ready, rig.Device.State);
        Assert.Equal(
            [AskSdState, AskErrorQueue, AskErrorQueue, AskErrorQueue, AskErrorQueue, "SYSTem:ECHO -1"],
            rig.Board.JournalFrom(AskSdState).Take(6));
    }

    [Fact]
    public async Task ABusyCard_IsAskedAgainAfterTheRetryDelayOnly()
    {
        using var rig = new Rig();
        rig.Board.AnswerNext(AskSdState, "1");

        await rig.ConnectAndInitializeAsync();

        // The one wait is the pause before a busy card is asked again, which is as long.
        Assert.Equal(
            [AskSdState, QuietWindow, "SYSTem:STORage:SD:ENAble 0", AskSdState, AskErrorQueue],
            rig.Board.JournalFrom(AskSdState).Take(5));
    }

    [Fact]
    public async Task ABoardThatDoesNotKnowTheSdQuestion_IsGivenTheWholeWindowAndAskedOnce()
    {
        // The complaint could be about the command before the question, whose answer would then
        // still be on its way.
        using var rig = new Rig();
        rig.Board.AnswerNext(AskSdState, "**ERROR: -113, \"Undefined header\"");
        rig.Board.QueueErrors("-113,\"Undefined header\"");

        await rig.ConnectAndInitializeAsync();

        Assert.Equal(DeviceState.Ready, rig.Device.State);
        Assert.Equal(
            [AskSdState, QuietWindow, AskErrorQueue, AskErrorQueue, "SYSTem:ECHO -1"],
            rig.Board.JournalFrom(AskSdState).Take(5));
    }

    [Fact]
    public async Task ALateReplyToTheDrain_IsNotTakenForTheVerdictOnTheSetup()
    {
        // The drain gives up on its question, and the answer comes once the setup has asked its own.
        // The setup's own answer is the refusal behind it.
        using var rig = new Rig();
        rig.Board.AnswerLate(AskErrorQueue, NoError);
        rig.Board.AnswerNext(AskErrorQueue, "-200,\"Execution error\"");

        var failure = await Assert.ThrowsAsync<ScpiInitializationErrorException>(() => rig.ConnectAndInitializeAsync());

        Assert.Contains("-200", failure.Message);
    }

    [Theory]
    // The board knows the question, or does not answer it.
    [InlineData("0", NoError, NoError)]
    [InlineData(null, NoError, NoError)]
    // The board refused two setup commands, and the entry of the second one is not about the question.
    [InlineData("1", UnknownCommand, NoError)]
    [InlineData(null, UnknownCommand, NoError)]
    // That entry comes late.
    [InlineData("1", NoError, UnknownCommand)]
    public async Task AnUnknownSetupCommand_FailsTheConnect_WhenTheBoardDoesNotSayItLacksTheRouting(
        string? reply, string errorBehindTheSetup, string errorBehindTheQuestion)
    {
        // Only firmware before 3.2.0 does not know the question. A newer board must not go on with a
        // setup that it has refused, because its stream could go to another link.
        using var rig = RigThatRefusesASetupCommand(errorBehindTheSetup, errorBehindTheQuestion);
        if (reply != null)
        {
            rig.Board.AnswerNext(AskInterface, reply);
        }

        var failure = await Assert.ThrowsAsync<ScpiInitializationErrorException>(() => rig.ConnectAndInitializeAsync());

        Assert.Contains("-113", failure.Message);
    }

    [Fact]
    public async Task AnUnknownRoutingCommand_DoesNotFailTheConnect_WhenTheBoardDoesNotKnowTheQuestionEither()
    {
        using var rig = RigThatRefusesASetupCommand(errorBehindTheSetup: NoError, errorBehindTheQuestion: UnknownCommand);
        rig.Board.AnswerNext(AskInterface, "**ERROR: -113, \"Undefined header\"");

        await rig.ConnectAndInitializeAsync();

        Assert.Equal(DeviceState.Ready, rig.Device.State);
    }

    private const string UnknownCommand = "-113,\"Undefined header\"";

    private const string AskInterface = "SYSTem:STReam:INTerface?";

    private static Rig RigThatRefusesASetupCommand(string errorBehindTheSetup, string errorBehindTheQuestion)
    {
        var rig = new Rig();
        rig.Board.AnswerNext(AskErrorQueue, NoError); // before the setup
        rig.Board.AnswerNext(AskErrorQueue, UnknownCommand);
        rig.Board.AnswerNext(AskErrorQueue, errorBehindTheSetup);
        rig.Board.AnswerNext(AskErrorQueue, errorBehindTheQuestion);
        return rig;
    }

    [Fact]
    public async Task ALateNoError_DoesNotEndTheDrainWithEntriesStillQueued()
    {
        // Over WiFi, where the drain is the first to ask anything: over USB the SD question comes
        // before it, and a board that answers in order has sent the late reply by then.
        using var rig = new Rig(isUsb: false);
        await rig.Device.ConnectAsync();
        rig.Board.AnswerLate(AskErrorQueue, NoError);
        await rig.Device.DrainErrorQueueAsync().WaitAsync(Hang);
        rig.Board.QueueErrors("-200,\"Execution error\"", "-113,\"Undefined header\"");

        await rig.Device.InitializeAsync().WaitAsync(Hang);

        Assert.Equal(DeviceState.Ready, rig.Device.State);
        Assert.Equal(0, rig.Board.QueuedErrorCount);
    }

    [Theory]
    [InlineData("SYSTem:STReam:INTerface?")]
    [InlineData("SYSTem:ERRor:COUNt?")]
    [InlineData("SYST:ERR:COUN?")]
    [InlineData("VENDor:UNKNown?")]
    public async Task ALateZeroToAnotherQuestion_IsNotTakenForTheSdCardBeingOff(string question)
    {
        using var rig = new Rig();
        await rig.Device.ConnectAsync();
        rig.Board.AnswerLate(question, "0");
        Assert.Empty(await rig.Device.AskAsync(question).WaitAsync(Hang));

        await AssertTheCardIsAskedAgainAsync(rig);
    }

    [Fact]
    public async Task ALateZeroToAnApplicationsOwnMessage_IsNotTakenForTheSdCardBeingOff()
    {
        using var rig = new Rig();
        await rig.Device.ConnectAsync();
        rig.Board.AnswerLate("CUSTom?", "0");
        Assert.Empty(await rig.Device.AskAsync(new BinaryQuestion("CUSTom?")).WaitAsync(Hang));

        await AssertTheCardIsAskedAgainAsync(rig);
    }

    [Fact]
    public async Task ALateZeroToARawCapture_IsNotTakenForTheSdCardBeingOff()
    {
        using var rig = new Rig();
        await rig.Device.ConnectAsync();
        rig.Board.AnswerLate("CUSTom?", "0");
        await rig.Device.WriteRawAsync("CUSTom?\r\n").WaitAsync(Hang);
        rig.Board.NobodyWaitsForTheOpenQuestion();

        await AssertTheCardIsAskedAgainAsync(rig);
    }

    /// <summary>The late <c>0</c> comes first, and then the card's own answer, which is <c>1</c>.</summary>
    private static async Task AssertTheCardIsAskedAgainAsync(Rig rig)
    {
        rig.Board.AnswerNext(AskSdState, "1");

        await rig.Device.InitializeAsync().WaitAsync(Hang);

        Assert.Equal(DeviceState.Ready, rig.Device.State);
        Assert.Equal(2, rig.Board.JournalFrom(AskSdState).Count(entry => entry == AskSdState));
    }

    [Fact]
    public async Task ANewConnection_DoesNotWaitForWhatTheOneBeforeStillOwed()
    {
        using var rig = new Rig();
        await rig.Device.ConnectAsync();
        rig.Board.AnswerNever(AskErrorQueue);
        await rig.Device.DrainErrorQueueAsync().WaitAsync(Hang);
        await rig.Device.DisconnectAsync();

        await rig.ConnectAndInitializeAsync();

        Assert.Equal([AskSdState, AskErrorQueue, "SYSTem:ECHO -1"], rig.Board.JournalFrom(AskSdState).Take(3));
    }

    private sealed class Rig : IDisposable
    {
        private readonly BoardTransport _transport;

        public Rig(bool isUsb = true)
        {
            _transport = new BoardTransport(Board, isUsb);
            Device = new BoardDevice(_transport);
            Device.SetTimeProviderForTesting(Board.Clock);
        }

        public Board Board { get; } = new();

        public BoardDevice Device { get; }

        public async Task ConnectAndInitializeAsync()
        {
            await Device.ConnectAsync().WaitAsync(Hang);
            await Device.InitializeAsync().WaitAsync(Hang);
        }

        public void Dispose()
        {
            Device.Dispose();
            _transport.Dispose();
        }
    }

    private sealed class BoardDevice(IStreamTransport transport) : DaqifiStreamingDevice("Board", transport)
    {
        /// <summary>A text exchange of its own, with its own tests.</summary>
        public override Task<CapabilityDocument?> ReadCapabilityDocumentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<CapabilityDocument?>(null);

        public Task<IReadOnlyList<string>> AskAsync(string question) => AskAsync(new ScpiMessage(question));

        public Task<IReadOnlyList<string>> AskAsync<T>(IOutboundMessage<T> question) =>
            ExecuteTextCommandAsync(() => Send(question));

        public Task WriteRawAsync(string text) =>
            ExecuteRawCaptureAsync((stream, token) => stream.WriteAsync(Encoding.ASCII.GetBytes(text), token).AsTask());
    }

    private sealed class BinaryQuestion(string text) : IOutboundMessage<byte[]>
    {
        public byte[] Data => Encoding.ASCII.GetBytes(text + "\r\n");

        public byte[] GetBytes() => Data;
    }

    private sealed class BoardTransport(Board board, bool isUsb) : IStreamTransport
    {
        public bool IsUsbConnection => isUsb;

        public Stream Stream => board;

        public bool IsConnected { get; private set; }

        public string ConnectionInfo => "Board";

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

        public void Dispose() => IsConnected = false;
    }

    /// <summary>
    /// The board's end of the serial line, and the device's clock with it. Time passes only when the
    /// device's reader comes back for more and there is nothing to read, which is after everything
    /// sent so far has reached the exchange. The waits that are due then run out at once. A wait for a
    /// reply runs out only when the board has left a question without one. So a slow machine changes
    /// neither which waits run out nor their order.
    /// </summary>
    private sealed class Board : Stream
    {
        /// <summary>Longer than every quiet window and settle delay, shorter than every wait for a reply.</summary>
        private static readonly TimeSpan LongestPause = TimeSpan.FromMilliseconds(500);

        private readonly object _gate = new();
        private readonly StringBuilder _fromHost = new();
        private readonly Queue<byte[]> _toHost = new();
        private readonly List<string> _journal = [];
        private readonly Queue<string> _errors = new();
        private readonly Dictionary<string, Queue<string?>> _scripted = [];
        private readonly Queue<string> _late = new();
        private readonly Queue<string> _behindTheLateReply = new();
        private string? _answerLate;
        private bool _questionLeftOpen;

        public Board() => Clock = new BoardClock(_gate);

        public BoardClock Clock { get; }

        public int QueuedErrorCount
        {
            get
            {
                lock (_gate)
                {
                    return _errors.Count;
                }
            }
        }

        public void QueueErrors(params string[] entries)
        {
            lock (_gate)
            {
                foreach (var entry in entries)
                {
                    _errors.Enqueue(entry);
                }
            }
        }

        public void AnswerNext(string question, string reply) => Script(question, reply);

        public void AnswerNever(string question) => Script(question, null);

        /// <summary>
        /// Leaves the next <paramref name="question"/> open until the device has given up on it and
        /// asked something else. The reply then comes first, and the one to the newer question once the
        /// device has begun to wait for more.
        /// </summary>
        public void AnswerLate(string question, string reply)
        {
            lock (_gate)
            {
                Script(question, null);
                _answerLate = reply;
            }
        }

        /// <summary>
        /// For a question written without an exchange around it: the next wait for a reply is another's.
        /// </summary>
        public void NobodyWaitsForTheOpenQuestion()
        {
            lock (_gate)
            {
                _questionLeftOpen = false;
            }
        }

        /// <summary>What was sent and what was waited out, from the first <paramref name="command"/> on.</summary>
        public IReadOnlyList<string> JournalFrom(string command)
        {
            lock (_gate)
            {
                return _journal.SkipWhile(entry => entry != command).ToList();
            }
        }

        private void Script(string question, string? reply)
        {
            lock (_gate)
            {
                if (!_scripted.TryGetValue(question, out var replies))
                {
                    _scripted[question] = replies = new Queue<string?>();
                }

                replies.Enqueue(reply);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                if (_toHost.TryDequeue(out var next))
                {
                    Assert.True(next.Length <= count);
                    next.CopyTo(buffer, offset);
                    return next.Length;
                }

                if (_behindTheLateReply.Count > 0 && Clock.IsPausing(LongestPause))
                {
                    _toHost.Enqueue(Line(_behindTheLateReply.Dequeue()));
                }
                else if (Clock.RunOut(LongestPause) is { } paused)
                {
                    // The settle pauses before each command are not what these tests are about.
                    if (paused >= TimeSpan.FromMilliseconds(250))
                    {
                        _journal.Add($"waited {paused.TotalMilliseconds:F0} ms");
                    }
                }
                else if (_questionLeftOpen && Clock.RunOut(TimeSpan.MaxValue) != null)
                {
                    _questionLeftOpen = false;
                }
                else
                {
                    // Nothing to do until the device sends or waits, both of which say so.
                    Monitor.Wait(_gate, 5);
                }

                return 0;
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                _fromHost.Append(Encoding.ASCII.GetString(buffer, offset, count));
                int newline;
                while ((newline = _fromHost.ToString().IndexOf('\n')) >= 0)
                {
                    var command = _fromHost.ToString(0, newline).Trim();
                    _fromHost.Remove(0, newline + 1);
                    _journal.Add(command);
                    if (command.EndsWith('?'))
                    {
                        Answer(command);
                    }
                }

                Monitor.PulseAll(_gate);
            }
        }

        private void Answer(string question)
        {
            if (question == "SYSTem:SYSInfoPB?")
            {
                _toHost.Enqueue(Status());
                return;
            }

            var reply = _scripted.TryGetValue(question, out var replies) && replies.Count > 0
                ? replies.Dequeue()
                : question switch
                {
                    AskErrorQueue => _errors.Count > 0 ? _errors.Dequeue() : NoError,
                    AskSdState => "0",
                    "*IDN?" => "DAQiFi,Nq1,000000000000004D,01-02",
                    _ => null,
                };

            if (reply == null)
            {
                _questionLeftOpen = true;
                if (_answerLate != null)
                {
                    _late.Enqueue(_answerLate);
                    _answerLate = null;
                }
            }
            else if (_late.TryDequeue(out var late))
            {
                _toHost.Enqueue(Line(late));
                _behindTheLateReply.Enqueue(reply);
            }
            else
            {
                _toHost.Enqueue(Line(reply));
            }
        }

        private static byte[] Line(string text) => Encoding.ASCII.GetBytes(text + "\r\n");

        private static byte[] Status()
        {
            using var buffer = new MemoryStream();
            new DaqifiOutMessage
            {
                DevicePn = "Nq1",
                DeviceSn = 77,
                DeviceFwRev = "3.9.1",
                AnalogInPortNum = 2,
                DigitalPortNum = 2,
            }.WriteDelimitedTo(buffer);
            return buffer.ToArray();
        }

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

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>A clock that stands still until <see cref="RunOut"/> moves it to the end of a wait.</summary>
    private sealed class BoardClock(object gate) : TimeProvider
    {
        private readonly List<Wait> _waits = [];
        private TimeSpan _now = TimeSpan.FromSeconds(1);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (gate)
            {
                return _now.Ticks;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var wait = new Wait(this, callback, state);
            wait.Change(dueTime, period);
            return wait;
        }

        /// <summary>Whether a wait of at most <paramref name="longest"/> is running.</summary>
        public bool IsPausing(TimeSpan longest) => _waits.Exists(wait => wait.Length <= longest);

        /// <summary>
        /// Ends the next wait to be due of at most <paramref name="longest"/>, and answers how long
        /// it was; <c>null</c> when there is none.
        /// </summary>
        public TimeSpan? RunOut(TimeSpan longest)
        {
            var wait = _waits.Where(candidate => candidate.Length <= longest).MinBy(candidate => candidate.DueAt);
            if (wait == null)
            {
                return null;
            }

            _waits.Remove(wait);
            _now = wait.DueAt > _now ? wait.DueAt : _now;

            // Not from here: what it wakes could need the reader, which is the caller.
            ThreadPool.QueueUserWorkItem(_ => wait.Callback(wait.State));
            return wait.Length;
        }

        private sealed class Wait(BoardClock clock, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback => callback;

            public object? State => state;

            public TimeSpan Length { get; private set; }

            public TimeSpan DueAt { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                clock.Set(this, dueTime);
                return true;
            }

            public void Arm(TimeSpan now, TimeSpan length) => (Length, DueAt) = (length, now + length);

            public void Dispose() => clock.Set(this, Timeout.InfiniteTimeSpan);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private void Set(Wait wait, TimeSpan dueTime)
        {
            lock (gate)
            {
                _waits.Remove(wait);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    wait.Arm(_now, dueTime);
                    _waits.Add(wait);
                    Monitor.PulseAll(gate);
                }
            }
        }
    }
}
