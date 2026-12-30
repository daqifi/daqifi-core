using System.Collections.Concurrent;
using System.Reflection;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using ThreadState = System.Threading.ThreadState;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// The rules that hold a device's channel list together: one lock for every path that changes it,
/// events raised with that lock free, and a version that moves with every change.
/// </summary>
/// <remarks>
/// Run through a real <see cref="DaqifiStreamingDevice"/>, because what is checked is that the
/// status path, the capability path and the channel commands agree with each other.
/// </remarks>
public class ChannelSetTests
{
    /// <summary>
    /// How long a step that nothing should be blocking may take before the test fails. Only a
    /// failing test waits this long.
    /// </summary>
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private const string OneDac = """{"id":0,"kind":"analog-output","resolution_bits":12,"ranges":[{"min":0,"max":10}],"extensions":{}}""";

    #region One lock

    /// <summary>Every path that reads or changes the channel list.</summary>
    public static TheoryData<string> Paths => new() { "snapshot", "status", "outputs", "command" };

    /// <summary>
    /// A second lock would let a status rewrite the enabled channels between a command reading
    /// them and recording them (#409).
    /// </summary>
    [Theory]
    [MemberData(nameof(Paths))]
    public void WhileAnOperationHoldsTheChannels_EveryOtherPathWaits(string path)
    {
        var device = DeviceWithOutputs(OneDac);

        var other = Contender(device, path);
        ((IDeviceOperationHost)device).WithChannelsLock(() => AssertWaits(other));

        Assert.True(other.Finishes(), "The path never got the lock after it was released.");
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void WhileAStatusIsBeingApplied_EveryOtherPathWaits(string path)
    {
        var device = DeviceWithOutputs(OneDac);
        var other = Contender(device, path);
        var applying = 0;
        OnEnablementChanged(Analog(device, 0), () =>
        {
            // Only the status of this test, not a change the other thread makes afterwards.
            if (Interlocked.Exchange(ref applying, 1) == 0)
            {
                AssertWaits(other);
            }
        });

        device.PopulateChannelsFromStatus(Status(enabledMask: 0b01));

        Assert.Equal(1, applying);
        Assert.True(other.Finishes(), "The path never got the lock after the status was applied.");
    }

    [Fact]
    public void WhileAChannelCommandIsBeingRecorded_AStatusWaits()
    {
        var device = DeviceWithOutputs(OneDac);
        var status = Contender(device, "status");
        var recording = 0;
        OnEnablementChanged(Analog(device, 0), () =>
        {
            if (Interlocked.Exchange(ref recording, 1) == 0)
            {
                AssertWaits(status);
            }
        });

        device.EnableChannel(Analog(device, 0));

        Assert.Equal(1, recording);
        Assert.True(status.Finishes(), "The status never got the lock after the command was recorded.");
    }

    [Fact]
    public void WhileTheOutputsAreBeingSynced_AStatusWaits()
    {
        // Core warns about the bad resolution while it holds the lock, which is what lets the
        // test act in the middle of the sync.
        var logger = new CapturingLogger();
        var device = DeviceWithOutputs(OneDac.Replace(":12", ":0"), logger);
        var status = Contender(device, "status");
        logger.OnFirstWarning = () => AssertWaits(status);

        device.SyncAnalogOutputChannelsFromCapabilities();

        Assert.Null(logger.OnFirstWarning);
        Assert.True(status.Finishes(), "The status never got the lock after the sync.");
        Assert.Null(logger.CallbackError);
    }

    [Fact]
    public void AnOperationHoldingTheChannels_CanReadAndChangeThem()
    {
        var device = DeviceWithOutputs(OneDac);
        var channelsSeen = 0;

        ((IDeviceOperationHost)device).WithChannelsLock(() =>
        {
            device.PopulateChannelsFromStatus(Status());
            device.SyncAnalogOutputChannelsFromCapabilities();
            channelsSeen = device.GetChannelsSnapshot().Count;
        });

        Assert.Equal(4, channelsSeen);
    }

    #endregion

    #region The event

    [Theory]
    [InlineData("status")]
    [InlineData("outputs")]
    public void ChannelsPopulated_IsRaisedByTheDevice_OnTheCallingThread_WithTheLockFree(string path)
    {
        var device = DeviceWithOutputs(OneDac);
        object? sender = null;
        var thread = 0;
        var lockWasFree = false;
        device.ChannelsPopulated += (from, _) =>
        {
            sender = from;
            thread = Environment.CurrentManagedThreadId;
            var other = Contender(device, "snapshot");
            other.Start();
            lockWasFree = other.Finishes();
        };

        Take(device, path, Analog(device, 1));

        Assert.Same(device, sender);
        Assert.Equal(Environment.CurrentManagedThreadId, thread);
        Assert.True(lockWasFree, "A handler ran while the channels lock was held.");
    }

    [Fact]
    public void ChannelsPopulated_CarriesTheChannelsOfThatStatus_NotTheListAsItIsLater()
    {
        var device = DeviceWithOutputs(OneDac);
        ChannelsPopulatedEventArgs? first = null;
        device.ChannelsPopulated += (_, args) => first ??= args;

        device.PopulateChannelsFromStatus(Status(analogCount: 2));
        device.PopulateChannelsFromStatus(Status(analogCount: 1));

        Assert.Equal(3, first!.Channels.Count);
    }

    [Fact]
    public void ChannelsPopulated_AHandlerSeesTheClockOfThatStatus()
    {
        var device = DeviceWithOutputs(OneDac);
        uint seen = 0;
        device.ChannelsPopulated += (_, _) => seen = device.TimestampFrequencyHz;
        var status = Status();
        status.TimestampFreq = 50_000_000;

        device.PopulateChannelsFromStatus(status);

        Assert.Equal(50_000_000u, seen);
    }

    /// <summary>
    /// A handler can start another initialization. The status that raised the event answers the
    /// one that was waiting when it arrived.
    /// </summary>
    [Fact]
    public async Task AWaitThatEndsWhileAHandlerRuns_IsStillToldAboutItsChannels()
    {
        using var device = new DaqifiDeviceInitializeTests.TestableDaqifiDevice("TestDevice");
        var waits = typeof(DaqifiDevice)
            .GetField("_initializationWaits", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(device);
        var field = typeof(InitializationWaits)
            .GetField("_channelPopulationWait", BindingFlags.Instance | BindingFlags.NonPublic)!;
        device.ChannelsPopulated += (_, _) =>
        {
            Assert.NotNull(field.GetValue(waits));
            field.SetValue(waits, null);
        };
        device.Connect();

        await device.InitializeAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, device.DeviceInfoRequestCount);
    }

    #endregion

    #region The status path

    /// <summary>
    /// The document decides whether the analog outputs are kept, and it is read as part of the
    /// change it decides about.
    /// </summary>
    [Fact]
    public void ADocumentDroppedWhileAStatusIsBeingApplied_TakesItsOutputsWithIt()
    {
        var device = DeviceWithOutputs(OneDac);
        device.SyncAnalogOutputChannelsFromCapabilities();
        Assert.Single(device.Channels, c => c.Type == ChannelType.AnalogOutput);
        device.UpdateMetadata(metadata => metadata.WithStatus(new DaqifiOutMessage { DevicePn = "Nq3" }));
        OnEnablementChanged(Analog(device, 0), () =>
            device.UpdateMetadata(metadata => metadata.WithStatus(new DaqifiOutMessage { DevicePn = "Nq1" })));

        device.PopulateChannelsFromStatus(Status(enabledMask: 0b01));

        Assert.Null(device.Metadata.CapabilityDocument);
        Assert.DoesNotContain(device.Channels, c => c.Type == ChannelType.AnalogOutput);
    }

    [Fact]
    public void AStatusWithAsManyChannelsOfOtherKinds_ReplacesTheList()
    {
        var device = DeviceWithOutputs(OneDac);
        var before = device.ChannelStateVersion;

        device.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 1, AnalogInRes = 65535, DigitalPortNum = 2 });

        Assert.Equal(
            new[] { ChannelType.Analog, ChannelType.Digital, ChannelType.Digital },
            device.Channels.Select(c => c.Type));
        Assert.NotEqual(before, device.ChannelStateVersion);
    }

    [Fact]
    public void AStatusMessage_GoesThroughTheOverridableMethod()
    {
        var device = new ProbeDevice { IgnoresChannelsInStatus = true };

        device.ReceiveStatus(Status());

        Assert.Empty(device.Channels);
    }

    #endregion

    #region The live view

    [Fact]
    public void Channels_IsALiveView_AndTheSnapshotIsNot()
    {
        var device = DeviceWithOutputs(OneDac);
        var view = device.Channels;
        var snapshot = device.GetChannelsSnapshot();

        device.PopulateChannelsFromStatus(Status(analogCount: 1));

        Assert.Equal(2, view.Count);
        Assert.Equal(3, snapshot.Count);
        Assert.Throws<NotSupportedException>(() => ((IList<IChannel>)view).Clear());
    }

    [Fact]
    public void Channels_DoesNotWaitForTheLock()
    {
        var device = DeviceWithOutputs(OneDac);
        var reader = new OtherThread(() => _ = device.Channels.Count);
        var finished = false;

        ((IDeviceOperationHost)device).WithChannelsLock(() =>
        {
            reader.Start();
            finished = reader.Finishes();
        });

        Assert.True(finished, "Reading Channels waited for the channels lock.");
    }

    #endregion

    #region The version

    [Fact]
    public void OutputsAppearing_MoveTheVersion_AndTheSameOutputsAgainDoNot()
    {
        var device = DeviceWithOutputs(OneDac);
        var before = device.ChannelStateVersion;

        device.SyncAnalogOutputChannelsFromCapabilities();
        var afterFirst = device.ChannelStateVersion;
        device.SyncAnalogOutputChannelsFromCapabilities();

        Assert.NotEqual(before, afterFirst);
        Assert.Equal(afterFirst, device.ChannelStateVersion);
    }

    #endregion

    #region Outputs from the capability document

    [Fact]
    public void Sync_PutsTheOutputsAfterTheInputs_InTheOrderOfTheDocument()
    {
        var device = DeviceWithOutputs(Dac(3), Dac(1));

        device.SyncAnalogOutputChannelsFromCapabilities();

        Assert.Equal(
            new[] { (ChannelType.Analog, 0), (ChannelType.Analog, 1), (ChannelType.Digital, 0), (ChannelType.AnalogOutput, 3), (ChannelType.AnalogOutput, 1) },
            device.Channels.Select(c => (c.Type, c.ChannelNumber)));
    }

    [Fact]
    public void Sync_ADocumentThatListsNoChannels_LeavesTheOutputsAlone()
    {
        var device = DeviceWithOutputs(OneDac);
        device.SyncAnalogOutputChannelsFromCapabilities();

        SetDocument(device);

        Assert.Equal(0, device.SyncAnalogOutputChannelsFromCapabilities());
        Assert.Single(device.Channels, c => c.Type == ChannelType.AnalogOutput);
    }

    [Fact]
    public void Sync_TheSameNumberOfDifferentOutputs_ReplacesThem()
    {
        var device = DeviceWithOutputs(Dac(0));
        device.SyncAnalogOutputChannelsFromCapabilities();

        SetDocument(device, Dac(1));
        device.SyncAnalogOutputChannelsFromCapabilities();

        Assert.Equal(1, Assert.Single(device.Channels.OfType<IAnalogOutputChannel>()).ChannelNumber);
    }

    [Fact]
    public void Sync_ANewDescriptionOfTheSameOutput_UpdatesTheInstance()
    {
        var device = DeviceWithOutputs(Dac(0));
        device.SyncAnalogOutputChannelsFromCapabilities();
        var output = Assert.Single(device.Channels.OfType<IAnalogOutputChannel>());

        SetDocument(device, Dac(0, bits: 16, range: """{"min":-2,"max":2}"""));
        Assert.Equal(1, device.SyncAnalogOutputChannelsFromCapabilities());

        Assert.Same(output, Assert.Single(device.Channels.OfType<IAnalogOutputChannel>()));
        Assert.Equal((16, -2.0, 2.0), (output.ResolutionBits, output.MinimumVoltage, output.MaximumVoltage));
    }

    [Fact]
    public void Sync_AnotherOutputAppearing_KeepsTheInstanceOfTheFirst()
    {
        var device = DeviceWithOutputs(Dac(0));
        device.SyncAnalogOutputChannelsFromCapabilities();
        var first = Assert.Single(device.Channels.OfType<IAnalogOutputChannel>());

        SetDocument(device, string.Join(",", Dac(0), Dac(1)));
        Assert.Equal(2, device.SyncAnalogOutputChannelsFromCapabilities());

        Assert.Same(first, device.Channels.OfType<IAnalogOutputChannel>().First());
    }

    [Fact]
    public void Sync_NegativeAndRepeatedIds_AreSkippedWithAWarning_AndTheRestIsRead()
    {
        var logger = new CapturingLogger();
        var device = DeviceWithOutputs(string.Join(",", Dac(-1), Dac(0), Dac(0), Dac(1)), logger);

        Assert.Equal(2, device.SyncAnalogOutputChannelsFromCapabilities());

        Assert.Equal(new[] { 0, 1 }, device.Channels.OfType<IAnalogOutputChannel>().Select(c => c.ChannelNumber));
        Assert.Collection(
            logger.Warnings,
            w => Assert.Contains("'TestDevice' described an analog output with a negative id (-1)", w),
            w => Assert.Contains("'TestDevice' described analog output 0 more than once", w));
    }

    [Theory]
    [InlineData(AnalogOutputChannel.MinimumResolutionBits - 1, false)]
    [InlineData(AnalogOutputChannel.MinimumResolutionBits, true)]
    [InlineData(AnalogOutputChannel.MaximumResolutionBits, true)]
    [InlineData(AnalogOutputChannel.MaximumResolutionBits + 1, false)]
    public void Sync_TakesAPlausibleResolution_AndWarnsAboutAnyOther(int bits, bool taken)
    {
        var logger = new CapturingLogger();
        var device = DeviceWithOutputs(Dac(0, bits), logger);

        device.SyncAnalogOutputChannelsFromCapabilities();

        var output = Assert.Single(device.Channels.OfType<IAnalogOutputChannel>());
        Assert.Equal(taken ? bits : AnalogOutputChannel.DefaultResolutionBits, output.ResolutionBits);
        Assert.Equal(taken ? 0 : 1, logger.Warnings.Count(w => w.Contains($"implausible DAC resolution ({bits} bits)")));
    }

    [Theory]
    [InlineData("""{"min":-50,"max":50}""", true)]
    [InlineData("""{"min":-51,"max":5}""", false)]
    [InlineData("""{"min":0,"max":51}""", false)]
    [InlineData("""{"min":5,"max":0}""", false)]
    [InlineData("""{"min":5,"max":5}""", false)]
    [InlineData("""{"min":1}""", false)]
    [InlineData("""{"max":3}""", false)]
    public void Sync_TakesAUsableRange_AndWarnsAboutAnyOther(string range, bool taken)
    {
        var logger = new CapturingLogger();
        var device = DeviceWithOutputs(Dac(0, range: range), logger);

        device.SyncAnalogOutputChannelsFromCapabilities();

        var output = Assert.Single(device.Channels.OfType<IAnalogOutputChannel>());
        Assert.Equal(!taken, output.RangeIsAssumed);
        Assert.Equal(taken ? -50 : AnalogOutputChannel.DefaultMinimumVoltage, output.MinimumVoltage);
        Assert.Equal(taken ? 50 : AnalogOutputChannel.DefaultMaximumVoltage, output.MaximumVoltage);
        Assert.Equal(taken ? 0 : 1, logger.Warnings.Count(w => w.Contains("unusable output range")));
    }

    [Fact]
    public void Sync_ADocumentThatStatesNoRange_IsNotWarnedAbout()
    {
        var logger = new CapturingLogger();
        var device = DeviceWithOutputs("""{"id":0,"kind":"analog-output","resolution_bits":12,"extensions":{}}""", logger);

        device.SyncAnalogOutputChannelsFromCapabilities();

        Assert.True(Assert.Single(device.Channels.OfType<IAnalogOutputChannel>()).RangeIsAssumed);
        Assert.Empty(logger.Warnings);
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Starts <paramref name="other"/> and checks that it blocks. It ends in one of two states, so
    /// neither outcome depends on how fast the machine is.
    /// </summary>
    private static void AssertWaits(OtherThread other)
    {
        other.Start();
        WaitUntil.That(() => other.HasFinished || other.IsWaiting, "the other path neither finished nor waited", Hang);
        Assert.False(other.HasFinished, "The other path did not wait for the channels lock.");
    }

    /// <summary>A thread that takes <paramref name="path"/>, not started yet.</summary>
    private static OtherThread Contender(ProbeDevice device, string path)
    {
        // Resolved here, so the thread has nothing to wait for but the lock under test.
        var channel = Analog(device, 1);
        return new OtherThread(() => Take(device, path, channel));
    }

    private static void Take(ProbeDevice device, string path, IChannel channel)
    {
        switch (path)
        {
            case "snapshot":
                device.GetChannelsSnapshot();
                break;
            case "status":
                device.PopulateChannelsFromStatus(Status());
                break;
            case "outputs":
                device.SyncAnalogOutputChannelsFromCapabilities();
                break;
            case "command":
                device.EnableChannel(channel);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(path));
        }
    }

    private static void OnEnablementChanged(IChannel channel, Action handler) =>
        ((IChannelEnablementNotifier)channel).EnablementChanged += handler;

    private static IChannel Analog(DaqifiDevice device, int number) =>
        device.GetChannelsSnapshot().Single(c => c.Type == ChannelType.Analog && c.ChannelNumber == number);

    private static string Dac(int id, int bits = 12, string range = """{"min":0,"max":10}""") =>
        $$$"""{"id":{{{id}}},"kind":"analog-output","resolution_bits":{{{bits}}},"ranges":[{{{range}}}],"extensions":{}}""";

    private static DaqifiOutMessage Status(int analogCount = 2, byte enabledMask = 0) => new()
    {
        AnalogInPortNum = (uint)analogCount,
        AnalogInRes = 65535,
        DigitalPortNum = 1,
        AnalogInPortEnabled = Google.Protobuf.ByteString.CopyFrom(enabledMask),
    };

    /// <summary>Two analog inputs, one digital, and a document describing the given outputs.</summary>
    private static ProbeDevice DeviceWithOutputs(params string[] outputs) =>
        DeviceWithOutputs(string.Join(",", outputs), logger: null);

    private static ProbeDevice DeviceWithOutputs(string outputs, ILogger? logger)
    {
        var device = new ProbeDevice(logger);
        device.Connect();
        device.PopulateChannelsFromStatus(Status());
        SetDocument(device, outputs);
        return device;
    }

    private static void SetDocument(ProbeDevice device, string outputs = "")
    {
        Assert.True(CapabilityDocumentParser.TryParse(
            $$"""{"schema_version":2,"channels":[{{outputs}}]}""", out var document));
        device.UpdateMetadata(metadata => metadata.WithCapabilityDocument(document!));
    }

    private sealed class OtherThread
    {
        private readonly Thread _thread;
        private Exception? _error;

        public OtherThread(Action action) =>
            _thread = new Thread(() => _error = Record.Exception(action)) { IsBackground = true };

        public bool IsWaiting => (_thread.ThreadState & ThreadState.WaitSleepJoin) != 0;

        public bool HasFinished => _thread.Join(0);

        public void Start() => _thread.Start();

        /// <summary>Whether it finished in time. Fails the test if what it ran threw.</summary>
        public bool Finishes()
        {
            var finished = _thread.Join(Hang);
            Assert.Null(_error);
            return finished;
        }
    }

    private sealed class ProbeDevice(ILogger? logger = null) : DaqifiStreamingDevice("TestDevice", logger)
    {
        public bool IgnoresChannelsInStatus { get; init; }

        public void ReceiveStatus(DaqifiOutMessage message) => OnStatusMessageReceived(message);

        public override void PopulateChannelsFromStatus(DaqifiOutMessage message)
        {
            if (!IgnoresChannelsInStatus)
            {
                base.PopulateChannelsFromStatus(message);
            }
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public Action? OnFirstWarning { get; set; }

        /// <summary>What the callback threw; a logger's own exception is swallowed by Core.</summary>
        public Exception? CallbackError { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
            {
                return;
            }

            Warnings.Enqueue(formatter(state, exception));
            var callback = OnFirstWarning;
            OnFirstWarning = null;
            CallbackError ??= callback is null ? null : Record.Exception(callback);
        }
    }

    #endregion
}
