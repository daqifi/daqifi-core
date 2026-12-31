using System.Diagnostics;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Firmware;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>
/// The WiFi update confirms the USB-to-WINC bridge with the device instead of waiting a fixed time
/// (issue #879): it reads <c>SYSTem:ERRor?</c> after each <c>LAN:APPLY</c>, sends the apply again
/// while the firmware refuses it with <c>-200</c>, waits for the console to go quiet before it
/// starts the flash tool, and confirms the exit the same way after a failure.
/// </summary>
public class WifiModuleUpdaterBridgeConfirmationTests : IDisposable
{
    private const string SuccessMarker = "Operation completed successfully";
    private const string TestFirmwareVersion = "19.7.7";

    /// <summary>
    /// A budget the test lets run out. The first steps of the update still have to fit in it, so it
    /// is longer than a busy runner holds them up.
    /// </summary>
    private static readonly TimeSpan BudgetThatRunsOut = TimeSpan.FromSeconds(1);

    /// <summary>A pause the code must not wait out. Code that does fails the test on <see cref="HangGuard"/>.</summary>
    private static readonly TimeSpan LongerThanTheTest = TimeSpan.FromMinutes(10);

    /// <summary>Fails a test that hangs. Not a claim about how fast the code is.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly string FwUpdate = ScpiMessageProducer.SetLanFirmwareUpdateMode.Data;
    private static readonly string Apply = ScpiMessageProducer.ApplyNetworkLan.Data;
    private static readonly string ErrorQuery = ScpiMessageProducer.GetSystemError.Data;
    private static readonly string TransparentOff = ScpiMessageProducer.SetUsbTransparencyMode(false).Data;
    private static readonly string RebootCommand = ScpiMessageProducer.RebootDevice.Data;

    private readonly string _firmwareDirectory;

    private readonly ITestOutputHelper _output;

    public WifiModuleUpdaterBridgeConfirmationTests(ITestOutputHelper output)
    {
        _output = output;
        _firmwareDirectory = Path.Combine(Path.GetTempPath(), $"daqifi-core-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_firmwareDirectory);
        File.WriteAllText(Path.Combine(_firmwareDirectory, "winc_flash_tool.cmd"), "@echo off");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_firmwareDirectory, recursive: true);
        }
        catch (IOException)
        {
        }

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------------------------------
    // Entering the bridge
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Entry_StartsTheFlashToolOnlyOnceTheConsoleHasGoneQuiet()
    {
        // The firmware accepts the apply but takes a while to bring the bridge up (station retry
        // backoff). The tool must not start until the console stops answering.
        var device = new BridgeConsoleDevice { AnsweredReadsBeforeBridge = 2 };
        List<string>? sentWhenTheToolStarted = null;
        var disconnectsWhenTheToolStarted = -1;
        var runner = SucceedingRunner(() =>
        {
            sentWhenTheToolStarted = [.. device.SentCommands];
            disconnectsWhenTheToolStarted = device.DisconnectCalls;
        });

        await RunUpdateAsync(CreateUpdater(CreateOptions(), runner), device);

        Assert.Equal(1, runner.RunCount);
        Assert.Equal(1, disconnectsWhenTheToolStarted);
        Assert.Equal(
            // Drain, apply, the apply's answer (accepted), one more answered check, then silence.
            [FwUpdate, ErrorQuery, Apply, ErrorQuery, ErrorQuery, ErrorQuery],
            FromFwUpdate(sentWhenTheToolStarted!));
    }

    [Fact]
    public async Task Entry_WhenTheFirmwareRefusesTheApply_EmptiesTheQueueAndSendsItAgain()
    {
        // A stale entry from an earlier command sits in the queue, and the firmware refuses the
        // first two applies with -200 (an apply in progress, or a driver not ready yet).
        var device = new BridgeConsoleDevice { EntryRefusals = 2, AnsweredReadsBeforeBridge = 0 };
        device.QueueError(-113);
        List<string>? sentWhenTheToolStarted = null;
        var runner = SucceedingRunner(() => sentWhenTheToolStarted = [.. device.SentCommands]);

        await RunUpdateAsync(CreateUpdater(CreateOptions(), runner), device);

        Assert.Equal(1, runner.RunCount);
        Assert.Equal(
            [
                FwUpdate,
                ErrorQuery, ErrorQuery, Apply, ErrorQuery,   // -113 cleared, empty, apply, -200
                ErrorQuery, Apply, ErrorQuery,               // empty, apply, -200
                ErrorQuery, Apply, ErrorQuery,               // empty, apply, silence: bridged
            ],
            FromFwUpdate(sentWhenTheToolStarted!));
    }

    [Fact]
    public async Task Entry_WhenTheConsoleNeverGoesQuiet_FailsWithoutFlashingAndRebootsTheDevice()
    {
        // The apply is accepted but the bridge never comes up within the budget.
        var device = new BridgeConsoleDevice { AnsweredReadsBeforeBridge = null };
        var runner = SucceedingRunner();
        var options = CreateOptions(budget: BudgetThatRunsOut);

        var ex = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(options, runner), device));

        Assert.Equal(FirmwareUpdateState.PreparingDevice, ex.FailedState);
        var timeout = Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Contains("console kept answering", timeout.Message);
        Assert.Contains(nameof(FirmwareUpdateServiceOptions.WifiBridgeConfirmationTimeout), timeout.Message);

        Assert.Equal(0, runner.RunCount);
        Assert.Equal(0, device.DisconnectCalls);
        Assert.Equal(1, device.EntriesAccepted);

        // No bridge exists, but the update request may still be held, so the device is rebooted.
        Assert.Equal([TransparentOff, RebootCommand], device.SentCommands.TakeLast(2));
    }

    [Fact]
    public async Task Entry_WhenEveryApplyIsRefused_FailsSayingSoAndRebootsTheDevice()
    {
        var device = new BridgeConsoleDevice { EntryRefusals = int.MaxValue };
        var runner = SucceedingRunner();
        var options = CreateOptions(budget: BudgetThatRunsOut);

        var ex = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(options, runner), device));

        var timeout = Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Contains("-200", timeout.Message);
        Assert.Equal(0, runner.RunCount);
        Assert.Equal(0, device.EntriesAccepted);
        Assert.True(device.SentCommands.Count(c => c == Apply) > 1, "The refused apply was never sent again.");
        Assert.Equal([TransparentOff, RebootCommand], device.SentCommands.TakeLast(2));
    }

    [Fact]
    public async Task Entry_WhenTheRetryPauseOutlastsTheBudget_FailsWithoutASecondApply()
    {
        // The first apply is refused and the pause before the next one is longer than what is
        // left of the budget. The deadline must end the step: no second apply, no flash.
        var device = new BridgeConsoleDevice { EntryRefusals = 1, AnsweredReadsBeforeBridge = 0 };
        var runner = SucceedingRunner();
        var options = CreateOptions(budget: BudgetThatRunsOut);
        options.PostWifiBridgeEntryDelay = LongerThanTheTest;

        var ex = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(options, runner), device));

        Assert.Equal(FirmwareUpdateState.PreparingDevice, ex.FailedState);
        var timeout = Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Contains("-200", timeout.Message);
        Assert.Equal(0, runner.RunCount);
        Assert.Equal(1, device.SentCommands.Count(c => c == Apply));
        Assert.Equal(0, device.EntriesAccepted);
    }

    [Fact]
    public async Task Entry_WhenTheConsoleIsQuietBeforeTheApply_NeverSendsItAndFails()
    {
        // Silence after the apply only means "bridged" if the console answered before it. A
        // console already quiet must not send the update into programming.
        var device = new BridgeConsoleDevice();
        device.StartQuiet();
        var runner = SucceedingRunner();
        var options = CreateOptions(budget: BudgetThatRunsOut);

        var ex = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(options, runner), device));

        Assert.Equal(FirmwareUpdateState.PreparingDevice, ex.FailedState);
        var timeout = Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Contains("empty error queue", timeout.Message);
        Assert.Equal(0, runner.RunCount);
        Assert.Equal(0, device.DisconnectCalls);
        Assert.DoesNotContain(Apply, device.SentCommands);
        Assert.Equal([TransparentOff, RebootCommand], device.SentCommands.TakeLast(2));
    }

    [Fact]
    public async Task Entry_WithAFullErrorQueueAndARefusal_StillSendsTheApplyAgain()
    {
        // The firmware queues up to 17 entries. All of them are stale, and the first apply is
        // refused: the drain must reach the empty answer, or a stale code reads as the apply's.
        var device = new BridgeConsoleDevice { EntryRefusals = 1, AnsweredReadsBeforeBridge = 0 };
        for (var i = 0; i < 17; i++)
        {
            device.QueueError(-350);
        }

        List<string>? sentWhenTheToolStarted = null;
        var runner = SucceedingRunner(() => sentWhenTheToolStarted = [.. device.SentCommands]);

        await RunUpdateAsync(CreateUpdater(CreateOptions(), runner), device);

        Assert.Equal(1, runner.RunCount);
        Assert.Equal(1, device.EntriesAccepted);
        Assert.Equal(2, sentWhenTheToolStarted!.Count(c => c == Apply));
        Assert.Equal(0, device.Reboots);
    }

    [Fact]
    public async Task Entry_OnADeviceThatCannotBeReadBack_KeepsTheFixedWait()
    {
        // A custom IStreamingDevice has no query path, so nothing reads the error queue.
        var device = new FakeStreamingDevice("COM7");
        var runner = SucceedingRunner();

        await RunUpdateAsync(CreateUpdater(CreateOptions(), runner), device);

        Assert.Equal(1, runner.RunCount);
        Assert.DoesNotContain(ErrorQuery, device.SentCommands);
    }

    // ---------------------------------------------------------------------------------------
    // Leaving the bridge after a failure
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Exit_AfterAFailedFlash_LeavesTheBridgeAndConfirmsTheConsoleAnswers()
    {
        var device = new BridgeConsoleDevice { AnsweredReadsBeforeBridge = 0 };
        var sentBeforeTheTool = -1;
        var runner = FailingRunner(() => sentBeforeTheTool = device.SentCommands.Count);

        await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(CreateOptions(), runner), device));

        Assert.Equal(
            // Console back, drain, exit apply, its answer (accepted), then still answering.
            [TransparentOff, ErrorQuery, Apply, ErrorQuery, ErrorQuery],
            device.SentCommands.Skip(sentBeforeTheTool));
        Assert.Equal(1, device.ExitsAccepted);
        Assert.Equal(0, device.Reboots);
    }

    [Fact]
    public async Task Exit_WhenTheFirmwareRefusesTheExit_SendsTheWholeExitAgain()
    {
        var device = new BridgeConsoleDevice { AnsweredReadsBeforeBridge = 0, ExitRefusals = 1 };
        var sentBeforeTheTool = -1;
        var runner = FailingRunner(() => sentBeforeTheTool = device.SentCommands.Count);

        await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(CreateOptions(), runner), device));

        Assert.Equal(
            [
                TransparentOff, ErrorQuery, Apply, ErrorQuery,                // refused with -200
                TransparentOff, ErrorQuery, Apply, ErrorQuery, ErrorQuery,    // accepted, confirmed
            ],
            device.SentCommands.Skip(sentBeforeTheTool));
        Assert.Equal(1, device.ExitsAccepted);
    }

    [Fact]
    public async Task Exit_WhenTheConsoleNeverComesBack_GivesUpAtTheBudgetAndAsksForAPowerCycle()
    {
        var device = new BridgeConsoleDevice
        {
            AnsweredReadsBeforeBridge = 0,
            TransparentExitRestoresConsole = false,
        };
        var logger = new ListLogger();
        var runner = FailingRunner();
        var options = CreateOptions(budget: BudgetThatRunsOut);

        var ex = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(options, runner, logger), device));

        // The flash failure is what the caller sees, not the recovery.
        Assert.Equal(FirmwareUpdateState.Programming, ex.FailedState);
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Warning
                     && entry.Message.Contains("Could not confirm the WiFi bridge exit", StringComparison.Ordinal)
                     && entry.Message.Contains("power cycle", StringComparison.Ordinal));
        Assert.True(device.SentCommands.Count(c => c == TransparentOff) > 1, "The exit was never sent again.");
    }

    [Fact]
    public async Task Exit_WhenTheSettleOutlastsTheBudget_SendsNothingAfterTheDeadline()
    {
        // The transparent-mode settle is longer than the whole budget, so no exit attempt can
        // finish in time: none starts, and recovery reports the exit unconfirmed at once.
        var device = new BridgeConsoleDevice { AnsweredReadsBeforeBridge = 0 };
        var logger = new ListLogger();
        var sentBeforeTheTool = -1;
        var runner = FailingRunner(() => sentBeforeTheTool = device.SentCommands.Count);
        var options = CreateOptions();
        options.PostUsbTransparentModeExitDelay = LongerThanTheTest;

        await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(options, runner, logger), device));

        Assert.Empty(device.SentCommands.Skip(sentBeforeTheTool));
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Warning
                     && entry.Message.Contains("Could not confirm the WiFi bridge exit", StringComparison.Ordinal)
                     && entry.Message.Contains("power cycle", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Exit_StartsNoAttemptWhoseSettleWouldRunPastTheDeadline()
    {
        // The console never comes back. After the first attempt there is not enough budget left
        // for a second settle, so the second attempt never starts.
        var device = new BridgeConsoleDevice
        {
            AnsweredReadsBeforeBridge = 0,
            TransparentExitRestoresConsole = false,
        };
        var sentBeforeTheTool = -1;
        var runner = FailingRunner(() => sentBeforeTheTool = device.SentCommands.Count);
        var options = CreateOptions(budget: TimeSpan.FromMilliseconds(1500));
        options.PostUsbTransparentModeExitDelay = TimeSpan.FromMilliseconds(1000);

        await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(options, runner), device));

        // One transparent-mode exit; no apply, because the console never reported an empty queue.
        Assert.Equal(
            [TransparentOff],
            device.SentCommands.Skip(sentBeforeTheTool).Where(c => c != ErrorQuery));
    }

    [Fact]
    public async Task RawExit_WhenTheReconnectGivesUpBeforeTheEntryCouldLand_WaitsOutTheConfirmationWindow()
    {
        // The device drops off the managed connection right after its entry apply was accepted,
        // and never comes back on it. The raw exit must wait out the rest of the confirmation
        // window, which is how late the entry can still land, not the fixed wait's short window.
        var budget = BudgetThatRunsOut;
        var clock = Stopwatch.StartNew();
        var rawExitAt = TimeSpan.MinValue;
        var rawExits = 0;
        var logger = new ListLogger();
        var device = new BridgeConsoleDevice { AnsweredReadsBeforeBridge = null };
        device.ConnectFailuresBeforeSuccess = int.MaxValue;
        device.OnErrorQuery = count =>
        {
            // 1 = the drain, 2 = the apply's answer.
            if (count == 2)
            {
                device.Disconnect();
            }
        };

        var options = CreateOptions(budget: budget);
        options.VerifyingTimeout = TimeSpan.FromMilliseconds(35);
        options.RawWifiBridgeExit = (_, _) =>
        {
            rawExitAt = clock.Elapsed;
            rawExits++;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(CreateUpdater(options, SucceedingRunner(), logger), device));

        Assert.Equal(1, rawExits);
        Assert.True(rawExitAt >= budget - TimeSpan.FromMilliseconds(20), $"Raw exit sent at {rawExitAt}.");
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Warning
                     && entry.Message.Contains("cannot confirm the exit", StringComparison.Ordinal)
                     && entry.Message.Contains("power-cycle", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------------------------------
    // A failure while the entry is still unconfirmed
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Cancel_BeforeTheBridgeIsConfirmed_WaitsForTheLateBridgeAndLeavesIt()
    {
        // Canceled right after the firmware accepted the apply. The bridge comes up afterwards,
        // so recovery must see it come up and then leave it, not apply into the pending request.
        using var cancel = new CancellationTokenSource();
        var device = new BridgeConsoleDevice
        {
            AnsweredReadsBeforeBridge = 3,
            OnErrorQuery = count =>
            {
                // 1 = the drain before the apply, 2 = the apply's answer.
                if (count == 2)
                {
                    cancel.Cancel();
                }
            },
        };
        var runner = SucceedingRunner();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunUpdateAsync(CreateUpdater(CreateOptions(), runner), device, cancel.Token));

        Assert.Equal(0, runner.RunCount);
        Assert.Equal(1, device.EntriesAccepted);
        Assert.Equal(1, device.ExitsAccepted);
        Assert.Equal(0, device.Reboots);

        var sent = FromFwUpdate(device.SentCommands);
        Assert.Equal(
            [
                FwUpdate, ErrorQuery, Apply, ErrorQuery,                     // accepted, then canceled
                ErrorQuery, ErrorQuery, ErrorQuery,                          // watched until quiet
                TransparentOff, ErrorQuery, Apply, ErrorQuery, ErrorQuery,   // left, confirmed
            ],
            sent);
    }

    [Fact]
    public async Task Cancel_BeforeTheBridgeIsConfirmed_WhenNoBridgeComes_RebootsAfterTheWatch()
    {
        using var cancel = new CancellationTokenSource();
        var device = new BridgeConsoleDevice
        {
            AnsweredReadsBeforeBridge = null,
            OnErrorQuery = count =>
            {
                if (count == 2)
                {
                    cancel.Cancel();
                }
            },
        };
        var runner = SucceedingRunner();
        var options = CreateOptions(budget: BudgetThatRunsOut);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunUpdateAsync(CreateUpdater(options, runner), device, cancel.Token));

        Assert.Equal(0, runner.RunCount);
        Assert.Equal(0, device.ExitsAccepted);
        Assert.Equal(1, device.Reboots);

        // No apply after the entry apply: one sent into the pending request would enter the bridge.
        var sent = FromFwUpdate(device.SentCommands);
        Assert.Equal(1, sent.Count(c => c == Apply));
        Assert.Equal([TransparentOff, RebootCommand], sent.TakeLast(2));
    }

    [Fact]
    public async Task Entry_WhenTheDeadlineCutsACheckAfterAnAcceptedApply_LeavesTheBridgeInsteadOfRebooting()
    {
        // Three applies refused, the fourth accepted and answered once, then the bridge comes up.
        // The deadline lands while the first silent check is still waiting out its response
        // window, so the entry never learned whether the console kept answering (#879 review).
        // A reboot sent straight after the transparent-mode exit would reach a console that is
        // not back yet, and the board would stay bridged.
        //
        // A machine that stalls for longer than the check waits ends the check together with the
        // deadline. The entry then knows that the console is silent and the update goes on, which
        // says nothing about this case, so such a run gets more time. Only such a run: the check's timeout
        // is twice the deadline, so on a machine that keeps up no quiet read lasts that long.
        var budget = BudgetThatRunsOut;
        BridgeConsoleDevice device;
        ListLogger logger;
        FakeExternalProcessRunner runner;
        Exception? failure;
        do
        {
            device = new BridgeConsoleDevice
            {
                EntryRefusals = 3,
                AnsweredReadsBeforeBridge = 1,
                QuietReadsWaitForTheirTimeout = true,
                ConsoleRestoreDelay = TimeSpan.FromMilliseconds(30),
            };
            logger = new ListLogger();
            runner = SucceedingRunner();
            var options = CreateOptions(budget: budget);
            options.WifiConsoleProbeTimeout = budget * 2;
            options.PostUsbTransparentModeExitDelay = TimeSpan.FromMilliseconds(60);

            failure = await Record.ExceptionAsync(
                () => RunUpdateAsync(CreateUpdater(options, runner, logger), device));
            if (failure == null)
            {
                _output.WriteLine($"Budget {budget}: no failure; a quiet read ran its full time: {device.AQuietReadRanItsFullTime}.");
            }

            budget *= 4;
        }
        while (failure == null && device.AQuietReadRanItsFullTime && budget < HangGuard);

        var ex = Assert.IsType<FirmwareUpdateException>(failure);
        Assert.Equal(FirmwareUpdateState.PreparingDevice, ex.FailedState);
        Assert.Equal(0, runner.RunCount);
        Assert.Equal(1, device.EntriesAccepted);

        // Recovery saw the bridge with a check of its own and left it, confirmed.
        Assert.DoesNotContain(RebootCommand, device.SentCommands);
        Assert.Equal(1, device.ExitsAccepted);
        Assert.False(device.IsBridged);
        Assert.Contains(
            logger.Entries,
            entry => entry.Message.Contains("WiFi bridge exit confirmed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancel_BeforeTheBridgeIsConfirmed_WhenTheWatchIsCutOff_ReportsTheStateUnconfirmed()
    {
        // A check that outruns its own response window cannot say whether the bridge came up, so
        // recovery must not claim it rebooted the board: it reports the state as unconfirmed.
        using var cancel = new CancellationTokenSource();
        var device = new HangingReadDevice(cancel);
        var logger = new ListLogger();
        var runner = SucceedingRunner();
        var options = CreateOptions(budget: BudgetThatRunsOut);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunUpdateAsync(CreateUpdater(options, runner, logger), device, cancel.Token));

        Assert.Equal(0, runner.RunCount);
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Warning
                     && entry.Message.Contains("could not tell whether the WiFi bridge came up", StringComparison.Ordinal)
                     && entry.Message.Contains("power cycle", StringComparison.Ordinal));
        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Message.Contains("Rebooted it", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------------------------------
    // The device's query path
    // ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(new[] { "0,\"No error\"" }, 0)]
    [InlineData(new[] { "SYSTem:ERRor?", "-200,\"Execution error\"" }, -200)]
    [InlineData(new string[0], null)]
    [InlineData(new[] { "\u0001\u0002 garbage from a bridged WINC" }, null)]
    public async Task Device_ReadsTheErrorQueueReplyOrReportsSilence(string[] replyLines, int? expected)
    {
        var device = new ScriptedTextDevice(replyLines);

        var code = await ((IErrorQueueReader)device).ReadErrorCodeAsync(
            TimeSpan.FromMilliseconds(50),
            CancellationToken.None);

        Assert.Equal(expected, code);
        Assert.Equal([ErrorQuery], device.Sent);
    }

    // ---------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------

    private static List<string> FromFwUpdate(IReadOnlyList<string> sent)
    {
        var start = sent.ToList().IndexOf(FwUpdate);
        Assert.True(start >= 0, "LAN:FWUpdate was never sent.");
        return sent.Skip(start).ToList();
    }

    private Task RunUpdateAsync(
        WifiModuleUpdater updater,
        IStreamingDevice device,
        CancellationToken cancellationToken = default) =>
        updater.RunUpdateAsync(
            device,
            _firmwareDirectory,
            progress: null,
            skipVersionCheck: true,
            TestFirmwareVersion,
            cancellationToken).WaitAsync(HangGuard, CancellationToken.None);

    private static WifiModuleUpdater CreateUpdater(
        FirmwareUpdateServiceOptions options,
        IExternalProcessRunner runner,
        ILogger? logger = null)
    {
        var context = new FirmwareUpdateContext(new object(), logger ?? NullLogger.Instance, options);
        return new WifiModuleUpdater(context, runner, new FakeFirmwareDownloadService());
    }

    private static FirmwareUpdateServiceOptions CreateOptions(TimeSpan? budget = null) => new()
    {
        PollInterval = TimeSpan.FromMilliseconds(5),
        PreparingDeviceTimeout = TimeSpan.FromSeconds(10),
        ProgrammingTimeout = TimeSpan.FromSeconds(10),
        VerifyingTimeout = TimeSpan.FromSeconds(10),
        WifiProcessTimeout = TimeSpan.FromSeconds(10),
        PostWifiFirmwareModeDelay = TimeSpan.Zero,

        // The confirmation's pace: short, but not zero, so a test whose console never goes quiet
        // waits out its budget instead of spinning.
        PostWifiBridgeEntryDelay = TimeSpan.FromMilliseconds(1),
        WifiBridgeConfirmationTimeout = budget ?? TimeSpan.FromSeconds(5),
        WifiConsoleProbeTimeout = TimeSpan.FromMilliseconds(10),

        PostWifiDisconnectPortReleaseDelay = TimeSpan.Zero,
        PostWifiReconnectDelay = TimeSpan.Zero,
        PostUsbTransparentModeExitDelay = TimeSpan.Zero,
        PostReconnectStaleHandleDelay = TimeSpan.Zero,
        WifiBootPromptResponseDelay = TimeSpan.Zero,
        PowerOnWifiModuleSettleDelay = TimeSpan.Zero,
        WifiFlashRetryDelay = TimeSpan.FromMilliseconds(1),
        WifiFlashAttempts = 1,
        RawWifiBridgeExit = (_, _) => Task.CompletedTask,
    };

    private static FakeExternalProcessRunner SucceedingRunner(Action? onRun = null) => new()
    {
        NextResult = new ExternalProcessResult(0, false, TimeSpan.FromMilliseconds(10), [SuccessMarker], []),
        OnRun = onRun,
    };

    private static FakeExternalProcessRunner FailingRunner(Action? onRun = null) => new()
    {
        NextResult = new ExternalProcessResult(1, false, TimeSpan.FromMilliseconds(10), ["Programming device failed"], []),
        OnRun = onRun,
    };

    /// <summary>
    /// A device that models the firmware's side of the bridge: the request flag, the apply that is
    /// refused with -200 or queues the entry, the entry that takes a few console reads to land,
    /// the console that goes quiet in transparent mode, and the exit.
    /// </summary>
    private sealed class BridgeConsoleDevice : FakeStreamingDevice, IErrorQueueReader
    {
        private readonly Queue<int> _errorQueue = new();
        private bool _requested;
        private bool _entryPending;
        private bool _bridged;
        private bool _consoleQuiet;
        private int _readsBeforeBridge;
        private long _consoleQuietUntil;

        public BridgeConsoleDevice()
            : base("COM7")
        {
            OnCommandSent = Observe;
        }

        /// <summary>How many entry applies the firmware refuses with -200 before it takes one.</summary>
        public int EntryRefusals { get; set; }

        /// <summary>How many exit applies the firmware refuses with -200 before it takes one.</summary>
        public int ExitRefusals { get; set; }

        /// <summary>
        /// How many error-queue reads an accepted entry apply still answers before the bridge
        /// comes up and the console goes quiet; <c>null</c> for a bridge that never comes up.
        /// </summary>
        public int? AnsweredReadsBeforeBridge { get; set; } = 0;

        /// <summary>Whether the transparent-mode exit hands the console back.</summary>
        public bool TransparentExitRestoresConsole { get; set; } = true;

        /// <summary>
        /// How long the console stays quiet after the transparent-mode exit before it answers
        /// again. Commands sent in that window still go to the WINC and the firmware never sees
        /// them, a reboot included.
        /// </summary>
        public TimeSpan ConsoleRestoreDelay { get; set; }

        /// <summary>
        /// Whether a read the console does not answer waits out its whole response window, as a
        /// real read does, instead of reporting silence at once.
        /// </summary>
        public bool QuietReadsWaitForTheirTimeout { get; set; }

        /// <summary>Whether a read of a silent console ended by its own timeout, not by a cancellation.</summary>
        public bool AQuietReadRanItsFullTime { get; private set; }

        /// <summary>Whether the device is still in the bridge.</summary>
        public bool IsBridged => _bridged;

        /// <summary>Called with the running count of error-queue reads, before each is answered.</summary>
        public Action<int>? OnErrorQuery { get; set; }

        public int ErrorQueries { get; private set; }
        public int EntriesAccepted { get; private set; }
        public int ExitsAccepted { get; private set; }
        public int Reboots { get; private set; }

        public void QueueError(int code) => _errorQueue.Enqueue(code);

        /// <summary>A console that is quiet from the start, as if the device were already bridged.</summary>
        public void StartQuiet() => _consoleQuiet = true;

        public async Task<int?> ReadErrorCodeAsync(TimeSpan responseTimeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsConnected)
            {
                throw new IOException("Simulated read on a disconnected device.");
            }

            SentCommands.Add(ErrorQuery);
            ErrorQueries++;
            OnErrorQuery?.Invoke(ErrorQueries);

            var code = Answer();
            if (code is null && QuietReadsWaitForTheirTimeout)
            {
                await Task.Delay(responseTimeout, cancellationToken).ConfigureAwait(false);
                AQuietReadRanItsFullTime = true;
            }

            return code;
        }

        /// <summary>Quiet in transparent mode, and for the restore window after leaving it.</summary>
        private bool ConsoleIsQuiet => _consoleQuiet || Stopwatch.GetTimestamp() < _consoleQuietUntil;

        private int? Answer()
        {
            if (ConsoleIsQuiet)
            {
                return null;
            }

            if (_entryPending && _readsBeforeBridge >= 0)
            {
                if (_readsBeforeBridge == 0)
                {
                    _entryPending = false;
                    _bridged = true;
                    _consoleQuiet = true;
                    return null;
                }

                _readsBeforeBridge--;
            }

            return _errorQueue.Count > 0 ? _errorQueue.Dequeue() : 0;
        }

        private void Observe(string command)
        {
            if (command == FwUpdate)
            {
                _requested = true;
            }
            else if (command == TransparentOff)
            {
                if (TransparentExitRestoresConsole && _consoleQuiet)
                {
                    _consoleQuiet = false;
                    _consoleQuietUntil = Stopwatch.GetTimestamp()
                                         + (long)(ConsoleRestoreDelay.TotalSeconds * Stopwatch.Frequency);
                }
            }
            else if (command == RebootCommand)
            {
                if (ConsoleIsQuiet)
                {
                    // Transparent mode: the reboot goes to the WINC, and the firmware never sees it.
                    return;
                }

                Reboots++;
                _errorQueue.Clear();
                _requested = _entryPending = _bridged = _consoleQuiet = false;
            }
            else if (command == Apply)
            {
                OnApply();
            }
        }

        private void OnApply()
        {
            if (ConsoleIsQuiet)
            {
                // Transparent mode: the bytes go to the WINC, and the firmware never sees them.
                return;
            }

            if (_bridged)
            {
                if (ExitRefusals > 0)
                {
                    ExitRefusals--;
                    _errorQueue.Enqueue(-200);
                    return;
                }

                _bridged = false;
                _requested = false;
                ExitsAccepted++;
            }
            else if (_entryPending)
            {
                // The apply gate is held until the bridge is up.
                _errorQueue.Enqueue(-200);
            }
            else if (_requested)
            {
                if (EntryRefusals > 0)
                {
                    EntryRefusals--;
                    _errorQueue.Enqueue(-200);
                    return;
                }

                _entryPending = true;
                _readsBeforeBridge = AnsweredReadsBeforeBridge ?? -1;
                EntriesAccepted++;
            }
        }
    }

    /// <summary>
    /// A device whose console answers the drain and the entry apply, is canceled right after, and
    /// then hangs every later read past its response window until the read is canceled.
    /// </summary>
    private sealed class HangingReadDevice(CancellationTokenSource cancel)
        : FakeStreamingDevice("COM7"), IErrorQueueReader
    {
        private int _reads;

        public async Task<int?> ReadErrorCodeAsync(TimeSpan responseTimeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SentCommands.Add(ErrorQuery);
            _reads++;
            if (_reads <= 2)
            {
                // 1 = the drain before the apply, 2 = the apply's answer (accepted).
                if (_reads == 2)
                {
                    cancel.Cancel();
                }

                return 0;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// A real <see cref="DaqifiStreamingDevice"/> whose text exchange answers with fixed lines, so
    /// its <see cref="IErrorQueueReader"/> implementation can be read without a transport.
    /// </summary>
    private sealed class ScriptedTextDevice(string[] replyLines) : DaqifiStreamingDevice("TestDevice")
    {
        public List<string> Sent { get; } = [];

        public override void Send<T>(Daqifi.Core.Communication.Messages.IOutboundMessage<T> message)
        {
            if (message is Daqifi.Core.Communication.Messages.IOutboundMessage<string> text)
            {
                Sent.Add(text.Data);
            }
        }

        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            setupAction();
            return Task.FromResult<IReadOnlyList<string>>(replyLines);
        }
    }

    private sealed class ListLogger : ILogger
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_gate)
                {
                    return _entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
