using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Google.Protobuf;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Pins what an SD card log parse reports about each value besides the number itself: which
/// channel it is (#1088), which unit it holds (#1089, #1100 item 5), whether the entry carried a
/// digital port (#1088), which board's calibration may scale it (#1100 item 3), and how many
/// values an entry holds (#1100 item 4).
/// </summary>
/// <remarks>
/// Every configuration gives channel 0 and channel 5 different coefficients, so a value scaled
/// with the wrong channel comes out a visibly different number.
/// </remarks>
public sealed class SdCardLogChannelIdentityTests
{
    private const uint FullScaleCount = 1000u;
    private const string SerialDecimal = "9090539562006014104";
    private const string SerialHex = "7E2815916200E898";

    private static readonly (double Slope, double Offset)[] Calibration =
    [
        (1.5, 0.01), (2.0, 0.02), (2.5, 0.03), (3.0, 0.04),
        (3.5, 0.05), (4.0, 0.06), (4.5, 0.07), (5.0, 0.08)
    ];

    private static readonly double[] PortRange = [10.0, 11.0, 12.0, 13.0, 14.0, 15.0, 16.0, 17.0];

    private static readonly double[] InternalScale = [1.0, 1.25, 1.5, 1.75, 2.0, 2.25, 2.5, 2.75];

    private static SdCardDeviceConfiguration EightChannelConfig(string? serial = null) => new()
    {
        AnalogPortCount = 8,
        DigitalPortCount = 1,
        TimestampFrequencyHz = 1000u,
        DeviceSerialNumber = serial,
        DevicePartNumber = "Nyquist 1",
        FirmwareVersion = "3.9.1",
        CalibrationValues = Calibration,
        FullScaleCount = FullScaleCount,
        PortRange = PortRange,
        InternalScaleM = InternalScale
    };

    private static double VoltsFor(int channel, double raw) =>
        raw / FullScaleCount * PortRange[channel] * Calibration[channel].Slope * InternalScale[channel]
        + Calibration[channel].Offset;

    private static async Task<List<SdCardLogEntry>> ReadAllAsync(SdCardLogSession session)
    {
        var entries = new List<SdCardLogEntry>();
        await foreach (var entry in session.Samples)
        {
            entries.Add(entry);
        }

        return entries;
    }

    private static MemoryStream TextStream(params string[] lines) =>
        new(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));

    /// <summary>
    /// A firmware 3.9.1-shaped <c>.bin</c>: an <c>sd_metadata</c> message stating the board's
    /// channel count, then entries of raw codes for however many channels were enabled.
    /// </summary>
    private static MemoryStream BinLog(
        int[][] entries,
        byte[]? enabledMask = null,
        ulong serialNumber = 12345,
        bool withDigital = false)
    {
        var metadata = SdCardTestFileBuilder.CreateStatusMessage(
            analogPortNum: 16,
            digitalPortNum: 1,
            timestampFreq: 1000,
            serialNumber: serialNumber);
        if (enabledMask != null)
        {
            metadata.AnalogInPortEnabled = ByteString.CopyFrom(enabledMask);
        }

        var builder = new SdCardTestFileBuilder().AddMessage(metadata);
        for (var i = 0; i < entries.Length; i++)
        {
            builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: (uint)(1000 + i * 10),
                analogIntValues: entries[i],
                digitalData: withDigital ? new byte[] { 0x00 } : null));
        }

        return builder.Build();
    }

    // ---------------------------------------------------------------------
    // #1089 — a float entry is volts
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Bin_FloatEntry_IsReportedAsVoltsUnchanged()
    {
        using var stream = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(analogPortNum: 1, timestampFreq: 1000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogFloatValues: [2.0f]))
            .Build();

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig()
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal([2.0], entry.AnalogValues);
        Assert.Equal(SdCardAnalogValueUnit.Volts, entry.SourceAnalogValueUnit);
    }

    [Fact]
    public async Task Bin_IntegerEntry_IsScaledAndStaysRawAdcCodes()
    {
        using var stream = BinLog([[2048]]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig()
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal(VoltsFor(0, 2048), entry.AnalogValues[0], 9);
        Assert.Equal(SdCardAnalogValueUnit.RawAdcCodes, entry.SourceAnalogValueUnit);
    }

    // ---------------------------------------------------------------------
    // #1088 — channel numbers, and scaling by them
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Bin_AnalogChannelNumbersOption_ScalesWithThatChannelAndIsReported()
    {
        using var stream = BinLog([[400], [600]]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [5]
        });
        var entries = await ReadAllAsync(session);

        Assert.Equal([5], session.AnalogChannelNumbers);
        Assert.All(entries, entry => Assert.Equal([5], entry.AnalogChannelNumbers));
        Assert.Equal(VoltsFor(5, 400), entries[0].AnalogValues[0], 9);
        Assert.Equal(VoltsFor(5, 600), entries[1].AnalogValues[0], 9);
        Assert.NotEqual(VoltsFor(0, 400), entries[0].AnalogValues[0], 9);
    }

    [Fact]
    public async Task Bin_ShortChannelList_EntryReportsTheChannelEveryValueWasScaledWith()
    {
        // Two values, one channel named: the second value falls back to its position (AI1) for
        // scaling, and the entry must report that too, one number per value.
        using var stream = BinLog([[400, 500]]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [5]
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal([5, 1], entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(5, 400), entry.AnalogValues[0], 9);
        Assert.Equal(VoltsFor(1, 500), entry.AnalogValues[1], 9);
    }

    [Fact]
    public async Task Bin_LongChannelList_DoesNotGuessWhichChannelTheValueIs()
    {
        // Two channels named, one value held, and nothing that says which channel it is: reading
        // it as AI5 because AI5 comes first is how readings got onto the wrong channel (#1255).
        using var stream = BinLog([[400]], withDigital: true);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [5, 7]
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Empty(entry.AnalogValues);
        Assert.Equal([], entry.AnalogChannelNumbers);
        Assert.True(entry.HasDigitalData);
    }

    [Fact]
    public async Task Csv_ShortChannelList_EntryReportsTheChannelEveryValueWasScaledWith()
    {
        using var stream = TextStream("1000,400,1000,500");

        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [5]
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal([5, 1], entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(5, 400), entry.AnalogValues[0], 9);
        Assert.Equal(VoltsFor(1, 500), entry.AnalogValues[1], 9);
    }

    [Fact]
    public async Task Json_ShortChannelList_EntryReportsTheChannelEveryValueWasScaledWith()
    {
        using var stream = TextStream("{\"ts\":1000,\"analog\":[400,500]}");

        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [5]
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal([5, 1], entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(5, 400), entry.AnalogValues[0], 9);
        Assert.Equal(VoltsFor(1, 500), entry.AnalogValues[1], 9);
    }

    [Fact]
    public async Task Bin_NoChannelNumbers_FallsBackToPositionAndReportsNone()
    {
        using var stream = BinLog([[400, 500]]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig()
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Null(session.AnalogChannelNumbers);
        Assert.Null(entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(0, 400), entry.AnalogValues[0], 9);
        Assert.Equal(VoltsFor(1, 500), entry.AnalogValues[1], 9);
    }

    [Fact]
    public async Task Bin_EnabledMaskInTheFile_WinsOverTheOption()
    {
        // Bits 2 and 5: AI2 and AI5. The option says AI0 and AI1, and loses.
        using var stream = BinLog([[400, 600]], enabledMask: [0b0010_0100]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [0, 1]
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal([2, 5], session.AnalogChannelNumbers);
        Assert.Equal([2, 5], entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(2, 400), entry.AnalogValues[0], 9);
        Assert.Equal(VoltsFor(5, 600), entry.AnalogValues[1], 9);
    }

    [Fact]
    public async Task Bin_EnabledMaskInASecondByte_NamesChannelsAboveSeven()
    {
        // Byte 1, bit 1: AI9.
        using var stream = BinLog([[400]], enabledMask: [0x00, 0b0000_0010]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin");

        Assert.Equal([9], session.AnalogChannelNumbers);
    }

    [Fact]
    public async Task Bin_EmptyEnabledMask_NamesNothingAndTheOptionApplies()
    {
        using var stream = BinLog([[400]], enabledMask: [0x00]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            AnalogChannelNumbers = [5]
        });

        Assert.Equal([5], session.AnalogChannelNumbers);
    }

    [Fact]
    public async Task Csv_ColumnHeader_NamesTheChannelsAndWinsOverTheOption()
    {
        using var stream = TextStream(
            "# Device: Nyquist 1",
            "# Timestamp Tick Rate: 1000 Hz",
            "ain5_ts,ain5_val,ain7_ts,ain7_val",
            "1000,400,1000,600");

        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [0, 1]
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal([5, 7], session.AnalogChannelNumbers);
        Assert.Equal([5, 7], entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(5, 400), entry.AnalogValues[0], 9);
        Assert.Equal(VoltsFor(7, 600), entry.AnalogValues[1], 9);
    }

    [Fact]
    public async Task Csv_NoColumnHeader_TakesTheOption()
    {
        using var stream = TextStream("1000,400");

        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [5]
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal([5], session.AnalogChannelNumbers);
        Assert.Equal([5], entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(5, 400), entry.AnalogValues[0], 9);
    }

    [Fact]
    public async Task Json_ChField_NamesTheChannelScalesWithItAndWinsOverTheOption()
    {
        using var stream = TextStream(
            "{\"meta\":{\"dev\":\"Nyquist 1\",\"tick_hz\":1000}}",
            "{",
            "\"ts\":1000,",
            "\"ai\":[{\"ch\":5,\"val\":400}]",
            "}");

        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [0]
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal([5], session.AnalogChannelNumbers);
        Assert.Equal([5], entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(5, 400), entry.AnalogValues[0], 9);
    }

    [Fact]
    public async Task Json_ReadingsNamingDifferentChannels_EachEntryCarriesItsOwn()
    {
        // Each JSON reading names its channels, so two readings of one log can name different
        // ones. The session can state only one list; each entry must carry its own, or an
        // importer labels the AI7 value as AI5.
        using var stream = TextStream(
            "{\"meta\":{\"dev\":\"Nyquist 1\",\"tick_hz\":1000}}",
            "{\"ts\":1000,\"ai\":[{\"ch\":5,\"val\":400}]}",
            "{\"ts\":2000,\"ai\":[{\"ch\":7,\"val\":600}]}");

        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig()
        });
        var entries = await ReadAllAsync(session);

        Assert.Equal(2, entries.Count);
        Assert.Equal([5], entries[0].AnalogChannelNumbers);
        Assert.Equal(VoltsFor(5, 400), entries[0].AnalogValues[0], 9);
        Assert.Equal([7], entries[1].AnalogChannelNumbers);
        Assert.Equal(VoltsFor(7, 600), entries[1].AnalogValues[0], 9);
    }

    [Fact]
    public async Task Json_LegacyAnalogArray_NamesNoChannelsSoTheOptionApplies()
    {
        using var stream = TextStream("{\"ts\":1000,\"analog\":[400]}");

        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(),
            AnalogChannelNumbers = [5]
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal([5], session.AnalogChannelNumbers);
        Assert.Equal([5], entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(5, 400), entry.AnalogValues[0], 9);
    }

    [Fact]
    public async Task Json_EntryWithoutCh_NamesNoChannels()
    {
        using var stream = TextStream("{\"ts\":1000,\"ai\":[{\"ch\":5,\"val\":400},{\"val\":600}]}");

        var session = await new SdCardJsonFileParser().ParseAsync(stream, "log.json", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig()
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        // A partial list could pair a value with the wrong channel, so none is taken.
        Assert.Null(session.AnalogChannelNumbers);
        Assert.Null(entry.AnalogChannelNumbers);
        Assert.Equal(VoltsFor(0, 400), entry.AnalogValues[0], 9);
    }

    // ---------------------------------------------------------------------
    // #1088 — whether an entry carried a digital port
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Bin_NoDigitalDataField_HasNoDigitalData()
    {
        using var stream = BinLog([[400]]);

        var entry = Assert.Single(await ReadAllAsync(await new SdCardFileParser().ParseAsync(stream, "log.bin")));

        Assert.False(entry.HasDigitalData);
        Assert.Equal(0u, entry.DigitalData);
    }

    [Fact]
    public async Task Bin_DigitalDataAllLow_HasDigitalData()
    {
        using var stream = BinLog([[400]], withDigital: true);

        var entry = Assert.Single(await ReadAllAsync(await new SdCardFileParser().ParseAsync(stream, "log.bin")));

        Assert.True(entry.HasDigitalData);
        Assert.Equal(0u, entry.DigitalData);
    }

    [Fact]
    public async Task Csv_DioPair_HasDigitalDataAndWithoutOneHasNone()
    {
        using var withDio = TextStream("ain0_ts,ain0_val,dio_ts,dio_val", "1000,400,1000,0");
        using var withoutDio = TextStream("ain0_ts,ain0_val", "1000,400");

        var parser = new SdCardCsvFileParser();
        var lowLines = Assert.Single(await ReadAllAsync(await parser.ParseAsync(withDio, "a.csv")));
        var noPort = Assert.Single(await ReadAllAsync(await parser.ParseAsync(withoutDio, "b.csv")));

        Assert.True(lowLines.HasDigitalData);
        Assert.Equal(0u, lowLines.DigitalData);
        Assert.False(noPort.HasDigitalData);
    }

    [Fact]
    public async Task Json_DigitalState_IsReportedOnlyOnceTheLogHasStatedOne()
    {
        using var stream = TextStream(
            "{",
            "\"ts\":1000,",
            "\"ai\":[{\"ch\":0,\"val\":400}]",
            "}",
            "{",
            "\"ts\":1010,",
            "\"ai\":[{\"ch\":0,\"val\":400}],",
            "\"di\":[{\"ts\":0,\"mask\":1,\"val\":0}]",
            "}",
            "{",
            "\"ts\":1020,",
            "\"ai\":[{\"ch\":0,\"val\":400}]",
            "}");

        var entries = await ReadAllAsync(await new SdCardJsonFileParser().ParseAsync(stream, "log.json"));

        Assert.Equal(3, entries.Count);
        Assert.False(entries[0].HasDigitalData);
        Assert.True(entries[1].HasDigitalData);
        Assert.Equal(0u, entries[1].DigitalData);

        // A digital line holds its level until the next report, so the state carries forward.
        Assert.True(entries[2].HasDigitalData);
    }

    // ---------------------------------------------------------------------
    // #1100 item 3 — an override from another board is refused
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Bin_OverrideFromAnotherBoard_Throws()
    {
        using var stream = BinLog([[400]], serialNumber: 12345);

        var ex = await Assert.ThrowsAsync<SdCardConfigurationMismatchException>(() =>
            new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
            {
                ConfigurationOverride = EightChannelConfig(serial: "67890")
            }));

        Assert.Equal("12345", ex.FileSerialNumber);
        Assert.Equal("67890", ex.OverrideSerialNumber);
        Assert.Equal("options", ex.ParamName);
    }

    [Fact]
    public async Task Csv_OverrideFromAnotherBoard_Throws()
    {
        using var stream = TextStream($"# Serial Number: {SerialHex}", "ain0_ts,ain0_val", "1000,400");

        var ex = await Assert.ThrowsAsync<SdCardConfigurationMismatchException>(() =>
            new SdCardCsvFileParser().ParseAsync(stream, "log.csv", new SdCardParseOptions
            {
                ConfigurationOverride = EightChannelConfig(serial: "67890")
            }));

        Assert.Equal(SerialDecimal, ex.FileSerialNumber);
    }

    [Fact]
    public async Task Json_OverrideFromAnotherBoard_Throws()
    {
        using var stream = TextStream(
            $"{{\"meta\":{{\"dev\":\"Nyquist 1\",\"sn\":\"{SerialHex}\",\"tick_hz\":1000}}}}",
            "{\"ts\":1000,\"ai\":[{\"ch\":0,\"val\":400}]}");

        await Assert.ThrowsAsync<SdCardConfigurationMismatchException>(() =>
            new SdCardJsonFileParser().ParseAsync(stream, "log.json", new SdCardParseOptions
            {
                ConfigurationOverride = EightChannelConfig(serial: "67890")
            }));
    }

    [Fact]
    public async Task Bin_OverrideWhoseSerialIsTheLogSerialReadAsHex_Throws()
    {
        // 1000000000000000 is a decimal serial that is also valid 16-digit hex, and read as hex
        // it is 1152921504606846976 — another board. Both sides are canonical decimal, so the
        // check must not reinterpret either.
        using var stream = BinLog([[400]], serialNumber: 1000000000000000UL);

        var ex = await Assert.ThrowsAsync<SdCardConfigurationMismatchException>(() =>
            new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
            {
                ConfigurationOverride = EightChannelConfig(serial: "1152921504606846976")
            }));

        Assert.Equal("1000000000000000", ex.FileSerialNumber);
        Assert.Equal("1152921504606846976", ex.OverrideSerialNumber);
    }

    [Fact]
    public async Task Csv_OverrideStatingTheSerialInHex_Throws()
    {
        // The override is documented as decimal, as a connected device reports it. Hex in the
        // override would have to be reinterpreted to match, and a decimal serial can be valid hex.
        using var stream = TextStream($"# Serial Number: {SerialHex}", "ain0_ts,ain0_val", "1000,400");

        await Assert.ThrowsAsync<SdCardConfigurationMismatchException>(() =>
            new SdCardCsvFileParser().ParseAsync(stream, "log.csv", new SdCardParseOptions
            {
                ConfigurationOverride = EightChannelConfig(serial: SerialHex)
            }));
    }

    [Theory]
    [InlineData(SerialDecimal)]          // the form the record documents
    [InlineData("09090539562006014104")] // a leading zero names the same board
    [InlineData(null)]                   // an override that states no serial cannot mismatch
    [InlineData("  ")]                   // nor can a blank one
    public async Task Csv_OverrideFromTheSameBoard_IsAccepted(string? overrideSerial)
    {
        using var stream = TextStream($"# Serial Number: {SerialHex}", "ain5_ts,ain5_val", "1000,400");

        var session = await new SdCardCsvFileParser().ParseAsync(stream, "log.csv", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(serial: overrideSerial)
        });
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.Equal(VoltsFor(5, 400), entry.AnalogValues[0], 9);
    }

    [Fact]
    public async Task Bin_LogThatStatesNoSerial_AcceptsAnyOverride()
    {
        using var stream = BinLog([[400]], serialNumber: 0);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig(serial: "67890")
        });

        Assert.Single(await ReadAllAsync(session));
    }

    // ---------------------------------------------------------------------
    // #1100 item 4 — the width of the data is measured even when the header states a count
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Bin_MetadataStatesTheBoardsChannelCount_WidthIsStillMeasured()
    {
        // The metadata says 16 (the board), the entries hold 1 (the enabled channel).
        using var stream = BinLog([[400], [500]]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin");

        Assert.Equal(16, session.DeviceConfig!.AnalogPortCount);
        Assert.Equal(1, session.ObservedAnalogValueCount);
    }

    // ---------------------------------------------------------------------
    // #1100 item 5 — whether raw codes were scaled
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Bin_RawCodesWithoutCalibration_ReportsTheyWereNotScaled()
    {
        using var stream = BinLog([[2]]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin");
        var entry = Assert.Single(await ReadAllAsync(session));

        Assert.False(session.RawAdcCodesScaled);
        Assert.Equal(SdCardAnalogValueUnit.RawAdcCodes, entry.SourceAnalogValueUnit);
        Assert.Equal(2.0, entry.AnalogValues[0]);
    }

    [Fact]
    public async Task Bin_RawCodesWithCalibration_ReportsTheyWereScaled()
    {
        using var stream = BinLog([[2]]);

        var session = await new SdCardFileParser().ParseAsync(stream, "log.bin", new SdCardParseOptions
        {
            ConfigurationOverride = EightChannelConfig()
        });

        Assert.True(session.RawAdcCodesScaled);
    }

    [Fact]
    public async Task TextLogs_ReportWhetherRawCodesWereScaled()
    {
        var csv = new SdCardCsvFileParser();
        var json = new SdCardJsonFileParser();

        using var csvBare = TextStream("ain0_ts,ain0_val", "1000,2");
        using var csvScaled = TextStream("ain0_ts,ain0_val", "1000,2");
        using var jsonBare = TextStream("{\"ts\":1000,\"ai\":[{\"ch\":0,\"val\":2}]}");
        using var jsonScaled = TextStream("{\"ts\":1000,\"ai\":[{\"ch\":0,\"val\":2}]}");
        var withConfig = new SdCardParseOptions { ConfigurationOverride = EightChannelConfig() };

        Assert.False((await csv.ParseAsync(csvBare, "a.csv")).RawAdcCodesScaled);
        Assert.True((await csv.ParseAsync(csvScaled, "b.csv", withConfig)).RawAdcCodesScaled);
        Assert.False((await json.ParseAsync(jsonBare, "a.json")).RawAdcCodesScaled);
        Assert.True((await json.ParseAsync(jsonScaled, "b.json", withConfig)).RawAdcCodesScaled);
    }
}
