using System.Globalization;
using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Google.Protobuf;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// Contract tests for the SD-card retrieval tools (#500) — the half of the SD surface an agent
/// needs to get data back off the card, as opposed to starting a log it can never read.
/// </summary>
/// <remarks>
/// No device is attached here, so what these pin is everything the tools decide before (and
/// after) the wire: which calls a <c>--read-only</c> server refuses, what a caller is told when
/// nothing is connected, and the parse/export chain that turns a downloaded log into a CSV.
/// </remarks>
public class SdCardAgentGuardTests
{
    private static DaqifiAgent NewAgent(bool readOnly = false) =>
        new(new ServerOptions { ReadOnly = readOnly });

    [Fact]
    public async Task ListSdFiles_UnknownDevice_PointsAtConnectDevice()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.ListSdFilesAsync("serial:NOPE", CancellationToken.None));
        Assert.Contains("connect_device", ex.Message);
    }

    [Fact]
    public async Task GetSdStorage_UnknownDevice_PointsAtConnectDevice()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.GetSdStorageAsync("serial:NOPE", CancellationToken.None));
        Assert.Contains("connect_device", ex.Message);
    }

    [Fact]
    public async Task DownloadSdFile_UnknownDevice_PointsAtConnectDevice()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.DownloadSdFileAsync("serial:NOPE", "log.bin", exportCsv: true, CancellationToken.None));
        Assert.Contains("connect_device", ex.Message);
    }

    // The whole point of --read-only is that a caller can still LOOK. Retrieval reads device data
    // and changes nothing on the card, so it must not be swept up with the mutating tools; these
    // three fail for want of a device, never for want of permission.
    [Theory]
    [InlineData("list")]
    [InlineData("storage")]
    [InlineData("download")]
    public async Task Retrieval_IsStillAvailableInReadOnlyMode(string operation)
    {
        var agent = NewAgent(readOnly: true);

        Task Call() => operation switch
        {
            "list" => agent.SdLogs.ListSdFilesAsync("serial:NOPE", CancellationToken.None),
            "storage" => agent.SdLogs.GetSdStorageAsync("serial:NOPE", CancellationToken.None),
            _ => agent.SdLogs.DownloadSdFileAsync("serial:NOPE", "log.bin", exportCsv: true, CancellationToken.None),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(Call);
        Assert.DoesNotContain("read-only", ex.Message);
        Assert.Contains("not connected", ex.Message);
    }

    [Fact]
    public async Task DeleteSdFile_InReadOnlyMode_IsRefusedBeforeAnythingElse()
    {
        // Deliberately a device id that does not exist: the read-only refusal has to win, or a
        // caller could discover that permission was never the obstacle only after connecting.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent(readOnly: true).SdLogs.DeleteSdFileAsync("serial:NOPE", "log.bin", CancellationToken.None));
        Assert.Contains("read-only", ex.Message);
    }

    [Fact]
    public async Task DeleteSdFile_WithControl_UnknownDevice_PointsAtConnectDevice()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.DeleteSdFileAsync("serial:NOPE", "log.bin", CancellationToken.None));
        Assert.Contains("connect_device", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task DownloadSdFile_BlankFileName_PointsAtListSdFiles(string fileName)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.DownloadSdFileAsync("serial:NOPE", fileName, exportCsv: true, CancellationToken.None));
        Assert.Contains("list_sd_files", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task DeleteSdFile_BlankFileName_PointsAtListSdFiles(string fileName)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.DeleteSdFileAsync("serial:NOPE", fileName, CancellationToken.None));
        Assert.Contains("list_sd_files", ex.Message);
    }

    // Core rejects these before putting a name into an SCPI command, but the listing pre-flight
    // runs first — so without the same check here a name full of newlines comes back as a
    // multi-line "there is no file called ..." instead of something a caller can act on.
    [Theory]
    [InlineData("log\n.bin")]
    [InlineData("log\r.bin")]
    [InlineData("log\t.bin")]
    [InlineData("log\".bin")]
    [InlineData("log;rm.bin")]
    [InlineData("log\u0000.bin")]
    public async Task FileNamesWithControlOrCommandCharacters_AreRejectedCleanly(string fileName)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.DownloadSdFileAsync("serial:NOPE", fileName, exportCsv: true, CancellationToken.None));

        Assert.Contains("not a valid SD file name", ex.Message);
        Assert.DoesNotContain("\n", ex.Message);
        Assert.DoesNotContain("\r", ex.Message);

        var deleteEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.DeleteSdFileAsync("serial:NOPE", fileName, CancellationToken.None));
        Assert.Contains("not a valid SD file name", deleteEx.Message);
    }

    // Reject paths that could escape the log directory or refer to a different file
    // after normalization. Validation must run before the listing or a transfer (#919).
    [Theory]
    [InlineData("/log.bin")]
    [InlineData("logs\\old.bin")]
    [InlineData("..\\..\\etc\\passwd")]
    [InlineData("logs//old.bin")]
    [InlineData("logs/")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("./old.bin")]
    [InlineData("../old.bin")]
    [InlineData("logs/./old.bin")]
    [InlineData("logs/../old.bin")]
    [InlineData("logs/..")]
    [InlineData("C:/logs/old.bin")]
    public async Task UnsafeSdPaths_AreRefusedAndSayWhy(string fileName)
    {
        var deleteEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.DeleteSdFileAsync("serial:NOPE", fileName, CancellationToken.None));

        Assert.Contains("not a valid SD file name", deleteEx.Message);
        Assert.Contains("relative path", deleteEx.Message);
        Assert.Contains("list_sd_files", deleteEx.Message);
        // Before the device is looked up at all: there is no name here worth connecting for.
        Assert.DoesNotContain("connect_device", deleteEx.Message);

        var downloadEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NewAgent().SdLogs.DownloadSdFileAsync("serial:NOPE", fileName, exportCsv: true, CancellationToken.None));
        Assert.Contains("not a valid SD file name", downloadEx.Message);
    }

    [Fact]
    public async Task OrdinaryFileNames_AreNotCaughtByTheCharacterCheck()
    {
        // Spaces, dots, dashes and underscores all appear in real on-card names; the check must
        // only be looking for the characters that break an SCPI command or an error message.
        foreach (var name in new[] { "log_20260812_120000.bin", "iso A 1.bin", "bench-pr2.json" })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => NewAgent().SdLogs.DownloadSdFileAsync("serial:NOPE", name, exportCsv: true, CancellationToken.None));
            Assert.Contains("not connected", ex.Message);
        }
    }
}

/// <summary>
/// End-to-end tests for the download's parse-and-export step, driven with a synthetic on-disk log
/// so the whole chain below the wire — format detection, parse, CSV write, counts — is covered
/// without a device.
/// </summary>
public class SdCardCsvExportTests : IDisposable
{
    private readonly string _directory =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"daqifi_mcp_test_{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    /// <summary>Writes a firmware-shaped SD CSV log with one analog channel and the digital port.</summary>
    private string WriteLog(string localFileName, int sampleCount)
    {
        var content = new StringBuilder()
            .Append("# Device: Nyquist 1\n")
            .Append("# Serial Number: SN500\n")
            .Append("# Timestamp Tick Rate: 100 Hz\n")
            .Append("ain0_ts,ain0_val,dio_ts,dio_val\n");

        for (var i = 0; i < sampleCount; i++)
        {
            var tick = 1000 + (i * 100);
            content.Append($"{tick},{i + 1}.0,{tick},{i % 2}\n");
        }

        var path = Path.Combine(_directory, localFileName);
        File.WriteAllText(path, content.ToString());
        return path;
    }

    [Fact]
    public async Task WritesTheCsvNextToTheDownloadAndCountsIt()
    {
        var path = WriteLog("daqifi_abc123.bin", sampleCount: 4);

        var (csvPath, rows, samples, warning) = await SdLogExport.ExportCsvAsync(
            path, "log_20260812_120000.csv", liveConfig: null, deviceName: "Bench Nq1", CancellationToken.None);

        Assert.True(File.Exists(csvPath));
        Assert.Equal(4, samples);
        Assert.Equal(4, rows);
        Assert.Null(warning);

        var lines = File.ReadAllLines(csvPath);
        Assert.Equal(5, lines.Length);           // header + 4 rows

        // Named after the connected device, so the columns match a live recording of it (#915).
        Assert.Contains(",Bench Nq1:", lines[0]);
        Assert.Contains(":AI0", lines[0]);
    }

    // #1122: a reading can name a channel the CSV has no column for without changing the width,
    // so the dropped-column warning does not fire. The omitted value must still be reported.
    [Fact]
    public async Task ReadingOfAChannelWithNoColumn_IsReportedInTheWarning()
    {
        var path = Path.Combine(_directory, "daqifi_json1122.json");

        // Core looks for channels in the first reading and the 512 after it.
        var known = Enumerable.Range(1, 513).Select(i => $"{{\"ts\":{i * 1000},\"ai\":[{{\"ch\":0,\"val\":10}}]}}\n");
        File.WriteAllText(
            path,
            string.Concat(known) + "{\"ts\":514000,\"ai\":[{\"ch\":5,\"val\":4567}]}\n");

        var (_, _, samples, warning) = await SdLogExport.ExportCsvAsync(
            path, "log_20260812_120000.json", liveConfig: null, deviceName: null, CancellationToken.None);

        Assert.Equal(514, samples);
        Assert.NotNull(warning);
        Assert.Contains("1 analog value(s)", warning);
        Assert.Contains("raw file", warning);
    }

    // The log holds clock ticks, not dates: the date is in the default file name only. For any
    // other name Core counts from the moment of the parse, which is not when it was recorded.
    [Theory]
    [InlineData("test.csv")]
    [InlineData("log_20260812_120000-1.csv")]
    public async Task LogWithNoDateInItsName_GetsRelativeTimesAndSaysSo(string deviceFileName)
    {
        var path = WriteLog("daqifi_undated.csv", sampleCount: 3);

        var (csvPath, _, samples, warning) = await SdLogExport.ExportCsvAsync(
            path, deviceFileName, liveConfig: null, deviceName: null, CancellationToken.None);

        Assert.Equal(3, samples);
        var lines = File.ReadAllLines(csvPath);
        Assert.StartsWith("Relative Time (s),", lines[0]);
        Assert.Equal(new[] { 0.0, 1.0, 2.0 }, lines.Skip(1).Select(l => double.Parse(l.Split(',')[0], CultureInfo.InvariantCulture)));
        Assert.NotNull(warning);
        Assert.Contains("start time is not known", warning);
    }

    [Fact]
    public async Task LogWithADateInItsName_KeepsItsAbsoluteTimes()
    {
        var path = WriteLog("daqifi_dated.csv", sampleCount: 1);

        var (csvPath, _, _, warning) = await SdLogExport.ExportCsvAsync(
            path, "P001/log_20260812_120000.csv", liveConfig: null, deviceName: null, CancellationToken.None);

        var lines = File.ReadAllLines(csvPath);
        Assert.StartsWith("Time,", lines[0]);
        Assert.StartsWith("2026-08-12T12:00:00", lines[1]);
        Assert.Null(warning);
    }

    // Regression: the firmware logs in CSV too, and Core's temp file keeps the device-side
    // extension — so deriving the export path by swapping the extension names the very file being
    // read, and the export truncates its own input before it can parse it.
    [Fact]
    public async Task CsvSourceFile_IsNotOverwrittenByItsOwnExport()
    {
        var path = WriteLog("daqifi_abc123.csv", sampleCount: 4);
        var sourceBytes = File.ReadAllBytes(path);

        var (csvPath, _, samples, _) = await SdLogExport.ExportCsvAsync(
            path, "log_20260812_120000.csv", liveConfig: null, deviceName: null, CancellationToken.None);

        Assert.NotEqual(path, csvPath);
        Assert.Equal(4, samples);
        Assert.Equal(sourceBytes, File.ReadAllBytes(path));
    }

    /// <summary>Writes a protobuf SD log with one message for each array of ADC codes.</summary>
    private string WriteProtobufLog(params int[][] frames)
    {
        var path = Path.Combine(_directory, "daqifi_deadbeef.tmp");
        using var file = File.Create(path);
        new DaqifiOutMessage { AnalogInPortNum = 5, TimestampFreq = 1000 }.WriteDelimitedTo(file);
        for (var i = 0; i < frames.Length; i++)
        {
            var message = new DaqifiOutMessage { MsgTimeStamp = (uint)(1000 + (i * 10)) };
            message.AnalogInData.AddRange(frames[i]);
            message.WriteDelimitedTo(file);
        }

        return path;
    }

    // A log can be started with any name and any format. As protobuf bytes the codes 5, 24, 22, 25, 5
    // are "\n0,2\n", which the CSV parser takes for a row.
    [Theory]
    [InlineData("run1.bin")]
    [InlineData("run1.csv")]
    [InlineData("run1.json")]
    [InlineData("run1")]
    public async Task ProtobufLog_IsReadAsProtobufWhateverItsName(string deviceFileName)
    {
        var path = WriteProtobufLog([1000, 2000, 3000, 1500, 2500], [5, 24, 22, 25, 5], [1001, 2001, 3001, 1501, 2501]);

        var (csvPath, _, samples, _) = await SdLogExport.ExportCsvAsync(
            path, deviceFileName, liveConfig: null, deviceName: null, CancellationToken.None);

        Assert.Equal(3, samples);
        Assert.Equal(new[] { "1000", "5", "1001" }, File.ReadAllLines(csvPath).Skip(1).Select(l => l.Split(',')[1]));
    }

    [Theory]
    [InlineData("log_20260812_120000.csv")]
    [InlineData("run1.bin")]
    [InlineData("run1.json")]
    [InlineData("run1")]
    public async Task CsvLog_IsReadAsCsvWhateverItsName(string deviceFileName)
    {
        var path = WriteLog("daqifi_deadbeef.tmp", sampleCount: 2);

        var (_, _, samples, _) = await SdLogExport.ExportCsvAsync(
            path, deviceFileName, liveConfig: null, deviceName: null, CancellationToken.None);

        Assert.Equal(2, samples);
    }

    [Theory]
    [InlineData("run1.json", "")]
    [InlineData("run1.bin", "")]
    [InlineData("run1.csv", "")]
    [InlineData("run1-1.json", "\"ts\":900}\n")] // a part that starts in the middle of an object
    public async Task JsonLog_IsReadAsJsonWhateverItsName(string deviceFileName, string start)
    {
        var path = Path.Combine(_directory, "daqifi_deadbeef.tmp");
        File.WriteAllText(path, start + "{\"ts\":1000,\"ai\":[{\"ch\":0,\"val\":10}]}\n{\"ts\":2000,\"ai\":[{\"ch\":0,\"val\":11}]}\n");

        var (_, _, samples, _) = await SdLogExport.ExportCsvAsync(
            path, deviceFileName, liveConfig: null, deviceName: null, CancellationToken.None);

        Assert.Equal(2, samples);
    }

    // A part of a split log can start in the middle of a record. The firmware writes a JSON record on
    // several lines.
    [Theory]
    [InlineData("run1-1.bin", "\"val\":9}]}\n{\"ts\":1000,\"ai\":[{\"ch\":0,\"val\":10}]}\n{\"ts\":2000,\"ai\":[{\"ch\":0,\"val\":11}]}\n")]
    [InlineData("run1-1.csv", "\"ts\":900,\n\"ai\":[\n{\"ch\":0, \"val\":9}\n],\n}\n{\n\"ts\":1000,\n\"ai\":[\n{\"ch\":0, \"val\":10}\n]\n}\n{\n\"ts\":2000,\n\"ai\":[\n{\"ch\":0, \"val\":11}\n]\n}\n")]
    [InlineData("run1-1.json", ".0,900,3.0\n1000,1.0,1000,3.0\n2000,2.0,2000,4.0\n")]
    [InlineData("run1-1.json", ".0,900,3.0\r\n,,1000,3.0\r\n2000,2.0,2000,4.0\r\n")]
    public async Task PartThatStartsInTheMiddleOfARecord_IsReadByItsNextLinesAndNotByItsName(string deviceFileName, string content)
    {
        var path = Path.Combine(_directory, "daqifi_deadbeef.tmp");
        File.WriteAllText(path, content);

        var (_, _, samples, _) = await SdLogExport.ExportCsvAsync(
            path, deviceFileName, liveConfig: null, deviceName: null, CancellationToken.None);

        Assert.Equal(2, samples);
    }

    [Fact]
    public async Task FileThatIsNeitherTextNorProtobuf_IsNotReadByItsName()
    {
        var path = Path.Combine(_directory, "daqifi_deadbeef.tmp");
        File.WriteAllBytes(path, [0x05, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, .. "\n0,2\n"u8]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogExport.ExportCsvAsync(path, "run1.csv", liveConfig: null, deviceName: null, CancellationToken.None));

        Assert.Contains("format of 'run1.csv' is not known", ex.Message);
        Assert.Equal(new[] { path }, Directory.GetFiles(_directory));
    }

    // An empty file says nothing, so its name decides.
    [Fact]
    public async Task UnsupportedExtension_FailsWithoutWritingAnything()
    {
        var path = Path.Combine(_directory, "daqifi_abc123.bin");
        File.WriteAllBytes(path, []);
        var before = Directory.GetFiles(_directory);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => SdLogExport.ExportCsvAsync(path, "log.dat", liveConfig: null, deviceName: null, CancellationToken.None));

        Assert.Contains("Unsupported file extension", ex.Message);
        Assert.Equal(before, Directory.GetFiles(_directory));
    }

    // A header-only CSV looks exactly like a successful export of a file with no data in it, so
    // the empty case has to announce itself — and must not leave that misleading file behind.
    [Fact]
    public async Task EmptyLog_ReportsZeroSamplesAndLeavesNoCsvBehind()
    {
        var path = WriteLog("daqifi_empty.bin", sampleCount: 0);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogExport.ExportCsvAsync(path, "log_20260812_120000.csv", liveConfig: null, deviceName: null, CancellationToken.None));

        Assert.Contains("zero samples", ex.Message);
        Assert.Contains("raw file is still available", ex.Message);
        Assert.Equal(new[] { path }, Directory.GetFiles(_directory));
    }
}

/// <summary>
/// Tests for what the CSV of <c>download_sd_file</c> says about its own gaps: which channels a log
/// holds when the file does not name them, and rows the parser could not read.
/// </summary>
public class SdCardDownloadChannelTests : IDisposable
{
    private const string LogName = "log_20260812_120000.bin";

    private readonly string _directory =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"daqifi_mcp_test_{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Writes a <c>.bin</c> log the way firmware 3.9.1 does: a header with no enabled-channel mask,
    /// then one message per tick that holds only the values. A frame with no values is a tick that
    /// holds the digital port alone.
    /// </summary>
    private string WriteBinLog(params int[][] frames)
    {
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.bin");
        using var stream = File.Create(path);
        new DaqifiOutMessage { TimestampFreq = 1000, AnalogInPortNum = 4 }.WriteDelimitedTo(stream);

        var tick = 1000u;
        foreach (var frame in frames)
        {
            var message = new DaqifiOutMessage { MsgTimeStamp = tick += 10 };
            message.AnalogInData.AddRange(frame);
            if (frame.Length == 0)
            {
                message.DigitalData = ByteString.CopyFrom(1);
            }

            message.WriteDelimitedTo(stream);
        }

        return path;
    }

    /// <summary>
    /// An agent with one device whose channel N reads N + 1 millivolts per ADC code, so a value
    /// shows whose calibration it was scaled with.
    /// </summary>
    private static (DaqifiAgent Agent, FakeStreamingDevice Device) WithCalibratedDevice()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice(analogResolution: 1000);
        var status = new DaqifiOutMessage { AnalogInPortNum = 4, AnalogInRes = 1000, DigitalPortNum = 8 };
        status.AnalogInCalM.AddRange([1, 2, 3, 4]);
        status.AnalogInCalB.AddRange([0, 0, 0, 0]);
        status.AnalogInIntScaleM.AddRange([1, 1, 1, 1]);
        status.AnalogInPortRange.AddRange([1, 1, 1, 1]);
        device.PopulateChannelsFromStatus(status);
        return (agent, device);
    }

    private static async Task RecordAsync(DaqifiAgent agent, string fileName, params int[] channels)
    {
        await agent.ConfigureAnalogChannelsAsync(AgentHarness.DeviceId, channels);
        await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, fileName, WireSdLogFormat.Protobuf, CancellationToken.None);
        await agent.SdLogs.StopLoggingAsync(AgentHarness.DeviceId, CancellationToken.None);
    }

    /// <summary>A file as a listing has it: its name, and the path with the bucket folder.</summary>
    private static SdCardFileInfo FileAt(string path) =>
        new(path[(path.LastIndexOf('/') + 1)..]) { RelativePath = path };

    private static Task<SdDownloadReport> DownloadAsync(
        DaqifiAgent agent, FakeStreamingDevice device, string fileName, string localPath)
    {
        device.SdFiles.Clear();
        device.SdFiles.Add(FileAt(fileName));
        device.DownloadPath = localPath;
        return agent.SdLogs.DownloadSdFileAsync(AgentHarness.DeviceId, fileName, exportCsv: true, CancellationToken.None);
    }

    /// <summary>One channel's column in millivolts, one value per row.</summary>
    private static double[] Millivolts(SdDownloadReport report, string channel)
    {
        var lines = File.ReadAllLines(report.CsvPath!);
        var index = Array.FindIndex(lines[0].Split(','), h => h.EndsWith($":{channel} (V)", StringComparison.Ordinal));
        Assert.True(index >= 0, $"No column for {channel} in: {lines[0]}");
        return lines.Skip(1)
            .Select(l => l.Split(',')[index])
            .Select(cell => cell.Length == 0
                ? double.NaN
                : Math.Round(double.Parse(cell, CultureInfo.InvariantCulture) * 1000, 6))
            .ToArray();
    }

    [Fact]
    public async Task LogThisServerStarted_IsNamedAndScaledByTheChannelsItRecorded()
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, LogName, 1, 3);

        // The channels enabled now are not those of the log.
        await agent.ConfigureAnalogChannelsAsync(AgentHarness.DeviceId, new[] { 0 });
        var report = await DownloadAsync(agent, device, LogName, WriteBinLog([10, 100], [11, 101]));

        Assert.Equal([20, 22], Millivolts(report, "AI1"));
        Assert.Equal([400, 404], Millivolts(report, "AI3"));
        Assert.Null(report.CsvError);
    }

    /// <summary>An assistant that cannot open files has to get the average of a recording all the same.</summary>
    [Theory]
    [InlineData(LogName)]
    [InlineData("my-test.bin")] // no date in the name, so the CSV has seconds from the first row
    public async Task DownloadedRecording_AnswersTheQuestionsThatACaptureAnswers(string file)
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, file, 1, 3);
        var report = await DownloadAsync(agent, device, file, WriteBinLog([10, 100], [11, 101], [18, 102]));

        var figures = await agent.Captures.MeasureCaptureAsync(report.CaptureId!, null, 0, null, 1);

        Assert.Equal(["AI1", "AI3"], figures.Slices[0].Statistics.Select(s => s.Column));
        Assert.All(figures.Slices[0].Statistics, s => Assert.Equal("V", s.Unit));
        Assert.Equal(0.026, figures.Slices[0].Statistics[0].Mean!.Value, 9);
        Assert.Equal(0.404, figures.Slices[0].Statistics[1].Mean!.Value, 9);

        var events = await agent.Captures.FindCaptureEventsAsync(
            report.CaptureId!, "AI1", WireThresholdSide.Above, 0.03, 0, 0, 0, null, 0, 20);
        Assert.Equal(1, events.EventCount);

        var stored = await agent.Captures.GetCaptureAsync(report.CaptureId!);
        Assert.Equal(WireCaptureFile.Unchanged, stored.File);
        Assert.Equal(3, stored.Capture!.RowCount);
        Assert.Equal(figures.EndMs, stored.Capture.RowSpanMs);
        Assert.True(stored.Capture.RowSpanMs > 0);

        var test = await agent.Captures.TestCaptureAsync(
            report.CaptureId!, "Level", [new CaptureLimit("AI1", High: 0.04)], conditions: null);
        Assert.Equal(WireTestVerdict.Pass, test.Verdict);
    }

    /// <summary>
    /// A query stops at the end of its window, so it would miss the row at 40 ms that comes after the
    /// one at 90 ms. No answer is better than a wrong one, and both files stay.
    /// </summary>
    [Fact]
    public async Task DownloadedRecordingWhoseTimesGoBack_HasNoCaptureId()
    {
        var path = Path.Combine(_directory, "back.csv");
        File.WriteAllText(
            path,
            "# Device: Nyquist 1\n# Serial Number: SN500\n# Timestamp Tick Rate: 1000 Hz\nain0_ts,ain0_val,dio_ts,dio_val\n"
            + string.Concat(new[] { 1000, 1010, 1020, 1090, 1040, 1050 }.Select(t => $"{t},1.0,{t},0\n")));
        var (agent, device) = WithCalibratedDevice();

        var report = await DownloadAsync(agent, device, "log_20260812_120000.csv", path);

        Assert.Null(report.CaptureId);
        Assert.Contains("do not count up", report.CsvError);
        Assert.True(File.Exists(report.CsvPath));
        Assert.True(File.Exists(report.FilePath));
    }

    /// <summary>The values may be those of other inputs, so nothing about an input is proven.</summary>
    [Theory]
    [InlineData(1.0, null)]  // within the limit
    [InlineData(0.01, null)] // past it
    [InlineData(0.01, 0.0)]
    public async Task DownloadedRecordingWithUnknownChannels_NeitherPassesNorFailsATest(double high, double? endMs)
    {
        var (agent, device) = WithCalibratedDevice();
        var report = await DownloadAsync(agent, device, LogName, WriteBinLog([800, 100], [810, 101]));
        Assert.Contains("does not say which analog channels", report.CsvError);

        var test = await agent.Captures.TestCaptureAsync(
            report.CaptureId!, "Level", [new CaptureLimit("AI0", High: high, EndMs: endMs)], conditions: null);

        Assert.Equal(WireTestVerdict.Incomplete, test.Verdict);
        Assert.Equal(WireTestVerdict.Incomplete, test.Limits[0].Verdict);
        Assert.Contains("does not say which analog channels", test.Limits[0].Problem);
        Assert.Contains(test.Warnings, w => w.Contains("does not say which analog channels", StringComparison.Ordinal));
    }

    /// <summary>
    /// The board goes on in a new file when a log gets too large or a write fails, and it can put a file
    /// in a bucket folder. Each of these files belongs to the log that this server started.
    /// </summary>
    [Theory]
    [InlineData("long-1.bin", false)]
    [InlineData("LONG-12.BIN", false)]
    [InlineData("P001/long.bin", false)]
    [InlineData("P002/long-9999.bin", false)]
    // The first file is saved and deleted before the next one is fetched.
    [InlineData("long-1.bin", true)]
    public async Task FileThatALogOfThisServerWentOnIn_IsNamedAndScaledByItsChannels(string file, bool firstIsDeleted)
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, "long.bin", 1, 3);
        if (firstIsDeleted)
        {
            device.SdFiles.Add(new SdCardFileInfo("long.bin"));
            await agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, "long.bin", CancellationToken.None);
        }

        var report = await DownloadAsync(agent, device, file, WriteBinLog([10, 100], [11, 101]));

        Assert.Equal([20, 22], Millivolts(report, "AI1"));
        Assert.Equal([400, 404], Millivolts(report, "AI3"));
        Assert.DoesNotContain("which analog channels", report.CsvError);
    }

    [Theory]
    [InlineData("long-0.bin")]
    [InlineData("long-01.bin")]
    [InlineData("long-10000.bin")]
    [InlineData("long-1.json")]
    [InlineData("long-a.bin")]
    [InlineData("longer-1.bin")]
    public async Task FileThatIsNoPartOfALogOfThisServer_IsNotGivenItsChannels(string file)
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, "long.bin", 1, 3);
        var path = WriteBinLog([10, 100]);
        if (file.EndsWith(".json", StringComparison.Ordinal))
        {
            path = Path.Combine(_directory, "other.json");
            File.WriteAllText(path, "{\"ts\":2000,\"analog\":[10,100]}\n");
        }

        var report = await DownloadAsync(agent, device, file, path);

        Assert.Contains("does not say which analog channels", report.CsvError);
    }

    /// <summary>The older log is gone from the card, so the file is a part of the newer one.</summary>
    [Fact]
    public async Task PartWithTheNameOfAnOlderLog_IsNamedAndScaledByTheChannelsOfItsOwnLog()
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, "long-1.bin", 0, 2);
        await RecordAsync(agent, "long.bin", 1, 3);

        var report = await DownloadAsync(agent, device, "long-1.bin", WriteBinLog([10, 100]));

        Assert.Equal([20], Millivolts(report, "AI1"));
        Assert.Equal([400], Millivolts(report, "AI3"));
    }

    /// <summary>The server started one log of that name and does not know which of the files is that log.</summary>
    [Theory]
    [InlineData("P001/long.bin")]
    [InlineData("P002/long.bin")]
    [InlineData("P001/long-1.bin")]
    [InlineData("P002/long-1.bin")]
    public async Task FileNameThatTheCardHasInTwoFolders_IsNotGivenTheChannelsOfALog(string file)
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, "long.bin", 1, 3);
        foreach (var path in new[] { "P001/long.bin", "P002/long.bin", "P001/long-1.bin", "P002/long-1.bin" })
        {
            device.SdFiles.Add(FileAt(path));
        }

        device.DownloadPath = WriteBinLog([10, 100]);
        var report = await agent.SdLogs.DownloadSdFileAsync(AgentHarness.DeviceId, file, exportCsv: true, CancellationToken.None);

        Assert.Equal([10], Millivolts(report, "AI0"));
        Assert.Contains("does not say which analog channels", report.CsvError);
    }

    /// <summary>The last listing shows the name once, in another folder, and no new listing can be read.</summary>
    [Theory]
    [InlineData("P002/long.bin", false)]
    [InlineData("P001/long.bin", true)]
    [InlineData("p001/LONG.BIN", true)]
    public async Task FileInAFolder_WhenOnlyAnOldListingIsThere_HasTheChannelsOnlyWithThatPath(string file, bool isKnown)
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, "long.bin", 1, 3);
        device.SdFiles.Add(FileAt("P001/long.bin"));
        await agent.SdLogs.ListSdFilesAsync(AgentHarness.DeviceId, CancellationToken.None);
        device.SdListingFailure = new TimeoutException("The card did not answer.");
        device.DownloadPath = WriteBinLog([10, 100]);

        var report = await agent.SdLogs.DownloadSdFileAsync(AgentHarness.DeviceId, file, exportCsv: true, CancellationToken.None);

        Assert.Equal([isKnown ? 20 : 10], Millivolts(report, isKnown ? "AI1" : "AI0"));
        Assert.Equal(!isKnown, report.CsvError?.Contains("does not say which analog channels") == true);
    }

    /// <summary>A log can have the name that a part of another one would have.</summary>
    [Fact]
    public async Task LogWithTheNameOfAPart_KeepsItsOwnChannels()
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, "long.bin", 1, 3);
        await RecordAsync(agent, "long-1.bin", 0, 2);

        var report = await DownloadAsync(agent, device, "long-1.bin", WriteBinLog([10, 100]));

        Assert.Equal([10], Millivolts(report, "AI0"));
        Assert.Equal([300], Millivolts(report, "AI2"));
    }

    [Fact]
    public async Task LogWhoseChannelsNobodyKnows_SaysTheColumnsAreByPosition()
    {
        var (agent, device) = WithCalibratedDevice();

        var report = await DownloadAsync(agent, device, LogName, WriteBinLog([10, 100], [11, 101]));

        Assert.NotNull(report.CsvPath);
        Assert.NotNull(report.CsvError);
        Assert.Contains("does not say which analog channels", report.CsvError);
    }

    // The parse looks for the configuration in the first 512 messages only. Values that start later
    // are exported all the same.
    [Theory]
    [InlineData(1)]
    [InlineData(600)]
    public async Task AnalogValuesThatStartLateInTheLog_AreStillReportedAsByPosition(int digitalOnlyTicks)
    {
        var (agent, device) = WithCalibratedDevice();
        int[][] frames = [.. Enumerable.Repeat(Array.Empty<int>(), digitalOnlyTicks), [10]];

        var report = await DownloadAsync(agent, device, LogName, WriteBinLog(frames));

        Assert.Equal(10, Millivolts(report, "AI0")[^1]);
        Assert.NotNull(report.CsvError);
        Assert.Contains("does not say which analog channels", report.CsvError);
    }

    [Fact]
    public async Task LogWithOnlyDigitalValues_NeedsNoWarning()
    {
        var (agent, device) = WithCalibratedDevice();
        int[][] frames = [.. Enumerable.Repeat(Array.Empty<int>(), 600)];

        var report = await DownloadAsync(agent, device, LogName, WriteBinLog(frames));

        Assert.Equal(600, report.SampleCount);
        Assert.Null(report.CsvError);
    }

    // The session is named after its first readings, so only the export sees the later one.
    [Fact]
    public async Task LaterReadingThatNamesNoChannels_IsReported()
    {
        var (agent, device) = WithCalibratedDevice();
        var path = Path.Combine(_directory, "mixed.json");
        var named = string.Concat(Enumerable.Range(0, 600)
            .Select(i => $"{{\"ts\":{1000 + i},\"ai\":[{{\"ch\":0,\"val\":10}}]}}\n"));
        File.WriteAllText(path, named + "{\"ts\":2000,\"analog\":[10]}\n");

        var report = await DownloadAsync(agent, device, "log_20260812_120000.json", path);

        Assert.Equal(601, report.SampleCount);
        Assert.NotNull(report.CsvError);
        Assert.Contains("does not say which analog channels", report.CsvError);
    }

    [Fact]
    public async Task LogThatNamesItsChannels_NeedsNoWarning()
    {
        var (agent, device) = WithCalibratedDevice();
        var path = Path.Combine(_directory, "named.bin");
        using (var stream = File.Create(path))
        {
            new DaqifiOutMessage
            {
                TimestampFreq = 1000,
                AnalogInPortNum = 4,
                AnalogInPortEnabled = ByteString.CopyFrom(0b1000),
            }.WriteDelimitedTo(stream);
            var message = new DaqifiOutMessage { MsgTimeStamp = 1010 };
            message.AnalogInData.Add(10);
            message.WriteDelimitedTo(stream);
        }

        var report = await DownloadAsync(agent, device, LogName, path);

        Assert.Equal([40], Millivolts(report, "AI3"));
        Assert.Null(report.CsvError);
    }

    // The set belongs to one recording, not to a name: a file this server deleted, or a start that
    // failed after it may have replaced the file, leaves nothing known about that name.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChannelsOfARecordingThatIsGone_AreNotUsedForALaterFile(bool failedStart)
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, "run.bin", 1, 3);

        if (failedStart)
        {
            device.SdStartFailure = new TimeoutException("no answer");
            await Assert.ThrowsAsync<TimeoutException>(() => agent.SdLogs.StartLoggingAsync(
                AgentHarness.DeviceId, "run.bin", WireSdLogFormat.Protobuf, CancellationToken.None));
        }
        else
        {
            device.SdFiles.Add(new SdCardFileInfo("run.bin"));
            await agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, "run.bin", CancellationToken.None);
        }

        var report = await DownloadAsync(agent, device, "run.bin", WriteBinLog([10, 100]));

        Assert.NotNull(report.CsvError);
        Assert.Contains("does not say which analog channels", report.CsvError);
    }

    // A second start under the name of the log that is running is refused, and that log goes on.
    [Fact]
    public async Task ChannelsOfARunningLog_AreStillKnownAfterASecondStartWasRefused()
    {
        var (agent, device) = WithCalibratedDevice();
        await agent.ConfigureAnalogChannelsAsync(AgentHarness.DeviceId, new[] { 1, 3 });
        await agent.SdLogs.StartLoggingAsync(
            AgentHarness.DeviceId, "run.bin", WireSdLogFormat.Protobuf, CancellationToken.None);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => agent.SdLogs.StartLoggingAsync(
            AgentHarness.DeviceId, "run.bin", WireSdLogFormat.Protobuf, CancellationToken.None));
        await agent.SdLogs.StopLoggingAsync(AgentHarness.DeviceId, CancellationToken.None);
        var report = await DownloadAsync(agent, device, "run.bin", WriteBinLog([10, 100]));

        Assert.DoesNotContain("does not say which analog channels", report.CsvError ?? "");
        Assert.Contains("stop_sd_logging", ex.Message);
    }

    // Another program can record over the name. A file with more values per entry than channels
    // were recorded is not the recording this server started.
    [Fact]
    public async Task ChannelsThatDoNotFitTheFile_AreNotUsed()
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, "run.bin", 3);

        var report = await DownloadAsync(agent, device, "run.bin", WriteBinLog([10, 100]));

        Assert.Equal([10], Millivolts(report, "AI0"));
        Assert.Contains("does not say which analog channels", report.CsvError);
    }

    // The parse learns the width from the first entry with values, and a tick can miss a channel.
    [Theory]
    [InlineData(1)]
    [InlineData(600)]
    public async Task ChannelsThatDoNotFitALaterEntry_AreNotUsed(int narrowTicks)
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, "run.bin", 3);
        int[][] frames = [.. Enumerable.Repeat(new[] { 10 }, narrowTicks), [11, 100]];

        var report = await DownloadAsync(agent, device, "run.bin", WriteBinLog(frames));

        Assert.Equal([.. Enumerable.Repeat(10d, narrowTicks), 11], Millivolts(report, "AI0"));
        Assert.Equal(200, Millivolts(report, "AI1")[^1]);
        Assert.Equal(narrowTicks + 1, report.SampleCount);
        Assert.Contains("does not say which analog channels", report.CsvError);
    }

    [Fact]
    public async Task ValuesLeftOutBecauseTheirChannelsAreNotKnown_AreReported()
    {
        var (agent, device) = WithCalibratedDevice();
        await RecordAsync(agent, LogName, 1, 3);

        // Firmware leaves out a channel with no sample on that tick, and 3.9.1 does not say which.
        var report = await DownloadAsync(agent, device, LogName, WriteBinLog([10, 100], [11], [12, 102]));

        Assert.Equal([20, 24], Millivolts(report, "AI1"));
        Assert.Contains("1 row(s)", report.CsvError);
    }

    [Theory]
    [InlineData("1000,1.0\n1100,garbage\n1200,3.0\n", "1 row(s)")]
    [InlineData("1000,1.0\n1100,2.0\n12", "end of")]
    public async Task RowsTheParserLeftOut_AreReported(string rows, string expected)
    {
        var (agent, device) = WithCalibratedDevice();
        var path = Path.Combine(_directory, "damaged.csv");
        File.WriteAllText(path, "# Timestamp Tick Rate: 100 Hz\nain0_ts,ain0_val\n" + rows);

        var report = await DownloadAsync(agent, device, "log_20260812_120000.csv", path);

        Assert.Equal(2, report.SampleCount);
        Assert.NotNull(report.CsvPath);
        Assert.NotNull(report.CsvError);
        Assert.Contains("incomplete", report.CsvError);
        Assert.Contains(expected, report.CsvError);
    }
}

/// <summary>
/// Tests for the pre-flight that turns "that file is not on the card" from a 20-second stall the
/// firmware never answers into an immediate, actionable refusal.
/// </summary>
public class SdCardFileNameResolutionTests
{
    private static SdCardFileInfo File(string name) => new(name, null, 100);

    [Fact]
    public async Task NameInTheCachedListing_IsUsedWithoutRelisting()
    {
        var sd = new FakeSdCard { Cached = [File("log_a.bin"), File("log_b.bin")] };

        var resolved = await SdLogs.ResolveFileNameAsync(
            sd, "log_b.bin", listingIsAuthoritative: false, CancellationToken.None);

        Assert.Equal("log_b.bin", resolved);
        Assert.Equal(0, sd.ListCalls);
    }

    // A file recorded by start_sd_logging since the last listing is genuinely on the card. The
    // refresh is what stops the check rejecting it for being absent from a stale snapshot.
    [Fact]
    public async Task NameMissingFromTheCache_IsFoundByRelisting()
    {
        var sd = new FakeSdCard { Cached = [File("old.bin")], Fresh = [File("old.bin"), File("just_recorded.bin")] };

        var resolved = await SdLogs.ResolveFileNameAsync(
            sd, "just_recorded.bin", listingIsAuthoritative: false, CancellationToken.None);

        Assert.Equal("just_recorded.bin", resolved);
        Assert.Equal(1, sd.ListCalls);
    }

    [Fact]
    public async Task NameOnNeitherListing_IsRefusedAndNamesWhatIsThere()
    {
        var sd = new FakeSdCard { Fresh = [File("log_a.bin"), File("log_b.bin")] };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, "typo.bin", listingIsAuthoritative: false, CancellationToken.None));

        Assert.Contains("no file named 'typo.bin'", ex.Message);
        Assert.Contains("log_a.bin", ex.Message);
        Assert.Contains("log_b.bin", ex.Message);
    }

    [Fact]
    public async Task EmptyCard_SaysSo()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                new FakeSdCard(), "anything.bin", listingIsAuthoritative: false, CancellationToken.None));

        Assert.Contains("card is empty", ex.Message);
    }

    // FAT is case-insensitive, so a caller's spelling should match — and what goes to the firmware
    // is the card's own spelling, not the caller's.
    [Fact]
    public async Task MatchIgnoresCase_AndReturnsTheCardsSpelling()
    {
        var sd = new FakeSdCard { Cached = [File("LOG_A.BIN")] };

        Assert.Equal("LOG_A.BIN", await SdLogs.ResolveFileNameAsync(
            sd, "log_a.bin", listingIsAuthoritative: false, CancellationToken.None));
    }

    // The listing is a courtesy. If it cannot be taken, the download itself has to be the thing
    // that fails — this check must never be the reason a perfectly downloadable file is refused.
    [Fact]
    public async Task ListingFailure_LetsTheDownloadProceed()
    {
        var sd = new FakeSdCard { ListThrows = new SdCardOperationException("busy", []) };

        Assert.Equal("log_a.bin", await SdLogs.ResolveFileNameAsync(
            sd, "log_a.bin", listingIsAuthoritative: false, CancellationToken.None));
    }

    // The delete has no such later step. The firmware deletes an absent name without complaint, so
    // a listing that cannot be read leaves nothing that could ever notice — the call has to fail
    // rather than wave an unverifiable delete through (#919).
    [Fact]
    public async Task ListingFailure_FailsTheCall_WhenTheListingIsAuthoritative()
    {
        var failure = new SdCardOperationException("busy", []);
        var sd = new FakeSdCard { ListThrows = failure };

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, "log_a.bin", listingIsAuthoritative: true, CancellationToken.None));

        Assert.Same(failure, ex);
    }

    [Fact]
    public async Task Cancellation_IsNotSwallowedByTheListingGuard()
    {
        var sd = new FakeSdCard { ListThrows = new OperationCanceledException() };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, "log_a.bin", listingIsAuthoritative: false, CancellationToken.None));
    }

    // Core #1174: a file the firmware put in a bucket folder is opened only by its path in the log
    // directory, so that path is what goes to the device, whichever of the two the caller passed.
    private static SdCardFileInfo InFolder(string path) =>
        new(path[(path.LastIndexOf('/') + 1)..], null, 100) { RelativePath = path };

    [Fact]
    public async Task BareNameOfABucketFile_ResolvesToItsPath()
    {
        var sd = new FakeSdCard { Cached = [File("log_a.bin"), InFolder("P001/log_b.bin")] };

        Assert.Equal("P001/log_b.bin", await SdLogs.ResolveFileNameAsync(
            sd, "log_b.bin", listingIsAuthoritative: false, CancellationToken.None));
        Assert.Equal(0, sd.ListCalls);
    }

    [Fact]
    public async Task PathOfABucketFile_IsUsedAsIs()
    {
        var sd = new FakeSdCard { Cached = [InFolder("P001/dup.bin"), InFolder("P002/dup.bin")] };

        Assert.Equal("P002/dup.bin", await SdLogs.ResolveFileNameAsync(
            sd, "p002/DUP.bin", listingIsAuthoritative: false, CancellationToken.None));
    }

    [Fact]
    public async Task BareNameInTwoBuckets_IsRefusedAndNamesBothPaths()
    {
        var sd = new FakeSdCard
        {
            Cached = [InFolder("P001/dup.bin"), InFolder("P002/dup.bin")],
            Fresh = [InFolder("P001/dup.bin"), InFolder("P002/dup.bin")],
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, "dup.bin", listingIsAuthoritative: true, CancellationToken.None));

        Assert.Contains("More than one file", ex.Message);
        Assert.Contains("P001/dup.bin", ex.Message);
        Assert.Contains("P002/dup.bin", ex.Message);
        Assert.Equal(1, sd.ListCalls);
    }

    [Fact]
    public async Task BareNameAtTheTopAndInABucket_IsTheTopLevelFile()
    {
        // The device opens a bare name at the top of the log directory, so that is the file the
        // name means.
        var sd = new FakeSdCard { Cached = [InFolder("P001/dup.bin"), File("dup.bin")] };

        Assert.Equal("dup.bin", await SdLogs.ResolveFileNameAsync(
            sd, "dup.bin", listingIsAuthoritative: true, CancellationToken.None));
    }

    [Fact]
    public async Task NameOnNeitherListing_NamesTheFilesByTheirPaths()
    {
        var sd = new FakeSdCard { Fresh = [File("log_a.bin"), InFolder("P001/log_b.bin")] };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, "typo.bin", listingIsAuthoritative: false, CancellationToken.None));

        Assert.Contains("P001/log_b.bin", ex.Message);
    }

    /// <summary>A card as Core shows it: paired manifests are only in the full listing.</summary>
    private static FakeSdCard CardWith(string[] listed, params string[] hidden)
    {
        SdCardFileInfo[] files = [.. listed.Select(File)];
        return new FakeSdCard { Fresh = files, FreshWithManifests = [.. files, .. hidden.Select(File)] };

        static SdCardFileInfo File(string path) => new(path[(path.LastIndexOf('/') + 1)..]) { RelativePath = path };
    }

    [Theory]
    [InlineData("exp.csv", "exp.csv.mfst")]
    [InlineData("P001/exp.csv", "exp.csv.mfst")]
    [InlineData("exp-1.csv", "exp.csv.mfst")]
    public async Task ManifestOfAListedRecording_CanBeDownloadedButNotDeletedAlone(string recording, string manifest)
    {
        var sd = CardWith([recording], manifest);

        Assert.Equal(manifest, await SdLogs.ResolveFileNameAsync(
            sd, "EXP.csv.mfst", listingIsAuthoritative: false, CancellationToken.None));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, manifest, listingIsAuthoritative: true, CancellationToken.None));
        Assert.Contains($"Delete '{recording}'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestRequest_NeverResolvesToASameNamedFileInAnotherFolder()
    {
        // The root manifest is left out of Core's listing; the unrelated orphan in "sub" is in it.
        var sd = CardWith(["exp.csv", "sub/exp.csv.mfst"], "exp.csv.mfst");

        Assert.Equal("exp.csv.mfst", await SdLogs.ResolveFileNameAsync(
            sd, "exp.csv.mfst", listingIsAuthoritative: false, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, "exp.csv.mfst", listingIsAuthoritative: true, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManifestNameInTwoFolders_IsRefusedWithBothPaths(bool listingIsAuthoritative)
    {
        var sd = CardWith(["a/exp.csv", "b/exp.csv.mfst"], "a/exp.csv.mfst");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, "exp.csv.mfst", listingIsAuthoritative, CancellationToken.None));

        Assert.Contains("b/exp.csv.mfst, a/exp.csv.mfst", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestThatWasAnOrphanInTheCachedListing_IsNotDeletedOnceItsRecordingIsBack()
    {
        var sd = CardWith(["exp.csv"], "exp.csv.mfst");
        sd.Cached = [new SdCardFileInfo("exp.csv.mfst")];

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, "exp.csv.mfst", listingIsAuthoritative: true, CancellationToken.None));
    }

    [Theory]
    [InlineData(false, "Lab/exp.csv.mfst", "Lab/run1/exp.csv.mfst", "Lab/exp.csv")]
    [InlineData(false, "Lab/run1/exp.csv.mfst", "Lab/exp.csv.mfst", "Lab/exp.csv")]
    [InlineData(true, "Lab/exp.csv.mfst", "Lab/run1/exp.csv")]
    public async Task ManifestInAnotherLogDirectory_IsPairedByItsFullPath(bool deletable, params string[] listed)
    {
        // Outside DAQiFi the relative path is the file name alone, so two files can share it.
        SdCardFileInfo[] files = [.. listed.Select(p => new SdCardFileInfo(p[(p.LastIndexOf('/') + 1)..]) { ListedPath = p })];
        var resolve = SdLogs.ResolveFileNameAsync(
            new FakeSdCard { Fresh = files }, "exp.csv.mfst", listingIsAuthoritative: true, CancellationToken.None);

        if (deletable)
        {
            Assert.Equal("exp.csv.mfst", await resolve);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => resolve);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManifestWhoseRecordingIsGone_ResolvesLikeAnyListedFile(bool listingIsAuthoritative)
    {
        var sd = CardWith(["exp.csv.mfst"]);

        Assert.Equal("exp.csv.mfst", await SdLogs.ResolveFileNameAsync(
            sd, "EXP.csv.mfst", listingIsAuthoritative, CancellationToken.None));
    }

    [Fact]
    public async Task ManifestNameWithNoSuchRecording_IsRefused()
    {
        var sd = new FakeSdCard { Fresh = [new SdCardFileInfo("log_a.bin")] };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SdLogs.ResolveFileNameAsync(
                sd, "typo.bin.mfst", listingIsAuthoritative: false, CancellationToken.None));

        Assert.Contains("There is no file named 'typo.bin.mfst'", ex.Message, StringComparison.Ordinal);
    }

    private sealed class FakeSdCard : ISdCardOperations
    {
        public IReadOnlyList<SdCardFileInfo> Cached { get; set; } = [];
        public IReadOnlyList<SdCardFileInfo> Fresh { get; init; } = [];
        public IReadOnlyList<SdCardFileInfo>? FreshWithManifests { get; init; }
        public Exception? ListThrows { get; init; }
        public int ListCalls { get; private set; }

        public IReadOnlyList<SdCardFileInfo> SdCardFiles => Cached;

        public Task<IReadOnlyList<SdCardFileInfo>> GetSdCardFilesAsync(CancellationToken cancellationToken = default)
        {
            ListCalls++;
            return ListThrows is not null ? Task.FromException<IReadOnlyList<SdCardFileInfo>>(ListThrows) : Task.FromResult(Fresh);
        }

        public async Task<IReadOnlyList<SdCardFileInfo>> GetSdCardFilesWithManifestsAsync(CancellationToken cancellationToken = default)
        {
            var files = await GetSdCardFilesAsync(cancellationToken);
            return FreshWithManifests ?? files;
        }

#pragma warning disable CS0067 // the interface requires it; nothing here raises it
        public event EventHandler<LowSdSpaceWarningEventArgs>? LowSdSpaceWarning;
#pragma warning restore CS0067

        public bool IsLoggingToSdCard => false;
        public Task<SdCardStorageInfo> GetSdCardStorageAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SdCardSpaceCheckResult> CheckSdCardSpaceAsync(SdCardCaptureEstimate? plannedCapture = null, long minimumFreeBytes = SdCardSpaceCheck.DefaultMinimumFreeBytes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetSdCardMinimumFreeSpaceAsync(long bytes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SdCardRecording> StartSdCardLoggingAsync(string? fileName = null, SdCardLogFormat format = SdCardLogFormat.Protobuf, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StopSdCardLoggingAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteSdCardFileAsync(string fileName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task FormatSdCardAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SdCardCrcProtectionResult> SetSdCardCrcProtectionAsync(bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> GetSdCardCrcProtectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SdCardDownloadResult> DownloadSdCardFileAsync(string fileName, Stream destinationStream, IProgress<SdCardTransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SdCardDownloadResult> DownloadSdCardFileAsync(string fileName, IProgress<SdCardTransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void PrepareSdInterface() => throw new NotSupportedException();
        public void PrepareWifiInterface() => throw new NotSupportedException();
    }
}
