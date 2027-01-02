using System.Collections.Concurrent;
using System.Security.Cryptography;
using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Microsoft.Extensions.Logging;

namespace Daqifi.Mcp;

/// <summary>
/// The tools for live data: the newest values, a capture during a call or in the background, and the
/// captures that were written to a file, with what can be asked about them. A recording that was
/// downloaded from an SD card is kept as one of them.
/// </summary>
internal sealed class Captures(BoardAccess boards, ILogger logger)
{
    /// <summary>
    /// Bounds on <c>read_channel_values</c>' wait. The floor covers the one thing a caller cannot
    /// see coming: a device that is not streaming yet sends nothing for the first
    /// 85-110 ms after the start command (bench-measured on a Nyquist over USB, firmware 3.7.2,
    /// six consecutive runs), so a shorter budget expires before the first frame could arrive and
    /// reports every channel as silent — the same wrong answer <see cref="DaqifiAgent.MinDiscoveryTimeoutMs"/>
    /// exists to prevent, and it was measured the same way, by watching a 100 ms budget report
    /// nothing on a healthy device. The ceiling keeps a spot check from holding the device's
    /// operation lock for half a minute.
    /// </summary>
    internal const int MinReadTimeoutMs = 500;

    /// <inheritdoc cref="MinReadTimeoutMs"/>
    internal const int MaxReadTimeoutMs = 30_000;

    /// <summary>
    /// Bounds on a <c>capture_samples</c> window. The floor is the same stream-start cost
    /// <see cref="MinReadTimeoutMs"/> covers: a capture that has to start the stream spends its
    /// first ~100 ms with nothing arriving, so a window much shorter than this returns an empty
    /// capture from a working device. A capture holds the device exclusively for its whole duration
    /// (see <see cref="LiveCaptureRunner.RunAsync"/>), so the ceiling is what stops one tool call from
    /// owning the device indefinitely; an agent wanting more takes several captures.
    /// </summary>
    internal const int MinCaptureDurationMs = 250;

    /// <inheritdoc cref="MinCaptureDurationMs"/>
    internal const int MaxCaptureDurationMs = 60_000;

    /// <summary>
    /// Ceiling on the rows one capture returns. Every row travels to the agent as JSON, so this is
    /// a limit on the answer's size rather than on the device: 10,000 rows is a 10-second capture
    /// at 1 kHz, and past that an agent wants a file (<c>exportCsv</c>, or SD logging plus
    /// <c>download_sd_file</c>) rather than a tool result.
    /// </summary>
    internal const int MaxCaptureRows = 10_000;

    /// <summary>
    /// Ceiling on a <c>start_capture</c> window. Nobody waits for the call and it can be stopped, so
    /// this only bounds a capture that everybody forgot: at 1 kHz on four channels, a day is 10 GB.
    /// </summary>
    internal const int MaxBackgroundCaptureDurationMs = 24 * 60 * 60 * 1000;

    /// <summary>How long <c>start_capture</c> waits for data before it answers without any.</summary>
    private static readonly TimeSpan FirstSampleTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long letting go of a device waits for the capture on it to finish its file.</summary>
    private static readonly TimeSpan CaptureStopTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The finished captures this server wrote to a file, by <see cref="CaptureResult.CaptureId"/>. Their rows
    /// are in the file, not here.
    /// </summary>
    private readonly ConcurrentDictionary<string, StoredCapture> _captures = new(StringComparer.Ordinal);

    /// <summary>
    /// How the stimulus behind <see cref="DriveAndCaptureAsync"/> waits; the real clock when null.
    /// A test seam, for putting the edge coming due and the capture's end in a chosen order.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task>? StimulusWait { get; set; }

    /// <summary>The free space of the disk with a folder. A test sets it, so that no disk has to be filled.</summary>
    internal Func<string, long?> FreeDiskBytes { get; set; } = BackgroundCapture.FreeDiskBytes;

    /// <summary>
    /// Reads the most recent value on every enabled channel. Waits only as long as it has to: the
    /// read ends as soon as every enabled channel has reported once, and gives up at
    /// <paramref name="timeoutMs"/>.
    /// </summary>
    /// <remarks>
    /// Attaches to the device's live stream, and starts one only if nothing is streaming yet — in
    /// which case it stops it again afterwards, leaving the device as it found it. A session the
    /// caller already had running is never stopped.
    /// </remarks>
    public async Task<ChannelReadings> ReadChannelValuesAsync(
        string deviceId, int timeoutMs, CancellationToken cancellationToken)
    {
        var run = await LiveCaptureRunner.RunAsync(
            boards.IsReadOnly,
            deviceId,
            boards.Require(deviceId),
            setup => new LatestValueSink(setup.Channels),
            ClampLiveWindow(timeoutMs, MinReadTimeoutMs, MaxReadTimeoutMs),
            cancellationToken).ConfigureAwait(false);

        return new ChannelReadings(
            deviceId,
            run.SampleRateHz,
            run.Setup.StartedStream,
            run.Sink.ReportedChannelCount,
            LiveCaptureRunner.Milliseconds(run.Outcome.Elapsed),
            run.DroppedSampleCount,
            run.Sink.UnexpectedSampleCount,
            LiveCaptureRunner.ToReadings(run.Sink, run.Setup));
    }

    /// <summary>
    /// Captures a bounded block of live data: one row per sample tick, one column per enabled
    /// channel. Ends at whichever budget runs out first — <paramref name="durationMs"/> or
    /// <paramref name="maxRows"/>. With <paramref name="exportCsv"/> the rows go to a CSV file
    /// instead of into the result, so only the duration ends it.
    /// </summary>
    /// <inheritdoc cref="ReadChannelValuesAsync" path="/remarks"/>
    public async Task<CaptureResult> CaptureSamplesAsync(
        string deviceId, int durationMs, int maxRows, bool exportCsv, CancellationToken cancellationToken)
    {
        var rowBudget = exportCsv ? int.MaxValue : Math.Clamp(maxRows, 1, MaxCaptureRows);

        var run = await LiveCaptureRunner.RunAsync(
            boards.IsReadOnly,
            deviceId,
            boards.Require(deviceId),
            setup => new SampleRowSink(setup.Channels, rowBudget),
            ClampLiveWindow(durationMs, MinCaptureDurationMs, MaxCaptureDurationMs),
            cancellationToken).ConfigureAwait(false);

        var result = LiveCaptureRunner.ToCaptureResult(deviceId, run, run.Sink.Complete());
        return exportCsv ? await MoveRowsToCsvAsync(result, cancellationToken).ConfigureAwait(false) : result;
    }

    /// <summary>
    /// Captures a block of live data and drives a digital channel part-way through it, so an edge
    /// this server causes and the analog response to it land in the same rows. The pin is put at
    /// the opposite level first, driven to <paramref name="high"/> <paramref name="delayMs"/>
    /// after the first sample, and — when <paramref name="pulseWidthMs"/> is positive — returned
    /// to that opposite level afterwards.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The writes happen inside the capture's own exclusive section. They have to:
    /// <see cref="CaptureSamplesAsync"/> holds the device for its whole window, so a separate
    /// <c>set_digital_output</c> can only land before the capture or after it, seconds from the
    /// rows it was meant to appear in.
    /// </para>
    /// <para>
    /// The baseline is written rather than assumed because nothing knows the pin's level
    /// otherwise — Core records no commanded value, and the stream only reports a pin whose
    /// channel is enabled. Establishing it is what makes "the edge" a real transition and gives a
    /// pulse a level to return to.
    /// </para>
    /// </remarks>
    public async Task<DriveAndCaptureResult> DriveAndCaptureAsync(
        string deviceId,
        int channel,
        bool high,
        int delayMs,
        int pulseWidthMs,
        int durationMs,
        int maxRows,
        CancellationToken cancellationToken,
        bool exportCsv = false)
    {
        boards.RequireControl();
        var device = boards.Require(deviceId);
        var ch = BoardAccess.RequireDigitalChannel(device, channel);

        var rowBudget = exportCsv ? int.MaxValue : Math.Clamp(maxRows, 1, MaxCaptureRows);
        var window = ClampLiveWindow(durationMs, MinCaptureDurationMs, MaxCaptureDurationMs);
        var (delay, pulseWidth) = ClampStimulus(delayMs, pulseWidthMs, window);

        DigitalStimulus? stimulus = null;
        var run = await LiveCaptureRunner.RunAsync(
            boards.IsReadOnly,
            deviceId,
            device,
            setup => new SampleRowSink(setup.Channels, rowBudget),
            window,
            cancellationToken,
            channels => stimulus = ArmDigitalStimulus(
                deviceId, device, ch, channels, high, delay, pulseWidth, StimulusWait))
            .ConfigureAwait(false);

        var capture = LiveCaptureRunner.ToCaptureResult(deviceId, run, run.Sink.Complete());
        if (exportCsv)
        {
            capture = await MoveRowsToCsvAsync(capture, cancellationToken).ConfigureAwait(false);
        }

        return new DriveAndCaptureResult(
            deviceId,
            ch.ChannelNumber,
            high,
            (int)delay.TotalMilliseconds,
            pulseWidth is { } width ? (int)width.TotalMilliseconds : null,
            stimulus!.EdgeIssuedAtMs,
            stimulus.ReleaseIssuedAtMs,
            stimulus.IsAsserted ? high : !high,
            capture);
    }

    /// <summary>
    /// Starts a capture that goes on after this call, and waits until data arrives. The device is
    /// held for all of <paramref name="durationMs"/>, as every capture holds it; the tools that need
    /// it are refused meanwhile instead of left to wait (see <see cref="BoardAccess.Require"/>).
    /// </summary>
    public async Task<StoredCapture> StartCaptureAsync(
        string deviceId, int durationMs, CancellationToken cancellationToken = default)
    {
        var device = boards.Require(deviceId);
        var capture = new BackgroundCapture(
            NewCaptureId(), deviceId, device, ClampLiveWindow(durationMs, MinCaptureDurationMs, MaxBackgroundCaptureDurationMs),
            FreeDiskBytes);
        if (!boards.Running.TryAdd(deviceId, capture))
        {
            throw BoardAccess.Busy(boards.Running.GetValueOrDefault(deviceId), deviceId);
        }

        // Not on this flow: the capture outlives the call.
        capture.Finished = Task.Run(() => RunInBackgroundAsync(capture, device), CancellationToken.None);
        try
        {
            await Task.WhenAny(capture.FirstSample, capture.Finished)
                .WaitAsync(FirstSampleTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A silent device: the capture goes on, and its row count of 0 says so.
        }
        catch (OperationCanceledException)
        {
            // Nobody got the id, so nobody could stop it.
            capture.Stop();
            throw;
        }

        var started = Find(capture.Id);
        return started is { State: WireCaptureState.Failed, Capture: null or { RowCount: 0 } }
            ? throw new InvalidOperationException(started.Error)
            : started;
    }

    /// <summary>
    /// Runs <paramref name="capture"/> to its end and keeps what it has, also when it fails part-way:
    /// the rows before an unplug are real, and the state says that they are not all of them.
    /// </summary>
    private async Task RunInBackgroundAsync(BackgroundCapture capture, DaqifiStreamingDevice device)
    {
        string? error = null;
        string? silence = null;
        LiveCaptureOutcome? outcome = null;
        try
        {
            var run = await LiveCaptureRunner.RunAsync(
            boards.IsReadOnly,
                capture.DeviceId, device, capture.Begin, capture.Window, CancellationToken.None,
                endEarly: capture.StopRequested).ConfigureAwait(false);
            outcome = run.Outcome;
            silence = LiveCaptureRunner.SilenceWarning(run.Outcome, run.SampleRateHz);
            if (run.Outcome.StreamEnded)
            {
                error = "The device's stream ended before the capture did.";
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            logger.LogWarning(ex, "Capture {CaptureId} on '{DeviceId}' failed.", capture.Id, capture.DeviceId);
        }

        var stopped = capture.StopRequested.IsCancellationRequested;
        var fileError = capture.End(outcome);
        error ??= fileError;
        if (!stopped || outcome?.SampleCount > 0)
        {
            // Somebody who stops a capture before its first sample knows why it has none.
            error ??= silence;
        }

        var state = error is not null ? WireCaptureState.Failed
            : stopped ? WireCaptureState.Stopped
            : WireCaptureState.Complete;

        // Kept before it stops running, so that get_capture finds it in one place or the other.
        _captures[capture.Id] = capture.Report(state, error);
        boards.Running.TryRemove(capture.DeviceId, out _);
    }

    /// <summary>Ends a running capture early. One that has ended already is returned as it is.</summary>
    public async Task<StoredCapture> StopCaptureAsync(string captureId, CancellationToken cancellationToken = default)
    {
        if (boards.Running.Values.FirstOrDefault(c => c.Id == captureId) is { } running)
        {
            running.Stop();
            await running.Finished.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await GetCaptureAsync(captureId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the capture on a device that is about to be let go, so its file is complete. Bounded: one
    /// that still waits for another call to let go of the device ends when the device goes.
    /// </summary>
    internal async Task StopCaptureOnAsync(string deviceId)
    {
        if (boards.Running.TryGetValue(deviceId, out var running))
        {
            running.Stop();
            await Task.WhenAny(running.Finished, Task.Delay(CaptureStopTimeout)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What a capture reported, or has so far, and whether its file still has the hash it was
    /// written with.
    /// </summary>
    public async Task<StoredCapture> GetCaptureAsync(string captureId, CancellationToken cancellationToken = default)
    {
        var stored = Find(captureId);
        if (stored.Capture is not { Sha256: { } sha256, CsvPath: { } path })
        {
            return stored;
        }

        try
        {
            var file = File.OpenRead(path);
            await using (file.ConfigureAwait(false))
            {
                var hash = Convert.ToHexStringLower(
                    await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
                return stored with { File = hash == sha256 ? WireCaptureFile.Unchanged : WireCaptureFile.Changed };
            }
        }
        catch (FileNotFoundException)
        {
            return stored with { File = WireCaptureFile.Missing };
        }
    }

    private StoredCapture Find(string captureId)
    {
        if (boards.Running.Values.FirstOrDefault(c => c.Id == captureId) is { } running)
        {
            return running.Report(WireCaptureState.Running, error: null);
        }

        if (_captures.TryGetValue(captureId, out var stored))
        {
            return stored;
        }

        var known = _captures.Keys.Concat(boards.Running.Values.Select(c => c.Id)).Order().ToList();
        throw new InvalidOperationException(
            $"No capture '{captureId}'. This server knows the captures it wrote to a file since it started: "
            + (known.Count == 0
                ? "none yet; use start_capture, capture_samples with exportCsv, or download_sd_file."
                : $"{string.Join(", ", known)}."));
    }

    /// <summary>A capture that has a finished file to query.</summary>
    private CaptureResult RequireCapture(string captureId) => Find(captureId) switch
    {
        { State: WireCaptureState.Running } => throw new InvalidOperationException(
            $"Capture '{captureId}' is still running, so its file is not finished. Its statistics so far are in "
            + "get_capture; call stop_capture to query it now."),
        { Capture: { Sha256: not null } capture } => capture,
        { Capture: var capture, Error: var error } => throw new InvalidOperationException(
            $"Capture '{captureId}' has no complete file to query. {error ?? capture?.CsvError}"),
    };

    /// <summary>The figures of a window of a kept capture. See <see cref="CaptureQueries"/>.</summary>
    public Task<CaptureMeasurement> MeasureCaptureAsync(
        string captureId, string[]? columns, double startMs, double? endMs, int slices,
        CancellationToken cancellationToken = default)
    {
        var capture = RequireCapture(captureId);
        return Task.Run(
            () => CaptureQueries.Measure(capture, columns, startMs, endMs, slices, cancellationToken), cancellationToken);
    }

    /// <summary>Where a channel of a kept capture was past a threshold. See <see cref="CaptureQueries"/>.</summary>
    public Task<CaptureEvents> FindCaptureEventsAsync(
        string captureId, string column, WireThresholdSide side, double threshold, double minDurationMs,
        double mergeGapMs, double startMs, double? endMs, int skip, int maxEvents,
        CancellationToken cancellationToken = default)
    {
        var capture = RequireCapture(captureId);
        return Task.Run(
            () => CaptureQueries.FindEvents(
                capture, column, side, threshold, minDurationMs, mergeGapMs, startMs, endMs, skip, maxEvents, cancellationToken),
            cancellationToken);
    }

    /// <summary>Checks a kept capture against limits and writes a report. See <see cref="CaptureTests"/>.</summary>
    public Task<CaptureTestResult> TestCaptureAsync(
        string captureId, string name, CaptureLimit[] limits, string? conditions, bool withDeviceId = false,
        CancellationToken cancellationToken = default)
    {
        var capture = RequireCapture(captureId);
        var stored = Find(captureId);
        return Task.Run(
            () => CaptureTests.Run(stored, capture, name, limits, conditions, withDeviceId, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Writes a capture's rows to a CSV file and takes them out of the result. Not gated by
    /// <c>--read-only</c>, for the reason <see cref="SdLogs.DownloadSdFileAsync"/> gives, and written to
    /// the same place under the same kind of name. Internal for testing.
    /// </summary>
    internal async Task<CaptureResult> MoveRowsToCsvAsync(CaptureResult capture, CancellationToken cancellationToken)
    {
        if (capture.Rows.Count == 0)
        {
            return capture with { CsvError = "No samples arrived, so no CSV was written." };
        }

        var id = NewCaptureId();
        var path = CapturePath(id);
        try
        {
            var sha256 = await WriteCaptureCsvAsync(path, capture, cancellationToken).ConfigureAwait(false);
            var kept = capture with { CaptureId = id, Sha256 = sha256, CsvPath = path, Rows = [] };
            _captures[id] = new StoredCapture(
                id, WireCaptureState.Complete, Error: null, File: null, kept);
            return kept;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The capture itself is done and its statistics stand, so the call still answers.
            logger.LogWarning(ex, "Writing the capture to {Path} failed; its statistics are unaffected.", path);
            return capture with { CsvError = ex.Message, Rows = [] };
        }
    }

    /// <summary>
    /// Keeps the CSV file of a downloaded SD card recording, so that the same questions can be asked
    /// about it as about a live capture.
    /// </summary>
    /// <returns>Its id, or null when it has no analog values.</returns>
    internal async Task<string?> KeepRecordingAsync(string deviceId, SdLogCsv csv, CancellationToken cancellationToken)
    {
        var id = NewCaptureId();
        var recording = await Task.Run(
            () => CaptureQueries.Describe(id, deviceId, csv, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (recording.SampleCount == 0)
        {
            return null;
        }

        _captures[id] = new StoredCapture(id, WireCaptureState.Complete, Error: null, File: null, recording);
        return id;
    }

    /// <summary>
    /// A capture's id. Short, because an agent has to repeat it. Its file is created and never
    /// overwritten, so an id that was used before fails instead of naming two captures.
    /// </summary>
    private static string NewCaptureId() => $"cap-{Guid.NewGuid().ToString("N")[..12]}";

    internal static string CapturePath(string captureId) =>
        Path.Combine(Path.GetTempPath(), $"daqifi_{captureId}.csv");

    /// <summary>
    /// Writes a capture's rows to a file. One that could not be finished is deleted. Internal for testing.
    /// </summary>
    /// <returns>The SHA-256 of the file.</returns>
    internal static Task<string> WriteCaptureCsvAsync(
        string path, CaptureResult capture, CancellationToken cancellationToken) => Task.Run(
        () =>
        {
            using var file = new CaptureFile(path, capture.Statistics.Select(s => (s.Column, s.Unit)));
            try
            {
                foreach (var row in capture.Rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    file.Write(row);
                }

                return file.Finish();
            }
            catch
            {
                file.Dispose();
                SdLogExport.TryDelete(path);
                throw;
            }
        },
        cancellationToken);

    /// <summary>
    /// Fits a stimulus inside the capture window it rides on: the edge no later than the window's
    /// end, and a pulse no longer than what is left after it. Clamped rather than rejected for the
    /// reason <see cref="ClampLiveWindow"/> is, and the result reports what was used. Zero or less
    /// for <paramref name="pulseWidthMs"/> means no pulse — the pin stays where the edge put it.
    /// Internal for testing.
    /// </summary>
    internal static (TimeSpan Delay, TimeSpan? PulseWidth) ClampStimulus(int delayMs, int pulseWidthMs, TimeSpan window)
    {
        var windowMs = (int)window.TotalMilliseconds;
        var delay = Math.Clamp(delayMs, 0, windowMs);

        TimeSpan? pulseWidth = pulseWidthMs <= 0
            ? null
            : TimeSpan.FromMilliseconds(Math.Min(pulseWidthMs, Math.Max(1, windowMs - delay)));

        return (TimeSpan.FromMilliseconds(delay), pulseWidth);
    }

    /// <summary>
    /// Checks that a stimulus can run on this capture, puts the pin at its baseline level, and
    /// returns the stimulus ready to start. Runs inside the capture's exclusive section, before
    /// the stream is started, so a refusal here leaves the device untouched.
    /// </summary>
    private static DigitalStimulus ArmDigitalStimulus(
        string deviceId,
        IStreamingDevice streaming,
        IDigitalChannel channel,
        IReadOnlyList<ChannelKey> captured,
        bool high,
        TimeSpan delay,
        TimeSpan? pulseWidth,
        Func<TimeSpan, CancellationToken, Task>? wait)
    {
        // Inside the exclusive section for the reason SetDigitalDirectionAsync gives (#449), and
        // it covers every write the stimulus makes: nothing can enable PWM until the capture ends.
        BoardAccess.RequirePwmDisabled(channel);

        // Required rather than advised. The capture exists to show an analog response, and a
        // Nyquist with only digital channels enabled often does not start streaming at all — the
        // edge would then never fire (it waits for a first sample) and the call would return an
        // empty capture that reads like a dead input.
        if (captured.All(c => c.Type != ChannelType.Analog))
        {
            throw new InvalidOperationException(
                $"No analog channel is enabled on '{deviceId}', so there is no response to record "
                + "(and a digital-only stream often does not start). Enable at least one with "
                + "configure_analog_channels, then call drive_and_capture again.");
        }

        BoardAccess.DriveDigitalOutput(streaming, channel, !high);

        return new DigitalStimulus(level => streaming.SetDioValue(channel, level), high, delay, pulseWidth, wait);
    }

    /// <summary>
    /// Clamps a caller-supplied millisecond budget into the range a capture supports. Clamped
    /// rather than rejected: unlike a sample rate, a budget outside the range still has an obvious
    /// intent ("as long as you'll give me"), and the result reports the duration actually used.
    /// Internal for testing.
    /// </summary>
    internal static TimeSpan ClampLiveWindow(int milliseconds, int minimum, int maximum) =>
        TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, minimum, maximum));
}
