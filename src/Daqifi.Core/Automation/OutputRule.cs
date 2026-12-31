using System;

namespace Daqifi.Core.Automation;

/// <summary>
/// One rule for a digital output, such as "drive the pin high while the input is above 3 V".
/// <see cref="OutputRuleSet"/> decides from the values when the output must change.
/// </summary>
public sealed class OutputRule
{
    /// <summary>Creates a rule.</summary>
    /// <param name="side">The side of <paramref name="level"/> on which a value is past the limit.</param>
    /// <param name="level">The limit, in the unit of the values.</param>
    /// <param name="hysteresis">
    /// How far a value must come back before it is no longer past the limit, 0 or more. Without it, a noisy
    /// signal at its limit switches the output again and again.
    /// </param>
    /// <param name="outputLevel">The level of the output when a value goes past the limit: true is high.</param>
    /// <param name="switchesBack">
    /// True: the output gets the opposite level when the value has come back. False: it stays.
    /// </param>
    /// <param name="levelWhenBlind">
    /// The level of the output when the rule can no longer see its signal, because the values stopped or the
    /// caller ended the run. Null leaves the output as it is.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="side"/> is not defined, <paramref name="level"/> is not finite, or
    /// <paramref name="hysteresis"/> is not finite or is negative.
    /// </exception>
    public OutputRule(
        LimitSide side, double level, double hysteresis, bool outputLevel, bool switchesBack, bool? levelWhenBlind)
    {
        if (side is not (LimitSide.Above or LimitSide.Below))
        {
            throw new ArgumentOutOfRangeException(nameof(side), side, "The side must be Above or Below.");
        }

        if (!double.IsFinite(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "The level must be a finite number.");
        }

        if (!double.IsFinite(hysteresis) || hysteresis < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(hysteresis), hysteresis, "The hysteresis must be a finite number, 0 or more.");
        }

        Side = side;
        Level = level;
        Hysteresis = hysteresis;
        OutputLevel = outputLevel;
        SwitchesBack = switchesBack;
        LevelWhenBlind = levelWhenBlind;
    }

    /// <summary>The side of <see cref="Level"/> on which a value is past the limit.</summary>
    public LimitSide Side { get; }

    /// <summary>The limit, in the unit of the values.</summary>
    public double Level { get; }

    /// <summary>How far a value must come back before it is no longer past the limit.</summary>
    public double Hysteresis { get; }

    /// <summary>The level of the output when a value goes past the limit: true is high.</summary>
    public bool OutputLevel { get; }

    /// <summary>Whether the output gets the opposite level when the value has come back.</summary>
    public bool SwitchesBack { get; }

    /// <summary>
    /// The level of the output when the rule can no longer see its signal, or null to leave the output as it is.
    /// </summary>
    public bool? LevelWhenBlind { get; }

    /// <summary>Whether <paramref name="value"/> is past the limit, given whether the one before it was.</summary>
    internal bool IsPast(double value, bool wasPast)
    {
        var past = Side == LimitSide.Above ? value - Level : Level - value;
        return past > 0 || (wasPast && Hysteresis > 0 && past > -Hysteresis);
    }
}
