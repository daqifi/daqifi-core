using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>A log never replaces a file on the card, unless the caller asked for it (#1130).</summary>
public partial class SdCardOperationsCollaboratorTests
{
    /// <summary>A host on firmware before 3.10.0, which empties a file of the log's name.</summary>
    private static FakeHost HostThatReplacesFiles(params string[] listing)
    {
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        host.SupportedFeatures.Clear();
        if (listing.Length > 0)
        {
            host.EnqueueResponse(listing);
        }

        return host;
    }

    private static bool WasSent(FakeHost host, string command) =>
        host.Calls.Any(call => call.StartsWith("send:" + command, StringComparison.Ordinal));

    [Theory]
    [InlineData("run.bin", "Daqifi/run.bin 10", "run.bin")]
    [InlineData("RUN.bin", "Daqifi/run.bin 10", "run.bin")]
    [InlineData("DAQiFi/run.bin", "Daqifi/P001/run.bin 10", "P001/run.bin")]
    [InlineData("run.bin", "Daqifi/run-2.bin 10", "run-2.bin")] // a large log goes on in this file
    [InlineData("run.bin", "Daqifi/run-9999.bin 10", "run-9999.bin")] // the last one it can go on in
    [InlineData("run.bin.", "Daqifi/run.bin 10", "run.bin")] // the card drops the dot
    public async Task StartSdCardLoggingAsync_WouldReplaceAFile_IsRefusedAndSendsNoStart(
        string name, string listed, string existing)
    {
        var host = HostThatReplacesFiles(listed, NoErrorTerminator);
        var ops = new SdCardOperations(host);

        var refused = await Assert.ThrowsAsync<SdCardLogStartRefusedException>(() => ops.StartSdCardLoggingAsync(name));

        Assert.Equal(name, refused.FileName);
        Assert.Equal(existing, refused.ExistingFile);
        Assert.Empty(refused.RawDeviceResponse);
        Assert.False(WasSent(host, "SYSTem:STORage:SD:FILE"));
        Assert.False(WasSent(host, "SYSTem:StartStreamData"));
        Assert.False(host.IsLoggingToSdCard);
    }

    [Theory]
    [InlineData("Daqifi/other.bin 10")]
    [InlineData("Daqifi/run.csv 10")]
    [InlineData("Daqifi/run-two.bin 10")]
    [InlineData("Daqifi/run-01.bin 10")]
    [InlineData("Daqifi/run-10000.bin 10")]
    public async Task StartSdCardLoggingAsync_NameIsFree_StartsTheLog(string listed)
    {
        var host = HostThatReplacesFiles(listed, NoErrorTerminator);
        var ops = new SdCardOperations(host);

        await ops.StartSdCardLoggingAsync("run.bin");

        Assert.True(WasSent(host, StartAt100Hz));
        Assert.True(host.IsLoggingToSdCard);
    }

    [Theory]
    [InlineData("run.bin")]
    [InlineData(null)]
    public async Task StartSdCardLoggingAsync_CardCannotBeListed_SendsNoStart(string? name)
    {
        // Nobody knows then whether the name is free.
        var host = HostThatReplacesFiles("Daqifi/a.bin 10");
        host.EnqueueResponse("Daqifi/a.bin 10");
        var ops = new SdCardOperations(host);

        await Assert.ThrowsAsync<SdCardListIncompleteException>(() => ops.StartSdCardLoggingAsync(name));

        Assert.False(WasSent(host, "SYSTem:STORage:SD:FILE"));
        Assert.False(WasSent(host, "SYSTem:StartStreamData"));
        Assert.False(host.IsLoggingToSdCard);
    }

    /// <summary>The clock of the computer went back, so the card has recordings of this second and the next one.</summary>
    [Fact]
    public async Task StartSdCardLoggingAsync_GeneratedNameIsTaken_TakesALaterSecond()
    {
        var host = HostThatReplacesFiles(
            "Daqifi/log_20261223_101010.bin 123", "Daqifi/P001/log_20261223_101011-1.bin 5", NoErrorTerminator);
        host.TimeProvider = new FixedDateTimeProvider();
        var ops = new SdCardOperations(host);

        var recording = await ops.StartSdCardLoggingAsync();

        Assert.Equal("log_20261223_101012.bin", recording.FileName);
        Assert.Contains("send:SYSTem:STORage:SD:FILE \"log_20261223_101012.bin\"", host.Calls);
        Assert.DoesNotContain(host.Calls, call => call.Contains("log_20261223_101010") || call.Contains("log_20261223_101011"));
        Assert.True(WasSent(host, StartAt100Hz));
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_GeneratedNameWithOverwrite_DoesNotListTheCard()
    {
        var host = HostThatReplacesFiles();
        var ops = new SdCardOperations(host);

        await ops.StartSdCardLoggingAsync(overwrite: true);

        Assert.True(WasSent(host, StartAt100Hz));
        Assert.False(WasSent(host, "SYSTem:STORage:SD:LIST?"));
    }

    [Theory]
    [InlineData(true, "SYSTem:STORage:SD:FILE \"run.bin\",1")]
    [InlineData(false, "SYSTem:STORage:SD:FILE \"run.bin\"")]
    public async Task StartSdCardLoggingAsync_OnFirmwareThatProtectsFiles_LeavesTheDecisionToTheDevice(
        bool overwrite, string expected)
    {
        var host = new FakeHost { IsUsbConnection = true, TimeProvider = new NoWaitTimeProvider() };
        var ops = new SdCardOperations(host);

        await ops.StartSdCardLoggingAsync("run.bin", overwrite: overwrite);

        Assert.Contains("send:" + expected, host.Calls);
        Assert.False(WasSent(host, "SYSTem:STORage:SD:LIST?"));
    }

    [Fact]
    public async Task StartSdCardLoggingAsync_AskedToReplaceOnOlderFirmware_SendsTheNameWithoutTheArgument()
    {
        // That firmware answers the argument with -108 and replaces the file without it.
        var host = HostThatReplacesFiles();
        var ops = new SdCardOperations(host);

        await ops.StartSdCardLoggingAsync("run.bin", overwrite: true);

        Assert.Contains("send:SYSTem:STORage:SD:FILE \"run.bin\"", host.Calls);
        Assert.False(WasSent(host, "SYSTem:STORage:SD:LIST?"));
    }
}
