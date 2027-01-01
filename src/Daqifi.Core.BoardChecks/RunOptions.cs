using System.Globalization;

namespace Daqifi.Core.BoardChecks;

/// <summary>A wire on the bench, from a digital line that the checks drive to an input.</summary>
internal sealed record Wire(int From, int To)
{
    public static Wire Parse(string text) =>
        text.Split(':') is [var from, var to] && Line(from) is { } f && Line(to) is { } t
            ? new Wire(f, t)
            : throw new ArgumentException($"a wire is <line>:<input>, for example 0:0, and not '{text}'");

    private static int? Line(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var line) && line < 16 ? line : null;
}

/// <summary>What one run checks. A check that the bench can't do, for example one without its wire, is skipped.</summary>
internal sealed record RunOptions
{
    public required string Target { get; init; }

    /// <summary>The board that has to be there. Another one is left alone.</summary>
    public required ulong Serial { get; init; }

    public required string Out { get; init; }
    public IReadOnlyList<string> Rows { get; init; } = [];
    public Wire? AnalogWire { get; init; }
    public Wire? DigitalWire { get; init; }
    public bool Sd { get; init; }

    /// <summary>Whether the board is at the other end of a network.</summary>
    public bool IsTcp => Target.StartsWith("tcp:", StringComparison.Ordinal);

    public static RunOptions Parse(string target, string[] args)
    {
        ulong? serial = null;
        string? output = null;
        var options = new RunOptions { Target = target, Serial = 0, Out = "" };
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");
            switch (args[i])
            {
                // As *IDN? gives it.
                case "--serial":
                    serial = ulong.TryParse(Next(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number)
                        ? number
                        : throw new ArgumentException("--serial needs the hexadecimal number that *IDN? gives");
                    break;
                case "--out": output = Next(); break;
                case "--rows": options = options with { Rows = Next().Split(',') }; break;
                case "--analog-wire": options = options with { AnalogWire = Wire.Parse(Next()) }; break;
                case "--digital-wire": options = options with { DigitalWire = Wire.Parse(Next()) }; break;
                case "--sd": options = options with { Sd = true }; break;
                default: throw new ArgumentException($"unknown argument '{args[i]}'");
            }
        }

        if (options.Rows.FirstOrDefault(r => Checks.All.All(c => c.Name != r)) is { } unknown)
        {
            throw new ArgumentException($"there is no check '{unknown}'");
        }

        // Two outputs on one wire work against each other and can damage the board.
        if (options.DigitalWire is { } wire && (wire.To == wire.From || wire.To == options.AnalogWire?.From))
        {
            throw new ArgumentException($"DIO{wire.To} is the reading end of --digital-wire, so nothing may drive it");
        }

        return options with
        {
            Serial = serial ?? throw new ArgumentException("--serial is required, so that no other board is used"),
            Out = output ?? throw new ArgumentException("--out is required"),
        };
    }
}
