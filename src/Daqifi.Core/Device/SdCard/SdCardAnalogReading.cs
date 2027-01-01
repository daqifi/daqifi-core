using System.Collections.Generic;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// The analog values of one CSV row or of one array in a JSON log, before scaling, with the evidence
/// for their unit (<see cref="SdCardAnalogValueUnitRule"/>).
/// </summary>
internal sealed class SdCardAnalogReading(int capacity = 0)
{
    private readonly List<double> _values = new(capacity);

    /// <summary>The reading of a digital-only sample: no values at all.</summary>
    public static SdCardAnalogReading None { get; } = new();

    /// <summary>The values, in the order the file states them. A non-finite one is NaN or an infinity.</summary>
    public IReadOnlyList<double> Values => _values;

    /// <summary>
    /// The channel number of each value, or <c>null</c> when the reading names no channels itself. It is
    /// all or nothing, because a partial list could pair a value with the wrong channel.
    /// </summary>
    public IReadOnlyList<int>? Channels { get; set; }

    /// <summary>How many of the values are finite, and so state a unit.</summary>
    public int FiniteValueCount { get; private set; }

    /// <summary>
    /// How many of those the file writes with a decimal point or an exponent. Taken from the text,
    /// because <c>245</c> and <c>245.0</c> parse to the same number and mean different units.
    /// </summary>
    public int DecimalFormCount { get; private set; }

    /// <summary>Adds one value.</summary>
    /// <param name="value">The value.</param>
    /// <param name="token">The value as the file writes it.</param>
    public void Add(double value, string token)
    {
        _values.Add(value);

        // A NaN or an infinity is not written in either unit form, so it is evidence for neither.
        if (SdCardAnalogValueUnitRule.IsUnitlessValue(value))
        {
            return;
        }

        FiniteValueCount++;
        if (SdCardAnalogValueUnitRule.IsDecimalForm(token))
        {
            DecimalFormCount++;
        }
    }
}
