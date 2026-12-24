using System.IO;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>
/// Direct tests for <see cref="Pic32FirmwareUpdater"/>, the collaborator that sequences a PIC32
/// update and decides how a failed one ends (part of #464).
/// </summary>
/// <remarks>
/// Deliberately NOT a re-run of <c>FirmwareUpdateServiceTests</c> one level down: the facade suite
/// already covers the happy path, targeting, cancellation, the three cleanup outcomes and their
/// recovery guidance, and the readiness probe. What lives here is what the facade does not set up
/// or cannot state cleanly — the device preparation preconditions, the soft-reset recovery's two
/// awkward corners (the reset write itself failing, and there being no handle to reset), the
/// cleanup rule's other half (a flash that is already good must not be re-erased), and the
/// progress contract across the whole run.
/// </remarks>
public class Pic32FirmwareUpdaterTests
{
    private const byte EraseRequest = 0x22;
    private const byte JumpRequest = 0x55;

    private static readonly byte[] VersionOk = [0x01, 0x10];
    private static readonly byte[] EraseAck = [0x01, 0x02];
    private static readonly byte[] ProgramAck = [0x01, 0x03];

    private static readonly byte[][] Records = [[0xA1, 0x01], [0xA1, 0x02]];

    // ---------------------------------------------------------------------------------------
    // Preparing the device
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_WhenTheDeviceIsStreaming_StopsItBeforeForcingTheBootloader()
    {
        // A device that is still pushing stream frames when it is told to reboot into the
        // bootloader is the one case where the caller's own state, not ours, decides whether the
        // handoff is clean — so the updater stops the stream itself rather than assuming.
        var harness = new Harness();
        harness.ScriptHappyPathReads();
        harness.Device.StartStreaming();

        await harness.RunUpdateAsync();

        Assert.False(harness.Device.IsStreaming);
        Assert.Equal("SYSTem:FORceBoot", Assert.Single(harness.Device.SentCommands));
        Assert.Equal(FirmwareUpdateState.Complete, harness.Context.CurrentState);
    }

    [Fact]
    public async Task RunUpdate_WhenTheDeviceIsNotConnected_FailsBeforeSendingForceBoot()
    {
        var harness = new Harness();
        harness.Device.Disconnect();

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync());

        Assert.Equal(FirmwareUpdateState.PreparingDevice, error.FailedState);
        Assert.IsType<InvalidOperationException>(error.InnerException);

        // Nothing was asked of the device and nothing was asked of the bootloader: the run stopped
        // at the precondition.
        Assert.Empty(harness.Device.SentCommands);
        Assert.Empty(harness.Transport.Writes);
        Assert.Contains("connected over USB", error.RecoveryGuidance, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------
    // Choosing the board (#837)
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_WithNoTargetAndASecondBoardInBootloaderMode_ErasesNothing()
    {
        // The whole point of the refusal: a second board already sitting in bootloader mode (a
        // failed earlier update, or a bootloader-only board) must not be erased by an update that
        // never named it. The run has to stop before the erase command goes out.
        var harness = new Harness(new FakeHidDeviceEnumerator([], [
            new HidDeviceInfo(0x04D8, 0x003C, "path-1", null, "DAQiFi Bootloader"),
            new HidDeviceInfo(0x04D8, 0x003C, "path-2", null, "DAQiFi Bootloader")
        ]));

        var error = await Assert.ThrowsAsync<AmbiguousBootloaderTargetException>(
            () => harness.RunUpdateAsync());

        Assert.Equal(["path-1", "path-2"], error.CandidateDevicePaths);
        Assert.Equal(FirmwareUpdateState.WaitingForBootloader, error.FailedState);

        // No HID handle was opened, by either addressing mode, and no bootloader command was
        // written, so neither board was touched. The device itself was still rebooted into the
        // bootloader, which is harmless.
        Assert.Equal(0, harness.Transport.ConnectAttempts);
        Assert.Equal(0, harness.Transport.ConnectByPathAttempts);
        Assert.Empty(harness.Transport.Writes);
        Assert.Equal(FirmwareUpdateState.Failed, harness.Context.CurrentState);
        Assert.DoesNotContain(FirmwareUpdateState.CleaningUp, harness.StateTransitions);
    }

    [Fact]
    public async Task RunUpdate_WithNoTargetAndTheRebootedBoardSlowToAppear_DoesNotTakeTheBoardThatWasThereBefore()
    {
        // The other board is alone in the list for as long as the updated board needs to come back
        // as a bootloader. One candidate is not proof that it is the right one.
        var other = new HidDeviceInfo(0x04D8, 0x003C, "path-other", null, "DAQiFi Bootloader");
        var updated = new HidDeviceInfo(0x04D8, 0x003C, "path-updated", null, "DAQiFi Bootloader");
        var harness = new Harness(new FakeHidDeviceEnumerator([[other], [other]], [other, updated]));
        harness.ScriptHappyPathReads();

        var error = await Assert.ThrowsAsync<AmbiguousBootloaderTargetException>(
            () => harness.RunUpdateAsync());

        Assert.Equal(["path-other", "path-updated"], error.CandidateDevicePaths);
        Assert.Empty(harness.Transport.Writes);
    }

    [Fact]
    public async Task RunUpdate_WithNoTargetAndTheRebootedBoardNeverAppears_LeavesTheOtherBoardAloneAndNamesIt()
    {
        var other = new HidDeviceInfo(0x04D8, 0x003C, "path-other", null, "DAQiFi Bootloader");
        var harness = new Harness(new FakeHidDeviceEnumerator([], [other]));
        harness.Options.WaitingForBootloaderTimeout = TimeSpan.FromMilliseconds(100);
        harness.ScriptHappyPathReads();

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync());

        Assert.Equal(FirmwareUpdateState.WaitingForBootloader, error.FailedState);
        Assert.Contains("path-other", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(harness.Transport.Writes);
    }

    [Fact]
    public async Task RunUpdate_WithNoTargetAndTheFirstScanFails_StillLeavesTheOtherBoardAlone()
    {
        var other = new HidDeviceInfo(0x04D8, 0x003C, "path-other", null, "DAQiFi Bootloader");
        var harness = new Harness(new FailingFirstEnumerator(failures: 1, [other]));
        harness.Options.WaitingForBootloaderTimeout = TimeSpan.FromMilliseconds(100);
        harness.ScriptHappyPathReads();

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync());

        Assert.Equal(FirmwareUpdateState.WaitingForBootloader, error.FailedState);
        Assert.Empty(harness.Transport.Writes);
    }

    [Fact]
    public async Task RunUpdate_WithNoTargetAndNoScanBeforeTheReboot_StopsWithTheBoardStillRunning()
    {
        // Without the list nothing tells the updated board from another one after the reboot.
        var other = new HidDeviceInfo(0x04D8, 0x003C, "path-other", null, "DAQiFi Bootloader");
        var harness = new Harness(new FailingFirstEnumerator(failures: 3, [other]));
        harness.ScriptHappyPathReads();

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync());

        Assert.Equal(FirmwareUpdateState.PreparingDevice, error.FailedState);
        Assert.Contains("was not rebooted", error.InnerException!.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Transport.Writes);
        Assert.DoesNotContain(ScpiMessageProducer.ForceBootloader.Data, harness.Device.SentCommands);
        Assert.True(harness.Device.IsConnected);
    }

    [Fact]
    public async Task RunUpdate_WithNoTargetOnABoardAlreadyInItsBootloader_TakesTheBootloaderThatIsThere()
    {
        // The recovery dialog's case: the bootloader in the list before the run is the board to update.
        var harness = new Harness(new FakeHidDeviceEnumerator(
            [], [new HidDeviceInfo(0x04D8, 0x003C, "path-1", null, "DAQiFi Bootloader")]));
        harness.ScriptHappyPathReads();

        await harness.RunUpdateAsync(device: new BootloaderSessionDevice());

        Assert.Equal(FirmwareUpdateState.Complete, harness.Context.CurrentState);
    }

    // ---------------------------------------------------------------------------------------
    // The soft-reset recovery (#298)
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_WhenTheSoftResetWriteAlsoFails_SurfacesTheOriginalHealthCheckFailure()
    {
        // The recovery is a best-effort attempt to clear a dirty bootloader handle. When it cannot
        // even issue the reset, the caller must still be told what actually went wrong first —
        // reporting the reset's own write error would send them chasing the wrong fault.
        var harness = new Harness();

        var originalFailure = new IOException("Version request write failed.");
        var resetFailure = new IOException("Soft-reset write failed.");
        var scriptedWriteFailures = new Queue<Exception>([originalFailure, resetFailure]);
        harness.Transport.WriteHook = (_, _) => scriptedWriteFailures.Count > 0
            ? Task.FromException(scriptedWriteFailures.Dequeue())
            : Task.CompletedTask;

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync());

        Assert.Same(originalFailure, error.InnerException);
        Assert.Equal(FirmwareUpdateState.Connecting, error.FailedState);
        Assert.DoesNotContain(resetFailure.Message, error.ToString(), StringComparison.Ordinal);

        // Nothing was erased, so this is not a half-flashed device and must not be described as one.
        Assert.DoesNotContain(harness.Transport.Writes, w => w[0] == EraseRequest);
        Assert.DoesNotContain("half-flashed", error.RecoveryGuidance, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunUpdate_WhenTheConnectNeverSucceeded_SkipsTheSoftResetWriteAndStillRecovers()
    {
        // With no handle there is nothing to reset — writing anyway would throw on a dead transport
        // and abandon a recovery that still works, because re-enumerating and reconnecting is the
        // part that actually clears this failure.
        var harness = new Harness();
        for (var i = 0; i < harness.Options.HidConnectRetryCount; i++)
        {
            harness.Transport.ConnectFailures.Enqueue(new IOException("Bootloader handle is held elsewhere."));
        }

        harness.ScriptHappyPathReads();

        await harness.RunUpdateAsync();

        Assert.Equal(FirmwareUpdateState.Complete, harness.Context.CurrentState);

        // Exactly one JMP_TO_APP in the whole run: the one that ends it. A soft-reset write on a
        // transport that never connected would show up as a second.
        Assert.Equal(1, harness.Transport.Writes.Count(w => w[0] == JumpRequest));
    }

    // ---------------------------------------------------------------------------------------
    // How a failed run ends
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_WhenTheJumpBackFails_DoesNotReEraseAFlashThatIsAlreadyGood()
    {
        // The re-erase exists so a half-written flash is never left behind. By JumpingToApplication the
        // image is programmed and CRC-verified — erasing it would destroy a good flash to fix a
        // device that only needs a power cycle.
        var harness = new Harness();
        harness.ScriptHappyPathReads();
        harness.Transport.WriteHook = (data, _) => data[0] == JumpRequest
            ? Task.FromException(new IOException("Bootloader stopped answering."))
            : Task.CompletedTask;

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync());

        Assert.Equal(FirmwareUpdateState.JumpingToApplication, error.FailedState);
        Assert.Equal(1, harness.Transport.Writes.Count(w => w[0] == EraseRequest));
        Assert.DoesNotContain(FirmwareUpdateState.CleaningUp, harness.StateTransitions);
        Assert.DoesNotContain(FirmwareUpdateState.Recovered, harness.StateTransitions);
        Assert.Equal(FirmwareUpdateState.Failed, harness.StateTransitions[^1]);

        // The guidance is the plain per-state advice, not a cleanup verdict in either direction.
        Assert.Contains("Power-cycle the device", error.RecoveryGuidance, StringComparison.Ordinal);
        Assert.DoesNotContain("half-flashed", error.RecoveryGuidance, StringComparison.Ordinal);
        Assert.DoesNotContain("clean bootloader state", error.RecoveryGuidance, StringComparison.Ordinal);

        // Whatever the outcome, the HID handle goes back.
        Assert.False(harness.Transport.IsConnected);
    }

    // ---------------------------------------------------------------------------------------
    // Stopping in ErasingFlash before the erase command is written (#952)
    //
    // The state moves to ErasingFlash, and its observers run, before anything is written to the
    // bootloader. A run that stops in that interval still has its old application in the flash,
    // so the cleanup must leave it alone.
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_WhenAStateObserverThrowsOnErasingFlash_SendsNoEraseAndReportsFlashNotChanged()
    {
        var harness = new Harness();
        harness.ScriptHappyPathReads();
        var observerFailure = new InvalidOperationException("The caller's StateChanged handler threw.");
        harness.Context.StateChanged += (_, args) =>
        {
            if (args.CurrentState == FirmwareUpdateState.ErasingFlash)
            {
                throw observerFailure;
            }
        };

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync());

        harness.AssertStoppedWithTheOldApplicationIntact();
        Assert.Same(observerFailure, error.InnerException);
        Assert.Equal(FirmwareUpdateState.ErasingFlash, error.FailedState);
        Assert.Equal(Pic32FlashCondition.NotChanged, error.FlashCondition);

        // The advice has to match the device: nothing was erased, so nothing "failed to erase"
        // and nothing is half-flashed.
        Assert.Contains("was not changed", error.RecoveryGuidance, StringComparison.Ordinal);
        Assert.DoesNotContain("half-flashed", error.RecoveryGuidance, StringComparison.Ordinal);
        Assert.DoesNotContain("erase failed", error.RecoveryGuidance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunUpdate_WhenTheProgressSinkThrowsOnErasingFlash_SendsNoEraseAndReportsFlashNotChanged()
    {
        var harness = new Harness();
        harness.ScriptHappyPathReads();
        var sinkFailure = new InvalidOperationException("The caller's progress sink threw.");
        var progress = new CallbackProgress(report =>
        {
            if (report.State == FirmwareUpdateState.ErasingFlash)
            {
                throw sinkFailure;
            }
        });

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync(progress));

        harness.AssertStoppedWithTheOldApplicationIntact();
        Assert.Same(sinkFailure, error.InnerException);
        Assert.Equal(Pic32FlashCondition.NotChanged, error.FlashCondition);
    }

    [Fact]
    public async Task RunUpdate_WhenCanceledDuringTheErasingFlashNotification_SendsNoEraseAndStillThrowsCanceled()
    {
        // The cancel a user is most likely to make: the display has just changed to "Erasing" and
        // they want to keep what they have. The token is seen before the first write.
        var harness = new Harness();
        harness.ScriptHappyPathReads();
        using var cts = new CancellationTokenSource();
        harness.Context.StateChanged += (_, args) =>
        {
            if (args.CurrentState == FirmwareUpdateState.ErasingFlash)
            {
                cts.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.RunUpdateAsync(cancellationToken: cts.Token));

        // A cancel throws no FirmwareUpdateException, so the terminal event is the only place the
        // flash condition is reported (#944).
        harness.AssertStoppedWithTheOldApplicationIntact();
    }

    [Fact]
    public async Task RunUpdate_WhenTheEraseWriteItselfThrows_StillReErases()
    {
        // The other side of the line. Once the erase command has been handed to the transport, a
        // write that threw can still have reached the bootloader, so this is a changed flash and
        // the #208 cleanup has to run exactly as before.
        var harness = new Harness();
        harness.Transport.EnqueueRead(VersionOk);
        harness.Transport.EnqueueRead(EraseAck); // the cleanup's re-erase
        var eraseWriteFailures = harness.Options.FlashWriteRetryCount;
        harness.Transport.WriteHook = (data, _) => data[0] == EraseRequest && eraseWriteFailures-- > 0
            ? Task.FromException(new IOException("The erase write failed part-way."))
            : Task.CompletedTask;

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync());

        Assert.Equal(FirmwareUpdateState.ErasingFlash, error.FailedState);
        Assert.Equal(Pic32FlashCondition.CleanBootloader, error.FlashCondition);
        Assert.Contains(FirmwareUpdateState.CleaningUp, harness.StateTransitions);
        Assert.Equal(FirmwareUpdateState.Recovered, harness.Context.CurrentState);
        Assert.Equal(1, harness.Transport.Writes.Count(w => w[0] == EraseRequest));
    }

    [Fact]
    public async Task RunUpdate_AfterARunThatErased_StartsTheFlashRecordOver()
    {
        // The session outlives one update. A record left at EraseSent by the last run would make
        // this run's early stop look like a changed flash, and the cleanup would erase again.
        var harness = new Harness();
        harness.ScriptHappyPathReads();
        await harness.RunUpdateAsync();
        Assert.Equal(Pic32FlashProgress.EraseSent, harness.Session.FlashProgress);

        harness.Context.ResetIfTerminalState();
        harness.Transport.Writes.Clear();
        harness.StateTransitions.Clear();
        harness.ScriptHappyPathReads();
        harness.Context.StateChanged += (_, args) =>
        {
            if (args.CurrentState == FirmwareUpdateState.ErasingFlash)
            {
                throw new InvalidOperationException("The caller's StateChanged handler threw.");
            }
        };

        await Assert.ThrowsAsync<FirmwareUpdateException>(() => harness.RunUpdateAsync());

        harness.AssertStoppedWithTheOldApplicationIntact();
    }

    [Fact]
    public async Task RunUpdate_OnSuccess_ReleasesTheHidHandle()
    {
        // The bootloader handle is exclusive: holding it after the device is back in application
        // mode blocks the next update and any other program that wants the device.
        var harness = new Harness();
        harness.ScriptHappyPathReads();

        await harness.RunUpdateAsync();

        Assert.False(harness.Transport.IsConnected);
        Assert.True(harness.Transport.DisconnectCalls >= 1);
        Assert.True(harness.Device.IsConnected);
    }

    // ---------------------------------------------------------------------------------------
    // What a progress sink sees
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_ReportsProgressThatOnlyEverMovesForward()
    {
        // Each phase writes into its own band and the bands are assigned by hand across two files.
        // A progress bar that jumps backwards mid-flash reads as a fault to the operator, so the
        // whole run is checked here rather than band by band.
        var harness = new Harness();
        harness.ScriptHappyPathReads();

        var reports = new List<FirmwareUpdateProgress>();
        await harness.RunUpdateAsync(new CapturingProgress<FirmwareUpdateProgress>(reports));

        Assert.Equal(0, reports[0].PercentComplete);
        Assert.Equal(100, reports[^1].PercentComplete);
        Assert.Equal(FirmwareUpdateState.Complete, reports[^1].State);

        for (var i = 1; i < reports.Count; i++)
        {
            Assert.True(
                reports[i].PercentComplete >= reports[i - 1].PercentComplete,
                $"Progress went backwards at report {i} ({reports[i - 1].State} " +
                $"{reports[i - 1].PercentComplete}% → {reports[i].State} {reports[i].PercentComplete}%).");
        }
    }

    // ---------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// A PIC32 updater wired to fakes, with the whole flow's collaborators exposed so a test can
    /// script one failure and assert on the rest.
    /// </summary>
    private sealed class Harness
    {
        /// <param name="enumerator">
        /// HID enumeration to search for the bootloader. Defaults to one bootloader on
        /// <c>path-1</c> that is there only while the board is out of application mode, the
        /// ordinary single-board bench; a test passes its own to set up a second board (#837).
        /// </param>
        internal Harness(IHidDeviceEnumerator? enumerator = null)
        {
            Options = new FirmwareUpdateServiceOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(5),
                PreparingDeviceTimeout = TimeSpan.FromSeconds(5),
                WaitingForBootloaderTimeout = TimeSpan.FromSeconds(5),
                ConnectingTimeout = TimeSpan.FromSeconds(5),
                ErasingFlashTimeout = TimeSpan.FromSeconds(5),
                ProgrammingTimeout = TimeSpan.FromSeconds(5),
                VerifyingTimeout = TimeSpan.FromSeconds(5),
                JumpingToApplicationTimeout = TimeSpan.FromSeconds(5),
                BootloaderResponseTimeout = TimeSpan.FromMilliseconds(250),
                PostForceBootDelay = TimeSpan.FromMilliseconds(1),
                HidConnectRetryDelay = TimeSpan.FromMilliseconds(1),
                FlashWriteRetryDelay = TimeSpan.FromMilliseconds(1),

                // The fake device does not reproduce the macOS USB CDC re-enumeration race, so the
                // stale-handle dance would be pure latency here.
                PostReconnectStaleHandleDelay = TimeSpan.Zero
            };

            Context = new FirmwareUpdateContext(eventSender: new object(), NullLogger.Instance, Options);
            Context.StateChanged += (_, args) =>
            {
                StateTransitions.Add(args.CurrentState);
                FlashConditions.Add(args.FlashCondition);
            };

            Session = new Pic32BootloaderSession(
                Context,
                Transport,
                Protocol,
                enumerator ?? new RebootedBoardEnumerator(Device),
                new FakeUsbLocationProvider(new Dictionary<string, string>()));

            Context.WaitingForBootloaderTimeoutDetailProvider = Session.DescribeBootloaderSearch;
            Updater = new Pic32FirmwareUpdater(Context, Session);
        }

        internal FirmwareUpdateServiceOptions Options { get; }

        internal FirmwareUpdateContext Context { get; }

        internal FakeStreamingDevice Device { get; } = new("COM3");

        internal FakeHidTransport Transport { get; } = new();

        internal FakeBootloaderProtocol Protocol { get; } = new(Records);

        internal Pic32BootloaderSession Session { get; }

        internal Pic32FirmwareUpdater Updater { get; }

        internal List<FirmwareUpdateState> StateTransitions { get; } = [];

        /// <summary>The flash condition each state change carried, in order.</summary>
        internal List<Pic32FlashCondition?> FlashConditions { get; } = [];

        /// <summary>
        /// The whole of what "the run stopped ahead of the erase" has to mean (#952): no erase
        /// command reached the bootloader, no cleanup ran, and the run ended in
        /// <see cref="FirmwareUpdateState.Failed"/> saying the flash was not changed.
        /// </summary>
        internal void AssertStoppedWithTheOldApplicationIntact()
        {
            Assert.DoesNotContain(Transport.Writes, w => w[0] == EraseRequest);
            Assert.Equal(Pic32FlashProgress.NotChanged, Session.FlashProgress);
            Assert.DoesNotContain(FirmwareUpdateState.CleaningUp, StateTransitions);
            Assert.DoesNotContain(FirmwareUpdateState.Recovered, StateTransitions);
            Assert.Equal(FirmwareUpdateState.Failed, Context.CurrentState);
            Assert.Equal(FirmwareUpdateState.Failed, StateTransitions[^1]);
            Assert.Equal(Pic32FlashCondition.NotChanged, FlashConditions[^1]);
        }

        /// <summary>
        /// Queues the HID responses a clean run consumes: the connect health check, the erase
        /// acknowledgment, one acknowledgment per record, and — because this image has no CRC
        /// regions — the liveness version read the verify step substitutes for a checksum.
        /// </summary>
        internal void ScriptHappyPathReads()
        {
            Transport.EnqueueRead(VersionOk);
            Transport.EnqueueRead(EraseAck);
            foreach (var _ in Records)
            {
                Transport.EnqueueRead(ProgramAck);
            }

            Transport.EnqueueRead(VersionOk);
        }

        internal Task RunUpdateAsync(
            IProgress<FirmwareUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default,
            IStreamingDevice? device = null)
        {
            return Updater.RunUpdateAsync(
                device ?? Device,
                Records,
                crcRegions: [],
                totalBytes: Records.Sum(r => (long)r.Length),
                progress,
                targetDevicePath: null,
                targetLocationKey: null,
                cancellationToken);
        }
    }

    /// <summary>Fails the first scans, as a HID backend that is busy, and then lists the devices.</summary>
    private sealed class FailingFirstEnumerator(int failures, IReadOnlyList<HidDeviceInfo> devices) : IHidDeviceEnumerator
    {
        private int _failures = failures;

        public Task<IReadOnlyList<HidDeviceInfo>> EnumerateAsync(
            int? vendorId = null,
            int? productId = null,
            CancellationToken cancellationToken = default)
        {
            return _failures-- > 0
                ? Task.FromException<IReadOnlyList<HidDeviceInfo>>(new IOException("HID scan failed."))
                : Task.FromResult(devices);
        }
    }

    /// <summary>
    /// One board: its bootloader is in the HID list only while its serial connection is gone.
    /// </summary>
    private sealed class RebootedBoardEnumerator(FakeStreamingDevice board) : IHidDeviceEnumerator
    {
        public Task<IReadOnlyList<HidDeviceInfo>> EnumerateAsync(
            int? vendorId = null,
            int? productId = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<HidDeviceInfo>>(board.IsConnected
                ? []
                : [new HidDeviceInfo(0x04D8, 0x003C, "path-1", "SN-1", "DAQiFi Bootloader")]);
        }
    }

    /// <summary>
    /// A progress sink that runs the callback on the reporting thread, as a caller's own
    /// <see cref="IProgress{T}"/> implementation can. <see cref="Progress{T}"/> would post it.
    /// </summary>
    private sealed class CallbackProgress(Action<FirmwareUpdateProgress> onReport)
        : IProgress<FirmwareUpdateProgress>
    {
        public void Report(FirmwareUpdateProgress value) => onReport(value);
    }
}
