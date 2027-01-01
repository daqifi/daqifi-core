using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Daqifi.Core.Device.SdCard;
using Daqifi.Mcp.Tools;
using ModelContextProtocol;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// Contract tests for the SD-card tools with a card actually attached (#465) — the half
/// <see cref="SdCardAgentGuardTests"/> cannot reach, since those run with nothing connected.
/// </summary>
public class SdCardToolContractTests
{
    [Fact]
    public async Task ListSdFiles_OnAnEmptyCard_ReturnsAnEmptyListRatherThanFailing()
    {
        // Documented contract: an empty list always means an empty card. A device that could not
        // answer raises instead, so an agent can trust the difference.
        var (agent, _) = AgentHarness.WithConnectedDevice();

        var listing = await agent.SdLogs.ListSdFilesAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.Equal(0, listing.FileCount);
        Assert.Empty(listing.Files);
    }

    [Fact]
    public async Task ListSdFiles_ReportsWhatTheCardStatesAndNullsWhatItDoesNot()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        var created = new DateTime(2026, 8, 13, 9, 30, 0, DateTimeKind.Utc);
        device.SdFiles.Add(new SdCardFileInfo("log_a.bin", created, sizeInBytes: 0));
        device.SdFiles.Add(new SdCardFileInfo("log_b.bin"));

        var listing = await agent.SdLogs.ListSdFilesAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.Equal(2, listing.FileCount);

        // A size of 0 is a real (empty) file; only an unknown size is null. Collapsing the two
        // would have an agent skip a file that exists.
        var a = listing.Files.Single(f => f.FileName == "log_a.bin");
        Assert.Equal(0, a.SizeBytes);
        Assert.Equal(created, a.CreatedDate);

        var b = listing.Files.Single(f => f.FileName == "log_b.bin");
        Assert.Null(b.SizeBytes);
        Assert.Null(b.CreatedDate);
    }

    [Fact]
    public async Task ListSdFiles_ReportsEachFilesPathInTheLogDirectory()
    {
        // Core #1174: a file in a bucket folder is downloaded and deleted by its path, so the
        // listing has to say what that path is.
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFiles.Add(new SdCardFileInfo("log_a.bin"));
        device.SdFiles.Add(new SdCardFileInfo("log_b.bin") { RelativePath = "P001/log_b.bin" });

        var listing = await agent.SdLogs.ListSdFilesAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.Equal(new[] { "log_a.bin", "P001/log_b.bin" }, listing.Files.Select(f => f.Path));
        Assert.Equal(new[] { "log_a.bin", "log_b.bin" }, listing.Files.Select(f => f.FileName));
    }

    [Theory]
    [InlineData("P001/x.bin")]
    [InlineData("logs/old.bin")]
    public async Task ListedPath_CanBeDownloadedAndDeleted(string path)
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFiles.Add(new SdCardFileInfo(Path.GetFileName(path)) { RelativePath = path });
        var listing = await agent.SdLogs.ListSdFilesAsync(AgentHarness.DeviceId, CancellationToken.None);
        var listedPath = Assert.Single(listing.Files).Path;

        var download = await agent.SdLogs.DownloadSdFileAsync(AgentHarness.DeviceId, listedPath, false, CancellationToken.None);
        var deletion = await agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, listedPath, CancellationToken.None);

        Assert.Equal(path, download.FileName);
        Assert.Equal(path, Assert.Single(device.DownloadedFiles));
        Assert.Equal(path, deletion.FileName);
        Assert.Equal(path, Assert.Single(device.DeletedFiles));
        Assert.Empty(device.SdFiles);
    }

    [Fact]
    public async Task AmbiguousName_RequiresAPathAndOnlyTheChosenBucketIsAffected()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        const string first = "P001/dup.bin";
        const string second = "P002/dup.bin";
        device.SdFiles.Add(new SdCardFileInfo("dup.bin") { RelativePath = first });
        device.SdFiles.Add(new SdCardFileInfo("dup.bin") { RelativePath = second });

        var downloadError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.DownloadSdFileAsync(AgentHarness.DeviceId, "dup.bin", false, CancellationToken.None));
        var deleteError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, "dup.bin", CancellationToken.None));

        foreach (var error in new[] { downloadError, deleteError })
        {
            Assert.Contains(first, error.Message);
            Assert.Contains(second, error.Message);
        }
        Assert.Empty(device.DownloadedFiles);
        Assert.Empty(device.DeletedFiles);

        await agent.SdLogs.DownloadSdFileAsync(AgentHarness.DeviceId, second, false, CancellationToken.None);
        await agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, second, CancellationToken.None);

        Assert.Equal(second, Assert.Single(device.DownloadedFiles));
        Assert.Equal(second, Assert.Single(device.DeletedFiles));
        Assert.Equal(first, Assert.Single(device.SdFiles).RelativePath);
    }

    [Fact]
    public async Task AValidLeafCannotSelectAnUnsafePathFromTheCard()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFiles.Add(new SdCardFileInfo("x.bin") { RelativePath = "../x.bin" });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.DownloadSdFileAsync(AgentHarness.DeviceId, "x.bin", false, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, "x.bin", CancellationToken.None));

        Assert.Empty(device.DownloadedFiles);
        Assert.Empty(device.DeletedFiles);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("storage")]
    public async Task ABusyCard_IsReportedAsSomethingTheAgentCanActOn(string tool)
    {
        // Core's message says the card is busy; only this layer knows the next step is a tool call.
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFailure = new SdCardBusyException(new[] { "busy" });

        Task Call() => tool == "list"
            ? agent.SdLogs.ListSdFilesAsync(AgentHarness.DeviceId, CancellationToken.None)
            : agent.SdLogs.GetSdStorageAsync(AgentHarness.DeviceId, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(Call);

        Assert.Contains("stop_sd_logging", ex.Message);
        // The original is kept, so the raw device response is still available for diagnosis.
        Assert.IsType<SdCardBusyException>(ex.InnerException);
    }

    [Fact]
    public async Task ACardHeldByAnAbandonedDownload_KeepsCoresReconnectAdvice()
    {
        // Core raises the same type for this as for a running log, but only a reconnect clears it.
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFailure = new SdCardBusyException("Reconnect the device before retrying.");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.ListSdFilesAsync(AgentHarness.DeviceId, CancellationToken.None));

        Assert.Contains("Reconnect the device before retrying.", ex.Message);
    }

    [Fact]
    public async Task AnEmptyTransfer_ExplainsTheStreamingInteractionThatCausesIt()
    {
        // A live stream collapses the device's SD buffer, and the symptom (an empty transfer)
        // gives no hint of the cause — so the tool has to supply it.
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFailure = new SdCardEmptyTransferException("log_a.bin", listedSizeInBytes: 4096);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.ListSdFilesAsync(AgentHarness.DeviceId, CancellationToken.None));

        Assert.Contains("streaming", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<SdCardEmptyTransferException>(ex.InnerException);
    }

    [Fact]
    public async Task AnUnrecognizedCardFailure_IsLeftExactlyAsCoreRaisedIt()
    {
        // Only the two failures with an MCP-specific next step are rewritten; rewriting the rest
        // would replace messages that are already written for a human.
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFailure = new TimeoutException("the device stopped answering");

        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => agent.SdLogs.ListSdFilesAsync(AgentHarness.DeviceId, CancellationToken.None));

        Assert.Equal("the device stopped answering", ex.Message);
    }

    [Fact]
    public async Task GetSdStorage_ReportsUsedSpaceAndFreePercent()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdStorage = new SdCardStorageInfo { FreeBytes = 333, TotalBytes = 1000 };

        var report = await agent.SdLogs.GetSdStorageAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.Equal(333, report.FreeBytes);
        Assert.Equal(667, report.UsedBytes);
        Assert.Equal(1000, report.TotalBytes);
        Assert.Equal(33.3, report.FreePercent);
    }

    [Fact]
    public async Task GetSdStorage_OnACardReportingNoCapacity_ReportsZeroPercentRatherThanDividingByIt()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdStorage = new SdCardStorageInfo { FreeBytes = 0, TotalBytes = 0 };

        var report = await agent.SdLogs.GetSdStorageAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.Equal(0, report.FreePercent);
    }

    [Fact]
    public async Task StartSdLogging_PassesTheFormatAndReportsTheNameTheDeviceChose()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(AgentHarness.DeviceId, new[] { 0, 1 });
        await agent.SetSampleRateAsync(AgentHarness.DeviceId, 500);

        var result = await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, fileName: null, WireSdLogFormat.Csv, CancellationToken.None);

        Assert.Equal(SdCardLogFormat.Csv, device.StartedSession!.Format);
        Assert.Equal(WireSdLogFormat.Csv, result.Format);
        // Core owns the naming convention, so the tool must report what came back rather than a
        // name it guessed — the two used to be generated independently.
        Assert.Equal(device.StartedSession.FileName, result.FileName);
        Assert.Equal(500, result.SampleRateHz);
        Assert.Equal(new[] { 0, 1 }, result.EnabledAnalogChannels);
    }

    [Fact]
    public async Task StartSdLogging_WithARateTheChannelSetCannotSustain_RefusesRatherThanRecordNothing()
    {
        // The firmware answers an over-cap rate by refusing and recording zero samples, silently.
        // This is the last point before the wire where an agent can be told.
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.ConfigureAnalogChannelsAsync(AgentHarness.DeviceId, new[] { 0 });
        await agent.SetSampleRateAsync(AgentHarness.DeviceId, 20_000);

        // The cap moves under the live rate without any tool call re-validating it — which is the
        // only way an over-cap rate survives to this point: set_sample_rate refuses one,
        // configure_analog_channels lowers one, and configure_digital_channels leaves Core's
        // analog-only cap where it was.
        device.CapForEnabledAnalogCount = _ => 1_000;
        await device.ReadCapabilityDocumentAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, "log.bin", WireSdLogFormat.Protobuf, CancellationToken.None));

        Assert.Contains("set_sample_rate", ex.Message);
        Assert.Null(device.StartedSession);
    }

    // Firmware before 3.10.0 empties a file of that name and says nothing. The tool is annotated as
    // not destructive, so no client asks the user first.
    [Theory]
    [InlineData("test.bin", "test.bin")]
    [InlineData("TEST.bin", "test.bin")]
    // The device picks the folder when the first one is full.
    [InlineData("test.bin", "P001/test.bin")]
    // When a log gets too large, it goes on in test-1.bin, and that replaces a file too.
    [InlineData("test.bin", "test-1.bin")]
    [InlineData("TEST.bin", "P001/test-9999.bin")]
    [InlineData("test", "test-2")]
    // To the file system of the board a backslash is a separator too.
    [InlineData("\\test.bin", "test.bin")]
    public async Task StartSdLogging_WithTheNameOfAFileOnTheCard_IsRefusedAndSaysWhatToDo(string name, string onTheCard)
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFiles.Add(new SdCardFileInfo(Path.GetFileName(onTheCard)) { RelativePath = onTheCard });

        var ex = await Record.ExceptionAsync(
            () => agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, name, WireSdLogFormat.Protobuf, CancellationToken.None));

        Assert.Null(device.StartedSession);
        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains($"'{onTheCard}'", ex.Message);
        Assert.Contains("another fileName", ex.Message);
        Assert.Contains("delete_sd_file", ex.Message);
    }

    // The file system of the board drops these characters, so the first four names are test.bin there,
    // and the log "data." goes on in "data-1.", which is data-1.
    [Theory]
    [InlineData("test.bin.", "test.bin")]
    [InlineData("test.bin ", "test.bin")]
    [InlineData("test.bin/", "test.bin")]
    [InlineData("test.bin\t2", "test.bin")]
    [InlineData("data.", "data-1")]
    public async Task StartSdLogging_WithANameThatTheBoardShortens_IsRefused(string name, string onTheCard)
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFiles.Add(new SdCardFileInfo(onTheCard));

        var ex = await Record.ExceptionAsync(
            () => agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, name, WireSdLogFormat.Protobuf, CancellationToken.None));

        Assert.Null(device.StartedSession);
        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("was not started", ex.Message);
    }

    [Theory]
    [InlineData("run 1.2.bin", "run 1.bin")]
    // A date is no part number: a log has at most 9999 parts.
    [InlineData("test.bin", "test-20261101.bin")]
    [InlineData("test.bin", "test-01.bin")]
    [InlineData("test.bin", "test-1.csv")]
    [InlineData("test.bin", "test2.bin")]
    [InlineData("test-1.bin", "test.bin")]
    public async Task StartSdLogging_BesideAFileThatTheLogCannotReplace_Starts(string name, string onTheCard)
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFiles.Add(new SdCardFileInfo(onTheCard));

        await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, name, WireSdLogFormat.Protobuf, CancellationToken.None);

        Assert.Equal(name, device.StartedSession?.FileName);
    }

    [Theory]
    [InlineData(WireSdLogFormat.Protobuf, ".bin")]
    [InlineData(WireSdLogFormat.Json, ".json")]
    [InlineData(WireSdLogFormat.Csv, ".csv")]
    public async Task StartSdLogging_WithoutAName_StartsWithTheDateAndTime(WireSdLogFormat format, string extension)
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SetTimeProviderForTesting(new ClockAt(new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.Zero)));

        var result = await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, null, format, CancellationToken.None);

        Assert.Equal("log_20261101_013000" + extension, device.StartedSession?.FileName);
        Assert.Equal("log_20261101_013000" + extension, result.FileName);
    }

    // The clock goes back at the end of summer time, or the card was in another board.
    [Fact]
    public async Task StartSdLogging_WithoutAName_TakesATimeThatIsNotOnTheCard()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SetTimeProviderForTesting(new ClockAt(new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.Zero)));
        device.SdFiles.Add(new SdCardFileInfo("log_20261101_013000.bin"));
        device.SdFiles.Add(new SdCardFileInfo("log_20261101_013001-1.bin") { RelativePath = "P001/log_20261101_013001-1.bin" });

        var result = await agent.SdLogs.StartLoggingAsync(
            AgentHarness.DeviceId, null, WireSdLogFormat.Protobuf, CancellationToken.None);

        Assert.Equal("log_20261101_013002.bin", device.StartedSession?.FileName);
        Assert.Equal("log_20261101_013002.bin", result.FileName);
    }

    [Theory]
    [InlineData("test.bin")]
    [InlineData(null)]
    public async Task StartSdLogging_WhenTheCardCannotBeListed_IsRefused(string? name)
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFailure = new SdCardListIncompleteException(Array.Empty<string>());

        await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, name, WireSdLogFormat.Protobuf, CancellationToken.None));

        Assert.Null(device.StartedSession);
    }

    // "Log overnight": without these the assistant reports a success, and the user closes it.
    [Fact]
    public async Task StartSdLogging_SaysWhenTheLogEnds()
    {
        var (agent, _) = AgentHarness.WithConnectedDevice();

        var result = await agent.SdLogs.StartLoggingAsync(
            AgentHarness.DeviceId, null, WireSdLogFormat.Protobuf, CancellationToken.None);

        Assert.Contains("when this server closes", JsonSerializer.Serialize(result));
        Assert.Contains("when this server closes", ToolDescription(nameof(DaqifiTools.StartSdLogging)));
    }

    // Core sends no stop when a connection ends.
    [Fact]
    public async Task DisconnectDevice_DuringALog_SaysThatTheBoardGoesOn()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, null, WireSdLogFormat.Protobuf, CancellationToken.None);

        var result = await agent.DisconnectAsync(AgentHarness.DeviceId);

        Assert.True(((ISdCardOperations)device).IsLoggingToSdCard);
        Assert.Contains("goes on recording", JsonSerializer.Serialize(result));
        Assert.Contains("goes on recording", ToolDescription(nameof(DaqifiTools.DisconnectDevice)));
    }

    [Fact]
    public async Task DisconnectDevice_WithoutALog_SaysNothingAboutOne()
    {
        var (agent, _) = AgentHarness.WithConnectedDevice();

        var result = await agent.DisconnectAsync(AgentHarness.DeviceId);

        Assert.DoesNotContain("recording", JsonSerializer.Serialize(result));
    }

    private sealed class ClockAt(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static string ToolDescription(string method) =>
        typeof(DaqifiTools).GetMethod(method)!.GetCustomAttribute<DescriptionAttribute>()!.Description;

    [Fact]
    public async Task StopSdLogging_EndsTheSessionAndTheStatusSaysSo()
    {
        var (agent, _) = AgentHarness.WithConnectedDevice();
        await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, "log.bin", WireSdLogFormat.Protobuf, CancellationToken.None);
        Assert.True(agent.GetStatus(AgentHarness.DeviceId).LoggingToSdCard);

        var result = await agent.SdLogs.StopLoggingAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.Equal(AgentHarness.DeviceId, result.DeviceId);
        Assert.False(result.LoggingToSdCard);
        Assert.Null(result.Note);
        Assert.False(agent.GetStatus(AgentHarness.DeviceId).LoggingToSdCard);
    }

    [Fact]
    public async Task StopSdLogging_AfterAnotherProgramTookTheBoard_SaysThatTheLogEndedEarlier()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, "log.bin", WireSdLogFormat.Protobuf, CancellationToken.None);
        device.LogWasTakenOver = true;

        var result = await agent.SdLogs.StopLoggingAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.False(result.LoggingToSdCard);
        Assert.Contains("ended earlier", result.Note);
    }

    /// <summary>The counters are those of a board whose card had write errors, and of one without.</summary>
    [Theory]
    [InlineData(105916, 16776, 15, true)]
    [InlineData(3864, 863, 0, true)]
    [InlineData(106824, 0, 0, false)]
    public async Task StopSdLogging_SaysWhatDidNotReachTheCard(int streamed, int dropped, int errors, bool says)
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, "log.bin", WireSdLogFormat.Protobuf, CancellationToken.None);
        device.StreamStatsAnswer =
            [$"TotalBytesStreamed={streamed}", $"SdDroppedBytes={dropped}", $"SdWriteErrors={errors}"];

        var result = await agent.SdLogs.StopLoggingAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.False(result.LoggingToSdCard);
        if (says)
        {
            Assert.Contains($"could not write {dropped} of {streamed} bytes", result.Note);
        }
        else
        {
            Assert.Null(result.Note);
        }
    }

    [Fact]
    public async Task StopSdLogging_WhenTheBoardGivesNoTotal_SaysHowMuchIsLost()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, "log.bin", WireSdLogFormat.Protobuf, CancellationToken.None);
        device.StreamStatsAnswer = ["SdDroppedBytes=863"];

        var result = await agent.SdLogs.StopLoggingAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.Contains("could not write 863 bytes of this log", result.Note);
    }

    [Fact]
    public async Task StopSdLogging_AfterTheBoardLostItsCard_SaysThatTheLogIsShort()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, "log.bin", WireSdLogFormat.Protobuf, CancellationToken.None);
        device.LogEndedByTheBoard = true;

        var result = await agent.SdLogs.StopLoggingAsync(AgentHarness.DeviceId, CancellationToken.None);
        var again = await agent.SdLogs.StopLoggingAsync(AgentHarness.DeviceId, CancellationToken.None);

        Assert.False(result.LoggingToSdCard);
        Assert.Contains("stopped recording to the SD card before this stop", result.Note);
        Assert.Null(again.Note);
    }

    [Fact]
    public async Task StartSdLogging_IsRefusedInReadOnlyMode()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice(readOnly: true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, "log.bin", WireSdLogFormat.Protobuf, CancellationToken.None));

        Assert.Contains("read-only", ex.Message);
        Assert.Null(device.StartedSession);
    }

    [Fact]
    public async Task StopSdLogging_IsRefusedInReadOnlyMode_AndTheRecordingKeepsRunning()
    {
        // A recording this server did not start (the device's own, or an earlier session's) is
        // what a read-only server must leave alone, and starting from one is what lets a stop
        // that reached the card show up here.
        var (agent, device) = AgentHarness.WithConnectedDevice(readOnly: true);
        var card = (ISdCardOperations)device;
        await card.StartSdCardLoggingAsync(
            "log.bin", SdCardLogFormat.Protobuf, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.StopLoggingAsync(AgentHarness.DeviceId, CancellationToken.None));

        Assert.Contains("read-only", ex.Message);
        Assert.True(card.IsLoggingToSdCard);
    }

    // #919: the firmware deletes a name that is not on the card without complaint, and the result
    // record says only which name was asked for — so a model handed "the old log" with one
    // character wrong was told the file was gone while it was still there. The listing is the only
    // thing on this device that knows better, and delete_sd_file was the one tool not asking it.
    [Fact]
    public async Task DeleteSdFile_ForANameTheCardDoesNotHave_IsRefusedAndNamesWhatIsThere()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFiles.Add(new SdCardFileInfo("log_20261103_204314.bin"));
        device.SdFiles.Add(new SdCardFileInfo("log_20261103_210512.bin"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, "no_such_file.bin", CancellationToken.None));

        Assert.Contains("no file named 'no_such_file.bin'", ex.Message);
        Assert.Contains("log_20261103_204314.bin", ex.Message);
        Assert.Contains("log_20261103_210512.bin", ex.Message);

        // The refusal has to stop short of the wire, and both files have to still be there.
        Assert.Empty(device.DeletedFiles);
        Assert.Equal(2, device.SdFiles.Count);
    }

    [Fact]
    public async Task DeleteSdFile_OnAnEmptyCard_SaysTheCardIsEmptyRatherThanReportingASuccess()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, "log_a.bin", CancellationToken.None));

        Assert.Contains("card is empty", ex.Message);
        Assert.Empty(device.DeletedFiles);
    }

    [Fact]
    public async Task DeleteSdFile_ForAFileThatIsThere_DeletesItAndReportsTheCardsOwnSpelling()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFiles.Add(new SdCardFileInfo("LOG_A.BIN"));
        device.SdFiles.Add(new SdCardFileInfo("log_b.bin"));

        // FAT is case-insensitive, so the caller's spelling matches; what goes to the firmware is
        // the card's own.
        var result = await agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, "log_a.bin", CancellationToken.None);

        Assert.Equal("LOG_A.BIN", result.FileName);
        Assert.Equal(AgentHarness.DeviceId, result.DeviceId);
        Assert.Equal(new[] { "LOG_A.BIN" }, device.DeletedFiles);
        Assert.Equal(new[] { "log_b.bin" }, device.SdFiles.Select(f => f.FileName));
    }

    // A listing that cannot be read is where the delete differs from the download: the download's
    // own transfer would fail loudly, this would not, so an unverifiable delete is refused.
    [Fact]
    public async Task DeleteSdFile_WhenTheCardWillNotList_RefusesRatherThanDeleteUnverified()
    {
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.SdFailure = new SdCardBusyException(new[] { "busy" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, "log_a.bin", CancellationToken.None));

        Assert.Contains("stop_sd_logging", ex.Message);
        Assert.IsType<SdCardBusyException>(ex.InnerException);
        Assert.Empty(device.DeletedFiles);
    }

    [Fact]
    public async Task DeleteSdFile_InReadOnlyMode_IsRefusedBeforeTheCardIsEvenListed()
    {
        // The permission refusal must win over everything below it: a read-only server that first
        // answered "there is no file named ..." would be telling the caller to fix the wrong thing.
        var (agent, device) = AgentHarness.WithConnectedDevice(readOnly: true);
        device.SdFiles.Add(new SdCardFileInfo("log_a.bin"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.SdLogs.DeleteSdFileAsync(AgentHarness.DeviceId, "log_a.bin", CancellationToken.None));

        Assert.Contains("read-only", ex.Message);
        Assert.Empty(device.DeletedFiles);
        Assert.Single(device.SdFiles);
    }

    [Fact]
    public async Task ShutdownAsync_StopsALiveRecordingBeforeReleasingTheDevice()
    {
        // A serial port released with the card still recording leaves the device writing to a log
        // nothing will ever close.
        var (agent, device) = AgentHarness.WithConnectedDevice();
        await agent.SdLogs.StartLoggingAsync(AgentHarness.DeviceId, "log.bin", WireSdLogFormat.Protobuf, CancellationToken.None);

        await agent.ShutdownAsync();

        Assert.False(((ISdCardOperations)device).IsLoggingToSdCard);
        Assert.Empty(agent.ListConnected().Devices);
    }
}

/// <summary>
/// The tool wrapper itself: <see cref="DaqifiTools"/> exists to turn the agent's exceptions into
/// something the model can read, and that translation had no tests of its own.
/// </summary>
public class ToolErrorTranslationTests
{
    [Fact]
    public void ASynchronousToolFailure_ReachesTheModelAsItsOwnMessage()
    {
        var agent = new DaqifiAgent(new ServerOptions());

        var ex = Assert.Throws<McpException>(() => DaqifiTools.GetDeviceStatus(agent, "serial:NOPE"));

        // Not a generic "An error occurred": the whole point is that "call connect_device first"
        // survives the trip to the model. The original failure stays attached so a host that
        // logs the exception still has the cause.
        Assert.Contains("connect_device", ex.Message);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public async Task AnAsynchronousToolFailure_ReachesTheModelAsItsOwnMessage()
    {
        var agent = new DaqifiAgent(new ServerOptions());

        var ex = await Assert.ThrowsAsync<McpException>(
            () => DaqifiTools.SetSampleRate(agent, "serial:NOPE", 100));

        Assert.Contains("not connected", ex.Message);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public async Task ACoreArgumentFailure_IsTranslatedToo()
    {
        // Core's own exception types are not McpException, and an untranslated one is what the
        // model sees as an opaque failure.
        var (agent, _) = AgentHarness.WithConnectedDevice();

        var ex = await Assert.ThrowsAsync<McpException>(
            () => DaqifiTools.SetPwmOutput(agent, AgentHarness.DeviceId, channel: 1, dutyCyclePercent: 50));

        Assert.Contains("does not support PWM", ex.Message);
        Assert.IsType<ArgumentException>(ex.InnerException);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task PwmDutyOutsideRange_NamesDisablePwmAndKeepsTheCause(int dutyCyclePercent)
    {
        // Core rejects a duty outside 1-100 with ArgumentOutOfRangeException whose message says
        // "SetPwmEnabled(channel, false)". Guard used to forward that text, so the model was
        // told to call an SDK method it has no tool for.
        var (agent, device) = AgentHarness.WithConnectedDevice();
        device.ClearSent();

        var ex = await Assert.ThrowsAsync<McpException>(
            () => DaqifiTools.SetPwmOutput(
                agent, AgentHarness.DeviceId, channel: 4, dutyCyclePercent: dutyCyclePercent));

        Assert.Contains("disable_pwm_output", ex.Message);
        Assert.DoesNotContain("SetPwmEnabled", ex.Message);

        var rewritten = Assert.IsType<InvalidOperationException>(ex.InnerException);
        var core = Assert.IsType<ArgumentOutOfRangeException>(rewritten.InnerException);
        Assert.Contains("SetPwmEnabled", core.Message);
        Assert.Empty(device.Sent);
    }

    [Fact]
    public async Task PwmFrequencyOutsideRange_IsNotRewrittenAsADutyError()
    {
        // The duty rewrite must stay scoped to the duty check: a different out-of-range
        // argument on the same tool call still reaches the model as Core's own message.
        var (agent, _) = AgentHarness.WithConnectedDevice();

        var ex = await Assert.ThrowsAsync<McpException>(
            () => DaqifiTools.SetPwmOutput(
                agent, AgentHarness.DeviceId, channel: 4, dutyCyclePercent: 50, frequencyHz: 5));

        // The message names the device's minimum (the fixed 6 Hz here, with no capability
        // document), which is what set_pwm_output's frequency description promises (#958).
        Assert.Contains("PWM frequency must be 6-50000 Hz", ex.Message);
        Assert.DoesNotContain("disable_pwm_output", ex.Message);
        var core = Assert.IsType<ArgumentOutOfRangeException>(ex.InnerException);
        Assert.Equal("frequencyHz", core.ParamName);
    }

    [Fact]
    public async Task Cancellation_IsNotDisguisedAsAToolError()
    {
        // A cancelled call is the host giving up, not the device failing; reporting it as an
        // McpException would have the model retry something that was never broken.
        var (agent, _) = AgentHarness.WithConnectedDevice();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => DaqifiTools.StopSdLogging(agent, AgentHarness.DeviceId, cts.Token));
    }

    [Fact]
    public async Task ASuccessfulToolCall_IsNotWrappedAtAll()
    {
        var (agent, _) = AgentHarness.WithConnectedDevice();

        var result = await DaqifiTools.ConfigureAnalogChannels(agent, AgentHarness.DeviceId, new[] { 0, 1 });

        Assert.Equal(new[] { 0, 1 }, result.EnabledAnalogChannels);
    }
}
