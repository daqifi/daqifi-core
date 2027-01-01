using System.Runtime.ExceptionServices;
using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;

namespace Daqifi.Mcp;

/// <summary>
/// Runs one live read or capture on a board, which it holds from before the first sample until after the
/// last, and makes the result out of it.
/// </summary>
internal static class LiveCaptureRunner
{
    /// <summary>
    /// Samples a capture can fall behind before Core drops the oldest. Core's default of 4096 is a quarter
    /// of a second of 16 channels at 1 kHz, and a busy machine or a slow disk pauses longer than that. This
    /// is 16 s of it, and at most some tens of megabytes, only while the capture is behind.
    /// </summary>
    private const int LiveBufferSamples = 256 * 1024;

    /// <summary>How long the device has for its answer whether it streams.</summary>
    private static readonly TimeSpan StreamingStateTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The most entries read from the error queue to find out why a start was refused.</summary>
    private const int StartRefusalQueueReads = 16;

    /// <summary>
    /// Runs one live-data tool call: takes the device exclusively, decides whether this call has to
    /// start the stream, builds the sink over the channels that are enabled at that moment, reads
    /// into it for <paramref name="window"/>, and stops the stream again if it started one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every decision is made <b>inside</b> the exclusive block on purpose. Deciding outside it —
    /// the obvious shape, since the answers are all readable without the lock — leaves room for
    /// another tool call to land in between and turn each answer stale: a capture would stop a
    /// stream someone else had started, or align its columns to a channel set that was
    /// reconfigured while it waited for the lock.
    /// </para>
    /// <para>
    /// The device is held for the whole capture, which is far longer than the sequences the other
    /// tools hold it for, and that is the point: a <c>configure_*</c> landing mid-capture would
    /// change the channel set the rows are aligned to and the data would silently stop meaning what
    /// its columns say. The budgets that bound a capture are what keep that block bounded.
    /// </para>
    /// <para>
    /// Holding it is also why a capture that drives a pin has to do so from in here:
    /// <paramref name="armStimulus"/> is the only way a digital write can land inside the window
    /// rather than queue up behind it. Whatever it asserts is released before the block is left.
    /// </para>
    /// </remarks>
    internal static async Task<LiveRun<TSink>> RunAsync<TSink>(
        bool isReadOnly,
        string deviceId,
        DaqifiStreamingDevice device,
        Func<LiveSetup, TSink> createSink,
        TimeSpan window,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<ChannelKey>, DigitalStimulus>? armStimulus = null,
        CancellationToken endEarly = default)
        where TSink : ILiveSampleSink
    {
        ILiveSampleSource live = device;

        return await device.RunExclusiveAsync(async ct =>
        {
            RequireNotLoggingToSdCard(device, deviceId);
            var startStream = DecideStreamOwnership(device.IsStreaming, isReadOnly);
            var enabled = RequireEnabledChannels(device, deviceId);

            // Before a stimulus is armed, so that a refused capture drives no pin.
            if (startStream)
            {
                await RequireNoOtherStreamAsync(device, deviceId, ct).ConfigureAwait(false);
            }

            var setup = new LiveSetup(
                enabled.Select(ChannelKey.For).ToList(), enabled.Select(ChannelLabel.For).ToList(), startStream);
            var sink = createSink(setup);
            var stimulus = armStimulus?.Invoke(setup.Channels);

            // What a failed stimulus write stops the capture with. Its own token, so that ending
            // can never be mistaken for the window elapsing — which would return a capture that
            // looks complete — and the caller's token is left to mean what it says.
            using var stimulusFailed = stimulus is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(ct);

            // A device-wide running total, so what this capture cost is the difference across it.
            var droppedBefore = live.DroppedLiveSampleCount;
            LiveCaptureOutcome outcome;
            long dropped;
            int sampleRateHz;
            var completed = false;
            try
            {
                // Started here, on this flow, and not from a timer or Task.Run of its own: Core
                // parks a Send from any flow that does not own the device's operation lock until
                // the exclusive block ends, which for a stimulus is after the capture it was
                // meant to appear in. The ownership is an AsyncLocal, so the schedule inherits it
                // by being started inside the block.
                stimulus?.Start(onFailure: stimulusFailed!.Cancel);

                outcome = await LiveSampleCapture.DrainAsync(
                    live.StreamSamplesAsync(LiveBufferSamples),
                    stimulus is null ? sink : new FirstSampleTap(sink, stimulus.OnFirstSample),
                    window,
                    startStream ? device.StartStreaming : null,
                    stimulusFailed?.Token ?? ct,
                    stimulus is null ? null : stimulus.Disarm,
                    endEarly).ConfigureAwait(false);

                dropped = live.DroppedLiveSampleCount - droppedBefore;
                sampleRateHz = device.SampleRateHz;

                // The drain can return normally with the caller's cancel already in: the sample
                // that fills the row budget ends the loop before another read could notice it.
                // A cancelled call must not be counted a success — for a stimulus that is the
                // difference between a step being rolled back and being left asserted for a
                // caller who has stopped listening.
                ct.ThrowIfCancellationRequested();

                if (startStream && outcome.SampleCount == 0)
                {
                    await ThrowIfTheStreamDidNotStartAsync(device, deviceId, ct).ConfigureAwait(false);
                }

                completed = true;
            }
            finally
            {
                // The pin first: an output left asserted reaches whatever is wired to it, and that
                // outranks a stream left running. On every way out — the window ending, an error,
                // a cancel. When the capture did not complete this never throws, so whatever ended
                // it is what the caller hears; when a stimulus write is what ended it, that
                // write's failure is thrown from here and replaces the cancellation it was
                // stopped with. Held rather than thrown straight away, so the stream is still
                // stopped and a failure there cannot push this one out of sight.
                ExceptionDispatchInfo? stimulusFailure = null;
                if (stimulus is not null)
                {
                    try
                    {
                        await stimulus.FinishAsync(captureCompleted: completed).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        stimulusFailure = ExceptionDispatchInfo.Capture(ex);
                    }
                }

                if (startStream)
                {
                    try
                    {
                        device.StopStreaming();
                    }
                    catch (DeviceNotConnectedException)
                    {
                        // The device went away mid-capture, which the capture itself is already
                        // throwing about. Nothing to stop, and that exception is the useful one.
                    }
                    catch (Exception ex) when (stimulus is not null)
                    {
                        // The call is failing after all, on the last thing it does — so a step
                        // that was rightly left in place a moment ago is now one nobody will be
                        // told about. Put it back before the failure leaves.
                        stimulus.RestoreAfterFailure();

                        if (stimulusFailure is null)
                        {
                            throw;
                        }

                        // Two failures, and the pin is the one that matters more: it leads, and
                        // the stream is named after it rather than instead of it.
                        var pinFailure = stimulusFailure.SourceException;
                        throw new InvalidOperationException(
                            $"{pinFailure.Message} Stopping the stream afterwards also failed, so it may "
                            + $"still be running: {ex.Message}",
                            pinFailure);
                    }
                }

                stimulusFailure?.Throw();
            }

            return new LiveRun<TSink>(
                sink,
                setup,
                outcome,
                dropped,
                sampleRateHz);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses a capture that would take over the stream or the recording of another program. The
    /// board takes a start then, and its samples would be reported under the wrong channels.
    /// </summary>
    private static async Task RequireNoOtherStreamAsync(
        DaqifiStreamingDevice device, string deviceId, CancellationToken cancellationToken)
    {
        try
        {
            await device.EnsureStartTakesNoStreamOverAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DeviceInUseByOtherClientException ex)
        {
            throw new InvalidOperationException(
                $"Another program streams or records on device '{deviceId}', or it closed and left its stream "
                + "running, and a live capture would end that. Nothing was changed. Ask the user. If no other "
                + "program uses the device, or the user wants to end it from here, call disconnect_device and "
                + "then connect_device: connecting stops it. Otherwise stop it in that program, then try again.", ex);
        }
        catch (DeviceCommandFailedException ex)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' did not say whether another program streams or records on it, so no "
                + "capture was started. Nothing was changed. Try again. If this happens again, ask the user, then "
                + "call disconnect_device and connect_device: connecting stops what is running.", ex);
        }
    }

    /// <summary>
    /// Asks a device that sent no sample in the whole window whether it streams at all, and fails
    /// the call when it says that it does not. An empty result would read like a dead input.
    /// </summary>
    /// <remarks>
    /// Asked only after an empty window. A question during a stream costs samples, so a capture that
    /// got any is not disturbed. A device that streams, or that does not answer the question, gets
    /// its empty result: a slow stream can have nothing to send in a short window.
    /// </remarks>
    private static async Task ThrowIfTheStreamDidNotStartAsync(
        DaqifiStreamingDevice device, string deviceId, CancellationToken cancellationToken)
    {
        var (isStreaming, _) = await device.QueryStreamingStateAsync(StreamingStateTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (isStreaming != false)
        {
            return;
        }

        // The start was the last command that could fail, so the newest entry is its refusal.
        var errors = await device.DrainErrorQueueAsync(StartRefusalQueueReads, cancellationToken).ConfigureAwait(false);
        var reason = errors.Count > 0
            ? $" It reported: {errors[^1]}."
            : " It gave no reason.";

        throw new InvalidOperationException(
            $"Device '{deviceId}' did not start to stream, so no samples arrived.{reason} It can refuse while its "
            + "power is off (standby), while an SD card transfer is still running, or with no analog channel "
            + "enabled. Correct that and try again.");
    }

    /// <summary>
    /// Refuses a live read while the device is recording to its SD card. A card recording routes
    /// the device's data to the card instead of to this machine, so a capture would wait out its
    /// whole window and return nothing — and, because a recording also reads as "streaming", it
    /// would look to the rest of this path like a session someone else had started.
    /// </summary>
    private static void RequireNotLoggingToSdCard(ISdCardOperations sd, string deviceId)
    {
        if (sd.IsLoggingToSdCard)
        {
            throw new InvalidOperationException(
                $"Device '{deviceId}' is logging to its SD card, which sends the data to the card "
                + "instead of to this machine, so no live samples arrive here. Call stop_sd_logging "
                + "first, then read live values or download_sd_file to read what was recorded.");
        }
    }

    /// <summary>
    /// The whole of the live tools' <c>--read-only</c> rule, kept apart from the device so it can be
    /// tested without one: starting a stream is a change, reading one is not.
    /// </summary>
    /// <remarks>
    /// <paramref name="isStreaming"/> knows only a stream this server started, and Core decodes no
    /// other one. A read-only server starts none, so in practice it refuses every live read.
    /// </remarks>
    /// <returns><c>true</c> when the caller must start the stream (and stop it again afterwards).</returns>
    internal static bool DecideStreamOwnership(bool isStreaming, bool readOnly)
    {
        if (isStreaming)
        {
            return false;
        }

        if (readOnly)
        {
            throw new InvalidOperationException(
                "Server is running in --read-only mode, so it does not start this device's stream, and "
                + "there is nothing to read. If another program is streaming from the device, that "
                + "stream was left running, but it cannot be read here.");
        }

        return true;
    }

    /// <summary>
    /// The enabled channels a capture reads, analog first and each type in channel order — the
    /// column order every row is aligned to.
    /// </summary>
    private static IReadOnlyList<IChannel> RequireEnabledChannels(IStreamingDevice device, string deviceId)
    {
        var channels = BoardAccess.Snapshot(device)
            .Where(c => c.IsEnabled)
            .OrderBy(c => c.Type == ChannelType.Analog ? 0 : 1)
            .ThenBy(c => c.ChannelNumber)
            .ToList();

        if (channels.Count == 0)
        {
            throw new InvalidOperationException(
                $"No channels are enabled on '{deviceId}', so the device has nothing to send. "
                + "Enable at least one with configure_analog_channels or configure_digital_channels.");
        }

        return channels;
    }

    /// <summary>The result of a run whose sink has all its rows, or has them so far.</summary>
    internal static CaptureResult ToCaptureResult(
        string deviceId, LiveRun<SampleRowSink> run, IReadOnlyList<CaptureRow> rows) => new(
            deviceId,
            run.SampleRateHz,
            run.Setup.StartedStream,
            Milliseconds(run.Outcome.Elapsed),
            run.Sink.RowCount,
            run.Sink.SampleCount,
            run.DroppedSampleCount,
            run.Sink.UnexpectedSampleCount,
            RateHz(run.Sink.RowCount, run.Outcome.DataElapsed),
            RateHz(run.Sink.RowCount, run.Sink.RowSpan),
            run.Sink.RowSpan.TotalMilliseconds,
            run.Sink.RowBudgetFilled,
            run.Sink.Statistics(run.Setup.Labels),
            CaptureId: null,
            Sha256: null,
            CsvPath: null,
            CsvError: null,
            run.Setup.Channels.Select(c => c.Label).ToList(),
            rows)
        {
            Warning = SilenceWarning(run.Outcome, run.SampleRateHz),
            LongestSilenceMs = Milliseconds(run.Outcome.LongestSilence),
        };

    internal static IReadOnlyList<ChannelReading> ToReadings(LatestValueSink latest, LiveSetup setup) =>
        setup.Channels.Select((key, i) =>
        {
            var sample = latest.Latest(key);
            return new ChannelReading(
                key.Label,
                key.Number,
                key.Type.ToWire(),
                sample is { ScaledValue: var value } && double.IsFinite(value) ? value : null, // JSON has no NaN
                sample?.Timestamp,
                sample?.DeviceTimestamp,
                sample?.RawValue,
                setup.Labels[i].Name,
                setup.Labels[i].Unit);
        }).ToList();

    /// <summary>
    /// What to say about a capture that ended without data, or <c>null</c>. The link can stay up while
    /// the data stops, and nothing else in the result shows it: the rates are measured between the
    /// first sample and the last. Internal for testing.
    /// </summary>
    internal static string? SilenceWarning(LiveCaptureOutcome outcome, int sampleRateHz)
    {
        if (outcome.SampleCount == 0)
        {
            return "No data arrived during the capture.";
        }

        // Ten sample periods, and more than a slow moment of the link or this machine.
        return outcome.SilenceAtEnd.TotalMilliseconds > Math.Max(500, 10_000 / Math.Max(1, sampleRateHz))
            ? $"No data arrived in the last {Milliseconds(outcome.SilenceAtEnd)} ms of the capture."
            : null;
    }

    /// <summary>A duration as the whole milliseconds every duration on the wire is given in.</summary>
    internal static long Milliseconds(TimeSpan duration) => (long)Math.Round(duration.TotalMilliseconds);

    /// <summary>
    /// Rows per second over <paramref name="span"/>, which covers the gaps <i>between</i> the rows —
    /// hence one interval fewer than there are rows. Zero when there is no span to divide by, which
    /// is every capture short enough to hold one row or none.
    /// </summary>
    private static double RateHz(int rowCount, TimeSpan span) =>
        rowCount > 1 && span > TimeSpan.Zero ? Math.Round((rowCount - 1) / span.TotalSeconds, 1) : 0;
}

/// <summary>Everything one live-data tool call comes back with, all of it decided under the device's lock.</summary>
internal readonly record struct LiveRun<TSink>(
    TSink Sink,
    LiveSetup Setup,
    LiveCaptureOutcome Outcome,
    long DroppedSampleCount,
    int SampleRateHz);

/// <summary>What a live-data run settled before its first sample, and keeps to its end.</summary>
internal readonly record struct LiveSetup(
    IReadOnlyList<ChannelKey> Channels, IReadOnlyList<ChannelLabel> Labels, bool StartedStream);
