using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Internal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.Internal;

/// <summary>
/// Unit tests for <see cref="DeviceAdministrationOperations"/>, the reboot / ADC-calibration /
/// voltage-precision / friendly-name block extracted from <see cref="DaqifiStreamingDevice"/> (#344).
/// </summary>
/// <remarks>
/// <para>
/// What each command puts on the wire, and that each one refuses a disconnected device, is already
/// pinned through the device by <c>DaqifiStreamingDeviceTests</c>,
/// <c>DaqifiStreamingDeviceFriendlyNameTests</c> and <c>DeviceNotConnectedExceptionTests</c>. Those
/// are deliberately untouched — they are the evidence that the extraction changed nothing, so they
/// are not repeated here.
/// </para>
/// <para>
/// These add the part only a direct test can see: the <b>ordering and the total set of calls back
/// into the host</b>. The fake below throws on every member outside this block's remit, so a future
/// change that reaches for the channels lock, stops a stream, or performs device I/O beyond the one
/// command fails loudly rather than passing quietly.
/// </para>
/// </remarks>
public class DeviceAdministrationOperationsTests
{
    #region Reboot

    [Fact]
    public void Reboot_SendsTheRebootCommandBeforeTearingTheConnectionDown()
    {
        var host = new FakeHost { IsConnected = true };

        new DeviceAdministrationOperations(host).Reboot(TimeSpan.FromSeconds(10));

        // Order is the whole point: disconnecting first would close the transport the reboot
        // command still has to travel over, so the device would never be told to restart.
        Assert.Equal(new[] { "exclusive:enter", "send:SYSTem:REboot", "exclusive:exit", "disconnect" }, host.Calls);
    }

    [Fact]
    public void Reboot_WhenNotConnected_ThrowsAndLeavesTheConnectionAlone()
    {
        var host = new FakeHost { IsConnected = false };

        Assert.Throws<DeviceNotConnectedException>(() => new DeviceAdministrationOperations(host).Reboot(TimeSpan.FromSeconds(10)));

        // The guard runs before anything else, so a refused reboot neither sends nor disconnects.
        Assert.Empty(host.Calls);
    }

    #endregion

    #region Friendly name

    [Fact]
    public async Task SetFriendlyNameAsync_WhenTheDeviceAccepts_ConfirmsTheNameThenTheSaveThenWritesMetadata()
    {
        var host = new FakeHost { IsConnected = true, ExchangeResponse = new[] { NoError } };

        await new DeviceAdministrationOperations(host).SetFriendlyNameAsync("Bench01");

        Assert.Equal(
            new[]
            {
                "exclusive:enter", "drain:16",
                "exchange", "send:SYSTem:DEVice:NAME \"Bench01\"", "send:SYSTem:ERRor?",
                "exchange", "send:SYSTem:DEVice:NAME:SAVE", "send:SYSTem:ERRor?",
                "exclusive:exit",
            },
            host.Calls);
        Assert.Equal("Bench01", host.Metadata.FriendlyName);
    }

    /// <summary>
    /// Firmware 3.10.0 refuses a new name while the device streams. The metadata said the new name
    /// anyway, until the next status message of the device brought the old one back.
    /// </summary>
    [Fact]
    public async Task SetFriendlyNameAsync_WhenTheNameIsRefused_ThrowsSavesNothingAndLeavesMetadataUnchanged()
    {
        var host = new FakeHost { IsConnected = true, ExchangeResponse = new[] { ExecutionError } };
        host.UpdateMetadata(metadata => metadata with { FriendlyName = "Original" });

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => new DeviceAdministrationOperations(host).SetFriendlyNameAsync("Bench01"));

        Assert.Equal(-200, ex.ErrorCode);
        Assert.StartsWith("SYSTem:DEVice:NAME ", ex.Command, StringComparison.Ordinal);
        Assert.DoesNotContain("send:SYSTem:DEVice:NAME:SAVE", host.Calls);
        Assert.Equal("Original", host.Metadata.FriendlyName);
    }

    [Fact]
    public async Task SetFriendlyNameAsync_WhenTheSaveIsRefused_ThrowsAndLeavesMetadataUnchanged()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            ExchangeResponses = { new[] { NoError }, new[] { ExecutionError } },
        };
        host.UpdateMetadata(metadata => metadata with { FriendlyName = "Original" });

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => new DeviceAdministrationOperations(host).SetFriendlyNameAsync("Bench01"));

        Assert.Equal("SYSTem:DEVice:NAME:SAVE", ex.Command);
        Assert.Equal("Original", host.Metadata.FriendlyName);
    }

    /// <summary>The exchanges would lose samples of the stream.</summary>
    [Fact]
    public async Task SetFriendlyNameAsync_WhileStreaming_ThrowsBeforeAnyExchange()
    {
        var host = new FakeHost { IsConnected = true, IsStreaming = true, ExchangeResponse = new[] { NoError } };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DeviceAdministrationOperations(host).SetFriendlyNameAsync("Bench01"));

        Assert.Equal(new[] { "exclusive:enter", "exclusive:exit" }, host.Calls);
        Assert.True(host.IsStreaming);
    }

    /// <summary>The error of an earlier command would be taken for the answer to the name.</summary>
    [Fact]
    public async Task SetFriendlyNameAsync_WhenOlderErrorsCannotBeRead_SendsNothing()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            DrainReachesEmpty = false,
            ExchangeResponse = new[] { ExecutionError },
        };
        host.UpdateMetadata(metadata => metadata with { FriendlyName = "Original" });

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => new DeviceAdministrationOperations(host).SetFriendlyNameAsync("Bench01"));

        Assert.Null(ex.ErrorCode);
        Assert.DoesNotContain(host.Calls, call => call.StartsWith("send:", StringComparison.Ordinal));
        Assert.Equal("Original", host.Metadata.FriendlyName);
    }

    [Fact]
    public async Task SetFriendlyNameAsync_WhenTheDeviceDoesNotAnswer_ThrowsAndLeavesMetadataUnchanged()
    {
        var host = new FakeHost { IsConnected = true };
        host.UpdateMetadata(metadata => metadata with { FriendlyName = "Original" });

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => new DeviceAdministrationOperations(host).SetFriendlyNameAsync("Bench01"));

        Assert.Null(ex.ErrorCode);
        Assert.Equal("Original", host.Metadata.FriendlyName);
    }

    [Fact]
    public async Task SetFriendlyNameAsync_AlreadyCancelled_SendsNothingAndLeavesMetadataUnchanged()
    {
        var host = new FakeHost { IsConnected = true };
        host.UpdateMetadata(metadata => metadata with { FriendlyName = "Original" });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new DeviceAdministrationOperations(host).SetFriendlyNameAsync("Bench01", cts.Token));

        Assert.Empty(host.Calls);
        Assert.Equal("Original", host.Metadata.FriendlyName);
    }

    #endregion

    #region Identify

    [Theory]
    [InlineData(true, "send:SYSTem:IDENtify 1")]
    [InlineData(false, "send:SYSTem:IDENtify 0")]
    public async Task SetIdentifyAsync_ChecksTheGateThenSendsOneCommand(bool enabled, string expectedSend)
    {
        var host = new FakeHost { IsConnected = true, SupportedFeatures = { DeviceFeature.Identify } };

        await new DeviceAdministrationOperations(host).SetIdentifyAsync(enabled);

        // A single write and nothing else: no text exchange, so it stays usable mid-stream.
        Assert.Equal(new[] { "ensure:Identify", expectedSend }, host.Calls);
    }

    [Fact]
    public async Task SetIdentifyAsync_OnFirmwareWithoutIdentify_ThrowsAndSendsNothing()
    {
        var host = new FakeHost { IsConnected = true };

        await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => new DeviceAdministrationOperations(host).SetIdentifyAsync(true));

        Assert.Equal(new[] { "ensure:Identify" }, host.Calls);
    }

    [Fact]
    public async Task SetIdentifyAsync_WhenNotConnected_ThrowsAndTouchesNothing()
    {
        var host = new FakeHost { IsConnected = false, SupportedFeatures = { DeviceFeature.Identify } };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(
            () => new DeviceAdministrationOperations(host).SetIdentifyAsync(true));

        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task SetIdentifyAsync_AlreadyCancelled_ThrowsAndTouchesNothing()
    {
        var host = new FakeHost { IsConnected = true, SupportedFeatures = { DeviceFeature.Identify } };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new DeviceAdministrationOperations(host).SetIdentifyAsync(true, cts.Token));

        Assert.Empty(host.Calls);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData(" 1\r", true)]
    public async Task GetIdentifyAsync_ReadsTheDevicesAnswer(string reply, bool expected)
    {
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            ExchangeResponse = new[] { reply },
        };

        var identifying = await new DeviceAdministrationOperations(host).GetIdentifyAsync();

        Assert.Equal(expected, identifying);
        Assert.Equal(
            new[]
            {
                "ensure:Identify", "exclusive:enter", "drain:16", "exchange",
                "send:SYSTem:IDENtify?", "send:SYSTem:ERRor?", "exclusive:exit",
            },
            host.Calls);
    }

    public static TheoryData<string[], bool> IdentifyAnswersWithAVerdict => new()
    {
        { new[] { "1", "0,\"No error\"" }, true },
        { new[] { "0", "0,\"No error\"" }, false },
        { new[] { "SYSTem:IDENtify?", "1", "SYSTem:ERRor?", "0,\"No error\"" }, true },
    };

    [Theory]
    [MemberData(nameof(IdentifyAnswersWithAVerdict))]
    public async Task GetIdentifyAsync_WhenTheQueueReportsNoError_ReadsTheAnswer(string[] response, bool expected)
    {
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            ExchangeResponse = response,
        };

        Assert.Equal(expected, await new DeviceAdministrationOperations(host).GetIdentifyAsync());
        Assert.Equal(TimeSpan.FromSeconds(1), host.LastCompletionTimeout);
    }

    public static TheoryData<string[]> IdentifyUndefinedHeader => new()
    {
        // Today's firmware: the volunteered line, then the queue's reply.
        { new[] { "**ERROR: -113, \"Undefined header\"", "-113,\"Undefined header\"" } },
        // Strict SCPI firmware (daqifi-nyquist-firmware#1274): the queue only.
        { new[] { "-113,\"Undefined header\"" } },
    };

    [Theory]
    [MemberData(nameof(IdentifyUndefinedHeader))]
    public async Task GetIdentifyAsync_WhenTheQueueSaysUndefinedHeader_ThrowsFeatureNotSupported(string[] response)
    {
        // Issue #1146: the -113 backstop reads the queue, so it still fires once the firmware stops
        // volunteering the **ERROR line.
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            ExchangeResponse = response,
        };

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Equal(DeviceFeature.Identify, ex.Feature);
    }

    public static TheoryData<string[]> IdentifyExecutionError => new()
    {
        { new[] { "**ERROR: -200, \"Execution error\"", "-200,\"Execution error\"" } },
        { new[] { "-200,\"Execution error\"" } },
        // A refusal wins over a 1/0 in the same reply: a value printed alongside a queued error is
        // not one the device stands behind.
        { new[] { "1", "-200,\"Execution error\"" } },
    };

    [Theory]
    [MemberData(nameof(IdentifyExecutionError))]
    public async Task GetIdentifyAsync_WhenTheQueueReportsAnotherError_ThrowsRejected(string[] response)
    {
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            ExchangeResponse = response,
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Contains("rejected", ex.Message, StringComparison.Ordinal);
        Assert.Contains("-200", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetIdentifyAsync_WhenTheDrainStopsEarlyAndAnOlderEntryIsPopped_RetriesAndReadsTheAnswer()
    {
        // Codex review on #1163: the drain lost a reply, so an older -113 was still queued and the
        // query popped it. That entry cannot be blamed on identify, so the query is repeated after
        // a fresh drain, and the clean second attempt answers.
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            DrainResults = { false, true },
            ExchangeResponses =
            {
                new[] { "1", "-113,\"Undefined header\"" },
                new[] { "1", "0,\"No error\"" },
            },
        };

        Assert.True(await new DeviceAdministrationOperations(host).GetIdentifyAsync());
        Assert.DoesNotContain("create-unsupported:Identify", host.Calls);
        Assert.Equal(2, host.Calls.Count(call => call == "send:SYSTem:IDENtify?"));
    }

    public static TheoryData<string[]> IdentifyOwnRefusalAfterALostDrainReply => new()
    {
        // Queue-only firmware (daqifi-nyquist-firmware#1274).
        { new[] { "1", "-200,\"Execution error\"" } },
        // Today's firmware, which also volunteers the **ERROR line.
        { new[] { "1", "**ERROR: -200, \"Execution error\"", "-200,\"Execution error\"" } },
    };

    [Theory]
    [MemberData(nameof(IdentifyOwnRefusalAfterALostDrainReply))]
    public async Task GetIdentifyAsync_WhenTheDrainStopsEarlyAndTheQueryItselfIsRefused_ThrowsRejected(string[] response)
    {
        // Codex review round 2 on #1163: the queue started empty, its clean drain reply was lost,
        // and identify itself printed 1 and queued -200. A missed reply must not turn that refusal
        // into a confirmed answer: a fresh drain re-establishes an empty queue and the repeated
        // query's refusal is then attributable.
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            DrainResults = { false, true },
            ExchangeResponses = { response, response },
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Contains("rejected", ex.Message, StringComparison.Ordinal);
        Assert.Contains("-200", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetIdentifyAsync_WhenEveryDrainStopsEarly_ThrowsUnconfirmedEvenWithAnAnswer()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            DrainReachesEmpty = false,
            ExchangeResponse = new[] { "1", "-113,\"Undefined header\"" },
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Contains("cannot be attributed", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("create-unsupported:Identify", host.Calls);
        Assert.Equal(3, host.Calls.Count(call => call == "send:SYSTem:IDENtify?"));
    }

    [Fact]
    public async Task GetIdentifyAsync_WhenTheDrainStopsEarlyAndNoAnswerArrives_ThrowsUnconfirmedNotUnsupported()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            DrainReachesEmpty = false,
            ExchangeResponse = new[] { "-113,\"Undefined header\"" },
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Contains("cannot be attributed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetIdentifyAsync_WhenTheDrainStopsEarly_AVolunteeredUndefinedHeaderStillMeansUnsupported()
    {
        // The volunteered line is printed as this exchange is processed, not popped from the queue,
        // so an incomplete drain does not change what it says.
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            DrainReachesEmpty = false,
            ExchangeResponse = new[] { "**ERROR: -113, \"Undefined header\"" },
        };

        await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());
    }

    [Fact]
    public async Task GetIdentifyAsync_WhenAStaleErrorLineArrivesWithACleanVerdict_ReadsTheAnswer()
    {
        // The queue was drained first, so its "no error" answers for this query; a volunteered
        // line arriving late from an earlier command does not make the query a refusal.
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            ExchangeResponse = new[] { "**ERROR: -200, \"Execution error\"", "1", "0,\"No error\"" },
        };

        Assert.True(await new DeviceAdministrationOperations(host).GetIdentifyAsync());
    }

    [Fact]
    public async Task GetIdentifyAsync_SkipsAnEchoOfTheQuery()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            ExchangeResponse = new[] { "SYSTem:IDENtify?", "1" },
        };

        Assert.True(await new DeviceAdministrationOperations(host).GetIdentifyAsync());
    }

    public static IEnumerable<object[]> UnreadableIdentifyAnswers()
    {
        // Nothing came back.
        yield return [Array.Empty<string>()];
        // A number, but not one the firmware's 0/1 flag can produce.
        yield return [new[] { "2" }];
        // Only the echo of the query.
        yield return [new[] { "SYSTem:IDENtify?" }];
    }

    [Theory]
    [MemberData(nameof(UnreadableIdentifyAnswers))]
    public async Task GetIdentifyAsync_WhenTheAnswerIsNotOneOrZero_ThrowsRatherThanGuessing(string[] response)
    {
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            ExchangeResponse = response,
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Contains("not 1 or 0", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetIdentifyAsync_WhenTheDeviceDoesNotKnowTheCommand_ThrowsFeatureNotSupported()
    {
        // Past the version gate, but the firmware answers -113 "Undefined header": the device's
        // answer is authoritative (ADR 0001), so it is the typed feature-gating exception.
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            ExchangeResponse = new[] { "**ERROR: -113, \"Undefined header\"" },
        };

        var ex = await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Equal(DeviceFeature.Identify, ex.Feature);
        Assert.Equal(
            new[]
            {
                "ensure:Identify", "exclusive:enter", "drain:16", "exchange",
                "send:SYSTem:IDENtify?", "send:SYSTem:ERRor?", "exclusive:exit",
                "create-unsupported:Identify",
            },
            host.Calls);
    }

    [Fact]
    public async Task GetIdentifyAsync_WhenTheDeviceReportsAnotherError_ThrowsRejected()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            SupportedFeatures = { DeviceFeature.Identify },
            ExchangeResponse = new[] { "**ERROR: -200, \"Execution error\"" },
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Contains("rejected", ex.Message, StringComparison.Ordinal);
        Assert.Contains("-200", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetIdentifyAsync_OnFirmwareWithoutIdentify_ThrowsWithoutAnExchange()
    {
        var host = new FakeHost { IsConnected = true, ExchangeResponse = new[] { "1" } };

        await Assert.ThrowsAsync<FeatureNotSupportedException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Equal(new[] { "ensure:Identify" }, host.Calls);
    }

    [Fact]
    public async Task GetIdentifyAsync_WhenNotConnected_ThrowsAndTouchesNothing()
    {
        var host = new FakeHost { IsConnected = false, SupportedFeatures = { DeviceFeature.Identify } };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(
            () => new DeviceAdministrationOperations(host).GetIdentifyAsync());

        Assert.Empty(host.Calls);
    }

    #endregion

    #region Confirming commands

    /// <summary>The reply a device gives to <c>SYSTem:ERRor?</c> when the queue is clean.</summary>
    private const string NoError = "0,\"No error\"";

    /// <summary>
    /// What the bench saw on a real Nyquist (fw 3.7.2) when its user calibration bank had never been
    /// written — see the evidence on #344.
    /// </summary>
    private const string ExecutionError = "-200,\"Execution error\"";

    /// <summary>
    /// Every confirming command, paired with the command text it must put on the wire. The two
    /// coefficient commands carry arguments, so the expected text is a prefix of what goes out.
    /// </summary>
    public static IEnumerable<object[]> ConfirmingOperations()
    {
        yield return Site("SaveAdcCalibrationAsync", "CONFigure:ADC:SAVEcal", (a, t) => a.SaveAdcCalibrationAsync(t));
        yield return Site("LoadAdcCalibrationAsync", "CONFigure:ADC:LOADcal", (a, t) => a.LoadAdcCalibrationAsync(t));
        yield return Site("SaveFactoryAdcCalibrationAsync", "CONFigure:ADC:SAVEFcal", (a, t) => a.SaveFactoryAdcCalibrationAsync(t));
        yield return Site("LoadFactoryAdcCalibrationAsync", "CONFigure:ADC:LOADFcal", (a, t) => a.LoadFactoryAdcCalibrationAsync(t));
        yield return Site("SaveVoltagePrecisionAsync", "CONFigure:VOLTage:SAVE", (a, t) => a.SaveVoltagePrecisionAsync(t));
        yield return Site("LoadVoltagePrecisionAsync", "CONFigure:VOLTage:LOAD", (a, t) => a.LoadVoltagePrecisionAsync(t));
        yield return Site("UseAdcCalibrationAsync(0)", "CONFigure:ADC:USECal 0", (a, t) => a.UseAdcCalibrationAsync(AdcCalibrationBank.Factory, t));
        yield return Site("UseAdcCalibrationAsync(1)", "CONFigure:ADC:USECal 1", (a, t) => a.UseAdcCalibrationAsync(AdcCalibrationBank.User, t));
        yield return Site("SetAdcCalibrationSlopeAsync", "CONFigure:ADC:chanCALM ", (a, t) => a.SetAdcCalibrationSlopeAsync(2, 1.0025, t));
        yield return Site("SetAdcCalibrationOffsetAsync", "CONFigure:ADC:chanCALB ", (a, t) => a.SetAdcCalibrationOffsetAsync(3, -0.0031, t));

        // The collaborator is internal, so the delegate cannot be typed over it on a public test
        // method — object is the widest type the signature can carry, and Invoke casts it back.
        static object[] Site(string name, string command, Func<DeviceAdministrationOperations, CancellationToken, Task> call)
            => [name, command, call];
    }

    private static Task Invoke(object call, FakeHost host, CancellationToken cancellationToken = default)
        => ((Func<DeviceAdministrationOperations, CancellationToken, Task>)call)(
            new DeviceAdministrationOperations(host), cancellationToken);

    /// <summary>
    /// The shape of a confirming command, in order: drain the error queue, then — in one exchange —
    /// the command and the <c>SYSTem:ERRor?</c> that reads the device's verdict on it. The drain is
    /// what makes the verdict attributable: without it, the entry popped afterwards could belong to
    /// any earlier command. That it happens before the exchange rather than inside it is the whole
    /// reason the ordering is asserted and not just the set of calls. Both run inside one exclusive
    /// block, so no other caller's command can land between the drain and the verdict.
    /// </summary>
    [Theory]
    [MemberData(nameof(ConfirmingOperations))]
    public async Task ConfirmingOperation_WhenTheDeviceAccepts_DrainsThenSendsTheCommandAndReadsTheVerdict(
        string siteName,
        string expectedCommand,
        object call)
    {
        _ = siteName;
        var host = new FakeHost { IsConnected = true, ExchangeResponse = new[] { NoError } };

        await Invoke(call, host);

        Assert.Equal(6, host.Calls.Count);
        Assert.Equal("exclusive:enter", host.Calls[0]);
        Assert.Equal("drain:16", host.Calls[1]);
        Assert.Equal("exchange", host.Calls[2]);
        Assert.StartsWith("send:" + expectedCommand, host.Calls[3], StringComparison.Ordinal);
        Assert.Equal("send:SYSTem:ERRor?", host.Calls[4]);
        Assert.Equal("exclusive:exit", host.Calls[5]);
    }

    /// <summary>
    /// Every confirming variant classifies the same way — a refusal is a refusal whichever command
    /// drew it, and none of them may report success on one.
    /// </summary>
    [Theory]
    [MemberData(nameof(ConfirmingOperations))]
    public async Task ConfirmingOperation_WhenTheDeviceReportsAnError_Throws(
        string siteName,
        string expectedCommand,
        object call)
    {
        _ = siteName;
        var host = new FakeHost { IsConnected = true, ExchangeResponse = new[] { ExecutionError } };

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(() => Invoke(call, host));

        Assert.StartsWith(expectedCommand, ex.Command, StringComparison.Ordinal);
        Assert.Equal(-200, ex.ErrorCode);
        Assert.Equal(new[] { ExecutionError }, ex.RawDeviceResponse);
    }

    /// <summary>
    /// The verdict trails the command, so the exchange must not be allowed to close on the default
    /// 250ms inactivity window: on a device that echoes, the echo starts that clock and a merely-slow
    /// verdict would read as a missing one, failing a command the device had accepted. Same reason the
    /// SD listing raises its own completion window — its terminator is this same query.
    /// </summary>
    [Fact]
    public async Task ConfirmingOperation_AsksForAWindowLongEnoughForTheVerdictToTrailAnEcho()
    {
        var host = new FakeHost { IsConnected = true, ExchangeResponse = new[] { NoError } };

        await new DeviceAdministrationOperations(host).SaveAdcCalibrationAsync();

        Assert.Equal(TimeSpan.FromSeconds(3), host.LastResponseTimeout);
        Assert.Equal(TimeSpan.FromSeconds(1), host.LastCompletionTimeout);
    }

    /// <summary>
    /// With no queue reply in the exchange, a volunteered <c>**ERROR: ...</c> line is the only
    /// verdict there is, so it is classified from the line itself.
    /// </summary>
    [Fact]
    public async Task ConfirmingOperation_WhenOnlyAVolunteeredErrorLineArrives_ThrowsWithThatCode()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            ExchangeResponse = new[] { "**ERROR: -113,\"Undefined header\"" },
        };

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => new DeviceAdministrationOperations(host).SaveVoltagePrecisionAsync());

        Assert.Equal(-113, ex.ErrorCode);
        Assert.Equal(new[] { "**ERROR: -113,\"Undefined header\"" }, ex.RawDeviceResponse);
    }

    /// <summary>
    /// The queue reply is authoritative (#991, #1146): the drain left the queue empty, so a
    /// <c>0,"No error"</c> answers for this command, and a volunteered line beside it can only be a
    /// late one from an earlier command. The same rule every other confirming operation applies
    /// through <see cref="ErrorQueueVerdict"/>.
    /// </summary>
    [Fact]
    public async Task ConfirmingOperation_WhenAStaleErrorLineArrivesWithACleanVerdict_Succeeds()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            ExchangeResponse = new[] { "**ERROR: -113,\"Undefined header\"", NoError },
        };

        await new DeviceAdministrationOperations(host).SaveVoltagePrecisionAsync();
    }

    public static TheoryData<string[]> ConfirmingRefusals => new()
    {
        // Today's firmware: the volunteered line, then the queue's reply.
        { new[] { "**ERROR: -200, \"Execution error\"", ExecutionError } },
        // Strict SCPI firmware (daqifi-nyquist-firmware#1274): the queue only.
        { new[] { ExecutionError } },
    };

    [Theory]
    [MemberData(nameof(ConfirmingRefusals))]
    public async Task ConfirmingOperation_BothFirmwareBehaviours_ReportTheQueuesRefusal(string[] response)
    {
        var host = new FakeHost { IsConnected = true, ExchangeResponse = response };

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => new DeviceAdministrationOperations(host).LoadAdcCalibrationAsync());

        Assert.Equal(-200, ex.ErrorCode);
        Assert.Equal(new[] { ExecutionError }, ex.RawDeviceResponse);
    }

    /// <summary>
    /// <c>ERROR</c> lines the classifier matches but that carry no readable code — a bare token, or a
    /// non-numeric one. These are still refusals, so they must throw; what they must not do is report
    /// a code of <c>0</c>, the one value SCPI reserves for "no error". The raw line survives, since it
    /// is the only diagnostic there is.
    /// </summary>
    [Theory]
    [InlineData("ERROR")]
    [InlineData("**ERROR")]
    [InlineData("ERROR: something went wrong")]
    public async Task ConfirmingOperation_WhenAVolunteeredErrorLineCarriesNoCode_ThrowsWithoutClaimingCodeZero(
        string errorLine)
    {
        var host = new FakeHost { IsConnected = true, ExchangeResponse = new[] { errorLine } };

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => new DeviceAdministrationOperations(host).LoadAdcCalibrationAsync());

        Assert.Null(ex.ErrorCode);
        Assert.Equal(new[] { errorLine }, ex.RawDeviceResponse);
        Assert.Contains(errorLine, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An <c>ERROR</c>-shaped line whose code is <c>0</c> says "no error", so it is not evidence of a
    /// refusal — a device that answers the queue read in that shape rather than the bare one must not
    /// be reported as having rejected a command it accepted. The bare verdict alongside it decides.
    /// </summary>
    [Fact]
    public async Task ConfirmingOperation_WhenAnErrorShapedLineSaysCodeZero_DoesNotTreatItAsARefusal()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            ExchangeResponse = new[] { "**ERROR: 0,\"No error\"", NoError },
        };

        await new DeviceAdministrationOperations(host).LoadAdcCalibrationAsync();
    }

    /// <summary>
    /// An <c>ERROR</c>-shaped line that says code <c>0</c> is the queue's "no error" in the shape
    /// some devices answer <c>SYSTem:ERRor?</c> in, so on its own it confirms the command
    /// (<see cref="ErrorQueueVerdict"/>, #1146), and code 0 never becomes a reported refusal.
    /// </summary>
    [Theory]
    [InlineData("**ERROR: 0,\"No error\"")]
    [InlineData("ERROR: 0,\"No error\"")]
    public async Task ConfirmingOperation_WhenOnlyAnErrorShapedCodeZeroLineArrives_TreatsItAsNoError(
        string errorLine)
    {
        var host = new FakeHost { IsConnected = true, ExchangeResponse = new[] { errorLine } };

        await new DeviceAdministrationOperations(host).LoadAdcCalibrationAsync();
    }

    /// <summary>
    /// The never-zero contract holds at the API boundary too, not just on the paths this collaborator
    /// happens to take: constructing the exception directly with <c>0</c> records "no readable code"
    /// rather than a refusal under SCPI's "no error" value. Normalised rather than rejected, because a
    /// constructor that threw would swap a diagnosable device failure for an argument error.
    /// </summary>
    [Fact]
    public void DeviceCommandFailedException_ConstructedWithCodeZero_ReportsNoCodeAndKeepsTheLine()
    {
        var ex = new DeviceCommandFailedException("CONFigure:ADC:LOADcal", 0, "**ERROR: 0,\"No error\"");

        Assert.Null(ex.ErrorCode);
        Assert.Equal(new[] { "**ERROR: 0,\"No error\"" }, ex.RawDeviceResponse);
        Assert.Equal("CONFigure:ADC:LOADcal", ex.Command);
        Assert.DoesNotContain("rejected", ex.Message, StringComparison.Ordinal);

        // The code is readable — it just says "no error". Claiming otherwise would contradict the
        // line quoted alongside it in the same message.
        Assert.DoesNotContain("no readable", ex.Message, StringComparison.Ordinal);
        Assert.Contains("no error", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeviceCommandFailedException_ConstructedWithARealCode_KeepsIt()
    {
        var ex = new DeviceCommandFailedException("CONFigure:ADC:LOADcal", -200, "-200,\"Execution error\"");

        Assert.Equal(-200, ex.ErrorCode);
        Assert.Contains("rejected", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The guard behind the assertion above: these lines really do classify as SCPI errors while
    /// yielding no code, so the null-code path is reachable rather than theoretical.
    /// </summary>
    [Theory]
    [InlineData("ERROR")]
    [InlineData("**ERROR")]
    [InlineData("ERROR: something went wrong")]
    public void CodelessErrorLines_ClassifyAsScpiErrorsButYieldNoCode(string errorLine)
    {
        Assert.True(ScpiResponseClassifier.IsScpiErrorLine(errorLine));
        Assert.False(ScpiResponseClassifier.TryExtractErrorCode(errorLine, out _));
    }

    public static IEnumerable<object[]> UnreadableVerdicts()
    {
        // Nothing came back at all — a timeout, or a device that stopped answering.
        yield return [Array.Empty<string>()];
        // Something came back, but nothing in it is a SYSTem:ERRor? reply.
        yield return [new[] { "CONFigure:ADC:LOADcal" }];
    }

    /// <summary>
    /// No readable verdict is not a success. The command may or may not have been applied, and saying
    /// so — with a null <see cref="DeviceCommandFailedException.ErrorCode"/> to separate it from a
    /// refusal — is the only honest answer available.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnreadableVerdicts))]
    public async Task ConfirmingOperation_WhenTheVerdictIsUnreadable_ThrowsWithoutAnErrorCode(string[] response)
    {
        var host = new FakeHost { IsConnected = true, ExchangeResponse = response };

        var ex = await Assert.ThrowsAsync<DeviceCommandFailedException>(
            () => new DeviceAdministrationOperations(host).LoadAdcCalibrationAsync());

        Assert.Equal("CONFigure:ADC:LOADcal", ex.Command);
        Assert.Null(ex.ErrorCode);
        Assert.Contains("did not confirm", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A trailing <c>0,"No error"</c> is the verdict even when the device volunteered other output
    /// first — the last error-queue reply in the exchange is the one this command's query drew.
    /// </summary>
    [Fact]
    public async Task ConfirmingOperation_WhenExtraOutputPrecedesACleanVerdict_Succeeds()
    {
        var host = new FakeHost
        {
            IsConnected = true,
            ExchangeResponse = new[] { "CONFigure:ADC:LOADcal", string.Empty, NoError },
        };

        await new DeviceAdministrationOperations(host).LoadAdcCalibrationAsync();
    }

    [Theory]
    [MemberData(nameof(ConfirmingOperations))]
    public async Task ConfirmingOperation_WhenNotConnected_ThrowsAndTouchesNothing(
        string siteName,
        string expectedCommand,
        object call)
    {
        _ = siteName;
        _ = expectedCommand;
        var host = new FakeHost { IsConnected = false };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => Invoke(call, host));

        // Not even the drain: a refused command must not touch the device's error queue.
        Assert.Empty(host.Calls);
    }

    [Theory]
    [MemberData(nameof(ConfirmingOperations))]
    public async Task ConfirmingOperation_AlreadyCancelled_ThrowsAndTouchesNothing(
        string siteName,
        string expectedCommand,
        object call)
    {
        _ = siteName;
        _ = expectedCommand;
        var host = new FakeHost { IsConnected = true };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Invoke(call, host, cts.Token));

        Assert.Empty(host.Calls);
    }

    [Theory]
    [InlineData((AdcCalibrationBank)(-1))]
    [InlineData((AdcCalibrationBank)2)]
    public async Task UseAdcCalibrationAsync_InvalidBank_ThrowsBeforeTouchingTheDevice(AdcCalibrationBank bank)
    {
        var host = new FakeHost { IsConnected = true };

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => new DeviceAdministrationOperations(host).UseAdcCalibrationAsync(bank));

        Assert.Equal("bank", ex.ParamName);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task SetAdcCalibrationSlopeAsync_NegativeChannel_ThrowsBeforeTouchingTheDevice()
    {
        var host = new FakeHost { IsConnected = true };

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => new DeviceAdministrationOperations(host).SetAdcCalibrationSlopeAsync(-1, 1.0));

        Assert.Equal("channelNumber", ex.ParamName);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task SetAdcCalibrationOffsetAsync_NegativeChannel_ThrowsBeforeTouchingTheDevice()
    {
        var host = new FakeHost { IsConnected = true };

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => new DeviceAdministrationOperations(host).SetAdcCalibrationOffsetAsync(-1, 0.0));

        Assert.Equal("channelNumber", ex.ParamName);
        Assert.Empty(host.Calls);
    }

    #endregion

    /// <summary>
    /// An <see cref="IDeviceOperationHost"/> that records, in order, the things this block is
    /// allowed to do to a device: send a command, run a text exchange, drain the error queue, and
    /// (for reboot) disconnect. Everything else throws.
    /// </summary>
    private sealed class FakeHost : IDeviceOperationHost
    {
        private int _sendCount;

        public List<string> Calls { get; } = new();

        public bool IsConnected { get; set; }

        public DeviceMetadata Metadata { get; private set; } = new();

        public void UpdateMetadata(Func<DeviceMetadata, DeviceMetadata> change) => Metadata = change(Metadata);

        /// <summary>1-based index of the send that should throw, or 0 for none.</summary>
        public int FailSendAt { get; set; }

        /// <summary>What a text exchange hands back — the device's side of a confirming command.</summary>
        public IReadOnlyList<string> ExchangeResponse { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Per-exchange answers, used in order before <see cref="ExchangeResponse"/> takes over.
        /// </summary>
        public List<IReadOnlyList<string>> ExchangeResponses { get; } = new();

        private int _exchangeCount;

        /// <summary>The response timeout the last exchange asked for.</summary>
        public TimeSpan? LastResponseTimeout { get; private set; }

        /// <summary>The completion timeout the last exchange asked for.</summary>
        public TimeSpan? LastCompletionTimeout { get; private set; }

        public void Send<T>(IOutboundMessage<T> message)
        {
            if (++_sendCount == FailSendAt)
            {
                throw new InvalidOperationException("transport refused the command");
            }

            Calls.Add("send:" + message.Data);
        }

        public void Disconnect() => Calls.Add("disconnect");

        // Outside this block's remit — reaching for any of these is a regression, not a refinement.
        public bool IsStreaming { get; init; }
        public bool SendStreamStop() => throw new NotSupportedException();
        public int SampleRateHz => throw new NotSupportedException();
        public void StopStreaming() => throw new NotSupportedException();
        public void StartStreaming() => throw new NotSupportedException();
        public IReadOnlyList<IChannel> SnapshotChannels() => throw new NotSupportedException();
        public long ChannelStateVersion => throw new NotSupportedException();
        public void WithChannelsLock(Action action) => throw new NotSupportedException();
        /// <summary>
        /// Runs the setup action so its sends land in <see cref="Calls"/> in order, then answers with
        /// <see cref="ExchangeResponse"/>. The <c>exchange</c> marker is recorded first so a test can
        /// see that the drain happened outside this exchange rather than inside it.
        /// </summary>
        public Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            Assert.Null(prepareAsync);
            Assert.Null(finalizeAsync);

            LastResponseTimeout = responseTimeout;
            LastCompletionTimeout = completionTimeout;

            Calls.Add("exchange");
            setupAction();
            return Task.FromResult(
                _exchangeCount < ExchangeResponses.Count ? ExchangeResponses[_exchangeCount++] : ExchangeResponse);
        }

        public Task<IReadOnlyList<string>> DrainErrorQueueAsync(
            int maxIterations = 256,
            CancellationToken cancellationToken = default)
        {
            Calls.Add("drain:" + maxIterations);
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        /// <summary>Whether the drain read the queue down to "no error"; false models a lost reply.</summary>
        public bool DrainReachesEmpty { get; set; } = true;

        /// <summary>Per-drain results, used in order before <see cref="DrainReachesEmpty"/> takes over.</summary>
        public List<bool> DrainResults { get; } = new();

        private int _drainCount;

        public Task<bool> DrainErrorQueueToEmptyAsync(int maximumIterations, CancellationToken cancellationToken = default)
        {
            Calls.Add("drain:" + maximumIterations);
            return Task.FromResult(_drainCount < DrainResults.Count ? DrainResults[_drainCount++] : DrainReachesEmpty);
        }

        public async Task RunExclusiveAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default)
        {
            Calls.Add("exclusive:enter");
            try
            {
                await operation(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Calls.Add("exclusive:exit");
            }
        }
        public Task ExecuteRawCaptureAsync(
            Func<Stream, CancellationToken, Task> rawAction,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public bool Supports(DeviceFeature feature) => throw new NotSupportedException();

        /// <summary>The features this fake device has; <see cref="EnsureSupported"/> refuses the rest.</summary>
        public HashSet<DeviceFeature> SupportedFeatures { get; init; } = new();

        public void EnsureSupported(DeviceFeature feature)
        {
            Calls.Add("ensure:" + feature);
            if (!SupportedFeatures.Contains(feature))
            {
                throw new FeatureNotSupportedException(feature, null, null, null);
            }
        }

        public FeatureNotSupportedException CreateFeatureNotSupportedException(DeviceFeature feature, IReadOnlyList<string> rawDeviceResponse)
        {
            Calls.Add("create-unsupported:" + feature);
            return new FeatureNotSupportedException(feature, null, null, null, rawDeviceResponse);
        }
        public void RaiseStreamFrameDiscarded(StreamFrameDiscardedEventArgs e) => throw new NotSupportedException();
        public void RaiseGapDetected(TimestampGapEventArgs e) => throw new NotSupportedException();
        public void RaiseRawStreamFrame(DaqifiOutMessage message) => throw new NotSupportedException();
        public Action? PrepareStreamDecodeFailure(Exception error) => throw new NotSupportedException();
    }
}
