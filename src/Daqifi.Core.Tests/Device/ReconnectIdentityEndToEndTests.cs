using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Tests.TestSupport;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;
using System.Text;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// <see cref="ReconnectOptions.RequireSameIdentity"/> through the real connect, reader,
/// initialization and reconnect loop, with only the wire scripted (issue #1110). The board on the
/// port can be swapped between the drop and the reconnect, and every command it receives is kept,
/// so a test can show what a refused board was sent.
/// </summary>
public class ReconnectIdentityEndToEndTests
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(20);

    private const ulong LostBoardSerial = 9090539562006014104;
    private const ulong OtherBoardSerial = 1234567890;

    private static ReconnectOptions Policy(int maxAttempts) => new()
    {
        Enabled = true,
        MaximumAttempts = maxAttempts,
        InitialDelay = TimeSpan.FromMilliseconds(10),
        MaximumDelay = TimeSpan.FromMilliseconds(20),
        RequireSameIdentity = true,
    };

    [Fact]
    public async Task InitialConnection_OnlyTakesControlAfterTheExpectedSerialAnswersOnThatTransport()
    {
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial, StreamingOnOpen: true));
        using var device = new BoardDevice(transport) { ExpectedSerialNumber = LostBoardSerial };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var commands = transport.Commands;
        Assert.Equal("SYSTem:SYSInfoPB?", commands[0]);
        var stop = commands.IndexOf("SYSTem:StopStreamData");
        Assert.True(stop > 0, string.Join(" | ", commands));
        Assert.All(commands.Take(stop), command => Assert.Equal("SYSTem:SYSInfoPB?", command));
        Assert.Contains("SYSTem:SYSInfoPB?", commands.Skip(stop + 1));
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.Equal("9090539562006014104", device.Metadata.SerialNumber);
    }

    [Fact]
    public async Task InitialConnection_ToASilentBoardAsksOnceASecond()
    {
        // The half millisecond made the end of the wait turn without a pause, with a request each time.
        var clock = new SteppedClock();
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial) { RawStatus = [] });
        using var device = new BoardDevice(transport) { ExpectedSerialNumber = LostBoardSerial };
        device.SetTimeProviderForTesting(clock);
        await device.ConnectAsync();

        var initialization = device.InitializeAsync(TimeSpan.FromMilliseconds(1200.5));
        await FakeClockPump.UntilAsync(clock, initialization, TimeSpan.FromMilliseconds(100));
        await AssertTimesOutAsync(initialization);

        // One, if the clock was stepped past the second before the wait looked again.
        Assert.InRange(transport.Commands.Count(command => command == "SYSTem:SYSInfoPB?"), 1, 2);
    }

    [Fact]
    public async Task InitialProbe_RecognizesStatusAfterAnEchoedQueryBeforeEchoIsDisabled()
    {
        // A Nyquist console with echo enabled prepends the request to the binary
        // reply. Include enough payload to exercise the framer's resynchronization.
        var board = new Board(LostBoardSerial);
        var status = board.Status();
        status.HostName = new string('N', 64);
        using var data = new MemoryStream();
        data.Write("SYSTem:SYSInfoPB?\r\n"u8);
        status.WriteDelimitedTo(data);
        data.Write("\r\nDAQIFI> "u8);
        using var transport = new SwappableBoardTransport(board with { RawStatus = data.ToArray() });
        using var device = new BoardDevice(transport) { ExpectedSerialNumber = OtherBoardSerial };
        await device.ConnectAsync();

        var mismatch = await Assert.ThrowsAsync<DeviceIdentityMismatchException>(() => device.InitializeAsync());

        Assert.Equal(LostBoardSerial.ToString(), mismatch.ActualIdentity.SerialNumber);
        Assert.Equal("SYSTem:SYSInfoPB?", Assert.Single(transport.Commands));
    }

    [Theory]
    [InlineData(OtherBoardSerial)]
    [InlineData(0UL)]
    public async Task InitialConnection_DifferentOrMissingSerialNeverChangesTheBoard(ulong actual)
    {
        using var transport = new SwappableBoardTransport(new Board(actual, StreamingOnOpen: true));
        var options = new DeviceConnectionOptions { ExpectedSerialNumber = LostBoardSerial };
        using (var device = DaqifiDeviceFactory.CreateDevice(transport, options))
        {
            await device.ConnectAsync();
            var failure = await Assert.ThrowsAsync<DeviceIdentityMismatchException>(() => device.InitializeAsync());
            Assert.Equal("9090539562006014104", failure.ExpectedIdentity.SerialNumber);
            Assert.Equal(actual == 0 ? null : "1234567890", failure.ActualIdentity.SerialNumber);
            Assert.Equal(DeviceState.InitializationFailed, device.State);
        }

        Assert.NotEmpty(transport.Commands);
        Assert.All(transport.Commands, command => Assert.Equal("SYSTem:SYSInfoPB?", command));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitialConnection_MalformedOrAbsentStatusTimesOutWithOnlyQueries(bool malformed)
    {
        var clock = new SteppedClock();
        var board = new Board(LostBoardSerial) { RawStatus = malformed ? [1, 0xff] : [] };
        using var transport = new SwappableBoardTransport(board);
        using var device = new BoardDevice(transport) { ExpectedSerialNumber = LostBoardSerial };
        device.SetTimeProviderForTesting(clock);
        await device.ConnectAsync();

        var timeout = TimeSpan.FromMilliseconds(300);
        var initialization = device.InitializeAsync(timeout);
        await transport.FirstCommand.Task.WaitAsync(EventTimeout);
        await clock.PassAsync(timeout);
        await AssertTimesOutAsync(initialization);

        Assert.Equal(DeviceState.InitializationFailed, device.State);
        Assert.NotEmpty(transport.Commands);
        Assert.All(transport.Commands, command => Assert.Equal("SYSTem:SYSInfoPB?", command));
    }

    [Fact]
    public void AnExpectedSerialOfZero_IsRefusedByTheDevice()
    {
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new DaqifiStreamingDevice("DAQiFi", transport) { ExpectedSerialNumber = 0 });
    }

    [Fact]
    public async Task InitialConnection_ToASilentBoardAsksBothQueriesAndThenTimesOut()
    {
        var clock = new SteppedClock();
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial) { RawStatus = [] });
        using var device = new BoardDevice(transport) { ExpectedSerialNumber = LostBoardSerial };
        device.SetTimeProviderForTesting(clock);
        await device.ConnectAsync();

        var initialization = device.InitializeAsync(TimeSpan.FromSeconds(2));
        await PassToTheIdnQueryAsync(clock, device, transport);
        await FakeClockPump.UntilAsync(clock, initialization, TimeSpan.FromMilliseconds(50));
        await AssertTimesOutAsync(initialization);

        Assert.Contains("*IDN?", transport.Commands);
        AssertOnlyIdentityQueries(transport.Commands);
    }

    [Fact]
    public async Task CancelledInitialProbe_LeavesTheConnectionUninitializedAndTheBoardUntouched()
    {
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial) { RawStatus = [] });
        using var device = new BoardDevice(transport) { ExpectedSerialNumber = LostBoardSerial };
        await device.ConnectAsync();
        using var cancellation = new CancellationTokenSource();

        var initialization = device.InitializeAsync(cancellationToken: cancellation.Token);
        await transport.FirstCommand.Task.WaitAsync(EventTimeout);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initialization);

        Assert.Equal(DeviceState.Connected, device.State);
        Assert.All(transport.Commands, command => Assert.Equal("SYSTem:SYSInfoPB?", command));
    }

    [Fact]
    public async Task InitialConnection_WithoutAnExpectedSerialKeepsTheOriginalCommandOrder()
    {
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial));
        using var device = new BoardDevice(transport);
        await device.ConnectAsync();
        await device.InitializeAsync();

        Assert.Equal("SYSTem:StopStreamData", transport.Commands[0]);
        Assert.Equal(DeviceState.Ready, device.State);
    }

    [Fact]
    public async Task WithBothIdentityChecks_TheSameBoardIsQueriedOnceBeforeTakeover()
    {
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial));
        using var device = new BoardDevice(transport)
        {
            ExpectedSerialNumber = LostBoardSerial,
            ReconnectOptions = Policy(maxAttempts: 1)
        };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        transport.SimulateDrop();
        await reconnected;

        var commands = transport.CommandsSinceDrop;
        var stop = commands.IndexOf("SYSTem:StopStreamData");
        Assert.Equal(1, stop);
        Assert.Equal("SYSTem:SYSInfoPB?", commands[0]);
        Assert.Contains("SYSTem:SYSInfoPB?", commands.Skip(stop + 1));
    }

    [Theory]
    [InlineData(OtherBoardSerial)]
    [InlineData(0UL)]
    public async Task WithBothIdentityChecks_AnUnconfirmedSerialIsRefusedEvenWithTheSameMac(ulong reported)
    {
        byte[] mac = [0x02, 0x12, 0x34, 0x56, 0x78, 0x90];
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial, mac));
        using var device = new BoardDevice(transport)
        {
            ExpectedSerialNumber = LostBoardSerial,
            ReconnectOptions = Policy(maxAttempts: 1)
        };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        transport.BoardOnPort = new Board(reported, mac);
        transport.SimulateDrop();
        var result = await failed;

        Assert.IsType<DeviceIdentityMismatchException>(result.LastError);
        Assert.Equal("SYSTem:SYSInfoPB?", Assert.Single(transport.CommandsSinceDrop));
    }

    [Fact]
    public async Task TheSameBoardComingBack_IsIdentifiedBeforeItIsInitialized_AndReconnected()
    {
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial));
        using var device = new BoardDevice(transport) { ReconnectOptions = Policy(maxAttempts: 2) };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        transport.SimulateDrop();
        var result = await reconnected;

        Assert.Equal(1, result.AttemptNumber);
        Assert.Equal(DeviceState.Ready, device.State);

        // The question comes before anything that changes the board.
        var commands = transport.CommandsSinceDrop;
        Assert.Equal("SYSTem:SYSInfoPB?", commands[0]);
        Assert.True(
            commands.IndexOf("SYSTem:SYSInfoPB?") < commands.IndexOf("SYSTem:StopStreamData"),
            string.Join(" | ", commands));
    }

    [Fact]
    public async Task TheSameBoardComingBackStillStreaming_IsIdentifiedAmongItsFrames_ThenStoppedBeforeTheErrorQueueIsRead()
    {
        // A board with its own power keeps streaming through an unplug. The identity question has
        // to find its status reply among the stream frames, and initialization (issue #1096) still
        // has to stop the stream before it reads the error queue.
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial));
        using var device = new BoardDevice(transport) { ReconnectOptions = Policy(maxAttempts: 1) };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        transport.BoardOnPort = new Board(LostBoardSerial, StreamingOnOpen: true);
        transport.SimulateDrop();
        var result = await reconnected;

        Assert.Equal(1, result.AttemptNumber);
        Assert.Equal(DeviceState.Ready, device.State);

        var commands = transport.CommandsSinceDrop;
        var trace = string.Join(" | ", commands);
        Assert.Equal("SYSTem:SYSInfoPB?", commands[0]);
        var stop = commands.IndexOf("SYSTem:StopStreamData");
        Assert.True(stop > 0, trace);
        Assert.True(stop < commands.IndexOf("SYSTem:ERRor?"), trace);
    }

    [Fact]
    public async Task AnotherBoardOnThePort_IsOnlyAskedWhoItIs_AndIsRefused()
    {
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial));
        using var device = new BoardDevice(transport) { ReconnectOptions = Policy(maxAttempts: 2) };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var reconnectedCount = 0;
        device.Reconnected += (_, _) => Interlocked.Increment(ref reconnectedCount);
        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);

        transport.BoardOnPort = new Board(OtherBoardSerial);
        transport.SimulateDrop();
        var result = await failed;

        Assert.False(result.WasCanceled);
        Assert.Equal(2, result.AttemptsMade);
        var mismatch = Assert.IsType<DeviceIdentityMismatchException>(result.LastError);
        Assert.Equal(LostBoardSerial.ToString(), mismatch.ExpectedIdentity.SerialNumber);
        Assert.Equal(OtherBoardSerial.ToString(), mismatch.ActualIdentity.SerialNumber);
        Assert.Equal(0, Volatile.Read(ref reconnectedCount));
        Assert.Equal(DeviceState.Failed, device.State);

        // The other board was asked which unit it is and nothing else: its stream was not
        // stopped, its power and stream format were not touched, nothing was configured on it.
        var commands = transport.CommandsSinceDrop;
        Assert.NotEmpty(commands);
        Assert.All(commands, c => Assert.Equal("SYSTem:SYSInfoPB?", c));

        // And the device still describes the board it lost.
        Assert.Equal(LostBoardSerial.ToString(), device.Metadata.SerialNumber);
    }

    [Fact]
    public async Task ABoardWithNoSerial_DoesNotPassOnTheFirmwaresAllZeroMac()
    {
        // Both boards report the placeholder MAC 00-00-00-00-00-00. Matched on it, a board with
        // no serial would pass for any other.
        var zeroMac = new byte[6];
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial, zeroMac));
        using var device = new BoardDevice(transport) { ReconnectOptions = Policy(maxAttempts: 1) };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        transport.BoardOnPort = new Board(0, zeroMac);
        transport.SimulateDrop();
        var result = await failed;

        var mismatch = Assert.IsType<DeviceIdentityMismatchException>(result.LastError);
        Assert.True(mismatch.ActualIdentity.IsEmpty);
        Assert.Null(mismatch.ExpectedIdentity.MacAddress);
    }

    // Firmware 3.10.0 refuses the status request while the board streams or records (issue #1233).
    // The serial 0x1234567890123456 has only the digits 0-9 in hex, so it also shows that the serial
    // in the *IDN? reply is read as hex.
    [Theory]
    [InlineData(LostBoardSerial, true)]
    [InlineData(LostBoardSerial, false)]
    [InlineData(0x1234567890123456UL, true)]
    public async Task InitialConnection_ToABoardThatRefusesStatusWhileBusy_IsConfirmedByIdnThenStopped(
        ulong serial, bool sessionOnThisConnection)
    {
        using var transport = new SwappableBoardTransport(Board.Busy(serial, sessionOnThisConnection));
        using var device = new BoardDevice(transport) { ExpectedSerialNumber = serial };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var commands = transport.Commands;
        var trace = string.Join(" | ", commands);
        var stop = commands.IndexOf("SYSTem:StopStreamData");
        Assert.True(stop > 0, trace);
        Assert.Contains("*IDN?", commands.Take(stop));
        AssertOnlyIdentityQueries(commands.Take(stop));

        // The rest of the description comes once the session is stopped.
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.Equal(serial.ToString(), device.Metadata.SerialNumber);
        Assert.Equal("3.9.1", device.Metadata.FirmwareVersion);
        Assert.Equal(4, device.Channels.Count);
    }

    [Theory]
    [InlineData(OtherBoardSerial, true)]
    [InlineData(OtherBoardSerial, false)]
    [InlineData(0UL, false)]
    public async Task InitialConnection_ToAnotherBusyBoard_IsRefusedAndItsSessionIsLeftAlone(
        ulong actual, bool sessionOnThisConnection)
    {
        using var transport = new SwappableBoardTransport(Board.Busy(actual, sessionOnThisConnection));
        using var device = new BoardDevice(transport) { ExpectedSerialNumber = LostBoardSerial };
        await device.ConnectAsync();

        var mismatch = await Assert.ThrowsAsync<DeviceIdentityMismatchException>(() => device.InitializeAsync());

        Assert.Equal(actual == 0 ? null : actual.ToString(), mismatch.ActualIdentity.SerialNumber);
        AssertOnlyIdentityQueries(transport.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSameBoardComingBackBusy_IsConfirmedByIdn_AndReconnected(bool sessionOnThisConnection)
    {
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial));
        using var device = new BoardDevice(transport) { ReconnectOptions = Policy(maxAttempts: 1) };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        transport.BoardOnPort = Board.Busy(LostBoardSerial, sessionOnThisConnection);
        transport.SimulateDrop();
        await reconnected;

        var commands = transport.CommandsSinceDrop;
        var stop = commands.IndexOf("SYSTem:StopStreamData");
        Assert.Contains("*IDN?", commands.Take(stop));
        AssertOnlyIdentityQueries(commands.Take(stop));
        Assert.Equal(DeviceState.Ready, device.State);
    }

    [Fact]
    public async Task AnotherBusyBoardOnThePort_IsRefusedByTheReconnect_AndItsSessionIsLeftAlone()
    {
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial));
        using var device = new BoardDevice(transport) { ReconnectOptions = Policy(maxAttempts: 1) };
        await device.ConnectAsync();
        await device.InitializeAsync();

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        transport.BoardOnPort = Board.Busy(OtherBoardSerial, sessionOnThisConnection: false);
        transport.SimulateDrop();
        var result = await failed;

        var mismatch = Assert.IsType<DeviceIdentityMismatchException>(result.LastError);
        Assert.Equal(OtherBoardSerial.ToString(), mismatch.ActualIdentity.SerialNumber);
        AssertOnlyIdentityQueries(transport.CommandsSinceDrop);
    }

    [Fact]
    public async Task ASilentBoardOnThePort_EndsTheReconnectWithTheIdentityItHadToConfirm()
    {
        var clock = new SteppedClock();
        using var transport = new SwappableBoardTransport(new Board(LostBoardSerial));
        using var device = new BoardDevice(transport) { ReconnectOptions = Policy(maxAttempts: 1) };
        await device.ConnectAsync();
        await device.InitializeAsync();
        device.SetTimeProviderForTesting(clock);

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        transport.BoardOnPort = new Board(LostBoardSerial) { RawStatus = [] };
        transport.SimulateDrop();
        await FakeClockPump.UntilAsync(clock, failed, TimeSpan.FromMilliseconds(50));

        var timeout = Assert.IsType<DeviceIdentityTimeoutException>((await failed).LastError);
        Assert.Equal(LostBoardSerial.ToString(), timeout.ExpectedIdentity.SerialNumber);
        AssertOnlyIdentityQueries(transport.CommandsSinceDrop);
    }

    // A stream on this connection keeps the text exchange open, so the exchange needs the deadline of
    // the identity check: a board confirmed after it must not be taken over any more.
    [Theory]
    [InlineData(1400)]
    [InlineData(Timeout.Infinite)]
    public async Task InitialConnection_IdnReplyLateOrMissingDuringAStream_TimesOutOnTimeAndLeavesTheStreamAlone(
        int replyDelayMs)
    {
        var clock = new SteppedClock();
        var board = Board.Busy(LostBoardSerial, sessionOnThisConnection: true) with
        {
            IdnReplyDelayMs = replyDelayMs, Clock = clock,
        };
        using var transport = new SwappableBoardTransport(board);
        using var device = new BoardDevice(transport) { ExpectedSerialNumber = LostBoardSerial };
        device.SetTimeProviderForTesting(clock);
        await device.ConnectAsync();

        var timeout = TimeSpan.FromSeconds(1.6);
        var initialization = device.InitializeAsync(timeout);
        await PassToTheIdnQueryAsync(clock, device, transport);
        Assert.False(initialization.IsCompleted, "the check ended before its time was up.");

        // Without the deadline the exchange, which starts after 1 s, takes 2.5 s more, and this
        // clock goes no further than the timeout. Frames arrive between the steps, because an
        // exchange that saw none for a while would end for that reason.
        while (clock.Elapsed < timeout)
        {
            var framesRead = transport.FramesRead;
            await WaitUntil.ThatAsync(() => transport.FramesRead >= framesRead + 3, "the board to go on streaming", EventTimeout);
            clock.Advance(TimeSpan.FromMilliseconds(50));
        }

        await AssertTimesOutAsync(initialization);
        Assert.Contains("*IDN?", transport.Commands);
        AssertOnlyIdentityQueries(transport.Commands);
    }

    /// <summary>
    /// Takes the clock to where the board has been asked <c>*IDN?</c>, which Core does only with
    /// enough of the timeout left. In real time a busy runner had used that up by then.
    /// </summary>
    private static async Task PassToTheIdnQueryAsync(
        SteppedClock clock, BoardDevice device, SwappableBoardTransport transport)
    {
        // The wait for a status. It begins once the status query is queued. The writer has to be done
        // with that query before the wait ends: the text exchange that follows first waits for the
        // writer, on this same clock, and nothing here would let that wait pass.
        await clock.PassAsync(TimeSpan.FromSeconds(1), onceAlso: () => device.WriterIsIdle);

        // The pause ahead of the send in each text exchange.
        await clock.PassAsync(TimeSpan.FromMilliseconds(50));
        await WaitUntil.ThatAsync(() => transport.Commands.Contains("*IDN?"), "the board to be asked *IDN?", EventTimeout);
    }

    private static async Task AssertTimesOutAsync(Task initialization)
    {
        // Not WaitAsync: its own timeout would pass for the one expected here.
        Assert.Same(initialization, await Task.WhenAny(initialization, Task.Delay(EventTimeout)));
        var timeout = await Assert.ThrowsAsync<DeviceIdentityTimeoutException>(() => initialization);
        Assert.Equal(LostBoardSerial.ToString(), timeout.ExpectedIdentity.SerialNumber);
    }

    /// <summary>A clock that moves only when the test says so, and only once a wait has begun.</summary>
    private sealed class SteppedClock : FakeTimeProvider
    {
        private readonly List<TimeSpan> _waits = [];
        private readonly long _startedAt;

        public SteppedClock() => _startedAt = GetTimestamp();

        public TimeSpan Elapsed => GetElapsedTime(_startedAt);

        /// <summary>
        /// Lets a wait of <paramref name="length"/> pass, once the code under test has begun it.
        /// Time that passed before it had begun would not count for it.
        /// </summary>
        /// <param name="length">The length of the wait.</param>
        /// <param name="onceAlso">What has to hold, after the wait has begun, before it passes.</param>
        public async Task PassAsync(TimeSpan length, Func<bool>? onceAlso = null)
        {
            await WaitUntil.ThatAsync(() => TryTake(length), $"a wait of {length} to begin", EventTimeout);
            if (onceAlso is not null)
            {
                await WaitUntil.ThatAsync(onceAlso, $"what the wait of {length} depends on", EventTimeout);
            }

            Advance(length);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            lock (_waits)
            {
                _waits.Add(dueTime);
            }

            return timer;
        }

        private bool TryTake(TimeSpan length)
        {
            lock (_waits)
            {
                return _waits.Remove(length);
            }
        }
    }

    [Fact]
    public async Task ObservingABoardThatRefusesToDescribeItself_FailsAtOnceWithTheReason()
    {
        using var transport = new SwappableBoardTransport(
            Board.Busy(LostBoardSerial, sessionOnThisConnection: false));
        using var device = new BoardDevice(transport) { PreserveActiveStream = true };
        await device.ConnectAsync();

        var failure = await Assert.ThrowsAsync<ScpiInitializationErrorException>(() => device.InitializeAsync());

        Assert.Contains("streaming or recording", failure.Message);
        Assert.Equal("SYSTem:ECHO -1", Assert.Single(transport.Commands));
    }

    private static void AssertOnlyIdentityQueries(IEnumerable<string> commands)
    {
        var sent = commands.ToList();
        Assert.NotEmpty(sent);
        Assert.All(sent, command => Assert.Contains(command, new[] { "SYSTem:SYSInfoPB?", "*IDN?" }));
    }

    private static async Task<TArgs> WaitFor<TArgs>(Action<EventHandler<TArgs>> subscribe)
        where TArgs : EventArgs
    {
        var tcs = new TaskCompletionSource<TArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe((_, e) => tcs.TrySetResult(e));
        return await tcs.Task.WaitAsync(EventTimeout).ConfigureAwait(false);
    }

    /// <summary>What a board on the port reports about itself.</summary>
    /// <param name="SerialNumber">The serial number the board reports.</param>
    /// <param name="MacAddress">The MAC address the board reports, if any.</param>
    /// <param name="StreamingOnOpen">The board is still streaming when the port is opened, and
    /// sends a stream frame every 10 ms until it is sent <c>StopStreamData</c>.</param>
    private sealed record Board(ulong SerialNumber, byte[]? MacAddress = null, bool StreamingOnOpen = false)
    {
        public byte[]? RawStatus { get; init; }

        /// <summary>
        /// A session is live until <c>StopStreamData</c>, and until then the board refuses its
        /// status and the echo setting with -221, as firmware 3.10.0 does. The refusal is written
        /// to this connection only when the stream is not on it.
        /// </summary>
        public bool RefusesWhileBusy { get; init; }

        /// <summary>How long the reply to <c>*IDN?</c> takes; infinite for none.</summary>
        public int IdnReplyDelayMs { get; init; }

        /// <summary>What <see cref="IdnReplyDelayMs"/> is measured by.</summary>
        public TimeProvider Clock { get; init; } = TimeProvider.System;

        public static Board Busy(ulong serial, bool sessionOnThisConnection) =>
            new(serial, StreamingOnOpen: sessionOnThisConnection) { RefusesWhileBusy = true };

        public static byte[] StreamFrame()
        {
            var frame = new DaqifiOutMessage { MsgTimeStamp = 1 };
            frame.AnalogInData.Add(1234);
            using var buffer = new MemoryStream();
            frame.WriteDelimitedTo(buffer);
            return buffer.ToArray();
        }

        public DaqifiOutMessage Status()
        {
            var status = new DaqifiOutMessage
            {
                DevicePn = "Nq1",
                DeviceSn = SerialNumber,
                DeviceFwRev = "3.9.1",
                AnalogInPortNum = 2,
                DigitalPortNum = 2,
            };

            if (MacAddress is { } mac)
            {
                status.MacAddr = ByteString.CopyFrom(mac);
            }

            return status;
        }
    }

    /// <summary>
    /// Skips the capability-document read, a text exchange of its own with its own tests that
    /// would only add its timeouts here.
    /// </summary>
    private sealed class BoardDevice(IStreamTransport transport) : DaqifiStreamingDevice("Replug Board", transport)
    {
        public override Task<CapabilityDocument?> ReadCapabilityDocumentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<CapabilityDocument?>(null);

        /// <summary>Whether everything sent so far has been written and the writer is done with it.</summary>
        public bool WriterIsIdle =>
            ((ITextExchangeHost)this).SampleOutboundWriter() is { HasWorkOutstanding: false };
    }

    /// <summary>
    /// A serial line whose far end is whichever board is on the port when it is opened. Each open
    /// hands out a fresh stream, as a reopened serial port does.
    /// </summary>
    private sealed class SwappableBoardTransport(Board initialBoard) : IStreamTransport
    {
        private readonly object _gate = new();
        private readonly List<string> _commands = [];
        private BoardStream? _stream;
        private bool _isConnected;
        private bool _disposed;
        private int _commandsAtDrop = -1;

        /// <summary>The board the next open reaches.</summary>
        public Board BoardOnPort { get; set; } = initialBoard;

        public TaskCompletionSource FirstCommand { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Commands
        {
            get { lock (_gate) { return _commands.ToList(); } }
        }

        /// <summary>How many stream frames the host has read on this connection.</summary>
        public int FramesRead
        {
            get { lock (_gate) { return _stream?.FramesRead ?? 0; } }
        }

        /// <summary>Every command the boards received after <see cref="SimulateDrop"/>.</summary>
        public List<string> CommandsSinceDrop
        {
            get
            {
                lock (_gate)
                {
                    return _commandsAtDrop < 0 ? [] : _commands.Skip(_commandsAtDrop).ToList();
                }
            }
        }

        public bool IsUsbConnection => false;

        public Stream Stream
        {
            get
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return _stream ?? throw new InvalidOperationException("not connected");
                }
            }
        }

        public bool IsConnected
        {
            get
            {
                lock (_gate)
                {
                    return _isConnected && !_disposed;
                }
            }
        }

        public string ConnectionInfo => "Swappable board";

        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _stream?.Dispose();
                _stream = new BoardStream(BoardOnPort, Record);
                _isConnected = true;
            }

            StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _isConnected = false;
            }

            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
            return Task.CompletedTask;
        }

        /// <summary>Reports a drop the way a transport's own detection would.</summary>
        public void SimulateDrop()
        {
            lock (_gate)
            {
                _isConnected = false;
                _commandsAtDrop = _commands.Count;
            }

            StatusChanged?.Invoke(
                this,
                new TransportStatusEventArgs(false, ConnectionInfo, new IOException("the board was unplugged")));
        }

        private void Record(string command)
        {
            lock (_gate)
            {
                _commands.Add(command);
                FirstCommand.TrySetResult();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _isConnected = false;
                _disposed = true;
                _stream?.Dispose();
            }
        }
    }

    /// <summary>
    /// The board end of the line: answers <c>SYSTem:ERRor?</c> with "no error" and
    /// <c>SYSTem:SYSInfoPB?</c> with the board's status frame, and records every command. A board
    /// that is streaming sends a stream frame whenever it has nothing else to send.
    /// </summary>
    private sealed class BoardStream(Board board, Action<string> record) : Stream
    {
        private readonly BlockingCollection<byte[]> _toHost = new();
        private volatile bool _streaming = board.StreamingOnOpen;
        private volatile bool _refusing = board.RefusesWhileBusy;
        private readonly StringBuilder _fromHost = new();
        private byte[]? _partial;
        private int _partialOffset;
        private int _framesRead;

        public int FramesRead => Volatile.Read(ref _framesRead);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_partial == null)
            {
                if (!_toHost.TryTake(out var next, 10))
                {
                    if (!_streaming)
                    {
                        return 0;
                    }

                    next = Board.StreamFrame();
                    Interlocked.Increment(ref _framesRead);
                }

                _partial = next;
                _partialOffset = 0;
            }

            var n = Math.Min(count, _partial.Length - _partialOffset);
            Array.Copy(_partial, _partialOffset, buffer, offset, n);
            _partialOffset += n;
            if (_partialOffset == _partial.Length)
            {
                _partial = null;
            }

            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_fromHost)
            {
                _fromHost.Append(Encoding.ASCII.GetString(buffer, offset, count));
                int newline;
                while ((newline = _fromHost.ToString().IndexOf('\n')) >= 0)
                {
                    var command = _fromHost.ToString(0, newline).Trim();
                    _fromHost.Remove(0, newline + 1);
                    record(command);
                    if (Answer(command) is { } reply)
                    {
                        _toHost.Add(reply);
                    }
                }
            }
        }

        private byte[]? Answer(string command)
        {
            if (_refusing && command is ("SYSTem:SYSInfoPB?" or "SYSTem:ECHO -1"))
            {
                return _streaming ? null : "**ERROR: -221, \"Settings conflict\"\r\n"u8.ToArray();
            }

            switch (command)
            {
                case "SYSTem:StopStreamData":
                    _streaming = false;
                    _refusing = false;
                    return null;
                case "*IDN?" when board.RefusesWhileBusy:
                    var identification = Encoding.ASCII.GetBytes($"DAQiFi,Nq1,{board.SerialNumber:X16},01-02\r\n");
                    if (board.IdnReplyDelayMs == 0)
                    {
                        return identification;
                    }

                    _ = Task.Delay(TimeSpan.FromMilliseconds(board.IdnReplyDelayMs), board.Clock)
                        .ContinueWith(_ => _toHost.Add(identification), TaskScheduler.Default);
                    return null;
                case "SYSTem:ERRor?":
                    return Encoding.ASCII.GetBytes("0,\"No error\"\r\n");
                case "SYSTem:SYSInfoPB?":
                    if (board.RawStatus is { } raw)
                    {
                        return raw.Length == 0 ? null : raw;
                    }

                    using (var buffer = new MemoryStream())
                    {
                        if (_streaming)
                        {
                            // Frames already in flight arrive ahead of the reply.
                            buffer.Write(Board.StreamFrame());
                            buffer.Write(Board.StreamFrame());
                        }

                        board.Status().WriteDelimitedTo(buffer);
                        buffer.Write("\r\n"u8);
                        return buffer.ToArray();
                    }
                default:
                    return null;
            }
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
}
