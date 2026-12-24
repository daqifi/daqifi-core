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
    /// <summary>What a capture leaves free on the disk, for the rest of the computer.</summary>
    internal const long DiskReserveBytes = 1_000_000_000;

    private static readonly TimeSpan DiskCheckInterval = TimeSpan.FromSeconds(1);

    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _firstSample = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch _clock = new();
    private readonly DaqifiStreamingDevice _device;
    private readonly string _path;
    private readonly Func<string, long?> _freeDiskBytes;

    private CaptureFile? _file;
    private SampleRowSink? _sink;
    private LatestValueSink? _latest;
    private DaqifiAgent.LiveSetup _setup;
    private long _droppedBefore;
    private string? _sha256;
    private LiveCaptureOutcome? _outcome;
    private TimeSpan _firstSampleAt;
    private TimeSpan _lastSampleAt;
    private TimeSpan _longestSilence;
    private TimeSpan _diskCheckedAt;

    internal BackgroundCapture(string id, string deviceId, DaqifiStreamingDevice device, TimeSpan window, Func<string, long?> freeDiskBytes)
    {
        Id = id;
        DeviceId = deviceId;
        _device = device;
        Window = window;
        _path = DaqifiAgent.CapturePath(id);
        _freeDiskBytes = freeDiskBytes;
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
        CheckDisk("was not started");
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
            var now = _clock.Elapsed;
            _longestSilence = Longer(_longestSilence, now - _lastSampleAt);
            _lastSampleAt = now;
            if (_firstSample.TrySetResult())
            {
                _firstSampleAt = _lastSampleAt;
            }

            if (now - _diskCheckedAt >= DiskCheckInterval)
            {
                _diskCheckedAt = now;
                CheckDisk("ended early. Its rows so far are kept");
            }

            _latest!.Add(sample);
            return _sink!.Add(sample);
        }
    }

    /// <summary>Closes the file, also after a failure: what was captured before it is still good.</summary>
    /// <param name="outcome">How the capture went, or null when it failed. This clock includes the time to stop the stream.</param>
    /// <returns>Why the file could not be finished, or null.</returns>
    internal string? End(LiveCaptureOutcome? outcome)
    {
        lock (_lock)
        {
            _clock.Stop();
            _outcome = outcome;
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

            return null;
        }
    }

    /// <summary>What the capture has so far, all of it at one moment.</summary>
    internal StoredCapture Report(WireCaptureState state, string? error)
    {
        lock (_lock)
        {
            return new StoredCapture(Id, state, error, File: null, Figures())
            {
                Latest = state == WireCaptureState.Running && _latest is { } latest ? DaqifiAgent.ToReadings(latest, _setup) : null,
            };
        }
    }

    /// <summary>The statistics so far. Called with the lock held.</summary>
    private CaptureResult? Figures()
    {
        if (_sink is not { } sink)
        {
            return null;
        }

        var elapsed = _clock.Elapsed;
        var silence = elapsed - _lastSampleAt;
        var run = new DaqifiAgent.LiveRun<SampleRowSink>(
            sink,
            _setup,
            _outcome ?? new LiveCaptureOutcome(
                sink.SampleCount, elapsed, _lastSampleAt - _firstSampleAt, Longer(_longestSilence, silence), silence),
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

    /// <summary>
    /// Ends the capture before the disk is full: a day of samples can fill one, and then everything
    /// else on the computer fails with it.
    /// </summary>
    private void CheckDisk(string outcome)
    {
        var folder = Path.GetDirectoryName(_path)!;
        if (_freeDiskBytes(folder) is { } free && free < DiskReserveBytes)
        {
            throw new IOException(
                $"The disk with {folder} has {free / 1_000_000} MB free. A capture leaves {DiskReserveBytes / 1_000_000} MB, "
                + $"so this one {outcome}. Delete capture files you no longer need, or use a lower rate or fewer channels.");
        }
    }

    /// <summary>The free space of the disk that has <paramref name="folder"/>, or null when it cannot be told.</summary>
    internal static long? FreeDiskBytes(string folder)
    {
        try
        {
            // Windows knows drives by their root. Elsewhere a folder can be on another disk than the root.
            return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(folder)! : folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static TimeSpan Longer(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
