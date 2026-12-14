using Daqifi.Core.Device;
using Daqifi.Core.Device.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.Diagnostics;

/// <summary>
/// The diagnostics settings decide success from the SCPI error queue (#991), so each one must give
/// the same answer on today's firmware — which also prints an acknowledgement and a volunteered
/// <c>**ERROR</c> line — and on strict-SCPI firmware that prints neither
/// (daqifi-nyquist-firmware#1274). Every case below runs against both shapes of reply.
/// </summary>
public partial class DeviceDiagnosticsOperationsTests
{
    private const string NoError = "0,\"No error\"";
    private const string ExecutionError = "-200,\"Execution error\"";
    private const string VolunteeredExecutionError = "**ERROR: -200, \"Execution error\"";
    private const string IllegalParameter = "-224,\"Illegal parameter value\"";
    private const string VolunteeredIllegalParameter = "**ERROR: -224, \"Illegal parameter value\"";

    private static readonly string[] LevelDump =
    {
        "POWER: 1 (ceiling 3)",
        "WIFI: 1 (ceiling 3)",
        "SD: 1 (ceiling 3)",
        "USB: 1 (ceiling 3)",
        "SCPI: 1 (ceiling 3)",
        "ADC: 1 (ceiling 3)",
        "DAC: 1 (ceiling 3)",
        "STREAM: 2 (ceiling 3)",
        "ENCODER: 1 (ceiling 3)",
        "GENERAL: 1 (ceiling 3)",
    };

    private static Task RunShortAck(DeviceDiagnosticsOperations ops, string which)
        => which == "clear" ? ops.ClearSystemLogAsync() : ops.TestSystemLogAsync();

    #region ClearSystemLogAsync / TestSystemLogAsync

    public static TheoryData<string, string[]> ShortAckAccepted => new()
    {
        { "clear", new[] { "Log cleared", NoError } },          // today's firmware
        { "clear", new[] { NoError } },                         // strict SCPI
        { "test", new[] { "Added test log messages", NoError } },
        { "test", new[] { NoError } },
    };

    public static TheoryData<string, string[]> ShortAckRefused => new()
    {
        { "clear", new[] { VolunteeredExecutionError, ExecutionError } }, // today's firmware
        { "clear", new[] { ExecutionError } },                            // strict SCPI
        { "test", new[] { VolunteeredExecutionError, ExecutionError } },
        { "test", new[] { ExecutionError } },
    };

    [Theory]
    [MemberData(nameof(ShortAckAccepted))]
    public async Task ShortAckCommand_QueueReportsNoError_Succeeds(string which, string[] response)
    {
        var host = new FakeHost();
        host.EnqueueResponse(response);
        var ops = new DeviceDiagnosticsOperations(host);

        await RunShortAck(ops, which);
    }

    [Theory]
    [MemberData(nameof(ShortAckRefused))]
    public async Task ShortAckCommand_QueueReportsAnError_Throws(string which, string[] response)
    {
        var host = new FakeHost();
        host.EnqueueResponse(response);
        var ops = new DeviceDiagnosticsOperations(host);

        var ex = await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => RunShortAck(ops, which));

        Assert.Contains("-200", ex.Message);
        Assert.Equal(response, ex.RawDeviceResponse);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("test")]
    public async Task ShortAckCommand_LeftoverTextAheadOfTheVerdict_IsIgnored(string which)
    {
        // A preceding command's leftover reply arrives ahead of this one's; the verdict is picked
        // by its shape, not its position.
        var host = new FakeHost();
        host.EnqueueResponse("STREAM: 2 (ceiling 3)", ExecutionError);
        var ops = new DeviceDiagnosticsOperations(host);

        await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => RunShortAck(ops, which));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("test")]
    public async Task ShortAckCommand_StatusTextOnlyWithoutQueueReply_Throws(string which)
    {
        // No verdict at all: falls back to the pre-#991 rule, so a reply that is nothing but a
        // complaint is still a failure.
        var host = new FakeHost();
        host.EnqueueResponse("Error !! Something went wrong");
        var ops = new DeviceDiagnosticsOperations(host);

        await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => RunShortAck(ops, which));
    }

    private static string ShortAckCommand(string which)
        => which == "clear" ? "send:SYSTem:LOG:CLEar" : "send:SYSTem:LOG:TEST";

    [Theory]
    [InlineData("clear")]
    [InlineData("test")]
    public async Task ShortAckCommand_VerdictMangledByStreamFrames_ReportsTheOutcomeAsUnknown(string which)
    {
        // A queue reply mangled by stream frames (#537) leaves the outcome unknown. That is not a
        // success: the caller is told, with the raw reply, and the command is not replayed.
        var host = new FakeHost();
        host.EnqueueResponse("\u0000" + NoError);
        var ops = new DeviceDiagnosticsOperations(host);

        var ex = await Assert.ThrowsAsync<DeviceDiagnosticsCorruptedResponseException>(() => RunShortAck(ops, which));

        Assert.Contains("did not confirm", ex.Message);
        Assert.Equal(new[] { "\u0000" + NoError }, ex.RawDeviceResponse);
        Assert.Single(host.Calls, call => call == ShortAckCommand(which));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("test")]
    public async Task ShortAckCommand_NoReplyAtAll_ReportsTheOutcomeAsUnknown(string which)
    {
        // A strict-SCPI device that answered nothing, not even the queue query: there is no
        // evidence the command was accepted, so it must not complete as if it had been.
        var host = new FakeHost();
        host.EnqueueResponse();
        var ops = new DeviceDiagnosticsOperations(host);

        var ex = await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => RunShortAck(ops, which));

        Assert.IsNotType<DeviceDiagnosticsCorruptedResponseException>(ex);
        Assert.Contains("did not confirm", ex.Message);
        Assert.Empty(ex.RawDeviceResponse);
        Assert.Single(host.Calls, call => call == ShortAckCommand(which));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("test")]
    public async Task ShortAckCommand_AckMangledButVerdictIntact_Succeeds(string which)
    {
        // Stream frames that only hit the ack leave the verdict readable, and the verdict decides.
        var host = new FakeHost();
        host.EnqueueResponse("\u0000Log cleared", NoError);
        var ops = new DeviceDiagnosticsOperations(host);

        await RunShortAck(ops, which);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("test")]
    public async Task ShortAckCommand_DelayedErrorLineAheadOfANoErrorVerdict_Succeeds(string which)
    {
        // An earlier command's **ERROR line arriving late, then this command's ack and its queue
        // verdict. The queue reply is authoritative; the stale line must not report a refusal of a
        // command that succeeded.
        var host = new FakeHost();
        host.EnqueueResponse(VolunteeredExecutionError, "Log cleared", NoError);
        var ops = new DeviceDiagnosticsOperations(host);

        await RunShortAck(ops, which);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("test")]
    public async Task ShortAckCommand_DelayedErrorLineAfterANoErrorVerdict_Succeeds(string which)
    {
        // The reverse order: the verdict says no error and a stray error line trails it.
        var host = new FakeHost();
        host.EnqueueResponse(NoError, VolunteeredExecutionError);
        var ops = new DeviceDiagnosticsOperations(host);

        await RunShortAck(ops, which);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("test")]
    public async Task ShortAckCommand_StaleNoErrorAheadOfARefusalVerdict_Throws(string which)
    {
        // A leftover "no error" ahead of this command's refusal: the last queue reply is the one
        // that counts.
        var host = new FakeHost();
        host.EnqueueResponse(NoError, ExecutionError);
        var ops = new DeviceDiagnosticsOperations(host);

        var ex = await Assert.ThrowsAsync<DeviceDiagnosticsException>(() => RunShortAck(ops, which));
        Assert.Contains("-200", ex.Message);
    }

    #endregion

    #region SetLogLevelAsync

    public static TheoryData<string[]> SetLogLevelAccepted => new()
    {
        // Today's firmware: the set's echo, the read-back dump, then the queue reply.
        new[] { "STREAM: 2 (ceiling 3)" }.Concat(LevelDump).Append(NoError).ToArray(),
        // Strict SCPI: no echo, so the read-back is the only place the level appears.
        LevelDump.Append(NoError).ToArray(),
        // An earlier command's leftover ack arriving ahead of the reply.
        new[] { "Log cleared" }.Concat(LevelDump).Append(NoError).ToArray(),
    };

    public static TheoryData<string[]> SetLogLevelRefused => new()
    {
        new[] { VolunteeredIllegalParameter }.Concat(LevelDump).Append(IllegalParameter).ToArray(),
        LevelDump.Append(IllegalParameter).ToArray(),
    };

    [Theory]
    [MemberData(nameof(SetLogLevelAccepted))]
    public async Task SetLogLevelAsync_Accepted_ReturnsTheModulesReadBackLevel(string[] response)
    {
        var host = new FakeHost();
        host.EnqueueResponse(response);
        var ops = new DeviceDiagnosticsOperations(host);

        // Lower-case on purpose: the firmware matches module names case-insensitively.
        var setting = await ops.SetLogLevelAsync("stream", DeviceLogLevel.Info);

        Assert.Equal("STREAM", setting.Module);
        Assert.Equal(DeviceLogLevel.Info, setting.Level);
        Assert.Equal(DeviceLogLevel.Debug, setting.Ceiling);
    }

    [Fact]
    public async Task SetLogLevelAsync_ReadBackDiffersFromTheEcho_ReportsTheReadBack()
    {
        // The read-back comes after the set, so it is the level actually in force.
        var host = new FakeHost();
        host.EnqueueResponse("STREAM: 3 (ceiling 3)", "STREAM: 2 (ceiling 2)", NoError);
        var ops = new DeviceDiagnosticsOperations(host);

        var setting = await ops.SetLogLevelAsync("STREAM", DeviceLogLevel.Debug);

        Assert.Equal(DeviceLogLevel.Info, setting.Level);
        Assert.Equal(DeviceLogLevel.Info, setting.Ceiling);
    }

    [Theory]
    [MemberData(nameof(SetLogLevelRefused))]
    public async Task SetLogLevelAsync_Refused_Throws(string[] response)
    {
        var host = new FakeHost();
        host.EnqueueResponse(response);
        var ops = new DeviceDiagnosticsOperations(host);

        var ex = await Assert.ThrowsAsync<DeviceDiagnosticsException>(
            () => ops.SetLogLevelAsync("STREAM", DeviceLogLevel.Info));

        Assert.IsNotType<DeviceDiagnosticsCorruptedResponseException>(ex);
        Assert.Contains("STREAM", ex.Message);
        Assert.Contains("-224", ex.Message);
    }

    [Fact]
    public async Task SetLogLevelAsync_DelayedErrorLineAheadOfANoErrorVerdict_ReturnsTheReadBack()
    {
        var host = new FakeHost();
        host.EnqueueResponse(new[] { VolunteeredExecutionError }.Concat(LevelDump).Append(NoError).ToArray());
        var ops = new DeviceDiagnosticsOperations(host);

        var setting = await ops.SetLogLevelAsync("STREAM", DeviceLogLevel.Info);

        Assert.Equal(DeviceLogLevel.Info, setting.Level);
    }

    [Fact]
    public async Task SetLogLevelAsync_ReadBackWithoutAVerdict_ReportsTheOutcomeAsUnknown()
    {
        // The level dump arrived but the queue query did not: acceptance is unconfirmed.
        var host = new FakeHost();
        host.EnqueueResponse(LevelDump);
        var ops = new DeviceDiagnosticsOperations(host);

        var ex = await Assert.ThrowsAsync<DeviceDiagnosticsException>(
            () => ops.SetLogLevelAsync("STREAM", DeviceLogLevel.Info));

        Assert.IsNotType<DeviceDiagnosticsCorruptedResponseException>(ex);
        Assert.Contains("did not confirm", ex.Message);
        Assert.Single(host.Calls, call => call == "send:SYSTem:LOG:LEVel STREAM,2");
    }

    [Fact]
    public async Task SetLogLevelAsync_NoLineForTheModule_Throws()
    {
        // Another module's line is not an answer for this one.
        var host = new FakeHost();
        host.EnqueueResponse("WIFI: 1 (ceiling 3)", NoError);
        var ops = new DeviceDiagnosticsOperations(host);

        var ex = await Assert.ThrowsAsync<DeviceDiagnosticsException>(
            () => ops.SetLogLevelAsync("STREAM", DeviceLogLevel.Info));
        Assert.Contains("unparseable", ex.Message);
    }

    #endregion
}
