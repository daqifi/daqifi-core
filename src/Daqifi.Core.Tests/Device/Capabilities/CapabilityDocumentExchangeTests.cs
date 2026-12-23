using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;

namespace Daqifi.Core.Tests.Device.Capabilities;

/// <summary>
/// How the capability document is asked for: the gaps between the queries, the exchange's two
/// windows, cancellation, and an answer that arrives after its connection has ended. What the
/// answer then does is covered by <see cref="DaqifiDeviceCapabilityDocumentTests"/>.
/// </summary>
public class CapabilityDocumentExchangeTests
{
    private const string ApiVersionCommand = "CONFigure:CAPabilities:APIVersion?";
    private const string DocumentCommand = "CONFigure:CAPabilities:JSON?";
    private const string StoredRateCommand = "SYSTem:STReam:START?";
    private const string Gap = "wait 50 ms";

    /// <summary>Long enough that only a hang reaches it.</summary>
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ReadCapabilityDocumentAsync_WaitsBetweenTheQueries_OnTheDevicesClock()
    {
        var device = CreateDevice();

        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(new[] { ApiVersionCommand, Gap, DocumentCommand, Gap, StoredRateCommand }, device.Events);
    }

    [Theory]
    [InlineData(1, new[] { ApiVersionCommand, Gap })]
    [InlineData(2, new[] { ApiVersionCommand, Gap, DocumentCommand, Gap })]
    public async Task ReadCapabilityDocumentAsync_CancelledDuringAGap_SendsNothingMore(int gap, string[] expected)
    {
        var device = CreateDevice();
        using var cancellation = new CancellationTokenSource();
        device.OnWait = count =>
        {
            if (count == gap)
            {
                cancellation.Cancel();
                return false;
            }

            return true;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => device.ReadCapabilityDocumentAsync(cancellation.Token).WaitAsync(Hang));

        Assert.Equal(expected, device.Events);
        Assert.Null(device.Metadata.CapabilityDocument);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothReads_GiveTheExchangeItsWindowsAndTheCallersToken(bool currentMaximumOnly)
    {
        // The 250 ms quiet window has to outlast the gaps inside a line of about 8 KB (#977).
        var device = CreateDevice();
        using var cancellation = new CancellationTokenSource();

        if (currentMaximumOnly)
        {
            await device.ReadCurrentMaximumStreamingRateAsync(cancellation.Token);
        }
        else
        {
            await device.ReadCapabilityDocumentAsync(cancellation.Token);
        }

        Assert.Equal(
            (TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(250), cancellation.Token),
            Assert.Single(device.Exchanges));
    }

    [Fact]
    public async Task ReadCapabilityDocumentAsync_SchemaVersionBelowTheMinimum_IsRefusedEvenWhenTheDocumentAgrees()
    {
        await AssertVersionIsRefusedAsync(DaqifiDevice.MinimumCapabilityDocumentApiVersion - 1);
    }

    [Fact]
    public async Task ReadCapabilityDocumentAsync_SchemaVersionAboveTheMaximum_IsRefusedEvenWhenTheDocumentAgrees()
    {
        await AssertVersionIsRefusedAsync(DaqifiDevice.MaximumCapabilityDocumentApiVersion + 1);
    }

    [Fact]
    public async Task ReadCapabilityDocumentAsync_ModelsTheAnalogOutputsTheDocumentDescribes()
    {
        var device = CreateDevice();
        device.Responses[DocumentCommand] =
            ["{\"schema_version\":2,\"channels\":[{\"id\":0,\"kind\":\"analog-output\"},{\"id\":1,\"kind\":\"analog-output\"}]}"];

        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(
            new[] { 0, 1 },
            device.GetChannelsSnapshot().Where(c => c.Type == ChannelType.AnalogOutput).Select(c => c.ChannelNumber));
    }

    [Fact]
    public async Task ReadCurrentMaximumStreamingRateAsync_AppliesNothingItRead()
    {
        // The answer describes the SD card's routing for the length of a log start. Applied, its cap
        // would go on governing live streams.
        var device = CreateDevice();
        device.Responses[DocumentCommand] = ["{\"schema_version\":2,\"streaming\":{\"current_max_rate_hz\":7900}}"];

        Assert.Equal(7900, await device.ReadCurrentMaximumStreamingRateAsync(CancellationToken.None));

        Assert.Equal(new[] { DocumentCommand }, device.Events);
        Assert.Null(device.Metadata.CapabilityDocument);
    }

    [Fact]
    public async Task InitializeAsync_ReconnectedDuringTheRead_DoesNotApplyTheOldBoardsDocument()
    {
        var device = CreateDevice();
        device.BeforeDocumentReply = () =>
        {
            device.Disconnect();
            device.Connect();
        };

        await Assert.ThrowsAsync<DeviceNotConnectedException>(() => device.InitializeAsync().WaitAsync(Hang));

        Assert.Contains(DocumentCommand, device.Events);
        Assert.Null(device.Metadata.CapabilityDocument);
    }

    private static async Task AssertVersionIsRefusedAsync(int version)
    {
        // Both halves of the answer agree, so only the supported range can refuse them.
        var device = CreateDevice();
        device.Responses[ApiVersionCommand] = [version.ToString()];
        device.Responses[DocumentCommand] =
            [$"{{\"schema_version\":{version},\"streaming\":{{\"sample_rate_range_hz\":{{\"min\":1,\"max\":16000}}}}}}"];

        Assert.Null(await device.ReadCapabilityDocumentAsync());

        Assert.Null(device.Metadata.CapabilityDocument);
        Assert.Equal(22000, device.Metadata.Capabilities.MaximumSampleRateHz);
    }

    private static ScriptedDevice CreateDevice()
    {
        var device = new ScriptedDevice();
        device.UpdateMetadata(metadata => metadata with
        {
            FirmwareVersion = "3.9.0",
            PartNumber = "Nq1",
            DeviceType = DeviceType.Nyquist1,
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.Responses[ApiVersionCommand] = ["2"];
        device.Responses[DocumentCommand] = [CapabilityDocumentSamples.Nyquist1Firmware372];
        device.Responses[StoredRateCommand] = ["1000"];
        device.Connect();
        return device;
    }

    /// <summary>
    /// Answers each text command from a script and keeps, in order, what it was sent and every wait
    /// registered on its clock.
    /// </summary>
    private sealed class ScriptedDevice : DaqifiDevice
    {
        public ScriptedDevice()
            : base("BenchNq1")
        {
            SetTimeProviderForTesting(new ImmediateClock(this));
        }

        public List<string> Events { get; } = new();

        public Dictionary<string, string[]> Responses { get; } = new();

        /// <summary>The windows and the token each exchange was given.</summary>
        public List<(TimeSpan? Response, TimeSpan? Completion, CancellationToken Token)> Exchanges { get; } = new();

        /// <summary>Told each wait's number, from 1; <c>false</c> leaves that wait pending for good.</summary>
        public Func<int, bool>? OnWait { get; set; }

        /// <summary>Runs once, after the document was asked for and before its reply is returned.</summary>
        public Action? BeforeDocumentReply { get; set; }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is not IOutboundMessage<string> text)
            {
                return;
            }

            Events.Add(text.Data);
            if (text.Data == ScpiMessageProducer.GetDeviceInfo.Data)
            {
                OnStatusMessageReceived(new DaqifiOutMessage
                {
                    DevicePn = "Nq1",
                    DeviceFwRev = "3.9.0",
                    AnalogInPortNum = 1,
                    DigitalPortNum = 1,
                });
            }
        }

        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            var first = Events.Count;
            setupAction();
            return Task.FromResult(RepliesSince(first));
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Func<CancellationToken, Task> setupActionAsync,
            TimeSpan? responseTimeout,
            TimeSpan? completionTimeout,
            CancellationToken cancellationToken)
        {
            Exchanges.Add((responseTimeout, completionTimeout, cancellationToken));
            var first = Events.Count;
            await setupActionAsync(cancellationToken).ConfigureAwait(false);
            var replies = RepliesSince(first);
            if (BeforeDocumentReply is { } action && Events.Skip(first).Contains(DocumentCommand))
            {
                BeforeDocumentReply = null;
                action();
            }

            return replies;
        }

        private IReadOnlyList<string> RepliesSince(int first) =>
            Events
                .Skip(first)
                .SelectMany(sent => sent == ScpiMessageProducer.GetSystemError.Data
                    ? ["0,\"No error\""]
                    : Responses.TryGetValue(sent, out var reply) ? reply : [])
                .ToList();

        /// <summary>Records every wait and ends it at once, so no test here takes device time.</summary>
        private sealed class ImmediateClock(ScriptedDevice device) : TimeProvider
        {
            private int _waits;

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                device.Events.Add($"wait {dueTime.TotalMilliseconds} ms");
                var ends = device.OnWait?.Invoke(++_waits) ?? true;
                return System.CreateTimer(callback, state, ends ? TimeSpan.Zero : Timeout.InfiniteTimeSpan, period);
            }
        }
    }
}
