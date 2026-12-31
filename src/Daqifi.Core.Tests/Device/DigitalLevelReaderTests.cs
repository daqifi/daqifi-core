using Daqifi.Core.Device;
using Daqifi.Core.Tests.Device.SdCard;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Covers <see cref="DaqifiStreamingDevice.GetHighDigitalChannelsAsync"/>. The board answers with a bare integer
/// (<c>SCPI_GPIOStateGet</c> in the firmware's <c>SCPIDIO.c</c>).
/// </summary>
public class DigitalLevelReaderTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("17", 0, 4)]
    [InlineData("32768", 15)]
    [InlineData("-2147483648", 31)]
    public async Task EachBitOfTheReply_IsOneTerminal(string reply, params int[] high)
    {
        var device = new Board("", $" {reply}\r");
        device.Connect();

        Assert.Equal(high, await device.GetHighDigitalChannelsAsync());
        Assert.Equal("DIO:PORt:STATe?", Assert.Single(device.Sent));
    }

    [Theory]
    [InlineData]
    [InlineData("**ERROR: -200, \"Execution error\"")]
    public async Task NoLevel_IsAFailure(params string[] reply)
    {
        var device = new Board(reply);
        device.Connect();

        await Assert.ThrowsAsync<DeviceCommandFailedException>(() => device.GetHighDigitalChannelsAsync());
    }

    [Fact]
    public async Task NotConnected_SendsNothing()
    {
        var device = new Board("1");
        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.GetHighDigitalChannelsAsync());
        Assert.Empty(device.Sent);
    }

    /// <summary>The question would take the link away from the samples.</summary>
    [Fact]
    public async Task DuringAStream_NothingIsSent_AndTheStreamGoesOn()
    {
        var board = new SdBoardDouble { DigitalPorts = 16, Answers = command => command == Question ? "8" : null };
        using var device = await board.ConnectInitializedDeviceAsync();
        device.StartStreaming();
        await board.Received("SYSTem:StartStreamData");

        await Assert.ThrowsAsync<InvalidOperationException>(() => device.GetHighDigitalChannelsAsync());

        Assert.DoesNotContain(board.Commands, command => command == Question);
        Assert.True(device.IsStreaming);
        Assert.DoesNotContain(board.Commands.SkipWhile(c => !c.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal)),
            command => command.StartsWith("SYSTem:StopStreamData", StringComparison.OrdinalIgnoreCase));

        device.StopStreaming();
        Assert.Equal([3], await device.GetHighDigitalChannelsAsync());
    }

    private const string Question = "DIO:PORt:STATe?";

    private sealed class Board(params string[] reply) : DaqifiStreamingDevice("Test")
    {
        private bool _isAsking;

        public List<string> Sent { get; } = [];

        public override void Send<T>(Daqifi.Core.Communication.Messages.IOutboundMessage<T> message)
        {
            if (_isAsking) { Sent.Add(message.Data!.ToString()!); }
        }

        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction, TimeSpan? responseTimeout = null, TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null, Func<Task>? restoreAsync = null,
            bool throwOnTimeout = false, CancellationToken cancellationToken = default)
        {
            _isAsking = true;
            setupAction();
            return Task.FromResult<IReadOnlyList<string>>(reply);
        }
    }
}
