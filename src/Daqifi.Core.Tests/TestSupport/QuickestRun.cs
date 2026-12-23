namespace Daqifi.Core.Tests.TestSupport;

/// <summary>
/// Times code that must not wait, without failing when the machine is busy.
/// </summary>
/// <remarks>
/// A busy machine can make any one run slow, so a limit on a single run fails at random. Code that
/// really waits is slow in every run, so one quick run is enough to show that it does not.
/// </remarks>
internal static class QuickestRun
{
    private const int MaxRuns = 5;

    /// <summary>
    /// Repeats <paramref name="timedRun"/> until one run takes less than <paramref name="limit"/>,
    /// at most five times, and returns the shortest time.
    /// </summary>
    /// <param name="limit">Less than the wait the code must not do.</param>
    /// <param name="timedRun">Sets up a fresh run, times only the code under test, and returns that time.</param>
    public static async Task<TimeSpan> OfAsync(TimeSpan limit, Func<Task<TimeSpan>> timedRun)
    {
        var quickest = TimeSpan.MaxValue;
        for (var run = 0; run < MaxRuns && quickest >= limit; run++)
        {
            var elapsed = await timedRun();
            quickest = elapsed < quickest ? elapsed : quickest;
        }

        return quickest;
    }

    /// <summary>
    /// Repeats <paramref name="run"/> until one run does not throw <typeparamref name="TRefusal"/>,
    /// at most five times. For code that gives up after a fixed wait: on a busy machine the wait can
    /// run out before the test has done its part, but not in every run.
    /// </summary>
    /// <param name="run">Sets up and checks one fresh run.</param>
    public static void UntilNot<TRefusal>(Action run)
        where TRefusal : Exception
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                run();
                return;
            }
            catch (TRefusal) when (attempt < MaxRuns)
            {
                // Refused; the next run shows whether that was the machine.
            }
        }
    }
}
