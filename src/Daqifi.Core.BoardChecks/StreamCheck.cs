using System.Diagnostics;

namespace Daqifi.Core.BoardChecks;

/// <summary>What the time stamps of one channel say about its stream.</summary>
/// <param name="Lost">Samples that are missing between two others, by the clock of the board.</param>
/// <param name="Backwards">Steps of that clock that are far shorter than one period: a sample twice, or an old one.</param>
/// <param name="RateHz">The rate by the clock of the board.</param>
/// <param name="LongestPauseMs">The longest time in which nothing came, by the clock of this computer.</param>
internal sealed record StreamCheck(int Count, long Lost, int Backwards, double RateHz, double LongestPauseMs)
{
    public static StreamCheck Of(IReadOnlyList<Recorder.Sample> samples, int rateHz, double ticksPerSecond)
    {
        if (samples.Count < 2)
        {
            throw new CheckFailedException($"only {samples.Count} samples came at {rateHz} Hz");
        }

        long lost = 0, ticks = 0;
        var backwards = 0;
        long pause = 0;
        for (var i = 1; i < samples.Count; i++)
        {
            var step = unchecked(samples[i].Tick - samples[i - 1].Tick);
            ticks += step;
            var periods = step / ticksPerSecond * rateHz;

            // The counter has 32 bits. An old sample makes a step of almost one turn of it.
            if (periods < 0.5 || step > uint.MaxValue / 2)
            {
                backwards++;
            }
            else
            {
                lost += (long)Math.Round(periods) - 1;
            }

            pause = Math.Max(pause, samples[i].At - samples[i - 1].At);
        }

        return new StreamCheck(samples.Count, lost, backwards, (samples.Count - 1 + lost) / (ticks / ticksPerSecond),
            Stopwatch.GetElapsedTime(0, pause).TotalMilliseconds);
    }
}
