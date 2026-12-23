using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>
/// The WiFi update's prep step holds the device's exclusive operation from the power-on to the
/// disconnect, so another caller's command cannot reach a WINC that is already bridging
/// (issue #1114).
/// </summary>
/// <remarks>
/// Uses a real <see cref="DaqifiStreamingDevice"/> rather than the firmware tests' hand-written
/// <c>FakeStreamingDevice</c>, because the device's operation lock is the thing under test.
/// </remarks>
public class WifiModuleUpdaterExclusivePrepTests : IDisposable
{
    private static readonly string ChipInfoQuery = ScpiMessageProducer.GetLanChipInfo.Data;
    private static readonly string PowerOn = ScpiMessageProducer.TurnDeviceOn.Data;
    private static readonly string ErrorQuery = ScpiMessageProducer.GetSystemError.Data;

    private readonly string _firmwareDirectory;

    public WifiModuleUpdaterExclusivePrepTests()
    {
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

    [Fact]
    public async Task Prep_AConcurrentChipInfoRetryLoop_WritesNothingBetweenThePowerOnAndTheDisconnect()
    {
        // A consumer's chip-info retry loop is hammering the device when the WiFi update starts.
        // Prep's power-on, LAN:FWUpdate and LAN:APPLY are each followed by a wait, and before #1114
        // the loop's GETChipInfo? landed in those gaps — once the apply has the WINC bridging, such
        // a byte goes to the WINC and corrupts the programming link.
        var device = new LockingRecordingDevice();
        device.Connect();

        IReadOnlyList<string>? sentWhenTheToolStarted = null;
        var runner = new FakeExternalProcessRunner
        {
            NextResult = new ExternalProcessResult(
                0,
                timedOut: false,
                TimeSpan.FromMilliseconds(10),
                ["Operation completed successfully"],
                []),
            // The tool starts after the disconnect and before the reconnect, so this is
            // everything that reached the wire while the device was being put into the bridge.
            OnRun = () => sentWhenTheToolStarted = device.SentCommands,
        };

        var options = new FirmwareUpdateServiceOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(5),
            WifiPortOverride = "COM7",
            // Real gaps between the prep steps, long enough for the loop to land in each.
            PowerOnWifiModuleSettleDelay = TimeSpan.FromMilliseconds(30),
            PostWifiFirmwareModeDelay = TimeSpan.FromMilliseconds(30),
            PostWifiBridgeEntryDelay = TimeSpan.FromMilliseconds(30),
            PostWifiDisconnectPortReleaseDelay = TimeSpan.Zero,
            PostWifiReconnectDelay = TimeSpan.FromMilliseconds(1),
            PostUsbTransparentModeExitDelay = TimeSpan.Zero,
            WifiBootPromptResponseDelay = TimeSpan.Zero,
            RawWifiBridgeExit = (_, _) => Task.CompletedTask,
        };
        var context = new FirmwareUpdateContext(new object(), NullLogger.Instance, options);
        var updater = new WifiModuleUpdater(context, runner, new FakeFirmwareDownloadService());

        using var stopLoop = new CancellationTokenSource();
        var loop = Task.Run(() => device.GetWifiChipInfoWithRetryAsync(
            new WifiChipInfoRetryOptions
            {
                MaximumAttempts = int.MaxValue,
                RetryDelay = TimeSpan.FromMilliseconds(1),
                TotalTimeout = Timeout.InfiniteTimeSpan,
                KickWifiApplyOnNotInitialized = false,
            },
            cancellationToken: stopLoop.Token));

        try
        {
            // The loop is genuinely running before the update starts.
            await device.ChipInfoQueriesSeen(3).WaitAsync(TimeSpan.FromSeconds(15));

            await updater.RunUpdateAsync(
                device,
                _firmwareDirectory,
                progress: null,
                skipVersionCheck: true,
                firmwareVersion: "19.7.7",
                CancellationToken.None);
        }
        finally
        {
            stopLoop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.WaitAsync(TimeSpan.FromSeconds(15)));
        }

        Assert.NotNull(sentWhenTheToolStarted);
        var prepStart = sentWhenTheToolStarted!.ToList().IndexOf(PowerOn);
        Assert.True(prepStart >= 0, "Prep never powered the module on.");

        var prep = sentWhenTheToolStarted.Skip(prepStart).ToList();
        Assert.Equal(
            // The error-queue reads are the bridge confirmation's own (#879): the drain before the
            // apply, and the read after it that finds the console quiet.
            [PowerOn, "SYSTem:COMMUnicate:LAN:FWUpdate", ErrorQuery, "SYSTem:COMMunicate:LAN:APPLY", ErrorQuery],
            prep);
        Assert.DoesNotContain(ChipInfoQuery, prep);
    }

    [Fact]
    public async Task Prep_CanceledDuringTheEntryWindow_KeepsAWaitingChipInfoQueryOutUntilTheBridgeExit()
    {
        // A cancel lands after LAN:APPLY, while a chip-info retry loop is waiting on the device.
        // Before the fix the cancel released the exclusive operation first and the recovery sent
        // the exit afterwards, so the recorded order was LAN:APPLY, GETChipInfo?, transparent-mode
        // exit, LAN:APPLY: the query reached a WINC that may already be bridging.
        const string Apply = "SYSTem:COMMunicate:LAN:APPLY";
        using var cancel = new CancellationTokenSource();
        var device = new LockingRecordingDevice
        {
            // The firmware takes the apply, but the bridge only comes up once the cancel has
            // landed, so the cancel finds the entry still unconfirmed (#879).
            QuietAfterApply = false,
            OnSend = command =>
            {
                if (command == Apply)
                {
                    cancel.CancelAfter(TimeSpan.FromMilliseconds(30));
                }
            },
        };
        device.Connect();
        using var bridgeUp = cancel.Token.Register(() => device.ConsoleQuiet = true);

        var runner = new FakeExternalProcessRunner();
        var options = new FirmwareUpdateServiceOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(5),
            WifiPortOverride = "COM7",
            PowerOnWifiModuleSettleDelay = TimeSpan.FromMilliseconds(10),
            PostWifiFirmwareModeDelay = TimeSpan.FromMilliseconds(10),
            // The confirmation's pace. Long enough for the cancel to land inside it, and for the
            // loop to be waiting.
            PostWifiBridgeEntryDelay = TimeSpan.FromMilliseconds(200),
            PostWifiDisconnectPortReleaseDelay = TimeSpan.Zero,
            PostWifiReconnectDelay = TimeSpan.FromMilliseconds(1),
            // A real gap between the two halves of the exit, so a released lock would show.
            PostUsbTransparentModeExitDelay = TimeSpan.FromMilliseconds(30),
            WifiBootPromptResponseDelay = TimeSpan.Zero,
            RawWifiBridgeExit = (_, _) => Task.CompletedTask,
        };
        var context = new FirmwareUpdateContext(new object(), NullLogger.Instance, options);
        var updater = new WifiModuleUpdater(context, runner, new FakeFirmwareDownloadService());

        using var stopLoop = new CancellationTokenSource();
        var loop = Task.Run(() => device.GetWifiChipInfoWithRetryAsync(
            new WifiChipInfoRetryOptions
            {
                MaximumAttempts = int.MaxValue,
                RetryDelay = TimeSpan.FromMilliseconds(1),
                TotalTimeout = Timeout.InfiniteTimeSpan,
                KickWifiApplyOnNotInitialized = false,
            },
            cancellationToken: stopLoop.Token));

        try
        {
            await device.ChipInfoQueriesSeen(3).WaitAsync(TimeSpan.FromSeconds(15));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updater.RunUpdateAsync(
                device,
                _firmwareDirectory,
                progress: null,
                skipVersionCheck: true,
                firmwareVersion: "19.7.7",
                cancel.Token));

            // The loop is still running, so it gets the wire back once the update lets go.
            var queriesAtTheEnd = device.SentCommands.Count(c => c == ChipInfoQuery);
            await device.ChipInfoQueriesSeen(queriesAtTheEnd + 1).WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            stopLoop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.WaitAsync(TimeSpan.FromSeconds(15)));
        }

        Assert.Equal(0, runner.RunCount);

        var sent = device.SentCommands.ToList();
        var entry = sent.IndexOf(Apply);
        var exit = sent.LastIndexOf(Apply);
        Assert.True(entry >= 0 && exit > entry, "Expected the entry apply and the recovery's exit apply.");

        // Everything from the entry apply to the recovery's last console check ran under the
        // exclusive operation; the error-queue reads there are the bridge confirmation's own
        // (#879). The chip-info loop reads the error queue too (a drain, then one with each query,
        // #1162), so the window ends at the last error-queue read before the loop's next query.
        var nextQuery = sent.FindIndex(exit, c => c == ChipInfoQuery);
        Assert.True(nextQuery > exit, "Expected the loop to query again after the update let go.");
        var recoveryEnd = sent.LastIndexOf(ErrorQuery, nextQuery - 1);
        Assert.True(recoveryEnd > exit, "Expected the recovery to confirm the exit.");
        var window = sent.Skip(entry).Take(recoveryEnd - entry + 1).ToList();
        Assert.DoesNotContain(ChipInfoQuery, window);
        Assert.Equal(
            [Apply, ScpiMessageProducer.SetUsbTransparencyMode(false).Data, Apply],
            window.Where(c => c != ErrorQuery));
    }

    /// <summary>
    /// A streaming device whose text exchange takes the device's real operation lock, as the real
    /// one does, and records every command it sends. Like the real exchange it refuses to run on a
    /// disconnected device once it has the lock.
    /// </summary>
    private sealed class LockingRecordingDevice : DaqifiStreamingDevice
    {
        private readonly object _gate = new();
        private readonly List<string> _sent = [];
        private readonly List<(int Count, TaskCompletionSource Seen)> _queryWaiters = [];
        private int _chipInfoQueries;

        public LockingRecordingDevice()
            : base("TestDevice")
        {
        }

        /// <summary>Called with each recorded command, after it is recorded.</summary>
        public Action<string>? OnSend { get; init; }

        /// <summary>
        /// Whether the console has stopped answering, as it does once the bridge is up. A quiet
        /// console gives no reply to <c>SYSTem:ERRor?</c>; the transparent-mode exit hands it back.
        /// </summary>
        public volatile bool ConsoleQuiet;

        /// <summary>Whether the bridge comes up, and the console goes quiet, as soon as LAN:APPLY is sent.</summary>
        public bool QuietAfterApply { get; init; } = true;

        public IReadOnlyList<string> SentCommands
        {
            get
            {
                lock (_gate)
                {
                    return _sent.ToList();
                }
            }
        }

        public Task ChipInfoQueriesSeen(int count)
        {
            lock (_gate)
            {
                var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_chipInfoQueries >= count)
                {
                    seen.SetResult();
                }
                else
                {
                    _queryWaiters.Add((count, seen));
                }

                return seen.Task;
            }
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is not IOutboundMessage<string> text)
            {
                return;
            }

            if (text.Data == ScpiMessageProducer.ApplyNetworkLan.Data && QuietAfterApply)
            {
                ConsoleQuiet = true;
            }
            else if (text.Data == ScpiMessageProducer.SetUsbTransparencyMode(false).Data)
            {
                ConsoleQuiet = false;
            }

            lock (_gate)
            {
                _sent.Add(text.Data);
                if (text.Data == ChipInfoQuery)
                {
                    _chipInfoQueries++;
                    foreach (var waiter in _queryWaiters.Where(w => _chipInfoQueries >= w.Count).ToList())
                    {
                        waiter.Seen.TrySetResult();
                        _queryWaiters.Remove(waiter);
                    }
                }
            }

            OnSend?.Invoke(text.Data);
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            return await RunExclusiveAsync<IReadOnlyList<string>>(ct =>
            {
                ct.ThrowIfCancellationRequested();
                if (!IsConnected)
                {
                    throw new InvalidOperationException("Device is not connected.");
                }

                setupAction();

                // The bridge confirmation's console check: an empty queue, or nothing at all from
                // a quiet console.
                if (SentCommands[^1] == ErrorQuery)
                {
                    return Task.FromResult<IReadOnlyList<string>>(ConsoleQuiet ? [] : ["0,\"No error\""]);
                }

                // Never a chip-info answer, so the loop keeps retrying for the whole test.
                return Task.FromResult<IReadOnlyList<string>>(["not json"]);
            }, cancellationToken).ConfigureAwait(false);
        }
    }
}
