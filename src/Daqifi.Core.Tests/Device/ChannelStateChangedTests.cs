using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// <see cref="DaqifiStreamingDevice.ChannelStateChanged"/>: raised once for each change Core records
/// when a channel command goes out, held back behind an operation or not (issue #1107).
/// </summary>
public class ChannelStateChangedTests
{
    public static TheoryData<string> Commands() => new(Cases.Keys);

    /// <summary>A command, the change it makes, and the state it leaves.</summary>
    private static readonly Dictionary<string, (Action<StateDevice> Send, ChannelStateChange Change, Func<StateDevice, IChannel?> Channel, Func<StateDevice, object> State, object Expected)> Cases = new()
    {
        ["enable analog"] = (d => d.EnableChannel(d.Analog(1)), ChannelStateChange.Enabled, d => d.Analog(1), d => d.Analog(1).IsEnabled, true),
        ["disable analog"] = (d => d.DisableChannel(d.Analog(0)), ChannelStateChange.Enabled, d => d.Analog(0), d => d.Analog(0).IsEnabled, false),
        ["enable digital"] = (d => d.EnableChannel(d.Digital(3)), ChannelStateChange.Enabled, d => d.Digital(3), d => d.Digital(3).IsEnabled, true),
        ["direction"] = (d => d.SetDioDirection(d.Digital(3), ChannelDirection.Output), ChannelStateChange.Direction, d => d.Digital(3), d => d.Digital(3).Direction, ChannelDirection.Output),
        ["PWM on"] = (d => d.SetPwmEnabled(d.Digital(3), true), ChannelStateChange.PwmEnabled, d => d.Digital(3), d => d.Digital(3).IsPwmEnabled, true),
        ["PWM off"] = (d => d.SetPwmEnabled(d.Digital(4), false), ChannelStateChange.PwmEnabled, d => d.Digital(4), d => d.Digital(4).IsPwmEnabled, false),
        ["duty cycle"] = (d => d.SetPwmDutyCycle(d.Digital(3), 30), ChannelStateChange.PwmDutyCycle, d => d.Digital(3), d => d.Digital(3).PwmDutyCyclePercent, 30),
        ["frequency"] = (d => d.SetPwmFrequency(2000), ChannelStateChange.PwmFrequency, _ => null, d => d.PwmFrequencyHz, 2000),
    };

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task HeldBack_IsRaisedOnce_WhenTheOperationEnds_WithTheNewState(string command)
    {
        // The acceptance case of #1107: nothing while the command waits, then one event before the
        // operation's RunExclusiveAsync returns, and the state read in the handler is the new one.
        using var device = await StateDevice.CreateAsync();
        var (send, change, channel, state, expected) = Cases[command];
        var seen = device.Watch(state);
        var whileHeld = -1;

        await device.WhileHeldAsync(() => send(device), beforeRelease: () => whileHeld = seen.Count);

        Assert.Equal(0, whileHeld);
        var raised = Assert.Single(seen);
        Assert.Equal(change, raised.Change);
        Assert.Same(channel(device), raised.Channel);
        Assert.Equal(expected, raised.State);
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task SentAtOnce_IsRaisedOnce_BeforeTheCallReturns(string command)
    {
        using var device = await StateDevice.CreateAsync();
        var (send, change, channel, state, expected) = Cases[command];
        var seen = device.Watch(state);

        send(device);

        var raised = Assert.Single(seen);
        Assert.Equal(change, raised.Change);
        Assert.Same(channel(device), raised.Channel);
        Assert.Equal(expected, raised.State);
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task TheSameCommandAgain_RaisesNothingMore(string command)
    {
        // Once per change: a command that sets what Core already records is no change.
        using var device = await StateDevice.CreateAsync();
        var (send, _, _, state, _) = Cases[command];
        send(device);
        var seen = device.Watch(state);

        await device.WhileHeldAsync(() => send(device));
        send(device);

        Assert.Empty(seen);
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task Dropped_RaisesNothing(string command)
    {
        using var device = await StateDevice.CreateAsync();
        var (send, _, _, state, _) = Cases[command];
        var seen = device.Watch(state);

        await device.WhileHeldAsync(() =>
        {
            send(device);
            device.DropWhatIsHeldBack();
        });

        Assert.Empty(seen);
    }

    [Fact]
    public async Task NotSentAtAll_RaisesNothing()
    {
        using var device = await StateDevice.CreateAsync();
        var seen = device.Watch(d => d.Analog(1).IsEnabled);
        device.FailNextSend = true;

        Assert.Throws<IOException>(() => device.EnableChannel(device.Analog(1)));

        Assert.Empty(seen);
    }

    [Fact]
    public async Task AHeldBackEnable_TheDeviceRefusesAsItArrives_RaisesNothing()
    {
        // It went out after a start the operation sent, so the device kept its channels (#1079).
        using var device = await StateDevice.CreateAsync();
        device.DisableChannel(device.Analog(0));
        var seen = device.Watch(d => d.Analog(0).IsEnabled);

        await device.WhileHeldAsync(
            () => device.EnableChannel(device.Analog(0)),
            inOperation: device.StartStreaming);

        Assert.Empty(seen);
    }

    [Fact]
    public async Task DisableAllChannels_RaisesOnceForEachChannelThatChanged()
    {
        using var device = await StateDevice.CreateAsync();
        device.EnableChannels([device.Analog(2), device.Digital(5)]);
        var seen = device.Watch(_ => false);

        await device.WhileHeldAsync(device.DisableAllChannels);

        Assert.Equal(
            new IChannel[] { device.Analog(0), device.Analog(2), device.Digital(5) }.OrderBy(c => c.Name),
            seen.Select(e => e.Channel!).OrderBy(c => c.Name));
        Assert.All(seen, e => Assert.Equal(ChannelStateChange.Enabled, e.Change));
        Assert.All(seen, e => Assert.False(e.Channel!.IsEnabled));
    }

    [Fact]
    public async Task AHeldBackEnable_TheOperationOvertakes_EachChangeIsRaisedOnce_InTheOrderItReachedTheDevice()
    {
        // The operation's own enable goes out first, so it is raised first, inside the operation;
        // the held-back one follows when the operation ends, worked out on top of it.
        using var device = await StateDevice.CreateAsync();
        var seen = device.Watch(_ => true);
        var inOperation = -1;

        await device.WhileHeldAsync(
            () => device.EnableChannel(device.Analog(1)),
            inOperation: () =>
            {
                device.EnableChannel(device.Analog(2));
                inOperation = seen.Count;
            });

        Assert.Equal(1, inOperation);
        Assert.Equal(new IChannel[] { device.Analog(2), device.Analog(1) }, seen.Select(e => e.Channel!));
        Assert.Equal("AI0 AI1 AI2", device.Enabled);
    }

    [Fact]
    public async Task TwoHeldBack_OnTheSameChannel_RaiseOnlyTheChangesTheyMake()
    {
        // Enable then disable: each goes out in turn, and each is a change when it lands.
        using var device = await StateDevice.CreateAsync();
        var seen = device.Watch(d => d.Analog(1).IsEnabled);

        await device.WhileHeldAsync(() =>
        {
            device.EnableChannel(device.Analog(1));
            device.DisableChannel(device.Analog(1));
        });

        Assert.Equal(new object[] { true, false }, seen.Select(e => e.State));
    }

    [Fact]
    public async Task AThrowingSubscriber_CostsNeitherTheOthersNorTheCommand()
    {
        using var device = await StateDevice.CreateAsync();
        var others = 0;
        device.ChannelStateChanged += (_, _) => throw new InvalidOperationException("subscriber");
        device.ChannelStateChanged += (_, _) => others++;

        await device.WhileHeldAsync(() => device.EnableChannel(device.Analog(1)));
        device.EnableChannel(device.Analog(2));

        Assert.Equal(2, others);
        Assert.Equal("AI0 AI1 AI2", device.Enabled);
    }

    [Fact]
    public async Task AHandlerThatSendsACommand_SeesItsChangeAfterItReturns()
    {
        using var device = await StateDevice.CreateAsync();
        var order = new List<string>();
        device.ChannelStateChanged += (_, e) =>
        {
            order.Add($"start {e.Channel!.Name}");
            if (ReferenceEquals(e.Channel, device.Analog(1)))
            {
                device.EnableChannel(device.Analog(2));
            }

            order.Add($"end {e.Channel!.Name}");
        };

        device.EnableChannel(device.Analog(1));

        Assert.Equal(new[] { "start AI1", "end AI1", "start AI2", "end AI2" }, order);
        Assert.Equal("AI0 AI1 AI2", device.Enabled);
    }

    [Fact]
    public async Task AStatusMessage_RaisesNothing()
    {
        // Only commands: what the device reports of itself is not a change Core commanded.
        using var device = await StateDevice.CreateAsync();
        var seen = device.Watch(_ => true);

        device.PopulateChannelsFromStatus(StateDevice.Status(analogEnabled: 0b110));

        Assert.Empty(seen);
    }

    [Fact]
    public void Args_CarryWhatTheyWereGiven()
    {
        var channel = new AnalogChannel(3);

        var args = new ChannelStateChangedEventArgs(ChannelStateChange.Enabled, channel);

        Assert.Equal(ChannelStateChange.Enabled, args.Change);
        Assert.Same(channel, args.Channel);
        Assert.Null(new ChannelStateChangedEventArgs(ChannelStateChange.PwmFrequency, null).Channel);
    }

    /// <summary>One event, and the state read inside the handler.</summary>
    private sealed record Seen(ChannelStateChange Change, IChannel? Channel, object State);

    private sealed class StateDevice : DaqifiStreamingDevice
    {
        private const int BacklogCap = 4;

        private StateDevice()
            : base("State", new NullTransport())
        {
        }

        internal override int MaxDeferredSends => BacklogCap;

        public bool FailNextSend { get; set; }

        /// <summary>The names of the enabled channels.</summary>
        public string Enabled => string.Join(' ', Channels.Where(c => c.IsEnabled).Select(c => c.Name));

        public IAnalogChannel Analog(int number) =>
            Channels.OfType<IAnalogChannel>().Single(c => c.ChannelNumber == number);

        public IDigitalChannel Digital(int number) =>
            Channels.OfType<IDigitalChannel>().Single(c => c.ChannelNumber == number);

        public static DaqifiOutMessage Status(byte analogEnabled) => new()
        {
            AnalogInPortNum = 4,
            AnalogInRes = 65535,
            AnalogInPortEnabled = Google.Protobuf.ByteString.CopyFrom(analogEnabled),
            DigitalPortNum = 8,
        };

        public static async Task<StateDevice> CreateAsync()
        {
            Assert.True(CapabilityDocumentParser.TryParse(
                """
                {"schema_version":2,"channels":[
                  {"id":0,"kind":"analog-output","unit":"V","resolution_bits":12,"ranges":[{"min":0.000,"max":10.000}],"extensions":{}}
                ],"streaming":{"rate_model":{"absolute_max_hz":22000,"type1_aggregate_max_hz":55000,"per_tick_budget_hz":110000,"per_tick_overhead":6}}}
                """,
                out var document));

            var device = new StateDevice();
            await device.ConnectAsync();
            device.UpdateMetadata(metadata => metadata.WithCapabilityDocument(document!));
            device.SyncAnalogOutputChannelsFromCapabilities();
            device.PopulateChannelsFromStatus(Status(analogEnabled: 0b001));
            device.SetPwmEnabled(device.Digital(4), true);
            return device;
        }

        /// <summary>Records every event from now on, with <paramref name="state"/> read in the handler.</summary>
        public List<Seen> Watch(Func<StateDevice, object> state)
        {
            var seen = new List<Seen>();
            ChannelStateChanged += (sender, e) =>
            {
                Assert.Same(this, sender);
                lock (seen)
                {
                    seen.Add(new Seen(e.Change, e.Channel, state(this)));
                }
            };
            return seen;
        }

        /// <summary>
        /// Runs <paramref name="action"/> while an operation on another flow has the device, then
        /// <paramref name="beforeRelease"/> on this flow, then <paramref name="inOperation"/> in that
        /// operation, and returns once the operation's call has returned.
        /// </summary>
        public async Task WhileHeldAsync(Action action, Action? inOperation = null, Action? beforeRelease = null)
        {
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = Task.Run(() => RunExclusiveAsync(async _ =>
            {
                held.SetResult();
                await release.Task;
                inOperation?.Invoke();
            }));

            await held.Task;
            if (!Task.Run(action).Wait(TimeSpan.FromSeconds(20)))
            {
                Assert.Fail("The action did not return.");
            }

            beforeRelease?.Invoke();
            release.SetResult();
            await operation;
        }

        /// <summary>Fills the backlog until none of what was held back is left in it.</summary>
        public void DropWhatIsHeldBack()
        {
            for (var i = 0; i < BacklogCap; i++)
            {
                Send(new ScpiMessage("FILLER"));
            }
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (FailNextSend)
            {
                FailNextSend = false;
                throw new IOException("gone");
            }

            base.Send(message);
        }
    }

    private sealed class NullTransport : IStreamTransport
    {
        public bool IsUsbConnection => false;

        public Stream Stream { get; } = Stream.Null;

        public bool IsConnected { get; private set; }

        public string ConnectionInfo => "Null";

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

        public void Dispose()
        {
        }
    }
}
