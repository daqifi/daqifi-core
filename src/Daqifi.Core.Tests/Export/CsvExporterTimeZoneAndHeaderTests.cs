using System.Globalization;
using Daqifi.Core.Channel;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;

namespace Daqifi.Core.Tests.Export;

/// <summary>
/// Issue #1103: an absolute time is written with its UTC offset, and a client can set the header
/// text and reuse Core's escaping. Every zone here is built in the test, so no case depends on the
/// time zone of the machine that runs it, except the ones that are about that default.
/// </summary>
public class CsvExporterTimeZoneAndHeaderTests
{
    private static readonly ChannelDescriptor Ai0 = new("Nq1", "SN1", "AI0", ChannelType.Analog);
    private static readonly ChannelDescriptor Ai5 = new("Nq1", "SN1", "AI5", ChannelType.Analog);
    private static readonly ChannelDescriptor Dio = new("Nq1", "SN1", "DIO", ChannelType.Digital);

    /// <summary>UTC-07:00 with no daylight-saving time.</summary>
    private static readonly TimeZoneInfo Minus7 = TimeZoneInfo.CreateCustomTimeZone(
        "Test-07", TimeSpan.FromHours(-7), "Test-07", "Test-07");

    /// <summary>UTC+09:00 with no daylight-saving time.</summary>
    private static readonly TimeZoneInfo Plus9 = TimeZoneInfo.CreateCustomTimeZone(
        "Test+09", TimeSpan.FromHours(9), "Test+09", "Test+09");

    /// <summary>
    /// UTC-07:00, and UTC-06:00 from the second Sunday of March to the first Sunday of November.
    /// </summary>
    private static readonly TimeZoneInfo Mountain = TimeZoneInfo.CreateCustomTimeZone(
        "Test Mountain",
        TimeSpan.FromHours(-7),
        "Test Mountain",
        "Test Mountain Standard",
        "Test Mountain Daylight",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                DateTime.MinValue.Date,
                DateTime.MaxValue.Date,
                TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday)),
        ]);

    private static readonly DateTime Clock = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Unspecified);

    // ── Time zone ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_UnspecifiedTicks_AreWallClockTimeInTheZone_WithItsOffset()
    {
        var lines = await ExportAsync(Row(Clock, DateTimeKind.Unspecified), new CsvExportOptions { TimeZone = Minus7 });

        Assert.Equal("2026-12-07T10:00:00.0000000-07:00,1", lines[1]);
    }

    [Fact]
    public async Task Export_UtcTicks_AreConvertedToTheZone()
    {
        var utc = new DateTime(2026, 12, 7, 17, 0, 0, DateTimeKind.Utc);

        var lines = await ExportAsync(Row(utc, DateTimeKind.Utc), new CsvExportOptions { TimeZone = Minus7 });

        Assert.Equal("2026-12-07T10:00:00.0000000-07:00,1", lines[1]);
    }

    [Fact]
    public async Task Export_LocalTicks_AreConvertedToTheZone()
    {
        var instant = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var local = instant.LocalDateTime;

        // Write in a zone other than the host's, so treating the ticks as wall-clock time would show.
        var (zone, expected) = TimeZoneInfo.Local.GetUtcOffset(instant) == TimeSpan.FromHours(-7)
            ? (Plus9, "2026-12-08T02:00:00.0000000+09:00,1")
            : (Minus7, "2026-12-07T10:00:00.0000000-07:00,1");

        var lines = await ExportAsync(Row(local, DateTimeKind.Local), new CsvExportOptions { TimeZone = zone });

        Assert.Equal(expected, lines[1]);
    }

    [Fact]
    public async Task Export_DefaultZone_IsLocal_AndTheCellStatesTheLocalOffset()
    {
        var instant = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var local = instant.LocalDateTime;

        var lines = await ExportAsync(Row(local, DateTimeKind.Local), new CsvExportOptions());

        var cell = lines[1].Split(',')[0];
        Assert.Equal(instant.ToLocalTime().ToString("O", CultureInfo.InvariantCulture), cell);
        Assert.Equal(instant, DateTimeOffset.Parse(cell, CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Export_DaylightSavingTime_EachCellHasTheOffsetInForceAtThatTime()
    {
        // Read without an offset, the two cells look one hour closer together than they are to a
        // reader who assumes one fixed offset for the whole file.
        var winter = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var summer = new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc);
        var source = new InMemorySampleSource(
            [Ai0],
            [
                new SampleRow(winter.Ticks, Ai0.Key, 1) { TimestampKind = DateTimeKind.Utc },
                new SampleRow(summer.Ticks, Ai0.Key, 2) { TimestampKind = DateTimeKind.Utc },
            ]);

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeZone = Mountain });

        Assert.Equal("2026-01-15T05:00:00.0000000-07:00,1", lines[1]);
        Assert.Equal("2026-07-15T06:00:00.0000000-06:00,2", lines[2]);
    }

    [Fact]
    public async Task Export_Averaged_UsesTheKindOfTheLastSampleInTheWindow()
    {
        var utc = new DateTime(2026, 12, 7, 17, 0, 0, DateTimeKind.Utc);
        var source = new InMemorySampleSource(
            [Ai0],
            [
                new SampleRow(utc.Ticks, Ai0.Key, 1) { TimestampKind = DateTimeKind.Utc },
                new SampleRow(utc.Ticks + TimeSpan.TicksPerSecond, Ai0.Key, 3) { TimestampKind = DateTimeKind.Utc },
            ]);

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeZone = Minus7, AverageWindow = 2 });

        Assert.Equal("2026-12-07T10:00:01.0000000-07:00,2", lines[1]);
    }

    [Fact]
    public async Task Export_RelativeTime_IsUnaffectedByTheZone()
    {
        var source = new InMemorySampleSource(
            [Ai0],
            [
                new SampleRow(Clock.Ticks, Ai0.Key, 1) { TimestampKind = DateTimeKind.Utc },
                new SampleRow(Clock.Ticks + TimeSpan.TicksPerSecond, Ai0.Key, 2) { TimestampKind = DateTimeKind.Utc },
            ]);

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeZone = Minus7, UseRelativeTime = true });

        Assert.Equal("0.0000000,1", lines[1]);
        Assert.Equal("1.0000000,2", lines[2]);
    }

    [Fact]
    public async Task Export_TimeTheOffsetWouldCarryBelowMinValue_IsWrittenWithoutAnOffset()
    {
        // 0001-01-01T00:00 at UTC+09:00 is nine hours before the first instant DateTimeOffset holds.
        var source = new InMemorySampleSource([Ai0], [new SampleRow(0, Ai0.Key, 1)]);

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeZone = Plus9 });

        Assert.Equal("0001-01-01T00:00:00.0000000,1", lines[1]);
    }

    [Fact]
    public async Task Export_TimeTheOffsetWouldCarryAboveMaxValue_IsWrittenWithoutAnOffset()
    {
        var source = new InMemorySampleSource([Ai0], [new SampleRow(DateTime.MaxValue.Ticks, Ai0.Key, 1)]);

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeZone = Minus7 });

        Assert.Equal("9999-12-31T23:59:59.9999999,1", lines[1]);
    }

    [Fact]
    public async Task Export_LiveSessionAndSdSessionOfTheSameInstant_WriteTheSameTime()
    {
        // A live sample is stamped with host local time; an SD session with no date in its file
        // name is anchored to UTC. Before #1103 the two files gave the same instant two different
        // clock readings with nothing to tell them apart.
        var instant = new DateTime(2026, 12, 7, 17, 0, 0, DateTimeKind.Utc);
        var channel = new AnalogChannel(0) { Name = "AI0" };

        var live = new LiveStreamSampleSource(
            Stream(new LiveSample(channel, new DataSample { Timestamp = instant.ToLocalTime(), Value = 1 })),
            [channel], "Nq1", "SN1");
        var sd = new SdCardLogSampleSource(
            Stream(new SdCardLogEntry { Timestamp = instant, AnalogValues = [1.0], DigitalData = 0, AnalogTimestamps = null }),
            analogChannelCount: 1, "Nq1", "SN1");

        // Write in a zone other than the host's, so a source that dropped its kind would show.
        var (zone, expected) = TimeZoneInfo.Local.GetUtcOffset(instant) == TimeSpan.FromHours(-7)
            ? (Plus9, "2026-12-08T02:00:00.0000000+09:00")
            : (Minus7, "2026-12-07T10:00:00.0000000-07:00");

        var liveLines = await ExportLinesAsync(live, new CsvExportOptions { TimeZone = zone });
        var sdLines = await ExportLinesAsync(sd, new CsvExportOptions { TimeZone = zone });

        Assert.StartsWith(expected + ",", liveLines[1]);
        Assert.StartsWith(expected + ",", sdLines[1]);
    }

    [Fact]
    public async Task LiveStreamSampleSource_HandsOverALocalTimestampAsUtc_AndKeepsAUtcOne()
    {
        var local = DateTime.SpecifyKind(Clock, DateTimeKind.Local);
        var utc = DateTime.SpecifyKind(Clock.AddSeconds(1), DateTimeKind.Utc);
        var channel = new AnalogChannel(0) { Name = "AI0" };
        var source = new LiveStreamSampleSource(
            Stream(
                new LiveSample(channel, new DataSample { Timestamp = local }),
                new LiveSample(channel, new DataSample { Timestamp = utc })),
            [channel], "Nq1", "SN1");

        var rows = await ToListAsync(source.StreamSamplesAsync());

        Assert.Equal([DateTimeKind.Utc, DateTimeKind.Utc], rows.Select(r => r.TimestampKind));
        Assert.Equal([local.ToUniversalTime().Ticks, utc.Ticks], rows.Select(r => r.TimestampTicks));
    }

    // 2026-11-01 07:30Z and 08:30Z are both 01:30 on a US Mountain clock: the hour that repeats
    // when daylight-saving time ends. On a host in such a zone (the bench Mac is), a local
    // DateTime remembers which 01:30 it is, but its ticks do not, so a source that hands over
    // local ticks moves the first one an hour late. On a host without DST these pass trivially.
    public static TheoryData<int> FallBackMinutesPastMidnightUtc => new() { 7 * 60 + 30, 8 * 60 + 30 };

    [Theory]
    [MemberData(nameof(FallBackMinutesPastMidnightUtc))]
    public async Task LiveStreamSampleSource_LocalTimeInTheRepeatedHour_KeepsItsInstant(int minutesUtc)
    {
        var instant = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(minutesUtc);
        var channel = new AnalogChannel(0) { Name = "AI0" };
        var source = new LiveStreamSampleSource(
            Stream(new LiveSample(channel, new DataSample { Timestamp = instant.ToLocalTime(), Value = 1 })),
            [channel], "Nq1", "SN1");

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeZone = TimeZoneInfo.Utc });

        Assert.StartsWith(instant.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "+00:00,", lines[1]);
    }

    [Theory]
    [MemberData(nameof(FallBackMinutesPastMidnightUtc))]
    public async Task SdCardLogSampleSource_LocalTimeInTheRepeatedHour_KeepsItsInstant(int minutesUtc)
    {
        var instant = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(minutesUtc);
        var source = new SdCardLogSampleSource(
            Stream(new SdCardLogEntry { Timestamp = instant.ToLocalTime(), AnalogValues = [1.0], DigitalData = 0, AnalogTimestamps = null }),
            analogChannelCount: 1, "Nq1", "SN1");

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeZone = TimeZoneInfo.Utc });

        Assert.StartsWith(instant.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "+00:00,", lines[1]);
    }

    // A recording is one start time plus the elapsed device time, so its clock readings do not
    // follow a daylight-saving change: after it, they are still at the offset of the start. The
    // clocks go back at 2026-11-01 02:00 and forward at 2026-03-08 02:00.
    public static TheoryData<DateTime, int, string> RecordingsAcrossAChange => new()
    {
        { new DateTime(2026, 10, 31, 22, 0, 0), -6, "2026-11-01T02:30:00.0000000-06:00" },
        { new DateTime(2026, 3, 7, 22, 0, 0), -7, "2026-03-08T02:30:00.0000000-07:00" },
    };

    [Theory]
    [MemberData(nameof(RecordingsAcrossAChange))]
    public async Task Export_UnspecifiedTicksAcrossADaylightSavingChange_KeepTheOffsetOfTheFirstRow(
        DateTime start, int startOffsetHours, string fourAndAHalfHoursIn)
    {
        var source = new SdCardLogSampleSource(
            Stream(HalfHours.Select(h => new SdCardLogEntry
            {
                Timestamp = start.AddHours(h), AnalogValues = [h], DigitalData = 0, AnalogTimestamps = null
            }).ToArray()),
            analogChannelCount: 1, "Nq1", "SN1");

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeZone = Mountain });

        AssertInstants(start, startOffsetHours, lines);
        Assert.StartsWith(fourAndAHalfHoursIn + ",", lines[1 + 9]);
    }

    [Fact]
    public async Task Export_AveragedAcrossADaylightSavingChange_KeepsTheOffsetOfTheFirstRow()
    {
        var start = new DateTime(2026, 10, 31, 22, 0, 0);
        var source = new SdCardLogSampleSource(
            Stream(
                new SdCardLogEntry { Timestamp = start, AnalogValues = [1.0], DigitalData = 0, AnalogTimestamps = null },
                new SdCardLogEntry { Timestamp = start.AddHours(5), AnalogValues = [3.0], DigitalData = 0, AnalogTimestamps = null }),
            analogChannelCount: 1, "Nq1", "SN1");

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeZone = Mountain, AverageWindow = 2 });

        Assert.StartsWith("2026-11-01T03:00:00.0000000-06:00,2", lines[1]);
    }

    [Theory]
    [MemberData(nameof(RecordingsAcrossAChange))]
    public async Task LiveStreamSampleSource_AcrossADaylightSavingChange_KeepsTheOffsetOfTheFirstSample(
        DateTime start, int startOffsetHours, string _)
    {
        var channel = new AnalogChannel(0) { Name = "AI0" };
        var anchor = DateTime.SpecifyKind(start, DateTimeKind.Local);
        LiveStreamSampleSource Source() => new(
            Stream(HalfHours.Select(h => new LiveSample(channel, new DataSample(anchor.AddHours(h), h))).ToArray()),
            [channel], "Nq1", "SN1")
        {
            LocalToUtc = MountainToUtc
        };

        var absolute = await ExportLinesAsync(Source(), new CsvExportOptions { TimeZone = Mountain });
        var relative = await ExportLinesAsync(Source(), new CsvExportOptions { UseRelativeTime = true });

        AssertInstants(start, startOffsetHours, absolute);
        Assert.Equal(
            HalfHours.Select(h => h * 3600),
            relative.Skip(1).Select(l => double.Parse(l.Split(',')[0], CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task LiveStreamSampleSource_OfTwoSessionsAtTheSameLocalTimeInTheHourThatRepeats_WritesTwoInstants()
    {
        // Two such times compare equal. Only the conversion of the host can still tell them apart, so
        // this one answers for the first occurrence and then for the second.
        var channel = new AnalogChannel(0) { Name = "AI0" };
        var start = new DateTime(2026, 11, 1, 1, 30, 0, DateTimeKind.Local);
        var offsets = new Queue<int>([6, 7]);
        var source = new LiveStreamSampleSource(
            Stream(
                new LiveSample(channel, new DataSample(start, 1) { SessionStart = start }),
                new LiveSample(channel, new DataSample(start, 2) { SessionStart = start })),
            [channel], "Nq1", "SN1")
        {
            LocalToUtc = local => local.AddHours(offsets.Dequeue())
        };

        var rows = await ToListAsync(source.StreamSamplesAsync());

        Assert.Equal([start.AddHours(6).Ticks, start.AddHours(7).Ticks], rows.Select(row => row.TimestampTicks));
    }

    [Fact]
    public async Task SdCardLogSampleSource_LocalStartAcrossADaylightSavingChange_KeepsTheOffsetOfTheFirstEntry()
    {
        var start = new DateTime(2026, 10, 31, 22, 0, 0, DateTimeKind.Local);
        var source = new SdCardLogSampleSource(
            Stream(HalfHours.Select(h => new SdCardLogEntry
            {
                Timestamp = start.AddHours(h), AnalogValues = [h], DigitalData = 0, AnalogTimestamps = null
            }).ToArray()),
            analogChannelCount: 1, "Nq1", "SN1")
        {
            LocalToUtc = MountainToUtc
        };

        AssertInstants(start, -6, await ExportLinesAsync(source, new CsvExportOptions { TimeZone = Mountain }));
    }

    /// <summary>Hours since the start of a recording: 0, 0.5, 1 … 8.</summary>
    private static readonly double[] HalfHours = Enumerable.Range(0, 17).Select(i => i / 2.0).ToArray();

    private static DateTime MountainToUtc(DateTime local) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Mountain);

    /// <summary>
    /// The exported rows name the instants <see cref="HalfHours"/> after <paramref name="start"/>.
    /// </summary>
    private static void AssertInstants(DateTime start, int startOffsetHours, string[] lines)
    {
        var first = new DateTimeOffset(
            DateTime.SpecifyKind(start, DateTimeKind.Unspecified), TimeSpan.FromHours(startOffsetHours));

        Assert.Equal(
            HalfHours.Select(h => first.AddHours(h).UtcDateTime),
            lines.Skip(1).Select(l => DateTimeOffset.Parse(l.Split(',')[0], CultureInfo.InvariantCulture).UtcDateTime));
    }

    [Fact]
    public async Task SdCardLogSampleSource_CarriesTheKindOfTheEntryTimestamp_OnEveryColumn()
    {
        var source = new SdCardLogSampleSource(
            Stream(
                new SdCardLogEntry { Timestamp = DateTime.SpecifyKind(Clock, DateTimeKind.Utc), AnalogValues = [1.0], DigitalData = 0, HasDigitalData = true, AnalogTimestamps = null },
                new SdCardLogEntry { Timestamp = Clock.AddSeconds(1), AnalogValues = [2.0], DigitalData = 0, HasDigitalData = true, AnalogTimestamps = null }),
            analogChannelCount: 1, "Nq1", "SN1");

        var rows = await ToListAsync(source.StreamSamplesAsync());

        Assert.Equal(
            [DateTimeKind.Utc, DateTimeKind.Utc, DateTimeKind.Unspecified, DateTimeKind.Unspecified],
            rows.Select(r => r.TimestampKind));
    }

    // ── Header text ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_ColumnHeader_ReplacesTheKey_AndIsTheOnlyHeaderRow()
    {
        var source = Source([Ai0, Ai5], unit: "V");

        var lines = await ExportLinesAsync(source, new CsvExportOptions
        {
            TimeZone = Minus7,
            ColumnHeader = (channel, unit) => channel.ChannelName == "AI5"
                ? $"Light sensor [{channel.ChannelName}] ({unit})"
                : $"{channel.ChannelName} ({unit})",
        });

        Assert.Equal("Time,AI0 (V),Light sensor [AI5] (V)", lines[0]);
        Assert.Equal("2026-12-07T10:00:00.0000000-07:00,1,2", lines[1]);
        Assert.Equal(2, lines.Length);
    }

    [Fact]
    public async Task Export_ColumnHeader_IsGivenTheUnitForAnAnalogColumnOnly()
    {
        var calls = new List<(string Channel, string? Unit)>();
        var source = Source([Ai0, Dio], unit: "V");

        await ExportLinesAsync(source, new CsvExportOptions
        {
            ColumnHeader = (channel, unit) =>
            {
                calls.Add((channel.ChannelName, unit));
                return channel.ChannelName;
            },
        });

        Assert.Equal([("AI0", "V"), ("DIO", (string?)null)], calls);
    }

    [Fact]
    public async Task Export_ColumnHeader_IsGivenNoUnitWhenTheSourceStatesNone()
    {
        string? seen = "not called";
        var source = Source([Ai0], unit: null);

        await ExportLinesAsync(source, new CsvExportOptions { ColumnHeader = (_, unit) => { seen = unit; return "x"; } });

        Assert.Null(seen);
    }

    [Fact]
    public async Task Export_ColumnHeaderReturningNull_WritesTheDefaultHeaderForThatColumn()
    {
        var source = Source([Ai0, Ai5], unit: "V");

        var lines = await ExportLinesAsync(source, new CsvExportOptions
        {
            ColumnHeader = (channel, _) => channel.ChannelName == "AI5" ? "Light" : null,
        });

        Assert.Equal("Time,Nq1:SN1:AI0 (V),Light", lines[0]);
    }

    [Fact]
    public async Task Export_ColumnHeaderText_IsEscaped()
    {
        var source = Source([Ai0, Ai5], unit: null);

        var lines = await ExportLinesAsync(source, new CsvExportOptions
        {
            ColumnHeader = (channel, _) => channel.ChannelName == "AI0" ? "Volts, \"raw\"" : "=SUM(A1)",
        });

        Assert.Equal("Time,\"Volts, \"\"raw\"\"\",'=SUM(A1)", lines[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_TimeHeader_ReplacesTheDefault_InBothModes(bool relative)
    {
        var source = Source([Ai0], unit: null);

        var lines = await ExportLinesAsync(source, new CsvExportOptions
        {
            UseRelativeTime = relative,
            TimeHeader = "Local time (UTC-07:00)",
        });

        Assert.Equal("Local time (UTC-07:00),Nq1:SN1:AI0", lines[0]);
    }

    [Fact]
    public async Task Export_TimeHeader_IsEscaped()
    {
        var source = Source([Ai0], unit: null);

        var lines = await ExportLinesAsync(source, new CsvExportOptions { TimeHeader = "Time; zone", Delimiter = ';' });

        Assert.Equal("\"Time; zone\";Nq1:SN1:AI0", lines[0]);
    }

    [Theory]
    [InlineData(false, "Time")]
    [InlineData(true, "Relative Time (s)")]
    public async Task Export_NoHeaderOptions_WritesTheSameHeaderAsBefore(bool relative, string timeHeader)
    {
        var source = Source([Ai0, Dio], unit: "V");

        var lines = await ExportLinesAsync(source, new CsvExportOptions { UseRelativeTime = relative });

        Assert.Equal($"{timeHeader},Nq1:SN1:AI0 (V),Nq1:SN1:DIO", lines[0]);
    }

    // ── Public escaping ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("plain", ',', "plain")]
    [InlineData("a,b", ',', "\"a,b\"")]
    [InlineData("a,b", ';', "a,b")]
    [InlineData("say \"hi\"", ',', "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", ',', "\"two\nlines\"")]
    [InlineData(" padded", ',', "\" padded\"")]
    [InlineData("=1+1", ',', "'=1+1")]
    [InlineData(" @cmd", ',', "' @cmd")]
    [InlineData("", ',', "")]
    public void EscapeField_MatchesTheExportersHeaderEscaping(string value, char delimiter, string expected)
    {
        Assert.Equal(expected, CsvExporter.EscapeField(value, delimiter));
    }

    [Fact]
    public void EscapeField_NotFormulaSafe_LeavesANegativeNumberAlone()
    {
        Assert.Equal("-1.5", CsvExporter.EscapeField("-1.5", ',', formulaSafe: false));
        Assert.Equal("'-1.5", CsvExporter.EscapeField("-1.5", ','));
    }

    [Theory]
    [InlineData('"')]
    [InlineData('\r')]
    [InlineData('\n')]
    public void EscapeField_InvalidDelimiter_Throws(char delimiter)
    {
        var ex = Assert.Throws<ArgumentException>(() => CsvExporter.EscapeField("x", delimiter));

        Assert.Equal("delimiter", ex.ParamName);
    }

    [Fact]
    public void EscapeField_NullValue_Throws()
    {
        var ex = Assert.Throws<ArgumentNullException>(() => CsvExporter.EscapeField(null!, ','));

        Assert.Equal("value", ex.ParamName);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static InMemorySampleSource Row(DateTime time, DateTimeKind kind) =>
        new([Ai0], [new SampleRow(time.Ticks, Ai0.Key, 1) { TimestampKind = kind }]);

    /// <summary>One row at <see cref="Clock"/>, holding 1, 2, … in column order.</summary>
    private static UnitSource Source(IReadOnlyList<ChannelDescriptor> channels, string? unit) =>
        new(channels, unit);

    private sealed class UnitSource(IReadOnlyList<ChannelDescriptor> channels, string? unit) : ISampleSource
    {
        public IReadOnlyList<ChannelDescriptor> Channels => channels;

        public string? ValueUnit => unit;

        public ValueTask<long?> GetSampleCountAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<long?>(channels.Count);

        public IAsyncEnumerable<SampleRow> StreamSamplesAsync(CancellationToken cancellationToken = default) =>
            Stream(channels.Select((c, i) => new SampleRow(Clock.Ticks, c.Key, i + 1)).ToArray());
    }

    private static Task<string[]> ExportAsync(ISampleSource source, CsvExportOptions options) =>
        ExportLinesAsync(source, options);

    private static async Task<string[]> ExportLinesAsync(ISampleSource source, CsvExportOptions options)
    {
        var writer = new StringWriter();
        await new CsvExporter().ExportAsync(source, writer, options);
        return writer.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r'))
            .ToArray();
    }

    private static async IAsyncEnumerable<T> Stream<T>(params T[] items)
    {
        foreach (var item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }

    private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        var items = new List<T>();
        await foreach (var item in source)
        {
            items.Add(item);
        }

        return items;
    }
}
