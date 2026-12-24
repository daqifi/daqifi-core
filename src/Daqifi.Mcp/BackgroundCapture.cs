using System.Diagnostics;
using Daqifi.Core.Channel;
using Daqifi.Core.Device;

namespace Daqifi.Mcp;

/// <summary>
/// A capture that goes on after the call that started it: its rows go to its file as they arrive, and
/// what it has so far can be read at any time.
/// </summary>
/// <remarks>
/// The capture's own flow adds the samples, and tool calls read the figures from others, so both
/// happen under one lock. It is uncontended nearly always, because a figure is read every few seconds
/// at most.
/// </remarks>
internal sealed class BackgroundCapture : ILiveSampleSink
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _firstSample = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch _clock = new();
    private readonly DaqifiStreamingDevice _device;
    private readonly string _path;

    private CaptureFile? _file;
    private SampleRowSink? _sink;
    private LatestValueSink? _latest;
    private DaqifiAgent.LiveSetup _setup;
    private long _droppedBefore;
    private string? _sha256;
    private long _firstSampleAt;
    private long _lastSampleAt;
    private long _longestSilenceMs;

    internal BackgroundCapture(string id, string deviceId, DaqifiStreamingDevice device, TimeSpan window)
    {
        Id = id;
        DeviceId = deviceId;
        _device = device;
        Window = window;
        _path = DaqifiAgent.CapturePath(id);
    }

    internal string Id { get; }

    internal string DeviceId { get; }

    internal TimeSpan Window { get; }

    /// <summary>Fires when the capture is asked to end early and keep what it has.</summary>
    internal CancellationToken StopRequested => _stop.Token;

    /// <summary>Completes when data arrives.</summary>
    internal Task FirstSample => _firstSample.Task;

    /// <summary>Completes, and never fails, once the file is closed and the capture is kept.</summary>
    internal Task Finished { get; set; } = Task.CompletedTask;

    internal void Stop() => _stop.Cancel();

    /// <summary>Opens the file. Called with the device held, so the setup stays true to the end.</summary>
    internal BackgroundCapture Begin(DaqifiAgent.LiveSetup setup)
    {
        lock (_lock)
        {
            _setup = setup;
            _droppedBefore = ((ILiveSampleSource)_device).DroppedLiveSampleCount;
            _file = new CaptureFile(_path, setup.Channels.Zip(setup.Labels, (c, l) => (c.Label, l.Unit)));
            _sink = new SampleRowSink(setup.Channels, int.MaxValue, _file.Write);
            _latest = new LatestValueSink(setup.Channels);
            _clock.Start();
        }

        return this;
    }

    public bool IsComplete => false;

    public long UnexpectedSampleCount => _sink!.UnexpectedSampleCount;

    public bool Add(LiveSample sample)
    {
        lock (_lock)
        {
            var now = _clock.ElapsedMilliseconds;
            _longestSilenceMs = Math.Max(_longestSilenceMs, now - _lastSampleAt);
            _lastSampleAt = now;
            if (_firstSample.TrySetResult())
            {
                _firstSampleAt = _lastSampleAt;
            }

            _latest!.Add(sample);
            return _sink!.Add(sample);
        }
    }

    /// <summary>Closes the file, also after a failure: what was captured before it is still good.</summary>
    /// <returns>What went wrong: the file could not be finished, or the data stopped before the end. Null when nothing did.</returns>
    internal string? End()
    {
        lock (_lock)
        {
            _clock.Stop();
            if (_file is null)
            {
                return null;
            }

            try
            {
                using (_file)
                {
                    _sink!.Complete();
                    _sha256 = _file.Finish();
                }

                if (_sink.RowCount == 0)
                {
                    _sha256 = null;
                    File.Delete(_path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ex.Message;
            }

            // Somebody who stops a capture early knows why; one that ran its time without data did not measure.
            if (_sink.SampleCount == 0 && !StopRequested.IsCancellationRequested)
            {
                return "No data arrived during the capture.";
            }

            // The link can stay up while the data stops, and nothing else in the results would show it:
            // the rates are measured between the first sample and the last.
            var silentMs = _clock.ElapsedMilliseconds - _lastSampleAt;
            return silentMs > Math.Max(2000, 10_000 / Math.Max(1, _device.SampleRateHz))
                ? $"No data arrived in the last {silentMs} ms of the capture."
                : null;
        }
    }

    /// <summary>The longest time without a sample so far, also the time since the last one.</summary>
    internal long LongestSilenceMs
    {
        get
        {
            lock (_lock)
            {
                return Math.Max(_longestSilenceMs, _clock.ElapsedMilliseconds - _lastSampleAt);
            }
        }
    }

    /// <summary>The newest sample of each channel. Null until the capture has begun.</summary>
    internal IReadOnlyList<ChannelReading>? Latest()
    {
        lock (_lock)
        {
            return _latest is { } latest ? DaqifiAgent.ToReadings(latest, _setup) : null;
        }
    }

    /// <summary>What the capture has so far.</summary>
    internal CaptureResult? Snapshot()
    {
        lock (_lock)
        {
            if (_sink is not { } sink)
            {
                return null;
            }

            var run = new DaqifiAgent.LiveRun<SampleRowSink>(
                sink,
                _setup,
                new LiveCaptureOutcome(
                    sink.SampleCount, _clock.Elapsed, TimeSpan.FromMilliseconds(_lastSampleAt - _firstSampleAt)),
                ((ILiveSampleSource)_device).DroppedLiveSampleCount - _droppedBefore,
                _device.SampleRateHz);
            var empty = sink.SampleCount == 0;
            return DaqifiAgent.ToCaptureResult(DeviceId, run, rows: []) with
            {
                CaptureId = Id,
                Sha256 = _sha256,
                CsvPath = empty ? null : _path,
                CsvError = empty ? "No samples have arrived." : null,
            };
        }
    }
}
