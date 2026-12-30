using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Tests.TestSupport;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Tests for issue #1247: a handler that throws, on any of the device's events, stops neither the
/// library nor the handlers added after it. <see cref="ClassifiedEventSubscriberIsolationTests"/>
/// covers the two classified events, which were the first to get this (issue #560).
/// </summary>
public class EventSubscriberIsolationTests
{
    [Fact]
    public void AThrowingMessageReceivedHandler_CostsNoSampleAndNoOtherHandler()
    {
        using var device = StreamingProbe();
        var samples = CountSamples(device);
        var errors = CollectErrors(device);
        var laterHandlerFrames = 0;
        device.MessageReceived += (_, _) => throw new InvalidOperationException("broken handler");
        device.MessageReceived += (_, _) => laterHandlerFrames++;

        const int frames = 200;
        PushFrames(device, frames);

        Assert.Equal(frames * 2, samples());
        Assert.Equal(frames, laterHandlerFrames);
        Assert.Equal(0, device.DecodeFailureCount);

        // Reported as docs/DEVICE_INTERFACES.md promises, and collapsed by the throttle: one raise
        // per bucket per five seconds, so the upper bound only leaves room for a slow machine.
        Assert.InRange(errors.Count, 1, 3);
        Assert.All(errors, e =>
        {
            Assert.Equal(DeviceErrorSource.MessageConsumer, e.Source);
            Assert.IsType<InvalidOperationException>(e.Error);
        });
    }

    [Fact]
    public void AnOnMessageReceivedOverrideThatThrows_IsReportedAndCostsNoSample()
    {
        using var device = StreamingProbe();
        var samples = CountSamples(device);
        var errors = CollectErrors(device);
        device.OverrideError = new FormatException("broken override");

        PushFrames(device, 5);

        Assert.Equal(10, samples());
        Assert.Equal(0, device.DecodeFailureCount);
        Assert.Equal(DeviceErrorSource.MessageConsumer, errors[0].Source);
        Assert.Same(device.OverrideError, errors[0].Error);
    }

    [Fact]
    public async Task AThrowingChannelsPopulatedHandler_FailsNeitherTheConnectNorTheOtherHandlers()
    {
        using var device = new DaqifiDeviceInitializeTests.TestableDaqifiDevice("TestDevice");
        var errors = CollectErrors(device);
        var laterHandlerRuns = 0;
        device.ChannelsPopulated += (_, _) => throw new InvalidOperationException("broken handler");
        device.ChannelsPopulated += (_, _) => laterHandlerRuns++;
        device.Connect();

        await device.InitializeAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(DeviceState.Ready, device.State);
        Assert.Equal(1, laterHandlerRuns);
        Assert.Equal(DeviceErrorSource.MessageConsumer, Assert.Single(errors).Source);
    }

    [Fact]
    public async Task InitializeAsync_ReturnsOnlyAfterTheChannelsPopulatedHandlersHaveRun()
    {
        // An application that builds its channel list in the handler reads it as soon as the
        // connect returns.
        using var device = new DaqifiDeviceInitializeTests.TestableDaqifiDevice("TestDevice")
        {
            AsyncPopulationDelay = TimeSpan.Zero,
        };
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        device.ChannelsPopulated += (_, _) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        device.Connect();

        var initialize = device.InitializeAsync(TimeSpan.FromSeconds(30));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
            WaitUntil.HoldsFor(
                () => !initialize.IsCompleted,
                "InitializeAsync returned while a ChannelsPopulated handler was still running",
                TimeSpan.FromMilliseconds(100));
        }
        finally
        {
            release.Set();
        }

        await initialize;
        Assert.Equal(DeviceState.Ready, device.State);
    }

    [Fact]
    public async Task AWaitForChannelsLeftOverFromAnOldConnection_DoesNotTakeAwayTheNewOnesCallback()
    {
        using var device = new DaqifiDeviceInitializeTests.TestableDaqifiDevice(
            "TestDevice", populateChannelsOnDeviceInfo: false);
        var hang = TimeSpan.FromSeconds(30);
        using var cts = new CancellationTokenSource();
        device.Connect();
        var onOldConnection = device.InitializeAsync(hang, cts.Token);
        await WaitUntil.ThatAsync(() => CurrentWait() != null, "the first wait never started");
        var oldWait = CurrentWait();

        device.Disconnect();
        device.Connect();
        var onNewConnection = device.InitializeAsync(hang);
        await WaitUntil.ThatAsync(
            () => CurrentWait() is { } current && current != oldWait, "the second wait never started");

        // Cancelled here, unless its next poll has already noticed that it was overtaken (#1246).
        cts.Cancel();
        Assert.NotNull(await Record.ExceptionAsync(() => onOldConnection));
        Assert.NotNull(CurrentWait());

        device.PopulateChannelsOnDeviceInfo = true;
        await onNewConnection;
        Assert.Equal(DeviceState.Ready, device.State);
        Assert.Null(CurrentWait());

        object? CurrentWait() => ChannelWaitOf(device);
    }

    [Fact]
    public async Task AnOvertakenInitialization_DoesNotInstallItsChannelWaitOverTheNewOnes()
    {
        // The old call reads its setup reply after its last ownership check and just before it
        // installs its wait, so a reply that runs a whole reconnect when it is read lands there.
        var hang = TimeSpan.FromSeconds(30);
        DaqifiDevice? reconnecting = null;
        Task? onNewConnection = null;
        object? newWait = null;
        var reply = new ReplyWithSideEffect("0,\"No error\"", () =>
        {
            reconnecting!.Disconnect();
            reconnecting.Connect();
            onNewConnection = reconnecting.InitializeAsync(hang);
            WaitUntil.That(() => (newWait = ChannelWaitOf(reconnecting)) != null, "the second wait never started");
        });
        using var device = new DaqifiDeviceInitializeTests.TestableDaqifiDevice(
            "TestDevice", reply, populateChannelsOnDeviceInfo: false);
        reconnecting = device;
        device.Connect();

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.InitializeAsync(hang));

        Assert.NotNull(newWait);
        Assert.Same(newWait, ChannelWaitOf(device));
        device.PopulateChannelsOnDeviceInfo = true;
        await onNewConnection!;
        Assert.Equal(DeviceState.Ready, device.State);
    }

    [Fact]
    public void AThrowingErrorOccurredHandler_IsNotReportedToItselfAndDoesNotStarveTheOthers()
    {
        using var device = new ProbeDevice();
        var throwingHandlerRuns = 0;
        var laterHandlerRuns = 0;
        device.ErrorOccurred += (_, _) =>
        {
            throwingHandlerRuns++;
            throw new FormatException("broken handler");
        };
        device.ErrorOccurred += (_, _) => laterHandlerRuns++;

        device.InvokeDeviceError(new IOException("read failed"));

        Assert.Equal(1, throwingHandlerRuns);
        Assert.Equal(1, laterHandlerRuns);
    }

    [Fact]
    public void AThrowingSendFailedHandler_DoesNotStarveTheOthers()
    {
        using var stream = new UnwritableStream();
        using var device = new StreamBackedDevice("TestDevice", stream);
        using var laterHandlerRan = new ManualResetEventSlim();
        device.SendFailed += (_, _) => throw new InvalidOperationException("broken handler");
        device.SendFailed += (_, _) => laterHandlerRan.Set();
        device.Connect();

        device.Send(ScpiMessageProducer.GetDeviceInfo);

        Assert.True(laterHandlerRan.Wait(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void AThrowingReconnectHandler_DoesNotStarveTheOthers()
    {
        using var device = new ProbeDevice();
        var raised = new List<string>();
        device.ReconnectAttempt += (_, _) => throw new InvalidOperationException("broken handler");
        device.ReconnectAttempt += (_, _) => raised.Add(nameof(device.ReconnectAttempt));
        device.Reconnected += (_, _) => throw new InvalidOperationException("broken handler");
        device.Reconnected += (_, _) => raised.Add(nameof(device.Reconnected));
        device.ReconnectFailed += (_, _) => throw new InvalidOperationException("broken handler");
        device.ReconnectFailed += (_, _) => raised.Add(nameof(device.ReconnectFailed));

        IReconnectHost host = device;
        host.RaiseReconnectAttempt(new ReconnectAttemptEventArgs(1, 3, TimeSpan.Zero, null));
        host.RaiseReconnected(new ReconnectedEventArgs(1, TimeSpan.Zero, streamingResumed: false));
        host.RaiseReconnectFailed(new ReconnectFailedEventArgs(3, null, wasCanceled: false));

        Assert.Equal(
            [nameof(device.ReconnectAttempt), nameof(device.Reconnected), nameof(device.ReconnectFailed)],
            raised);
    }

    [Fact]
    public void AThrowingFrameDiscardedOrGapHandler_DoesNotStarveTheOthers()
    {
        using var device = new ProbeDevice();
        var raised = new List<string>();
        device.StreamFrameDiscarded += (_, _) => throw new InvalidOperationException("broken handler");
        device.StreamFrameDiscarded += (_, _) => raised.Add(nameof(device.StreamFrameDiscarded));
        device.GapDetected += (_, _) => throw new InvalidOperationException("broken handler");
        device.GapDetected += (_, _) => raised.Add(nameof(device.GapDetected));

        IDeviceOperationHost host = device;
        host.RaiseStreamFrameDiscarded(null!);
        host.RaiseGapDetected(null!);

        Assert.Equal([nameof(device.StreamFrameDiscarded), nameof(device.GapDetected)], raised);
    }

    /// <summary>
    /// Isolating the handlers of the per-frame events is free: a frame costs the event arguments
    /// each event always carried, and nothing per handler.
    /// </summary>
    [Fact]
    public void RaisingTheFrameEvents_AllocatesOnlyTheirArguments()
    {
        const int frames = 5_000;
        using var device = new ProbeDevice();
        device.StreamMessageReceived += Inert;
        device.StreamMessageReceived += Inert;
        device.MessageReceived += Inert;
        device.MessageReceived += Inert;
        var frame = Frame(1000);

        // Not streaming, so the frame is raised on both events and not decoded.
        var perFrame = SmallestReading(() => device.InvokeStreamMessage(frame));
        var perArguments = SmallestReading(() => Volatile.Write(ref _sink, new MessageReceivedEventArgs(frame)));

        Assert.True(
            perFrame <= 2 * perArguments,
            $"{frames:N0} frames allocated {perFrame:N0} bytes; their event arguments account for {2 * perArguments:N0}");

        // The smallest of several, never a single one: see the note above the allocation guards in
        // AcquisitionStatisticsTests.
        static long SmallestReading(Action action)
        {
            var smallest = long.MaxValue;
            for (var reading = 0; reading < 6; reading++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < frames; i++)
                {
                    action();
                }

                smallest = Math.Min(smallest, GC.GetAllocatedBytesForCurrentThread() - before);
            }

            return smallest;
        }

        static void Inert(object? sender, MessageReceivedEventArgs e)
        {
        }
    }

    private static object? _sink;

    private static object? ChannelWaitOf(DaqifiDevice device) => ((InitializationWaits)typeof(DaqifiDevice)
        .GetField("_initializationWaits", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(device)!).PendingChannelWait;

    private static ProbeDevice StreamingProbe()
    {
        var device = new ProbeDevice();
        device.Connect();
        var status = new DaqifiOutMessage { AnalogInPortNum = 2, AnalogInRes = 65535 };
        status.AnalogInPortRange.Add([1.0f, 1.0f]);
        device.PopulateChannelsFromStatus(status);
        foreach (var channel in device.Channels.OfType<IAnalogChannel>())
        {
            channel.SetEnabled(true);
        }

        device.StartStreaming();
        return device;
    }

    private static Func<int> CountSamples(DaqifiDevice device)
    {
        var samples = 0;
        foreach (var channel in device.Channels)
        {
            channel.SampleReceived += (_, _) => samples++;
        }

        return () => samples;
    }

    private static List<DeviceErrorEventArgs> CollectErrors(DaqifiDevice device)
    {
        var errors = new List<DeviceErrorEventArgs>();
        device.ErrorOccurred += (_, e) => errors.Add(e);
        return errors;
    }

    private static void PushFrames(ProbeDevice device, int count)
    {
        for (var i = 1; i <= count; i++)
        {
            device.InvokeStreamMessage(Frame((uint)i * 1000));
        }
    }

    private static DaqifiOutMessage Frame(uint timestamp)
    {
        var frame = new DaqifiOutMessage { MsgTimeStamp = timestamp };
        frame.AnalogInDataFloat.Add([1.0f, 2.0f]);
        return frame;
    }

    private sealed class ProbeDevice() : DaqifiStreamingDevice("TestDevice")
    {
        /// <summary>When set, the override below throws it instead of calling the base.</summary>
        public Exception? OverrideError { get; set; }

        /// <summary>
        /// Takes the frame the way the consumer thread does: what escapes the device here is what
        /// the consumer would catch, dropping the rest of the frame.
        /// </summary>
        public void InvokeStreamMessage(DaqifiOutMessage message)
        {
            try
            {
                OnStreamMessageReceived(message);
            }
            catch (Exception ex)
            {
                RaiseDeviceError(DeviceErrorSource.MessageConsumer, ex);
            }
        }

        public void InvokeDeviceError(Exception error) => RaiseDeviceError(DeviceErrorSource.StreamDecode, error);

        protected override void OnMessageReceived(DaqifiOutMessage message)
        {
            if (OverrideError != null)
            {
                throw OverrideError;
            }

            base.OnMessageReceived(message);
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
        }
    }

    /// <summary>A one-line reply that runs an action the first time its line is read.</summary>
    private sealed class ReplyWithSideEffect(string line, Action onFirstRead) : IReadOnlyList<string>
    {
        private Action? _onFirstRead = onFirstRead;

        public int Count => 1;

        public string this[int index]
        {
            get
            {
                Interlocked.Exchange(ref _onFirstRead, null)?.Invoke();
                return line;
            }
        }

        public IEnumerator<string> GetEnumerator()
        {
            yield return this[0];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class UnwritableStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("write failed");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("write failed");
    }
}
