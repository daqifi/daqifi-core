using System;
using System.Collections.Generic;
using System.IO;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Decides what unit a text log's analog values are in. Used by the CSV and the JSON path.
/// </summary>
/// <remarks>
/// <para>
/// The rule reads the unit from the file rather than assuming every value is a raw ADC code.
/// Firmware writes a reading in one of three forms. From 3.10.0 a log names the one it used in its
/// header (daqifi/daqifi-nyquist-firmware#1179), in the <c># Units:</c> line of a CSV log and in the
/// <c>"meta"</c> object of a JSON log, and <see cref="FromStatedName"/> reads that name. The rest of
/// this rule is for a log that names none (firmware 3.9.1 and older). There the lexical form of the
/// value separates the volts case from the other two: <c>csv_encoder.c</c> and
/// <c>JSON_Encoder.c</c> write volts with a decimal point, and write both raw ADC codes and
/// millivolts as whole numbers.
/// </para>
/// <para>
/// So: a value with a decimal point or an exponent is volts. A whole number is a raw ADC code
/// or millivolts, and <see cref="SdCardParseOptions.IntegerValueUnits"/> says which. A row that
/// mixes the two forms states no single unit at all, and that is an error rather than a guess —
/// a reading that is wrong by a factor of 1000 is worse than a refused file.
/// </para>
/// <para>
/// A non-finite reading is outside all of that. Firmware 3.8.0 and older write <c>nan</c> or
/// <c>inf</c> for one with <c>printf("%f")</c>, and neither token carries a unit: there is no quantity to
/// be wrong by a factor of 1000. So a non-finite value is excluded from the counts the rule
/// decides on, and a row whose finite values all agree resolves to their form rather than being
/// refused because one channel read non-finite (closes #883). A row with no finite value at all
/// falls back to the caller's whole-number default here. <see cref="Resolve"/> asks that only of a log with
/// no finite value anywhere; otherwise it gives such a row the unit of a row that has one.
/// </para>
/// </remarks>
internal static class SdCardAnalogValueUnitRule
{
    /// <summary>The longest part of a refused row that an exception message quotes.</summary>
    private const int MaxQuotedLength = 500;

    /// <summary>
    /// Reads the unit name firmware 3.10.0 and newer state in a log's header:
    /// <c>sample_units_name</c> in <c>SampleEmit.h</c> writes <c>V</c>, <c>mV</c> or <c>raw</c>.
    /// </summary>
    /// <param name="name">The name, exactly as the file states it.</param>
    /// <returns>The unit of every analog value in the recording.</returns>
    /// <exception cref="InvalidDataException">
    /// The name is none of the three. A unit this version does not know cannot be converted, and
    /// a guess could be wrong by a factor of 1000 or more.
    /// </exception>
    internal static SdCardAnalogValueUnit FromStatedName(string name) => name switch
    {
        "V" => SdCardAnalogValueUnit.Volts,
        "mV" => SdCardAnalogValueUnit.Millivolts,
        "raw" => SdCardAnalogValueUnit.RawAdcCodes,
        _ => throw new InvalidDataException(
            $"The SD card log states its analog values are in '{name}', and this version knows " +
            "only 'V', 'mV' and 'raw'. Reading the values as one of those could report a voltage " +
            "wrong by a factor of 1000 or more.")
    };

    /// <summary>
    /// Reports whether a value token is written in the volts form: with a decimal point or an
    /// exponent. The test is on the text, not on the parsed number, because <c>245</c> and
    /// <c>245.0</c> parse to the same <c>double</c> while meaning different units.
    /// </summary>
    /// <param name="token">One value token, as the file wrote it.</param>
    /// <returns><c>true</c> for the volts form; <c>false</c> for a whole number.</returns>
    internal static bool IsDecimalForm(string token) =>
        token.AsSpan().IndexOfAny('.', 'e', 'E') >= 0;

    /// <summary>
    /// Reports whether a parsed value states no unit, so that <see cref="ResolveRowUnit"/> must
    /// not read a form off it. That is every non-finite reading: <c>nan</c>, <c>inf</c>,
    /// <c>Infinity</c>, their signed and differently-cased spellings, and the infinity symbol.
    /// </summary>
    /// <remarks>
    /// This test is on the parsed number rather than on the token, which is the opposite of
    /// <see cref="IsDecimalForm"/> and deliberate. The lexical test exists only because
    /// <c>245</c> and <c>245.0</c> are the same number in different units; a non-finite value
    /// has no such ambiguity, and matching the parsed value covers every spelling the parser
    /// accepts instead of a list of words that has to be kept in step with it.
    /// </remarks>
    /// <param name="value">One analog value, already parsed.</param>
    /// <returns><c>true</c> when the value carries no unit.</returns>
    internal static bool IsUnitlessValue(double value) => !double.IsFinite(value);

    /// <summary>
    /// Decides the unit of one CSV row or JSON reading. The unit the header states wins. Without one,
    /// a row with a finite value is read by the form its numbers are written in, and a row with none
    /// takes <paramref name="knownUnit"/>.
    /// </summary>
    /// <param name="statedUnit">The unit the header states, or <c>null</c>.</param>
    /// <param name="knownUnit">
    /// The unit of the last row before this one with a finite value, or at the start of the log of the
    /// first one after it. <c>null</c> when the log has none.
    /// </param>
    /// <param name="finiteValueCount">See <see cref="ResolveRowUnit"/>.</param>
    /// <param name="decimalFormCount">See <see cref="ResolveRowUnit"/>.</param>
    /// <param name="integerValueUnits">See <see cref="ResolveRowUnit"/>.</param>
    /// <param name="line">See <see cref="ResolveRowUnit"/>.</param>
    /// <returns>The unit to apply to the row.</returns>
    /// <exception cref="InvalidDataException">See <see cref="ResolveRowUnit"/>.</exception>
    internal static SdCardAnalogValueUnit Resolve(
        SdCardAnalogValueUnit? statedUnit,
        SdCardAnalogValueUnit? knownUnit,
        int finiteValueCount,
        int decimalFormCount,
        SdCardIntegerValueUnits? integerValueUnits,
        string line) =>
        statedUnit
        ?? (finiteValueCount == 0 ? knownUnit : null)
        ?? ResolveRowUnit(finiteValueCount, decimalFormCount, integerValueUnits, line);

    /// <summary>
    /// Decides one row's unit from how many of its values are written in the volts form.
    /// </summary>
    /// <param name="finiteValueCount">
    /// How many analog values the row holds that state a unit — that is, every value except the
    /// non-finite ones, which <see cref="IsUnitlessValue"/> identifies.
    /// </param>
    /// <param name="decimalFormCount">How many of those are written in the volts form.</param>
    /// <param name="integerValueUnits">
    /// What the caller says a whole number means. <c>null</c> means the caller did not say, and
    /// the row is then read as raw ADC codes, which is what every release before this one did.
    /// </param>
    /// <param name="line">
    /// The row, or the JSON object that holds the sample. The exception message for a mixed row
    /// quotes its first <see cref="MaxQuotedLength"/> characters.
    /// </param>
    /// <returns>The unit to apply to the row.</returns>
    /// <exception cref="InvalidDataException">
    /// The row mixes the volts form and the whole-number form, so no single unit covers it.
    /// </exception>
    internal static SdCardAnalogValueUnit ResolveRowUnit(
        int finiteValueCount,
        int decimalFormCount,
        SdCardIntegerValueUnits? integerValueUnits,
        string line)
    {
        if (decimalFormCount == finiteValueCount && finiteValueCount > 0)
        {
            return SdCardAnalogValueUnit.Volts;
        }

        if (decimalFormCount > 0)
        {
            // One JSON object can hold many samples, and so be thousands of characters long.
            var quoted = line.Length > MaxQuotedLength ? line[..MaxQuotedLength] + "..." : line;

            throw new InvalidDataException(
                $"SD card log row '{quoted}' mixes values written with a decimal point with " +
                "whole numbers, so no single unit covers the row. Firmware writes one form for " +
                "every channel in a recording, so this file is not one it produced. Reading " +
                "the row either way would report a voltage wrong by a factor of 1000 or more.");
        }

        return integerValueUnits == SdCardIntegerValueUnits.Millivolts
            ? SdCardAnalogValueUnit.Millivolts
            : SdCardAnalogValueUnit.RawAdcCodes;
    }

    /// <summary>
    /// Converts whole-number millivolts to volts. The device has already applied its
    /// calibration to these values, so this divides by 1000 and does nothing else.
    /// </summary>
    /// <param name="millivolts">The row's values, in millivolts.</param>
    /// <returns>The same readings, in volts.</returns>
    internal static IReadOnlyList<double> MillivoltsToVolts(IReadOnlyList<double> millivolts)
    {
        var result = new double[millivolts.Count];
        for (var i = 0; i < millivolts.Count; i++)
        {
            result[i] = millivolts[i] / 1000.0;
        }

        return result;
    }
}
