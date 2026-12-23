using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Pins which unit the JSON parser reads an analog value as, and what it converts it to
/// (issue #1234).
/// <para>
/// The fixtures are the text <c>JSON_Encoder.c</c> writes. Firmware 3.10.0 states the unit in the
/// <c>"meta"</c> header; firmware 3.9.1 and older states none, and the parser then uses the same
/// rule as for a CSV log.
/// </para>
/// <para>
/// With the override below (resolution 4095, port range 10 V, slope 2, offset 0.5) the three
/// units give results that are far apart, so a wrong branch cannot pass.
/// </para>
/// </summary>
public sealed class SdCardJsonValueUnitTests
{
    /// <summary>The header of firmware 3.9.1 and older.</summary>
    private const string HeaderWithoutUnits =
        "{\"meta\":{\"dev\":\"Nyquist 1\",\"sn\":\"0123456789ABCDEF\",\"tick_hz\":42000000}}";

    /// <summary>What the override makes of the raw ADC code 2048.</summary>
    private const double Code2048InVolts = 2048.0 / 4095.0 * 10.0 * 2.0 + 0.5;

    // -------------------------------------------------------------------------
    // Firmware 3.10.0 and newer: the header states the unit
    // -------------------------------------------------------------------------

    [Theory]
    // The defaults of firmware 3.10.0: 4 decimals on a Nyquist 1, 6 on a Nyquist 3.
    [InlineData("V", "1.2207", true, SdCardAnalogValueUnit.Volts, 1.2207)]
    [InlineData("V", "-1.220703", true, SdCardAnalogValueUnit.Volts, -1.220703)]
    [InlineData("V", "1.2207", false, SdCardAnalogValueUnit.Volts, 1.2207)]
    // CONF:VOLTage:PRECision 0.
    [InlineData("mV", "1221", true, SdCardAnalogValueUnit.Millivolts, 1.221)]
    [InlineData("mV", "1221", false, SdCardAnalogValueUnit.Millivolts, 1.221)]
    // CONF:ADC:USECal 2. With no configuration the codes stay codes.
    [InlineData("raw", "2048", true, SdCardAnalogValueUnit.RawAdcCodes, Code2048InVolts)]
    [InlineData("raw", "2048", false, SdCardAnalogValueUnit.RawAdcCodes, 2048.0)]
    public async Task StatedUnit_DecidesTheConversion(
        string units, string value, bool withOverride, SdCardAnalogValueUnit expectedUnit, double expectedVolts)
    {
        var sample = Assert.Single(await ParseAsync(Options(withOverride), Header(units), Sample(1000, value)));

        Assert.Equal(expectedUnit, sample.SourceAnalogValueUnit);
        Assert.Equal(expectedVolts, sample.AnalogValues[0], 9);
    }

    [Theory]
    // The caller's answer for whole numbers is for a log that states no unit. Here it is wrong.
    [InlineData("mV", SdCardIntegerValueUnits.RawAdcCodes, "2048", SdCardAnalogValueUnit.Millivolts, 2.048)]
    [InlineData("raw", SdCardIntegerValueUnits.Millivolts, "2048", SdCardAnalogValueUnit.RawAdcCodes, Code2048InVolts)]
    // A tool that writes the file again can drop the zeros of 2.0000. The header still says volts.
    [InlineData("V", SdCardIntegerValueUnits.Millivolts, "2", SdCardAnalogValueUnit.Volts, 2.0)]
    public async Task StatedUnit_WinsOverTheOptionAndTheNumberForm(
        string units,
        SdCardIntegerValueUnits option,
        string value,
        SdCardAnalogValueUnit expectedUnit,
        double expectedVolts)
    {
        var sample = Assert.Single(await ParseAsync(Options(true, option), Header(units), Sample(1000, value)));

        Assert.Equal(expectedUnit, sample.SourceAnalogValueUnit);
        Assert.Equal(expectedVolts, sample.AnalogValues[0], 9);
    }

    [Fact]
    public async Task StatedUnit_AppliesToEveryObject_AndADigitalOnlyObjectReportsItToo()
    {
        // Firmware 3.10.0 writes each digital sample in an object of its own.
        var samples = await ParseAsync(
            Options(true),
            Header("mV"),
            Sample(1000, "1221", "15"),
            "{\n\"ts\":1500,\n\"di\":[{\"ts\":0, \"mask\":65535, \"val\":3}]\n}",
            Sample(2000, "1222", "16"));

        Assert.Equal(3, samples.Count);
        Assert.All(samples, s => Assert.Equal(SdCardAnalogValueUnit.Millivolts, s.SourceAnalogValueUnit));
        Assert.Equal(new[] { 1.221, 0.015 }, samples[0].AnalogValues);
        Assert.Empty(samples[1].AnalogValues);
        Assert.Equal(3u, samples[1].DigitalData);
        Assert.Equal(new[] { 1.222, 0.016 }, samples[2].AnalogValues);
    }

    [Fact]
    public async Task LaterHeader_StatesTheUnitOfTheObjectsAfterIt()
    {
        // Two recordings joined into one file. Each header speaks for its own part only.
        var samples = await ParseAsync(
            Options(true),
            Header("mV"),
            Sample(1000, "2048"),
            HeaderWithoutUnits,
            Sample(2000, "2048"));

        Assert.Equal(
            new[] { SdCardAnalogValueUnit.Millivolts, SdCardAnalogValueUnit.RawAdcCodes },
            samples.Select(s => s.SourceAnalogValueUnit));
        Assert.Equal(2.048, samples[0].AnalogValues[0], 9);
        Assert.Equal(Code2048InVolts, samples[1].AnalogValues[0], 9);
    }

    [Theory]
    [InlineData("uV")]
    [InlineData("MV")]
    [InlineData("")]
    public async Task UnknownStatedUnit_FailsInsteadOfGuessing(string units)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => ParseAsync(Options(true), Header(units), Sample(1000, "1.2207")));

        Assert.Contains($"'{units}'", error.Message);
    }

    // -------------------------------------------------------------------------
    // Firmware 3.9.1 and older: no unit in the header, so the CSV rule applies
    // -------------------------------------------------------------------------

    [Theory]
    // A decimal point or an exponent means volts, whatever the option says.
    [InlineData("1.2207", null, true, SdCardAnalogValueUnit.Volts, 1.2207)]
    [InlineData("0.0000", null, true, SdCardAnalogValueUnit.Volts, 0.0)]
    [InlineData("1.2E-03", null, true, SdCardAnalogValueUnit.Volts, 0.0012)]
    [InlineData("1.2207", SdCardIntegerValueUnits.Millivolts, true, SdCardAnalogValueUnit.Volts, 1.2207)]
    [InlineData("1.2207", null, false, SdCardAnalogValueUnit.Volts, 1.2207)]
    // A whole number is a raw code or millivolts, and the file does not say which. Unset means raw.
    [InlineData("2048", null, true, SdCardAnalogValueUnit.RawAdcCodes, Code2048InVolts)]
    [InlineData("2048", SdCardIntegerValueUnits.RawAdcCodes, true, SdCardAnalogValueUnit.RawAdcCodes, Code2048InVolts)]
    [InlineData("2048", SdCardIntegerValueUnits.Millivolts, true, SdCardAnalogValueUnit.Millivolts, 2.048)]
    [InlineData("2048", SdCardIntegerValueUnits.Millivolts, false, SdCardAnalogValueUnit.Millivolts, 2.048)]
    public async Task NoStatedUnit_TheNumberFormAndTheOptionDecide(
        string value,
        SdCardIntegerValueUnits? option,
        bool withOverride,
        SdCardAnalogValueUnit expectedUnit,
        double expectedVolts)
    {
        // The rule is the same with a header that states no unit, with no header, and in the
        // older one-line shape.
        string[][] files =
        [
            [HeaderWithoutUnits, Sample(1000, value)],
            [Sample(1000, value)],
            [$"{{\"ts\":1000,\"analog\":[{value}],\"digital\":\"00\"}}"]
        ];

        foreach (var file in files)
        {
            var sample = Assert.Single(await ParseAsync(Options(withOverride, option), file));

            Assert.Equal(expectedUnit, sample.SourceAnalogValueUnit);
            Assert.Equal(expectedVolts, sample.AnalogValues[0], 9);
        }
    }

    [Fact]
    public async Task NoStatedUnit_SampleMixesTheTwoForms_FailsAndQuotesABoundedPart()
    {
        // The object holds many good samples before the mixed one, so its text is long.
        var good = string.Concat(Enumerable.Range(0, 100).Select(i => $"\"ts\":{i},\n\"ai\":[\n{{\"ch\":0, \"val\":0.1000}}\n],\n"));
        var text = $"{{\n{good}\"ts\":1000,\n\"ai\":[\n{{\"ch\":0, \"val\":0.0012}},\n{{\"ch\":1, \"val\":245}}\n]\n}}";

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => ParseAsync(Options(true), HeaderWithoutUnits, text));

        Assert.Contains("no single unit", error.Message);
        Assert.InRange(error.Message.Length, 500, 1000);
    }

    // -------------------------------------------------------------------------
    // The CSV export names the unit of the values it writes
    // -------------------------------------------------------------------------

    [Theory]
    // The device calibrated these itself, so they are volts with or without a configuration.
    [InlineData("mV", "1221", false, null, "(V)", "1.221")]
    [InlineData("V", "1.2207", false, null, "(V)", "1.2207")]
    [InlineData("V", "1.2207", true, null, "(V)", "1.2207")]
    [InlineData(null, "1.2207", false, null, "(V)", "1.2207")]
    [InlineData(null, "1221", false, SdCardIntegerValueUnits.Millivolts, "(V)", "1.221")]
    // Raw codes that nothing converted.
    [InlineData("raw", "1221", false, null, "(unscaled)", "1221")]
    [InlineData(null, "1221", false, null, "(unscaled)", "1221")]
    public async Task Export_NamesTheUnitOfTheValuesItWrites(
        string? units,
        string value,
        bool withOverride,
        SdCardIntegerValueUnits? option,
        string expectedLabel,
        string expectedCell)
    {
        var lines = await ExportAsync(
            Options(withOverride, option),
            units == null ? HeaderWithoutUnits : Header(units),
            Sample(1000, value));

        Assert.Contains($":AI0 {expectedLabel},", lines[0]);
        Assert.Equal(expectedCell, lines[1].Split(',')[1]);
    }

    [Theory]
    [InlineData("mV", "raw")]
    [InlineData("raw", "mV")]
    public async Task Export_LogChangesUnitWithNoConfiguration_Fails(string first, string second)
    {
        string[] file = [Header(first), Sample(1000, "1221"), Header(second), Sample(2000, "1221")];

        await Assert.ThrowsAsync<InvalidDataException>(() => ExportAsync(Options(false), file));

        // With a configuration both parts come out in volts, so one column can hold them.
        var lines = await ExportAsync(Options(true), file);
        Assert.Contains(":AI0 (V),", lines[0]);
        Assert.Equal(3, lines.Length);
    }

    [Fact]
    public async Task Export_VoltsAndMillivoltsInOneLog_AreBothVolts()
    {
        var lines = await ExportAsync(
            Options(false), Header("mV"), Sample(1000, "1221"), Header("V"), Sample(2000, "1.2207"));

        Assert.Contains(":AI0 (V),", lines[0]);
        Assert.Equal(new[] { "1.221", "1.2207" }, lines.Skip(1).Select(line => line.Split(',')[1]));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string Header(string units) =>
        $"{{\"meta\":{{\"dev\":\"Nyquist 1\",\"sn\":\"0123456789ABCDEF\",\"tick_hz\":42000000,\"units\":\"{units}\"}}}}";

    /// <summary>One sample object as the firmware writes it, one channel entry on each line.</summary>
    private static string Sample(uint ts, params string[] values) =>
        $"{{\n\"ts\":{ts},\n\"ai\":[\n"
        + string.Join(",\n", values.Select((value, ch) => $"{{\"ch\":{ch}, \"val\":{value}}}"))
        + "\n]\n}";

    private static SdCardParseOptions Options(bool withOverride, SdCardIntegerValueUnits? integerValueUnits = null) =>
        new()
        {
            IntegerValueUnits = integerValueUnits,
            ConfigurationOverride = withOverride
                ? new SdCardDeviceConfiguration
                {
                    AnalogPortCount = 2,
                    DigitalPortCount = 0,
                    TimestampFrequencyHz = 42_000_000,
                    DeviceSerialNumber = null,
                    DevicePartNumber = "Nyquist 1",
                    FirmwareVersion = null,
                    CalibrationValues = [(2.0, 0.5), (2.0, 0.5)],
                    FullScaleCount = 4095,
                    PortRange = [10.0, 10.0],
                    InternalScaleM = [1.0, 1.0]
                }
                : null
        };

    private static async Task<string[]> ExportAsync(SdCardParseOptions options, params string[] text)
    {
        await using var stream = SdCardTestJsonFileBuilder.BuildRawJsonFile(text);
        var session = await SdCardLogFile.ParseAsync(stream, "log.json", options);
        await using var writer = new StringWriter();
        await new CsvExporter().ExportAsync(session.AsSampleSource(), writer, new CsvExportOptions());
        return writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    private static async Task<List<SdCardLogEntry>> ParseAsync(SdCardParseOptions options, params string[] text)
    {
        await using var stream = SdCardTestJsonFileBuilder.BuildRawJsonFile(text);
        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json", options);
        var samples = new List<SdCardLogEntry>();
        await foreach (var sample in session.Samples)
        {
            samples.Add(sample);
        }

        return samples;
    }
}
