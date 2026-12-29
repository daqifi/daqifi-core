using BenchmarkDotNet.Attributes;
using Daqifi.Core.Channel;
using Daqifi.Core.Export;

namespace Daqifi.Core.Benchmarks;

/// <summary>
/// A recording of 16 analog channels to CSV, per sample. The source is in memory and the text goes nowhere, so
/// this is the cost of the exporter alone.
/// </summary>
/// <remarks>
/// An hour at 16 channels and 3,518 Hz is 200 million samples, so 100 ns for each of them is 20 seconds of the
/// user's time.
/// </remarks>
[MemoryDiagnoser]
public class CsvExportBenchmarks
{
    private const int ChannelCount = 16;
    private const int RowCount = 50_000;

    private Recording _recording = null!;

    [Params(false, true)]
    public bool RelativeTime { get; set; }

    [GlobalSetup]
    public void Setup() => _recording = new Recording();

    [Benchmark(OperationsPerInvoke = ChannelCount * RowCount)]
    public Task ExportAll() => new CsvExporter().ExportAsync(
        _recording, TextWriter.Null, new CsvExportOptions { UseRelativeTime = RelativeTime, TimeZone = TimeZoneInfo.Utc });

    private sealed class Recording : ISampleSource
    {
        private readonly SampleRow[] _samples;

        public Recording()
        {
            Channels = Enumerable.Range(0, ChannelCount)
                .Select(i => new ChannelDescriptor("Nq1", "0011223344556677", $"AI{i}", ChannelType.Analog)).ToList();
            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
            _samples = Enumerable.Range(0, RowCount * ChannelCount)
                .Select(i => new SampleRow(
                    start + i / ChannelCount * TimeSpan.TicksPerMillisecond,
                    Channels[i % ChannelCount].Key,
                    i * 37 % 4_096 / 4_095.0 * 5.0) { TimestampKind = DateTimeKind.Utc })
                .ToArray();
        }

        public IReadOnlyList<ChannelDescriptor> Channels { get; }

        public string? ValueUnit => null;

        public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default) => new(_samples.Length);

#pragma warning disable CS1998 // The samples are in memory, so nothing is awaited.
        public async IAsyncEnumerable<SampleRow> StreamSamplesAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
#pragma warning restore CS1998
        {
            foreach (var sample in _samples)
            {
                yield return sample;
            }
        }
    }
}
