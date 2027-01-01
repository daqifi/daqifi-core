using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Firmware;
using Daqifi.Core.Tests.TestSupport;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

public partial class SdCardOperationsTests
{
    [Fact]
    public async Task GetSdCardFilesAsync_OverUsb_SendsTheListingBetweenTheBusSwitchAndItsRestore()
    {
        // One ordered list for everything a listing puts on the wire over USB: the defensive stop
        // even though nothing is streaming (#118), LAN dropped to free the shared SPI bus, the
        // listing, and the bus handed back with LAN restored afterwards.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "Daqifi/log_20240115_103000.bin" };
        device.Connect();
        Assert.False(device.IsStreaming);

        await device.GetSdCardFilesAsync();

        Assert.Equal(
            new[]
            {
                "SYSTem:StopStreamData",
                // The error queue read empty, so the queue reply ending the exchange is its own (#1145).
                "SYSTem:ERRor?",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STORage:SD:LIST?",
                "SYSTem:ERRor?",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:COMMunicate:LAN:ENAbled 1",
            },
            Sent(device));
        Assert.Equal("log_20240115_103000.bin", Assert.Single(device.SdCardFiles).FileName);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_ParsesResponseCorrectly()
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "Daqifi/log_20240115_103000.bin",
            "Daqifi/data.bin"
        };
        device.Connect();

        // Act
        var files = await device.GetSdCardFilesAsync();

        // Assert
        Assert.Equal(2, files.Count);
        Assert.Equal("log_20240115_103000.bin", files[0].FileName);
        Assert.Equal(new DateTime(2024, 1, 15, 10, 30, 0), files[0].CreatedDate);
        Assert.Equal("data.bin", files[1].FileName);
        Assert.Null(files[1].CreatedDate);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_FilenamesStartingWithErrorAreNotMisclassified()
    {
        // Regression for #190 covering BOTH bug locations:
        //   - IsNonResultLine in DaqifiStreamingDevice (the LIST? response classifier)
        //   - SdCardFileListParser.ParseFileList (the per-line parser; bare "ERROR" check)
        // Pre-fix, both used a bare "ERROR" StartsWith check that
        // false-positived on legit SD filenames. Tightened to require
        // ERROR followed by ":"/" "/"!"/tab/end-of-line.
        //
        // Cover both path shapes the firmware may emit:
        //   - prefixed: "Daqifi/error_log.csv"
        //   - bare: "error_log.csv" (no Daqifi/ prefix)
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "Daqifi/error_log.csv",
            "Daqifi/Errors_summary.bin",
            "error_log.csv",
            "Errors_summary.bin",
            "ERROR_archive.bin",
            "Daqifi/normal.bin",
        };
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        var names = files.Select(f => f.FileName).ToList();
        Assert.Contains("error_log.csv", names);
        Assert.Contains("Errors_summary.bin", names);
        Assert.Contains("ERROR_archive.bin", names);
        Assert.Contains("normal.bin", names);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_OnlyErrorPrefixedFilenames_AllSurvive()
    {
        // Edge case explicitly called out by Qodo on PR #195: a
        // listing consisting SOLELY of error*-prefixed filenames
        // (no normal.bin to act as a sanity anchor) must round-trip
        // every entry. Pre-fix, the entire response would have parsed
        // as zero files.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "error_log.csv",
            "errors.bin",
            "Erroneous_data.bin",
        };
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Equal(3, files.Count);
        var names = files.Select(f => f.FileName).ToList();
        Assert.Contains("error_log.csv", names);
        Assert.Contains("errors.bin", names);
        Assert.Contains("Erroneous_data.bin", names);
    }

    [Theory]
    [InlineData("**ERROR: -200, Execution error")]
    [InlineData("**Error: bad")]
    [InlineData("ERROR: -100, Bad command")]
    [InlineData("Error !! Generic firmware status")]
    [InlineData("Error!! No space firmware status")]
    [InlineData("ERROR")]
    [InlineData("error\tsomething")]
    public async Task GetSdCardFilesAsync_RealErrorLinesStillSkipped(string errorLine)
    {
        // Confirm the tightening didn't go too far — real error
        // lines still classify as non-result and don't end up
        // misinterpreted as filenames.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "Daqifi/normal.bin",
            errorLine,
        };
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Single(files);
        Assert.Equal("normal.bin", files[0].FileName);
    }

    [Theory]
    [InlineData("error!log.bin")]
    [InlineData("Daqifi/error!log.bin")]
    [InlineData("Erroneous!data.bin")]
    public async Task GetSdCardFilesAsync_FilenamesWithSingleBangSurvive(string filename)
    {
        // Regression: a single '!' immediately after "error" is ambiguous
        // (could be a filename like "error!log.bin"). The classifier must
        // require '!!' to treat as an error/status line so legitimate
        // filenames aren't dropped from listings. Filename validation
        // already permits '!' in SD filenames.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "Daqifi/normal.bin",
            filename,
        };
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        var names = files.Select(f => f.FileName).ToList();
        Assert.Equal(2, names.Count);
        Assert.Contains("normal.bin", names);
        // Mirror production normalization: strip the Daqifi/ prefix then keep
        // the basename. Split on '/' explicitly (not Path.GetFileName) — the
        // device protocol uses forward slashes, and Path.GetFileName treats
        // '\\' as a separator on Windows but not on Linux/macOS, which would
        // make this expectation OS-dependent if a future case used '\\'.
        const string daqifiPrefix = "Daqifi/";
        var expected = filename.StartsWith(daqifiPrefix, StringComparison.OrdinalIgnoreCase)
            ? filename.Substring(daqifiPrefix.Length)
            : filename;
        var lastSlash = expected.LastIndexOf('/');
        if (lastSlash >= 0)
        {
            expected = expected.Substring(lastSlash + 1);
        }
        Assert.Contains(expected, names);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_HonorsCancellationDuringSettleDelay()
    {
        // Regression for #221: the SD interface settle wait used Thread.Sleep,
        // which ignored the CancellationToken. After the fix the wait is
        // await Task.Delay(..., ct), so cancelling while the operation is
        // suspended in the delay must propagate as OperationCanceledException.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        // This test cancels while the operation is suspended in the settle wait, so it needs
        // a real window to suspend in rather than the double's default of none.
        device.SettleDelay = TestableSdCardStreamingDevice.RealSettleDelay;
        device.CannedTextResponse = new List<string> { "Daqifi/test.bin" };
        device.Connect();

        using var cts = new CancellationTokenSource();

        // The sync portion of GetSdCardFilesAsync runs through the setup
        // lambda's PrepareSdInterface and suspends at Task.Delay(..., ct).
        // Once it returns a pending task, we cancel synchronously: Task.Delay
        // observes the cancellation immediately. Under the old Thread.Sleep
        // code the cancel would be ignored and the call would complete
        // normally — no OperationCanceledException would be thrown.
        var opTask = device.GetSdCardFilesAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opTask);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenCancelledDuringTheSettleDelay_StillRestoresTheLanInterface()
    {
        // By the time the settle wait is cancelled the prepare phase has already switched the
        // bus, so the exchange unwinds with the device sitting on the SD card. The restore has
        // to happen anyway — which is why it is a phase the exchange owns and runs from its own
        // try/finally, rather than a step tacked on to the end of a successful exchange (#407).
        var device = new TestableSdCardStreamingDevice("TestDevice");
        // This test cancels while the operation is suspended in the settle wait, so it needs
        // a real window to suspend in rather than the double's default of none.
        device.SettleDelay = TestableSdCardStreamingDevice.RealSettleDelay;
        device.CannedTextResponse = new List<string> { "Daqifi/test.bin" };
        device.Connect();

        using var cts = new CancellationTokenSource();
        var opTask = device.GetSdCardFilesAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opTask);

        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Contains("SYSTem:STORage:SD:ENAble 0", sentCommands);       // DisableStorageSd
        Assert.Contains("SYSTem:COMMunicate:LAN:ENAbled 1", sentCommands); // EnableNetworkLan
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_HonorsCancellationDuringSettleDelay()
    {
        // Regression for #221 — symmetric with GetSdCardFilesAsync above.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        // This test cancels while the operation is suspended in the settle wait, so it needs
        // a real window to suspend in rather than the double's default of none.
        device.SettleDelay = TestableSdCardStreamingDevice.RealSettleDelay;
        device.CannedTextResponse = new List<string> { "Daqifi/other.bin" };
        device.Connect();

        using var cts = new CancellationTokenSource();
        var opTask = device.DeleteSdCardFileAsync("data.bin", cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opTask);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_SendsCorrectCommandSequence()
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.0" });
        device.Connect();

        // Act
        await device.StartSdCardLoggingAsync("mylog.bin");

        // Assert
        // The error queue is read before the sequence, before the start and after it. This device
        // has described no channels, so there is no digital port enable to send (#1100).
        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Equal(
            new[]
            {
                "SYSTem:ERRor?",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STReam:INTerface 2",
                "SYSTem:STORage:SD:FILE \"mylog.bin\"",
                "SYSTem:STReam:FORmat 0",
                "SYSTem:ERRor?",
                "SYSTem:StartStreamData 100",
                "SYSTem:ERRor?",
            },
            sentCommands);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_DeviceRefusesTheStart_ThrowsAndIsNotLogging()
    {
        // #1086, through the device's own error-queue drain and session: the refusal reaches the
        // caller as a typed exception, and the device does not report a recording.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.0" });
        device.AfterSend = data =>
        {
            if (data.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
            {
                device.QueuedErrors.Enqueue("-200,\"Execution error\"");
            }
        };
        device.Connect();

        var refused = await Assert.ThrowsAsync<SdCardLogStartRefusedException>(
            () => device.StartSdCardLoggingAsync("exists.bin"));

        Assert.Equal("exists.bin", refused.FileName);
        Assert.Equal(new[] { "-200,\"Execution error\"" }, refused.RawDeviceResponse);
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
        Assert.Contains("SYSTem:StopStreamData", device.SentMessages.Select(m => m.Data));

        // The first query after the start waits out the device's own wait for the card.
        Assert.Equal(TimeSpan.FromSeconds(15), device.ErrorQueryResponseTimeouts[2]);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_OverNonUsbConnection_ThrowsRequiresUsb()
    {
        // Arrange — use a device that reports IsUsbConnection = false
        var device = new TestableNonUsbStreamingDevice("TestDevice");
        device.Connect();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardRequiresUsbException>(
            () => device.StartSdCardLoggingAsync("test.bin"));
        Assert.Contains("USB", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task StartSdCardLoggingAsync_WithNoFileName_GeneratesTimestampedName(string? fileName)
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();

        await device.StartSdCardLoggingAsync(fileName);

        var loggingCommand = Assert.Single(
            Sent(device), c => c.StartsWith("SYSTem:STORage:SD:FILE", StringComparison.Ordinal));
        Assert.Matches("^SYSTem:STORage:SD:FILE \"log_\\d{8}_\\d{6}\\.bin\"$", loggingCommand);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_WithCustomFileName_ReturnsSessionWithThatName()
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();

        // Act
        var session = await device.StartSdCardLoggingAsync("custom_data.bin", format: SdCardLogFormat.Protobuf);

        // Assert: the returned name is exactly what was sent to the device.
        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Equal("custom_data.bin", session.FileName);
        Assert.Equal(SdCardLogFormat.Protobuf, session.Format);
        Assert.Contains($"SYSTem:STORage:SD:FILE \"{session.FileName}\"", sentCommands);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_WithNullFileName_ReturnsGeneratedNameSentToDevice()
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();

        // Act
        var session = await device.StartSdCardLoggingAsync(format: SdCardLogFormat.Json);

        // Assert: the auto-generated name the caller receives is the one that reached the device,
        // so consumers no longer have to re-derive Core's naming convention.
        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.StartsWith("log_", session.FileName);
        Assert.EndsWith(".json", session.FileName);
        Assert.Equal(SdCardLogFormat.Json, session.Format);
        Assert.Contains($"SYSTem:STORage:SD:FILE \"{session.FileName}\"", sentCommands);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_ConnectionEndsAsTheStartGoesOut_FailsAndReleasesTheCard()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        device.AfterSend = command =>
        {
            if (command.Contains("StartStreamData", StringComparison.Ordinal))
            {
                device.AfterSend = null;
                device.Disconnect();
            }
        };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.StartSdCardLoggingAsync("test.bin"));

        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);

        // The bus claim went with it: a start on the next connection is admitted.
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");
        Assert.True(device.IsLoggingToSdCard);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_StartCannotBeSent_LeavesTheLiveStreamRecorded()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.0" });
        device.Connect();
        device.StartStreaming();
        var sawSdSession = false;
        device.AfterSend = command =>
        {
            if (command.Contains("StartStreamData", StringComparison.Ordinal) && !sawSdSession)
            {
                sawSdSession = device.IsLoggingToSdCard;
                throw new IOException("gone");
            }
        };

        await Assert.ThrowsAsync<IOException>(() => device.StartSdCardLoggingAsync("test.bin"));

        Assert.False(device.IsLoggingToSdCard);
        Assert.True(device.IsStreaming);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_SetsIsLoggingToTrue()
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();

        // Act
        await device.StartSdCardLoggingAsync("test.bin");

        // Assert
        Assert.True(device.IsLoggingToSdCard);
        Assert.True(device.IsStreaming);
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_SendsStopCommandEvenWhenIsStreamingIsFalse()
    {
        // Arrange - simulate stale IsStreaming state (see issue #118)
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");
        device.StopStreaming(); // Sets IsStreaming = false
        device.SentMessages.Clear();

        // Act
        await device.StopSdCardLoggingAsync();

        // Assert - stop command should still be sent defensively
        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Contains("SYSTem:StopStreamData", sentCommands);
    }

    [Fact]
    public async Task StopSdCardLoggingAsync_SetsIsLoggingToFalse()
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");

        // Act
        await device.StopSdCardLoggingAsync();

        // Assert
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
    }

    #region One session state, however the session ends (issue #932)

    private const string StopStreamCommand = "SYSTem:StopStreamData";

    /// <summary>What ending a logging session sends over USB, in order.</summary>
    private static readonly string[] SdLogTeardownOverUsb =
    {
        StopStreamCommand,
        "SYSTem:STReam:FORmat 0",
        "SYSTem:STORage:SD:ENAble 0",
        "SYSTem:STReam:INTerface 0",
        "SYSTem:COMMunicate:LAN:ENAbled 1",
    };

    /// <summary>
    /// What ending a logging session sends over WiFi. LAN:ENAbled 1 would re-initialize the module
    /// carrying this very connection (#327).
    /// </summary>
    private static readonly string[] SdLogTeardownOverWifi =
    {
        StopStreamCommand,
        "SYSTem:STReam:FORmat 0",
        "SYSTem:STORage:SD:ENAble 0",
    };

    private static List<string> Sent(TestableSdCardStreamingDevice device) =>
        device.SentMessages.Select(m => m.Data).ToList();

    [Fact]
    public async Task StopStreaming_DuringAnSdLog_EndsTheSession()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");

        device.StopStreaming();

        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopStreaming_DuringAnSdLog_SendsWhatStopSdCardLoggingAsyncSends(bool overUsb)
    {
        var stoppedByStopStreaming = new TestableSdCardStreamingDevice("TestDevice");
        stoppedByStopStreaming.Connect();
        await stoppedByStopStreaming.StartSdCardLoggingAsync("test.bin");
        stoppedByStopStreaming.UsbConnection = overUsb;
        stoppedByStopStreaming.SentMessages.Clear();

        var stoppedByStopSdCardLogging = new TestableSdCardStreamingDevice("TestDevice");
        stoppedByStopSdCardLogging.Connect();
        await stoppedByStopSdCardLogging.StartSdCardLoggingAsync("test.bin");
        stoppedByStopSdCardLogging.UsbConnection = overUsb;
        stoppedByStopSdCardLogging.SentMessages.Clear();

        stoppedByStopStreaming.StopStreaming();
        await stoppedByStopSdCardLogging.StopSdCardLoggingAsync();

        // Pinned against the literal list as well as the sibling, so the two cannot pass by both
        // losing the same step.
        var expected = overUsb ? SdLogTeardownOverUsb : SdLogTeardownOverWifi;
        Assert.Equal(expected, Sent(stoppedByStopSdCardLogging));
        Assert.Equal(expected, Sent(stoppedByStopStreaming));
    }

    [Fact]
    public async Task StopStreaming_AfterAnSdLogAlreadyEnded_SendsNothingMore()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");
        device.StopStreaming();
        device.SentMessages.Clear();

        device.StopStreaming();

        Assert.Empty(device.SentMessages);
    }

    [Fact]
    public void StopStreaming_DuringALiveStream_SendsOnlyTheStop()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        device.StartStreaming();
        device.SentMessages.Clear();

        device.StopStreaming();

        Assert.Equal(new[] { StopStreamCommand }, Sent(device));
        Assert.False(device.IsStreaming);
    }

    [Fact]
    public async Task StartStreaming_AfterStopStreamingEndedAnSdLog_StartsALiveStream()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");
        device.StopStreaming();
        device.SentMessages.Clear();

        device.StartStreaming();

        Assert.Contains(Sent(device), c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
        Assert.True(device.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
    }

    [Fact]
    public async Task SdOperations_AfterStopStreamingEndedAnSdLog_AreNotBusy()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");

        device.StopStreaming();

        Assert.Empty(await device.GetSdCardFilesAsync());
    }

    [Fact]
    public async Task InitializeAsync_AfterAnSdLogAndAReconnect_ClearsTheSessionAndTheCardIsUsable()
    {
        // The session was never stopped, only walked away from. What this object records about
        // it goes with the connection (issue #940); the connect then sends the device
        // StopStreamData, because that is what really ends the log.
        var device = new InitializingSdCardDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");

        device.Disconnect();
        Assert.False(device.IsLoggingToSdCard);
        device.Connect();

        await device.InitializeAsync(TimeSpan.FromSeconds(10));

        Assert.Contains(StopStreamCommand, Sent(device));
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);

        // The device has now reported firmware 3.8.0, which ends a finished listing with a marker.
        device.CannedTextResponse = new List<string> { "__END_OF_LIST__ OK" };
        Assert.Empty(await device.GetSdCardFilesAsync());
    }

    [Fact]
    public async Task InitializeAsync_WithPreserveActiveStream_SendsNoStopAndRecordsNoSdLog()
    {
        // An observing session sends no stop, so whatever the device is doing goes on. This object
        // records none of it: its session ended with the connection, and it is in the state a new
        // device object would be in (issue #940).
        var device = new InitializingSdCardDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");
        device.Disconnect();
        device.SentMessages.Clear();
        device.Connect();
        device.PreserveActiveStream = true;

        await device.InitializeAsync(TimeSpan.FromSeconds(10));

        Assert.DoesNotContain(StopStreamCommand, Sent(device));
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutomaticReconnect_AfterAnSdLog_DoesNotRestoreTheLog(bool resumeStreaming)
    {
        // The snapshot has never restored SD logging: it records only that data was flowing, so
        // the policy resumes an interrupted log as a live stream, or not at all.
        var device = new InitializingSdCardDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");

        device.CaptureSessionAtTheDrop();
        device.Disconnect();
        device.Connect();
        await device.InitializeAsync(TimeSpan.FromSeconds(10));
        device.SentMessages.Clear();

        var resumed = await device.RestoreSessionAfterTheReconnect(new ReconnectOptions { ResumeStreaming = resumeStreaming });

        Assert.Equal(resumeStreaming, resumed);
        Assert.Equal(resumeStreaming, device.IsStreaming);
        Assert.False(device.IsLoggingToSdCard);
        Assert.DoesNotContain(Sent(device), c => c.StartsWith("SYSTem:STORage:SD", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AutomaticReconnect_WithPreserveActiveStream_DoesNotRestoreTheLog()
    {
        var device = new InitializingSdCardDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");

        device.CaptureSessionAtTheDrop();
        device.Disconnect();
        device.Connect();
        device.PreserveActiveStream = true;
        await device.InitializeAsync(TimeSpan.FromSeconds(10));
        device.SentMessages.Clear();

        var resumed = await device.RestoreSessionAfterTheReconnect(new ReconnectOptions { ResumeStreaming = true });

        // Initialization sent no stop, so the device may still be writing the log. A start must
        // not be sent to it, and nothing is reported as resumed. The session stays ended, as on a
        // new device object (issue #940).
        Assert.False(resumed);
        Assert.DoesNotContain(Sent(device), c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
    }

    [Fact]
    public async Task AutomaticReconnect_WithPreserveActiveStream_DuringALiveStream_ResumesTheStream()
    {
        // Only an SD log is left alone. A live stream is started again, as it always was.
        var device = new InitializingSdCardDevice("TestDevice");
        device.Connect();
        await device.InitializeAsync(TimeSpan.FromSeconds(10));
        device.StartStreaming();

        device.CaptureSessionAtTheDrop();
        device.Disconnect();
        device.Connect();
        device.PreserveActiveStream = true;
        await device.InitializeAsync(TimeSpan.FromSeconds(10));
        device.SentMessages.Clear();

        var resumed = await device.RestoreSessionAfterTheReconnect(new ReconnectOptions { ResumeStreaming = true });

        Assert.True(resumed);
        Assert.True(device.IsStreaming);
        Assert.Contains(Sent(device), c => c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RawStopCommand_DuringAnSdLog_EndsTheSession()
    {
        // A stop sent through Send really does end the log, so the state follows it. Send is raw:
        // it sends what it was given and no more, so the rest of the teardown stays the caller's.
        var device = new InitializingSdCardDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");
        device.SentMessages.Clear();

        device.Send(ScpiMessageProducer.StopStreaming);

        Assert.Equal(new[] { StopStreamCommand }, Sent(device));
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("storage")]
    [InlineData("delete")]
    [InlineData("format")]
    [InlineData("download")]
    public async Task SdOperations_DuringAnSdLog_ThrowBusyAndSendNothing(string operation)
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        await device.StartSdCardLoggingAsync("test.bin");
        device.SentMessages.Clear();

        Func<Task> act = operation switch
        {
            "list" => () => device.GetSdCardFilesAsync(),
            "storage" => () => device.GetSdCardStorageAsync(),
            "delete" => () => device.DeleteSdCardFileAsync("old.bin"),
            "format" => () => device.FormatSdCardAsync(),
            "download" => () => device.DownloadSdCardFileAsync("old.bin", new MemoryStream()),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

        await Assert.ThrowsAsync<SdCardBusyException>(act);

        Assert.Empty(device.SentMessages);
        Assert.True(device.IsLoggingToSdCard);
    }

    #endregion

    [Fact]
    public void IsLoggingToSdCard_DefaultsToFalse()
    {
        // Arrange & Act
        var device = new TransportlessStreamingDevice("TestDevice");

        // Assert
        Assert.False(device.IsLoggingToSdCard);
    }

    [Fact]
    public void SdCardFiles_DefaultsToEmpty()
    {
        // Arrange & Act
        var device = new TransportlessStreamingDevice("TestDevice");

        // Assert
        Assert.Empty(device.SdCardFiles);
    }

    [Theory]
    [InlineData("file\".bin")]
    [InlineData("file\n.bin")]
    [InlineData("file\r.bin")]
    [InlineData("file;.bin")]
    public async Task StartSdCardLoggingAsync_WithInvalidCharacters_ThrowsArgumentException(string fileName)
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => device.StartSdCardLoggingAsync(fileName));
        Assert.Equal("fileName", ex.ParamName);

        // Refused up front. The FILE command builder would reject the name too, but only after
        // LAN had been switched off and the stream rerouted to the SD card.
        Assert.Empty(device.SentMessages);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_WithJsonFormat_SendsJsonFormatCommand()
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.0" });
        device.Connect();

        // Act
        await device.StartSdCardLoggingAsync("mylog.json", format: SdCardLogFormat.Json);

        // Assert
        // The error queue is read before the sequence, before the start and after it. This device
        // has described no channels, so there is no digital port enable to send (#1100).
        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Equal(
            new[]
            {
                "SYSTem:ERRor?",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STReam:INTerface 2",
                "SYSTem:STORage:SD:FILE \"mylog.json\"",
                "SYSTem:STReam:FORmat 1",
                "SYSTem:ERRor?",
                "SYSTem:StartStreamData 100",
                "SYSTem:ERRor?",
            },
            sentCommands);
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_WithCsvFormat_SendsCsvFormatCommand()
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.0" });
        device.Connect();

        // Act
        await device.StartSdCardLoggingAsync("mylog.csv", format: SdCardLogFormat.Csv);

        // Assert
        // The error queue is read before the sequence, before the start and after it. This device
        // has described no channels, so there is no digital port enable to send (#1100).
        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Equal(
            new[]
            {
                "SYSTem:ERRor?",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STReam:INTerface 2",
                "SYSTem:STORage:SD:FILE \"mylog.csv\"",
                "SYSTem:STReam:FORmat 2",
                "SYSTem:ERRor?",
                "SYSTem:StartStreamData 100",
                "SYSTem:ERRor?",
            },
            sentCommands);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_OverUsb_DeletesAndRelistsBetweenTheBusSwitchAndItsRestore()
    {
        // The defensive stop even though nothing is streaming (#118), the bus switch, the delete
        // and the relist that refreshes the cache, and the restore, in that order.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "Daqifi/remaining.bin" };
        device.Connect();
        Assert.False(device.IsStreaming);

        await device.DeleteSdCardFileAsync("data.bin");

        Assert.Equal(
            new[]
            {
                "SYSTem:StopStreamData",
                // The error queue read empty, so the queue reply ending the exchange is its own (#1145).
                "SYSTem:ERRor?",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STORage:SD:DELete \"data.bin\"",
                "SYSTem:STORage:SD:LIST?",
                "SYSTem:ERRor?",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:COMMunicate:LAN:ENAbled 1",
            },
            Sent(device));
        Assert.Equal("remaining.bin", Assert.Single(device.SdCardFiles).FileName);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WithIncompleteListing_ThrowsAndKeepsTheCache()
    {
        // The refresh after a DELETE is what a caller consults next to
        // decide whether the file is gone, so a listing the device itself
        // called INCOMPLETE must not become that answer -- every absence in
        // a short list would look confirmed.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "Daqifi/remaining.bin 12",
            "__END_OF_LIST__ INCOMPLETE",
        };
        device.Connect();

        await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.DeleteSdCardFileAsync("data.bin"));

        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WithNoTransportTerminator_ThrowsAndKeepsTheCache()
    {
        // A reply cut short by the completion window loses the device marker
        // too, so it reads as Unterminated -- which is legitimate on
        // pre-#796 firmware and cannot be treated as an error on its own.
        // The transport terminator is what separates "the firmware sent no
        // marker" from "we stopped listening": without it the exchange is
        // not known to have finished, so nothing it contains can be cached.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "Daqifi/remaining.bin 12" };
        // The fake appends the terminator whenever the exchange asked for it,
        // which is what a healthy device does. This knob withholds it, which
        // is what a reply cut short by the completion window looks like.
        // int.MaxValue, not 1: one stall is RETRIED now, so withholding the
        // terminator once would prove the retry works, not the throw.
        device.UnterminatedAttempts = int.MaxValue;
        device.Connect();

        await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.DeleteSdCardFileAsync("data.bin"));

        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WithOneUnterminatedListing_RetriesAndCaches()
    {
        // One stalled relist is a transient, and the read path has always
        // retried it. The retry re-LISTs only -- re-sending the DELETE
        // would ask the device to remove a file that is already gone.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "Daqifi/remaining.bin 12" };
        device.UnterminatedAttempts = 1;
        device.Connect();

        await device.DeleteSdCardFileAsync("data.bin");

        Assert.Equal("remaining.bin", Assert.Single(device.SdCardFiles).FileName);
        var sent = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Equal(
            1,
            sent.Count(c => c.StartsWith("SYSTem:STORage:SD:DELete", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WithPersistentDeviceError_ThrowsAndKeepsTheCache()
    {
        // A delete the device refuses on every attempt: the retry above
        // exhausts without throwing, and the reply that reaches the cache
        // logic carries an error line, a valid transport terminator and no
        // device marker. Nothing in the status guards fires, ParseFileList
        // skips the error line, and the cache would become an EMPTY list --
        // telling the caller the delete worked and the card is empty, in
        // the one case where the device said neither.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
        };
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.DeleteSdCardFileAsync("locked.bin"));
        // The device's own words, not a generic "listing incomplete".
        Assert.Contains("-200", ex.Message);

        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_RefusedWithOtherFilesPresent_Throws()
    {
        // The realistic shape of a refused delete: the card still holds
        // other files, so the reply carries an error line AND real entries.
        // The listing's verdict does not hold the error against it (its content
        // escape is right for the read path), so the delete's own error is
        // what has to be judged -- otherwise the caller is told the delete
        // worked while the file is still listed.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
            "Daqifi/fileA.csv 100",
            "Daqifi/fileB.csv 200",
            "__END_OF_LIST__ OK",
        };
        device.Connect();

        await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.DeleteSdCardFileAsync("fileA.csv"));

        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_RefusedAndUnterminated_ReportsTheDeviceError()
    {
        // Both failures at once: the device refuses the delete AND the
        // confirmation exchange never terminates. The completeness throw
        // used to fire first, so the caller was told "the listing did not
        // complete -- check the connection and retry" for a delete the
        // device had explicitly refused, with LastScpiError null. The
        // delete's own outcome is judged first now, so the reported error
        // is the one the device actually gave.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
        };
        device.UnterminatedAttempts = int.MaxValue;
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.DeleteSdCardFileAsync("locked.bin"));

        Assert.Contains("-200", ex.Message);
        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_ErrorButFileGone_TreatsTheDeleteAsDone()
    {
        // The error line carries no origin: DELETE, LIST and SYST:ERRor?
        // travel together, and the LIST has failure modes of its own. Here
        // the file the caller asked to delete is ABSENT from a listing that
        // rendered completely -- so it was deleted, whatever the error was
        // about. Reporting failure would send the caller to delete a file
        // that is already gone.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
            "Daqifi/remaining.bin 12",
            "__END_OF_LIST__ OK",
        };
        device.Connect();

        await device.DeleteSdCardFileAsync("data.bin");

        Assert.Equal("remaining.bin", Assert.Single(device.SdCardFiles).FileName);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_ErrorAndFileAbsentFromUnterminatedListing_Throws()
    {
        // Absence is only evidence if the listing is whole. Here the reply
        // is transport-terminated -- so the exchange finished -- but the
        // device sent no end-of-listing marker, which is exactly the case
        // where a walk cut short and a walk that reached the end look
        // identical. The target is missing, and that means nothing.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
            "Daqifi/remaining.bin 12",
        };
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.DeleteSdCardFileAsync("data.bin"));

        Assert.Contains("-200", ex.Message);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_ErrorAndFileAbsentFromIncompleteListing_Throws()
    {
        // The device said outright that it did not finish the walk, so the
        // file it never reached cannot be reported as deleted.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
            "Daqifi/remaining.bin 12",
            "__END_OF_LIST__ INCOMPLETE",
        };
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.DeleteSdCardFileAsync("data.bin"));

        Assert.Contains("-200", ex.Message);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WithCompleteListing_UpdatesTheCache()
    {
        // The same path with an OK marker still refreshes, and the marker
        // itself is not mistaken for a file.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "Daqifi/remaining.bin 12",
            "__END_OF_LIST__ OK",
        };
        device.Connect();

        await device.DeleteSdCardFileAsync("data.bin");

        Assert.Single(device.SdCardFiles);
        Assert.Equal("remaining.bin", device.SdCardFiles[0].FileName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task DeleteSdCardFileAsync_WithNullOrEmptyFileName_ThrowsArgumentException(string? fileName)
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => device.DeleteSdCardFileAsync(fileName!));
    }

    [Theory]
    [InlineData("file\".bin")]
    [InlineData("file\n.bin")]
    [InlineData("file\r.bin")]
    [InlineData("file;.bin")]
    public async Task DeleteSdCardFileAsync_WithInvalidCharacters_ThrowsArgumentException(string fileName)
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => device.DeleteSdCardFileAsync(fileName));
        Assert.Equal("fileName", ex.ParamName);
        Assert.Empty(device.SentMessages);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithScpiError_RetriesAndReturnsFiles()
    {
        // Arrange - simulate error on first call, success on second
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -200, \"Execution error\"" });
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/log_20240115_103000.bin" });
        device.Connect();

        // Act
        var files = await device.GetSdCardFilesAsync();

        // Assert - should have retried and returned files from second attempt
        Assert.Single(files);
        Assert.Equal("log_20240115_103000.bin", files[0].FileName);
        Assert.Equal(2, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithPersistentScpiError_ThrowsSdCardOperationException()
    {
        // Arrange - simulate persistent bare SCPI error (card busy / timeout territory).
        // Previous behavior returned an empty list, which made real failures look
        // identical to "directory is empty". Issue #181 surfaces this as a typed
        // exception so callers can show actionable detail.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -200, \"Execution error\"" });
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -200, \"Execution error\"" });
        device.Connect();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.GetSdCardFilesAsync());
        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Contains("**ERROR", ex.LastScpiError);
        Assert.NotEmpty(ex.RawDeviceResponse);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithNoSdCardDetected_ThrowsSdCardNotPresentException()
    {
        // Arrange - matches the firmware response when no SD card is installed:
        // \r\nError !! No SD Card Detected\r\n + **ERROR: -200, "Execution error"
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var response = new List<string>
        {
            "Error !! No SD Card Detected",
            "**ERROR: -200, \"Execution error\""
        };
        EnqueueAbsentCard(device, response);
        device.Connect();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(
            () => device.GetSdCardFilesAsync());
        Assert.Contains("**ERROR", ex.LastScpiError);
        Assert.NotEmpty(ex.RawDeviceResponse);
    }

    #region Missing end-of-listing marker on marker-capable firmware (#887)

    /// <summary>
    /// A device on firmware that emits <c>__END_OF_LIST__</c> (v3.8.0 and above, firmware
    /// #794/#796) with an SD card fitted, so <see cref="DeviceFeature.SdListingEndMarker"/>
    /// resolves to supported.
    /// </summary>
    private static RetryableSdCardStreamingDevice MarkerCapableDevice()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            FirmwareVersion = "3.8.0",
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        return device;
    }

    [Fact]
    public async Task GetSdCardFilesAsync_MarkerCapableFirmwareAnswersWithNoMarker_ThrowsInsteadOfReportingAnEmptyCard()
    {
        // The #887 run. The card held five files, the SD subsystem was wedged on the shared
        // SPI bus, and the listing came back as nothing but its own terminator: no entries, no
        // __END_OF_LIST__, no SCPI error. Core reported "0 files" and the consumer rendered
        // "SD card OK, 0 files" -- a confident wrong answer with nothing signalling a problem.
        //
        // On firmware that emits the marker, a reply the terminator closed without one is a
        // walk that never reached its own end, so it must not be handed back as the card's
        // contents.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>());
        device.ResponseSequence.Enqueue(new List<string>());
        device.Connect();

        await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.GetSdCardFilesAsync());

        // Nothing cached either: a caller reading the property instead of the return value
        // must not find an empty list standing in for the answer.
        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_MarkerCapableFirmwareAnswersWithEntriesButNoMarker_StillThrows()
    {
        // The same shape with some entries in hand. A partial walk is still a partial walk --
        // the entries are real, but the caller is about to cache them and answer "is my file
        // on the card?" from them, which is the question a short listing cannot answer.
        var device = MarkerCapableDevice();
        var response = new List<string> { "Daqifi/log_20261103_204314.bin 4608" };
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.GetSdCardFilesAsync());

        Assert.Contains("log_20261103_204314.bin", string.Join("\n", ex.RawDeviceResponse));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetSdCardFilesAsync_MarkerCapableFirmwarePartialWalkFailsTwice_ThrowsAndKeepsTheCache(
        bool queuedError)
    {
        // Firmware #1440 ends a timed-out walk with an in-band error and no marker.
        // The transport terminator, even one that says "No error", cannot finish the walk.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>
        {
            "DAQiFi/first.bin 100",
            "DAQiFi/second.bin 200",
            "__END_OF_LIST__ OK",
        });
        const string error = "**ERROR: -200,\"Execution error\"";
        var partial = new List<string> { "DAQiFi/first.bin 100", "", error };
        if (queuedError)
        {
            partial.Add(QueueExecutionError);
        }
        device.ResponseSequence.Enqueue(new List<string>(partial));
        device.ResponseSequence.Enqueue(new List<string>(partial));
        device.Connect();
        await device.GetSdCardFilesAsync();

        var ex = await Assert.ThrowsAsync<SdCardListIncompleteException>(() => device.GetSdCardFilesAsync());

        Assert.Equal(3, device.ExecuteTextCommandCallCount); // initial listing, refresh, one retry
        Assert.Contains(error, ex.RawDeviceResponse);
        Assert.Equal(new[] { "first.bin", "second.bin" }, device.SdCardFiles.Select(f => f.FileName));
    }

    [Fact]
    public async Task GetSdCardFilesAsync_DeviceSaysIncomplete_GivesTheFilesItDidList()
    {
        // #1435: one damaged folder entry, skipped by the device on every listing.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>
        {
            "DAQiFi/log_20261230_101500.bin 48128",
            "DAQiFi/log_20261230_101500.bin.mfst 90",
            "DAQiFi/P001/my log.csv 2048",
            "DAQiFi/????????.??? 4294967295",
            "DAQiFi/no size",
            "__END_OF_LIST__ INCOMPLETE",
        });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardListIncompleteException>(() => device.GetSdCardFilesAsync());

        Assert.True(ex.IsReplyComplete);
        Assert.Equal(["log_20261230_101500.bin", "P001/my log.csv"], ex.ListedFiles.Select(f => f.RelativePath));
        Assert.Equal([48128L, 2048L], ex.ListedFiles.Select(f => f.SizeInBytes));

        // A partial list is not the card's contents.
        Assert.Empty(device.SdCardFiles);
    }

    [Theory]
    [InlineData("__END_OF_LIST__ FAILED")]
    [InlineData("__END_OF_LIST__ SOMETHING")]
    [InlineData("")] // cut off before the marker
    public async Task GetSdCardFilesAsync_NotFinishedOrNotUnderstood_GivesNoFiles(string end)
    {
        var device = MarkerCapableDevice();
        for (var i = 0; i < 2; i++)
        {
            device.ResponseSequence.Enqueue(new List<string> { "DAQiFi/a.bin 100", end });
        }
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardListIncompleteException>(() => device.GetSdCardFilesAsync());

        Assert.False(ex.IsReplyComplete);
        Assert.Empty(ex.ListedFiles);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_MarkerCapableFirmwarePartialWalkThenSuccess_CachesOnlyTheRetry()
    {
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>
        {
            "DAQiFi/partial.bin 10", "**ERROR: -200,\"Execution error\"", QueueExecutionError,
        });
        device.ResponseSequence.Enqueue(new List<string> { "DAQiFi/good.bin 20", "__END_OF_LIST__ OK" });
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Equal("good.bin", Assert.Single(files).FileName);
        Assert.Equal("good.bin", Assert.Single(device.SdCardFiles).FileName);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_PersistentScpiErrorWithACompleteListing_ReturnsTheFiles()
    {
        var device = MarkerCapableDevice();
        var complete = new List<string>
        {
            "**ERROR: -200,\"Execution error\"", "DAQiFi/good.bin 20", "__END_OF_LIST__ OK",
        };
        device.ResponseSequence.Enqueue(new List<string>(complete));
        device.ResponseSequence.Enqueue(new List<string>(complete));
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Equal("good.bin", Assert.Single(files).FileName);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_MarkerCapableFirmwareMissesTheMarkerOnce_RetriesAndSucceeds()
    {
        // A missing marker is retried for the same reason a transient SCPI error is: the walk
        // can be cut short by the shared SPI bus being briefly unavailable, and the second
        // attempt is the one the user would have got by tapping Refresh.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>());
        device.ResponseSequence.Enqueue(new List<string>
        {
            "Daqifi/log_20261103_204314.bin 4608",
            "Daqifi/default.bin 4608",
            "__END_OF_LIST__ OK",
        });
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Equal(2, files.Count);
        Assert.Equal(2, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_MarkerCapableFirmwareAndAnEmptyMarkedListing_IsStillAnEmptyCard()
    {
        // The other side of the gate: the marker is there and says the walk finished, so no
        // entries means no files. This is the case the contract's "an empty result always
        // means an empty card" sentence is written for, and it must not start throwing.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string> { "__END_OF_LIST__ OK" });
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Empty(files);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_PreMarkerFirmwareAndAnEmptyListing_IsStillAnEmptyCard()
    {
        // Below v3.8.0 the device never emits a marker, so every reply is unterminated and its
        // absence carries no information. Throwing here would turn the normal state of an
        // empty card on most released firmware into a fault.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            FirmwareVersion = "3.7.2",
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.ResponseSequence.Enqueue(new List<string>());
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Empty(files);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_MarkerCapableFirmwareAndNoCard_KeepsTheMoreSpecificAnswer()
    {
        // A reply that explains its own missing marker keeps the better exception. "No SD card"
        // is a more useful answer than "incomplete", so it must not be re-read as an unexplained
        // short walk. The only extra exchanges are the "no card" rechecks (#896).
        var device = MarkerCapableDevice();
        EnqueueAbsentCard(device, new List<string> { "Error !! No SD Card Detected" });
        device.Connect();

        await Assert.ThrowsAsync<SdCardNotPresentException>(
            () => device.GetSdCardFilesAsync());

        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_MarkerCapableFirmwareAndAnUnreadableDirectory_StaysAFilesystemError()
    {
        // Same rule for the filesystem side: the marker is missing because the walk had
        // nothing to walk, and "this directory would not open" says why.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>
        {
            "[Error:1]Failed to open directory [DAQiFi]",
        });
        device.Connect();

        await Assert.ThrowsAsync<SdCardFilesystemException>(
            () => device.GetSdCardFilesAsync());

        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_MarkerCapableFirmwareAndNoLogDirectory_IsStillAnEmptyCard()
    {
        // #730's answer survives the new check: a card with no log directory yet is an empty
        // card, and the FAILED marker that comes with it has nothing further to add.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>
        {
            "[Error:4]Failed to open directory [DAQiFi]",
            "__END_OF_LIST__ FAILED",
        });
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Empty(files);
    }

    [Theory]
    [InlineData("FAILED")]
    [InlineData("INCOMPLETE")]
    public async Task GetSdCardFilesAsync_TheMarkerSaysTheWalkDidNotFinish_ThrowsInsteadOfReportingAnEmptyCard(
        string status)
    {
        // The marker alone, with no line that says why: no entries, but not an empty card. The
        // device has answered, so the listing is not read again.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string> { $"__END_OF_LIST__ {status}" });
        device.Connect();

        await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.GetSdCardFilesAsync());

        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    private static int CountDeletesSent(RetryableSdCardStreamingDevice device) =>
        device.SentMessages.Count(
            m => m.Data.StartsWith("SYSTem:STORage:SD:DELete", StringComparison.Ordinal));

    [Fact]
    public async Task DeleteSdCardFileAsync_MarkerCapableFirmwareRelistsWithNoMarker_ThrowsAndKeepsTheCache()
    {
        // #942. The relist that follows a delete used to judge its reply with its own copy of
        // the rules, and that copy never got the #887 check: a walk that stopped early -- real
        // entries, a transport terminator, no __END_OF_LIST__ -- replaced the cached list, so
        // SdCardFiles reported fewer files than the card held and the method returned success.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>
        {
            "Daqifi/a.bin 100",
            "Daqifi/b.bin 200",
            "Daqifi/c.bin 300",
            "__END_OF_LIST__ OK",
        });
        var shortWalk = new List<string> { "Daqifi/b.bin 200" };
        device.ResponseSequence.Enqueue(new List<string>(shortWalk));
        device.ResponseSequence.Enqueue(new List<string>(shortWalk));
        device.Connect();
        await device.GetSdCardFilesAsync();

        await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.DeleteSdCardFileAsync("a.bin"));

        // The cache is what it was before the delete, not the short list.
        Assert.Equal(
            new[] { "a.bin", "b.bin", "c.bin" },
            device.SdCardFiles.Select(f => f.FileName));

        // Read again once before giving up, as the list path does -- and the delete itself
        // was sent once only: nothing said it failed, so re-sending it would turn a short walk
        // into "delete operation failed" for a file that is already gone.
        Assert.Equal(3, device.ExecuteTextCommandCallCount);
        Assert.Equal(1, CountDeletesSent(device));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_MarkerCapableFirmwareMissesTheMarkerOnce_RelistsAndCaches()
    {
        // One short walk is a transient. The delete path reads the list again, as the list
        // path does, and caches the listing that did reach its end.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/b.bin 200" });
        device.ResponseSequence.Enqueue(new List<string>
        {
            "Daqifi/b.bin 200",
            "Daqifi/c.bin 300",
            "__END_OF_LIST__ OK",
        });
        device.Connect();

        await device.DeleteSdCardFileAsync("a.bin");

        Assert.Equal(new[] { "b.bin", "c.bin" }, device.SdCardFiles.Select(f => f.FileName));
        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Equal(1, CountDeletesSent(device));
    }

    [Fact]
    public async Task ListAndDelete_PreMarkerFirmwareWithNoMarker_AcceptTheListingWithoutRetrying()
    {
        // Below v3.8.0 the device never emits a marker, so its absence says nothing. Both
        // paths go on accepting a terminated listing with no marker, in one exchange each.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            FirmwareVersion = "3.7.2",
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/a.bin 100", "Daqifi/b.bin 200" });
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/b.bin 200" });
        device.Connect();

        var listed = await device.GetSdCardFilesAsync();

        Assert.Equal(new[] { "a.bin", "b.bin" }, listed.Select(f => f.FileName));
        Assert.Equal(1, device.ExecuteTextCommandCallCount);

        await device.DeleteSdCardFileAsync("a.bin");

        Assert.Equal("b.bin", Assert.Single(device.SdCardFiles).FileName);
        Assert.Equal(2, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WhenTheDirectoryIsNotOnTheCard_StillThrows()
    {
        // The one intended difference between the two paths (#730): the list path reports a
        // missing log directory as an empty card, but after a delete it leaves "is the file I
        // named gone?" unanswered, so the delete path keeps the exception and the cache.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>
        {
            "Daqifi/a.bin 100",
            "Daqifi/b.bin 200",
            "__END_OF_LIST__ OK",
        });
        device.ResponseSequence.Enqueue(new List<string>
        {
            "[Error:4]Failed to open directory [DAQiFi]",
            "__END_OF_LIST__ FAILED",
        });
        device.Connect();
        await device.GetSdCardFilesAsync();

        await Assert.ThrowsAsync<SdCardDirectoryNotFoundException>(
            () => device.DeleteSdCardFileAsync("a.bin"));

        Assert.Equal(new[] { "a.bin", "b.bin" }, device.SdCardFiles.Select(f => f.FileName));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_MarkerCapableFirmwareRelistHasAnErrorAndNoMarker_ThrowsAndKeepsTheCache()
    {
        // The delete's own exchange reports no error but stops short of the marker, so the
        // list is read again -- and the relist comes back with a SCPI error, one entry and
        // still no __END_OF_LIST__. As in the read path (#1180), a walk that may
        // have stopped early must not replace the cache.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>
        {
            "Daqifi/a.bin 100",
            "Daqifi/b.bin 200",
            "Daqifi/c.bin 300",
            "__END_OF_LIST__ OK",
        });
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/b.bin 200" });
        device.ResponseSequence.Enqueue(new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
            "Daqifi/b.bin 200",
        });
        device.Connect();
        await device.GetSdCardFilesAsync();

        await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.DeleteSdCardFileAsync("a.bin"));

        Assert.Equal(
            new[] { "a.bin", "b.bin", "c.bin" },
            device.SdCardFiles.Select(f => f.FileName));
        Assert.Equal(1, CountDeletesSent(device));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_LastFileOnTheCardWithAnErrorInTheExchange_IsNotBlamedOnTheDelete()
    {
        // The only file on the card. Attempt 1 removes it but its LIST answers -200, so the
        // delete and the list are both sent again: the second DELETE fails because the file
        // is already gone, and the listing is empty and finished. A finished walk without the
        // file means the delete happened, so the error must not be reported as "the delete
        // operation failed". What is left is a listing that is nothing but an error line,
        // and that is reported in the read path's words.
        var device = MarkerCapableDevice();
        device.ResponseSequence.Enqueue(new List<string>
        {
            "Daqifi/only.bin 100",
            "__END_OF_LIST__ OK",
        });
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -200,\"Execution error\"" });
        device.ResponseSequence.Enqueue(new List<string>
        {
            "**ERROR: -200,\"Execution error\"",
            "__END_OF_LIST__ OK",
        });
        device.Connect();
        await device.GetSdCardFilesAsync();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.DeleteSdCardFileAsync("only.bin"));

        Assert.DoesNotContain("delete operation failed", ex.Message);
        Assert.Contains("list operation failed", ex.Message);
        Assert.Equal("only.bin", Assert.Single(device.SdCardFiles).FileName);
    }

    #endregion

    [Theory]
    [InlineData(4)]   // SYS_FS_ERROR_NO_FILE
    [InlineData(5)]   // SYS_FS_ERROR_NO_PATH
    public async Task GetSdCardFilesAsync_WhenTheDirectoryIsNotOnTheCard_ReturnsNoFiles(int fsError)
    {
        // Firmware #798: a listing no longer creates the directory it was asked to
        // read, so "that directory is not there" became observable. A new card has no
        // log directory until the first capture writes one, and that is an empty card,
        // not a fault -- so the listing answers it the way it answers an empty
        // directory, with no files (#730). The caller reads the count, not an
        // exception.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var response = new List<string>
        {
            $"[Error:{fsError}]Failed to open directory [DAQiFi]",
            "__END_OF_LIST__ FAILED",
        };
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.NotNull(files);
        Assert.Empty(files);
        // The cached property agrees, so a caller that reads it instead of the return
        // value sees the same empty card.
        Assert.Empty(device.SdCardFiles);
    }

    [Theory]
    [InlineData(1)]   // SYS_FS_ERROR_DISK_ERR
    [InlineData(3)]   // SYS_FS_ERROR_NOT_READY
    [InlineData(13)]  // SYS_FS_ERROR_NO_FILESYSTEM territory -- anything unfamiliar
    public async Task GetSdCardFilesAsync_WhenTheDirectoryFailsForAnotherReason_StaysAFilesystemError(int fsError)
    {
        // The other side of the same predicate. A disk error, an unready card or a
        // code this client has never seen must NOT be narrowed to "not found" --
        // that would tell a user with a dying card that they simply have no files.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var response = new List<string>
        {
            $"[Error:{fsError}]Failed to open directory [DAQiFi]",
        };
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardFilesystemException>(
            () => device.GetSdCardFilesAsync());

        // The exact type, not "assignable to". The not-found subtype is the one case
        // the listing answers with an empty list (#730), so a code that drifted into
        // that class would stop raising at all -- and an "assignable" assertion would
        // still have passed on the way there.
        Assert.IsType<SdCardFilesystemException>(ex);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenTheNotFoundLineHasNoBracketedPath_StillReturnsNoFiles()
    {
        // The pre-#798 firmware phrasing has no bracketed path. The code still
        // classifies it as "the directory is not there", so the listing still answers
        // with an empty card rather than an error (#730).
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var response = new List<string> { "[Error:5]Failed to open directory /Daqifi" };
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.NotNull(files);
        Assert.Empty(files);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithFilesystemError_ThrowsSdCardFilesystemException()
    {
        // Arrange - matches the firmware response when the directory cannot be opened
        // (corrupt FS, unformatted card, etc): "[Error:N]Failed to open directory ..."
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var response = new List<string>
        {
            "[Error:3]Failed to open directory /Daqifi"
        };
        device.ResponseSequence.Enqueue(response);
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.Connect();

        // Act & Assert
        // Note: there is no SCPI error line in this response, but there are also
        // no file lines, so the classifier treats it as a filesystem error.
        var ex = await Assert.ThrowsAsync<SdCardFilesystemException>(
            () => device.GetSdCardFilesAsync());
        Assert.Contains("Failed to open directory", ex.DeviceMessage);
        Assert.Contains("Failed to open directory", ex.Message);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithFilesystemErrorAndScpi_ThrowsSdCardFilesystemException()
    {
        // Arrange - filesystem error accompanied by an SCPI error line
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var response = new List<string>
        {
            "[Error:3]Failed to open directory /Daqifi",
            "**ERROR: -200, \"Execution error\""
        };
        device.ResponseSequence.Enqueue(response);
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.Connect();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardFilesystemException>(
            () => device.GetSdCardFilesAsync());
        Assert.Contains("Failed to open directory", ex.DeviceMessage);
        Assert.Contains("**ERROR", ex.LastScpiError);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithFilesAndInterleavedError_ReturnsFiles()
    {
        // Firmware before 3.8.0 never supplies a marker. Preserve the #181 behavior
        // when a stray error accompanies real entries on both attempts.
        var mixed = new List<string>
        {
            "Daqifi/log_20240115_103000.bin",
            "**ERROR: -200, \"Execution error\""
        };
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            FirmwareVersion = "3.7.2",
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.ResponseSequence.Enqueue(new List<string>(mixed));
        device.ResponseSequence.Enqueue(new List<string>(mixed));
        device.Connect();

        // Act
        var files = await device.GetSdCardFilesAsync();

        // Assert
        Assert.Single(files);
        Assert.Equal("log_20240115_103000.bin", files[0].FileName);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithEmptyDirectory_ReturnsEmptyList()
    {
        // Arrange - device returns no listing lines (empty directory, no errors) but does
        // answer the terminator query. This is the legitimate "0 files" case and must keep
        // its existing behavior: an empty list, no exception (#396).
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string>());
        device.Connect();

        // Act
        var files = await device.GetSdCardFilesAsync();

        // Assert
        Assert.Empty(files);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    #region Timed-out vs. empty listing (issue #396)

    [Fact]
    public async Task GetSdCardFilesAsync_SendsTerminatorQueryAfterListCommand()
    {
        // The terminator only proves the listing is complete if it is requested AFTER the
        // listing itself, in the same exchange — the transport is ordered, so its reply
        // cannot overtake listing lines the device had already written.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "Daqifi/log_20240115_103000.bin" };
        device.Connect();

        await device.GetSdCardFilesAsync();

        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        var listIndex = sentCommands.IndexOf("SYSTem:STORage:SD:LIST?");
        // The last one: the first is the error-queue read ahead of the exchange (#1145).
        var terminatorIndex = sentCommands.LastIndexOf("SYSTem:ERRor?");
        Assert.True(listIndex >= 0, "The file-list query was not sent.");
        Assert.True(terminatorIndex > listIndex, "The terminator query must be sent after the file-list query.");
    }

    [Fact]
    public async Task GetSdCardFilesAsync_TerminatorReplyIsNotParsedAsAFile()
    {
        // The terminator is a protocol artifact, not directory content: it must never reach
        // the file parser and show up as a phantom SD card file.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "Daqifi/log_20240115_103000.bin" };
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Single(files);
        Assert.Equal("log_20240115_103000.bin", files[0].FileName);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenDeviceNeverAnswers_ThrowsInsteadOfReturningEmptyList()
    {
        // The bug in #396: a device that never answered produced the exact same empty list as
        // a healthy empty card, so downstream rendered "SD card OK - 0 files" for an
        // unreachable device holding data. Both attempts go unanswered here.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "Daqifi/log_20240115_103000.bin" };
        device.Connect();

        // A first, healthy listing populates the cache...
        Assert.Single(await device.GetSdCardFilesAsync());

        // ...then the device goes silent.
        device.CannedTextResponse = new List<string>();
        device.UnterminatedAttempts = int.MaxValue;

        await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.GetSdCardFilesAsync());

        // The cache must not be overwritten with a listing we never actually received.
        Assert.Single(device.SdCardFiles);
        Assert.Equal("log_20240115_103000.bin", device.SdCardFiles[0].FileName);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenListingIsTruncated_ThrowsRatherThanReturningAShortList()
    {
        // The case no downstream mitigation can reach: the device answered, but stopped
        // part-way through the listing. Corroborating with a later query (as the Avalonia port
        // does) cannot detect this — only the missing terminator can.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "Daqifi/log_20240115_103000.bin",
            "Daqifi/log_20240115_1030",
        };
        device.UnterminatedAttempts = int.MaxValue;
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.GetSdCardFilesAsync());

        // The partial response is preserved for diagnostics rather than silently returned.
        Assert.Equal(2, ex.RawDeviceResponse.Count);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithStaleTerminatorAheadOfTheListing_StillReturnsTheFiles()
    {
        // A terminator reply from a previous, timed-out exchange can still be in the transport
        // buffer and lead this response. Splitting at the FIRST match would discard the real
        // listing behind it and report an empty card — the very failure #396 is about.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>
        {
            "-200,\"Execution error\"",   // stale reply left over from an earlier exchange
            "Daqifi/log_20240115_103000.bin",
            "Daqifi/data.bin",
        };
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        // Both files survive, and the stale reply is not parsed as a phantom file.
        Assert.Equal(2, files.Count);
        Assert.Equal("log_20240115_103000.bin", files[0].FileName);
        Assert.Equal("data.bin", files[1].FileName);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenStaleMarkerAccompaniesThisRequestsError_StillThrows()
    {
        // A stale end-of-listing marker, left in the buffer by an earlier timed-out
        // exchange, arrives ahead of THIS request's own SCPI error. The marker is
        // framing and must not vouch for the reply: if it counted as content, the
        // error would be skipped, the status would read Unterminated rather than
        // Failed, and the caller would be handed a confidently empty card for a
        // listing the device never produced.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var staleMarkerThenError = new List<string>
        {
            "__END_OF_LIST__ OK",
            "**ERROR: -200,\"Execution error\"",
        };

        // Both the first attempt and its retry see it, so the loop runs out of
        // attempts holding the error rather than recovering on the second.
        device.ResponseSequence.Enqueue(new List<string>(staleMarkerThenError));
        device.ResponseSequence.Enqueue(new List<string>(staleMarkerThenError));
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.GetSdCardFilesAsync());

        Assert.Contains("Execution error", ex.Message);
        Assert.Equal("**ERROR: -200,\"Execution error\"", ex.LastScpiError);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenMarkerIsTheOnlyLine_ReportsAnEmptyCard()
    {
        // The other side of the same predicate: a genuinely empty directory ends
        // with nothing but the marker. Treating the marker as framing must not
        // turn that into an error -- there is no SCPI error to surface, so the
        // empty listing is the right answer.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "__END_OF_LIST__ OK" };
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Empty(files);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenTerminatorMissingOnFirstAttemptOnly_RetriesAndSucceeds()
    {
        // A one-off stall is retried on the same terms as a transient SCPI error, so a single
        // dropped reply does not become a user-visible failure.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string>());
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/log_20240115_103000.bin" });
        device.UnterminatedAttempts = 1;
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Single(files);
        Assert.Equal("log_20240115_103000.bin", files[0].FileName);
        Assert.Equal(2, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WhenDeviceNeverAnswers_RestoresLanInterface()
    {
        // The throw must not skip the interface restore — the SD subsystem would be left
        // enabled and the LAN disabled for every later command.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string>();
        device.UnterminatedAttempts = int.MaxValue;
        device.Connect();

        await Assert.ThrowsAsync<SdCardListIncompleteException>(
            () => device.GetSdCardFilesAsync());

        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Contains("SYSTem:STORage:SD:ENAble 0", sentCommands); // DisableStorageSd
        Assert.Contains("SYSTem:COMMunicate:LAN:ENAbled 1", sentCommands); // EnableNetworkLan
    }

    #endregion

    [Fact]
    public async Task GetSdCardFilesAsync_LastScpiError_ContainsOnlyScpiFormattedLine()
    {
        // Arrange — firmware emits both "Error !! ..." status text AND a SCPI error.
        // LastScpiError must only carry the SCPI-formatted line so callers can
        // parse it; the status text is preserved in RawDeviceResponse.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var response = new List<string>
        {
            "Error !! No SD Card Detected",
            "**ERROR: -200, \"Execution error\""
        };
        EnqueueAbsentCard(device, response);
        device.Connect();

        // Act
        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(
            () => device.GetSdCardFilesAsync());

        // Assert — LastScpiError must be the SCPI line, never the firmware text
        Assert.NotNull(ex.LastScpiError);
        Assert.StartsWith("**ERROR", ex.LastScpiError);
        Assert.DoesNotContain("Error !!", ex.LastScpiError);
        Assert.Contains("Error !! No SD Card Detected", ex.RawDeviceResponse);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithFirmwareTextOnly_ThrowsWithNullLastScpiError()
    {
        // Arrange — defensive: hypothetical firmware response with status text
        // but no SCPI error line. Shouldn't happen for known paths, but the
        // classifier must not silently return an empty list.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        var response = new List<string> { "Error !! Some unfamiliar firmware error" };
        device.ResponseSequence.Enqueue(response);
        device.ResponseSequence.Enqueue(new List<string>(response));
        device.Connect();

        // Act
        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.GetSdCardFilesAsync());

        // Assert
        Assert.Null(ex.LastScpiError);
        Assert.Contains("Some unfamiliar firmware error", ex.Message);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_OnError_StillRestoresLanInterface()
    {
        // Arrange - persistent error path must still restore the LAN interface
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        EnqueueAbsentCard(device, new List<string> { "Error !! No SD Card Detected", "**ERROR: -200" });
        device.Connect();

        // Act
        await Assert.ThrowsAsync<SdCardNotPresentException>(
            () => device.GetSdCardFilesAsync());

        // Assert - LAN restore commands must have been sent even though we threw
        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Contains("SYSTem:STORage:SD:ENAble 0", sentCommands);
        Assert.Contains("SYSTem:COMMunicate:LAN:ENAbled 1", sentCommands);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_WithScpiError_RetriesAndReturnsFiles()
    {
        // Arrange
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -200, \"Execution error\"" });
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/remaining.bin" });
        device.Connect();

        // Act
        await device.DeleteSdCardFileAsync("data.bin");

        // Assert
        Assert.Single(device.SdCardFiles);
        Assert.Equal("remaining.bin", device.SdCardFiles[0].FileName);
        Assert.Equal(2, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_WithNoError_DoesNotRetry()
    {
        // Arrange
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "Daqifi/test.bin" });
        device.Connect();

        // Act
        var files = await device.GetSdCardFilesAsync();

        // Assert
        Assert.Single(files);
        Assert.Equal(1, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task FormatSdCardAsync_WhenConnected_SendsCorrectCommands()
    {
        // Arrange
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        device.CannedTextResponse = new List<string> { "2,100" };

        // Act
        await device.FormatSdCardAsync();

        // Assert — defensive stop is always sent first (issue #118), and the bus goes to the card
        // and back as for any other SD operation once the format reports done (issue #941)
        Assert.Equal(
            new[]
            {
                "SYSTem:StopStreamData",
                // The error queue read empty, so the queue reply after the format is its own (#991).
                "SYSTem:ERRor?",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STORage:SD:FORmat",
                "SYSTem:ERRor?",
                "SYSTem:STORage:SD:FORmat?",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:COMMunicate:LAN:ENAbled 1",
            },
            device.SentMessages.Select(m => m.Data));
    }

    [Fact]
    public async Task FormatSdCardAsync_CancelledThenReconnected_AListOnTheNewConnectionLeavesItIdle()
    {
        // Owner review on #1138: a format cancelled while it ran kept the paused stream to resume
        // once the format was seen over, and the device keeps this collaborator across a
        // reconnect. A list on the new, idle connection then started acquisition from the old one.
        using var cts = new CancellationTokenSource();
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        device.ReportSerialNumber(1001);
        device.StartStreaming();
        Assert.True(device.IsStreaming);
        device.CannedTextResponse = new List<string> { "1,0" };
        device.AfterSend = data =>
        {
            if (data == "SYSTem:STORage:SD:FORmat")
            {
                cts.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.FormatSdCardAsync(cts.Token));
        Assert.False(device.IsStreaming);

        device.AfterSend = null;
        device.Disconnect();
        device.Connect();
        device.ReportSerialNumber(1001);
        device.SentMessages.Clear();
        device.CannedTextResponse = new List<string> { "2,100" };

        // The listing's own result does not matter here, only what it did to the connection.
        await Record.ExceptionAsync(() => device.GetSdCardFilesAsync());

        // The status check is kept: the same board reported serial 1001 on the new connection, and
        // the card was still claimed by its unfinished format.
        Assert.Equal("SYSTem:STORage:SD:FORmat?", Sent(device)[0]);
        Assert.DoesNotContain(Sent(device), m => m.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal));
        Assert.False(device.IsStreaming);
    }

    [Fact]
    public async Task FormatSdCardAsync_CancelledThenAnotherBoardConnected_ItsNextSdOperationSendsItNoFormatCleanup()
    {
        // Owner review on #1138: a format cancelled on board 1001 was left unfinished, and the
        // next SD operation after a reconnect to board 2002 asked 2002 for the format status and
        // sent it SD:ENAble 0 and LAN:ENAbled 1 -- which can interrupt a recording on a board
        // that never owned the format.
        using var cts = new CancellationTokenSource();
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        device.ReportSerialNumber(1001);
        device.CannedTextResponse = new List<string> { "1,0" };
        device.AfterSend = data =>
        {
            if (data == "SYSTem:STORage:SD:FORmat")
            {
                cts.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.FormatSdCardAsync(cts.Token));

        device.AfterSend = null;
        device.Disconnect();
        device.Connect();
        device.ReportSerialNumber(2002);

        device.SentMessages.Clear();
        device.CannedTextResponse = new List<string> { "1048576000,2097152000" };

        var storage = await device.GetSdCardStorageAsync();

        // Only the storage query's own traffic: no status check, no hand-back for the old format.
        Assert.Equal(
            new[]
            {
                "SYSTem:StopStreamData",
                "SYSTem:ERRor?",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STORage:SD:SPACe?",
                "SYSTem:ERRor?",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:COMMunicate:LAN:ENAbled 1",
            },
            Sent(device));
        Assert.Equal(1_048_576_000L, storage.FreeBytes);
    }

    /// <summary>
    /// Cancels a format on board 1001 so it is left unfinished, reconnects, and returns what a
    /// storage query on the new connection then sends. <paramref name="deliverStatus"/> runs
    /// after the reconnect, with the status readers of the old and the new connection.
    /// </summary>
    private static async Task<List<string>> StorageQueryAfterAnUnfinishedFormatAndAReconnect(
        Action<Action<ulong>, Action<ulong>> deliverStatus,
        string? identification = null,
        Action<Exception?, TestableSdCardStreamingDevice>? inspect = null,
        string reply = "1048576000,2097152000")
    {
        using var cts = new CancellationTokenSource();
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();
        var oldConnection = device.StatusReaderForThisConnection();
        oldConnection(1001);
        device.CannedTextResponse = new List<string> { "1,0" };
        device.AfterSend = data =>
        {
            if (data == "SYSTem:STORage:SD:FORmat")
            {
                cts.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.FormatSdCardAsync(cts.Token));

        device.AfterSend = null;
        device.Disconnect();
        device.Connect();
        deliverStatus(oldConnection, device.StatusReaderForThisConnection());

        device.SentMessages.Clear();
        device.CannedTextResponse = new List<string> { reply };
        device.IdentificationAnswer = identification;
        var failure = await Record.ExceptionAsync(() => device.GetSdCardStorageAsync());
        var sent = Sent(device).ToList();
        inspect?.Invoke(failure, device);
        return sent;
    }

    [Fact]
    public async Task FormatSdCardAsync_LateStatusFromTheOldConnection_DoesNotHandTheNewBoardTheFormatCleanup()
    {
        // Codex review on #1138 (#1155 case 2): a status read on the old connection whose callback
        // ran after the reconnect was taken as the new connection's identity. The next SD operation
        // then asked the new board, which had not identified itself yet, for the old format's
        // status and sent it SD:ENAble 0 and LAN:ENAbled 1.
        var sent = await StorageQueryAfterAnUnfinishedFormatAndAReconnect(
            (oldConnection, _) => oldConnection(1001),
            identification: "DAQiFi,Nq1,00000000000007D2,01-02");

        Assert.DoesNotContain("SYSTem:STORage:SD:FORmat?", sent);
        Assert.Equal(
            new[]
            {
                "*IDN?",
                "SYSTem:StopStreamData",
                "SYSTem:ERRor?",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STORage:SD:SPACe?",
                "SYSTem:ERRor?",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:COMMunicate:LAN:ENAbled 1",
            },
            sent);
    }

    [Fact]
    public async Task FormatSdCardAsync_StatusReadOnTheNewConnection_StillDrivesTheFormatCheck()
    {
        // The control: the same board reporting on the connection that is up now is identified,
        // so the next SD operation asks it whether the unfinished format is over.
        var sent = await StorageQueryAfterAnUnfinishedFormatAndAReconnect(
            (_, newConnection) => newConnection(1001));

        Assert.Equal("SYSTem:STORage:SD:FORmat?", sent[0]);
    }

    [Theory]
    [InlineData("DAQiFi,Nq1,00000000000007D2,01-02")]
    [InlineData("DAQiFi,Nq1,0,01-02")]
    [InlineData("DAQiFi,Nq1,0000000000000000,01-02")]
    public async Task FormatSdCardAsync_ReconnectWithNoStatusYet_AnotherBoardAnswers_ItsCardIsFree(string identification)
    {
        // The second board has firmware that gives no serial number: nothing could ever end the
        // claim, so it is released as before.
        var sent = await StorageQueryAfterAnUnfinishedFormatAndAReconnect(
            (_, _) => { },
            identification,
            (failure, _) => Assert.Null(failure));

        Assert.Equal("*IDN?", sent[0]);
        Assert.DoesNotContain("SYSTem:STORage:SD:FORmat?", sent);
        Assert.Contains("SYSTem:STORage:SD:SPACe?", sent);
    }

    [Fact]
    public async Task FormatSdCardAsync_ReconnectWithNoStatusYet_TheSameBoardAnswers_IsAskedWhetherTheFormatIsOver()
    {
        // #1155: the storage query ran its bus switch on a card that was still formatting, because a
        // board that had not reported a status yet was taken for another one.
        var sent = await StorageQueryAfterAnUnfinishedFormatAndAReconnect(
            (_, _) => { },
            "banner DAQiFi,Nq1,00000000000003E9,01-02",
            (failure, _) => Assert.IsType<SdCardBusyException>(failure),
            reply: "1,20");

        Assert.Equal(new[] { "*IDN?", "SYSTem:STORage:SD:FORmat?" }, sent);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("DAQiFi,Nq1,0000000000003E9,01-02")] // board 1001 with one zero lost
    [InlineData("DAQiFi,Nq1,000000000000000,01-02")] // 15 zeros: the lost digit can be any
    [InlineData("DAQiFi,Nq1,0")]
    public async Task FormatSdCardAsync_ReconnectWithNoStatusYet_NoClearAnswer_KeepsTheCardUntilTheBoardSaysWhichOneItIs(
        string? identification)
    {
        TestableSdCardStreamingDevice? device = null;
        var sent = await StorageQueryAfterAnUnfinishedFormatAndAReconnect(
            (_, _) => { },
            identification,
            (failure, tested) =>
            {
                Assert.IsType<SdCardBusyException>(failure);
                device = tested;
            });

        Assert.Equal(new[] { "*IDN?" }, sent);

        // A status then says that it is another board, and its card is free.
        device!.ReportSerialNumber(2002);
        device.SentMessages.Clear();

        var storage = await device.GetSdCardStorageAsync();

        Assert.Equal(1_048_576_000L, storage.FreeBytes);
        Assert.DoesNotContain("*IDN?", Sent(device));
        Assert.DoesNotContain("SYSTem:STORage:SD:FORmat?", Sent(device));
    }

    [Fact]
    public async Task FormatSdCardAsync_ReconnectWithNoStatusYet_TheQuestionIsCancelled_KeepsTheCard()
    {
        TestableSdCardStreamingDevice? device = null;
        await StorageQueryAfterAnUnfinishedFormatAndAReconnect((_, _) => { }, inspect: (_, tested) => device = tested);
        using var cts = new CancellationTokenSource();
        device!.AfterSend = data =>
        {
            if (data == "*IDN?")
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => device.GetSdCardStorageAsync(cts.Token));

        device.AfterSend = null;
        device.SentMessages.Clear();
        await Assert.ThrowsAsync<SdCardBusyException>(() => device.GetSdCardStorageAsync());
        Assert.Equal(new[] { "*IDN?" }, Sent(device));
    }

    #region GetSdCardStorageAsync Tests

    [Fact]
    public async Task GetSdCardStorageAsync_OverUsb_SendsTheQueryBetweenTheBusSwitchAndItsRestore()
    {
        // The defensive stop even though nothing is streaming (#118), the bus switch, one space
        // query with the error-queue read that carries its verdict (#1145), and the restore, in
        // that order — and the answer parsed into the result.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "1048576000,2097152000" };
        device.Connect();
        Assert.False(device.IsStreaming);

        var storage = await device.GetSdCardStorageAsync();

        Assert.Equal(
            new[]
            {
                "SYSTem:StopStreamData",
                // The error queue read empty, so the queue reply ending the exchange is its own (#1145).
                "SYSTem:ERRor?",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STORage:SD:SPACe?",
                "SYSTem:ERRor?",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:COMMunicate:LAN:ENAbled 1",
            },
            Sent(device));
        Assert.Equal(1_048_576_000L, storage.FreeBytes);
        Assert.Equal(2_097_152_000L, storage.TotalBytes);
        Assert.Equal(1_048_576_000L, storage.UsedBytes);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WithScpiError_RetriesAndReturnsStorage()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -200, \"Execution error\"" });
        device.ResponseSequence.Enqueue(new List<string> { "1024,4096" });
        device.Connect();

        var storage = await device.GetSdCardStorageAsync();

        Assert.Equal(1024L, storage.FreeBytes);
        Assert.Equal(4096L, storage.TotalBytes);
        Assert.Equal(2, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WithPersistentScpiError_ThrowsSdCardOperationException()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -200, \"Execution error\"" });
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -200, \"Execution error\"" });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardOperationException>(
            () => device.GetSdCardStorageAsync());
        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Contains("**ERROR", ex.LastScpiError);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WithUndefinedHeaderError_ThrowsFeatureNotSupportedException()
    {
        // -113 "Undefined header" means the firmware doesn't recognize the storage query at
        // all (e.g. it predates the version that introduced it) — a distinct, typed failure
        // from a generic SdCardOperationException.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with
        {
            FirmwareVersion = "3.4.3",
            DeviceType = DeviceType.Nyquist1
        });
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -113, \"Undefined header\"" });
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -113, \"Undefined header\"" });
        device.Connect();

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.GetSdCardStorageAsync());

        Assert.Equal(2, device.ExecuteTextCommandCallCount);
        Assert.Equal(DeviceFeature.SdStorageQuery, ex.Feature);
        Assert.Equal(DaqifiStreamingDevice.MinimumSupportedFirmware, ex.RequiredVersion);
        Assert.Equal("3.4.3", ex.ActualVersion);
        Assert.Equal(DeviceType.Nyquist1, ex.Board);
        Assert.Equal(new[] { "**ERROR: -113, \"Undefined header\"", "0,\"No error\"" }, ex.RawDeviceResponse);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WithSpaceDelimitedUndefinedHeaderError_ThrowsFeatureNotSupportedException()
    {
        // The shared ScpiResponseClassifier treats ':', space, and tab as equally valid
        // delimiters after the ERROR token, so the -113 code parser must recognize a
        // space-delimited line too, not just the colon-delimited form.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR -113, \"Undefined header\"" });
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR -113, \"Undefined header\"" });
        device.Connect();

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.GetSdCardStorageAsync());

        Assert.Equal(DeviceFeature.SdStorageQuery, ex.Feature);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WithUndefinedHeaderError_AndUnknownDeviceType_LeavesBoardNull()
    {
        // Metadata.DeviceType defaults to Unknown until a part number has been reported;
        // that sentinel should not be forwarded as a "known" board.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -113, \"Undefined header\"" });
        device.ResponseSequence.Enqueue(new List<string> { "**ERROR: -113, \"Undefined header\"" });
        device.Connect();

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.GetSdCardStorageAsync());

        Assert.Null(ex.Board);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_WithNoSdCardDetected_ThrowsSdCardNotPresentException()
    {
        // A card that is really absent answers "no card" to the first query and to all of
        // its rechecks (#896), and only then is reported absent.
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        EnqueueAbsentCard(device, new List<string>
        {
            "Error !! No SD Card Detected",
            "**ERROR: -200, \"Execution error\""
        });
        device.Connect();

        var ex = await Assert.ThrowsAsync<SdCardNotPresentException>(
            () => device.GetSdCardStorageAsync());
        Assert.Contains("**ERROR", ex.LastScpiError);
        Assert.Equal(AbsentCardExchanges, device.ExecuteTextCommandCallCount);
    }

    [Fact]
    public async Task GetSdCardStorageAsync_OnError_StillRestoresLanInterface()
    {
        var device = new RetryableSdCardStreamingDevice("TestDevice");
        EnqueueAbsentCard(device, new List<string> { "Error !! No SD Card Detected", "**ERROR: -200" });
        device.Connect();

        await Assert.ThrowsAsync<SdCardNotPresentException>(
            () => device.GetSdCardStorageAsync());

        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Contains("SYSTem:STORage:SD:ENAble 0", sentCommands);
        Assert.Contains("SYSTem:COMMunicate:LAN:ENAbled 1", sentCommands);
    }

    #endregion

    #region CheckSdCardSpaceAsync Tests

    [Fact]
    public async Task CheckSdCardSpaceAsync_WhenNearlyFull_RaisesWarningAndReturnsResult()
    {
        // 50 MB free of a 4 GB card — below the 100 MB default floor.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "52428800,4294967296" };
        device.Connect();

        LowSdSpaceWarningEventArgs? raised = null;
        device.LowSdSpaceWarning += (_, e) => raised = e;

        var result = await device.CheckSdCardSpaceAsync();

        Assert.True(result.ShouldWarn);
        Assert.True(result.IsNearlyFull);
        Assert.NotNull(raised);
        Assert.Same(result, raised!.Result);
    }

    [Fact]
    public async Task CheckSdCardSpaceAsync_WarningSenderIsTheDevice()
    {
        // The space check now lives in a collaborator, but the event belongs to the device's
        // public surface: subscribers key off the sender to tell devices apart. Nothing
        // asserted this before the split — every existing subscriber discards the sender —
        // so a collaborator raising the event in its own name would have been a silent,
        // compile-clean behavior change (#344).
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "52428800,4294967296" };
        device.Connect();

        object? sender = null;
        device.LowSdSpaceWarning += (s, _) => sender = s;

        await device.CheckSdCardSpaceAsync();

        Assert.Same(device, sender);
    }

    [Fact]
    public async Task CheckSdCardSpaceAsync_WhenAWarningHandlerThrows_StillReturnsTheResultAndWarnsTheOthers()
    {
        // The warning is advisory: a broken handler must not make the space check fail (#1247).
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "52428800,4294967296" };
        device.Connect();

        var laterHandlerRuns = 0;
        device.LowSdSpaceWarning += (_, _) => throw new InvalidOperationException("broken handler");
        device.LowSdSpaceWarning += (_, _) => laterHandlerRuns++;

        var result = await device.CheckSdCardSpaceAsync();

        Assert.True(result.ShouldWarn);
        Assert.Equal(1, laterHandlerRuns);
    }

    [Fact]
    public async Task CheckSdCardSpaceAsync_WhenPlentyOfSpace_DoesNotRaiseWarning()
    {
        // ~3.7 GB free of a 4 GB card.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "4000000000,4294967296" };
        device.Connect();

        var raisedCount = 0;
        device.LowSdSpaceWarning += (_, _) => raisedCount++;

        var result = await device.CheckSdCardSpaceAsync();

        Assert.False(result.ShouldWarn);
        Assert.Equal(0, raisedCount);
    }

    [Fact]
    public async Task CheckSdCardSpaceAsync_WithEstimateThatWontFit_RaisesWarning()
    {
        // 200 MB free; an 8 h capture at 8000 B/s (~220 MB) won't fit.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "209715200,4294967296" };
        device.Connect();

        LowSdSpaceWarningEventArgs? raised = null;
        device.LowSdSpaceWarning += (_, e) => raised = e;

        var estimate = new SdCardCaptureEstimate(1000, 4, TimeSpan.FromHours(8), bytesPerSamplePerChannel: 2);
        var result = await device.CheckSdCardSpaceAsync(estimate);

        Assert.True(result.IsInsufficientForCapture);
        Assert.False(result.IsNearlyFull);
        Assert.NotNull(raised);
        Assert.NotNull(result.EstimatedTimeUntilFull);
    }

    [Fact]
    public async Task CheckSdCardSpaceAsync_QueriesSdSpace()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "52428800,4294967296" };
        device.Connect();

        await device.CheckSdCardSpaceAsync();

        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Contains("SYSTem:STORage:SD:SPACe?", sentCommands);
    }

    #endregion

    #region SetSdCardMinimumFreeSpaceAsync Tests

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_WhenConnected_SendsAndConfirms()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice")
        {
            CannedTextResponse = ["52428800"],
        };
        device.Connect();

        await device.SetSdCardMinimumFreeSpaceAsync(52428800);

        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Equal(
            new[] { "SYSTem:STORage:SD:MINFree 52428800", "SYSTem:STORage:SD:MINFree?" },
            sentCommands.TakeLast(2));
    }

    [Fact]
    public async Task SetSdCardMinimumFreeSpaceAsync_WithNegativeValue_Throws()
    {
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.Connect();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => device.SetSdCardMinimumFreeSpaceAsync(-1));
    }

    #endregion

    #region DownloadSdCardFileAsync Tests

    [Fact]
    public async Task DownloadSdCardFileAsync_OverWifi_BelowMinFirmware_ThrowsFeatureNotSupported()
    {
        // Over WiFi (non-USB), SD file transfer requires firmware newer than v3.10.0 (#598/#599,
        // then firmware#1380: a WiFi SD transfer can leave the board refusing TCP, not
        // confirmed fixed up to v3.10.0). A below-minimum reported version gets the typed, actionable feature exception —
        // superseding the old blanket "only supported over USB" InvalidOperationException.
        var device = new TestableNonUsbStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.0" });
        device.Connect();
        using var stream = new MemoryStream();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.DownloadSdCardFileAsync("test.bin", stream));
        Assert.Equal(DeviceFeature.SdFileTransferOverWifi, ex.Feature);
        Assert.Equal(new FirmwareVersion(3, 10, 1, 0, null, 0), ex.RequiredVersion);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_OverWifi_UnparseableFirmware_ThrowsFeatureNotSupported()
    {
        // An unset / unparseable reported version is treated as unsupported over WiFi.
        var device = new TestableNonUsbStreamingDevice("TestDevice");
        device.Connect();
        using var stream = new MemoryStream();

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.DownloadSdCardFileAsync("test.bin", stream));
        Assert.Equal(DeviceFeature.SdFileTransferOverWifi, ex.Feature);
    }

    #region SD-over-WiFi firmware gate (#598/#599 and firmware#1380 — requires firmware newer than v3.10.0)

    [Theory]
    [InlineData("3.10.1")]
    [InlineData("3.11.0")]
    [InlineData("4.0.0")]
    public async Task GetSdCardFilesAsync_OverWifi_AtOrAboveMinFirmware_Succeeds(string firmware)
    {
        var device = new TestableNonUsbSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = firmware });
        // Every version above the gate appends the end-of-listing marker (#794/#796, v3.8.0+).
        device.CannedTextResponse = new List<string> { "Daqifi/log.bin", "__END_OF_LIST__ OK" };
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Single(files);
        var sent = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Contains("SYSTem:STORage:SD:LIST?", sent);
        // Over WiFi the LAN interface must NOT be toggled — disabling it would drop the TCP
        // channel carrying the SD reply (#598/#599: the SPI driver arbitrates instead).
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:ENAbled 0", sent); // DisableNetworkLan
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:ENAbled 1", sent); // EnableNetworkLan
        // The SD subsystem is still toggled (that does not touch the LAN).
        Assert.Contains("SYSTem:STORage:SD:ENAble 1", sent);
    }

    [Fact]
    public async Task SdCardTextOperations_HandTheLanRestoreToTheExchangeAsItsFinalizePhase()
    {
        // #407: the restore has to travel through the exchange's finalize phase, because that
        // is what puts it under the same lock acquisition as the matching switch. This device
        // drops the finalize phase on the floor — so if any restore still reaches the wire, it
        // came from a caller-side finally running after the lock was already released, which is
        // the defect. Every SD text operation is checked, since they share the pairing.
        var device = new FinalizeDroppingSdCardDevice("TestDevice");
        device.CannedTextResponse = new List<string> { "Daqifi/log.bin" };
        device.Connect();

        await device.GetSdCardFilesAsync();
        await device.DeleteSdCardFileAsync("log.bin");

        device.CannedTextResponse = new List<string> { "1024,4096" };
        await device.GetSdCardStorageAsync();

        var sent = device.SentMessages.Select(m => m.Data).ToList();

        // The switch still happened — this is not a device that simply sent nothing.
        Assert.Contains("SYSTem:COMMunicate:LAN:ENAbled 0", sent); // DisableNetworkLan
        Assert.Contains("SYSTem:STORage:SD:ENAble 1", sent);       // EnableStorageSd

        // And the restore did not, because the only route to it was the phase this device
        // discarded.
        Assert.DoesNotContain("SYSTem:COMMunicate:LAN:ENAbled 1", sent); // EnableNetworkLan
        Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", sent);       // DisableStorageSd

        // Three operations, each of which offered the exchange a finalize phase (the listing
        // and the delete send one exchange apiece here; storage the same).
        Assert.Equal(3, device.ExchangesOfferedAFinalizePhase);
        Assert.Equal(0, device.ExchangesWithoutAFinalizePhase);
    }

    [Theory]
    [InlineData("3.10.0")] // not confirmed free of the firmware#1380 TCP wedge
    [InlineData("3.9.2")]
    [InlineData("3.9.1")]
    [InlineData("3.10.1b1")] // a pre-release of the gate version precedes it
    [InlineData("3.8.0")]
    [InlineData("3.7.0")]
    [InlineData("3.6.3")]
    [InlineData("3.5.0")]
    [InlineData("")]
    [InlineData("not-a-version")]
    [InlineData("999999999999999999.0.0")] // overflows Int32 — must fail closed, not crash
    public async Task GetSdCardFilesAsync_OverWifi_BelowMinOrUnparseableFirmware_ThrowsFeatureNotSupported(string firmware)
    {
        var device = new TestableNonUsbSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = firmware });
        device.Connect();

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.GetSdCardFilesAsync());
        Assert.Equal(DeviceFeature.SdFileTransferOverWifi, ex.Feature);
        Assert.Equal(new FirmwareVersion(3, 10, 1, 0, null, 0), ex.RequiredVersion);
        // The gate short-circuits up front — no SD command at all (not even SD:ENAble) may be
        // dispatched over a transport the firmware can't service: below v3.7.0 it stalls on the
        // shared SPI bus, and up to v3.9.1 a WiFi listing can wedge its TCP stack (not confirmed fixed in v3.10.0).
        Assert.DoesNotContain(
            device.SentMessages.Select(m => m.Data),
            command => command.StartsWith("SYSTem:STORage:SD", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("3.4.3")]
    [InlineData("3.0.0b0")]
    [InlineData("3.9.1")] // the WiFi-wedging release reads its SD card fine over USB
    public async Task GetSdCardFilesAsync_OverUsb_IsNotFirmwareGated(string oldFirmware)
    {
        // Over USB the SD file ops are available on all SD-capable firmware — the WiFi gate
        // must NOT apply, even for firmware far below the WiFi minimum.
        var device = new TestableSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = oldFirmware });
        // The marker is framing to the parser on every version, and v3.8.0+ firmware sends it.
        device.CannedTextResponse = new List<string> { "Daqifi/log.bin", "__END_OF_LIST__ OK" };
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Single(files);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_OverWifi_AtMinFirmware_Succeeds()
    {
        var device = new TestableNonUsbSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.1" });
        device.CannedFileData = Encoding.ASCII.GetBytes("hello");
        device.Connect();
        using var stream = new MemoryStream();

        await device.DownloadSdCardFileAsync("data.bin", stream);

        Assert.Equal("hello", Encoding.ASCII.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_OverWifi_BelowMinFirmware_ThrowsFeatureNotSupported()
    {
        var device = new TestableNonUsbSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.0" });
        device.Connect();

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.DeleteSdCardFileAsync("data.bin"));
        Assert.Equal(DeviceFeature.SdFileTransferOverWifi, ex.Feature);
    }

    [Fact]
    public async Task DeleteSdCardFileAsync_OverWifi_AtMinFirmware_Succeeds()
    {
        var device = new TestableNonUsbSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.1" });
        // The delete confirms itself with a listing, which v3.8.0+ firmware ends with the marker.
        device.CannedTextResponse = new List<string> { "__END_OF_LIST__ OK" };
        device.Connect();

        // Passes the gate and completes (no FeatureNotSupportedException).
        await device.DeleteSdCardFileAsync("data.bin");

        Assert.NotEmpty(device.SentMessages);
    }

    [Theory]
    [InlineData("3.10.0")]
    [InlineData("3.9.1")]
    [InlineData("3.6.3")]
    [InlineData("")]
    public async Task GetSdCardStorageAsync_OverWifi_BelowMinFirmware_ThrowsFeatureNotSupported(string firmware)
    {
        // The storage-space query drives the SD card through the same transport-aware interface
        // prep, so it carries the same SD-over-WiFi firmware requirement and must be gated too.
        var device = new TestableNonUsbSdCardStreamingDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = firmware });
        device.Connect();

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => device.GetSdCardStorageAsync());
        Assert.Equal(DeviceFeature.SdFileTransferOverWifi, ex.Feature);
        // The gate short-circuits before any SD command touches the shared SPI bus.
        Assert.DoesNotContain("SYSTem:STORage:SD:SPACe?", device.SentMessages.Select(m => m.Data));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_OverWifi_ChunkedAndThrottledDelivery_ReceivesTheWholeFile()
    {
        // The end-to-end shape of a WiFi download: the firmware clamps every chunk it writes to
        // the TCP buffer at 1024 bytes (#599) and the chunks arrive with gaps, so the terminator
        // lands split across reads and the file is reassembled from a long run of short ones.
        var fileData = new byte[5_000];
        new Random(599).NextBytes(fileData);

        var device = new ChunkedWifiDownloadDevice("TestDevice", fileData, chunkSize: 1024);
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.1" });
        device.Connect();
        using var destination = new MemoryStream();

        var result = await device.DownloadSdCardFileAsync("wifi.bin", destination);

        Assert.Equal(fileData.Length, result.SizeInBytes);
        Assert.Equal(fileData, destination.ToArray());
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_OverWifi_DeviceGoesSilent_StallsOnTheIdleWindow()
    {
        // A socket never surfaces silence of its own accord, so before the inactivity window
        // this sat on the read until the 30-minute download budget expired. It has to give up
        // in the window instead — and say the device stopped feeding it, not that time ran out.
        var device = new SilentWifiDownloadDevice("TestDevice")
        {
            IdleTimeoutOverride = TimeSpan.FromMilliseconds(200)
        };
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.1" });
        device.Connect();
        using var destination = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => WithoutTheFailureGraceAsync(device, () => device.DownloadSdCardFileAsync("wifi.bin", destination)));

        Assert.Equal(SdCardTransferStallReason.NoDataReceived, ex.Reason);
        Assert.Equal(TimeSpan.FromMilliseconds(200), ex.Timeout);
    }

    /// <summary>
    /// Runs a download that fails on this side. Core reports such a failure at the latest 5 s of
    /// the device's clock after it, and reads the rest of the file meanwhile; these devices send no
    /// rest, so each test waited those 5 s. The idle timeout stays in real time.
    /// </summary>
    private static async Task WithoutTheFailureGraceAsync(DaqifiStreamingDevice device, Func<Task> download)
    {
        var clock = new FakeTimeProvider();
        device.SetTimeProviderForTesting(clock);
        var running = download();
        await FakeClockPump.UntilAsync(
            clock, running, TimeSpan.FromMilliseconds(100), "the download did not end.", TimeSpan.FromSeconds(30));
        await running;
    }

    #endregion

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task DownloadSdCardFileAsync_WithNullOrEmptyFileName_ThrowsArgumentException(string? fileName)
    {
        // Arrange
        var device = new TestableDownloadDevice("TestDevice");
        device.Connect();
        using var stream = new MemoryStream();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(
            () => device.DownloadSdCardFileAsync(fileName!, stream));
    }

    [Theory]
    [InlineData("file\".bin")]
    [InlineData("file\n.bin")]
    [InlineData("file;.bin")]
    public async Task DownloadSdCardFileAsync_WithInvalidCharacters_ThrowsArgumentException(string fileName)
    {
        // Arrange
        var device = new TestableDownloadDevice("TestDevice");
        device.Connect();
        using var stream = new MemoryStream();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => device.DownloadSdCardFileAsync(fileName, stream));
        Assert.Equal("fileName", ex.ParamName);
        Assert.Empty(device.SentMessages);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_OverUsb_SendsTheGetBetweenTheBusSwitchAndItsRestore()
    {
        // The defensive stop even though nothing is streaming (#118), the bus switch, the GET,
        // and the restore once the transfer completes, in that order. The restore here is the
        // complement of DownloadSdCardFileAsync_WhenTransferParksIgnoringItsToken_IsAbandonedWithoutARestore:
        // skipping it for an abandoned transfer must not become "the download never restores".
        var device = new TestableDownloadDevice("TestDevice");
        device.CannedFileData = Encoding.ASCII.GetBytes("hello sd card");
        device.Connect();
        Assert.False(device.IsStreaming);
        using var destinationStream = new MemoryStream();

        await device.DownloadSdCardFileAsync("data.bin", destinationStream);

        Assert.Equal(
            new[]
            {
                "SYSTem:StopStreamData",
                "SYSTem:COMMunicate:LAN:ENAbled 0",
                "SYSTem:STORage:SD:ENAble 1",
                "SYSTem:STORage:SD:GET \"data.bin\"",
                "SYSTem:STORage:SD:ENAble 0",
                "SYSTem:COMMunicate:LAN:ENAbled 1",
            },
            device.SentMessages.Select(m => m.Data));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WritesFileDataToDestination()
    {
        // Arrange
        var fileData = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var device = new TestableDownloadDevice("TestDevice");
        device.CannedFileData = fileData;
        device.Connect();
        using var destinationStream = new MemoryStream();

        // Act
        var result = await device.DownloadSdCardFileAsync("data.bin", destinationStream);

        // Assert
        Assert.Equal(fileData, destinationStream.ToArray());
        Assert.Equal("data.bin", result.FileName);
        Assert.Equal(fileData.Length, result.SizeInBytes);
        Assert.True(result.Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ToTempFile_ReturnsFilePath()
    {
        // Arrange
        var fileData = new byte[] { 0x01, 0x02, 0x03 };
        var device = new TestableDownloadDevice("TestDevice");
        device.CannedFileData = fileData;
        device.Connect();

        // Act
        var result = await device.DownloadSdCardFileAsync("data.bin");

        // Assert
        Assert.NotNull(result.FilePath);
        Assert.True(File.Exists(result.FilePath));
        Assert.Equal(fileData, await File.ReadAllBytesAsync(result.FilePath));
        Assert.Equal("data.bin", result.FileName);

        // Cleanup
        File.Delete(result.FilePath);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_StopsStreamingBeforeDownload()
    {
        // Arrange
        var device = new TestableDownloadDevice("TestDevice");
        device.CannedFileData = new byte[] { 0x01 };
        device.Connect();
        device.StartStreaming();
        Assert.True(device.IsStreaming);
        device.SentMessages.Clear();

        using var destinationStream = new MemoryStream();

        // Act
        await device.DownloadSdCardFileAsync("data.bin", destinationStream);

        // Assert — stop streaming command should be sent before the download commands
        var sentCommands = device.SentMessages.Select(m => m.Data).ToList();
        Assert.Equal("SYSTem:StopStreamData", sentCommands[0]);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_MarkerOnlyTransferOnEveryAttempt_ThrowsSdCardEmptyTransferException()
    {
        // Arrange — the device's SD subsystem stays wedged across every GET retry (#264).
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.Connect();
        using var destinationStream = new MemoryStream();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => device.DownloadSdCardFileAsync("data.bin", destinationStream));
        Assert.Equal("data.bin", ex.FileName);
        Assert.Empty(destinationStream.ToArray());

        // Two GET attempts: the initial send plus one retry.
        var getCommands = device.GetCommandCount;
        Assert.Equal(2, getCommands);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_MarkerOnlyThenSuccess_RetriesAndSucceeds()
    {
        // Arrange — the device's first GET wedges (marker-only), the retry succeeds.
        var fileData = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), fileData);
        device.Connect();
        using var destinationStream = new MemoryStream();

        // Act
        var result = await device.DownloadSdCardFileAsync("data.bin", destinationStream);

        // Assert
        Assert.Equal(fileData, destinationStream.ToArray());
        Assert.Equal(fileData.Length, result.SizeInBytes);

        var getCommands = device.GetCommandCount;
        Assert.Equal(2, getCommands);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ListedZeroByteFile_ReturnsEmptyFileWithoutRetrying()
    {
        // Arrange — the listing reports the file as genuinely 0 bytes (an interrupted logging
        // session leaves these on a FAT card). A marker-only transfer is then the correct,
        // complete answer, not a wedged SD subsystem, so it must neither retry nor throw
        // "power-cycle the device" at the user (#398 gap 2).
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.ListingLines.Add("Daqifi/data.bin 0");
        device.Connect();
        await device.GetSdCardFilesAsync();
        device.SentMessages.Clear();

        using var destinationStream = new MemoryStream();

        // Act
        var result = await device.DownloadSdCardFileAsync("data.bin", destinationStream);

        // Assert
        Assert.Equal(0, result.SizeInBytes);
        Assert.Empty(destinationStream.ToArray());

        var getCommands = device.GetCommandCount;
        Assert.Equal(1, getCommands);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_MissingFileOnV390_ReadsTheErrorQueueAndThrowsSdCardFileNotFoundException()
    {
        // End to end through the device's real error-queue drain (#959): the open failure the
        // firmware queued is read with SYSTem:ERRor?, and the queue is read until it is empty.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            FirmwareVersion = "3.9.0",
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.ErrorQueuedByGet = "-256,\"File name not found\"";
        device.Connect();
        using var destinationStream = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardFileNotFoundException>(
            () => device.DownloadSdCardFileAsync("missing.bin", destinationStream));

        Assert.Equal("missing.bin", ex.FileName);
        Assert.Equal(-256, ex.ScpiErrorCode);
        Assert.Empty(device.QueuedErrors);

        // The empty queue ahead of the GET answers "No error" once. Ahead of the retry and after
        // it, each read pops one entry and then gets "No error". No *CLS, so the status
        // registers are left alone.
        var errorQueries = device.SentMessages.Count(m => m.Data == ScpiMessageProducer.GetSystemError.Data);
        Assert.Equal(5, errorQueries);
        Assert.DoesNotContain(device.SentMessages, m => m.Data == "*CLS");
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_MissingFileOnV390_AnotherCallerAtTheCaptureBoundary_WaitsForTheDownload()
    {
        // Review on #967, through the device's real operation lock: another caller that reads
        // the error queue the moment a capture ends must wait until the download has read the
        // GET's error, not take it first.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            FirmwareVersion = "3.9.0",
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.ErrorQueuedByGet = "-256,\"File name not found\"";
        device.Connect();

        var competitors = new List<Task<string?>>();
        device.AfterRawCapture = async () =>
        {
            Task<string?> competitor;

            // A flow of its own, so it does not inherit the download's hold on the lock.
            using (ExecutionContext.SuppressFlow())
            {
                competitor = Task.Run(() => device.RunExclusiveAsync(
                    _ => Task.FromResult(device.QueuedErrors.TryDequeue(out var entry) ? entry : null)));
            }

            competitors.Add(competitor);

            // Every chance to run in the gap. It cannot finish before the download does, so this
            // waits the full time; without the lock it would take the -256 well within it.
            await Task.WhenAny(competitor, Task.Delay(TimeSpan.FromMilliseconds(100))).ConfigureAwait(false);
        };
        using var destinationStream = new MemoryStream();

        var ex = await Assert.ThrowsAsync<SdCardFileNotFoundException>(
            () => device.DownloadSdCardFileAsync("missing.bin", destinationStream));

        Assert.Equal(-256, ex.ScpiErrorCode);
        Assert.Equal(2, competitors.Count);
        Assert.All(await Task.WhenAll(competitors), Assert.Null);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_MissingFileOnV380_StillThrowsSdCardEmptyTransferException()
    {
        // Firmware before v3.9.0 queues nothing for an open failure, so the download behaves as
        // it always has: no exchange spent on the error queue.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = DeviceType.Nyquist1,
            FirmwareVersion = "3.8.0",
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.Connect();
        using var destinationStream = new MemoryStream();

        await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => device.DownloadSdCardFileAsync("missing.bin", destinationStream));

        Assert.DoesNotContain(device.SentMessages, m => m.Data == ScpiMessageProducer.GetSystemError.Data);
        Assert.DoesNotContain(device.SentMessages, m => m.Data == "*CLS");
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ListedNonEmptyFile_RetriesThenReportsListedSize()
    {
        // Arrange — the listing says 4096 bytes, so a marker-only transfer really is a wedged
        // SD subsystem: the #264 retry still applies and the failure now carries the evidence.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.ListingLines.Add("Daqifi/data.bin 4096");
        device.Connect();
        await device.GetSdCardFilesAsync();
        device.SentMessages.Clear();

        using var destinationStream = new MemoryStream();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => device.DownloadSdCardFileAsync("data.bin", destinationStream));
        Assert.Equal(4096, ex.ListedSizeInBytes);

        var getCommands = device.GetCommandCount;
        Assert.Equal(2, getCommands);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ShortTransferForListedFile_ThrowsInsteadOfReportingSuccess()
    {
        // Arrange — the listing says 6159 bytes and the device answers the GET with a SCPI
        // error line followed by the end-of-file marker, which is what the bench Nq1 actually
        // does for a file its SD buffer can no longer serve. That used to come back as a
        // successful 34-byte download with the error text standing in for the log (#539).
        var errorLine = Encoding.ASCII.GetBytes("**ERROR: -200, \"Execution error\"\r\n");
        var device = new TestableRetryDownloadDevice(errorLine, errorLine);
        device.ListingLines.Add("Daqifi/data.bin 6159");
        device.Connect();
        await device.GetSdCardFilesAsync();
        device.SentMessages.Clear();

        using var destinationStream = new MemoryStream();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardTruncatedTransferException>(
            () => WithoutTheFailureGraceAsync(device, () => device.DownloadSdCardFileAsync("data.bin", destinationStream)));
        Assert.Equal("data.bin", ex.FileName);
        Assert.Equal(6159, ex.ListedSizeInBytes);
        Assert.Equal(errorLine.Length, ex.BytesReceived);

        // A single GET: unlike the marker-only case this is NOT retried, because the partial
        // bytes are already in the caller's stream and a second attempt would append to them.
        var getCommands = device.GetCommandCount;
        Assert.Equal(1, getCommands);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_ShortTransferFromAPartialListing_IsRefusedToo()
    {
        // #1435: the size from a listing that ended INCOMPLETE still guards the download, and it is
        // newer than the one of the complete listing before it.
        var content = Encoding.ASCII.GetBytes("only a part of the log");
        var device = new TestableRetryDownloadDevice(content, content);
        device.ListingLines.Add("Daqifi/data.bin 10");
        device.Connect();
        await device.GetSdCardFilesAsync();

        device.ListingLines.Clear();
        device.ListingLines.Add("Daqifi/data.bin 6159");
        device.ListingLines.Add("__END_OF_LIST__ INCOMPLETE");
        await Assert.ThrowsAsync<SdCardListIncompleteException>(() => device.GetSdCardFilesAsync());

        using var destinationStream = new MemoryStream();
        var ex = await Assert.ThrowsAsync<SdCardTruncatedTransferException>(
            () => WithoutTheFailureGraceAsync(device, () => device.DownloadSdCardFileAsync("data.bin", destinationStream)));

        Assert.Equal(6159, ex.ListedSizeInBytes);
        Assert.Equal(["data.bin"], device.SdCardFiles.Select(f => f.FileName));
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_DeviceReportsTransferError_ThrowsWithoutRetrying()
    {
        // Arrange — firmware v3.7.3 ends a mid-transfer card read failure with __TRANSFER_ERROR__
        // instead of falling silent. Before this was recognised the marker was written into the
        // file and the download then died on the 20 s idle timeout, reporting a transport stall
        // for what was a device read error (#720).
        var partial = new byte[256];
        new Random(720).NextBytes(partial);
        var device = new TestableRetryDownloadDevice(partial)
        {
            Terminator = Encoding.ASCII.GetBytes("__TRANSFER_ERROR__"),
        };
        device.ListingLines.Add("Daqifi/data.bin 6159");
        device.Connect();
        await device.GetSdCardFilesAsync();
        device.SentMessages.Clear();

        using var destinationStream = new MemoryStream();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardTransferErrorException>(
            () => WithoutTheFailureGraceAsync(device, () => device.DownloadSdCardFileAsync("data.bin", destinationStream)));
        Assert.Equal("data.bin", ex.FileName);
        Assert.Equal(partial.Length, ex.BytesReceived);

        // The partial content is genuine and the marker is not part of it.
        Assert.Equal(partial, destinationStream.ToArray());

        // A single GET: like the short-transfer case this is NOT retried, because those bytes
        // are already in the caller's stream and a second attempt would append to them.
        var getCommands = device.GetCommandCount;
        Assert.Equal(1, getCommands);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_TransferMatchingListedSize_Succeeds()
    {
        // The companion to the case above: a device that serves the whole file still reports a
        // plain success, so the guard cannot be rejecting good downloads.
        var fileData = new byte[512];
        new Random(539).NextBytes(fileData);
        var device = new TestableRetryDownloadDevice(fileData);
        device.ListingLines.Add("Daqifi/data.bin 512");
        device.Connect();
        await device.GetSdCardFilesAsync();

        using var destinationStream = new MemoryStream();

        var result = await device.DownloadSdCardFileAsync("data.bin", destinationStream);

        Assert.Equal(512, result.SizeInBytes);
        Assert.Equal(fileData, destinationStream.ToArray());
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_AmbiguousListedName_FallsBackToConservativeBehavior()
    {
        // Arrange — FAT names are case-insensitive, so a name can match two listed entries that
        // differ only in case, with different sizes. Trusting the first 0 would wave through
        // exactly the wedged-subsystem failure the empty-transfer guard exists to catch, so an
        // ambiguous name is treated as "size unknown". The name is both entries' path, so it is
        // sent as it is and not resolved further. (A file of the same name in another folder is
        // not ambiguous since #1174: the entries are matched on their path in the log directory.
        // A bare name that only two bucket folders hold is refused before the GET; see
        // SdCardOperationsCollaboratorTests.BucketPaths.)
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.ListingLines.Add("Daqifi/data.bin 0");
        device.ListingLines.Add("Daqifi/DATA.bin 4096");
        device.Connect();
        await device.GetSdCardFilesAsync();

        using var destinationStream = new MemoryStream();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => device.DownloadSdCardFileAsync("data.bin", destinationStream));
        Assert.Null(ex.ListedSizeInBytes);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WithoutAPriorListing_FallsBackToConservativeBehavior()
    {
        // Arrange — nothing has been listed, so there is no size to consult and the #264
        // retry-then-throw behavior must stand unchanged.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>());
        device.Connect();
        using var destinationStream = new MemoryStream();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<SdCardEmptyTransferException>(
            () => device.DownloadSdCardFileAsync("data.bin", destinationStream));
        Assert.Null(ex.ListedSizeInBytes);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_ListTerminator_IsNotParsedAsAFileEntry()
    {
        // The #396 end-of-listing terminator shares the response with the listing. It is
        // stripped before parsing, and that stripping is load-bearing for gap 2: the reply
        // "0,\"No error\"" splits on its first space into a path and a size token, so if it
        // ever reached SdCardFileListParser it would become a phantom 0-byte file — which
        // would then be handed to the receiver as a legitimate empty download.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>());
        device.ListingLines.Add("Daqifi/log_20240115_103000.bin 4096");
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        var file = Assert.Single(files);
        Assert.Equal("log_20240115_103000.bin", file.FileName);
        Assert.Equal(4096, file.SizeInBytes);
        Assert.DoesNotContain(files, f => f.FileName.Contains("No error", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, f => f.FileName.StartsWith("0,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetSdCardFilesAsync_UnterminatedFirstAttempt_RetriesThenKeepsSizesIntact()
    {
        // #396 owns a retry-on-unterminated loop around the LIST. Confirm it recovers with the
        // size plumbing intact rather than surfacing an incomplete listing, so gap 2 still has
        // a real size to pass to the receiver after a retried listing.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>())
        {
            UnterminatedAttempts = 1
        };
        device.ListingLines.Add("Daqifi/data.bin 0");
        device.ListingLines.Add("Daqifi/other.bin 2048");
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Equal(2, files.Count);
        Assert.Equal(0, files[0].SizeInBytes);
        Assert.Equal(2048, files[1].SizeInBytes);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_AfterRetriedListing_StillDownloadsZeroByteFileWithoutRetrying()
    {
        // The two retry loops are on different operations (#396's is around the LIST exchange,
        // the GET retry is around the transfer) and must not compound: a listing that needed a
        // retry still yields a listed size of 0, and the download then completes on its FIRST
        // GET rather than inheriting a retry from the listing.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>(), Array.Empty<byte>())
        {
            UnterminatedAttempts = 1
        };
        device.ListingLines.Add("Daqifi/data.bin 0");
        device.Connect();
        await device.GetSdCardFilesAsync();
        device.SentMessages.Clear();

        using var destinationStream = new MemoryStream();

        var result = await device.DownloadSdCardFileAsync("data.bin", destinationStream);

        Assert.Equal(0, result.SizeInBytes);
        var getCommands = device.GetCommandCount;
        Assert.Equal(1, getCommands);
    }

    [Fact]
    public async Task GetSdCardFilesAsync_ListingWithSizes_ExposesReportedSizes()
    {
        // Firmware emits "<path> <size>" per entry; the size is what a later download needs to
        // tell a legitimately empty file from a wedged subsystem, so it must survive parsing.
        var device = new TestableRetryDownloadDevice(Array.Empty<byte>());
        device.ListingLines.Add("Daqifi/log_20240115_103000.bin 4096");
        device.ListingLines.Add("Daqifi/empty.bin 0");
        device.ListingLines.Add("Daqifi/nosize.bin");
        device.Connect();

        var files = await device.GetSdCardFilesAsync();

        Assert.Equal(3, files.Count);
        Assert.Equal(4096, files[0].SizeInBytes);
        Assert.Equal(0, files[1].SizeInBytes);
        Assert.Null(files[2].SizeInBytes);
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTransferParksIgnoringItsToken_IsAbandonedWithoutARestore()
    {
        // #399: against a wedged SD subsystem the transfer parks somewhere that never looks at
        // the token it was handed, so the only thing that can end the call is a deadline the
        // download enforces itself. The deadline runs on the device clock, so a stepped clock
        // decides when it elapses instead of a real-time wait.
        //
        // #407: an abandoned transfer is still running and still owns the transport — that is
        // why the download gate stays held until it unwinds. Sending the LAN restore now would
        // put commands onto a link that transfer is still reading from, on a device that has
        // already stopped answering. The caller is told to reconnect or power-cycle, and both
        // re-establish the interface anyway.
        var clock = new FakeTimeProvider();
        var budget = TimeSpan.FromMinutes(30);
        var device = new ParkedDownloadDevice(ParkMode.Asynchronous, budget);
        device.SetTimeProviderForTesting(clock);
        device.Connect();
        using var destinationStream = new MemoryStream();

        try
        {
            var opTask = device.DownloadSdCardFileAsync("data.bin", destinationStream);
            Assert.True(device.Parked.Wait(TimeSpan.FromSeconds(30)), "the transfer never reached the park.");

            // It waits out the whole budget instead of failing early: the deadline is what ends
            // it, not some unrelated fault.
            clock.Advance(budget);
            Assert.False(opTask.IsCompleted, "the download gave up before its budget elapsed.");

            // Past the hard deadline (the budget plus its grace).
            clock.Advance(TimeSpan.FromMinutes(1));

            // Guard the assertion rather than the test run: if the deadline never fires this
            // fails instead of hanging CI forever.
            var winner = await Task.WhenAny(opTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same((Task)opTask, winner);

            var ex = await Assert.ThrowsAsync<SdCardTransferStalledException>(() => opTask);
            Assert.Contains("data.bin", ex.Message);

            var sent = device.SentCommandsSnapshot();
            Assert.Contains("SYSTem:StopStreamData", sent); // the pre-flight stop did happen
            Assert.DoesNotContain("SYSTem:STORage:SD:ENAble 0", sent);       // DisableStorageSd
            Assert.DoesNotContain("SYSTem:COMMunicate:LAN:ENAbled 1", sent); // EnableNetworkLan
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTransferParksSynchronously_StillTimesOut()
    {
        // The suspected park in #399 (a blocking SerialPort.Write on a device that stopped
        // draining) is in the transfer's SYNCHRONOUS prefix — before the first await. Unless
        // that prefix runs on the worker task, it blocks the caller before any deadline can
        // even be armed, and the call never returns a Task at all. Hence the Task.Run: it
        // keeps the test thread free so a regression fails here instead of wedging the run.
        var device = new ParkedDownloadDevice(ParkMode.Synchronous, TimeSpan.FromMilliseconds(300));
        device.Connect();
        using var destinationStream = new MemoryStream();

        try
        {
            var opTask = Task.Run(() => device.DownloadSdCardFileAsync("data.bin", destinationStream));

            var winner = await Task.WhenAny(opTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same((Task)opTask, winner);

            await Assert.ThrowsAsync<SdCardTransferStalledException>(() => opTask);
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenTransferParksIgnoringItsToken_CallerCancellationStillEndsTheCall()
    {
        // The consumer-side stall watchdog described in #399: it cancels its token at 90s and
        // nothing happens, because the parked path never polls it. The download must observe
        // the caller's token itself so cancelling actually ends the await — well before the
        // (deliberately distant) deadline below.
        var device = new ParkedDownloadDevice(ParkMode.Asynchronous, TimeSpan.FromSeconds(60));
        device.Connect();
        using var destinationStream = new MemoryStream();
        using var cts = new CancellationTokenSource();

        try
        {
            var opTask = device.DownloadSdCardFileAsync("data.bin", destinationStream, null, cts.Token);

            // Only cancel once the transfer is genuinely parked, so the test proves the token
            // reaches a call already in flight rather than the up-front guard.
            Assert.True(device.Parked.Wait(TimeSpan.FromSeconds(30)), "Transfer never reached the park.");
            cts.Cancel();

            var winner = await Task.WhenAny(opTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same((Task)opTask, winner);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opTask);
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhileAPreviousTransferIsStillAbandoned_FailsFast()
    {
        // An abandoned transfer still owns the transport, so a retry must be refused rather
        // than start a second reader on the same stream (and stack another blocked thread).
        // A consumer looping over a wedged card's files gets one timeout, then cheap failures.
        var device = new ParkedDownloadDevice(ParkMode.Asynchronous, TimeSpan.FromMilliseconds(300));
        device.Connect();
        using var firstDestination = new MemoryStream();
        using var secondDestination = new MemoryStream();

        try
        {
            await Assert.ThrowsAsync<SdCardTransferStalledException>(
                () => device.DownloadSdCardFileAsync("data.bin", firstDestination));

            // The first transfer is still parked, so the gate is still held. The exception TYPE
            // is what proves the refusal came from the gate: waiting out another deadline would
            // have produced a stall, never SdCardBusyException. The wall-clock
            // bound is only a hang guard, kept loose so a contended CI runner can't fail it.
            var secondCall = device.DownloadSdCardFileAsync("other.bin", secondDestination);
            var winner = await Task.WhenAny(secondCall, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same((Task)secondCall, winner);

            var ex = await Assert.ThrowsAsync<SdCardBusyException>(() => secondCall);
            Assert.Contains("abandoned", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_WhenGateIsHeldAndCallerCancelled_ReportsCancellation()
    {
        // Cancellation outranks the gate: a caller who cancelled should get their own
        // cancellation back, not a report about a different transfer they can do nothing about.
        var device = new ParkedDownloadDevice(ParkMode.Asynchronous, TimeSpan.FromMilliseconds(300));
        device.Connect();
        using var firstDestination = new MemoryStream();
        using var secondDestination = new MemoryStream();

        try
        {
            await Assert.ThrowsAsync<SdCardTransferStalledException>(
                () => device.DownloadSdCardFileAsync("data.bin", firstDestination));

            // Cancel from inside the pre-flight StopStreaming send: that lands in the exact
            // window this guards — after DownloadSdCardFileAsync's entry check, before the
            // gate is examined. A token cancelled before the call would just trip the entry
            // check and prove nothing.
            using var cts = new CancellationTokenSource();
            device.CancelOnNextSend = cts;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => device.DownloadSdCardFileAsync("other.bin", secondDestination, null, cts.Token));
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_AfterAnAbandonedTransferUnwinds_IsAllowedAgain()
    {
        // The gate is a quarantine, not a one-shot latch: once the abandoned worker finally
        // returns, the transport is free and downloads are accepted again.
        var device = new ParkedDownloadDevice(ParkMode.Asynchronous, TimeSpan.FromMilliseconds(300));
        device.Connect();
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => device.DownloadSdCardFileAsync("data.bin", destination));

        // Let the abandoned worker unwind, then wait for the gate to come back.
        device.Release();

        SdCardBusyException? lastRefusal = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                // The park device completes its raw capture without ever calling the transfer
                // body, so an accepted download reports a zero-byte result rather than throwing.
                await device.DownloadSdCardFileAsync("data.bin", destination);
                lastRefusal = null;
                break;
            }
            catch (SdCardBusyException ex)
            {
                lastRefusal = ex;
                await Task.Delay(25);
            }
        }

        Assert.Null(lastRefusal);
    }

    /// <summary>
    /// Just under the 10 s a teardown waits for the operation lock. A disconnect that waits it out
    /// cannot finish sooner than that, so this is not a claim about how fast the machine is.
    /// </summary>
    private static readonly TimeSpan UnderTheTeardownWait = TimeSpan.FromSeconds(9);

    [Fact]
    public async Task Disconnect_AfterACancelledDownloadWhoseWorkerIsStillParked_ClosesTheTransportAtOnce()
    {
        // #1097: the caller cancels, the download returns at once, and the abandoned worker stays
        // parked in a read that only the transport close can end, holding the operation lock.
        // Disconnect used to wait for that lock BEFORE closing the transport, so it sat out its
        // whole 10 s budget. The transport here ends the park the way a closed serial port ends
        // a read, so the test also proves the close is what frees the worker.
        ParkedDownloadDevice? device = null;
        var transport = new DiscardingTransport(onDisconnect: () => device?.Release());
        device = new ParkedDownloadDevice(ParkMode.Asynchronous, TimeSpan.FromSeconds(60), transport);
        device.Connect();
        using var destinationStream = new MemoryStream();
        using var cts = new CancellationTokenSource();

        try
        {
            var download = device.DownloadSdCardFileAsync("data.bin", destinationStream, null, cts.Token);
            Assert.True(device.Parked.Wait(TimeSpan.FromSeconds(30)), "the transfer never reached the park.");
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);

            // On a thread of its own, so a regression fails the bound below instead of
            // blocking the test thread for the full teardown wait.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var disconnect = Task.Factory.StartNew(
                device.Disconnect, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var winner = await Task.WhenAny(disconnect, Task.Delay(TimeSpan.FromSeconds(30)));
            sw.Stop();

            Assert.Same(disconnect, winner);
            await disconnect;
            Assert.True(sw.Elapsed < UnderTheTeardownWait,
                $"Disconnect took {sw.ElapsedMilliseconds} ms behind an abandoned download.");
            Assert.Equal(DeviceState.Disconnected, device.State);
            Assert.False(transport.IsConnected);
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DisconnectAsync_AfterACancelledDownloadWhoseWorkerIsStillParked_ClosesTheTransportAtOnce()
    {
        // The async disconnect has the same lock wait, only off the caller's thread (#1097).
        ParkedDownloadDevice? device = null;
        var transport = new DiscardingTransport(onDisconnect: () => device?.Release());
        device = new ParkedDownloadDevice(ParkMode.Asynchronous, TimeSpan.FromSeconds(60), transport);
        device.Connect();
        using var destinationStream = new MemoryStream();
        using var cts = new CancellationTokenSource();

        try
        {
            var download = device.DownloadSdCardFileAsync("data.bin", destinationStream, null, cts.Token);
            Assert.True(device.Parked.Wait(TimeSpan.FromSeconds(30)), "the transfer never reached the park.");
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var disconnect = device.DisconnectAsync();
            var winner = await Task.WhenAny(disconnect, Task.Delay(TimeSpan.FromSeconds(30)));
            sw.Stop();

            Assert.Same(disconnect, winner);
            await disconnect;
            Assert.True(sw.Elapsed < UnderTheTeardownWait,
                $"DisconnectAsync took {sw.ElapsedMilliseconds} ms behind an abandoned download.");
            Assert.Equal(DeviceState.Disconnected, device.State);
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task Disconnect_WhileADownloadIsStillInFlight_StillWaitsForIt()
    {
        // The other half of #1097: only an ABANDONED download loses the courtesy wait. One the
        // caller still awaits keeps it, so a disconnect does not pull the transport out from
        // under a transfer that is still running.
        ParkedDownloadDevice? device = null;
        var transport = new DiscardingTransport();
        device = new ParkedDownloadDevice(ParkMode.Asynchronous, TimeSpan.FromSeconds(60), transport);
        device.Connect();
        using var destinationStream = new MemoryStream();

        try
        {
            var download = device.DownloadSdCardFileAsync("data.bin", destinationStream);
            Assert.True(device.Parked.Wait(TimeSpan.FromSeconds(30)), "the transfer never reached the park.");

            var disconnect = Task.Factory.StartNew(
                device.Disconnect, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            // Well past the 25 ms slices the teardown wait is cut into: a wait that wrongly
            // skipped the live holder would have closed the transport by now.
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Assert.False(disconnect.IsCompleted, "Disconnect did not wait for a download still in flight.");
            Assert.True(transport.IsConnected, "the transport was closed under a download still in flight.");

            // The transfer ends; the disconnect then gets the lock and finishes.
            device.Release();
            var winner = await Task.WhenAny(disconnect, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same(disconnect, winner);
            await disconnect;
            Assert.Equal(DeviceState.Disconnected, device.State);

            try
            {
                await download;
            }
            catch (Exception)
            {
                // Losing the race with teardown is an accepted outcome; only the order matters.
            }
        }
        finally
        {
            device.Release();
        }
    }

    [Fact]
    public async Task DownloadSdCardFileAsync_SlowButHealthyTransfer_IsNotAborted()
    {
        // The bounding must only end transfers that are stuck. A slow-but-progressing one —
        // a large file, a busy device — has to run to completion untouched.
        var fileData = new byte[240];
        new Random(399).NextBytes(fileData);

        var device = new SlowDownloadDevice(
            fileData,
            chunkSize: 16,
            chunkDelay: TimeSpan.FromMilliseconds(40),
            budget: TimeSpan.FromSeconds(10));
        device.Connect();
        using var destinationStream = new MemoryStream();

        // Act
        var result = await device.DownloadSdCardFileAsync("data.bin", destinationStream);

        // Assert — every byte arrived, and the transfer really did take its time getting here.
        Assert.Equal(fileData, destinationStream.ToArray());
        Assert.Equal(fileData.Length, result.SizeInBytes);
        Assert.True(
            result.Duration >= TimeSpan.FromMilliseconds(200),
            $"Transfer completed in {result.Duration.TotalMilliseconds}ms — too fast to prove a slow transfer survives.");
    }

    #endregion

    /// <summary>
    /// A testable device that returns different responses on successive calls to
    /// ExecuteTextCommandAsync, allowing tests to verify retry behavior.
    /// </summary>
    /// <summary>
    /// Exchanges an SD query makes against a card that is really absent: the first answer and
    /// the three rechecks a "no card" answer gets before it is believed (#896).
    /// </summary>
    private const int AbsentCardExchanges = 4;

    /// <summary>Queues one "no card" reply per exchange an absent card is asked.</summary>
    private static void EnqueueAbsentCard(RetryableSdCardStreamingDevice device, List<string> response)
    {
        for (var i = 0; i < AbsentCardExchanges; i++)
        {
            device.ResponseSequence.Enqueue(new List<string>(response));
        }
    }

    private class RetryableSdCardStreamingDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <inheritdoc cref="TestableSdCardStreamingDevice.SdInterfaceSettleDelay"/>
        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;
        public List<IOutboundMessage<string>> SentMessages { get; } = new();
        public Queue<List<string>> ResponseSequence { get; } = new();
        public int ExecuteTextCommandCallCount { get; private set; }

        /// <summary>
        /// The device's SCPI error queue, oldest first: entries earlier commands left. A lone
        /// <c>SYSTem:ERRor?</c> exchange pops the oldest; once it is empty it answers "No error".
        /// </summary>
        public Queue<string> QueuedErrors { get; } = new();

        /// <summary>How many lone <c>SYSTem:ERRor?</c> exchanges (error-queue reads) were made.</summary>
        public int ErrorQueueReadCount { get; private set; }

        /// <summary>
        /// How many of the next error-queue reads get no reply at all, so the read does not reach
        /// "No error" and pops nothing.
        /// </summary>
        public int UnansweredErrorQueueReads { get; set; }

        /// <inheritdoc cref="TestableSdCardStreamingDevice.UnterminatedAttempts"/>
        public int UnterminatedAttempts { get; set; }

        public RetryableSdCardStreamingDevice(string name)
            : base(name)
        {
        }

        /// <summary>
        /// Reports a USB connection so these LIST retry/parsing tests are not subject to the
        /// SD-over-WiFi firmware gate (which is exercised separately by the non-USB doubles).
        /// </summary>
        public override bool IsUsbConnection => true;

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentMessages.Add(stringMessage);
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            try
            {
                // Honor the exchange's prepare phase the way the real device does: it runs first,
                // before anything this exchange sends (#396).
                if (prepareAsync != null)
                {
                    await prepareAsync(cancellationToken).ConfigureAwait(false);
                }

                var sentBefore = SentMessages.Count;
                setupAction();

                // The error-queue read ahead of each SD exchange (#1145) pops this queue, not
                // the canned SD replies, and is not counted as an SD exchange.
                if (SdCardTestResponses.IsErrorQueueRead(SentMessages, sentBefore, prepareAsync))
                {
                    ErrorQueueReadCount++;
                    if (UnansweredErrorQueueReads > 0)
                    {
                        UnansweredErrorQueueReads--;
                        return Array.Empty<string>();
                    }

                    return new[] { QueuedErrors.Count > 0 ? QueuedErrors.Dequeue() : SdCardTestResponses.NoErrorReply };
                }

                ExecuteTextCommandCallCount++;
                var response = ResponseSequence.Count > 0
                    ? ResponseSequence.Dequeue()
                    : new List<string>();
                var answer = SdCardTestResponses.AnswerErrorQuery(
                    response, SentMessages, sentBefore, ExecuteTextCommandCallCount, UnterminatedAttempts);

                // The queue is FIFO: a terminator this double appended pops an entry an earlier
                // command left, if there is one, ahead of this exchange's "No error".
                if (answer.Count == response.Count + 1 && QueuedErrors.Count > 0)
                {
                    return new List<string>(response) { QueuedErrors.Dequeue() };
                }

                return answer;
            }
            finally
            {
                // Honor the exchange's finalize phase the way the real device does: it runs
                // however the exchange ended, still inside the exchange (#407).
                if (finalizeAsync != null)
                {
                    await finalizeAsync().ConfigureAwait(false);
                }
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Func<CancellationToken, Task> setupActionAsync,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            CancellationToken cancellationToken = default)
        {
            var sentBefore = SentMessages.Count;
            await setupActionAsync(cancellationToken).ConfigureAwait(false);
            ExecuteTextCommandCallCount++;
            var response = ResponseSequence.Count > 0
                ? ResponseSequence.Dequeue()
                : new List<string>();
            return SdCardTestResponses.AnswerErrorQuery(
                response, SentMessages, sentBefore, ExecuteTextCommandCallCount, UnterminatedAttempts);
        }
    }

    /// <summary>
    /// Shared device-behavior helper for the SD card fakes: models the way a live device
    /// answers the <c>SYSTem:ERRor?</c> query that <c>GetSdCardFilesAsync</c> appends to the
    /// listing exchange as an end-of-listing terminator (#396).
    /// </summary>
    private static class SdCardTestResponses
    {
        /// <summary>The reply a healthy device gives to <c>SYSTem:ERRor?</c> with a clean queue.</summary>
        public const string NoErrorReply = "0,\"No error\"";

        /// <summary>
        /// Whether an exchange is a read of the error queue: it sent <c>SYSTem:ERRor?</c> alone,
        /// with no SD bus switch, as the drain ahead of each SD exchange does (#1145).
        /// </summary>
        public static bool IsErrorQueueRead(
            IReadOnlyList<IOutboundMessage<string>> sentMessages,
            int sentBefore,
            Func<CancellationToken, Task>? prepareAsync)
            => prepareAsync == null
                && sentMessages.Count - sentBefore == 1
                && sentMessages[sentBefore].Data == ScpiMessageProducer.GetSystemError.Data;

        /// <summary>
        /// Appends the <c>SYSTem:ERRor?</c> reply to <paramref name="response"/> when the
        /// exchange actually asked for it and this attempt is not one of the
        /// <paramref name="unterminatedAttempts"/> leading attempts being simulated as
        /// unanswered.
        /// </summary>
        public static IReadOnlyList<string> AnswerErrorQuery(
            IReadOnlyList<string> response,
            IReadOnlyList<IOutboundMessage<string>> sentMessages,
            int sentBefore,
            int attemptNumber,
            int unterminatedAttempts)
        {
            if (attemptNumber <= unterminatedAttempts)
            {
                return response;
            }

            var errorQuery = ScpiMessageProducer.GetSystemError.Data;
            var askedForError = false;
            for (var i = sentBefore; i < sentMessages.Count; i++)
            {
                if (sentMessages[i].Data == errorQuery)
                {
                    askedForError = true;
                    break;
                }
            }

            // A canned reply that already ends with its own queue reply (a strict-SCPI refusal such
            // as -241, issue #1145) is the device's whole answer. One that only leads with one is
            // a stale reply ahead of the listing, and still gets this exchange's terminator.
            if (!askedForError
                || (response.Count > 0 && ScpiResponseClassifier.IsSystemErrorReplyLine(response[^1])))
            {
                return response;
            }

            var withTerminator = new List<string>(response) { NoErrorReply };
            return withTerminator;
        }
    }

    /// <summary>
    /// A testable version of DaqifiStreamingDevice that captures sent messages
    /// and returns canned text responses for ExecuteTextCommandAsync.
    /// </summary>
    private class TestableSdCardStreamingDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <summary>
        /// No SPI-bus settle wait by default. Every SD operation pays that period twice —
        /// switching the bus to the card and switching it back — and almost nothing in this class
        /// asserts it; the settle behavior itself is covered by
        /// <c>SdCardOperationsCollaboratorTests</c>, on a stepped clock. Paying it on all 158
        /// tests only made the suite slower.
        /// </summary>
        /// <remarks>
        /// Settable because the three cancellation tests below are the exception: they cancel
        /// while the operation is suspended <em>in</em> this wait, so they need a real window to
        /// land in and set <see cref="SettleDelay"/> back to production's value.
        /// </remarks>
        internal override TimeSpan SdInterfaceSettleDelay => SettleDelay;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;

        /// <summary>
        /// The settle period this double reports. <see cref="TimeSpan.Zero"/> unless a test needs
        /// the operation to actually suspend in the settle wait.
        /// </summary>
        public TimeSpan SettleDelay { get; set; } = TimeSpan.Zero;

        /// <summary>Delivers a status message that reports only <paramref name="serialNumber"/>, as the board on the current connection.</summary>
        public void ReportSerialNumber(ulong serialNumber) =>
            OnStatusMessageReceived(new DaqifiOutMessage { DeviceSn = serialNumber });

        /// <summary>
        /// The status handler a connection's protocol handler gets, built now: a status passed to it
        /// is one read on the connection that is up now, however late it is delivered.
        /// </summary>
        public Action<ulong> StatusReaderForThisConnection()
        {
            var handler = CreateStatusMessageHandler();
            return serialNumber => handler(new DaqifiOutMessage { DeviceSn = serialNumber });
        }

        /// <summary>Production's settle period, for the tests that must suspend inside it.</summary>
        public static readonly TimeSpan RealSettleDelay = TimeSpan.FromMilliseconds(100);
        private int _executeTextCommandCallCount;

        public List<IOutboundMessage<string>> SentMessages { get; } = new();
        public List<string> CannedTextResponse { get; set; } = new();

        /// <summary>
        /// Number of leading text exchanges to answer WITHOUT the <c>SYSTem:ERRor?</c> reply
        /// that <c>GetSdCardFilesAsync</c> uses as its end-of-listing terminator (#396) — i.e.
        /// how many attempts simulate a device that never answered, or stopped answering
        /// part-way through the listing. Defaults to 0, so the fake behaves like a healthy
        /// device and always terminates its listing.
        /// </summary>
        public int UnterminatedAttempts { get; set; }

        /// <summary>
        /// Simulates a USB connection so SD card operations are allowed. A test sets it to false
        /// after the session has started to reach a session that came back over WiFi: logging
        /// itself refuses to start on anything but USB.
        /// </summary>
        public bool UsbConnection { get; set; } = true;

        public override bool IsUsbConnection => UsbConnection;

        public TestableSdCardStreamingDevice(string name)
            : base(name)
        {
        }

        /// <summary>
        /// A device on a real transport, so <see cref="Send{T}"/> reaches the production
        /// <c>Send</c> as well as being recorded. That is where a stop command is tracked, so a
        /// test about what a sent stop does to the session has to use this one.
        /// </summary>
        public TestableSdCardStreamingDevice(string name, IStreamTransport transport)
            : base(name, transport)
        {
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentMessages.Add(stringMessage);
            }

            if (Transport != null)
            {
                base.Send(message);
            }
            else if (!IsConnected)
            {
                throw new DeviceNotConnectedException();
            }

            if (message is IOutboundMessage<string> sent)
            {
                AfterSend?.Invoke(sent.Data);
            }
        }

        /// <summary>The line the device answers <c>*IDN?</c> with, or null for none.</summary>
        public string? IdentificationAnswer { get; set; }

        /// <summary>Runs after a command was sent.</summary>
        public Action<string>? AfterSend { get; set; }

        /// <summary>
        /// The device's SCPI error queue, oldest first. A lone <c>SYSTem:ERRor?</c> exchange pops
        /// the oldest entry; once it is empty the exchange answers "No error" as before.
        /// </summary>
        public Queue<string> QueuedErrors { get; } = new();

        /// <summary>The response timeout each exchange that asked <c>SYSTem:ERRor?</c> passed, in order.</summary>
        public List<TimeSpan?> ErrorQueryResponseTimeouts { get; } = new();

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            try
            {
                // Honor the exchange's prepare phase the way the real device does: it runs first,
                // before anything this exchange sends (#396).
                if (prepareAsync != null)
                {
                    await prepareAsync(cancellationToken).ConfigureAwait(false);
                }

                var sentBefore = SentMessages.Count;

                // Execute the setup action so we can capture the SCPI commands
                setupAction();

                // The question whether the card is off is not an SD exchange.
                if (SentMessages.Count > sentBefore
                    && SentMessages[^1].Data == ScpiMessageProducer.GetStorageSdEnabled.Data)
                {
                    return new[] { "0" };
                }

                if (SentMessages.Count > sentBefore && SentMessages[^1].Data == ScpiMessageProducer.GetDeviceIdentity.Data)
                {
                    return IdentificationAnswer is { } answer ? new[] { answer } : Array.Empty<string>();
                }

                // The error-queue read ahead of each SD exchange (#1145) pops the queue and is not
                // counted as an SD exchange.
                if (SdCardTestResponses.IsErrorQueueRead(SentMessages, sentBefore, prepareAsync))
                {
                    ErrorQueryResponseTimeouts.Add(responseTimeout);
                    return new[] { QueuedErrors.Count > 0 ? QueuedErrors.Dequeue() : SdCardTestResponses.NoErrorReply };
                }

                _executeTextCommandCallCount++;

                var sentNow = SentMessages.Skip(sentBefore).Select(m => m.Data).ToList();
                if (sentNow.Contains(ScpiMessageProducer.GetSystemError.Data))
                {
                    ErrorQueryResponseTimeouts.Add(responseTimeout);
                    if (QueuedErrors.Count > 0)
                    {
                        return new[] { QueuedErrors.Dequeue() };
                    }
                }

                return SdCardTestResponses.AnswerErrorQuery(
                    CannedTextResponse, SentMessages, sentBefore, _executeTextCommandCallCount, UnterminatedAttempts);
            }
            finally
            {
                // Honor the exchange's finalize phase the way the real device does: it runs
                // however the exchange ended, still inside the exchange (#407).
                if (finalizeAsync != null)
                {
                    await finalizeAsync().ConfigureAwait(false);
                }
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Func<CancellationToken, Task> setupActionAsync,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            CancellationToken cancellationToken = default)
        {
            var sentBefore = SentMessages.Count;
            await setupActionAsync(cancellationToken).ConfigureAwait(false);
            _executeTextCommandCallCount++;
            return SdCardTestResponses.AnswerErrorQuery(
                CannedTextResponse, SentMessages, sentBefore, _executeTextCommandCallCount, UnterminatedAttempts);
        }
    }

    /// <summary>
    /// A <see cref="TestableSdCardStreamingDevice"/> that runs the production
    /// <see cref="DaqifiDevice.InitializeAsync"/> and <c>Send</c>: it answers the status request
    /// the way a real device does, and exposes the reconnect hooks so a test can run them in the
    /// order the reconnect loop does.
    /// </summary>
    private sealed class InitializingSdCardDevice : TestableSdCardStreamingDevice
    {
        public InitializingSdCardDevice(string name)
            : base(name, new DiscardingTransport())
        {
        }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            base.Send(message);

            if (message is IOutboundMessage<string> command && command.Data.Contains("SYSInfoPB"))
            {
                OnStatusMessageReceived(new DaqifiOutMessage
                {
                    DevicePn = "Nq1",
                    DeviceSn = 9090539562006014104,
                    DeviceFwRev = "3.8.0",
                    AnalogInPortNum = 2,
                    DigitalPortNum = 2
                });
            }
        }

        public void CaptureSessionAtTheDrop() => CaptureSessionSnapshot();

        public Task<bool> RestoreSessionAfterTheReconnect(ReconnectOptions options) =>
            RestoreSessionSnapshotAsync(options, CancellationToken.None);
    }

    /// <summary>A connected transport whose stream discards writes and has nothing to read.</summary>
    /// <param name="onDisconnect">
    /// Run when the transport is closed. Lets a test end a read that, like a real serial read,
    /// only returns once the port goes away.
    /// </param>
    private sealed class DiscardingTransport(Action? onDisconnect = null) : IStreamTransport
    {
        public bool IsUsbConnection => false;

        public Stream Stream => Stream.Null;
        public bool IsConnected { get; private set; }
        public string ConnectionInfo => IsConnected ? "Mock: Connected" : "Mock: Disconnected";
        public event EventHandler<TransportStatusEventArgs>? StatusChanged;

        public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
            onDisconnect?.Invoke();
            return Task.CompletedTask;
        }

        /// <summary>
        /// Reports the connection as dropped, the way a transport's own loss detection does
        /// (an unplugged port, a dead socket), without anyone calling Disconnect. Unlike a close,
        /// it does not run <c>onDisconnect</c>: it models a read the dead link never returns
        /// from, so a test can show the download notices the loss on its own.
        /// </summary>
        public void SimulateDrop()
        {
            IsConnected = false;
            StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Records how many exchanges were handed a finalize phase and then discards it, so a test
    /// can tell a restore that arrived through the exchange seam (#407) from one that arrived
    /// from a caller's own <c>finally</c> after the lock was released.
    /// </summary>
    private sealed class FinalizeDroppingSdCardDevice : TestableSdCardStreamingDevice
    {
        public FinalizeDroppingSdCardDevice(string name)
            : base(name)
        {
        }

        public int ExchangesOfferedAFinalizePhase { get; private set; }

        public int ExchangesWithoutAFinalizePhase { get; private set; }

        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            if (finalizeAsync != null)
            {
                ExchangesOfferedAFinalizePhase++;
            }
            else if (prepareAsync != null)
            {
                // A bus switch with no restore. The error-queue read ahead of each SD exchange
                // (#1145) switches nothing, so it has nothing to restore.
                ExchangesWithoutAFinalizePhase++;
            }

            return base.ExecuteTextCommandAsync(
                setupAction,
                responseTimeout,
                completionTimeout,
                prepareAsync,
                finalizeAsync: null,
                cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// A testable version of DaqifiStreamingDevice that simulates a USB connection
    /// so DownloadSdCardFileAsync passes the USB transport check.
    /// </summary>
    private class TestableDownloadDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <inheritdoc cref="TestableSdCardStreamingDevice.SdInterfaceSettleDelay"/>
        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;
        private static readonly byte[] EofMarker = Encoding.ASCII.GetBytes("__END_OF_FILE__");

        public List<IOutboundMessage<string>> SentMessages { get; } = new();
        public List<string> CannedTextResponse { get; set; } = new();
        public byte[] CannedFileData { get; set; } = Array.Empty<byte>();

        public TestableDownloadDevice(string name)
            : base(name)
        {
        }

        public override bool IsUsbConnection => true;

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentMessages.Add(stringMessage);
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            try
            {
                // Honor the exchange's prepare phase the way the real device does: it runs first,
                // before anything this exchange sends (#396).
                if (prepareAsync != null)
                {
                    await prepareAsync(cancellationToken).ConfigureAwait(false);
                }

                setupAction();
                return CannedTextResponse;
            }
            finally
            {
                // Honor the exchange's finalize phase the way the real device does: it runs
                // however the exchange ended, still inside the exchange (#407).
                if (finalizeAsync != null)
                {
                    await finalizeAsync().ConfigureAwait(false);
                }
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Func<CancellationToken, Task> setupActionAsync,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            CancellationToken cancellationToken = default)
        {
            await setupActionAsync(cancellationToken).ConfigureAwait(false);
            return CannedTextResponse;
        }

        protected override async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            // Build a stream with file data + EOF marker
            var data = new byte[CannedFileData.Length + EofMarker.Length];
            Array.Copy(CannedFileData, 0, data, 0, CannedFileData.Length);
            Array.Copy(EofMarker, 0, data, CannedFileData.Length, EofMarker.Length);

            using var fakeStream = new MemoryStream(data);
            await rawAction(fakeStream, cancellationToken);
        }
    }

    /// <summary>
    /// A stream that serves a different canned response (file data + EOF marker) per GET
    /// attempt, so tests can simulate a device whose SD subsystem recovers (or doesn't)
    /// across <see cref="DaqifiStreamingDevice.DownloadSdCardFileAsync(string, Stream, IProgress{SdCardTransferProgress}?, CancellationToken)"/>'s
    /// empty-transfer retry. <see cref="AttemptIndex"/> is bumped externally each time the
    /// device sends a new GET command; attempts beyond the last canned response repeat it.
    /// </summary>
    private sealed class MultiAttemptSdFileStream : Stream
    {
        private static readonly byte[] EofMarker = Encoding.ASCII.GetBytes("__END_OF_FILE__");

        private readonly byte[][] _fileDataPerAttempt;
        private int _lastServedAttempt = -1;
        private byte[] _currentBuffer = Array.Empty<byte>();
        private int _position;

        public int AttemptIndex;

        /// <summary>
        /// The terminal marker the fake device appends after each canned response. Defaults to
        /// the end-of-file marker; a test simulating a v3.7.3 read failure sets the
        /// transfer-error one instead.
        /// </summary>
        public byte[] Terminator { get; set; } = EofMarker;

        public MultiAttemptSdFileStream(params byte[][] fileDataPerAttempt)
        {
            _fileDataPerAttempt = fileDataPerAttempt;
        }

        private void PrimeForCurrentAttempt()
        {
            if (_lastServedAttempt == AttemptIndex) return;

            _lastServedAttempt = AttemptIndex;
            var index = Math.Min(AttemptIndex, _fileDataPerAttempt.Length - 1);
            var fileData = _fileDataPerAttempt[index];

            _currentBuffer = new byte[fileData.Length + Terminator.Length];
            Array.Copy(fileData, 0, _currentBuffer, 0, fileData.Length);
            Array.Copy(Terminator, 0, _currentBuffer, fileData.Length, Terminator.Length);
            _position = 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            PrimeForCurrentAttempt();
            var available = _currentBuffer.Length - _position;
            if (available <= 0) return 0;

            var toRead = Math.Min(count, available);
            Array.Copy(_currentBuffer, _position, buffer, offset, toRead);
            _position += toRead;
            return toRead;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Read(buffer, offset, count));
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A testable device whose raw capture stream serves a different response per GET
    /// attempt (see <see cref="MultiAttemptSdFileStream"/>), for exercising
    /// <see cref="DaqifiStreamingDevice.DownloadSdCardFileAsync(string, Stream, IProgress{SdCardTransferProgress}?, CancellationToken)"/>'s
    /// empty-transfer retry.
    /// </summary>
    private class TestableRetryDownloadDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <inheritdoc cref="TestableSdCardStreamingDevice.SdInterfaceSettleDelay"/>
        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;
        private readonly MultiAttemptSdFileStream _stream;
        private int _getCommandCount;
        private int _executeTextCommandCallCount;

        /// <summary>
        /// How many times the file was asked for. Not counted in <see cref="SentMessages"/>, because
        /// a download that failed part-way still sends commands after its caller has the failure.
        /// </summary>
        public int GetCommandCount => Volatile.Read(ref _getCommandCount);

        public List<IOutboundMessage<string>> SentMessages { get; } = new();

        /// <summary>
        /// Lines returned for a SD:LIS? query, so a test can seed the directory listing that
        /// <see cref="DaqifiStreamingDevice.DownloadSdCardFileAsync(string, Stream, IProgress{SdCardTransferProgress}?, CancellationToken)"/>
        /// consults for the file's reported size. The <c>SYSTem:ERRor?</c> end-of-listing
        /// terminator (#396) is appended by the fake, not seeded here.
        /// </summary>
        public List<string> ListingLines { get; } = new();

        /// <summary>
        /// Leading text exchanges to answer WITHOUT the <c>SYSTem:ERRor?</c> terminator, matching
        /// <c>TestableSdCardStreamingDevice</c>. Defaults to 0 so the fake terminates its
        /// listing like a healthy device.
        /// </summary>
        public int UnterminatedAttempts { get; set; }

        /// <summary>
        /// What the device's SCPI error queue holds, oldest first. An exchange that sends nothing
        /// but <c>SYSTem:ERRor?</c> pops the next entry, and an empty queue answers "No error",
        /// which is how the real device answers the drain that follows an empty SD:GET (#959).
        /// </summary>
        public Queue<string> QueuedErrors { get; } = new();

        /// <summary>
        /// The error each SD:GET leaves on <see cref="QueuedErrors"/>, or null for none. The real
        /// device queues it at the next command it receives.
        /// </summary>
        public string? ErrorQueuedByGet { get; set; }

        /// <summary>Runs once each raw capture has finished, however it finished, before the download goes on.</summary>
        public Func<Task>? AfterRawCapture { get; set; }

        public TestableRetryDownloadDevice(params byte[][] fileDataPerAttempt)
            : base("TestDevice")
        {
            _stream = new MultiAttemptSdFileStream(fileDataPerAttempt);
        }

        /// <summary>
        /// The terminal marker the fake appends after each canned response.
        /// </summary>
        public byte[] Terminator
        {
            get => _stream.Terminator;
            set => _stream.Terminator = value;
        }

        public override bool IsUsbConnection => true;

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentMessages.Add(stringMessage);
                if (stringMessage.Data.Contains("SD:GET"))
                {
                    _stream.AttemptIndex = _getCommandCount;
                    Interlocked.Increment(ref _getCommandCount);
                    if (ErrorQueuedByGet != null)
                    {
                        QueuedErrors.Enqueue(ErrorQueuedByGet);
                    }
                }
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            try
            {
                // Honor the exchange's prepare phase the way the real device does: it runs first,
                // before anything this exchange sends (#396).
                if (prepareAsync != null)
                {
                    await prepareAsync(cancellationToken).ConfigureAwait(false);
                }

                var sentBefore = SentMessages.Count;

                setupAction();
                _executeTextCommandCallCount++;

                if (SentMessages.Count == sentBefore + 1
                    && SentMessages[sentBefore].Data == ScpiMessageProducer.GetSystemError.Data)
                {
                    return new[]
                    {
                        QueuedErrors.Count > 0 ? QueuedErrors.Dequeue() : SdCardTestResponses.NoErrorReply,
                    };
                }

                // GetSdCardFilesAsync drives the listing through THIS overload (the SPI switch is
                // the exchange's prepareAsync phase, #406), and terminates it with SYSTem:ERRor?
                // (#396) — so the listing has to be served here and terminated the same way
                // TestableSdCardStreamingDevice does, or Core reads it as incomplete.
                return SdCardTestResponses.AnswerErrorQuery(
                    ListingLines, SentMessages, sentBefore, _executeTextCommandCallCount, UnterminatedAttempts);
            }
            finally
            {
                // Honor the exchange's finalize phase the way the real device does: it runs
                // however the exchange ended, still inside the exchange (#407).
                if (finalizeAsync != null)
                {
                    await finalizeAsync().ConfigureAwait(false);
                }
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Func<CancellationToken, Task> setupActionAsync,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            CancellationToken cancellationToken = default)
        {
            var sentBefore = SentMessages.Count;
            await setupActionAsync(cancellationToken).ConfigureAwait(false);
            _executeTextCommandCallCount++;
            return SdCardTestResponses.AnswerErrorQuery(
                ListingLines, SentMessages, sentBefore, _executeTextCommandCallCount, UnterminatedAttempts);
        }

        protected override async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            try
            {
                await rawAction(_stream, cancellationToken);
            }
            finally
            {
                if (AfterRawCapture != null)
                {
                    await AfterRawCapture().ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// How <see cref="ParkedDownloadDevice"/> simulates a wedged transfer.
    /// </summary>
    private enum ParkMode
    {
        /// <summary>Parks in an awaited task that never observes the token (a read that never returns).</summary>
        Asynchronous,

        /// <summary>Blocks the calling thread outright, before the first await (a blocking write that never drains).</summary>
        Synchronous
    }

    /// <summary>
    /// A device whose raw-capture path parks and never observes the cancellation token it was
    /// handed — the #399 failure mode, where neither the caller's token nor a consumer-side
    /// watchdog can reach whatever the transfer is stuck in. <see cref="Release"/> unblocks the
    /// abandoned worker at the end of the test so it cannot outlive it.
    /// </summary>
    private sealed class ParkedDownloadDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <inheritdoc cref="TestableSdCardStreamingDevice.SdInterfaceSettleDelay"/>
        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;
        private readonly TaskCompletionSource _asyncPark = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _syncPark = new(false);
        private readonly ParkMode _mode;
        private readonly TimeSpan _budget;

        public ParkedDownloadDevice(ParkMode mode, TimeSpan budget)
            : base("TestDevice")
        {
            _mode = mode;
            _budget = budget;
        }

        /// <summary>
        /// A parked device on a real transport, so a teardown runs its whole path: the
        /// operation-lock wait, then the transport close.
        /// </summary>
        public ParkedDownloadDevice(ParkMode mode, TimeSpan budget, IStreamTransport transport)
            : base("TestDevice", transport)
        {
            _mode = mode;
            _budget = budget;
        }

        /// <summary>Set once the transfer has actually reached the park.</summary>
        public ManualResetEventSlim Parked { get; } = new(false);

        /// <summary>
        /// When set, the next <see cref="Send{T}"/> cancels it. Lets a test cancel from inside
        /// the download's pre-flight command, i.e. between its entry guard and the SD-download
        /// gate check.
        /// </summary>
        public CancellationTokenSource? CancelOnNextSend { get; set; }

        public override bool IsUsbConnection => true;

        internal override TimeSpan SdCardDownloadTimeout => _budget;

        /// <summary>Commands this device was asked to send, in order.</summary>
        public List<string> SentCommands { get; } = new();

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                lock (SentCommands)
                {
                    SentCommands.Add(stringMessage.Data);
                }
            }

            // Otherwise swallowed: this device never gets as far as exchanging commands.
            var cancelSource = CancelOnNextSend;
            CancelOnNextSend = null;
            cancelSource?.Cancel();

            var onSend = OnNextSend;
            OnNextSend = null;
            onSend?.Invoke();
        }

        /// <summary>
        /// When set, run inside the next <see cref="Send{T}"/>: the download's pre-flight
        /// command, i.e. after its entry guard and before its transfer starts.
        /// </summary>
        public Action? OnNextSend { get; set; }

        /// <summary>Snapshot of <see cref="SentCommands"/>, safe to read while the abandoned worker runs.</summary>
        public IReadOnlyList<string> SentCommandsSnapshot()
        {
            lock (SentCommands)
            {
                return SentCommands.ToList();
            }
        }

        protected override async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            Parked.Set();

            // Deliberately ignores cancellationToken — that is the whole point.
            if (_mode == ParkMode.Synchronous)
            {
                _syncPark.Wait();
                return;
            }

            await _asyncPark.Task.ConfigureAwait(false);
        }

        /// <summary>Lets the abandoned transfer finish so no thread is left parked after the test.</summary>
        public void Release()
        {
            _asyncPark.TrySetResult();
            _syncPark.Set();
        }
    }

    /// <summary>
    /// A device that serves a healthy file slowly — small chunks with a delay between them —
    /// so tests can show that bounding a stuck download does not abort a progressing one.
    /// </summary>
    private sealed class SlowDownloadDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <inheritdoc cref="TestableSdCardStreamingDevice.SdInterfaceSettleDelay"/>
        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;
        private readonly SlowChunkStream _stream;
        private readonly TimeSpan _budget;

        public SlowDownloadDevice(byte[] fileData, int chunkSize, TimeSpan chunkDelay, TimeSpan budget)
            : base("TestDevice")
        {
            _stream = new SlowChunkStream(fileData, chunkSize, chunkDelay);
            _budget = budget;
        }

        public override bool IsUsbConnection => true;

        internal override TimeSpan SdCardDownloadTimeout => _budget;

        public override void Send<T>(IOutboundMessage<T> message)
        {
            // Not asserted on by the slow-transfer tests.
        }

        protected override async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            await rawAction(_stream, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Serves file data plus the EOF marker in small chunks, pausing between them, to imitate
    /// a large transfer trickling in over USB.
    /// </summary>
    private sealed class SlowChunkStream : Stream
    {
        private static readonly byte[] EofMarker = Encoding.ASCII.GetBytes("__END_OF_FILE__");

        private readonly byte[] _data;
        private readonly int _chunkSize;
        private readonly TimeSpan _chunkDelay;
        private int _position;

        public SlowChunkStream(byte[] fileData, int chunkSize, TimeSpan chunkDelay)
        {
            _data = new byte[fileData.Length + EofMarker.Length];
            Array.Copy(fileData, 0, _data, 0, fileData.Length);
            Array.Copy(EofMarker, 0, _data, fileData.Length, EofMarker.Length);
            _chunkSize = chunkSize;
            _chunkDelay = chunkDelay;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Thread.Sleep(_chunkDelay);
            var available = _data.Length - _position;
            if (available <= 0) return 0;

            var toRead = Math.Min(Math.Min(count, _chunkSize), available);
            Array.Copy(_data, _position, buffer, offset, toRead);
            _position += toRead;
            return toRead;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Task.Delay(_chunkDelay, cancellationToken).ConfigureAwait(false);

            var available = _data.Length - _position;
            if (available <= 0) return 0;

            var toRead = Math.Min(Math.Min(count, _chunkSize), available);
            Array.Copy(_data, _position, buffer, offset, toRead);
            _position += toRead;
            return toRead;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A testable device that reports IsUsbConnection = false to verify
    /// that SD card operations reject non-USB connections.
    /// </summary>
    private class TestableNonUsbStreamingDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <inheritdoc cref="TestableSdCardStreamingDevice.SdInterfaceSettleDelay"/>
        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;
        public TestableNonUsbStreamingDevice(string name)
            : base(name)
        {
        }

        public override bool IsUsbConnection => false;

        public override void Send<T>(IOutboundMessage<T> message)
        {
        }
    }

    /// <summary>
    /// A testable device that reports <see cref="DaqifiStreamingDevice.IsUsbConnection"/> = false
    /// (WiFi/TCP) but can still service SD file operations (list/get/delete), so the
    /// firmware-version gate for SD-over-WiFi can be exercised on the *success* path. Mirrors
    /// <c>TestableDownloadDevice</c> but over a non-USB transport.
    /// </summary>
    private class TestableNonUsbSdCardStreamingDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <inheritdoc cref="TestableSdCardStreamingDevice.SdInterfaceSettleDelay"/>
        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;
        private static readonly byte[] EofMarker = Encoding.ASCII.GetBytes("__END_OF_FILE__");

        public List<IOutboundMessage<string>> SentMessages { get; } = new();
        public List<string> CannedTextResponse { get; set; } = new();
        public byte[] CannedFileData { get; set; } = Array.Empty<byte>();

        public TestableNonUsbSdCardStreamingDevice(string name)
            : base(name)
        {
        }

        public override bool IsUsbConnection => false;

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentMessages.Add(stringMessage);
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            try
            {
                // Honor the exchange's prepare phase the way the real device does: it runs first,
                // before anything this exchange sends (#396).
                if (prepareAsync != null)
                {
                    await prepareAsync(cancellationToken).ConfigureAwait(false);
                }

                var sentBefore = SentMessages.Count;
                setupAction();
                return SdCardTestResponses.AnswerErrorQuery(
                    CannedTextResponse, SentMessages, sentBefore, attemptNumber: 1, unterminatedAttempts: 0);
            }
            finally
            {
                // Honor the exchange's finalize phase the way the real device does: it runs
                // however the exchange ended, still inside the exchange (#407).
                if (finalizeAsync != null)
                {
                    await finalizeAsync().ConfigureAwait(false);
                }
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Func<CancellationToken, Task> setupActionAsync,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            CancellationToken cancellationToken = default)
        {
            var sentBefore = SentMessages.Count;
            await setupActionAsync(cancellationToken).ConfigureAwait(false);
            return SdCardTestResponses.AnswerErrorQuery(
                CannedTextResponse, SentMessages, sentBefore, attemptNumber: 1, unterminatedAttempts: 0);
        }

        protected override async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            var data = new byte[CannedFileData.Length + EofMarker.Length];
            Array.Copy(CannedFileData, 0, data, 0, CannedFileData.Length);
            Array.Copy(EofMarker, 0, data, CannedFileData.Length, EofMarker.Length);

            using var fakeStream = new MemoryStream(data);
            await rawAction(fakeStream, cancellationToken);
        }
    }

    /// <summary>
    /// A WiFi/TCP device whose SD reply arrives the way the firmware actually writes it: in
    /// chunks no larger than the TCP clamp (#599), with a pause between them, and with no
    /// zero-length read to mark the end — a socket that has run out of data simply waits.
    /// </summary>
    private sealed class ChunkedWifiDownloadDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <inheritdoc cref="TestableSdCardStreamingDevice.SdInterfaceSettleDelay"/>
        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;
        private readonly byte[] _fileData;
        private readonly int _chunkSize;

        public ChunkedWifiDownloadDevice(string name, byte[] fileData, int chunkSize)
            : base(name)
        {
            _fileData = fileData;
            _chunkSize = chunkSize;
        }

        public override bool IsUsbConnection => false;

        public override void Send<T>(IOutboundMessage<T> message)
        {
        }

        protected override async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            using var fakeStream = new SlowChunkStream(_fileData, _chunkSize, TimeSpan.FromMilliseconds(1));
            await rawAction(fakeStream, cancellationToken);
        }
    }

    /// <summary>
    /// A WiFi/TCP device that acknowledges the GET and then never sends anything, and — like a
    /// socket — never returns an empty read to say so.
    /// </summary>
    private sealed class SilentWifiDownloadDevice : DaqifiStreamingDevice
    {
        // These doubles answer text exchanges with canned SD replies; echo is reported off
        // here so a download reaches the commands each test is about (#1083).
        internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
            => Task.FromResult<IReadOnlyList<string>>(["-1"]);

        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        /// <inheritdoc cref="TestableSdCardStreamingDevice.SdInterfaceSettleDelay"/>
        internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

        internal override TimeSpan SdNoCardRecheckDelay => TimeSpan.Zero;
        public SilentWifiDownloadDevice(string name)
            : base(name)
        {
        }

        public TimeSpan IdleTimeoutOverride { get; init; } = TimeSpan.FromMilliseconds(200);

        public override bool IsUsbConnection => false;

        internal override TimeSpan SdCardTransferIdleTimeout => IdleTimeoutOverride;

        public override void Send<T>(IOutboundMessage<T> message)
        {
        }

        protected override async Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default)
        {
            using var fakeStream = new SilentStream();
            await rawAction(fakeStream, cancellationToken);
        }

        private sealed class SilentStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                Thread.Sleep(Timeout.Infinite);
                return 0;
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
