using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Daqifi.Core.BoardChecks;

/// <summary>A number to compare with the nights before.</summary>
/// <param name="Slack">A change up to this is noise, however large it is in percent.</param>
internal sealed record Metric(string Name, double Value, string Unit, double Slack, bool HigherIsBetter = false);

internal sealed record RowResult(string Name, string Status, string Message, double Seconds, IReadOnlyList<Metric> Metrics);

/// <summary>A check that did not hold. Its message is for a person.</summary>
internal class CheckFailedException(string message) : Exception(message);

/// <summary>The board is another one, or works for somebody else. The run ends, and nobody may stop what the board does.</summary>
internal sealed class NotOurBoardException(string message) : CheckFailedException(message);

/// <summary>
/// The result file. It has all the checks from the start, and it is written before and after each one. So it still
/// says which check hung, or took the process with it, and which ones did not run because of that: their status is
/// then <c>running</c> and <c>waiting</c>.
/// </summary>
internal sealed class Report(string path, IReadOnlyList<string> names)
{
    public const int HungExitCode = 3;
    public const int NotOurBoardExitCode = 4;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>The checks take half a minute at most.</summary>
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(150);

    private readonly List<RowResult> _rows = [];
    private IReadOnlyList<RowResult> _written = [];

    /// <summary>
    /// Whether what the board does now comes from this run: it was the right board and idle when the run opened it. It is
    /// in the file at once, because whoever starts this program has to know it also after a crash.
    /// </summary>
    public bool IsOurs { get; private set; }

    public bool HasFailure => _rows.Any(r => r.Status == "fail");

    public void Skip(string name, string why) => Add(new RowResult(name, "skip", why, 0, []));

    public void Claim()
    {
        if (!IsOurs)
        {
            IsOurs = true;
            Write(_written);
        }
    }

    /// <returns>Whether it passed.</returns>
    public async Task<bool> RunAsync(string name, Func<List<Metric>, Task<string>> check)
    {
        Write([.. _rows, new RowResult(name, "running", "", 0, [])]);
        var clock = Stopwatch.StartNew();
        var metrics = new List<Metric>();
        RowResult result;
        try
        {
            var work = check(metrics);
            if (await Task.WhenAny(work, Task.Delay(s_limit)) != work)
            {
                // The check still has the port, so no other one can run in this process.
                Add(new RowResult(name, "fail", $"it did not end in {s_limit.TotalSeconds:F0} s", s_limit.TotalSeconds, []));
                Environment.Exit(HungExitCode);
            }

            var message = await work;
            result = new RowResult(name, "pass", message, 0, metrics);
        }
        catch (Exception e)
        {
            // Every kind of error is a result here, and the next check has its own connection.
            IsOurs &= e is not NotOurBoardException;
            result = new RowResult(name, "fail", e is CheckFailedException ? e.Message : $"{e.GetType().Name}: {e.Message}", 0, metrics);
        }

        Add(result with { Seconds = Math.Round(clock.Elapsed.TotalSeconds, 2) });
        return result.Status == "pass";
    }

    private void Add(RowResult row)
    {
        _rows.Add(row);
        Console.WriteLine($"{row.Status,-4} {row.Seconds,6:F1} s  {row.Name}: {row.Message}");
        Write(_rows);
    }

    private void Write(IReadOnlyList<RowResult> rows)
    {
        _written = rows;
        RowResult[] all = [.. rows, .. names.Skip(rows.Count).Select(n => new RowResult(n, "waiting", "", 0, []))];
        var next = path + ".new";
        File.WriteAllText(next, JsonSerializer.Serialize(new { ours = IsOurs, rows = all }, Json));
        File.Move(next, path, overwrite: true);
    }
}
