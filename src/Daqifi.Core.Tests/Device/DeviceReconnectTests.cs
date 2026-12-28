using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Google.Protobuf;
using Daqifi.Core.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using System.Diagnostics;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Issue #379: after a mid-stream drop, a device with reconnect enabled has to rebuild the whole
/// session by itself — transport, initialization, channel configuration, and the stream — with no
/// consumer code involved. With reconnect left at its default it must do exactly what it has always
/// done: report <see cref="DeviceState.Lost"/> and stop.
/// </summary>
/// <remarks>
/// Driven by a scripted transport that can be dropped on command and told to refuse the next N
/// reconnects, so the loop's success, retry, give-up and cancellation paths are all reachable
/// without hardware. The one test that goes the long way round — real read failures escalated by
/// the production <see cref="TransportConnectionWatchdog"/> — is
/// <see cref="AMidStreamReadFailure_DrivesTheWholeLoopEndToEnd"/>.
/// </remarks>
public class DeviceReconnectTests
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Safety valve on the gates that park a scripted connect or initialization mid-flight. A test
    /// that is going to pass releases its gate within milliseconds, so this only ever fires on a
    /// test that has already failed — which is exactly why it has to stay well under
    /// <see cref="EventTimeout"/>. A gate outliving the assertion that gave up on it leaves a
    /// background thread parked inside the transport long after the test finished, where it can
    /// interleave with whatever runs next.
    /// </summary>
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a connect stays wedged when the test's subject is a caller that stops waiting for it.
    /// Far above the wait under test, so that a slow machine cannot use it up, and below the device's
    /// default 30 s, so that a wait which ignores its own limit is caught.
    /// </summary>
    private static readonly TimeSpan WedgedConnectLimit = TimeSpan.FromSeconds(20);

    /// <summary>A policy that reconnects promptly, so tests do not spend their time waiting.</summary>
    private static ReconnectOptions FastPolicy(int maxAttempts = 4) => new()
    {
        Enabled = true,
        MaximumAttempts = maxAttempts,
        InitialDelay = TimeSpan.FromMilliseconds(10),
        MaximumDelay = TimeSpan.FromMilliseconds(60),
        BackoffMultiplier = 2.0
    };

    #region Default behaviour is unchanged

    [Fact]
    public void WithReconnectAtItsDefault_ADropStopsAtLost()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Default Device", transport);

        ConnectAndInitialize(device);

        // Subscribed after the connect, so the recorded transitions are only what the drop caused.
        var statuses = new List<DeviceState>();
        device.StateChanged += (_, e) =>
        {
            lock (statuses)
            {
                statuses.Add(e.CurrentState);
            }
        };

        var reconnectEvents = 0;
        device.ReconnectAttempt += (_, _) => Interlocked.Increment(ref reconnectEvents);
        device.Reconnected += (_, _) => Interlocked.Increment(ref reconnectEvents);
        device.ReconnectFailed += (_, _) => Interlocked.Increment(ref reconnectEvents);

        var connectsBeforeDrop = transport.ConnectCount;

        transport.SimulateDrop();

        // SimulateDrop has raised Lost by the time it returns, so waiting for Lost would observe
        // nothing. The claim is that nothing follows it, and a policy that is off produces no
        // event to wait for — so watch, over the window this test has always used, for any
        // reconnect that would have started by now.
        WaitUntil.HoldsFor(
            () => device.State == DeviceState.Lost
                && !device.IsReconnecting
                && Volatile.Read(ref reconnectEvents) == 0
                && transport.ConnectCount == connectsBeforeDrop,
            "a drop with reconnect at its default did more than stop at Lost",
            TimeSpan.FromMilliseconds(500));

        Assert.Equal(DeviceState.Lost, device.State);
        Assert.False(device.IsReconnecting);
        Assert.Equal(0, Volatile.Read(ref reconnectEvents));
        Assert.Equal(connectsBeforeDrop, transport.ConnectCount);
        Assert.Equal(1, device.InitializeCount);

        lock (statuses)
        {
            // Exactly one transition, to Lost. No Retrying, no Failed, nothing else.
            Assert.Equal(new[] { DeviceState.Lost }, statuses);
        }
    }

    [Fact]
    public void ReconnectIsOffOnAFreshDevice()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Fresh Device", transport);

        Assert.False(device.ReconnectOptions.Enabled);
        Assert.False(device.IsReconnecting);
    }

    #endregion

    #region The session comes back

    [Fact]
    public async Task AfterADrop_TheSessionIsRebuiltWithNoConsumerInvolvement()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Resuming Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var analog1 = device.Channels.Single(c => c.Type == ChannelType.Analog && c.ChannelNumber == 1);
        var analog3 = device.Channels.Single(c => c.Type == ChannelType.Analog && c.ChannelNumber == 3);
        var digital0 = device.Channels.Single(c => c.Type == ChannelType.Digital && c.ChannelNumber == 0);
        device.EnableChannels(new[] { analog1, analog3, digital0 });

        device.SampleRateHz = 250;
        device.StartStreaming();

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();

        var result = await reconnected;

        // The device is connected, re-initialized and streaming again — nobody was asked to help.
        Assert.Equal(DeviceState.Connected, device.State);
        Assert.True(device.IsConnected);
        Assert.Equal(2, device.InitializeCount);
        Assert.True(device.IsStreaming);
        Assert.True(result.StreamingResumed);
        Assert.Equal(1, result.AttemptNumber);
        Assert.True(result.Outage > TimeSpan.Zero);
        Assert.False(device.IsReconnecting);

        // The channel configuration was replayed onto the reconnected device. It has to have been
        // sent, not merely remembered: the scripted device reports every analog channel disabled
        // when it comes back, exactly as a rebooted one does.
        var sent = device.SentCommands;
        var expectedMask = (1u << 1) | (1u << 3);
        Assert.Contains($"ENAble:VOLTage:DC {expectedMask}", sent);
        Assert.Contains("DIO:PORt:ENAble 1", sent);

        // ...and the stream restarted at the frequency it was running at before the drop.
        Assert.Contains("SYSTem:StartStreamData 250", sent);

        Assert.True(device.Channels.Single(c => c.Type == ChannelType.Analog && c.ChannelNumber == 1).IsEnabled);
        Assert.True(device.Channels.Single(c => c.Type == ChannelType.Analog && c.ChannelNumber == 3).IsEnabled);
        Assert.False(device.Channels.Single(c => c.Type == ChannelType.Analog && c.ChannelNumber == 0).IsEnabled);
        Assert.True(device.Channels.Single(c => c.Type == ChannelType.Digital && c.ChannelNumber == 0).IsEnabled);
    }

    [Fact]
    public async Task ASessionDrivenEntirelyByRawCommands_IsStillRestored()
    {
        // The shape the example CLI actually uses, and the one that failed on a real cable pull:
        // channels enabled and streaming started with Send(...) rather than EnableChannels() and
        // StartStreaming(). Core had no idea a session existed, so a recovered link reported
        // StreamingResumed:false — having just stopped, during re-initialization, the stream that
        // was still running. Every other test here drives the device through its typed API, which
        // is why the whole suite stayed green while the bench failed.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Raw Driven Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        device.Send(ScpiMessageProducer.EnableAdcChannels(1));
        device.Send(ScpiMessageProducer.StartStreaming(250));

        // Core's view tracks the commands regardless of which API sent them.
        Assert.True(device.IsStreaming);
        Assert.Equal(250, device.SampleRateHz);
        Assert.True(device.Channels.Single(c => c.Type == ChannelType.Analog && c.ChannelNumber == 0).IsEnabled);

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();
        var result = await reconnected;

        Assert.True(result.StreamingResumed);
        Assert.True(device.IsStreaming);

        var sent = device.SentCommands;
        Assert.Contains("ENAble:VOLTage:DC 1", sent);
        Assert.Contains("SYSTem:StartStreamData 250", sent);
    }

    [Fact]
    public async Task AStreamResumesAtItsOwnRate_WhenTheDeviceComesBackStoringAnotherOne()
    {
        // #960: on firmware 3.9.0+ initialization adopts the rate the device has stored. A device
        // that another client restarted at 1000 Hz while this session was away comes back storing
        // that, and adopting it on the reconnect would resume a 250 Hz session at 1000 Hz. A rate
        // somebody chose here stands.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Power-cycled Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var analog0 = device.Channels.Single(c => c.Type == ChannelType.Analog && c.ChannelNumber == 0);
        device.EnableChannels(new[] { analog0 });
        device.SampleRateHz = 250;
        device.StartStreaming();

        device.StoredRateReportedOnInitialize = 1000;
        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();
        var result = await reconnected;

        Assert.True(result.StreamingResumed);
        Assert.Equal(250, device.SampleRateHz);
        Assert.Contains("SYSTem:StartStreamData 250", device.SentCommands);
        Assert.DoesNotContain("SYSTem:StartStreamData 1000", device.SentCommands);
    }

    [Fact]
    public async Task ARawStartedStreamResumesAtItsOwnRate_WhenTheDeviceComesBackStoringAnotherOne()
    {
        // The same, for a session the caller drove with raw commands (#379): the rate it started
        // at is just as much a choice as one set through the property.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Raw Power-cycled Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        device.Send(ScpiMessageProducer.EnableAdcChannels(1));
        device.Send(ScpiMessageProducer.StartStreaming(250));

        device.StoredRateReportedOnInitialize = 1000;
        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();
        var result = await reconnected;

        Assert.True(result.StreamingResumed);
        Assert.Equal(250, device.SampleRateHz);
        Assert.Contains("SYSTem:StartStreamData 250", device.SentCommands);
    }

    [Fact]
    public async Task AStreamResumesAtItsOwnRate_WhenAPowerCycledDeviceComesBackOnItsBootPlaceholder()
    {
        // A device power-cycled while away stores its 1 Hz placeholder, and its document says no
        // rate has been configured. Resuming at that would turn a 250 Hz session into a 1 Hz one.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Power-cycled Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var analog0 = device.Channels.Single(c => c.Type == ChannelType.Analog && c.ChannelNumber == 0);
        device.EnableChannels(new[] { analog0 });
        device.SampleRateHz = 250;
        device.StartStreaming();

        device.StoredRateReportedOnInitialize = 1;
        device.StoredRateConfiguredOnInitialize = false;
        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();
        var result = await reconnected;

        Assert.True(result.StreamingResumed);
        Assert.Equal(250, device.SampleRateHz);
        Assert.Contains("SYSTem:StartStreamData 250", device.SentCommands);
    }

    [Fact]
    public void BeforeAnyRateIsChosen_InitializationAdoptsTheDevicesStoredRate()
    {
        // The other half of the rule: with nothing chosen, the device's rate is the truth.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Pre-configured Device", transport)
        {
            StoredRateReportedOnInitialize = 500
        };

        ConnectAndInitialize(device);

        Assert.Equal(500, device.SampleRateHz);
    }

    [Fact]
    public void ARawStartedStream_ReAnchorsTimestampsInsteadOfContinuingTheLastSession()
    {
        // The silent-wrong-data one. Timestamp reconstruction advances a per-session anchor by the
        // device-tick delta between frames, so a session that reuses the previous anchor stamps its
        // samples with times that never happened. StartStreaming() resets it; a raw start used to
        // skip that entirely.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Re-anchoring Device", transport);

        ConnectAndInitialize(device);

        var channel = (IAnalogChannel)device.Channels.First(c => c.Type == ChannelType.Analog);
        var samples = new List<IDataSample>();
        channel.SampleReceived += (_, e) =>
        {
            lock (samples)
            {
                samples.Add(e.Sample);
            }
        };

        device.EnableChannel(channel);

        // A first session, ending with the device clock near zero.
        device.StartStreaming();
        device.InvokeStreamMessage(AnalogFrame(1_000, 1.0f));
        device.StopStreaming();

        // A second session started by raw command, with the device clock far ahead — a device that
        // has been running a while, or has rebooted its counter. Continuing the old anchor would
        // push the timestamp roughly a minute into the future at the 50 MHz default tick rate.
        device.Send(ScpiMessageProducer.StartStreaming(100));
        device.InvokeStreamMessage(AnalogFrame(3_000_000_000, 2.0f));

        lock (samples)
        {
            Assert.Equal(2, samples.Count);
            var elapsed = samples[1].Timestamp - samples[0].Timestamp;
            Assert.True(
                elapsed < TimeSpan.FromSeconds(10),
                $"the second session's first sample landed {elapsed.TotalSeconds:0.#}s after the first "
                + "session's, so it was anchored to the previous session rather than to now");
        }
    }

    [Fact]
    public void ARawStartedStream_StartsWithAFreshGapDetector()
    {
        // The gap detector compares device-clock deltas between consecutive frames. Carried across
        // a session boundary it reports the boundary itself as a huge dropped-sample gap.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Fresh Gap Device", transport);

        ConnectAndInitialize(device);
        device.EnableChannel(device.Channels.First(c => c.Type == ChannelType.Analog));

        var gaps = 0;
        device.GapDetected += (_, _) => Interlocked.Increment(ref gaps);

        device.StartStreaming();
        device.InvokeStreamMessage(AnalogFrame(1_000, 1.0f));
        device.InvokeStreamMessage(AnalogFrame(501_000, 1.0f));
        device.StopStreaming();

        var gapsBefore = Volatile.Read(ref gaps);

        device.Send(ScpiMessageProducer.StartStreaming(100));
        device.InvokeStreamMessage(AnalogFrame(3_000_000_000, 2.0f));

        Assert.Equal(gapsBefore, Volatile.Read(ref gaps));
    }

    [Fact]
    public void ARawStartedStream_StartsItsDecodeFailureCountAtZero()
    {
        // DecodeFailureCount is documented as describing the current session, and StartStreaming
        // resets it. A raw start that inherited the previous session's tally would make a healthy
        // stream look broken.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Fresh Count Device", transport);

        ConnectAndInitialize(device);

        var channel = (IAnalogChannel)device.Channels.First(c => c.Type == ChannelType.Analog);
        channel.SampleReceived += (_, _) => throw new InvalidOperationException("decode consumer is broken");
        device.EnableChannel(channel);

        device.StartStreaming();
        device.InvokeStreamMessage(AnalogFrame(1_000, 1.0f));
        device.InvokeStreamMessage(AnalogFrame(2_000, 1.0f));
        Assert.Equal(2, device.DecodeFailureCount);

        device.StopStreaming();
        device.Send(ScpiMessageProducer.StartStreaming(100));

        Assert.Equal(0, device.DecodeFailureCount);
    }

    [Fact]
    public void ARawStartWhileAlreadyStreaming_RecordsTheRateWithoutRestartingTheSession()
    {
        // The typed API cannot express a restart-in-place (StartStreaming returns early), so there
        // is no session boundary here and nothing to re-anchor — but the new rate is still real and
        // must be what a reconnect would replay.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Restarting Device", transport);

        ConnectAndInitialize(device);

        var channel = (IAnalogChannel)device.Channels.First(c => c.Type == ChannelType.Analog);
        channel.SampleReceived += (_, _) => throw new InvalidOperationException("decode consumer is broken");
        device.EnableChannel(channel);

        device.StartStreaming();
        device.InvokeStreamMessage(AnalogFrame(1_000, 1.0f));
        Assert.Equal(1, device.DecodeFailureCount);

        device.Send(ScpiMessageProducer.StartStreaming(400));

        Assert.True(device.IsStreaming);
        Assert.Equal(400, device.SampleRateHz);

        // Not a new session: the running tally is left alone.
        Assert.Equal(1, device.DecodeFailureCount);
    }

    [Fact]
    public async Task TrackingARate_NeverThrowsOutOfSend_WhileCapabilitiesChangeUnderneath()
    {
        // MaximumSampleRateHz is a mutable public property, and a status message can update it at any
        // moment on the consumer thread. Validating a rate against one read and then assigning it
        // through the public setter — which reads it again and throws on a value it dislikes —
        // leaves a window where tracking turns a command that has ALREADY reached the device into
        // an exception at the caller's Send(). This drives that window directly.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Shifting Ceiling Device", transport);

        ConnectAndInitialize(device);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Exception? escaped = null;

        var churn = Task.Run(() =>
        {
            // Flip the ceiling between "accepts 900" and "accepts almost nothing" as fast as
            // possible, so it changes between the two reads.
            while (!stop.IsCancellationRequested)
            {
                device.UpdateMetadata(metadata => metadata with
                {
                    Capabilities = metadata.Capabilities with { MaximumSampleRateHz = 1000 }
                });
                device.UpdateMetadata(metadata => metadata with
                {
                    Capabilities = metadata.Capabilities with { MaximumSampleRateHz = 1 }
                });
            }
        });

        try
        {
            for (var i = 0; i < 20_000 && escaped == null; i++)
            {
                escaped = Record.Exception(() => device.Send(ScpiMessageProducer.StartStreaming(900)));
            }
        }
        finally
        {
            stop.Cancel();
            await churn;
        }

        Assert.Null(escaped);
    }

    [Theory]
    [InlineData("SYSTem:StartStreamData")]           // no argument at all
    [InlineData("SYSTem:StartStreamData ")]          // argument present but empty
    [InlineData("SYSTem:StartStreamData abc")]       // not a number
    [InlineData("SYSTem:StartStreamData 100 extra")] // trailing junk
    [InlineData("SYSTem:StartStreamData 0")]         // below the usable range
    [InlineData("SYSTem:StartStreamData -5")]        // negative
    [InlineData("SYSTem:StartStreamData 99999999")]  // beyond the device's sampling rate
    public void AStartStreamingCommandWithAnUnusableRate_DoesNotMarkTheDeviceStreaming(string command)
    {
        // The bench proved the happy path; a valid rate never reaches this branch. Marking the
        // device as streaming here would leave SampleRateHz holding a rate from some earlier
        // session, and a reconnect would then restore that rate — resuming at a number nobody asked
        // for, which is precisely the silent-wrong-data mode this feature exists to prevent.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Malformed Command Device", transport);

        ConnectAndInitialize(device);

        var frequencyBefore = device.SampleRateHz;

        device.Send(new ScpiMessage(command));

        Assert.False(device.IsStreaming);
        Assert.Equal(frequencyBefore, device.SampleRateHz);
    }

    [Fact]
    public void AnUnusableStartCommand_LeavesARunningSessionExactlyAsItWas()
    {
        // The firmware rejects the malformed command and keeps streaming at the rate it already
        // had, so clearing the flags would swap one inaccuracy for another.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Still Streaming Device", transport);

        ConnectAndInitialize(device);

        device.Send(ScpiMessageProducer.StartStreaming(250));
        Assert.True(device.IsStreaming);
        Assert.Equal(250, device.SampleRateHz);

        device.Send(new ScpiMessage("SYSTem:StartStreamData wat"));

        Assert.True(device.IsStreaming);
        Assert.Equal(250, device.SampleRateHz);
    }

    [Fact]
    public void AfterAnUnusableStartCommand_AGenuineStartStreamingStillWorks()
    {
        // The stale-flag trap from issue #118: StartStreaming() returns early while IsStreaming is
        // set, so a spuriously-true flag would silently swallow the caller's real request.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Recoverable Device", transport);

        ConnectAndInitialize(device);

        device.Send(new ScpiMessage("SYSTem:StartStreamData not-a-rate"));
        device.ClearSentCommands();

        device.SampleRateHz = 200;
        device.StartStreaming();

        Assert.True(device.IsStreaming);
        Assert.Contains("SYSTem:StartStreamData 200", device.SentCommands);
    }

    [Fact]
    public async Task AnUnusableStartCommand_LeavesNothingForAReconnectToResume()
    {
        // The end-to-end consequence: no session was established, so a reconnect must not invent
        // one at whatever rate happened to be left in SampleRateHz.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Nothing To Resume Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);
        device.Send(new ScpiMessage("SYSTem:StartStreamData oops"));

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();
        var result = await reconnected;

        Assert.False(result.StreamingResumed);
        Assert.False(device.IsStreaming);
        Assert.DoesNotContain(
            device.SentCommands,
            c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADeviceThatWasNotStreaming_ComesBackIdle()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Idle Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);
        device.EnableChannel(device.Channels.First(c => c.Type == ChannelType.Analog));

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();
        var result = await reconnected;

        Assert.False(result.StreamingResumed);
        Assert.False(device.IsStreaming);
        Assert.DoesNotContain(device.SentCommands, c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));

        // The channel configuration is restored regardless of whether a stream was running.
        Assert.Contains("ENAble:VOLTage:DC 1", device.SentCommands);
    }

    [Fact]
    public async Task WithResumeStreamingOff_TheChannelsComeBackButTheStreamDoesNot()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Manual Resume Device", transport);
        var policy = FastPolicy();
        policy.ResumeStreaming = false;
        device.ReconnectOptions = policy;

        ConnectAndInitialize(device);
        device.EnableChannel(device.Channels.First(c => c.Type == ChannelType.Analog));
        device.StartStreaming();

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();
        var result = await reconnected;

        Assert.False(result.StreamingResumed);
        Assert.Contains("ENAble:VOLTage:DC 1", device.SentCommands);
        Assert.DoesNotContain(device.SentCommands, c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));

        // The device is genuinely idle, and says so. Reporting a stale IsStreaming here would both
        // lie and make the caller's own StartStreaming() a silent no-op.
        Assert.False(device.IsStreaming);
        device.StartStreaming();
        Assert.True(device.IsStreaming);
        Assert.Contains(device.SentCommands, c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AfterADrop_NoOutputIsSetAgain()
    {
        // INV-RECON-2. After an outage of unknown length, Core does not know what an output must do.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Output Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);
        device.StartStreaming();
        device.ClearSentCommands();

        var digital = device.Channels.OfType<IDigitalChannel>().First();
        device.SetDioDirection(digital, ChannelDirection.Output);
        device.SetDioValue(digital, true);
        var outputCommands = device.SentCommands;
        Assert.Equal(2, outputCommands.Count);

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();
        var result = await reconnected;

        Assert.True(result.StreamingResumed);
        Assert.Empty(device.SentCommands.Intersect(outputCommands));
    }

    [Fact]
    public async Task ADeviceThatRefusesTheFirstAttempts_IsRetriedUntilItAnswers()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Slow-To-Return Device", transport);
        device.ReconnectOptions = FastPolicy(maxAttempts: 5);

        ConnectAndInitialize(device);
        device.EnableChannel(device.Channels.First(c => c.Type == ChannelType.Analog));

        var attempts = new List<ReconnectAttemptEventArgs>();
        device.ReconnectAttempt += (_, e) =>
        {
            lock (attempts)
            {
                attempts.Add(e);
            }
        };

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);

        // The device is still coming back up: the next two connects are refused.
        transport.FailNextConnects(2);
        transport.SimulateDrop();

        var result = await reconnected;

        Assert.Equal(3, result.AttemptNumber);

        lock (attempts)
        {
            Assert.Equal(3, attempts.Count);
            Assert.Equal(new[] { 1, 2, 3 }, attempts.Select(a => a.AttemptNumber));
            Assert.All(attempts, a => Assert.Equal(5, a.MaximumAttempts));

            // Backing off, not hammering: each wait is longer than the last.
            Assert.True(attempts[1].Delay > attempts[0].Delay);
            Assert.True(attempts[2].Delay > attempts[1].Delay);

            // The first attempt has nothing to report; the later ones say why the previous failed.
            Assert.Null(attempts[0].PreviousError);
            Assert.NotNull(attempts[1].PreviousError);
            Assert.NotNull(attempts[2].PreviousError);
        }
    }

    [Fact]
    public async Task AMidStreamReadFailure_DrivesTheWholeLoopEndToEnd()
    {
        // The long way round: no simulated drop, just reads that start failing. The production
        // watchdog escalates them to Lost, which is what the reconnect loop hangs off.
        using var transport = new ScriptedReconnectTransport(useWatchdog: true);
        using var device = new ScriptedStreamingDevice("Unplugged Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);
        device.EnableChannel(device.Channels.First(c => c.Type == ChannelType.Analog));
        device.StartStreaming();

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.FailReadsUntilNextConnect();

        var result = await reconnected;

        Assert.True(result.StreamingResumed);
        Assert.Equal(DeviceState.Connected, device.State);
        Assert.Contains("ENAble:VOLTage:DC 1", device.SentCommands);
        Assert.Contains(device.SentCommands, c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
    }

    #endregion

    #region Giving up

    [Fact]
    public async Task WhenEveryAttemptFails_ItGivesUpLoudly()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Gone Device", transport);
        device.ReconnectOptions = FastPolicy(maxAttempts: 3);

        ConnectAndInitialize(device);

        DeviceErrorEventArgs? deviceError = null;
        device.ErrorOccurred += (_, e) => deviceError = e;

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);

        transport.FailNextConnects(int.MaxValue);
        transport.SimulateDrop();

        var result = await failed;

        Assert.Equal(3, result.AttemptsMade);
        Assert.False(result.WasCanceled);
        Assert.NotNull(result.LastError);

        // Terminal, and impossible to miss: a distinct status plus the device error surface.
        Assert.Equal(DeviceState.Failed, device.State);
        Assert.False(device.IsConnected);

        Assert.NotNull(deviceError);
        Assert.Equal(DeviceErrorSource.Reconnect, deviceError!.Source);
        var reconnectFailure = Assert.IsType<DeviceReconnectFailedException>(deviceError.Error);
        Assert.Equal(3, reconnectFailure.AttemptsMade);
        Assert.Equal("Gone Device", reconnectFailure.DeviceName);
        Assert.NotNull(reconnectFailure.InnerException);

        // It really did stop: no further attempts after the report. The loop's running flag
        // clears right after ReconnectFailed, and the supervisor's post-loop retrigger runs
        // after that, so waiting for the flag alone can't see a loop restarted from Failed.
        // Watch over the window this test has always used.
        var connectsAtGiveUp = transport.ConnectCount;
        WaitUntil.That(
            () => !device.IsReconnecting,
            "the reconnect loop never stopped after giving up",
            EventTimeout);
        WaitUntil.HoldsFor(
            () => device.State == DeviceState.Failed
                && !device.IsReconnecting
                && transport.ConnectCount == connectsAtGiveUp,
            "a reconnect started again after the device gave up",
            TimeSpan.FromMilliseconds(300));
    }

    [Fact]
    public async Task AnInitializationThatKeepsFailing_AlsoExhaustsTheAttempts()
    {
        // The transport comes back every time; it is the device that will not initialize. The loop
        // must not treat a reachable-but-unusable device as a success.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Unresponsive Device", transport);
        device.ReconnectOptions = FastPolicy(maxAttempts: 2);

        ConnectAndInitialize(device);

        // Set after the first (successful) initialization, so only the reconnect's attempts fail.
        device.InitializeFailure = _ =>
            new TimeoutException("the device never reported its channel configuration");

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        transport.SimulateDrop();

        var result = await failed;

        Assert.Equal(2, result.AttemptsMade);
        Assert.IsType<TimeoutException>(result.LastError);
        Assert.Equal(DeviceState.Failed, device.State);

        // Nothing half-open is left behind: the transport it managed to open was closed again.
        Assert.False(transport.IsConnected);
    }

    #endregion

    #region Cancellation

    [Fact]
    public async Task CancelReconnect_StopsTheLoopAndLeavesTheDeviceLost()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Abandoned Device", transport);
        var policy = FastPolicy(maxAttempts: 20);
        policy.InitialDelay = TimeSpan.FromSeconds(30);
        policy.MaximumDelay = TimeSpan.FromSeconds(30);
        device.ReconnectOptions = policy;

        ConnectAndInitialize(device);

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);

        transport.FailNextConnects(int.MaxValue);
        transport.SimulateDrop();

        // Wait until the loop is parked in its 30 s backoff, so cancellation lands at a known point
        // rather than racing the loop's own teardown.
        WaitUntilRetrying(device);
        Assert.True(device.IsReconnecting);

        device.CancelReconnect();

        var result = await failed;

        // The 30 s backoff means cancellation, not exhaustion, is what ended this.
        Assert.True(result.WasCanceled);
        Assert.Equal(1, result.AttemptsMade);
        Assert.Equal(DeviceState.Lost, device.State);
        Assert.False(device.IsReconnecting);
        Assert.False(device.IsConnected);
    }

    [Fact]
    public async Task Disconnect_DuringAReconnect_WinsAndTheLoopStopsQuietly()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Departing Device", transport);
        var policy = FastPolicy(maxAttempts: 20);
        policy.InitialDelay = TimeSpan.FromSeconds(30);
        policy.MaximumDelay = TimeSpan.FromSeconds(30);
        device.ReconnectOptions = policy;

        ConnectAndInitialize(device);

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);

        transport.FailNextConnects(int.MaxValue);
        transport.SimulateDrop();
        WaitUntilRetrying(device);

        device.Disconnect();

        var result = await failed;
        Assert.True(result.WasCanceled);

        // The caller's teardown owns the outcome: the loop must not have overwritten it, nor
        // re-opened the transport behind it. Wait only for the loop to exit, then assert: folding
        // the post-conditions into the wait would turn a wrong final state into a fifteen-second
        // timeout instead of an assertion that names it.
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);
        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(transport.IsConnected);
        Assert.False(device.IsReconnecting);
    }

    [Fact]
    public void Disconnect_WhileAConnectAttemptIsInFlight_DoesNotLeaveTheDeviceQuietlyAlive()
    {
        // Opening a port blocks for as long as it takes, so a caller pulling the plug on the device
        // lands *inside* an attempt rather than tidily between two. The attempt still finishes and
        // brings the transport back up; if the loop merely bails out at that point, the caller is
        // left holding a device they closed that is silently open again, reporting Connected, with
        // a reader thread running on it.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Resurrected Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var connectGate = transport.BlockConnects();
        transport.ConnectEntered.Reset();

        transport.SimulateDrop();

        Assert.True(
            transport.ConnectEntered.Wait(EventTimeout),
            "the reconnect never reached the transport's connect");

        // Release the parked attempt from another thread. The caller's Disconnect now waits for an
        // in-flight connect rather than running alongside it, so releasing after it returns would
        // wait on a call that is itself waiting on the gate.
        ReleaseAfter(connectGate, TimeSpan.FromMilliseconds(100));

        // The caller shuts the device down while that connect is in flight. The attempt still
        // finishes and re-opens the transport.
        device.Disconnect();
        Assert.Equal(DeviceState.Disconnected, device.State);

        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        // The caller's decision has to survive it.
        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(device.IsConnected);
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public void ACallerDisconnect_NeverDrivesTheTransportAlongsideAnInFlightReconnect()
    {
        // Cancelling is not synchronizing. SupersedeReconnect asks the loop to stop and returns
        // immediately, but a loop already inside a blocking transport connect cannot be
        // interrupted — so without a lifecycle lock the caller's Disconnect closes the port while
        // the reconnect is still opening it, and both threads race to build a message consumer.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Contended Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var connectGate = transport.BlockConnects();
        transport.ConnectEntered.Reset();

        transport.SimulateDrop();

        Assert.True(
            transport.ConnectEntered.Wait(EventTimeout),
            "the reconnect never reached the transport's connect");

        ReleaseAfter(connectGate, TimeSpan.FromMilliseconds(100));

        device.Disconnect();

        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        Assert.False(
            transport.SawConcurrentLifecycleCalls,
            "a caller's Disconnect was inside the transport at the same time as the reconnect's connect");

        // The round-one guarantee still holds on top of the new one.
        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(device.IsConnected);
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public void AConnectThatCannotTakeTheLifecycleLock_FailsRatherThanRunningAlongside()
    {
        // The escape hatch: an earlier revision logged a warning on timeout and ran the operation
        // anyway, which is precisely the double-open it was added to prevent — two threads both
        // finding no message consumer, both starting one, two readers on one stream. Contention
        // now has to fail, not proceed.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Contended Connect Device", transport)
        {
            LifecycleLockTimeoutOverride = TimeSpan.FromMilliseconds(200)
        };
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var connectGate = transport.BlockConnects();
        transport.ConnectEntered.Reset();

        transport.SimulateDrop();
        Assert.True(
            transport.ConnectEntered.Wait(EventTimeout),
            "the reconnect never reached the transport's connect");

        // The reconnect is parked inside the transport holding the lifecycle lock, so a caller
        // connect cannot have it. It must give up rather than open a second connection alongside.
        var thrown = Assert.Throws<TimeoutException>(() => device.Connect());
        Assert.Contains("Nothing was opened", thrown.Message, StringComparison.OrdinalIgnoreCase);

        Assert.False(
            transport.SawConcurrentLifecycleCalls,
            "a caller's Connect ran inside the transport alongside the reconnect's connect");

        connectGate.Set();
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);
    }

    [Fact]
    public void ADisconnectThatCannotTakeTheLifecycleLock_WaitsRatherThanFailing()
    {
        // The other half of the policy. Teardown is the resource-release path and Dispose depends
        // on it, so contention must not turn it into an exception — it waits instead, and the
        // short connect-side timeout must not leak into it.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Patient Teardown Device", transport)
        {
            LifecycleLockTimeoutOverride = TimeSpan.FromMilliseconds(200)
        };
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var connectGate = transport.BlockConnects();
        transport.ConnectEntered.Reset();

        transport.SimulateDrop();
        Assert.True(
            transport.ConnectEntered.Wait(EventTimeout),
            "the reconnect never reached the transport's connect");

        // Held well past the connect-side timeout, so a shared budget would have expired.
        ReleaseAfter(connectGate, TimeSpan.FromMilliseconds(600));

        device.Disconnect();

        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(transport.SawConcurrentLifecycleCalls);

        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public void ADisconnectBehindAWedgedConnect_GivesUpRatherThanHangingForever()
    {
        // SerialPort.Open is synchronous and uncancellable, and this repo already knows it can
        // wedge — SerialDeviceFinder carries a process-wide port quarantine built for exactly that.
        // So a holder is NOT guaranteed to be bounded, and a teardown that waits on one without a
        // bound inherits the hang, turning Dispose into a permanent block.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Wedged Device", transport)
        {
            LifecycleLockTimeoutOverride = TimeSpan.FromMilliseconds(200),
            TeardownLockTimeoutOverride = TimeSpan.FromMilliseconds(300)
        };
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        // Held until this test has asserted: the connect is wedged, exactly as a hung port would be.
        var connectGate = transport.BlockConnects(WedgedConnectLimit);
        transport.ConnectEntered.Reset();

        transport.SimulateDrop();
        Assert.True(
            transport.ConnectEntered.Wait(EventTimeout),
            "the reconnect never reached the transport's connect");

        device.Disconnect();

        // It gave up on the stuck holder instead of waiting for a return that may never come. The
        // connect still being stuck is the proof; how long the wait took depends on the machine.
        Assert.True(
            transport.IsInsideALifecycleCall,
            "Disconnect only returned once the wedged connect had; it should have abandoned the wait");

        // The caller's intent is still recorded, even though the transport could not be touched.
        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(device.IsConnected);

        // And it did not race the wedged connect to get there.
        Assert.False(transport.SawConcurrentLifecycleCalls);

        connectGate.Set();
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);
    }

    [Fact]
    public async Task ACallerConnectOutlivingAnAbandonedTeardown_DoesNotBringTheDeviceBackToLife()
    {
        // Reconnect is deliberately left OFF here: the lifecycle lock and its abandon path apply to
        // every device, so this failure needs no reconnect loop at all. A caller's connect wedges
        // holding the lock, the caller's own Disconnect abandons its wait and returns reporting
        // Disconnected, and then the wedged connect finishes — setting Connected and starting a
        // reader behind a caller who was already told the device was down. AbandonIfSuperseded does
        // not help here: it belongs to the reconnect loop and never runs on a caller's connect.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Overruled Device", transport)
        {
            TeardownLockTimeoutOverride = TimeSpan.FromMilliseconds(300)
        };

        var connectGate = transport.BlockConnects();
        transport.ConnectEntered.Reset();

        var connecting = Task.Run(() => device.Connect());

        Assert.True(
            transport.ConnectEntered.Wait(EventTimeout),
            "the caller's connect never reached the transport");

        // Released well after the teardown gives up, so Disconnect abandons and returns first.
        ReleaseAfter(connectGate, TimeSpan.FromMilliseconds(800));

        device.Disconnect();
        Assert.Equal(DeviceState.Disconnected, device.State);

        await connecting;

        // The caller asked for teardown; it has to stand whoever was holding the lock.
        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(device.IsConnected);
        Assert.False(transport.IsConnected);

        // And it was put back down sequentially, never raced.
        Assert.False(transport.SawConcurrentLifecycleCalls);
    }

    [Fact]
    public async Task ACancelledDisconnectAsync_StillTearsTheConnectionDown()
    {
        // A defect that exists only in the merged result. #341 defines the token for
        // DisconnectAsync as shortening the wait for an in-flight command exchange — the disconnect
        // itself always completes and never throws. #379's lifecycle lock added a second wait that
        // the token was then handed to, and a cancelled token there was treated as "abandon
        // teardown". SemaphoreSlim throws for an already-cancelled token even when it is free, so
        // this hit EVERY cancelled disconnect, not just a contended one: the device reported
        // Disconnected with the transport still open and the message pumps still running.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Cancelled Teardown Device", transport);

        ConnectAndInitialize(device);
        Assert.True(transport.IsConnected);

        using var alreadyCancelled = new CancellationTokenSource();
        await alreadyCancelled.CancelAsync();

        // #341's contract: this must not throw, however cancelled the token is.
        await device.DisconnectAsync(alreadyCancelled.Token);

        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(device.IsConnected);

        // The wire-level evidence: teardown really ran rather than being skipped.
        Assert.False(transport.IsConnected);

        // And the pumps really stopped — a device whose producer was left running would still
        // accept a send instead of refusing it.
        Assert.Throws<DeviceNotConnectedException>(
            () => device.Send(ScpiMessageProducer.StopStreaming));
    }

    [Fact]
    public async Task ACancelledDisconnectAsync_StillWaitsOutAConnectInFlight()
    {
        // The token must not shortcut the lifecycle wait either: tearing down alongside a connect
        // is the corruption the lock exists to prevent, so a cancelled teardown still waits for the
        // holder — bounded by TeardownLockTimeout, which is what covers a genuinely wedged one.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Cancelled Contended Device", transport);

        ConnectAndInitialize(device);

        var connectGate = transport.BlockConnects();
        transport.ConnectEntered.Reset();

        var connecting = Task.Run(() => device.Connect());
        Assert.True(
            transport.ConnectEntered.Wait(EventTimeout),
            "the connect never reached the transport");

        ReleaseAfter(connectGate, TimeSpan.FromMilliseconds(200));

        using var alreadyCancelled = new CancellationTokenSource();
        await alreadyCancelled.CancelAsync();

        await device.DisconnectAsync(alreadyCancelled.Token);
        await connecting;

        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(transport.IsConnected);
        Assert.False(transport.SawConcurrentLifecycleCalls);
    }

    [Fact]
    public void ANormalConnectDisconnectCycle_ReportsNoLifecycleContention()
    {
        // The uncontended path is unchanged by the lock: nothing waits, nothing overlaps.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Ordinary Device", transport);

        ConnectAndInitialize(device);
        device.Disconnect();

        Assert.False(transport.SawConcurrentLifecycleCalls);
        Assert.Equal(DeviceState.Disconnected, device.State);
    }

    [Fact]
    public async Task Disconnect_WhileInitializationIsInFlight_IsNotReportedAsASuccessfulReconnect()
    {
        // The same race one step later: the transport came back and initialization was most of the
        // way through when the caller disconnected. Announcing a recovered session at that point
        // would hand them a device they had just closed.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedBaseDevice("Late Abandoned Device", transport);
        device.ReconnectOptions = FastPolicy();

        device.Connect();
        await device.InitializeAsync();

        var initGate = new ManualResetEventSlim(false);
        device.InitializeEntered.Reset();
        device.InitializeGate = initGate;

        var reconnectedCount = 0;
        device.Reconnected += (_, _) => Interlocked.Increment(ref reconnectedCount);

        transport.SimulateDrop();

        Assert.True(
            device.InitializeEntered.Wait(EventTimeout),
            "the reconnect never reached initialization");

        device.Disconnect();
        initGate.Set();

        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        Assert.Equal(0, Volatile.Read(ref reconnectedCount));
        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(device.IsConnected);
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public void DisposingDuringAReconnect_UnwindsTheLoopAndLeavesTheDeviceDisposed()
    {
        using var transport = new ScriptedReconnectTransport();
        var device = new ScriptedStreamingDevice("Disposed Device", transport);
        device.ReconnectOptions = FastPolicy(maxAttempts: 20);

        ConnectAndInitialize(device);

        transport.FailNextConnects(int.MaxValue);
        transport.SimulateDrop();
        WaitUntilRetrying(device);

        device.Dispose();

        // Dispose calls Disconnect, which supersedes the loop and returns without waiting for
        // it. The loop still has to unwind, and must not overwrite the teardown on its way out:
        // the same post-conditions as a caller Disconnect during retry.
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);
        Assert.Equal(DeviceState.Disposed, device.State);
        Assert.False(transport.IsConnected);
    }

    #endregion

    #region Robustness

    [Fact]
    public async Task AThrowingReconnectSubscriber_DoesNotStopTheLoop()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Badly Observed Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);
        device.ReconnectAttempt += (_, _) => throw new InvalidOperationException("a badly behaved subscriber");

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        transport.SimulateDrop();

        var result = await reconnected;
        Assert.Equal(1, result.AttemptNumber);
        Assert.Equal(DeviceState.Connected, device.State);
    }

    [Fact]
    public async Task AThrowingStatusSubscriber_DoesNotStopTheLoopFromStarting()
    {
        // Issue #494. Raising Lost and starting the loop happen back to back on the thread that
        // detected the drop, so an escaping StatusChanged exception used to skip
        // BeginReconnectIfEnabled entirely — ReconnectOptions.Enabled silently did nothing, and the
        // exception was swallowed by the background loop it unwound into. The subscriber here
        // throws on every transition, so the loop's own Retrying/Connected raises are covered too.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Badly Observed Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);
        device.StateChanged += (_, _) =>
            throw new InvalidOperationException("the calling thread cannot access this object");

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        transport.SimulateDrop();

        var result = await reconnected;
        Assert.Equal(1, result.AttemptNumber);
        Assert.Equal(DeviceState.Connected, device.State);
    }

    [Fact]
    public async Task ASecondDropAfterARecovery_StartsAFreshLoop()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Flaky Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);
        device.EnableChannel(device.Channels.First(c => c.Type == ChannelType.Analog));
        device.StartStreaming();

        var first = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        transport.SimulateDrop();
        await first;

        // Reconnected is raised from inside the loop; let it finish unwinding so the second drop is
        // unambiguously a fresh one rather than one folded into the loop still in flight.
        WaitUntil.That(() => !device.IsReconnecting, "the first reconnect loop never finished", EventTimeout);

        var second = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();
        transport.SimulateDrop();
        var result = await second;

        Assert.True(result.StreamingResumed);
        Assert.Equal(3, device.InitializeCount);
        Assert.Contains("ENAble:VOLTage:DC 1", device.SentCommands);
    }

    [Fact]
    public void AHandlerThatDisconnectsOnLost_IsNotOverruledByAReconnect()
    {
        // The teardown-on-Lost pattern the docs show for devices without reconnect. If a consumer
        // still does it, their decision has to stand — a reconnect starting behind it would reopen
        // a device they just closed.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Torn Down Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        device.StateChanged += (_, e) =>
        {
            if (e.CurrentState == DeviceState.Lost)
            {
                device.Disconnect();
            }
        };

        var reconnectEvents = 0;
        device.ReconnectAttempt += (_, _) => Interlocked.Increment(ref reconnectEvents);

        var connectsBeforeDrop = transport.ConnectCount;
        transport.SimulateDrop();

        // The handler's Disconnect runs inside SimulateDrop, so the device is already
        // Disconnected when it returns and waiting for that would observe nothing. The claim is
        // that no reconnect follows, which produces no event to wait for — so watch for one over
        // the window this test has always used.
        WaitUntil.HoldsFor(
            () => device.State == DeviceState.Disconnected
                && !device.IsReconnecting
                && Volatile.Read(ref reconnectEvents) == 0
                && transport.ConnectCount == connectsBeforeDrop,
            "the Lost handler's Disconnect was overruled by a reconnect",
            TimeSpan.FromMilliseconds(500));

        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.Equal(0, Volatile.Read(ref reconnectEvents));
        Assert.Equal(connectsBeforeDrop, transport.ConnectCount);
        Assert.False(transport.IsConnected);
        Assert.False(device.IsReconnecting);
    }

    [Fact]
    public async Task AHandlerThatDisconnectsOnReconnectAttempt_IsNotOverruledByThatAttempt()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Stopped From The Event Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var connectsBeforeDrop = transport.ConnectCount;
        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        device.ReconnectAttempt += (_, _) => device.Disconnect();

        transport.SimulateDrop();

        Assert.True((await failed).WasCanceled);
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.Equal(connectsBeforeDrop, transport.ConnectCount);
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public async Task AHandlerThatConnectsOnReconnectAttempt_KeepsItsConnection()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Connected From The Event Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        device.ReconnectAttempt += (_, _) => device.Connect();

        transport.SimulateDrop();

        Assert.True((await failed).WasCanceled);
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        Assert.Equal(DeviceState.Connected, device.State);
        Assert.True(transport.IsConnected);
    }

    [Fact]
    public async Task AHandlerThatDisconnectsWhileAFailedAttemptIsTornDown_IsNotOverruled()
    {
        // The attempt got a connection and failed after it, so the next one starts by closing a live
        // session. That raises Disconnecting from inside the loop's own teardown.
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Stopped Mid Teardown Device", transport)
        {
            InitializeFailure = attempt => attempt > 1 ? new TimeoutException("no answer") : null
        };
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        device.StateChanged += (_, e) =>
        {
            if (e.CurrentState == DeviceState.Disconnecting)
            {
                device.Disconnect();
            }
        };

        transport.SimulateDrop();

        Assert.True((await failed).WasCanceled);
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(transport.IsConnected);
    }

    // The next four put the caller's call at the exact point where the loop has decided to act and
    // has not taken the lifecycle lock yet. The device reads its lock timeout there.

    [Fact]
    public async Task ACallerDisconnectJustBeforeTheLoopGivesUp_IsNotReplacedByFailed()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Closed At The End Device", transport);
        device.ReconnectOptions = FastPolicy(maxAttempts: 1);

        ConnectAndInitialize(device);

        var connectsBeforeDrop = transport.ConnectCount;
        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        device.BeforeTeardownWait = Once(
            () => transport.ConnectCount > connectsBeforeDrop,
            device.Disconnect);

        transport.FailNextConnects(int.MaxValue);
        transport.SimulateDrop();

        await failed;
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        Assert.Equal(DeviceState.Disconnected, device.State);
    }

    [Fact]
    public async Task ACallerSessionBuiltJustBeforeTheLoopConnects_IsLeftAlone()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Connected First Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var connectsBeforeDrop = transport.ConnectCount;
        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        var stateAfterCallerConnect = DeviceState.Disconnected;
        device.BeforeConnectWait = Once(
            () => device.State == DeviceState.Retrying,
            () =>
            {
                ConnectAndInitialize(device);
                stateAfterCallerConnect = device.State;
            });

        transport.SimulateDrop();

        Assert.True((await failed).WasCanceled);
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        Assert.Equal(connectsBeforeDrop + 1, transport.ConnectCount);
        Assert.Equal(stateAfterCallerConnect, device.State);
        Assert.True(transport.IsConnected);
    }

    [Fact]
    public async Task ACallerWhoConnectsAgainWhileTheLoopUnwindsForTheirDisconnect_KeepsTheConnection()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedBaseDevice("Closed And Reopened Device", transport);
        device.ReconnectOptions = FastPolicy();

        device.Connect();
        await device.InitializeAsync();

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        using var initializeGate = new ManualResetEventSlim(false);
        device.InitializeEntered.Reset();
        device.InitializeGate = initializeGate;

        transport.SimulateDrop();
        Assert.True(device.InitializeEntered.Wait(EventTimeout), "the reconnect never initialized the device");

        device.Disconnect();
        device.BeforeTeardownWait = Once(() => true, device.Connect);
        initializeGate.Set();

        Assert.True((await failed).WasCanceled);
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        Assert.Equal(DeviceState.Connected, device.State);
        Assert.True(transport.IsConnected);
    }

    [Fact]
    public async Task ACallerWhoConnectsAgainWhileAnAbandonedConnectIsClosed_KeepsTheConnection()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Reopened After Wedge Device", transport)
        {
            TeardownLockTimeoutOverride = TimeSpan.FromMilliseconds(300)
        };
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);
        var connectGate = transport.BlockConnects(WedgedConnectLimit);
        transport.ConnectEntered.Reset();

        transport.SimulateDrop();
        Assert.True(
            transport.ConnectEntered.Wait(EventTimeout),
            "the reconnect never reached the transport's connect");

        // Gives up on the wedged connect, which is then the one to close what it opened.
        device.Disconnect();
        device.BeforeTeardownWait = Once(() => true, device.Connect);
        connectGate.Set();

        Assert.True((await failed).WasCanceled);
        WaitUntil.That(() => !device.IsReconnecting, "the reconnect loop never finished", EventTimeout);

        Assert.Equal(DeviceState.Connected, device.State);
        Assert.True(transport.IsConnected);
    }

    [Fact]
    public void SettingReconnectOptionsToNull_IsRejected()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Picky Device", transport);

        var error = Assert.Throws<ArgumentNullException>(() => device.ReconnectOptions = null!);

        // The parameter name is part of what a caller sees; asserting only the type would let a
        // rewrite of this guard silently start blaming something else.
        Assert.Equal("value", error.ParamName);
    }

    [Fact]
    public void CancelReconnect_WithNothingRunning_IsHarmless()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Quiet Device", transport);

        device.CancelReconnect();
        device.CancelReconnect();

        Assert.False(device.IsReconnecting);
    }

    #endregion

    #region Who the reconnect events say they came from

    // Every other test here subscribes as (_, e) => ..., so the sender argument of the three
    // reconnect events is asserted nowhere in the suite. It is nonetheless a public fact — a
    // consumer that multiplexes several devices onto one handler reads it to tell them apart —
    // and it is exactly the kind of guarantee that quietly changes when the code raising an
    // event moves off the class that declares it. Pinned here so that it cannot.

    [Fact]
    public async Task ASuccessfulReconnect_RaisesItsEventsWithTheDeviceAsTheirSender()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Attributable Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);

        object? attemptSender = null;
        device.ReconnectAttempt += (sender, _) =>
            Interlocked.CompareExchange(ref attemptSender, sender, null);

        var reconnectedSender = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        device.Reconnected += (sender, _) => reconnectedSender.TrySetResult(sender);

        // One refusal, so ReconnectAttempt is raised at least twice and the sender is checked on a
        // retry as well as on the first pass.
        transport.FailNextConnects(1);
        transport.SimulateDrop();

        Assert.Same(device, await WaitWithTimeoutAsync(reconnectedSender.Task));
        Assert.Same(device, Volatile.Read(ref attemptSender));
    }

    [Fact]
    public async Task AReconnectThatGivesUp_RaisesItsEventsWithTheDeviceAsTheirSender()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Attributable Lost Device", transport);
        device.ReconnectOptions = FastPolicy(maxAttempts: 2);

        ConnectAndInitialize(device);

        object? attemptSender = null;
        device.ReconnectAttempt += (sender, _) =>
            Interlocked.CompareExchange(ref attemptSender, sender, null);

        object? errorSender = null;
        device.ErrorOccurred += (sender, _) =>
            Interlocked.CompareExchange(ref errorSender, sender, null);

        var failedSender = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        device.ReconnectFailed += (sender, _) => failedSender.TrySetResult(sender);

        transport.FailNextConnects(int.MaxValue);
        transport.SimulateDrop();

        Assert.Same(device, await WaitWithTimeoutAsync(failedSender.Task));
        Assert.Same(device, Volatile.Read(ref attemptSender));

        // Giving up also reaches the general device-error surface, which carries the same promise.
        Assert.Same(device, Volatile.Read(ref errorSender));
    }

    #endregion

    #region The backoff ladder, on a stepped clock (issue #637)

    /// <summary>
    /// The policy this repo actually ships, extended by two attempts so the ladder runs past its
    /// own ceiling. Every other reconnect test here uses <see cref="FastPolicy"/> — 10 ms rising to
    /// 60 ms — because the real one costs 91 seconds to walk, and that is the whole reason the cap
    /// had never been exercised.
    /// </summary>
    private static ReconnectOptions ShippingLadder() => new()
    {
        Enabled = true,
        MaximumAttempts = 7,
        InitialDelay = TimeSpan.FromSeconds(1),
        MaximumDelay = TimeSpan.FromSeconds(30),
        BackoffMultiplier = 2.0
    };

    /// <summary>The delays <see cref="ShippingLadder"/> should produce, saturating at MaximumDelay.</summary>
    private static readonly TimeSpan[] ExpectedLadder =
    {
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(30),
    };

    [Fact]
    public async Task TheShippingBackoffLadder_IsWalkedInFullIncludingItsCeiling()
    {
        // 91 seconds of device time in a few milliseconds of real time. The ladder's saturation at
        // MaximumDelay — attempts 6 and 7, where 32s and 64s are both clamped to 30s — is the part no
        // existing test reaches: every other reconnect test runs a millisecond-scale stand-in
        // policy and asserts only that each wait is longer than the last, which a ladder that
        // never capped would satisfy just as well.
        var clock = new FakeTimeProvider();
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Laddered Device", transport)
        {
            ReconnectOptions = ShippingLadder()
        };

        // After the initial connect, so the fake clock only governs the reconnect loop. This
        // device's InitializeAsync is scripted and takes no delays, but setting it late keeps the
        // test honest about which phase is on the stepped clock.
        ConnectAndInitialize(device);
        device.SetTimeProviderForTesting(clock);

        var attempts = new List<ReconnectAttemptEventArgs>();
        device.ReconnectAttempt += (_, e) =>
        {
            lock (attempts)
            {
                attempts.Add(e);
            }
        };

        var failed = WaitFor<ReconnectFailedEventArgs>(h => device.ReconnectFailed += h);

        transport.FailNextConnects(int.MaxValue);
        transport.SimulateDrop();

        await FakeClockPump.UntilAsync(
            clock,
            failed,
            TimeSpan.FromSeconds(30),
            "the reconnect loop never reached its give-up report.",
            GateTimeout);

        var result = await failed;

        Assert.Equal(7, result.AttemptsMade);
        Assert.False(result.WasCanceled);

        lock (attempts)
        {
            Assert.Equal(ExpectedLadder, attempts.Select(a => a.Delay));
            Assert.Equal(Enumerable.Range(1, 7), attempts.Select(a => a.AttemptNumber));
            Assert.All(attempts, a => Assert.Equal(7, a.MaximumAttempts));
        }
    }

    [Fact]
    public async Task ASuccessfulReconnect_ReportsAnOutageThatCoversTheWholeBackoff()
    {
        // ReconnectedEventArgs.Outage is a public fact about the reconnect, and until the clock
        // was injectable the only way to check it covered the backoff was to spend the backoff.
        // Four refused connects put the fifth attempt on the far side of 1+2+4+8+16 = 31 seconds
        // of device time, so the reported duration has to be at least that.
        var clock = new FakeTimeProvider();
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Slow Comeback Device", transport)
        {
            ReconnectOptions = ShippingLadder()
        };

        ConnectAndInitialize(device);
        device.SetTimeProviderForTesting(clock);

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);

        transport.FailNextConnects(4);
        transport.SimulateDrop();

        var wallClock = Stopwatch.StartNew();
        await FakeClockPump.UntilAsync(
            clock,
            reconnected,
            TimeSpan.FromSeconds(30),
            "the reconnect loop never got back up.",
            GateTimeout);
        var result = await reconnected;
        wallClock.Stop();

        Assert.Equal(5, result.AttemptNumber);

        // At least the ladder it had to sit through. Not exactly it: the pump below steps the
        // clock in fixed jumps rather than landing on each delay's due instant, so the device sees
        // somewhat more time than the ladder alone. The direction is what matters — a loop that
        // skipped or shortened a wait could not report this much.
        var ladderTotal = ExpectedLadder.Take(4).Aggregate(TimeSpan.Zero, (a, b) => a + b)
            + ExpectedLadder[4];
        Assert.True(
            result.Outage >= ladderTotal,
            $"reported {result.Outage}, which is less than the {ladderTotal} of backoff it waited out.");

        // And none of it was real. This is the assertion the seam exists for: the same coverage
        // used to cost 31 seconds of the suite's wall time, per test. The bound is deliberately
        // loose — it is here to catch a regression back onto the system clock, not to measure the
        // runner.
        Assert.True(
            wallClock.Elapsed < TimeSpan.FromSeconds(15),
            $"the reconnect took {wallClock.Elapsed} of real time, so it was not on the stepped clock.");
    }

    #endregion

    #region The stream session ends with the connection (issue #940)

    [Fact]
    public void Disconnect_EndsTheStreamSession()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Disconnected Device", transport);

        ConnectAndInitialize(device);
        device.StartStreaming();
        Assert.True(device.IsStreaming);

        device.Disconnect();

        Assert.Equal(DeviceState.Disconnected, device.State);
        Assert.False(device.IsStreaming);
    }

    [Fact]
    public void ALostLink_WithReconnectOff_EndsTheStreamSession()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Dropped Device", transport);

        ConnectAndInitialize(device);
        device.StartStreaming();
        Assert.True(device.IsStreaming);

        // Raises Lost before it returns, and with reconnect off nothing follows it.
        transport.SimulateDrop();

        Assert.Equal(DeviceState.Lost, device.State);
        Assert.False(device.IsStreaming);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhenTheConnectionEnds_AnSdCardLogSessionEndsToo(bool lostLink)
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Logging Device", transport);

        ConnectAndInitialize(device);
        ((ISdCardOperationHost)device).StartSdCardLogStream(100);
        Assert.True(device.IsLoggingToSdCard);
        Assert.True(device.IsStreaming);

        if (lostLink)
        {
            transport.SimulateDrop();
        }
        else
        {
            device.Disconnect();
        }

        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
    }

    [Fact]
    public void AfterAReconnectThatSendsNoStop_StartStreamingSendsTheStartCommand()
    {
        using var transport = new ScriptedReconnectTransport();

        // PreserveActiveStream is what makes initialization send no stop. The scripted
        // initialization sends nothing at all, so nothing but the end of the connection can have
        // ended the session recorded before the disconnect.
        using var device = new ScriptedStreamingDevice("Observing Device", transport)
        {
            PreserveActiveStream = true
        };

        ConnectAndInitialize(device);
        device.SampleRateHz = 250;
        device.StartStreaming();

        device.Disconnect();
        device.ClearSentCommands();

        ConnectAndInitialize(device);
        Assert.DoesNotContain(device.SentCommands, c => c.Contains("StopStreamData", StringComparison.Ordinal));
        Assert.False(device.IsStreaming);

        device.StartStreaming();

        Assert.Contains("SYSTem:StartStreamData 250", device.SentCommands);
        Assert.True(device.IsStreaming);
    }

    [Fact]
    public async Task AnAutomaticReconnect_StillResumesAStreamTheDropEnded()
    {
        using var transport = new ScriptedReconnectTransport();
        using var device = new ScriptedStreamingDevice("Snapshot Device", transport);
        device.ReconnectOptions = FastPolicy();

        ConnectAndInitialize(device);
        device.EnableChannels(new[] { device.Channels.First(c => c.Type == ChannelType.Analog) });
        device.SampleRateHz = 250;
        device.StartStreaming();

        // What a consumer sees at Lost: the session has ended by then. The snapshot the reconnect
        // restores from was taken before that, so it still records the stream.
        bool? streamingAtLost = null;
        device.StateChanged += (_, e) =>
        {
            if (e.CurrentState == DeviceState.Lost)
            {
                streamingAtLost = device.IsStreaming;
            }
        };

        var reconnected = WaitFor<ReconnectedEventArgs>(h => device.Reconnected += h);
        device.ClearSentCommands();

        transport.SimulateDrop();

        var result = await WaitWithTimeoutAsync(reconnected);

        Assert.False(streamingAtLost);
        Assert.True(result.StreamingResumed);
        Assert.True(device.IsStreaming);
        Assert.Contains("SYSTem:StartStreamData 250", device.SentCommands);
    }

    #endregion

    #region Helpers

    private static void ConnectAndInitialize(ScriptedStreamingDevice device)
    {
        device.Connect();
        device.InitializeAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Blocks until the reconnect loop has torn the dead session down and is waiting out its
    /// backoff, which is the only point at which a test can cancel without racing that teardown.
    /// </summary>
    private static void WaitUntilRetrying(DaqifiStreamingDevice device) =>
        WaitUntil.That(
            () => device.State == DeviceState.Retrying,
            "the reconnect loop never reached its backoff wait",
            EventTimeout);

    /// <summary>
    /// Releases a gate from another thread after a short delay, for tests where the call that would
    /// otherwise release it is itself waiting on that gate.
    /// </summary>
    private static void ReleaseAfter(ManualResetEventSlim gate, TimeSpan delay)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(delay).ConfigureAwait(false);
            gate.Set();
        });
    }

    /// <summary>Runs <paramref name="action"/> the first time <paramref name="when"/> holds, and never again.</summary>
    private static Action Once(Func<bool> when, Action action)
    {
        var done = false;
        return () =>
        {
            if (!done && when())
            {
                done = true;
                action();
            }
        };
    }

    /// <summary>Builds a single-channel analog frame carrying a device-clock timestamp.</summary>
    private static DaqifiOutMessage AnalogFrame(uint deviceTimestamp, float value)
    {
        var frame = new DaqifiOutMessage { MsgTimeStamp = deviceTimestamp };
        frame.AnalogInDataFloat.Add(value);
        return frame;
    }

    /// <summary>
    /// Subscribes to an event and returns a task that completes with its first payload, so a test
    /// can arm the wait before provoking the drop that satisfies it.
    /// </summary>
    private static Task<TArgs> WaitFor<TArgs>(Action<EventHandler<TArgs>> subscribe)
        where TArgs : EventArgs
    {
        var tcs = new TaskCompletionSource<TArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe((_, e) => tcs.TrySetResult(e));

        return WaitWithTimeoutAsync(tcs.Task);
    }

    private static async Task<TArgs> WaitWithTimeoutAsync<TArgs>(Task<TArgs> task)
    {
        var completed = await Task.WhenAny(task, Task.Delay(EventTimeout)).ConfigureAwait(false);
        Assert.True(completed == task, $"timed out waiting for {typeof(TArgs).Name}");
        return await task.ConfigureAwait(false);
    }

    /// <summary>
    /// A streaming device with no real SCPI: commands are captured rather than written, and
    /// initialization synthesizes the status message a device would have sent.
    /// </summary>
    private sealed class ScriptedStreamingDevice : DaqifiStreamingDevice
    {
        private readonly List<string> _sent = new();
        private int _initializeCount;

        public ScriptedStreamingDevice(string name, IStreamTransport transport)
            : base(name, transport)
        {
        }

        /// <summary>
        /// Shortens the connect-side lifecycle wait so the contention path is reachable in a test
        /// without a ten-second pause. Mirrors how <c>SdCardDownloadTimeout</c> is overridden.
        /// </summary>
        public TimeSpan? LifecycleLockTimeoutOverride { get; init; }

        internal override TimeSpan LifecycleLockTimeout
        {
            get
            {
                BeforeConnectWait?.Invoke();
                return LifecycleLockTimeoutOverride ?? base.LifecycleLockTimeout;
            }
        }

        /// <summary>Runs on the connecting thread just before it waits for the lifecycle lock.</summary>
        public Action? BeforeConnectWait { get; set; }

        /// <summary>
        /// Shortens the teardown-side wait so the abandon path is reachable without a thirty-second
        /// pause.
        /// </summary>
        public TimeSpan? TeardownLockTimeoutOverride { get; init; }

        internal override TimeSpan TeardownLockTimeout
        {
            get
            {
                BeforeTeardownWait?.Invoke();
                return TeardownLockTimeoutOverride ?? base.TeardownLockTimeout;
            }
        }

        /// <summary>Runs on the thread tearing down just before it waits for the lifecycle lock.</summary>
        public Action? BeforeTeardownWait { get; set; }

        /// <summary>Number of analog channels the scripted device reports.</summary>
        public int AnalogChannelCount { get; init; } = 4;

        /// <summary>Number of digital channels the scripted device reports.</summary>
        public int DigitalChannelCount { get; init; } = 2;

        /// <summary>
        /// Optional failure injector, keyed by 1-based initialization count, so a test can let the
        /// first (pre-drop) initialization succeed and fail every later one.
        /// </summary>
        public Func<int, Exception?>? InitializeFailure { get; set; }

        public int InitializeCount => Volatile.Read(ref _initializeCount);

        /// <summary>
        /// When set, each initialization reports this as the device's stored streaming rate, the
        /// way the capability read does on firmware 3.9.0+ (#960). Read at initialization time, so
        /// a test can change it between the first connect and a reconnect.
        /// </summary>
        public int? StoredRateReportedOnInitialize { get; set; }

        /// <summary>
        /// What the capability document says alongside <see cref="StoredRateReportedOnInitialize"/>
        /// about whether a rate has been configured since power-up; <c>null</c> when it says nothing.
        /// </summary>
        public bool? StoredRateConfiguredOnInitialize { get; set; }

        public IReadOnlyList<string> SentCommands
        {
            get
            {
                lock (_sent)
                {
                    return _sent.ToArray();
                }
            }
        }

        public void ClearSentCommands()
        {
            lock (_sent)
            {
                _sent.Clear();
            }
        }

        /// <summary>Feeds a streaming frame straight into the decode path.</summary>
        public void InvokeStreamMessage(DaqifiOutMessage message) => OnStreamMessageReceived(message);

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                lock (_sent)
                {
                    _sent.Add(stringMessage.Data);
                }
            }

            // Still goes through the production Send. That is where a session driven by raw
            // commands is tracked (#379), so a double that recorded the command and swallowed it
            // would be testing a device that does not exist — which is exactly how a passing
            // suite missed the bench failure. The transport's stream accepts writes and discards
            // them, so nothing actually leaves.
            base.Send(message);
        }

        public override Task InitializeAsync(
            TimeSpan? channelPopulationTimeout = null,
            CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _initializeCount);

            cancellationToken.ThrowIfCancellationRequested();

            if (!IsConnected)
            {
                return Task.FromException(new DeviceNotConnectedException());
            }

            var failure = InitializeFailure?.Invoke(attempt);
            if (failure != null)
            {
                return Task.FromException(failure);
            }

            PopulateChannelsFromStatus(BuildStatusMessage());

            // Where the real initialization reads it: after the channels, before the session is
            // restored.
            if (StoredRateReportedOnInitialize is { } storedRateHz)
            {
                OnStoredStreamingRateRead(storedRateHz, StoredRateConfiguredOnInitialize);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// The status a device sends after a fresh boot: channels present, and — crucially —
        /// <c>analog_in_port_enabled</c> reported as all-zero. A restored enable set therefore
        /// cannot be an in-memory leftover; it has to have been re-applied.
        /// </summary>
        private DaqifiOutMessage BuildStatusMessage()
        {
            var status = new DaqifiOutMessage
            {
                AnalogInPortNum = (uint)AnalogChannelCount,
                AnalogInRes = 65535,
                DigitalPortNum = (uint)DigitalChannelCount,
                AnalogInPortEnabled = ByteString.CopyFrom(new byte[] { 0x00, 0x00 })
            };

            for (var i = 0; i < AnalogChannelCount; i++)
            {
                status.AnalogInPortRange.Add(1.0f);
                status.AnalogInCalM.Add(1.0f);
                status.AnalogInCalB.Add(0.0f);
                status.AnalogInIntScaleM.Add(1.0f);
            }

            return status;
        }
    }

    /// <summary>
    /// A plain (non-streaming) device on a scripted transport, whose initialization can be parked
    /// mid-flight. Deriving from <see cref="DaqifiDevice"/> rather than the streaming subclass is
    /// the point: its session restore is the base no-op, so nothing in it re-checks the connection
    /// on the loop's behalf, and the loop's own final guard is what has to catch a caller who
    /// disconnected while initialization was running.
    /// </summary>
    private sealed class ScriptedBaseDevice : DaqifiDevice
    {
        private int _initializeCount;

        public ScriptedBaseDevice(string name, IStreamTransport transport)
            : base(name, transport)
        {
        }

        /// <summary>Signalled once initialization is past its entry checks.</summary>
        public ManualResetEventSlim InitializeEntered { get; } = new(false);

        /// <summary>Parks initialization after its entry checks until set.</summary>
        public ManualResetEventSlim? InitializeGate { get; set; }

        /// <summary>Runs on the thread tearing down just before it waits for the lifecycle lock.</summary>
        public Action? BeforeTeardownWait { get; set; }

        internal override TimeSpan TeardownLockTimeout
        {
            get
            {
                BeforeTeardownWait?.Invoke();
                return base.TeardownLockTimeout;
            }
        }

        public int InitializeCount => Volatile.Read(ref _initializeCount);

        public override void Send<T>(IOutboundMessage<T> message)
        {
        }

        public override Task InitializeAsync(
            TimeSpan? channelPopulationTimeout = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _initializeCount);
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsConnected)
            {
                return Task.FromException(new DeviceNotConnectedException());
            }

            // Entry checks are done; everything past here is the seconds of SCPI round-trips a real
            // initialization spends, which is the window a caller's Disconnect lands in.
            InitializeEntered.Set();
            InitializeGate?.Wait(GateTimeout);

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A transport that can be dropped on command and told to refuse the next N reconnects, so the
    /// whole reconnect loop is reachable without hardware. Each connect hands out a <em>fresh</em>
    /// stream, matching the real serial transport, whose <c>BaseStream</c> is a new instance after a
    /// reopen.
    /// </summary>
    private sealed class ScriptedReconnectTransport : IStreamTransport, ITransportHealthSink
    {
        public bool IsUsbConnection => false;

        private readonly object _gate = new();
        private readonly TransportConnectionWatchdog? _watchdog;
        private IdleStream _stream = new();
        private bool _isConnected;
        private bool _disposed;
        private int _connectFailuresRemaining;
        private int _connectCount;

        public ScriptedReconnectTransport(bool useWatchdog = false)
        {
            if (useWatchdog)
            {
                _watchdog = new TransportConnectionWatchdog("Scripted transport", HandleConnectionLost);
            }
        }

        public int ConnectCount => Volatile.Read(ref _connectCount);

        public Stream Stream
        {
            get
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return _stream;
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

        public string ConnectionInfo => IsConnected ? "Scripted: Connected" : "Scripted: Disconnected";

        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        /// <summary>Refuses the next <paramref name="count"/> connect attempts.</summary>
        public void FailNextConnects(int count)
        {
            lock (_gate)
            {
                _connectFailuresRemaining = count;
            }
        }

        /// <summary>
        /// Makes reads start failing, as a pulled cable does, until the next successful connect
        /// hands out a fresh stream.
        /// </summary>
        public void FailReadsUntilNextConnect()
        {
            lock (_gate)
            {
                _stream.FailReads = true;
            }
        }

        /// <summary>Reports a drop the way a transport's own detection would.</summary>
        public void SimulateDrop()
        {
            lock (_gate)
            {
                _isConnected = false;
            }

            _watchdog?.Disarm();
            StatusChanged?.Invoke(
                this,
                new TransportStatusEventArgs(false, ConnectionInfo, new IOException("the device went away")));
        }

        /// <summary>
        /// Signalled as soon as a connect attempt begins, before it does any work.
        /// </summary>
        public ManualResetEventSlim ConnectEntered { get; } = new(false);

        private volatile ManualResetEventSlim? _connectGate;
        private TimeSpan _connectGateLimit = GateTimeout;

        /// <summary>
        /// Parks every subsequent connect attempt until the returned gate is set, so a test can
        /// act — pull the device out from under the loop, say — while one is genuinely in flight.
        /// Real connects block for as long as opening a port takes; this makes that window
        /// controllable instead of a race to lose.
        /// </summary>
        /// <param name="limit">How long a connect stays parked if nobody sets the gate.</param>
        public ManualResetEventSlim BlockConnects(TimeSpan? limit = null)
        {
            var gate = new ManualResetEventSlim(false);
            _connectGateLimit = limit ?? GateTimeout;
            _connectGate = gate;
            return gate;
        }

        private int _lifecycleDepth;
        private volatile bool _sawConcurrentLifecycleCalls;

        /// <summary>
        /// True if a connect and a disconnect were ever inside this transport at the same time.
        /// A real transport is a serial port or a socket: opening one while closing it is
        /// undefined, so the device must never do it.
        /// </summary>
        public bool SawConcurrentLifecycleCalls => _sawConcurrentLifecycleCalls;

        /// <summary>True while a connect or a disconnect has entered this transport and not returned.</summary>
        public bool IsInsideALifecycleCall => Volatile.Read(ref _lifecycleDepth) > 0;

        private void EnterLifecycle()
        {
            if (Interlocked.Increment(ref _lifecycleDepth) > 1)
            {
                _sawConcurrentLifecycleCalls = true;
            }
        }

        private void ExitLifecycle() => Interlocked.Decrement(ref _lifecycleDepth);

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _connectCount);
            EnterLifecycle();
            try
            {
                ConnectCore();
            }
            finally
            {
                ExitLifecycle();
            }

            return Task.CompletedTask;
        }

        private void ConnectCore()
        {
            // Outside the lock: a test holding the gate must still be able to inspect the
            // transport and drive the device while the connect is parked here.
            ConnectEntered.Set();
            _connectGate?.Wait(_connectGateLimit);

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_connectFailuresRemaining > 0)
                {
                    _connectFailuresRemaining--;
                    throw new IOException("the device is not back yet");
                }

                // A reopened transport is a new stream; binding a consumer to the old one is
                // exactly the bug the device's Disconnect/Connect cycle exists to avoid.
                _stream.Dispose();
                _stream = new IdleStream();
                _isConnected = true;
            }

            _watchdog?.Arm(this);
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            EnterLifecycle();
            try
            {
                // Disarm first: closing the handle is what makes in-flight reads fail, and none of
                // that is a lost connection.
                _watchdog?.Disarm();

                lock (_gate)
                {
                    _isConnected = false;
                }

                StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
            }
            finally
            {
                ExitLifecycle();
            }

            return Task.CompletedTask;
        }

        public void ReportIoFault(Exception error) => _watchdog?.RecordFault(error);

        public void ReportIoSuccess() => _watchdog?.RecordSuccess();

        private void HandleConnectionLost(Exception error, object session)
        {
            lock (_gate)
            {
                _isConnected = false;
            }

            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo, error));
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _isConnected = false;
                _stream.Dispose();
            }

            _watchdog?.Dispose();
        }
    }

    /// <summary>
    /// A stream that idles quietly — the shape a connected device with nothing to say presents to
    /// the reader loop — until told to fail its reads.
    /// </summary>
    private sealed class IdleStream : Stream
    {
        public volatile bool FailReads;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (FailReads)
            {
                Thread.Sleep(5);
                throw new IOException("the device is gone");
            }

            // Not a socket: a zero-byte read means "nothing yet", never a fault.
            Thread.Sleep(20);
            return 0;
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

        public override void Write(byte[] buffer, int offset, int count)
        {
        }
    }

    #endregion
}
