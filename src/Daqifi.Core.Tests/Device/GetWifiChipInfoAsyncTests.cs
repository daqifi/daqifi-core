using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Firmware;

namespace Daqifi.Core.Tests.Device;

public class GetWifiChipInfoAsyncTests
{
    private const string ChipInfoJson = "{\"ChipId\":1377184,\"FwVersion\":\"19.7.7\",\"BuildDate\":\"Mar 30 2022\"}";
    private const string NotInitializedEntry = "-200,\"Execution error\"";
    private const string UndefinedHeaderEntry = "-113,\"Undefined header\"";

    private static readonly string ChipInfoQuery = ScpiMessageProducer.GetLanChipInfo.Data;
    private static readonly string ErrorQueueQuery = ScpiMessageProducer.GetSystemError.Data;

    [Fact]
    public async Task GetWifiChipInfoAsync_WhenValidJson_ReturnsParsedInfo()
    {
        var device = new TestableWifiChipInfoDevice { ChipInfoAnswer = ChipInfoJson };
        device.Connect();

        var info = await device.GetWifiChipInfoAsync();

        Assert.NotNull(info);
        Assert.Equal("19.7.7", info!.FirmwareVersion);
        Assert.Equal(1377184, info.ChipId);
        // Drain, then the query with its own error-queue read in one exchange (#1162).
        Assert.Equal(new[] { ErrorQueueQuery, ChipInfoQuery, ErrorQueueQuery }, device.SentCommands);
    }

    [Theory]
    [InlineData(true)]  // today's firmware: volunteers **ERROR and queues the entry
    [InlineData(false)] // strict SCPI (daqifi-nyquist-firmware#1274): the queue only
    public async Task GetWifiChipInfoAsync_WhenNotInitializedMinus200_ThrowsWifiNotInitialized(bool volunteersErrors)
    {
        // Closes #203: LAN:ENAbled=1 in saved settings but the WINC1500 state machine hasn't
        // reached INITIALIZED yet makes GETChipInfo? refuse with -200 instead of JSON. The refusal
        // is read from the error queue (#1162), so it is still seen once the firmware stops
        // volunteering the line; otherwise the retry loop would never kick LAN:APPLY.
        var device = new TestableWifiChipInfoDevice
        {
            ChipInfoRefusal = NotInitializedEntry,
            VolunteersErrors = volunteersErrors,
        };
        device.Connect();

        await Assert.ThrowsAsync<WifiNotInitializedException>(() => device.GetWifiChipInfoAsync());

        // The query popped its own entry, so no -200 is left for a later reader to take as its own.
        Assert.Empty(device.ErrorQueue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetWifiChipInfoAsync_WhenUnrelatedScpiError_ReturnsNull(bool volunteersErrors)
    {
        // Only -200 gets the specific WifiNotInitialized treatment; any other
        // SCPI error still falls back to the generic "unavailable" null.
        var device = new TestableWifiChipInfoDevice
        {
            ChipInfoRefusal = UndefinedHeaderEntry,
            VolunteersErrors = volunteersErrors,
        };
        device.Connect();

        var info = await device.GetWifiChipInfoAsync();

        Assert.Null(info);
    }

    [Fact]
    public async Task GetWifiChipInfoAsync_OlderMinus200Queued_IsDrainedAndNotBlamedOnTheQuery()
    {
        // A -200 left queued by an earlier command must not turn a module that answers into a
        // "not initialized" one: the drain clears it before the query goes out.
        var device = new TestableWifiChipInfoDevice { ChipInfoAnswer = ChipInfoJson };
        device.ErrorQueue.Enqueue(NotInitializedEntry);
        device.Connect();

        var info = await device.GetWifiChipInfoAsync();

        Assert.NotNull(info);
        Assert.Empty(device.ErrorQueue);
    }

    [Fact]
    public async Task GetWifiChipInfoAsync_OlderMinus200Queued_QueryThatSaysNothing_IsNotNotInitialized()
    {
        // A query that produced nothing at all, after a drain that cleared an older -200: the
        // query's own error-queue read finds the queue empty, so nothing is blamed on it.
        var device = new TestableWifiChipInfoDevice { VolunteersErrors = false };
        device.ErrorQueue.Enqueue(NotInitializedEntry);
        device.Connect();

        Assert.Null(await device.GetWifiChipInfoAsync());
    }

    [Fact]
    public async Task GetWifiChipInfoAsync_DrainStopsEarlyAndTheQueuePopsAMinus200_ReturnsNullRatherThanNotInitialized()
    {
        // The drain's reply was lost, so an older -200 is still queued when the query goes out.
        // The query says nothing of its own, and the -200 its SYSTem:ERRor? pops may be that older
        // entry: it is not read as this query's refusal. Unavailable is the honest answer, and the
        // retry loop retries after a fresh drain.
        var device = new TestableWifiChipInfoDevice
        {
            VolunteersErrors = false,
            DropDrainReply = true,
        };
        device.ErrorQueue.Enqueue(NotInitializedEntry);
        device.Connect();

        var info = await device.GetWifiChipInfoAsync();

        Assert.Null(info);
    }

    [Fact]
    public async Task GetWifiChipInfoAsync_DrainStopsEarlyButTheRefusalIsVolunteered_StillThrowsWifiNotInitialized()
    {
        // A volunteered line arrives with the query that caused it, so it is this query's refusal
        // whatever the queue held.
        var device = new TestableWifiChipInfoDevice
        {
            ChipInfoRefusal = NotInitializedEntry,
            VolunteersErrors = true,
            DropDrainReply = true,
            DropQueryErrorQueueReply = true,
        };
        device.Connect();

        await Assert.ThrowsAsync<WifiNotInitializedException>(() => device.GetWifiChipInfoAsync());
    }

    [Fact]
    public async Task GetWifiChipInfoAsync_DrainStopsEarly_VolunteeredMinus200BesideAnOlderQueuedRefusal_ThrowsWifiNotInitialized()
    {
        // The drain's reply is lost, so an older -113 is still queued. The query volunteers its own
        // -200 and its SYSTem:ERRor? pops the -113, both in one exchange. The -113 is not the
        // query's, but the volunteered -200 is, so the retry loop still gets its LAN:APPLY signal
        // (Codex review on #1168).
        var device = new TestableWifiChipInfoDevice
        {
            ChipInfoRefusal = NotInitializedEntry,
            VolunteersErrors = true,
            DropDrainReply = true,
        };
        device.ErrorQueue.Enqueue(UndefinedHeaderEntry);
        device.Connect();

        await Assert.ThrowsAsync<WifiNotInitializedException>(() => device.GetWifiChipInfoAsync());
    }

    /// <summary>
    /// A streaming device that answers each command its text exchanges send the way the firmware
    /// does: <c>GETChipInfo?</c> with JSON or a refusal (queued, and volunteered as
    /// <c>**ERROR</c> when <see cref="VolunteersErrors"/> is set), and <c>SYSTem:ERRor?</c> by
    /// popping the oldest queued entry.
    /// </summary>
    private sealed class TestableWifiChipInfoDevice : DaqifiStreamingDevice
    {
        public TestableWifiChipInfoDevice()
            : base("TestDevice")
        {
        }

        public List<string> SentCommands { get; } = new();

        public Queue<string> ErrorQueue { get; } = new();

        /// <summary>The JSON <c>GETChipInfo?</c> answers with, when it does not refuse.</summary>
        public string? ChipInfoAnswer { get; init; }

        /// <summary>The <c>code,"text"</c> entry <c>GETChipInfo?</c> queues instead of answering.</summary>
        public string? ChipInfoRefusal { get; init; }

        public bool VolunteersErrors { get; init; } = true;

        /// <summary>Loses the reply to a <c>SYSTem:ERRor?</c> sent on its own (the drain's), so the drain stops early.</summary>
        public bool DropDrainReply { get; init; }

        /// <summary>Loses the reply to the <c>SYSTem:ERRor?</c> that follows the query.</summary>
        public bool DropQueryErrorQueueReply { get; init; }

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentCommands.Add(stringMessage.Data);
            }
        }

        private List<string> Answer(IReadOnlyList<string> exchange)
        {
            var lines = new List<string>();
            var afterQuery = false;
            foreach (var command in exchange)
            {
                if (command == ChipInfoQuery)
                {
                    afterQuery = true;
                    if (ChipInfoRefusal != null)
                    {
                        ErrorQueue.Enqueue(ChipInfoRefusal);
                        if (VolunteersErrors)
                        {
                            lines.Add("**ERROR: " + ChipInfoRefusal.Replace(",", ", ", StringComparison.Ordinal));
                        }
                    }
                    else if (ChipInfoAnswer != null)
                    {
                        lines.Add(ChipInfoAnswer);
                    }
                }
                else if (command == ErrorQueueQuery)
                {
                    if (afterQuery ? DropQueryErrorQueueReply : DropDrainReply)
                    {
                        continue;
                    }

                    lines.Add(ErrorQueue.Count > 0 ? ErrorQueue.Dequeue() : "0,\"No error\"");
                }
                else
                {
                    throw new InvalidOperationException($"Unexpected command '{command}'.");
                }
            }

            return lines;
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

                cancellationToken.ThrowIfCancellationRequested();
                var first = SentCommands.Count;
                setupAction();
                return Answer(SentCommands.Skip(first).ToList());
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
    }
}
