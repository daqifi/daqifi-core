using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Daqifi.Core.Firmware;
using Daqifi.Core.Firmware.Internal;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>
/// Timeout, kill and output-drain behaviour of <see cref="ProcessExternalProcessRunner"/>
/// (issue #845).
/// </summary>
/// <remarks>
/// <para>
/// The runner had no tests at all, so nothing pinned either of the two things that can hang a
/// firmware update: the kill that a timeout performs, and the wait for the redirected output.
/// The cases below drive the runner through an injected <see cref="IProcessHandle"/>, so the
/// ordering is exercised on every platform - the defects themselves only appear on Windows,
/// where the WiFi flash tool is a <c>.cmd</c> launcher that starts a worker and returns.
/// </para>
/// <para>
/// Every case has a hard bound (<see cref="HardBound"/>). A regression therefore fails one test
/// after ten seconds instead of hanging the whole suite.
/// </para>
/// </remarks>
public class ProcessExternalProcessRunnerTests
{
    /// <summary>
    /// Wall-clock ceiling for one run. Far above every configured timeout below, so it is only
    /// ever reached by code that does not come back at all.
    /// </summary>
    private static readonly TimeSpan HardBound = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Wall-clock ceiling for a case that starts a real process. Generous, because it has to
    /// cover whatever a loaded CI runner charges for process startup - it is a hang detector,
    /// not a performance assertion. Nothing a case asserts may depend on startup beating it.
    /// </summary>
    private static readonly TimeSpan RealProcessBound = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a real process the cases below start keeps running on its own. Long enough that
    /// a run which ends sooner can only have ended because the runner ended it.
    /// </summary>
    private static readonly TimeSpan RealProcessLifetime = TimeSpan.FromSeconds(120);

    /// <summary>
    /// How long the Windows case below waits for its process family to get into position.
    /// Deliberately well inside <see cref="RealProcessBound"/>, so a family that never gets
    /// there fails saying what state it reached instead of as a bare run-level timeout.
    /// </summary>
    private static readonly TimeSpan RealProcessSetUpBound = TimeSpan.FromSeconds(30);

    /// <summary>Request timeout used by the cases that must time out.</summary>
    private static readonly TimeSpan ShortProcessTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>Output-drain bound injected into the runner, to keep the suite quick.</summary>
    private static readonly TimeSpan ShortDrainTimeout = TimeSpan.FromMilliseconds(250);

    [Fact]
    public async Task RunAsync_WhenTheProcessExitsNormally_ReturnsItsOutputAndKillsNothing()
    {
        using var handle = new FakeProcessHandle();
        var runner = NewRunner(handle);
        var request = NewRequest(TimeSpan.FromSeconds(30));

        handle.Out.WriteLine("verify passed");
        handle.Error.WriteLine("a warning");
        handle.Exit(0);

        var result = await RunWithinBoundAsync(runner, request, "a process that exits at once");

        Assert.False(result.TimedOut, "the process exited inside its timeout");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["verify passed"], result.StandardOutputLines);
        Assert.Equal(["a warning"], result.StandardErrorLines);
        Assert.Equal(0, handle.KillAttempts);
    }

    [Fact]
    public async Task RunAsync_WhenTheProcessOutlivesItsTimeout_ReportsTheTimeoutAndKillsTheTree()
    {
        using var handle = new FakeProcessHandle();
        var runner = NewRunner(handle);

        // The process answers the kill, which is the well-behaved case.
        handle.OnKill = () => handle.Exit(-1);

        var result = await RunWithinBoundAsync(
            runner,
            NewRequest(ShortProcessTimeout),
            "a process that never exits on its own");

        Assert.True(result.TimedOut, "the process outlived its timeout");
        Assert.Equal(1, handle.KillAttempts);

        // A lower bound on Duration is deliberately not asserted. The timeout runs on a
        // CancellationTokenSource timer and Duration comes from a Stopwatch, and the two clocks
        // disagree by up to one timer tick, so such an assertion flakes rather than pins.
        Assert.True(
            result.Duration < HardBound,
            $"the run must be bounded; it reported {result.Duration.TotalSeconds:F1} s");
    }

    [Fact]
    public async Task RunAsync_WhenTheLauncherExitsAndAChildHoldsThePipes_ReturnsInsteadOfWaitingForTheChild()
    {
        // Defect 1 and 2 together, and the case that actually hangs a WiFi update: the .cmd
        // launcher starts a worker and returns. WaitForExitAsync therefore completes, no timeout
        // ever fires, and the worker keeps the inherited stdout/stderr open. Before the fix the
        // run waited on those pipes for as long as the worker lived - with no error and no
        // result for the caller.
        using var handle = new FakeProcessHandle();
        var runner = NewRunner(handle);

        var sawOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = NewRequest(ShortProcessTimeout);
        request.OnStandardOutputLine = _ => sawOutput.TrySetResult();
        handle.Out.WriteLine("flashing");

        var run = runner.RunAsync(request);
        await sawOutput.Task.WaitAsync(HardBound);
        handle.ExitLeavingThePipesOpen(0);

        var result = await WithinBoundAsync(run, "a launcher that exited while its worker holds the pipes");

        Assert.True(result.TimedOut, "the run gave up on the output, so the caller needs an error");
        Assert.Equal(["flashing"], result.StandardOutputLines);
        Assert.True(
            handle.KillAttempts > 0,
            "the surviving worker must be killed even though the launcher has already exited");
    }

    [Fact]
    public async Task RunAsync_WorkerFinishesInsideTheRequestTimeout_DoesNotUseTheCleanupDeadline()
    {
        using var handle = new FakeProcessHandle();
        var runner = NewRunner(handle);
        handle.Out.WriteLine("flashing");
        handle.ExitLeavingThePipesOpen(0);
        // Longer than a machine that stalls holds the worker up: this limit must not run out.
        var run = runner.RunAsync(NewRequest(RealProcessBound));
        await Task.Delay(ShortDrainTimeout + ShortDrainTimeout);
        handle.Out.WriteLine("verify passed");
        handle.Out.CloseStream();
        handle.Error.CloseStream();
        var result = await WithinBoundAsync(run, "a worker still inside the requested time budget");
        Assert.False(result.TimedOut);
        Assert.Equal(0, handle.KillAttempts);
        Assert.Contains("verify passed", result.StandardOutputLines);
    }

    [Fact]
    public async Task RunAsync_WhenTheProcessWritesAfterTheKill_StillReturnsWithinItsBound()
    {
        // The process ignores the kill and keeps talking. Before the fix the run waited for its
        // exit with no timeout at all, so this never came back.
        using var handle = new FakeProcessHandle();
        var runner = NewRunner(handle);

        handle.OnKill = () => handle.Out.WriteLine("worker is still running");

        var result = await RunWithinBoundAsync(
            runner,
            NewRequest(ShortProcessTimeout),
            "a process that survives its own kill");

        Assert.True(result.TimedOut, "the process never exited");

        // The timeout kills the tree, and so does giving up on the output, because the survivor
        // is what still holds the pipes.
        Assert.True(handle.KillAttempts > 0, "the timed-out process must be killed");

        // The process never exited, so there is no exit code to read. The runner reports -1
        // rather than letting Process.ExitCode throw out of a timed-out run.
        Assert.Equal(-1, result.ExitCode);
    }

    [Fact]
    public async Task RunAsync_WhenTheTreeIsAlreadyGoneAndTheKillThrows_StillReturnsAResult()
    {
        // Process.Kill(entireProcessTree: true) throws when the process, or a member of its
        // tree, is already gone. The runner still has to attempt it - the launcher being gone is
        // exactly when a worker survives - and must not let the failure escape.
        using var handle = new FakeProcessHandle();
        var runner = NewRunner(handle);

        handle.OnKill = () => throw new InvalidOperationException(
            "No process is associated with this object.");

        var sawOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = NewRequest(ShortProcessTimeout);
        request.OnStandardOutputLine = _ => sawOutput.TrySetResult();
        handle.Out.WriteLine("flashing");

        var run = runner.RunAsync(request);
        await sawOutput.Task.WaitAsync(HardBound);
        handle.ExitLeavingThePipesOpen(0);

        var result = await WithinBoundAsync(run, "a kill of a tree that is already gone");

        Assert.True(result.TimedOut);
        Assert.True(handle.KillAttempts > 0, "the kill must be attempted, not skipped");
    }

    [Fact]
    public async Task RunAsync_WhenTheCallerCancels_KillsTheTreeAndReportsTheCancellation()
    {
        using var handle = new FakeProcessHandle();
        var runner = NewRunner(handle);
        using var cancellation = new CancellationTokenSource();

        var run = runner.RunAsync(NewRequest(TimeSpan.FromSeconds(30)), cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(HardBound));
        Assert.True(handle.KillAttempts > 0, "a cancelled run must not leave the process running");
    }

    [Fact]
    public async Task RunAsync_WithARealProcess_CapturesTheOutputAndTheExitCode()
    {
        // The seam above proves the ordering. This one proves the real Process path still works,
        // on whichever operating system runs it - CI runs the suite on Windows, macOS and Ubuntu.
        var runner = new ProcessExternalProcessRunner();
        var (fileName, arguments) = EchoCommand("daqifi");
        var request = new ExternalProcessRequest
        {
            FileName = fileName,
            Arguments = arguments,
            Timeout = TimeSpan.FromSeconds(30)
        };

        // RealProcessBound, not HardBound: this one pays for a real process start, and on a
        // loaded Windows runner that alone can take seconds.
        var result = await runner.RunAsync(request).WaitAsync(RealProcessBound);

        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("daqifi", string.Join('\n', result.StandardOutputLines));
    }

    [Fact]
    public async Task RunAsync_WithARealProcessThatOutlivesItsTimeout_ReportsTheTimeoutAndEndsIt()
    {
        var runner = new ProcessExternalProcessRunner();
        var (fileName, arguments) = SleepCommand();
        var request = new ExternalProcessRequest
        {
            FileName = fileName,
            Arguments = arguments,
            Timeout = TimeSpan.FromMilliseconds(500)
        };

        var elapsed = Stopwatch.StartNew();
        var result = await runner.RunAsync(request).WaitAsync(RealProcessBound);
        elapsed.Stop();

        Assert.True(result.TimedOut, "the process sleeps far longer than its timeout");

        // The bound is measured against the process's own lifetime, not against a fixed number
        // of seconds the runner's startup has to fit inside: ending less than half way through
        // the sleep can only mean the runner ended it.
        Assert.True(
            elapsed.Elapsed < RealProcessLifetime / 2,
            $"the run must be bounded; it took {elapsed.Elapsed.TotalSeconds:F1} s");
    }

    [Fact]
    public async Task RunAsync_OnWindows_KillsAWorkerAfterItsLauncherHasExited()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // The real Windows family from issue #845: a .cmd launcher starts a worker and exits,
        // and the worker keeps the inherited output pipes open. The run cannot drain them, so it
        // times out, kills the job object, and the worker must die with it - even though the
        // process the runner started is long gone.
        using var family = new ScriptedWindowsProcessFamily(RealProcessSetUpBound, RealProcessLifetime);

        var result = await new ProcessExternalProcessRunner(family).RunAsync(new ExternalProcessRequest
        {
            FileName = "cmd.exe",
            Arguments = family.LauncherArguments,

            // Only the drain of the pipes the worker holds has to fit inside this, because the
            // family puts itself into position before the runner arms the timeout. The worker
            // never releases those pipes, so the timeout always fires.
            Timeout = TimeSpan.FromSeconds(1)
        }).WaitAsync(RealProcessBound);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.TimedOut, "the surviving worker holds the pipes, so the run cannot drain them");
        family.AssertTheWorkerWasTerminated();
    }

    private static ProcessExternalProcessRunner NewRunner(IProcessHandle handle) =>
        new(new FakeProcessHandleFactory(handle), ShortDrainTimeout);

    private static ExternalProcessRequest NewRequest(TimeSpan timeout) =>
        new() { FileName = "flash-tool.cmd", Timeout = timeout };

    private static Task<ExternalProcessResult> RunWithinBoundAsync(
        ProcessExternalProcessRunner runner,
        ExternalProcessRequest request,
        string what) =>
        WithinBoundAsync(runner.RunAsync(request), what);

    private static async Task<ExternalProcessResult> WithinBoundAsync(
        Task<ExternalProcessResult> run,
        string what)
    {
        try
        {
            return await run.WaitAsync(HardBound);
        }
        catch (TimeoutException)
        {
            Assert.Fail(
                $"RunAsync did not return within {HardBound.TotalSeconds:F0} s for {what}. " +
                "The caller of a firmware update gets no error and no result.");
            throw;
        }
    }

    private static (string FileName, string Arguments) EchoCommand(string text) =>
        OperatingSystem.IsWindows()
            ? ("cmd.exe", $"/c echo {text}")
            : ("/bin/sh", $"-c \"echo {text}\"");

    private static (string FileName, string Arguments) SleepCommand() =>
        OperatingSystem.IsWindows()
            ? ("cmd.exe", $"/c ping -n {RealProcessLifetime.TotalSeconds:F0} 127.0.0.1")
            : ("/bin/sh", $"-c \"sleep {RealProcessLifetime.TotalSeconds:F0}\"");

    /// <summary>
    /// A process the test drives directly: when it exits, whether the exit closes the redirected
    /// pipes, and what a kill of its tree does.
    /// </summary>
    private sealed class FakeProcessHandle : IProcessHandle
    {
        private readonly TaskCompletionSource _exited =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly StringWriter _standardInput = new();
        private int _killAttempts;
        private int? _exitCode;

        /// <summary>Gets the writer for the process's stdout pipe.</summary>
        public ScriptedPipeReader Out { get; } = new();

        /// <summary>Gets the writer for the process's stderr pipe.</summary>
        public ScriptedPipeReader Error { get; } = new();

        /// <summary>Gets or sets what a kill of the process tree does.</summary>
        public Action? OnKill { get; set; }

        /// <summary>Gets how many times the runner tried to kill the tree.</summary>
        public int KillAttempts => Volatile.Read(ref _killAttempts);

        public bool HasExited { get; private set; }

        public int ExitCode => _exitCode ?? throw new InvalidOperationException(
            "Process must exit before you can get the requested information.");

        public TextReader StandardOutput => Out;

        public TextReader StandardError => Error;

        public TextWriter StandardInput => _standardInput;

        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            _exited.Task.WaitAsync(cancellationToken);

        public void KillProcessTree()
        {
            Interlocked.Increment(ref _killAttempts);
            OnKill?.Invoke();
        }

        /// <summary>Ends the process and closes its ends of the pipes, as a real exit does.</summary>
        public void Exit(int exitCode)
        {
            _exitCode = exitCode;
            HasExited = true;
            Out.CloseStream();
            Error.CloseStream();
            _exited.TrySetResult();
        }

        /// <summary>
        /// Ends the launcher while a worker it started keeps the inherited pipes open. This is the
        /// Windows case from issue #845.
        /// </summary>
        public void ExitLeavingThePipesOpen(int exitCode)
        {
            _exitCode = exitCode;
            HasExited = true;
            _exited.TrySetResult();
        }

        public void Dispose()
        {
            // Process.Dispose() closes this side of the pipes. That is what lets a reader the
            // runner has given up on finish, instead of waiting on a survivor for ever.
            Out.CloseStream();
            Error.CloseStream();
            _exited.TrySetResult();
            _standardInput.Dispose();
        }
    }

    /// <summary>
    /// A redirected pipe the test writes lines into. Leaving it open models a process that still
    /// holds the other end.
    /// </summary>
    private sealed class ScriptedPipeReader : TextReader
    {
        private readonly Channel<string> _lines =
            System.Threading.Channels.Channel.CreateUnbounded<string>();

        /// <summary>Puts one line on the pipe.</summary>
        public void WriteLine(string line) => _lines.Writer.TryWrite(line);

        /// <summary>Closes the pipe, so the next read reports end of stream.</summary>
        public void CloseStream() => _lines.Writer.TryComplete();

        public override async Task<string?> ReadLineAsync()
        {
            try
            {
                return await _lines.Reader.ReadAsync();
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// A real Windows process family for the launcher-exits-first case: a <c>.cmd</c> launcher
    /// that starts a worker with <c>start /b</c> and exits, leaving the worker holding the output
    /// pipes it inherited - the shape of the WiFi flash tool itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is also the runner's process factory, which is what keeps the request timeout out of
    /// the set-up. The runner arms that timeout only once <see cref="Start"/> has returned, so
    /// holding Start until the family is in position charges none of the family's startup to it.
    /// </para>
    /// <para>
    /// The family is built from <c>cmd.exe</c> alone. It used to be a <c>powershell.exe</c>
    /// launcher, and on a loaded runner that cold start was the only multi-second step in the
    /// case: measured on windows-latest (4 logical processors, 24 busy threads), the first
    /// <c>powershell.exe</c> took 3.4-4.6 s to run an empty script, while this whole family -
    /// launcher exited, worker running and holding its lock - was in position in 0.15-0.19 s.
    /// Under the full suite one such start ran past the 30 s set-up bound (issue #1125).
    /// </para>
    /// <para>
    /// <c>cmd.exe</c> cannot report a child's process id, so the worker is tracked through a
    /// lock file instead: it holds the file open for as long as it runs. A file nobody else can
    /// open exclusively means the worker is alive; one that opens means every process that held
    /// it is gone. That is also a stricter end check than a single process id was, because both
    /// the worker shell and the <c>ping</c> it runs hold the file.
    /// </para>
    /// <para>
    /// Holding Start is safe because nothing in this family writes to the redirected output -
    /// every line of the scripts is <c>@</c>-prefixed and <c>ping</c>'s output goes to the lock
    /// file - so no pipe can fill while the runner's readers have not started yet.
    /// </para>
    /// </remarks>
    private sealed class ScriptedWindowsProcessFamily : IProcessHandleFactory, IDisposable
    {
        private readonly string _launcher = NewTempFilePath("cmd");
        private readonly string _worker = NewTempFilePath("cmd");
        private readonly string _lock = NewTempFilePath("lock");
        private readonly TimeSpan _bound;
        private bool _started;

        internal ScriptedWindowsProcessFamily(TimeSpan bound, TimeSpan workerLifetime)
        {
            _bound = bound;
            File.WriteAllText(
                _worker,
                $"@ping -n {workerLifetime.TotalSeconds:F0} 127.0.0.1 > \"{_lock}\"\r\n");
            File.WriteAllText(_launcher, $"@start \"\" /b cmd.exe /d /c \"{_worker}\"\r\n");
        }

        /// <summary>Gets the <c>cmd.exe</c> arguments that run the launcher.</summary>
        internal string LauncherArguments => $"/d /c \"{_launcher}\"";

        /// <summary>
        /// Starts the launcher and returns only once it has exited with its worker still running.
        /// </summary>
        public IProcessHandle Start(ExternalProcessRequest request)
        {
            var launcher = SystemProcessHandleFactory.Instance.Start(request);
            try
            {
                WaitUntilTheWorkerOutlivesItsLauncher(launcher);
                _started = true;
                return launcher;
            }
            catch
            {
                launcher.Dispose();
                throw;
            }
        }

        /// <summary>Asserts that the worker did not survive the run.</summary>
        internal void AssertTheWorkerWasTerminated()
        {
            if (!_started)
            {
                throw new InvalidOperationException("The launcher was never started.");
            }

            // Terminating a job does not wait for its processes to be gone, so give the
            // operating system a moment to close their handles. The state is read before the
            // deadline is, so a slow poll can only ever pass late, never fail early.
            var waited = Stopwatch.StartNew();
            while (IsTheWorkerRunning())
            {
                if (waited.Elapsed > TimeSpan.FromSeconds(10))
                {
                    Assert.Fail(
                        "the worker outlived the run - its lock file is still held. A worker whose " +
                        "launcher has already exited is exactly what the job object is there to kill.");
                }

                Thread.Sleep(25);
            }
        }

        public void Dispose()
        {
            // No process is killed here: the runner's handle terminates the job when it is
            // disposed, on every path, and a worker that survives that is the failure the case
            // reports. A survivor only holds the lock file, and ends on its own after its lifetime.
            Delete(_launcher);
            Delete(_worker);
            Delete(_lock);
        }

        private void WaitUntilTheWorkerOutlivesItsLauncher(IProcessHandle launcher)
        {
            var waited = Stopwatch.StartNew();
            TimeSpan? launcherExited = null;
            TimeSpan? workerRunning = null;

            while (true)
            {
                launcherExited ??= launcher.HasExited ? waited.Elapsed : null;
                workerRunning ??= IsTheWorkerRunning() ? waited.Elapsed : null;

                if (launcherExited is not null && File.Exists(_lock))
                {
                    // The worker creates the file by opening it, and holds it from then on, so a
                    // file that exists but is not held belongs to a worker that is already gone.
                    if (!IsTheWorkerRunning())
                    {
                        Assert.Fail(
                            "the worker did not outlive its launcher, so the case would prove nothing. " +
                            Describe(launcher, launcherExited, workerRunning));
                    }

                    return;
                }

                if (waited.Elapsed >= _bound)
                {
                    throw new TimeoutException(
                        $"The launcher did not start a worker and exit within {_bound.TotalSeconds:F0} s. " +
                        Describe(launcher, launcherExited, workerRunning));
                }

                Thread.Sleep(25);
            }
        }

        /// <summary>
        /// Says how far the family got, and what the launcher wrote. Kills the family to read
        /// its output, so it is only for a case that is about to fail.
        /// </summary>
        private string Describe(IProcessHandle launcher, TimeSpan? launcherExited, TimeSpan? workerRunning)
        {
            try
            {
                launcher.KillProcessTree();
            }
            catch (Win32Exception)
            {
                // Nothing left in the job to terminate.
            }

            var output = ReadAllWithin(launcher.StandardOutput);
            var error = ReadAllWithin(launcher.StandardError);
            return $"Launcher exited: {At(launcherExited)}; worker running: {At(workerRunning)}; " +
                   $"lock file exists: {File.Exists(_lock)}; launcher stdout: [{output}]; " +
                   $"launcher stderr: [{error}]; logical processors: {Environment.ProcessorCount}.";
        }

        private static string ReadAllWithin(TextReader reader)
        {
            var read = Task.Run(() => reader.ReadToEnd());
            return read.Wait(TimeSpan.FromSeconds(5)) ? read.Result.Trim() : "<not closed within 5 s>";
        }

        private static string At(TimeSpan? elapsed) =>
            elapsed is { } e ? $"after {e.TotalSeconds.ToString("F2", CultureInfo.InvariantCulture)} s" : "never";

        /// <summary>
        /// Whether some process still holds the worker's lock file. Opens an existing file only,
        /// so a probe can never create the file ahead of the worker and lock it out.
        /// </summary>
        private bool IsTheWorkerRunning()
        {
            try
            {
                using var probe = new FileStream(_lock, FileMode.Open, FileAccess.Read, FileShare.None);
                return false;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }

        private static string NewTempFilePath(string extension) =>
            Path.Combine(Path.GetTempPath(), $"daqifi-worker-{Guid.NewGuid():N}.{extension}");

        private static void Delete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // A surviving process can still hold the file; the temp directory is cleaned up
                // by the runner image.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FakeProcessHandleFactory : IProcessHandleFactory
    {
        private readonly IProcessHandle _handle;

        public FakeProcessHandleFactory(IProcessHandle handle)
        {
            _handle = handle;
        }

        public IProcessHandle Start(ExternalProcessRequest request) => _handle;
    }
}
