using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Xunit;

namespace Daqifi.Core.Tests.Device;

public class DaqifiStreamingDeviceFriendlyNameTests
{
    [Fact]
    public async Task SetFriendlyNameAsync_NullName_Throws()
    {
        var device = new CapturingStreamingDevice();
        device.Connect();
        await Assert.ThrowsAsync<ArgumentNullException>(() => device.SetFriendlyNameAsync(null!));
    }

    [Theory]
    [InlineData("")]                                     // too short
    [InlineData("this-name-is-far-too-long-to-be-valid")] // > 31 chars
    [InlineData("bad\"quote")]                            // contains "
    [InlineData("bad\\slash")]                            // contains \
    public async Task SetFriendlyNameAsync_InvalidName_Throws(string name)
    {
        var device = new CapturingStreamingDevice();
        device.Connect();
        await Assert.ThrowsAsync<ArgumentException>(() => device.SetFriendlyNameAsync(name));
        Assert.Empty(device.Sent); // nothing sent for an invalid name
    }

    [Fact]
    public async Task SetFriendlyNameAsync_ValidName_SendsSetThenSave_AndUpdatesMetadata()
    {
        var device = new CapturingStreamingDevice();
        device.Connect();

        await device.SetFriendlyNameAsync("Lab Nq1");

        Assert.Equal(
            new[]
            {
                "SYSTem:ERRor?",
                "SYSTem:DEVice:NAME \"Lab Nq1\"", "SYSTem:ERRor?",
                "SYSTem:DEVice:NAME:SAVE", "SYSTem:ERRor?",
            },
            device.Sent);
        Assert.Equal("Lab Nq1", device.Metadata.FriendlyName);
    }

    [Fact]
    public async Task SetFriendlyNameAsync_Cancelled_ThrowsAndSendsNothing()
    {
        var device = new CapturingStreamingDevice();
        device.Connect();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => device.SetFriendlyNameAsync("Lab Nq1", cts.Token));
        Assert.Empty(device.Sent);
    }

    [Fact]
    public async Task SetFriendlyNameAsync_MaxLengthName_IsAccepted()
    {
        var device = new CapturingStreamingDevice();
        device.Connect();
        var name = new string('a', 31); // exactly MaximumFriendlyNameLength

        await device.SetFriendlyNameAsync(name);

        Assert.Equal(name, device.Metadata.FriendlyName);
    }

    private sealed class CapturingStreamingDevice : DaqifiStreamingDevice
    {
        public CapturingStreamingDevice() : base("TestDevice") { }

        public List<string> Sent { get; } = new();

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                Sent.Add(stringMessage.Data);
            }
        }

        public override Task<IReadOnlyList<string>> DrainErrorQueueAsync(
            int maxIterations = 256,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        /// <summary>Every command is accepted.</summary>
        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            setupAction();
            return Task.FromResult<IReadOnlyList<string>>(new[] { "0,\"No error\"" });
        }
    }
}
