using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Tests.TestSupport;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The SD log start's refusal check (#1086) and the channel set it records and commands (#1100).
/// </summary>
public partial class SdCardOperationsCollaboratorTests
{
    private const string StartAt100Hz = "SYSTem:StartStreamData 100";
    private const string ExecutionError = "-200,\"Execution error\"";

    /// <summary>A host whose device queues <paramref name="error"/> when the log start reaches it.</summary>
    private static FakeHost HostThatRefusesTheStart(string error = ExecutionError)
    {
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        host.AfterSend = data =>
        {
            if (data == StartAt100Hz)
            {
                host.QueuedErrors.Add(error);
            }
        };
        return host;
    }

    #region Refusal (#1086)

    [Fact]
    public async Task StartSdCardLoggingAsync_DeviceQueuesAnErrorForTheStart_ThrowsAndEndsTheSession()
    {
        // #1086: nothing in the start is answered, so a refused start used to return a recording
        // and leave IsLoggingToSdCard true while the card recorded nothing.
        var host = HostThatRefusesTheStart();
        var ops = new SdCardOperations(host);

        var refused = await Assert.ThrowsAsync<SdCardLogStartRefusedException>(
            () => ops.StartSdCardLoggingAsync("exists.bin"));

        Assert.Equal("exists.bin", refused.FileName);
        Assert.Equal(new[] { ExecutionError }, refused.RawDeviceResponse);
        Assert.Equal(ExecutionError, refused.LastScpiError);
        Assert.Contains("exists.bin", refused.Message, StringComparison.Ordinal);
        Assert.Contains(ExecutionError, refused.Message, StringComparison.Ordinal);

        // The start went out, the queue was read after it, and the cleanup of #941 put the device
        // back: the session is over and the card is free for the other SD operations again.
        var calls = host.Calls;
        var start = calls.ToList().IndexOf("send:" + StartAt100Hz);
        Assert.True(start > 0);
        Assert.Equal("drain", calls[start + 1]);
        Assert.Equal(StopSequence, calls.Skip(start + 2));
        Assert.False(host.IsLoggingToSdCard);
        Assert.False(host.IsStreaming);

        host.EnqueueResponse(NoErrorTerminator);
        await ops.GetSdCardFilesAsync();
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_RefusedWhileALiveStreamRan_ResumesTheLiveStream()
    {
        // The cleanup's stop also silenced the live stream that ran before the start. As with a
        // failed send, it is resumed, so its consumer does not go quiet with no error (#533).
        var host = HostThatRefusesTheStart();
        host.IsStreaming = true;
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardLogStartRefusedException>(() => ops.StartSdCardLoggingAsync("data.bin"));

        Assert.Equal(1, host.StartStreamingCallCount);
        Assert.False(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_ErrorLeftByAnEarlierCommand_IsReadBeforeTheStartAndDoesNotFailIt()
    {
        // The queue is emptied before the first command, so an entry an earlier command left is
        // not taken for a refusal of this start.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        host.QueuedErrors.Add("-113,\"Undefined header\"");
        var ops = new SdCardOperations(host);

        var recording = await ops.StartSdCardLoggingAsync("data.bin");

        Assert.Equal("data.bin", recording.FileName);
        Assert.Equal("drain", host.Calls[0]);
        Assert.Equal("drain", host.Calls[^1]);
        Assert.True(host.IsLoggingToSdCard);
        Assert.DoesNotContain("send:" + StopStreaming, host.Calls);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_WhileALiveStreamRuns_StopsItAndEmptiesTheQueueBeforeTheStart()
    {
        // A text exchange during a live stream would misframe its frames, so the stream is stopped
        // first; then an error an earlier command left is read off and not blamed on the start.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider(), IsStreaming = true };
        host.QueuedErrors.Add("-113,\"Undefined header\"");
        var ops = new SdCardOperations(host);

        var recording = await ops.StartSdCardLoggingAsync("data.bin");

        Assert.Equal("data.bin", recording.FileName);
        Assert.Equal(new[] { "send:" + StopStreaming, "drain" }, host.Calls.Take(2));
        Assert.True(host.IsLoggingToSdCard);
        Assert.Equal(0, host.StartStreamingCallCount);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_ReadAfterTheStart_WaitsLongForItsFirstReply()
    {
        // The device answers nothing until the start has finished, and the start waits up to
        // seconds for the card, so the usual one-second wait would miss the refusal.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);

        await ops.StartSdCardLoggingAsync("data.bin");

        Assert.Equal(new TimeSpan?[] { null, null, TimeSpan.FromSeconds(15) }, host.DrainFirstResponseTimeouts);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_QueueCannotBeRead_FailsUnconfirmedAndEndsTheSession()
    {
        // A start that cannot be confirmed is not reported as a recording: the caller would show
        // an active log while the card may record nothing.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        host.AfterSend = data =>
        {
            if (data == StartAt100Hz)
            {
                host.ThrowOnDrain = new IOException("no reply");
            }
        };
        var ops = new SdCardOperations(host);

        var unconfirmed = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => ops.StartSdCardLoggingAsync("data.bin"));

        Assert.Equal(StartAt100Hz, unconfirmed.Command);
        Assert.Contains("send:" + StartAt100Hz, host.Calls);
        Assert.Equal(StopSequence, host.Calls.Skip(host.Calls.Count - StopSequence.Length));
        Assert.False(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_DeviceTakesTheRefusalButItsReplyIsLost_FailsUnconfirmed()
    {
        // The device answers the first read after the start, taking its only entry, the refusal,
        // off the queue; the reply is lost. The second read finds the queue empty, which proves
        // nothing about the first, so the start is not reported as a recording.
        var host = HostThatRefusesTheStart();
        host.DrainsThatEmptyTheQueueAndLoseTheReply.Add(3);
        var ops = new SdCardOperations(host);

        var unconfirmed = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => ops.StartSdCardLoggingAsync("data.bin"));

        Assert.IsNotType<SdCardLogStartRefusedException>(unconfirmed);
        Assert.Equal(StartAt100Hz, unconfirmed.Command);
        Assert.Equal(4, host.DrainCaps.Count);
        Assert.Equal(StopSequence, host.Calls.Skip(host.Calls.Count - StopSequence.Length));
        Assert.False(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_QueueCannotBeEmptiedBeforeTheStart_SendsNoStartAndResumesTheLiveStream()
    {
        // An earlier error the reads before the start never get past would be read after the start
        // and blamed on it, stopping a valid recording. So no SD command goes out at all.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider(), IsStreaming = true };
        host.QueuedErrors.Add("-113,\"Undefined header\"");
        host.DrainsThatStopEarly.Add(1);
        host.DrainsThatStopEarly.Add(2);
        var ops = new SdCardOperations(host);

        var unconfirmed = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => ops.StartSdCardLoggingAsync("data.bin"));

        Assert.Equal(StartAt100Hz, unconfirmed.Command);

        // The live stream is stopped, the two reads fail, the stop sequence puts the device back,
        // and the live stream is resumed: no SD configuration and no SD start in between.
        var expected = new[] { "send:" + StopStreaming, "drain", "drain" }
            .Concat(StopSequence)
            .Append("send:" + StartAt100Hz);
        Assert.Equal(expected, host.Calls);
        Assert.Equal(1, host.StartStreamingCallCount);
        Assert.False(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_DeviceTakesTheRefusalOfTheFileNameButItsReplyIsLost_SendsNoStart()
    {
        // The device still holds the name of the last log, and the start would empty that file. The
        // second read finds the queue empty, which proves nothing about the first.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        host.AfterSend = data =>
        {
            if (data.StartsWith("SYSTem:STORage:SD:FILE", StringComparison.Ordinal))
            {
                host.QueuedErrors.Add(ExecutionError);
            }
        };
        host.DrainsThatEmptyTheQueueAndLoseTheReply.Add(2);
        var ops = new SdCardOperations(host);

        var notSent = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => ops.StartSdCardLoggingAsync("data.bin"));

        Assert.IsNotType<SdCardLogStartRefusedException>(notSent);
        Assert.Equal(StartAt100Hz, notSent.Command);
        Assert.DoesNotContain("send:" + StartAt100Hz, host.Calls);
        Assert.Equal(StopSequence, host.Calls.Skip(host.Calls.Count - StopSequence.Length));
        Assert.False(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_ReadAfterTheStartGetsNoReplyTwice_FailsUnconfirmed()
    {
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        host.DrainsThatStopEarly.Add(3);
        host.DrainsThatStopEarly.Add(4);
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => ops.StartSdCardLoggingAsync("data.bin"));

        Assert.Equal(4, host.DrainCaps.Count);
        Assert.False(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_ReplyGoesMissingThenTheRefusalIsRead_ThrowsTheRefusal()
    {
        // The read is asked again when its reply goes missing, and the second read finds the
        // refusal the first one missed.
        var host = HostThatRefusesTheStart();
        host.DrainsThatStopEarly.Add(3);
        var ops = new SdCardOperations(host);

        var refused = await Assert.ThrowsAsync<SdCardLogStartRefusedException>(
            () => ops.StartSdCardLoggingAsync("data.bin"));

        Assert.Equal(new[] { ExecutionError }, refused.RawDeviceResponse);
        Assert.Equal(new TimeSpan?[] { null, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15) }, host.DrainFirstResponseTimeouts);
        Assert.False(host.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_BeforeTheStartReplyGoesMissing_EmptiesTheQueueOnTheSecondRead()
    {
        // An error an earlier command left must not survive a missing reply and be blamed on the
        // start.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        host.QueuedErrors.Add("-113,\"Undefined header\"");
        host.DrainsThatStopEarly.Add(1);
        var ops = new SdCardOperations(host);

        await ops.StartSdCardLoggingAsync("data.bin");

        Assert.Equal(new[] { "drain", "drain" }, host.Calls.Take(2));
        Assert.True(host.IsLoggingToSdCard);
    }

    #endregion

    #region Channel set and digital port enable (#1100)

    [Fact]
    public async Task StartSdCardLoggingAsync_ReturnsTheEnabledChannelsAndEnablesTheDigitalPort()
    {
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        foreach (var number in new[] { 5, 0, 2 })
        {
            var analog = new AnalogChannel(number);
            analog.SetEnabled(number != 0);
            host.Channels.Add(analog);
        }

        foreach (var number in new[] { 3, 1, 0 })
        {
            var digital = new DigitalChannel(number);
            digital.SetEnabled(number != 1);
            host.Channels.Add(digital);
        }

        var ops = new SdCardOperations(host);

        var recording = await ops.StartSdCardLoggingAsync("data.bin");

        Assert.Equal(new[] { 2, 5 }, recording.AnalogChannelNumbers);
        Assert.Equal(new[] { 0, 3 }, recording.DigitalChannelNumbers);

        // Set after the stream is routed to the card and before the start, so the start records
        // the inputs and the port as Core has them, not as an earlier session or a second client
        // left them.
        var sends = host.Calls.Where(c => c.StartsWith("send:", StringComparison.Ordinal)).ToList();
        Assert.Equal("send:ENAble:VOLTage:DC 36", sends[^3]);
        Assert.Equal("send:DIO:PORt:ENAble 1", sends[^2]);
        Assert.Equal("send:" + StartAt100Hz, sends[^1]);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_ChannelChangeGoesOutBeforeTheStart_IsInTheRecording()
    {
        // The set is read once the start is recorded, so a change that reached the device before
        // the start is in it, and the log's values are not mapped to too few channels.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        var ai0 = new AnalogChannel(0);
        ai0.SetEnabled(true);
        var ai1 = new AnalogChannel(1);
        host.Channels.Add(ai0);
        host.Channels.Add(ai1);
        host.Channels.Add(new DigitalChannel(0));
        host.AfterSend = data =>
        {
            if (data.StartsWith("DIO:PORt:ENAble", StringComparison.Ordinal))
            {
                ai1.SetEnabled(true);
            }
        };
        var ops = new SdCardOperations(host);

        var recording = await ops.StartSdCardLoggingAsync("data.bin");

        Assert.Equal(new[] { 0, 1 }, recording.AnalogChannelNumbers);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_NoDigitalChannelEnabled_DisablesTheDigitalPort()
    {
        // The device would otherwise record the port when an earlier session left it enabled.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        var analog = new AnalogChannel(5);
        analog.SetEnabled(true);
        host.Channels.Add(analog);
        host.Channels.Add(new DigitalChannel(0));
        var ops = new SdCardOperations(host);

        var recording = await ops.StartSdCardLoggingAsync("data.bin");

        Assert.Equal(new[] { 5 }, recording.AnalogChannelNumbers);
        Assert.Empty(recording.DigitalChannelNumbers);
        var sends = host.Calls.Where(c => c.StartsWith("send:", StringComparison.Ordinal)).ToList();
        Assert.Equal("send:DIO:PORt:ENAble 0", sends[^2]);
        Assert.Equal("send:" + StartAt100Hz, sends[^1]);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_DeviceHasDescribedNoDigitalChannel_SendsNoPortEnable()
    {
        // Nothing to set it from: a device that has not described its channels yet.
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);

        var recording = await ops.StartSdCardLoggingAsync("data.bin");

        Assert.Empty(recording.AnalogChannelNumbers);
        Assert.Empty(recording.DigitalChannelNumbers);
        Assert.DoesNotContain(host.Calls, c => c.StartsWith("send:DIO:PORt:ENAble", StringComparison.Ordinal));
    }

    #endregion
}
