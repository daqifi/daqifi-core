using System.Diagnostics;
using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>
/// Direct tests for <see cref="WifiModuleUpdater"/>, the collaborator behind
/// <c>FirmwareUpdateService.UpdateWifiModuleAsync</c> / <c>CheckWifiFirmwareStatusAsync</c>
/// (part of #464).
/// </summary>
/// <remarks>
/// Deliberately NOT a re-run of <c>FirmwareUpdateServiceTests</c> at one level down: the facade
/// tests already cover the WiFi flow's happy path, cancellation points and bridge-exit recovery,
/// and duplicating them here would only mean two places to edit. What lives here is what the
/// facade cannot reach or cannot state cleanly — the tool/port resolution and argument quoting,
/// each branch of the "why did the flash not report success" verdict, the retry policy's
/// boundaries (including an attempt count mutated below its validated minimum), the one-shot stdin
/// prompt handshake and its per-attempt freshness, and the status probe's behaviour when the
/// mutable options object is changed after construction.
/// </remarks>
public class WifiModuleUpdaterTests : IDisposable
{
    private const string SuccessMarker = "Operation completed successfully";
    private const string WincBootPrompt = "Power cycle WINC and set to bootloader mode";
    private const string ContinuePrompt = "Press any key to continue";
    private const string BridgeIdQueryFailure = "failed to read serial bridge ID query response";
    private const string ProgrammerInitFailure = "failed to initialise programming firmware";
    private const string TestFirmwareVersion = "19.7.7";

    private readonly List<string> _tempDirectories = [];

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        GC.SuppressFinalize(this);
    }

    // ---------------------------------------------------------------------------------------
    // Flash tool + port resolution
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_WhenFirmwarePathDoesNotExist_FailsWithTheMissingPath()
    {
        var (updater, _) = CreateUpdater(CreateFastOptions(), new FakeExternalProcessRunner());
        var device = new FakeStreamingDevice("COM7");
        var missingPath = Path.Combine(Path.GetTempPath(), "daqifi-core-tests-missing-" + Guid.NewGuid().ToString("N"));

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, device, missingPath));

        var notFound = Assert.IsType<FileNotFoundException>(error.InnerException);
        Assert.Equal(missingPath, notFound.FileName);
    }

    [Fact]
    public async Task RunUpdate_WhenToolIsMissingUnderTheFirmwarePath_SaysWhyForThisPlatform()
    {
        var options = CreateFastOptions();
        var (updater, _) = CreateUpdater(options, new FakeExternalProcessRunner());
        var device = new FakeStreamingDevice("COM7");

        // The directory exists and holds firmware, just not the Microchip flash tool.
        var firmwareDirectory = CreateTempDirectory();
        File.WriteAllText(Path.Combine(firmwareDirectory, "firmware.bin"), "payload");

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, device, firmwareDirectory));

        var notFound = Assert.IsType<FileNotFoundException>(error.InnerException);
        Assert.Contains(options.WifiFlashToolFileName, notFound.Message, StringComparison.Ordinal);
        Assert.Contains(firmwareDirectory, notFound.Message, StringComparison.Ordinal);

        // Off Windows this is not a misconfigured path — Microchip ships the tool as a Windows
        // program — and the message has to say so, or the caller reads it as a bad download.
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain("Windows-only", notFound.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("Windows-only", notFound.Message, StringComparison.Ordinal);
            Assert.Contains("#271", notFound.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RunUpdate_PrefersThePortOverrideOverTheDeviceName()
    {
        var options = CreateFastOptions();
        options.WifiPortOverride = "COM42";

        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(options, runner);

        await RunUpdateAsync(
            updater,
            new FakeStreamingDevice("DAQiFi Device", serialPortName: "COM7"),
            CreateFirmwareDirectory());

        Assert.NotNull(runner.LastRequest);
        Assert.Contains("/p COM42", runner.LastRequest!.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("COM7", runner.LastRequest.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("DAQiFi Device", runner.LastRequest.Arguments, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunUpdate_WithoutAPortOverride_FlashesThroughTheDevicesOwnPort()
    {
        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        // The label and the port are set apart on purpose. A double whose name equals its port
        // cannot tell the two sources apart, so it passes whichever one the code reads — which is
        // how issue #842 stayed hidden behind a test named for the port.
        await RunUpdateAsync(
            updater,
            new FakeStreamingDevice("Nq1 on the bench", serialPortName: "COM7"),
            CreateFirmwareDirectory());

        Assert.NotNull(runner.LastRequest);
        Assert.Contains("/p COM7", runner.LastRequest!.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("Nq1 on the bench", runner.LastRequest.Arguments, StringComparison.Ordinal);
    }

    // Issue #842. The device name is a display label: the factory fills it from
    // DeviceConnectionOptions.DeviceName, whose default is "DAQiFi Device". Reading the port off
    // it launched the flash tool with /p "DAQiFi Device", which the tool cannot open. This is the
    // exact device every caller who never set a name has, so it is the case that has to hold.
    [Fact]
    public async Task RunUpdate_WhenTheDeviceCarriesTheDefaultLabel_StillFlashesThroughItsRealPort()
    {
        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        var device = new FakeStreamingDevice(
            new DeviceConnectionOptions().DeviceName,
            serialPortName: "COM7");

        // Guards the premise: the default really is a label, not a port.
        Assert.Equal("DAQiFi Device", device.Name);

        await RunUpdateAsync(updater, device, CreateFirmwareDirectory());

        Assert.NotNull(runner.LastRequest);
        Assert.Contains("/p COM7", runner.LastRequest!.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain("DAQiFi Device", runner.LastRequest.Arguments, StringComparison.Ordinal);
    }

    // The other half of #842: when no port is known, say so. Handing the tool the label instead
    // bought a failure that named the wrong problem, so this must fail loudly and before the
    // tool runs.
    [Fact]
    public async Task RunUpdate_WhenNoPortCanBeResolved_FailsLoudlyAndNeverRunsTheTool()
    {
        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        // A named device on no serial transport — a TCP connection, for instance.
        var device = new FakeStreamingDevice("DAQiFi Device") { SerialPortName = null };

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, device, CreateFirmwareDirectory()));

        var inner = Assert.IsType<InvalidOperationException>(error.InnerException);

        // The message has to say what is missing and what the caller can do about it, and must
        // not offer the device name as a port.
        Assert.Contains("serial port", inner.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(FirmwareUpdateServiceOptions.WifiPortOverride), inner.Message, StringComparison.Ordinal);
        Assert.Equal(0, runner.RunCount);
    }

    [Fact]
    public async Task RunUpdate_WhenTheDeviceReportsABlankPort_FailsTheSameWay()
    {
        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        // Whitespace is not a port either, and it is what an unquoted /p argument would swallow
        // silently.
        var device = new FakeStreamingDevice("DAQiFi Device") { SerialPortName = "   " };

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, device, CreateFirmwareDirectory()));

        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Equal(0, runner.RunCount);
    }

    [Fact]
    public async Task RunUpdate_QuotesArgumentsContainingSpaces()
    {
        var options = CreateFastOptions();
        options.WifiPortOverride = "COM 42";

        // The default template substitutes only {port}; a host that also passes the image path
        // is what exercises the second substitution, and a temp path with a space in it is
        // exactly where an unquoted argument silently splits into two.
        options.WifiFlashToolArgumentsTemplate = "/p {port} /f {firmwarePath} /w";

        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(options, runner);

        var firmwareDirectory = CreateFirmwareDirectory("daqifi core tests with spaces");

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), firmwareDirectory);

        Assert.NotNull(runner.LastRequest);
        Assert.Equal(
            ExpectedCommandLine(firmwareDirectory, $"/p \"COM 42\" /f \"{firmwareDirectory}\" /w"),
            runner.LastRequest!.Arguments);
    }

    [Fact]
    public async Task RunUpdate_WrapsAnArgumentThatHoldsAQuote()
    {
        var options = CreateFastOptions();
        options.WifiPortOverride = "CO\"M7";

        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(options, runner);

        var firmwareDirectory = CreateFirmwareDirectory();

        if (OperatingSystem.IsWindows())
        {
            // The tool is a .cmd, so the line goes through cmd.exe, and a quote cannot be
            // encoded there. The value is refused instead of mangled. See
            // WincFlashCommandLineTests for the whole rule.
            var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
                () => RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), firmwareDirectory));

            Assert.IsType<InvalidOperationException>(error.InnerException);
            Assert.Equal(0, runner.RunCount);
            return;
        }

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), firmwareDirectory);

        Assert.NotNull(runner.LastRequest);
        Assert.Equal(
            "/p \"CO\\\"M7\" /d WINC1500 /v 19.7.7 /k /e /i aio /w",
            runner.LastRequest!.Arguments);
    }

    [Fact]
    public async Task RunUpdate_RunsACmdToolThroughTheWindowsShellAndAnythingElseDirectly()
    {
        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        var firmwareDirectory = CreateFirmwareDirectory();
        var toolPath = Path.Combine(firmwareDirectory, "winc_flash_tool.cmd");

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), firmwareDirectory);

        Assert.NotNull(runner.LastRequest);
        if (OperatingSystem.IsWindows())
        {
            // A .cmd is not directly executable by Process.Start's usual path, so it goes
            // through cmd.exe. The outer quote pair is the point: /s strips exactly that pair,
            // so the quotes around the tool path survive. Written out in full here, rather than
            // through the helper, so the shape is pinned at this level too.
            Assert.Equal("cmd.exe", runner.LastRequest!.FileName);
            Assert.Equal(
                $"/d /s /v:off /c \"\"{toolPath}\" /p COM7 /d WINC1500 /v 19.7.7 /k /e /i aio /w\"",
                runner.LastRequest.Arguments);
        }
        else
        {
            Assert.Equal(toolPath, runner.LastRequest!.FileName);
            Assert.Equal("/p COM7 /d WINC1500 /v 19.7.7 /k /e /i aio /w", runner.LastRequest.Arguments);
        }

        Assert.Equal(firmwareDirectory, runner.LastRequest.WorkingDirectory);
    }

    // Two independent properties, kept in two sets of cases on purpose.
    //
    // WHICH value reaches /p is one property: the cases above —
    // RunUpdate_PrefersThePortOverrideOverTheDeviceName and
    // RunUpdate_WithoutAPortOverride_FlashesThroughTheDevicesOwnPort — own it, and issue #842
    // rewrites them to set a device's display label apart from the port it sits on.
    //
    // WHAT the command line is, character for character, with that value already in it, is the
    // other property, and these two cases own it (issue #844).
    //
    // They are apart because one file cannot hold both halves in one case body without each
    // fix becoming the other fix's merge conflict: a resolution that keeps one body silently
    // drops the other guard, and the suite still passes. The two cases below therefore name
    // their double after its own port, which is all they need; nothing here says where the port
    // came from.

    [Fact]
    public async Task RunUpdate_WithAPortOverride_BuildsTheWholeCommandLine()
    {
        var options = CreateFastOptions();
        options.WifiPortOverride = "COM42";

        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(options, runner);

        var firmwareDirectory = CreateFirmwareDirectory();

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), firmwareDirectory);

        Assert.NotNull(runner.LastRequest);
        Assert.Equal(
            ExpectedCommandLine(firmwareDirectory, "/p COM42 /d WINC1500 /v 19.7.7 /k /e /i aio /w"),
            runner.LastRequest!.Arguments);
    }

    [Fact]
    public async Task RunUpdate_WithoutAPortOverride_BuildsTheWholeCommandLineAroundTheResolvedPort()
    {
        var runner = SucceedingRunner();
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        var firmwareDirectory = CreateFirmwareDirectory();

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), firmwareDirectory);

        Assert.NotNull(runner.LastRequest);
        Assert.Equal(
            ExpectedCommandLine(firmwareDirectory, "/p COM7 /d WINC1500 /v 19.7.7 /k /e /i aio /w"),
            runner.LastRequest!.Arguments);
    }

    // ---------------------------------------------------------------------------------------
    // "The tool did not report success" — one verdict per failure shape
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_WhenTheToolTimesOut_ReportsTheBudgetItBlewAndWhatItHadPrinted()
    {
        var options = CreateFastOptions();
        options.WifiProcessTimeout = TimeSpan.FromSeconds(90);

        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: -1, timedOut: true, stdout: ["still working"])
        };
        var (updater, _) = CreateUpdater(options, runner);

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory()));

        var timeout = Assert.IsType<TimeoutException>(error.InnerException);
        Assert.Contains("90 seconds", timeout.Message, StringComparison.Ordinal);
        Assert.Contains("exit code -1", timeout.Message, StringComparison.Ordinal);
        Assert.Contains("still working", timeout.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunUpdate_WhenTheToolPrintedNothing_BlamesThePortItCouldNotOpen()
    {
        var runner = new FakeExternalProcessRunner { NextResult = Result(exitCode: 1) };
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        var message = await FlashFailureMessageAsync(updater, runner);

        Assert.Contains("produced no output", message, StringComparison.Ordinal);
        Assert.Contains("could not open the serial port", message, StringComparison.Ordinal);
        Assert.Contains("No process output captured.", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunUpdate_WhenTheToolWroteOnlyToStderr_SaysSoWithTheExitCode()
    {
        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 3, stderr: ["cannot open port"])
        };
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        var message = await FlashFailureMessageAsync(updater, runner);

        Assert.Contains("only to stderr", message, StringComparison.Ordinal);
        Assert.Contains("exit code 3", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunUpdate_WhenTheImageBuildFailed_DoesNotBlameTheDevice()
    {
        var runner = new FakeExternalProcessRunner
        {
            // Co-occurs with the generic device-side marker in the real tool output; the local
            // build failure has to win, because it happens before the device is ever contacted.
            NextResult = Result(
                exitCode: 1,
                stdout: ["Building programming image failed", "Programming device failed"])
        };
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        var message = await FlashFailureMessageAsync(updater, runner);

        Assert.Contains("failed to build the programming image", message, StringComparison.Ordinal);
        Assert.Contains("before contacting the device", message, StringComparison.Ordinal);
        Assert.DoesNotContain("reached the device", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunUpdate_WhenTheDeviceReportedAProgrammingFailure_SaysTheToolReachedIt()
    {
        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 1, stderr: ["Reading XO (offset) failed"])
        };
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        var message = await FlashFailureMessageAsync(updater, runner);

        Assert.Contains("reached the device but reported a programming failure", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunUpdate_WhenTheToolJustExited_ReportsTheExitCodeAndAnExcerptOfItsOutput()
    {
        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(
                exitCode: 7,
                stdout: ["out-1", "   ", "out-2", "out-3", "out-4", "out-5"],
                stderr: ["err-1", string.Empty, "err-2"])
        };
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        var message = await FlashFailureMessageAsync(updater, runner);

        Assert.Contains("exited with code 7 without completing the program", message, StringComparison.Ordinal);

        // stderr first (it is where the reason usually is), blank lines dropped, five lines max —
        // so out-4 and out-5 must not make it in.
        Assert.Contains("Process output excerpt: err-1 | err-2 | out-1 | out-2 | out-3", message, StringComparison.Ordinal);
        Assert.DoesNotContain("out-4", message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------
    // Retry policy
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_RetriesATransientBridgeFailureRoutedToStdout()
    {
        // Tool and script versions disagree about which stream these lines go to, so the
        // classifier scans both; keying on stderr alone would silently stop retrying.
        var runner = new FakeExternalProcessRunner();
        runner.ResultSequence.Enqueue(Result(exitCode: 1, stdout: [BridgeIdQueryFailure]));
        runner.ResultSequence.Enqueue(Result(exitCode: 0, stdout: [SuccessMarker]));

        var (updater, context) = CreateUpdater(CreateFastOptions(), runner);

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory());

        Assert.Equal(2, runner.RunCount);
        Assert.Equal(FirmwareUpdateState.Complete, context.CurrentState);
    }

    [Fact]
    public async Task RunUpdate_WhenEveryAttemptIsTransient_StopsAtTheConfiguredAttemptCount()
    {
        var options = CreateFastOptions();
        options.WifiFlashAttempts = 3;

        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 1, stderr: [ProgrammerInitFailure])
        };
        var (updater, _) = CreateUpdater(options, runner);

        await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory()));

        Assert.Equal(3, runner.RunCount);
    }

    [Fact]
    public async Task RunUpdate_WhenOnlyOneAttemptIsAllowed_DoesNotRetryATransientFailure()
    {
        var options = CreateFastOptions();
        options.WifiFlashAttempts = 1;

        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 1, stderr: [BridgeIdQueryFailure])
        };
        var (updater, _) = CreateUpdater(options, runner);

        await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory()));

        Assert.Equal(1, runner.RunCount);
    }

    [Fact]
    public async Task RunUpdate_WhenTheAttemptCountIsMisconfiguredToZero_StillRunsTheToolOnce()
    {
        // FirmwareUpdateServiceOptions.Validate rejects this, but the options object stays
        // mutable after the service is constructed, so the flow has to defend itself: zero
        // attempts would otherwise skip the loop entirely and return a null result.
        var options = CreateFastOptions();
        options.WifiFlashAttempts = 0;

        var runner = SucceedingRunner();
        var (updater, context) = CreateUpdater(options, runner);

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory());

        Assert.Equal(1, runner.RunCount);
        Assert.Equal(FirmwareUpdateState.Complete, context.CurrentState);
    }

    [Fact]
    public async Task RunUpdate_GivesEachAttemptItsOwnRequestSoThePromptResponderIsNeverSpent()
    {
        var runner = new FakeExternalProcessRunner();
        runner.ResultSequence.Enqueue(Result(exitCode: 1, stdout: [WincBootPrompt, BridgeIdQueryFailure]));
        runner.ResultSequence.Enqueue(Result(exitCode: 0, stdout: [WincBootPrompt, SuccessMarker]));

        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory());

        Assert.Equal(2, runner.Requests.Count);
        Assert.NotSame(runner.Requests[0], runner.Requests[1]);

        // The responder answers once per run. A shared (already-spent) responder would leave the
        // retry's WINC prompt unanswered and the tool blocked on stdin.
        Assert.Equal(2, runner.PromptResponses.Count);
        Assert.All(runner.PromptResponses, entry => Assert.Equal(string.Empty, entry.Response));
    }

    // ---------------------------------------------------------------------------------------
    // The interactive stdin prompt handshake
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_AtTheWincBootPrompt_ActivatesTheBridgeThenSendsContinue()
    {
        var activations = 0;
        var options = CreateFastOptions();
        options.WifiBridgeActivationCallback = _ =>
        {
            activations++;
            return Task.CompletedTask;
        };

        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 0, stdout: [WincBootPrompt, SuccessMarker])
        };
        var (updater, _) = CreateUpdater(options, runner);

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory());

        Assert.Equal(1, activations);
        var prompt = Assert.Single(runner.PromptResponses);
        Assert.Equal(WincBootPrompt, prompt.Line);
        Assert.Equal(string.Empty, prompt.Response);
    }

    [Fact]
    public async Task RunUpdate_WhenTheWincBootPromptRepeats_AnswersItOnlyOnce()
    {
        var activations = 0;
        var options = CreateFastOptions();
        options.WifiBridgeActivationCallback = _ =>
        {
            activations++;
            return Task.CompletedTask;
        };

        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 0, stdout: [WincBootPrompt, WincBootPrompt, SuccessMarker])
        };
        var (updater, _) = CreateUpdater(options, runner);

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory());

        // A second continue line would be read by the tool as input to whatever it asks next.
        Assert.Single(runner.PromptResponses);
        Assert.Equal(1, activations);
    }

    [Fact]
    public async Task RunUpdate_WhenOnlyTheGenericContinuePromptAppears_StillAnswersIt()
    {
        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 0, stdout: [ContinuePrompt, SuccessMarker])
        };
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory());

        var prompt = Assert.Single(runner.PromptResponses);
        Assert.Equal(ContinuePrompt, prompt.Line);
    }

    [Fact]
    public async Task RunUpdate_WhenTheContinuePromptFollowsTheBootPrompt_DoesNotAnswerTwice()
    {
        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 0, stdout: [WincBootPrompt, ContinuePrompt, SuccessMarker])
        };
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory());

        var prompt = Assert.Single(runner.PromptResponses);
        Assert.Equal(WincBootPrompt, prompt.Line);
    }

    [Fact]
    public async Task RunUpdate_WhenTheBridgeActivationCallbackThrows_StillFinishesTheFlash()
    {
        var options = CreateFastOptions();
        options.WifiBridgeActivationCallback =
            _ => Task.FromException(new InvalidOperationException("no bridge here"));

        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 0, stdout: [WincBootPrompt, SuccessMarker])
        };
        var (updater, context) = CreateUpdater(options, runner);

        await RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory());

        // Best-effort by design: the tool may still reach the WINC, and the success marker —
        // not the callback — is the authority on the outcome.
        Assert.Equal(FirmwareUpdateState.Complete, context.CurrentState);
        Assert.Single(runner.PromptResponses);
    }

    [Fact]
    public async Task RunUpdate_CanceledDuringTheBridgeActivationCallback_CancelsItAndSendsNoContinue()
    {
        using var cts = new CancellationTokenSource();
        var options = CreateFastOptions();
        var observedCancel = false;
        options.WifiBridgeActivationCallback = async token =>
        {
            cts.Cancel();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                observedCancel = true;
                throw;
            }
        };

        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 0, stdout: [WincBootPrompt, SuccessMarker])
        };
        var (updater, _) = CreateUpdater(options, runner);

        await Record.ExceptionAsync(() => RunUpdateAsync(
            updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory(), cancellationToken: cts.Token));

        Assert.True(observedCancel);
        Assert.DoesNotContain(runner.PromptResponses, prompt => prompt.Response == string.Empty);
    }

    // ---------------------------------------------------------------------------------------
    // Progress
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_MapsTheToolsFlashProgressIntoTheProgrammingBand()
    {
        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(
                exitCode: 0,
                stdout: ["begin write operation", "begin read operation", SuccessMarker])
        };
        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        var reports = new List<FirmwareUpdateProgress>();
        await RunUpdateAsync(
            updater,
            new FakeStreamingDevice("COM7"),
            CreateFirmwareDirectory(),
            new ListProgress(reports));

        var programming = reports
            .Where(r => r.State == FirmwareUpdateState.Programming)
            .Select(r => r.PercentComplete)
            .ToList();

        // The tool's own 0-100 is squeezed into 20-90 so the bar keeps room for the prep that
        // came before and the reconnect that follows: write start (5) -> 23.5, read start
        // (60) -> 62.
        Assert.Contains(programming, p => Math.Abs(p - 23.5) < 0.001);
        Assert.Contains(programming, p => Math.Abs(p - 62) < 0.001);
        Assert.All(programming, p => Assert.InRange(p, 20, 90));
    }

    // ---------------------------------------------------------------------------------------
    // CheckStatusAsync against a mutable options object
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task CheckStatus_RereadsTheRetryBudgetOnEveryProbe()
    {
        var options = CreateFastOptions();
        options.WifiChipInfoMaximumAttempts = 1;

        var (updater, _) = CreateUpdater(options, new FakeExternalProcessRunner());
        var device = new FakeWifiChipInfoDevice("COM7");

        var first = await updater.CheckStatusAsync(device, CancellationToken.None);
        Assert.Equal(WifiFirmwareStatusReason.ChipInfoUnavailable, first.Reason);
        Assert.Equal(1, device.ChipInfoQueryCount);

        // A host that widens the budget between calls gets the budget it asked for; a cached
        // projection would keep spending the old one.
        options.WifiChipInfoMaximumAttempts = 3;

        var second = await updater.CheckStatusAsync(device, CancellationToken.None);
        Assert.Equal(WifiFirmwareStatusReason.ChipInfoUnavailable, second.Reason);
        Assert.Equal(4, device.ChipInfoQueryCount);
    }

    [Fact]
    public async Task CheckStatus_WhenThePowerOnCommandThrows_StillProbesAndSkipsTheSettleWait()
    {
        var options = CreateFastOptions();
        options.PowerOnWifiModuleBeforeProbe = true;

        // Long enough that waiting it out is unmistakable if the skip regresses.
        options.PowerOnWifiModuleSettleDelay = TimeSpan.FromSeconds(30);

        var download = new FakeFirmwareDownloadService { LatestWifiRelease = Release("19.7.7") };
        var (updater, _) = CreateUpdater(options, new FakeExternalProcessRunner(), download);

        var device = new FakeWifiChipInfoDevice("COM7")
        {
            DefaultChipInfoResponse = () => ChipInfo("19.7.7"),
            OnCommandSent = command =>
            {
                if (command == "SYSTem:POWer:STATe 1")
                {
                    throw new IOException("port went away");
                }
            }
        };

        var stopwatch = Stopwatch.StartNew();
        var status = await updater.CheckStatusAsync(device, CancellationToken.None);
        stopwatch.Stop();

        Assert.Equal(WifiFirmwareStatusReason.UpToDate, status.Reason);
        Assert.Equal(1, device.ChipInfoQueryCount);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(5),
            $"There is nothing to settle when the power-on send failed, but the probe waited {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task CheckStatus_WhenAlreadyCanceled_NeverPowersOnTheModule()
    {
        var options = CreateFastOptions();
        options.PowerOnWifiModuleBeforeProbe = true;

        var (updater, _) = CreateUpdater(options, new FakeExternalProcessRunner());
        var device = new FakeWifiChipInfoDevice("COM7");

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => updater.CheckStatusAsync(device, cts.Token));

        Assert.Empty(device.SentCommands);
        Assert.Equal(0, device.ChipInfoQueryCount);
    }

    [Fact]
    public async Task CheckStatus_WhenTheDeviceCannotAnswerLanQueries_StillStatesTheBarItJudgedAgainst()
    {
        var options = CreateFastOptions();
        options.MinimumSupportedWifiFirmwareVersion = new FirmwareVersion(19, 7, 7, 0, null, 0);

        var (updater, _) = CreateUpdater(options, new FakeExternalProcessRunner());

        // A plain streaming device is not an IWifiChipInfoProvider, so the probe never runs.
        var status = await updater.CheckStatusAsync(new FakeStreamingDevice("COM7"), CancellationToken.None);

        Assert.Equal(WifiFirmwareStatusReason.DeviceDoesNotSupportWifiQuery, status.Reason);
        Assert.False(status.IsUpToDate);

        // Reported even here: a caller must always be able to say what bar it was judging
        // against, including on the paths that never got to read the device.
        Assert.Equal(new FirmwareVersion(19, 7, 7, 0, null, 0), status.MinimumSupportedVersion);

        // Three-state on purpose — "could not tell", not "below the minimum".
        Assert.Null(status.MeetsMinimumSupportedVersion);
    }

    // ---------------------------------------------------------------------------------------
    // Bridge-entry and bridge-exit command sequence (#853)
    // ---------------------------------------------------------------------------------------
    //
    // These cases assert the ORDERED list of SCPI commands the updater puts on the wire, because
    // the whole defect was which commands go out and in what order. The firmware has two WiFi
    // update-mode states and LAN:APPLY means the opposite thing in each one:
    //
    //   normal --LAN:FWUpdate--> requested --LAN:APPLY--> bridged --LAN:APPLY--> normal
    //
    // So "send the exit, then an apply" is recovery from "bridged" and is the bug from
    // "requested". A test that only checked a return value could not tell the two apart.

    [Fact]
    public async Task RunUpdate_EntersTheBridgeBeforeItRunsTheFlashTool()
    {
        // LAN:FWUpdate only raises the firmware's request flag; the LAN:APPLY after it is what
        // runs the WiFi manager's REINIT, brings the USB-to-WINC bridge up and turns transparent
        // mode on. The updater used to send the request and nothing else, so the flash tool was
        // launched against a device that was still answering its own console and had no bridge.
        var device = new FakeStreamingDevice("COM7");
        var runner = SucceedingRunner();

        // The claim is not just "an apply was sent at some point" but "the bridge was entered
        // before the tool was launched", so the command list is sampled at the launch itself.
        List<string>? commandsAtToolLaunch = null;
        runner.OnRun = () => commandsAtToolLaunch = [.. device.SentCommands];

        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        await RunUpdateAsync(updater, device, CreateFirmwareDirectory());

        Assert.Equal(
            [
                "SYSTem:POWer:STATe 1",
                "SYSTem:COMMUnicate:LAN:FWUpdate",
                "SYSTem:COMMunicate:LAN:APPLY",
                "SYSTem:USB:SetTransparentMode 0",
                "SYSTem:COMMunicate:LAN:ENAbled 1",
                "SYSTem:COMMunicate:LAN:APPLY",
                "SYSTem:COMMunicate:LAN:SAVE"
            ],
            device.SentCommands);

        Assert.Equal(
            [
                "SYSTem:POWer:STATe 1",
                "SYSTem:COMMUnicate:LAN:FWUpdate",
                "SYSTem:COMMunicate:LAN:APPLY"
            ],
            commandsAtToolLaunch);
    }

    [Fact]
    public async Task RunUpdate_WhenTheFlashFailsAfterTheBridgeWasEntered_SendsTheApplyThatLeavesIt()
    {
        // The device is bridged when the flash fails, so the two-command exit is right here: the
        // transparent-mode exit hands the port back to the SCPI console and the apply takes the
        // WiFi manager out of its bridge-mode state machine.
        var device = new FakeStreamingDevice("COM7");
        var runner = new FakeExternalProcessRunner
        {
            NextResult = Result(exitCode: 1, stdout: ["some output"], stderr: ["fatal"])
        };

        var (updater, _) = CreateUpdater(CreateFastOptions(), runner);

        await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, device, CreateFirmwareDirectory()));

        Assert.Equal(
            [
                "SYSTem:POWer:STATe 1",
                "SYSTem:COMMUnicate:LAN:FWUpdate",
                "SYSTem:COMMunicate:LAN:APPLY",
                "SYSTem:USB:SetTransparentMode 0",
                "SYSTem:COMMunicate:LAN:APPLY"
            ],
            device.SentCommands);

        // A failed flash must not persist a network configuration.
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:ENAbled 1", device.SentCommands);
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:SAVE", device.SentCommands);
    }

    [Fact]
    public async Task RunUpdate_WhenCanceledBeforeTheBridgeWasEntered_RebootsToClearTheRequest()
    {
        // The dangerous case. The update was requested but the apply that enters the bridge never
        // went out, so the device still answers its console — while holding the firmware's update
        // request. Three answers, and only one of them is safe. Sending the exit and then an apply
        // unconditionally (the original) ENTERS the bridge from here and leaves the console dead
        // until a power cycle. Withholding the apply keeps the console but leaves the request
        // armed, and the firmware clears it only on a REINIT taken from inside the bridge — so the
        // next LAN:APPLY from anywhere bridges the device, Core's own network-configuration apply
        // and chip-info kick included, with no recovery watching. Driving the device through the
        // bridge to consume the request depends on the queued entry landing inside the entry
        // window, and the firmware's bridge init turns transparent mode back ON, so a late entry
        // re-silences the console. A reboot drops the flag out of RAM with none of that: no queued
        // transition, no apply gate, no window to lose. Nothing was flashed on this path.
        using var cts = new CancellationTokenSource();
        var device = new FakeStreamingDevice("COM7");
        device.OnCommandSent = command =>
        {
            if (command == "SYSTem:COMMUnicate:LAN:FWUpdate")
            {
                cts.Cancel();
            }
        };

        var options = CreateFastOptions();
        // Positive so the pace between the request and the apply is a real await point. The token
        // is already cancelled when that wait starts, so the case holds by construction and not
        // by a race between a timer and a cancel.
        options.PostWifiFirmwareModeDelay = TimeSpan.FromMilliseconds(10);

        var (updater, _) = CreateUpdater(options, SucceedingRunner());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => updater.RunUpdateAsync(
                device,
                CreateFirmwareDirectory(),
                progress: null,
                skipVersionCheck: true,
                firmwareVersion: null,
                cts.Token));

        Assert.Equal(
            [
                "SYSTem:POWer:STATe 1",
                "SYSTem:COMMUnicate:LAN:FWUpdate",
                "SYSTem:USB:SetTransparentMode 0",
                "SYSTem:REboot"
            ],
            device.SentCommands);

        // Said on its own terms, because it is the one command that must never appear in this
        // state: there is no bridge to leave, and an apply would build one.
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:APPLY", device.SentCommands);

        // And the reboot is the point — without it the device keeps the request and the next
        // apply from anywhere bridges it.
        Assert.Equal("SYSTem:REboot", device.SentCommands[^1]);

        // Still no network configuration written off the back of a cancelled flash.
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:ENAbled 1", device.SentCommands);
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:SAVE", device.SentCommands);
    }

    [Fact]
    public async Task RunUpdate_WhenCanceledAfterTheBridgeEntryWindowClosed_SendsTheApplyThatLeavesIt()
    {
        // The mirror image: the apply that enters the bridge is already on the wire AND its entry
        // window has closed, so the device may be bridged and the exit must go out. Here the
        // recovery apply is the one that LEAVES the bridge, which is why it is withheld in the case
        // above and sent in this one.
        using var cts = new CancellationTokenSource();
        var device = new FakeStreamingDevice("COM7");
        device.OnCommandSent = command =>
        {
            if (command == "SYSTem:COMMunicate:LAN:APPLY")
            {
                cts.Cancel();
            }
        };

        var options = CreateFastOptions();
        // The entry window is zero, so it closes between two statements with no await in between:
        // the updater is at "bridged" by construction by the time the cancel can be observed, and
        // the case does not depend on a timer beating a token.
        options.PostWifiBridgeEntryDelay = TimeSpan.Zero;
        // The await point that observes the already-requested cancel, one step past the window.
        options.PostWifiDisconnectPortReleaseDelay = TimeSpan.FromMilliseconds(10);

        var (updater, _) = CreateUpdater(options, SucceedingRunner());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => updater.RunUpdateAsync(
                device,
                CreateFirmwareDirectory(),
                progress: null,
                skipVersionCheck: true,
                firmwareVersion: null,
                cts.Token));

        Assert.Equal(
            [
                "SYSTem:POWer:STATe 1",
                "SYSTem:COMMUnicate:LAN:FWUpdate",
                "SYSTem:COMMunicate:LAN:APPLY",
                "SYSTem:USB:SetTransparentMode 0",
                "SYSTem:COMMunicate:LAN:APPLY"
            ],
            device.SentCommands);

        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:ENAbled 1", device.SentCommands);
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:SAVE", device.SentCommands);
    }

    [Fact]
    public async Task RunUpdate_WhenCanceledWhileTheBridgeEntryIsStillPending_WaitsOutTheWindowBeforeTheExit()
    {
        // The third state, and the one that reads like the bridged case but is not. LAN:APPLY only
        // QUEUES the bridge entry: the firmware's WiFi manager consumes the request flag on its
        // next REINIT. So while the entry window is still open the flag can still be set, and an
        // apply sent now can land before that REINIT and ENTER the bridge — the same wrong
        // direction as an apply from "requested" (#853). The queued transition cannot be called
        // back, so recovery has to let it land first.
        //
        // The claim under test is therefore about WHEN, not only about what: the exit sequence must
        // not go on the wire until the entry window has run out. Asserted as a lower bound, which
        // can only fail if the wait is missing.
        var entryWindow = TimeSpan.FromMilliseconds(400);

        using var cts = new CancellationTokenSource();
        var device = new FakeStreamingDevice("COM7");

        var sinceCancel = new Stopwatch();
        TimeSpan? elapsedAtExit = null;
        device.OnCommandSent = command =>
        {
            // Guarded on the stopwatch, because the recovery sends LAN:APPLY again and the first
            // sighting is the one that marks the start of the pending window.
            if (command == "SYSTem:COMMunicate:LAN:APPLY" && !sinceCancel.IsRunning)
            {
                cts.Cancel();
                sinceCancel.Start();
            }
            else if (command == "SYSTem:USB:SetTransparentMode 0")
            {
                elapsedAtExit = sinceCancel.Elapsed;
            }
        };

        var options = CreateFastOptions();
        // Positive, so the wait after the bridge-entering apply is a real await point that the
        // already-requested cancel is observed at — leaving the updater in the pending state.
        options.PostWifiBridgeEntryDelay = entryWindow;

        var (updater, _) = CreateUpdater(options, SucceedingRunner());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => updater.RunUpdateAsync(
                device,
                CreateFirmwareDirectory(),
                progress: null,
                skipVersionCheck: true,
                firmwareVersion: null,
                cts.Token));

        // The commands are the bridged set: the entry is queued and will land, so the device has
        // to be taken back out of the bridge, not left to enter it.
        Assert.Equal(
            [
                "SYSTem:POWer:STATe 1",
                "SYSTem:COMMUnicate:LAN:FWUpdate",
                "SYSTem:COMMunicate:LAN:APPLY",
                "SYSTem:USB:SetTransparentMode 0",
                "SYSTem:COMMunicate:LAN:APPLY"
            ],
            device.SentCommands);

        // The point of the case. Before the fix the exit went out within the transparent-mode
        // settle of the cancel — deep inside the window in which the first apply is still pending
        // — so the recovery apply entered the bridge it was meant to leave. The bound is below the
        // window to leave room for timer granularity; it is still far above the ~0 ms the
        // unfixed path produced.
        Assert.NotNull(elapsedAtExit);
        Assert.True(
            elapsedAtExit >= TimeSpan.FromMilliseconds(300),
            $"The bridge exit went out {elapsedAtExit!.Value.TotalMilliseconds:F0} ms after the cancel, " +
            $"inside the {entryWindow.TotalMilliseconds:F0} ms window in which the first apply is still " +
            "pending. The recovery apply can enter the bridge from there.");

        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:ENAbled 1", device.SentCommands);
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:SAVE", device.SentCommands);
    }

    // ---------------------------------------------------------------------------------------
    // Recovery when the device never reconnects (#1114)
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RunUpdate_WhenTheFlashFailsAndTheDeviceNeverReconnects_SendsTheExitOnTheRawPort()
    {
        // A board left in transparent mode answers nothing, so it cannot reconnect, and the
        // managed-connection exit can never go out. Before #1114 the recovery logged and stopped
        // there and the board looked dead until a power cycle.
        var device = new FakeStreamingDevice("Nq1", serialPortName: "COM7")
        {
            ConnectFailuresBeforeSuccess = int.MaxValue
        };

        var rawExits = new List<string>();
        var options = CreateFastOptions();
        options.VerifyingTimeout = TimeSpan.FromMilliseconds(50); // the recovery's reconnect budget
        options.RawWifiBridgeExit = (port, _) =>
        {
            rawExits.Add(port);
            return Task.CompletedTask;
        };

        var runner = new FakeExternalProcessRunner { NextResult = Result(exitCode: 1, stderr: ["fatal"]) };
        var (updater, _) = CreateUpdater(options, runner);

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, device, CreateFirmwareDirectory()));

        Assert.Equal(FirmwareUpdateState.Programming, error.FailedState);
        Assert.Equal(["COM7"], rawExits);

        // Nothing past prep went down the managed connection, which never came back.
        Assert.Equal(
            ["SYSTem:POWer:STATe 1", "SYSTem:COMMUnicate:LAN:FWUpdate", "SYSTem:COMMunicate:LAN:APPLY"],
            device.SentCommands);
    }

    [Fact]
    public async Task RunUpdate_WhenTheDeviceReconnects_DoesNotUseTheRawPort()
    {
        // The raw port is only the fallback. A device that comes back gets the managed exit.
        var device = new FakeStreamingDevice("COM7");
        var rawExits = new List<string>();
        var options = CreateFastOptions();
        options.RawWifiBridgeExit = (port, _) =>
        {
            rawExits.Add(port);
            return Task.CompletedTask;
        };

        var runner = new FakeExternalProcessRunner { NextResult = Result(exitCode: 1, stderr: ["fatal"]) };
        var (updater, _) = CreateUpdater(options, runner);

        await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, device, CreateFirmwareDirectory()));

        Assert.Empty(rawExits);
        Assert.Equal("SYSTem:COMMunicate:LAN:APPLY", device.SentCommands[^1]);
        Assert.Contains("SYSTem:USB:SetTransparentMode 0", device.SentCommands);
    }

    [Fact]
    public async Task RunUpdate_WhenTheRawExitFails_TheFlashFailureIsStillWhatTheCallerSees()
    {
        // The recovery is best-effort: a raw port that cannot be opened must not replace the
        // failure the caller needs to see.
        var device = new FakeStreamingDevice("COM7") { ConnectFailuresBeforeSuccess = int.MaxValue };
        var options = CreateFastOptions();
        options.VerifyingTimeout = TimeSpan.FromMilliseconds(50);
        options.RawWifiBridgeExit = (_, _) => throw new IOException("The port is gone.");

        var runner = new FakeExternalProcessRunner { NextResult = Result(exitCode: 1, stderr: ["fatal"]) };
        var (updater, _) = CreateUpdater(options, runner);

        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, device, CreateFirmwareDirectory()));

        Assert.Equal(FirmwareUpdateState.Programming, error.FailedState);
        Assert.IsType<IOException>(error.InnerException);
        Assert.Contains("never reported", error.InnerException!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunUpdate_WhenTheDeviceDropsWhileTheBridgeEntryIsPending_WaitsOutTheWindowBeforeTheRawExit()
    {
        // The pending state owes the rest of the entry window before any exit (see
        // RunUpdate_WhenCanceledWhileTheBridgeEntryIsStillPending_WaitsOutTheWindowBeforeTheExit).
        // The raw exit is no different: sent into a held apply gate it is rejected. Here the
        // reconnect budget is shorter than the window, so the fallback has to wait the remainder.
        var entryWindow = TimeSpan.FromMilliseconds(400);

        using var cts = new CancellationTokenSource();
        var device = new FakeStreamingDevice("COM7");
        var sinceCancel = new Stopwatch();
        device.OnCommandSent = command =>
        {
            if (command == "SYSTem:COMMunicate:LAN:APPLY" && !sinceCancel.IsRunning)
            {
                // The USB link drops with the entry still pending, and does not come back.
                device.Disconnect();
                device.ConnectFailuresBeforeSuccess = int.MaxValue;
                cts.Cancel();
                sinceCancel.Start();
            }
        };

        TimeSpan? elapsedAtRawExit = null;
        var options = CreateFastOptions();
        options.PostWifiBridgeEntryDelay = entryWindow;
        options.VerifyingTimeout = TimeSpan.FromMilliseconds(50);
        options.RawWifiBridgeExit = (_, _) =>
        {
            elapsedAtRawExit = sinceCancel.Elapsed;
            return Task.CompletedTask;
        };

        var (updater, _) = CreateUpdater(options, SucceedingRunner());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => updater.RunUpdateAsync(
                device,
                CreateFirmwareDirectory(),
                progress: null,
                skipVersionCheck: true,
                firmwareVersion: null,
                cts.Token));

        Assert.NotNull(elapsedAtRawExit);
        Assert.True(
            elapsedAtRawExit >= TimeSpan.FromMilliseconds(300),
            $"The raw bridge exit went out {elapsedAtRawExit!.Value.TotalMilliseconds:F0} ms after the cancel, " +
            $"inside the {entryWindow.TotalMilliseconds:F0} ms window in which the first apply is still pending.");
    }

    [Fact]
    public async Task RunUpdate_WhenTheDeviceDropsWithTheUpdateOnlyRequested_NeverSendsTheRawExit()
    {
        // From "requested" the exit's LAN:APPLY would ENTER the bridge, so the raw fallback is
        // reserved for the two bridge states.
        using var cts = new CancellationTokenSource();
        var device = new FakeStreamingDevice("COM7");
        device.OnCommandSent = command =>
        {
            if (command == "SYSTem:COMMUnicate:LAN:FWUpdate")
            {
                device.Disconnect();
                device.ConnectFailuresBeforeSuccess = int.MaxValue;
                cts.Cancel();
            }
        };

        var rawExits = new List<string>();
        var options = CreateFastOptions();
        options.PostWifiFirmwareModeDelay = TimeSpan.FromMilliseconds(10);
        options.VerifyingTimeout = TimeSpan.FromMilliseconds(50);
        options.RawWifiBridgeExit = (port, _) =>
        {
            rawExits.Add(port);
            return Task.CompletedTask;
        };

        var (updater, _) = CreateUpdater(options, SucceedingRunner());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => updater.RunUpdateAsync(
                device,
                CreateFirmwareDirectory(),
                progress: null,
                skipVersionCheck: true,
                firmwareVersion: null,
                cts.Token));

        Assert.Empty(rawExits);
        Assert.Equal(["SYSTem:POWer:STATe 1", "SYSTem:COMMUnicate:LAN:FWUpdate"], device.SentCommands);
    }

    // ---------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------

    private static (WifiModuleUpdater Updater, FirmwareUpdateContext Context) CreateUpdater(
        FirmwareUpdateServiceOptions options,
        IExternalProcessRunner runner,
        IFirmwareDownloadService? downloadService = null)
    {
        var context = new FirmwareUpdateContext(
            eventSender: new object(),
            NullLogger.Instance,
            options);

        return (
            new WifiModuleUpdater(context, runner, downloadService ?? new FakeFirmwareDownloadService()),
            context);
    }

    /// <summary>
    /// Runs the update with the version check skipped, so the flash mechanics under test are not
    /// also exercising the chip-info probe. The probe has its own tests below. Flashes
    /// <see cref="TestFirmwareVersion"/>, which the default template passes as <c>/v</c>.
    /// </summary>
    private static Task RunUpdateAsync(
        WifiModuleUpdater updater,
        IStreamingDevice device,
        string firmwarePath,
        IProgress<FirmwareUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return updater.RunUpdateAsync(
            device,
            firmwarePath,
            progress,
            skipVersionCheck: true,
            TestFirmwareVersion,
            cancellationToken);
    }

    /// <summary>
    /// Runs a flash that is scripted to fail and returns the message chain, so a test can assert
    /// on the verdict the updater produced for that particular failure shape.
    /// </summary>
    private async Task<string> FlashFailureMessageAsync(
        WifiModuleUpdater updater,
        FakeExternalProcessRunner runner)
    {
        var error = await Assert.ThrowsAsync<FirmwareUpdateException>(
            () => RunUpdateAsync(updater, new FakeStreamingDevice("COM7"), CreateFirmwareDirectory()));

        var inner = Assert.IsType<IOException>(error.InnerException);

        // The tool ran; only the success marker was missing. A retry here would mean the failure
        // was misclassified as transient.
        Assert.Equal(1, runner.RunCount);
        Assert.Contains("never reported", inner.Message, StringComparison.Ordinal);

        return inner.Message;
    }

    private static FakeExternalProcessRunner SucceedingRunner() => new()
    {
        NextResult = Result(exitCode: 0, stdout: [SuccessMarker])
    };

    private static ExternalProcessResult Result(
        int exitCode,
        bool timedOut = false,
        string[]? stdout = null,
        string[]? stderr = null)
    {
        return new ExternalProcessResult(
            exitCode,
            timedOut,
            TimeSpan.FromMilliseconds(10),
            stdout ?? [],
            stderr ?? []);
    }

    private static WifiChipInfo ChipInfo(string version) => new()
    {
        ChipId = 0x1503,
        FirmwareVersion = version,
        BuildDate = "2026-01-01"
    };

    private static FirmwareReleaseInfo Release(string version)
    {
        Assert.True(FirmwareVersion.TryParse(version, out var parsed));
        return new FirmwareReleaseInfo
        {
            Version = parsed,
            TagName = "v" + version,
            IsPreRelease = false
        };
    }

    private static FirmwareUpdateServiceOptions CreateFastOptions() => new()
    {
        PollInterval = TimeSpan.FromMilliseconds(5),
        PreparingDeviceTimeout = TimeSpan.FromSeconds(10),
        ProgrammingTimeout = TimeSpan.FromSeconds(10),
        VerifyingTimeout = TimeSpan.FromSeconds(10),
        WifiProcessTimeout = TimeSpan.FromSeconds(10),

        // Every lifecycle wait below models something the fakes do not have: a device settling,
        // an OS releasing a COM handle, a WINC finishing bridge init. Collapsed to nothing so
        // these tests measure behavior rather than sleep.
        PostWifiFirmwareModeDelay = TimeSpan.Zero,
        PostWifiBridgeEntryDelay = TimeSpan.Zero,
        PostWifiDisconnectPortReleaseDelay = TimeSpan.Zero,
        PostWifiReconnectDelay = TimeSpan.Zero,
        PostUsbTransparentModeExitDelay = TimeSpan.Zero,
        PostReconnectStaleHandleDelay = TimeSpan.Zero,
        WifiBootPromptResponseDelay = TimeSpan.Zero,
        PowerOnWifiModuleSettleDelay = TimeSpan.Zero,
        WifiFlashRetryDelay = TimeSpan.FromMilliseconds(1),
        WifiChipInfoRetryDelay = TimeSpan.Zero,
        WifiChipInfoTotalTimeout = TimeSpan.FromSeconds(10),

        // Never a real serial port from a unit test. Tests that care replace it with a recorder.
        RawWifiBridgeExit = (_, _) => Task.CompletedTask
    };

    /// <summary>
    /// The whole <c>Arguments</c> string the updater is expected to produce for a tool found
    /// under <paramref name="firmwareDirectory"/>, given the already-substituted
    /// <paramref name="toolArguments"/>.
    /// </summary>
    /// <remarks>
    /// Only the shell wrapper differs by platform; the substituted values do not. The wrapper's
    /// exact shape is pinned on its own by
    /// <c>RunUpdate_RunsACmdToolThroughTheWindowsShellAndAnythingElseDirectly</c> and,
    /// exhaustively, by <c>WincFlashCommandLineTests</c>. What these cases are for is the value
    /// substitution, which is why that half is written out literally by every caller.
    /// </remarks>
    private static string ExpectedCommandLine(string firmwareDirectory, string toolArguments)
    {
        if (!OperatingSystem.IsWindows())
        {
            return toolArguments;
        }

        var toolPath = Path.Combine(firmwareDirectory, "winc_flash_tool.cmd");
        return $"/d /s /v:off /c \"\"{toolPath}\" {toolArguments}\"";
    }

    private string CreateFirmwareDirectory(string? namePrefix = null)
    {
        var directory = CreateTempDirectory(namePrefix);
        File.WriteAllText(Path.Combine(directory, "winc_flash_tool.cmd"), "@echo off");
        return directory;
    }

    private string CreateTempDirectory(string? namePrefix = null)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"{namePrefix ?? "daqifi-core-tests"}-{Guid.NewGuid():N}");

        Directory.CreateDirectory(directory);
        _tempDirectories.Add(directory);
        return directory;
    }

    private sealed class ListProgress(ICollection<FirmwareUpdateProgress> reports)
        : IProgress<FirmwareUpdateProgress>
    {
        public void Report(FirmwareUpdateProgress value) => reports.Add(value);
    }
}
