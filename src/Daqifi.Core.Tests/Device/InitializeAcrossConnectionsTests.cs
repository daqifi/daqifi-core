using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Google.Protobuf;
using System.Collections.Concurrent;
using System.Text;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// An initialization whose connection ended sends nothing to the connection after it (issue #1246).
/// Driven through the real connect, reader, writer and text exchanges, with only the wire scripted:
/// every connect opens a new line, and each line keeps the commands it received. The old call is
/// held on the device's clock, so each overlap is arranged rather than raced for.
/// </summary>
public class InitializeAcrossConnectionsTests
{
    /// <summary>Long enough that only a hang reaches it.</summary>
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    /// <summary>What a connection is sent by its own initialization, and nothing else.</summary>
    private static readonly string[] OneSetup =
    [
        "SYSTem:StopStreamData",
        "SYSTem:ERRor?",
        "SYSTem:ECHO -1",
        "SYSTem:POWer:STATe 1",
        "SYSTem:STReam:FORmat 0",
        "SYSTem:ERRor?",
        "SYSTem:SYSInfoPB?",
    ];

    /// <summary>What an observing session's own initialization sends.</summary>
    private static readonly string[] OneObservingSetup = ["SYSTem:ECHO -1", "SYSTem:SYSInfoPB?"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOldInitialization_AfterAManualReconnect_SendsNothingToTheNewConnection(bool newSessionObserves)
    {
        using var rig = new Rig();
        await rig.Device.ConnectAsync();
        var held = rig.Clock.HoldNextTimer();
        var old = rig.Device.InitializeAsync();
        await held.Reached.WaitAsync(Hang);

        await rig.Device.DisconnectAsync();
        rig.Device.PreserveActiveStream = newSessionObserves;
        await rig.Device.ConnectAsync();
        held.Release();

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => old.WaitAsync(Hang));
        await rig.Device.InitializeAsync().WaitAsync(Hang);

        Assert.Equal(DeviceState.Ready, rig.Device.State);
        Assert.Equal(newSessionObserves ? OneObservingSetup : OneSetup, rig.Transport.CommandsOn(2));
    }

    [Fact]
    public async Task AnOldInitialization_AfterAnAutomaticReconnect_SendsNothingToTheNewConnection()
    {
        using var rig = new Rig();
        rig.Device.ReconnectOptions = new ReconnectOptions
        {
            Enabled = true,
            MaximumAttempts = 1,
            InitialDelay = TimeSpan.FromMilliseconds(10),
        };
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Device.Reconnected += (_, _) => reconnected.TrySetResult();
        rig.Device.ReconnectFailed += (_, e) => reconnected.TrySetException(e.LastError ?? new IOException("gave up"));

        await rig.Device.ConnectAsync();
        var held = rig.Clock.HoldNextTimer();
        var old = rig.Device.InitializeAsync();
        await held.Reached.WaitAsync(Hang);

        rig.Transport.SimulateDrop();
        await reconnected.Task.WaitAsync(Hang);
        held.Release();
        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => old.WaitAsync(Hang));

        Assert.Equal(DeviceState.Ready, rig.Device.State);
        Assert.Equal(OneSetup, await rig.CommandsOnceWrittenAsync(2));
    }

    [Fact]
    public async Task AnOldInitialization_WaitingForItsStatus_DoesNotAskTheNewConnectionForOne()
    {
        // The first board never describes itself, so the call is left in the loop that asks again.
        using var rig = new Rig(connection => connection > 1);
        await rig.Device.ConnectAsync();
        TimerHold? held = null;
        rig.Device.BeforeSend = command =>
        {
            if (command == ScpiMessageProducer.GetDeviceInfo.Data && held == null)
            {
                held = rig.Clock.HoldNextTimer();
            }
        };
        var old = rig.Device.InitializeAsync();
        await rig.Transport.Received(1, "SYSTem:SYSInfoPB?").WaitAsync(Hang);
        await held!.Reached.WaitAsync(Hang);

        await rig.Device.DisconnectAsync();
        await rig.Device.ConnectAsync();
        await rig.Device.InitializeAsync().WaitAsync(Hang);
        held.Release();

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => old.WaitAsync(Hang));
        Assert.Equal(DeviceState.Ready, rig.Device.State);
        Assert.Equal(OneSetup, await rig.CommandsOnceWrittenAsync(2));
    }

    [Fact]
    public async Task AReconnectBetweenTheCheckAndTheSend_StillLeavesTheNewConnectionAlone()
    {
        using var rig = new Rig();
        await rig.Device.ConnectAsync();
        rig.Device.BeforeSend = command =>
        {
            if (command == ScpiMessageProducer.StopStreaming.Data)
            {
                // The device reads its clock after the last check and before it picks the producer.
                rig.Device.BeforeSend = null;
                rig.Clock.OnNextTimestampOfThisThread(rig.Reconnect);
            }
        };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => rig.Device.InitializeAsync().WaitAsync(Hang));
        await rig.Device.InitializeAsync().WaitAsync(Hang);

        Assert.Equal(OneSetup, rig.Transport.CommandsOn(2));
    }

    [Fact]
    public async Task ACommandHeldBackBehindAnOperationOnTheNewConnection_IsNotSentWhenItsTurnComes()
    {
        using var rig = new Rig();
        await rig.Device.ConnectAsync();
        var operation = new TaskCompletionSource();
        Task? exclusive = null;
        rig.Device.BeforeSend = command =>
        {
            if (command == ScpiMessageProducer.StopStreaming.Data)
            {
                // Asked for after the last check, just before the command joins the backlog.
                rig.Device.BeforeSend = null;
                rig.Device.OnNextBacklogCapRead = () =>
                {
                    rig.Reconnect();
                    exclusive = rig.Device.RunExclusiveAsync(_ => operation.Task);
                };
            }
        };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => rig.Device.InitializeAsync().WaitAsync(Hang));
        Assert.True(rig.Device.SendsAreHeldBack);
        operation.SetResult();
        await exclusive!.WaitAsync(Hang);
        await rig.Device.InitializeAsync().WaitAsync(Hang);

        Assert.Equal(OneSetup, rig.Transport.CommandsOn(2));
    }

    [Fact]
    public async Task WhatStartsDuringAnInitialization_CanStillSendAfterIt()
    {
        // A state handler runs on the initialization's own flow, and a loop a subclass starts from
        // its hook inherits that flow. Neither is the initialization once the device is ready.
        using var rig = new Rig();
        var ready = new TaskCompletionSource();
        Task? background = null;
        rig.Device.Initializing = () => background = Task.Run(async () =>
        {
            await ready.Task;
            rig.Device.Send(new ScpiMessage("FROM:HOOK"));
        });
        rig.Device.StateChanged += (_, e) =>
        {
            if (e.CurrentState == DeviceState.Ready)
            {
                rig.Device.Send(new ScpiMessage("FROM:HANDLER"));
            }
        };

        await rig.Device.ConnectAsync();
        await rig.Device.InitializeAsync().WaitAsync(Hang);
        ready.SetResult();
        await background!.WaitAsync(Hang);

        await rig.Transport.Received(1, "FROM:HANDLER").WaitAsync(Hang);
        await rig.Transport.Received(1, "FROM:HOOK").WaitAsync(Hang);
    }

    private sealed class Rig : IDisposable
    {
        public Rig(Func<int, bool>? describesItself = null)
        {
            Transport = new RecordingTransport(describesItself ?? (_ => true));
            Device = new BoardDevice(Transport);
            Device.SetTimeProviderForTesting(Clock);
        }

        public RecordingTransport Transport { get; }

        public BoardDevice Device { get; }

        public SeamClock Clock { get; } = new();

        public void Reconnect()
        {
            Device.Disconnect();
            Device.Connect();
        }

        /// <summary>
        /// The commands of a connection, once everything queued for it so far has been written.
        /// </summary>
        public async Task<IReadOnlyList<string>> CommandsOnceWrittenAsync(int connection)
        {
            Device.Send(new ScpiMessage("END"));
            await Transport.Received(connection, "END").WaitAsync(Hang);
            return Transport.CommandsOn(connection).TakeWhile(command => command != "END").ToList();
        }

        public void Dispose()
        {
            Device.Dispose();
            Transport.Dispose();
        }
    }

    private sealed class BoardDevice(IStreamTransport transport) : DaqifiDevice("Board", transport)
    {
        /// <summary>Runs before each text command is sent, with its text.</summary>
        public Action<string>? BeforeSend { get; set; }

        /// <summary>Runs from the initialization hook a subclass has.</summary>
        public Action? Initializing { get; set; }

        /// <summary>Runs once, the next time a send is about to look at the backlog.</summary>
        public Action? OnNextBacklogCapRead { get; set; }

        internal override int MaxDeferredSends
        {
            get
            {
                var action = OnNextBacklogCapRead;
                OnNextBacklogCapRead = null;
                action?.Invoke();
                return base.MaxDeferredSends;
            }
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> text)
            {
                BeforeSend?.Invoke(text.Data);
            }

            base.Send(message);
        }

        protected override Task OnDeviceInitializingAsync(bool preserveActiveStream, CancellationToken cancellationToken)
        {
            Initializing?.Invoke();
            return Task.CompletedTask;
        }

        // A text exchange of its own with its own tests; it would only add its timeouts here.
        public override Task<CapabilityDocument?> ReadCapabilityDocumentAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<CapabilityDocument?>(null);
    }

    /// <summary>A timer that fires when the test says so.</summary>
    private sealed class TimerHold
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _fire;

        /// <summary>Completes once something waits on the timer.</summary>
        public Task Reached => _reached.Task;

        public void Hold(Action fire)
        {
            _fire = fire;
            _reached.TrySetResult();
        }

        public void Release() => _fire!();
    }

    /// <summary>The system clock, with a place to hold one wait and a place to run something mid-call.</summary>
    private sealed class SeamClock : TimeProvider
    {
        private TimerHold? _next;
        private Action? _onTimestamp;
        private int _thread;

        public TimerHold HoldNextTimer()
        {
            var hold = new TimerHold();
            Volatile.Write(ref _next, hold);
            return hold;
        }

        public void OnNextTimestampOfThisThread(Action action)
        {
            _thread = Environment.CurrentManagedThreadId;
            Volatile.Write(ref _onTimestamp, action);
        }

        public override long TimestampFrequency => System.TimestampFrequency;

        public override long GetTimestamp()
        {
            if (Volatile.Read(ref _onTimestamp) is { } action && Environment.CurrentManagedThreadId == _thread)
            {
                _onTimestamp = null;
                action();
            }

            return System.GetTimestamp();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Interlocked.Exchange(ref _next, null) is not { } hold)
            {
                return System.CreateTimer(callback, state, dueTime, period);
            }

            hold.Hold(() => callback(state));
            return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A link that opens a new line on every connect, as a reopened port or socket does.</summary>
    private sealed class RecordingTransport(Func<int, bool> describesItself) : IStreamTransport
    {
        private readonly List<BoardLine> _lines = [];
        private volatile bool _isConnected;

        public bool IsUsbConnection => false;

        public Stream Stream => _isConnected ? _lines[^1] : throw new TransportNotConnectedException("Not connected.");

        public bool IsConnected => _isConnected;

        public string ConnectionInfo => "Recording board";

        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        /// <summary>The commands the <paramref name="connection"/>-th connection received, from 1.</summary>
        public IReadOnlyList<string> CommandsOn(int connection) => _lines[connection - 1].Commands;

        public Task Received(int connection, string command) => _lines[connection - 1].Received(command);

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            _lines.Add(new BoardLine(describesItself(_lines.Count + 1)));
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

        public void SimulateDrop()
        {
            _isConnected = false;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo, new IOException("unplugged")));
        }

        public void Dispose() => _isConnected = false;
    }

    /// <summary>The board's end of one connection.</summary>
    private sealed class BoardLine(bool describesItself) : Stream
    {
        private readonly BlockingCollection<byte[]> _toHost = new();
        private readonly StringBuilder _fromHost = new();
        private readonly List<string> _commands = [];
        private readonly List<(string Command, TaskCompletionSource Seen)> _waiters = [];

        public IReadOnlyList<string> Commands
        {
            get { lock (_fromHost) { return [.. _commands]; } }
        }

        public Task Received(string command)
        {
            lock (_fromHost)
            {
                if (_commands.Contains(command))
                {
                    return Task.CompletedTask;
                }

                var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((command, seen));
                return seen.Task;
            }
        }

        // Every reply is far shorter than the reader's buffer.
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_toHost.TryTake(out var next, 10))
            {
                return 0;
            }

            next.CopyTo(buffer, offset);
            return next.Length;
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
                    _commands.Add(command);
                    foreach (var waiter in _waiters.Where(waiter => waiter.Command == command))
                    {
                        waiter.Seen.TrySetResult();
                    }

                    if (command == "SYSTem:ERRor?")
                    {
                        _toHost.Add("0,\"No error\"\r\n"u8.ToArray());
                    }
                    else if (command == "SYSTem:SYSInfoPB?" && describesItself)
                    {
                        using var reply = new MemoryStream();
                        new DaqifiOutMessage
                        {
                            DevicePn = "Nq1",
                            DeviceSn = 9090539562006014104,
                            DeviceFwRev = "3.9.1",
                            AnalogInPortNum = 2,
                            DigitalPortNum = 2,
                        }.WriteDelimitedTo(reply);
                        _toHost.Add(reply.ToArray());
                    }
                }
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
