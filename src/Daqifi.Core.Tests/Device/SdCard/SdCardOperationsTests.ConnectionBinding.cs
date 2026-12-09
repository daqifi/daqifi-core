using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// List, delete, storage query and CRC change are bound to the connection they started on, as
/// the download is (#1135): a drop ends them at once with <see cref="DeviceNotConnectedException"/>,
/// and a board that replaces the original mid-call is sent nothing, its stream included (#1151).
/// </summary>
public partial class SdCardOperationsTests
{
    /// <summary>The SD operations bound to their connection, by name, for the theories below.</summary>
    public static TheoryData<string> BoundSdOperations => new() { "list", "delete", "storage", "crc" };

    /// <summary>The command each operation is parked on for the drop tests: the one that does its work.</summary>
    private static string WorkCommandOf(string operation) => operation switch
    {
        "list" => ScpiMessageProducer.GetSdFileList.Data,
        "delete" => ScpiMessageProducer.DeleteSdFile("data.bin").Data,
        "storage" => ScpiMessageProducer.GetSdSpace.Data,
        "crc" => ScpiMessageProducer.SetSdCrcProtection(true).Data,
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private static Task RunBoundSdOperation(DaqifiStreamingDevice device, string operation) => operation switch
    {
        "list" => device.GetSdCardFilesAsync(),
        "delete" => device.DeleteSdCardFileAsync("data.bin"),
        "storage" => device.GetSdCardStorageAsync(),
        "crc" => device.SetSdCardCrcProtectionAsync(true),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    /// <summary>
    /// A USB Nyquist on firmware v3.9.0 whose canned reply answers every one of these operations
    /// successfully: a listing with its end marker, the storage figures, and the card's identity
    /// with CRC on.
    /// </summary>
    private static void PrepareForBoundSdOperations(TestableSdCardStreamingDevice device)
    {
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            FirmwareVersion = "3.9.0",
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.CannedTextResponse = new()
        {
            "Daq/other.bin",
            "__END_OF_LIST__ OK",
            "7797608448,7798738944",
            "3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0",
            "0",
        };
    }

    [Theory]
    [MemberData(nameof(BoundSdOperations))]
    public async Task BoundSdOperation_WhenTheConnectionIsLostMidExchange_FailsAtOnceAsNotConnected(string operation)
    {
        // #1151: the device stops answering mid-exchange and the link is reported dropped. The
        // operation used to wait out its exchange (here, the park's 20 s) and then carry on; it
        // must end at once with the typed lost-connection error.
        var transport = new DiscardingTransport();
        var device = new ParkingSdCardDevice(transport);
        PrepareForBoundSdOperations(device);
        device.Connect();
        device.ParkOn = WorkCommandOf(operation);

        // On the pool: the canned exchange runs synchronously, so the park would block the test.
        var run = Task.Run(() => RunBoundSdOperation(device, operation));
        Assert.True(device.Parked.Wait(TimeSpan.FromSeconds(30)), "the operation never reached the park.");

        var sw = Stopwatch.StartNew();
        transport.SimulateDrop();
        var winner = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));
        sw.Stop();

        Assert.Same(run, winner);
        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => run);
        Assert.True(sw.Elapsed < ConnectionLossBound,
            $"the {operation} took {sw.ElapsedMilliseconds} ms to fail after the connection was lost.");
        Assert.Equal(DeviceState.Lost, device.State);
    }

    [Theory]
    [MemberData(nameof(BoundSdOperations))]
    public async Task BoundSdOperation_WhenTheCallerCancelsMidExchange_ReportsCancellation(string operation)
    {
        // The connection's signal is linked to the caller's token, not in place of it: the
        // caller's own cancellation is still reported as cancellation.
        var transport = new DiscardingTransport();
        var device = new ParkingSdCardDevice(transport);
        PrepareForBoundSdOperations(device);
        device.Connect();
        device.ParkOn = WorkCommandOf(operation);
        using var cts = new CancellationTokenSource();

        var run = operation switch
        {
            "list" => Task.Run(() => (Task)device.GetSdCardFilesAsync(cts.Token)),
            "delete" => Task.Run(() => device.DeleteSdCardFileAsync("data.bin", cts.Token)),
            "storage" => Task.Run(() => (Task)device.GetSdCardStorageAsync(cts.Token)),
            _ => Task.Run(() => (Task)device.SetSdCardCrcProtectionAsync(true, cts.Token)),
        };
        Assert.True(device.Parked.Wait(TimeSpan.FromSeconds(30)), "the operation never reached the park.");
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(DeviceState.Connected, device.State);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WhenTheBoardReconnectsAfterTheDefensiveStop_SendsTheReplacementNoDelete()
    {
        // #1151, reproduced in owner review on #1138: the connection ends and a board comes back
        // right after the delete's defensive stream stop. The replacement used to get the DELete.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        PrepareForBoundSdOperations(device);
        device.Connect();
        var replacement = ReconnectAfter(device, ScpiMessageProducer.StopStreamingCommand);

        await Assert.ThrowsAsync<DeviceNotConnectedException>(
            () => device.DeleteSdCardFileAsync("data.bin").WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(replacement.WasReplaced, "the board never reconnected, so the test proves nothing.");
        Assert.Equal(DeviceState.Connected, device.State);
        Assert.Empty(replacement.SentToReplacement());
    }

    [Theory]
    [MemberData(nameof(BoundSdOperations))]
    public async Task BoundSdOperation_WhenTheBoardReconnectsAfterTheDefensiveStop_DoesNotResumeTheStreamOnTheReplacement(string operation)
    {
        // #1151: a stream the operation paused belonged to the board that went away. The board
        // that replaced it was never asked to stream, so the operation's restore must not start it.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        PrepareForBoundSdOperations(device);
        device.Connect();
        device.StartStreaming();
        Assert.True(device.IsStreaming);
        var replacement = ReconnectAfter(device, ScpiMessageProducer.StopStreamingCommand);

        await Assert.ThrowsAsync<DeviceNotConnectedException>(
            () => RunBoundSdOperation(device, operation).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(replacement.WasReplaced, "the board never reconnected, so the test proves nothing.");
        Assert.False(device.IsStreaming);
        Assert.Empty(replacement.SentToReplacement());
    }

    [Theory]
    [InlineData("list", 9)]
    [InlineData("delete", 9)]
    [InlineData("storage", 9)]
    [InlineData("crc", 6)]
    public async Task BoundSdOperation_WhenTheBoardReconnectsAfterAnyOfItsCommands_SendsNothingMoreToTheReplacement(string operation, int commands)
    {
        // #1151: the reconnect is swept across every command a streaming USB operation sends,
        // the way #1135 swept the download's. Whatever the operation reports, the replacement is
        // sent nothing and its stream is not started.
        for (var reconnectAfter = 1; reconnectAfter <= commands; reconnectAfter++)
        {
            var device = new TestableSdCardStreamingDevice("TestDevice");
            PrepareForBoundSdOperations(device);
            device.Connect();
            device.StartStreaming();
            var replacement = ReconnectAfterSends(device, reconnectAfter);

            Exception? failure = null;
            try
            {
                await RunBoundSdOperation(device, operation).WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            Assert.True(replacement.WasReplaced,
                $"the {operation} sent fewer than {reconnectAfter} commands, so the test proves nothing.");
            Assert.True(replacement.SentToReplacement().Count == 0,
                $"after a reconnect following command {reconnectAfter} ({replacement.LastBeforeReconnect}), the {operation} sent the replacement: "
                + string.Join(", ", replacement.SentToReplacement()));
            Assert.False(device.IsStreaming, $"the {operation} resumed a stream on the replacement after command {reconnectAfter}.");
            if (reconnectAfter < commands)
            {
                // Replaced before the operation finished, its restore included (Codex review on
                // #1167): no result from the old card is returned, and none lands in the cache
                // the new connection reads.
                Assert.True(failure is DeviceNotConnectedException,
                    $"after a reconnect following command {reconnectAfter} ({replacement.LastBeforeReconnect}), the {operation} ended with {failure?.GetType().Name ?? "success"}.");
                Assert.Empty(device.SdCardFiles);
            }
            else if (failure != null)
            {
                // The last command is the stream restart in the operation's finally, sent after
                // its result: the result stands, or the lost connection is reported.
                Assert.IsType<DeviceNotConnectedException>(failure);
            }
        }
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenTheBoardIsReplacedDuringTheRestore_DoesNotPublishTheOldListing()
    {
        // Codex review on #1167: a listing of the original card completed, and the board was
        // replaced right after the restore's SD:ENAble 0. The rest of the restore was skipped, but
        // the call still succeeded and put original.bin in SdCardFiles for the new connection.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        PrepareForBoundSdOperations(device);
        device.CannedTextResponse = new() { "Daq/original.bin", "__END_OF_LIST__ OK" };
        device.Connect();
        var replacement = ReconnectAfter(device, ScpiMessageProducer.DisableStorageSd.Data);

        await Assert.ThrowsAsync<DeviceNotConnectedException>(
            () => device.GetSdCardFilesAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(replacement.WasReplaced, "the board never reconnected, so the test proves nothing.");
        Assert.Contains(device.SentMessages.Take(replacement.ReplacedAt), m => m.Data == ScpiMessageProducer.GetSdFileList.Data);
        Assert.Empty(device.SdCardFiles);
        Assert.Empty(replacement.SentToReplacement());
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenTheBoardStaysUp_StillPublishesTheListing()
    {
        // The control for the test above: the same exchange with no reconnect is cached as before.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        PrepareForBoundSdOperations(device);
        device.CannedTextResponse = new() { "Daq/original.bin", "__END_OF_LIST__ OK" };
        device.Connect();

        var files = await device.GetSdCardFilesAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(files);
        Assert.Single(device.SdCardFiles);
    }

    [Fact]
    public async Task SetSdCardCrcProtectionAsync_QueuedBehindAnotherOperationAcrossAReconnect_SendsTheReplacementNothing()
    {
        // Codex review on #1167: the change waited for the exclusive lock before it bound itself
        // to a connection, so a call made on board A and queued behind another operation while A
        // was replaced sent SD:PROTect 1 to board B. It is bound at the call now.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        PrepareForBoundSdOperations(device);
        device.Connect();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = device.RunExclusiveAsync(async _ =>
        {
            holding.SetResult();
            await release.Task;
        });
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var change = device.SetSdCardCrcProtectionAsync(true);
        Assert.False(change.IsCompleted);
        device.Disconnect();
        device.Connect();
        var replacedAt = device.SentMessages.Count;
        release.SetResult();
        await holder.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => change.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(DeviceState.Connected, device.State);
        Assert.Empty(device.SentMessages.Skip(replacedAt));
    }

    [Fact]
    public async Task SetSdCardCrcProtectionAsync_WhenTheBoardIsReplacedAfterTheFinalReadback_DoesNotReportApplied()
    {
        // Codex review on #1167: the board was replaced right after the change's final
        // SD:INFO? query, and the call still returned Applied from the original card's reply,
        // though the card now connected was never checked.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        PrepareForBoundSdOperations(device);
        device.Connect();
        var replacement = ReconnectAfter(device, ScpiMessageProducer.GetSdCardInfo.Data);

        await Assert.ThrowsAsync<DeviceNotConnectedException>(
            () => device.SetSdCardCrcProtectionAsync(true).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.True(replacement.WasReplaced, "the board never reconnected, so the test proves nothing.");
        Assert.Equal(DeviceState.Connected, device.State);
        Assert.Empty(replacement.SentToReplacement());
    }

    [Fact]
    public async Task SetSdCardCrcProtectionAsync_WhenTheBoardStaysUpThroughTheFinalReadback_ReportsApplied()
    {
        // The control for the test above: the same readback with no reconnect is Applied.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        PrepareForBoundSdOperations(device);
        device.Connect();

        var result = await device.SetSdCardCrcProtectionAsync(true).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(SdCardCrcProtectionResult.Applied, result);
        Assert.Contains(device.SentMessages, m => m.Data == ScpiMessageProducer.GetSdCardInfo.Data);
    }

    /// <summary>Records what an operation sends after its board was replaced.</summary>
    private sealed class ReplacementRecorder
    {
        public bool WasReplaced { get; set; }

        public int ReplacedAt { get; set; }

        public string? LastBeforeReconnect { get; set; }

        public required TestableSdCardStreamingDevice Device { get; init; }

        public IReadOnlyList<string> SentToReplacement() =>
            WasReplaced ? Device.SentMessages.Skip(ReplacedAt).Select(m => m.Data).ToList() : Array.Empty<string>();
    }

    /// <summary>Disconnects and reconnects <paramref name="device"/> right after it sends <paramref name="command"/>.</summary>
    private static ReplacementRecorder ReconnectAfter(TestableSdCardStreamingDevice device, string command)
    {
        var recorder = new ReplacementRecorder { Device = device };
        var reconnecting = false;
        device.AfterSend = sent =>
        {
            if (reconnecting || recorder.WasReplaced || sent != command)
            {
                return;
            }

            reconnecting = true;
            recorder.LastBeforeReconnect = sent;
            device.Disconnect();
            device.Connect();
            recorder.ReplacedAt = device.SentMessages.Count;
            recorder.WasReplaced = true;
        };
        return recorder;
    }

    /// <summary>Disconnects and reconnects <paramref name="device"/> right after its <paramref name="sends"/>th send from now.</summary>
    private static ReplacementRecorder ReconnectAfterSends(TestableSdCardStreamingDevice device, int sends)
    {
        var recorder = new ReplacementRecorder { Device = device };
        var reconnecting = false;
        var seen = 0;
        device.AfterSend = sent =>
        {
            if (reconnecting || recorder.WasReplaced || ++seen != sends)
            {
                return;
            }

            reconnecting = true;
            recorder.LastBeforeReconnect = sent;
            device.Disconnect();
            device.Connect();
            recorder.ReplacedAt = device.SentMessages.Count;
            recorder.WasReplaced = true;
        };
        return recorder;
    }

    /// <summary>
    /// A canned SD device on a real transport whose exchange for <see cref="ParkOn"/> waits for a
    /// reply that never comes, as a real exchange on a dead link does, until its token is cancelled
    /// (or 20 s pass, so a test that fails does not leak a parked thread forever).
    /// </summary>
    private sealed class ParkingSdCardDevice(DiscardingTransport transport)
        : TestableSdCardStreamingDevice("TestDevice", transport)
    {
        /// <summary>The command whose exchange parks; cleared once it has.</summary>
        public string? ParkOn { get; set; }

        /// <summary>Set once the exchange is parked.</summary>
        public ManualResetEventSlim Parked { get; } = new();

        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            return base.ExecuteTextCommandAsync(
                () =>
                {
                    var before = SentMessages.Count;
                    setupAction();
                    if (ParkOn is { } park && SentMessages.Skip(before).Any(m => m.Data == park))
                    {
                        ParkOn = null;
                        Parked.Set();
                        Task.Delay(TimeSpan.FromSeconds(20), cancellationToken).GetAwaiter().GetResult();
                    }
                },
                responseTimeout,
                completionTimeout,
                prepareAsync,
                finalizeAsync,
                keepBlankLines,
                cancellationToken);
        }
    }
}
