using System.Diagnostics;
using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;

namespace Daqifi.Core.BoardChecks;

/// <summary>
/// The checks. Each one has a connection of its own, so a failure does not spoil the next one. None changes a
/// network, name or calibration setting or the firmware, and the only file they touch is a new one of their own.
/// </summary>
internal sealed class Checks
{
    public static readonly IReadOnlyList<(string Name, string What, Func<Checks, string?> WhyNot, Func<Checks, List<Metric>, Task<string>> Run)> All =
    [
        ("connect", "connects again and again", _ => null, (c, m) => c.ConnectAsync(m)),
        ("questions", "each answer belongs to its question", _ => null, (c, m) => c.QuestionsAsync(m)),
        ("stream-16-inputs", "16 inputs at 1,000 Hz, nothing lost", _ => null, (c, m) => c.StreamAsync(m, 16, 1000, 20)),
        ("stream-fast", "1 input at 5,000 Hz, nothing lost", c => c._options.IsTcp ? "only over USB" : null, (c, m) => c.StreamAsync(m, 1, 5000, 20)),
        ("restart", "stops and starts a stream, with no old sample in the new one", _ => null, (c, m) => c.RestartAsync(m)),
        ("left-streaming", "connects to a board that still streams", _ => null, (c, m) => c.LeftStreamingAsync(m)),
        ("analog-wire", "an output switches the input that it is wired to", c => c._options.AnalogWire is null ? "no wire" : null, (c, m) => c.WireAsync(m, c._options.AnalogWire!, true)),
        ("digital-wire", "an output switches the line that it is wired to", c => c._options.DigitalWire is null ? "no wire" : null, (c, m) => c.WireAsync(m, c._options.DigitalWire!, false)),
        ("sd-card", "records, lists, downloads and reads a log", c => !c._options.Sd ? "not on this board" : c._options.IsTcp ? "only over USB" : null, (c, m) => c.SdCardAsync(m)),
    ];

    private readonly RunOptions _options;
    private readonly Report _report;
    private readonly Bench _bench;

    private Checks(RunOptions options, IReadOnlyList<string> chosen)
    {
        _options = options;
        _report = new Report(options.Out, chosen);
        _bench = new Bench(options, _report.Claim);
    }

    public static async Task<int> RunAsync(RunOptions options)
    {
        var chosen = All.Where(c => options.Rows.Count == 0 || options.Rows.Contains(c.Name)).ToArray();
        var checks = new Checks(options, [.. chosen.Select(c => c.Name)]);
        var report = checks._report;
        foreach (var (name, _, whyNot, run) in chosen)
        {
            if (whyNot(checks) is { } reason)
            {
                report.Skip(name, reason);
                continue;
            }

            // What a failed check left running is ours only if the check, or one before it, had the board.
            var hasPassed = await report.RunAsync(name, metrics => run(checks, metrics));
            checks._bench.MayBeBusy = !hasPassed && report.IsOurs;
            if (checks._bench.WasRefused)
            {
                return Report.NotOurBoardExitCode;
            }

            await Task.Delay(checks._bench.BetweenConnections);
        }

        return report.HasFailure ? 1 : 0;
    }

    private static void Require(bool holds, string otherwise)
    {
        if (!holds)
        {
            throw new CheckFailedException(otherwise);
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private static double Ms(long since) => Stopwatch.GetElapsedTime(since).TotalMilliseconds;

    private static async Task UntilAsync(Func<bool> holds, TimeSpan limit, string otherwise)
    {
        var start = Stopwatch.GetTimestamp();
        while (!holds())
        {
            Require(Stopwatch.GetElapsedTime(start) < limit, otherwise);
            await Task.Delay(5);
        }
    }

    /// <summary>Puts things back after <paramref name="body"/>. The first thing that went wrong is the one to report.</summary>
    private static async Task ThenAlwaysAsync(Func<Task> body, Func<Task> putBack)
    {
        try
        {
            await body();
        }
        catch
        {
            try
            {
                await putBack();
            }
            catch (Exception e)
            {
                Console.WriteLine($"     and then: {e.Message}");
            }

            throw;
        }

        await putBack();
    }

    private static IChannel[] Enable(DaqifiStreamingDevice board, int inputs)
    {
        board.DisableAllChannels();
        var channels = board.GetChannelsSnapshot().Where(c => c.Type == ChannelType.Analog).OrderBy(c => c.ChannelNumber).Take(inputs).ToArray();
        Require(channels.Length == inputs, $"the board has {channels.Length} analog inputs, and not {inputs}");
        board.EnableChannels(channels);
        return channels;
    }

    private async Task<string> ConnectAsync(List<Metric> metrics)
    {
        var times = new List<double>();
        for (var i = 0; i < (_options.IsTcp ? 3 : 6); i++)
        {
            var start = Stopwatch.GetTimestamp();
            await using var board = await _bench.ConnectAsync();
            times.Add(Ms(start));
            Require(board.State == DeviceState.Ready, $"the state is {board.State}");
            Require(!board.IsStreaming, "it says that it streams");
            await board.DisconnectAsync();
            await Task.Delay(_bench.BetweenConnections);
        }

        metrics.Add(new Metric("time to connect", Median(times), "ms", 300));
        return $"{times.Count} times, {Median(times):F0} ms, longest {times.Max():F0} ms";
    }

    private async Task<string> QuestionsAsync(List<Metric> metrics)
    {
        // None has an answer that another one can have.
        (string Question, Func<string, bool> Belongs)[] questions =
        [
            ("*IDN?", a => a.StartsWith("DAQiFi,", StringComparison.OrdinalIgnoreCase)),
            ("SYSTem:ERRor?", a => a.Contains("No error", StringComparison.OrdinalIgnoreCase)),
            ("SYSTem:POWer:STATe?", a => int.TryParse(a, out _)),
        ];
        await using var board = await _bench.ConnectAsync();
        var times = new List<double>();
        for (var i = 0; i < 45; i++)
        {
            var (question, belongs) = questions[i % questions.Length];
            var start = Stopwatch.GetTimestamp();
            var answer = await board.AskAsync(question);
            times.Add(Ms(start));
            Require(belongs(answer), $"question {i + 1}, {question}, got '{answer}'");
        }

        metrics.Add(new Metric("time for an answer", Median(times), "ms", 20));
        return $"{times.Count} questions, {Median(times):F0} ms each, longest {times.Max():F0} ms";
    }

    private async Task<string> StreamAsync(List<Metric> metrics, int inputs, int rateHz, int seconds)
    {
        await using var board = await _bench.ConnectAsync();
        var channels = Enable(board, inputs);
        board.SampleRateHz = rateHz;
        StreamCheck[] streams;
        long started, first;
        using (var recorder = new Recorder(channels))
        {
            started = Stopwatch.GetTimestamp();
            await board.StartStreamingAsync();
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            await board.StopStreamingAsync();
            Require(board.SampleRateHz == rateHz, $"it ran at {board.SampleRateHz} Hz, and not at {rateHz}");
            streams = [.. channels.Select(c => StreamCheck.Of(recorder.Of(c), rateHz, board.TimestampFrequencyHz))];
            first = recorder.Of(channels[0])[0].At;
        }

        var lost = streams.Sum(s => s.Lost);
        var least = streams.Min(s => s.Count);
        metrics.Add(new Metric("first sample after", Stopwatch.GetElapsedTime(started, first).TotalMilliseconds, "ms", 150));
        metrics.Add(new Metric("longest pause", streams.Max(s => s.LongestPauseMs), "ms", _options.IsTcp ? 1000 : 150));
        Require(lost == 0, $"{lost} of {streams.Sum(s => s.Count + s.Lost)} samples are missing");
        Require(streams.All(s => s.Backwards == 0), $"{streams.Sum(s => s.Backwards)} samples are old or came twice");
        Require(streams.All(s => Math.Abs(s.RateHz / rateHz - 1) < 0.01), $"the rate was {streams[0].RateHz:F1} Hz, and not {rateHz}");

        // A stream that is complete but ends early, or comes too slowly, has no gap.
        Require(least > seconds * rateHz * 0.9, $"only {least} samples of an input came in {seconds} s");
        return $"{streams.Sum(s => (long)s.Count)} samples, none missing, longest pause {streams.Max(s => s.LongestPauseMs):F0} ms";
    }

    private async Task<string> RestartAsync(List<Metric> metrics)
    {
        const int rateHz = 200;
        await using var board = await _bench.ConnectAsync();
        var input = Enable(board, 1)[0];
        board.SampleRateHz = rateHz;
        var times = new List<double>();
        for (var i = 0; i < 12; i++)
        {
            using var recorder = new Recorder([input]);
            var start = Stopwatch.GetTimestamp();
            await board.StartStreamingAsync();
            await UntilAsync(() => recorder.Of(input).Length >= 60, TimeSpan.FromSeconds(10), $"start {i + 1}: no stream within 10 s");
            await board.StopStreamingAsync();
            var samples = recorder.Of(input);
            times.Add(Stopwatch.GetElapsedTime(start, samples[0].At).TotalMilliseconds);
            var stream = StreamCheck.Of(samples, rateHz, board.TimestampFrequencyHz);
            Require(stream is { Lost: 0, Backwards: 0 }, $"start {i + 1}: {stream.Lost} samples missing, {stream.Backwards} old");
            await Task.Delay(i % 3 * 100);
        }

        metrics.Add(new Metric("start to first sample", Median(times), "ms", 100));
        return $"{times.Count} starts, first sample after {Median(times):F0} ms, longest {times.Max():F0} ms";
    }

    private async Task<string> LeftStreamingAsync(List<Metric> metrics)
    {
        // The card first: a stream that starts while it logs writes over the last recording.
        await _bench.SendRawAsync("SYSTem:STORage:SD:ENAble 0", $"SYSTem:STReam:INTerface {(_options.IsTcp ? 1 : 0)}",
            "ENAble:VOLTage:DC 1", "SYSTem:StartStreamData 100");
        _bench.MayBeBusy = true;
        var start = Stopwatch.GetTimestamp();
        await using var board = await _bench.ConnectAsync();
        metrics.Add(new Metric("time to connect", Ms(start), "ms", 500));
        Require(!board.IsStreaming, "it says that it streams");
        var input = Enable(board, 1)[0];
        board.SampleRateHz = 100;
        using var recorder = new Recorder([input]);
        await board.StartStreamingAsync();
        await UntilAsync(() => recorder.Of(input).Length >= 100, TimeSpan.FromSeconds(10), "no stream within 10 s");
        await board.StopStreamingAsync();
        var stream = StreamCheck.Of(recorder.Of(input), 100, board.TimestampFrequencyHz);
        Require(stream is { Lost: 0, Backwards: 0 }, $"{stream.Lost} samples missing, {stream.Backwards} old");
        return "connected, and streams again";
    }

    private async Task<string> WireAsync(List<Metric> metrics, Wire wire, bool isAnalog)
    {
        await using var board = await _bench.ConnectAsync();
        board.DisableAllChannels();
        var all = board.GetChannelsSnapshot();
        var output = all.OfType<IDigitalChannel>().Single(c => c.ChannelNumber == wire.From);
        var input = all.Single(c => c.ChannelNumber == wire.To && c.Type == (isAnalog ? ChannelType.Analog : ChannelType.Digital));
        var times = new List<double>();
        await ThenAlwaysAsync(async () =>
        {
            if (!isAnalog)
            {
                board.SetDioDirection((IDigitalChannel)input, ChannelDirection.Input);
            }

            board.SetDioValue(output, false);
            board.SetDioDirection(output, ChannelDirection.Output);
            board.EnableChannel(input);
            board.SampleRateHz = 500;
            using var recorder = new Recorder([input]);
            await board.StartStreamingAsync();
            bool Is(Recorder.Sample s, bool high) => isAnalog ? (high ? s.Value > 2 : s.Value < 0.8) : s.Value > 0.5 == high;
            for (var i = 0; i < 21; i++)
            {
                var high = i % 2 == 1;
                var start = Stopwatch.GetTimestamp();
                board.SetDioValue(output, high);
                long at = 0;
                await UntilAsync(() => recorder.Of(input) is [.., var last] && last.At > start && Is(last, high) && (at = last.At) > 0,
                    TimeSpan.FromSeconds(3), $"DIO{wire.From} {(high ? "HIGH" : "LOW")} did not reach {(isAnalog ? "AI" : "DIO")}{wire.To} within 3 s");
                if (i > 0)
                {
                    times.Add(Stopwatch.GetElapsedTime(start, at).TotalMilliseconds);
                }

                await Task.Delay(50);
            }
        },
        async () =>
        {
            if (board.IsStreaming)
            {
                await board.StopStreamingAsync();
            }

            // A line that is left as an output could work against whatever is connected to it next.
            board.SetDioValue(output, false);
            board.SetDioDirection(output, ChannelDirection.Input);
            board.DisableAllChannels();
            Require(await board.AskAsync("*IDN?") != "", "no answer after the wire was released");
        });

        metrics.Add(new Metric("command to sample", Median(times), "ms", 60));
        return $"{times.Count} switches, {Median(times):F0} ms each, longest {times.Max():F0} ms";
    }

    private async Task<string> SdCardAsync(List<Metric> metrics)
    {
        const int rateHz = 500;
        const int seconds = 20;
        await using var board = await _bench.ConnectAsync();
        ISdCardOperations card = board;
        Enable(board, 4);
        board.SampleRateHz = rateHz;

        // A name that no recording has, and no overwriting, so the file that is deleted at the end is the one of this check.
        var logFile = $"nightly_{DateTime.UtcNow:yyyyMMdd}_{Guid.NewGuid().ToString("N")[..8]}.bin";
        await board.StartSdCardLoggingAsync(logFile, SdCardLogFormat.Protobuf, overwrite: false, CancellationToken.None);
        var local = Path.Combine(Path.GetTempPath(), $"nightly-{Guid.NewGuid():N}.bin");
        var message = "";
        await ThenAlwaysAsync(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds));
            }
            finally
            {
                await board.StopSdCardLoggingAsync();
            }

            Require(!board.LastSdCardLogEndedEarly, "the log ended early");
            var start = Stopwatch.GetTimestamp();
            var files = await board.GetSdCardFilesAsync();
            metrics.Add(new Metric("list", Ms(start), "ms", 500));
            Require(files.Any(f => f.FileName.Equals(logFile, StringComparison.OrdinalIgnoreCase)), $"{logFile} is not in the list of {files.Count} files");

            SdCardDownloadResult download;
            await using (var to = File.Create(local))
            {
                start = Stopwatch.GetTimestamp();
                download = await board.DownloadSdCardFileAsync(logFile, to);
                metrics.Add(new Metric("download", download.SizeInBytes / 1024.0 / (Ms(start) / 1000), "KiB/s", 50, HigherIsBetter: true));
            }

            var log = await SdCardLogFile.ParseFileAsync(local, SdCardParseOptions.ForDevice(board));
            var times = new List<DateTime>();
            await foreach (var sample in log.Samples)
            {
                Require(sample.AnalogValues.Count == 4, $"row {times.Count + 1} has {sample.AnalogValues.Count} values, and not 4");
                times.Add(sample.Timestamp);
            }

            Require(times.Count > seconds * rateHz * 0.9, $"only {times.Count} rows in {seconds} s at {rateHz} Hz");
            var wrong = times.Zip(times.Skip(1), (a, b) => (b - a).TotalSeconds * rateHz).Count(step => Math.Abs(step - 1) > 0.05);
            Require(wrong == 0, $"{wrong} of {times.Count} rows have the wrong distance to the row before");
            message = $"{times.Count} rows, none missing, {download.SizeInBytes / 1024} KiB at {metrics[^1].Value:F0} KiB/s";
        },
        async () =>
        {
            File.Delete(local);
            await card.DeleteSdCardFileAsync(logFile);
        });
        return message;
    }
}
