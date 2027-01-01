using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Tests.Device.Capabilities;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Issue #960: on firmware v3.9.0 and newer, <see cref="DaqifiStreamingDevice.SampleRateHz"/>
/// reports the rate the device has stored (<c>SYSTem:STReam:START?</c>) instead of Core's own
/// 100 Hz default — until a rate is chosen on the device object, which then stands.
/// </summary>
public class DaqifiStreamingDeviceStoredRateTests
{
    private const string ApiVersionCommand = "CONFigure:CAPabilities:APIVersion?";
    private const string DocumentCommand = "CONFigure:CAPabilities:JSON?";
    private const string StoredRateCommand = "SYSTem:STReam:START?";
    private const int CoreDefaultHz = 100;

    /// <summary>
    /// The 3.7.2 capture with the <c>streaming.timing.actual_rate_millihz</c> figure firmware
    /// 3.9.0 reports: <c>0</c> until a start configures a rate, the applied rate afterwards.
    /// </summary>
    private static string DocumentWithActualRate(int millihertz)
    {
        const string StreamingBlock = "\"streaming\":{";
        var sample = CapabilityDocumentSamples.Nyquist1Firmware372;
        Assert.Contains(StreamingBlock, sample);
        return sample.Replace(StreamingBlock, StreamingBlock + $"\"timing\":{{\"actual_rate_millihz\":{millihertz}}},");
    }

    private static StoredRateDevice CreateDevice(string firmwareVersion = "3.9.0", string? storedRateReply = "1000")
    {
        var device = new StoredRateDevice();
        device.UpdateMetadata(metadata => metadata with
        {
            FirmwareVersion = firmwareVersion,
            PartNumber = "Nq1",
            DeviceType = DeviceType.Nyquist1,
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.Responses[ApiVersionCommand] = ["2"];
        device.Responses[DocumentCommand] = [CapabilityDocumentSamples.Nyquist1Firmware372];
        if (storedRateReply != null)
        {
            device.Responses[StoredRateCommand] = [storedRateReply];
        }

        device.Connect();
        return device;
    }

    [Fact]
    public void ANewDevice_StartsAtCoresDefault()
    {
        Assert.Equal(CoreDefaultHz, new StoredRateDevice().SampleRateHz);
    }

    [Fact]
    public async Task OnFirmware390_TheDevicesStoredRateReplacesCoresDefault()
    {
        // The issue's case: another client (or an SD log) left the device at 1000 Hz. Core used to
        // report 100 Hz here, and the next start silently moved the device to it.
        var device = CreateDevice(storedRateReply: "1000");

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.Equal(1000, device.SampleRateHz);
        Assert.NotNull(document);
    }

    [Fact]
    public async Task OnFirmware390_TheRateQueryRidesTheCapabilityExchange_AfterTheDocument()
    {
        // No extra exchange on the connect path: one more line in the one already running. Last,
        // because the reply is found by its position after the document.
        var device = CreateDevice();

        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(new[] { ApiVersionCommand, DocumentCommand, StoredRateCommand }, device.SentCommands);
        Assert.Equal(1, device.TextExchangeCount);
    }

    [Fact]
    public async Task OnFirmware390_TheBootPlaceholderIsNotAStoredRate_SoCoresDefaultStands()
    {
        // A device nothing has started since power-up reports 1 Hz and, in its document, an actual
        // rate of 0: the firmware's placeholder, not a rate anybody asked for. Adopting it would
        // make every freshly powered device stream at 1 Hz where Core has always started at
        // 100 Hz. Measured on the bench Nq1 on firmware 3.9.0: START? answered 1 straight after
        // flashing, and the document's actual_rate_millihz was 0 on a device nothing had started.
        var device = CreateDevice(storedRateReply: "1");
        device.Responses[DocumentCommand] = [DocumentWithActualRate(0)];

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.Equal(CoreDefaultHz, device.SampleRateHz);
        Assert.NotNull(document);
    }

    [Fact]
    public async Task OnFirmware390_ADeliberatelyConfigured1Hz_IsAdopted()
    {
        // START? answers 1 for the placeholder and for a 1 Hz somebody started at; the document's
        // actual rate is what tells them apart.
        var device = CreateDevice(storedRateReply: "1");
        device.Responses[DocumentCommand] = [DocumentWithActualRate(1000)];

        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(1, device.SampleRateHz);
    }

    [Fact]
    public async Task WhenTheDocumentSaysNoRateWasEverConfigured_NothingIsAdopted()
    {
        // The document is the device's own word that nothing has been started; a START? value
        // next to it is not a rate anybody chose either.
        var device = CreateDevice(storedRateReply: "250");
        device.Responses[DocumentCommand] = [DocumentWithActualRate(0)];

        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(CoreDefaultHz, device.SampleRateHz);
    }

    [Fact]
    public async Task AConfiguredRateWithTheTimingBlock_IsAdopted()
    {
        var device = CreateDevice(storedRateReply: "250");
        device.Responses[DocumentCommand] = [DocumentWithActualRate(250_000)];

        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(250, device.SampleRateHz);
    }

    [Fact]
    public async Task WithNoTimingBlock_1HzIsTakenToBeThePlaceholder()
    {
        // Nothing says whether a rate was configured, so 1 Hz falls back to the reading that
        // keeps a freshly powered device at Core's 100 Hz.
        var device = CreateDevice(storedRateReply: "1");

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.NotNull(document);
        Assert.DoesNotContain("\"timing\"", CapabilityDocumentSamples.Nyquist1Firmware372);
        Assert.Equal(CoreDefaultHz, device.SampleRateHz);
    }

    [Fact]
    public async Task AnUntrustedDocumentsTimingBlock_IsNotBelieved()
    {
        // The configured flag comes from the document, so it is only taken from one that passed
        // the schema check. An untrusted one leaves it unknown, and 1 Hz is the placeholder.
        var device = CreateDevice(storedRateReply: "1");
        device.Responses[ApiVersionCommand] = ["**ERROR: -113, \"Undefined header\""];
        device.Responses[DocumentCommand] = [DocumentWithActualRate(1000)];

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.Null(document);
        Assert.Equal(CoreDefaultHz, device.SampleRateHz);
    }

    [Fact]
    public async Task AMissingVersionReply_IsNotStoodInForByTheStoredRate()
    {
        // The stored-rate reply is a bare integer after the document. If the version query goes
        // unanswered, a device storing 2 Hz must not vouch for a schema-2 document: the version
        // is only looked for before the document.
        var device = CreateDevice(storedRateReply: "2");
        device.Responses.Remove(ApiVersionCommand);

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.Null(document);
        Assert.Null(device.Metadata.CapabilityDocument);
        Assert.Equal(22000, device.Metadata.Capabilities.MaximumSampleRateHz);

        // The rate itself is still read: its position after the document identifies it.
        Assert.Equal(2, device.SampleRateHz);
    }

    [Fact]
    public async Task UnrelatedJsonAheadOfTheCapabilityReply_DoesNotHideTheStoredRate()
    {
        // The capability parser skips JSON that is not a capability document and applies the one
        // after it. The rate is anchored to that same document, not to the first line that
        // opens an object, so the document and the rate are both taken.
        var device = CreateDevice(storedRateReply: "500");
        device.Responses[DocumentCommand] = ["{}", CapabilityDocumentSamples.Nyquist1Firmware372];

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.NotNull(document);
        Assert.Equal(500, device.SampleRateHz);
    }

    [Fact]
    public async Task TheConfiguredFlag_ComesFromTheAcceptedDocument_NotFromEarlierJson()
    {
        // JSON ahead of the reply that says no rate was configured is not the capability document
        // (it has no schema version). The accepted document says one was, so 1 Hz is adopted.
        var device = CreateDevice(storedRateReply: "1");
        device.Responses[DocumentCommand] =
        [
            "{\"streaming\":{\"timing\":{\"actual_rate_millihz\":0}}}",
            DocumentWithActualRate(1000)
        ];

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.NotNull(document);
        Assert.Equal(1, device.SampleRateHz);
    }

    [Fact]
    public async Task TheBootPlaceholderDoesNotUndoARateAdoptedEarlier()
    {
        // A device power-cycled between two reads comes back on its placeholder. That says nothing
        // was stored since, not that the rate is now 1 Hz.
        var device = CreateDevice(storedRateReply: "500");
        await device.ReadCapabilityDocumentAsync();

        device.Responses[StoredRateCommand] = ["1"];
        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(500, device.SampleRateHz);
    }

    [Theory]
    [InlineData("3.8.0")]
    [InlineData("3.9.0b1")]
    [InlineData("3.5.0")]
    public async Task BelowFirmware390_TheRateIsNotAskedAndCoresDefaultStands(string firmwareVersion)
    {
        var device = CreateDevice(firmwareVersion, storedRateReply: "1000");

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.DoesNotContain(StoredRateCommand, device.SentCommands);
        Assert.Equal(new[] { ApiVersionCommand, DocumentCommand }, device.SentCommands);
        Assert.Equal(CoreDefaultHz, device.SampleRateHz);
        Assert.NotNull(document);
    }

    [Theory]
    [InlineData("**ERROR: -113, \"Undefined header\"")]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("0")]
    [InlineData("99999999999")]
    [InlineData("22001")] // above the Nq1's 22000 Hz ceiling
    [InlineData(null)]    // no answer at all
    public async Task AnUnusableStoredRateReply_KeepsTheCurrentRateAndStillAppliesTheDocument(string? reply)
    {
        // Must not fail the connect: the read runs inside InitializeAsync, and a device that
        // answers this one query badly is otherwise fine.
        var device = CreateDevice(storedRateReply: reply);

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.Equal(CoreDefaultHz, device.SampleRateHz);
        Assert.NotNull(document);
        Assert.Same(document, device.Metadata.CapabilityDocument);
    }

    [Fact]
    public async Task TheRateIsAdoptedEvenWhenTheDocumentIsNotTrusted()
    {
        // The two outcomes are independent: a document refused for its schema version says
        // nothing about the rate that followed it.
        var device = CreateDevice(storedRateReply: "750");
        device.Responses[ApiVersionCommand] = ["**ERROR: -113, \"Undefined header\""];

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.Null(document);
        Assert.Equal(750, device.SampleRateHz);
    }

    [Fact]
    public async Task ARateTheCallerSet_IsNotReplaced()
    {
        var device = CreateDevice(storedRateReply: "1000");
        device.SampleRateHz = 250;

        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(250, device.SampleRateHz);
    }

    [Fact]
    public async Task ARateTheCallerSetToTheDefaultValue_IsStillTheCallersChoice()
    {
        // Chosen is about who set it, not about the number: a caller who asked for 100 Hz asked.
        var device = CreateDevice(storedRateReply: "1000");
        device.SampleRateHz = CoreDefaultHz;

        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(CoreDefaultHz, device.SampleRateHz);
    }

    [Fact]
    public async Task OnceAStreamHasRunAtTheDefault_ALaterReadDoesNotReplaceIt()
    {
        // Starting a stream commits to its rate: it is what a reconnect resumes at. The device
        // here reports 500 Hz, as one another client restarted meanwhile would.
        var device = CreateDevice(storedRateReply: "500");
        device.StartStreaming();
        device.StopStreaming();

        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(CoreDefaultHz, device.SampleRateHz);
        Assert.Contains(ScpiMessageProducer.StartStreaming(CoreDefaultHz).Data, device.SentCommands);
    }

    [Fact]
    public async Task AnAdoptedRateIsNotAChoice_SoALaterReadBringsItUpToDate()
    {
        var device = CreateDevice(storedRateReply: "500");
        await device.ReadCapabilityDocumentAsync();
        Assert.Equal(500, device.SampleRateHz);

        device.Responses[StoredRateCommand] = ["750"];
        await device.ReadCapabilityDocumentAsync();

        Assert.Equal(750, device.SampleRateHz);
    }

    [Fact]
    public async Task AnAdoptedRateIsWhatTheNextStartSends()
    {
        // The point of reading it: starting without choosing a rate keeps the device where it was.
        var device = CreateDevice(storedRateReply: "1000");
        await device.ReadCapabilityDocumentAsync();

        device.StartStreaming();

        Assert.Equal(ScpiMessageProducer.StartStreaming(1000).Data, device.SentCommands.Last());
    }

    // ---- SD log start with an inherited rate ----------------------------------------------

    /// <summary>The capability document as the device answers it once the stream is routed to the card.</summary>
    private static string DocumentWithCurrentMaximum(int hz)
    {
        const string Field = "\"current_max_rate_hz\":0";
        Assert.Contains(Field, CapabilityDocumentSamples.Nyquist1Firmware372);
        return CapabilityDocumentSamples.Nyquist1Firmware372.Replace(Field, $"\"current_max_rate_hz\":{hz}");
    }

    private static string StartAt(int hz) => ScpiMessageProducer.StartStreaming(hz).Data;

    [Fact]
    public async Task AnInheritedRateTheSdCardCannotTake_IsLoweredBeforeTheLogStarts()
    {
        // A USB stream left 10,000 Hz stored. One channel with onboard diagnostics off logs
        // protobuf to the card at no more than 7,900 Hz on firmware 3.9.0, so sending 10,000 would be refused with -222 and the
        // log would record nothing. Before #960 this caller sent Core's 100 Hz default.
        var device = CreateDevice(storedRateReply: "10000");
        device.UsbConnection = true;
        await device.ReadCapabilityDocumentAsync();
        Assert.Equal(10000, device.SampleRateHz);

        device.Responses[DocumentCommand] = [DocumentWithCurrentMaximum(7900)];
        device.SentCommands.Clear();

        await device.StartSdCardLoggingAsync("log.bin", SdCardLogFormat.Protobuf, overwrite: true, CancellationToken.None);

        Assert.Equal(7900, device.SampleRateHz);
        Assert.Contains(StartAt(7900), device.SentCommands);
        Assert.DoesNotContain(StartAt(10000), device.SentCommands);

        // Asked once the stream is routed to the card: that is the
        // configuration the device checks the start against.
        var routed = device.SentCommands.IndexOf(ScpiMessageProducer.SetStreamInterface(StreamInterface.SdCard).Data);
        var asked = device.SentCommands.IndexOf(DocumentCommand);
        var started = device.SentCommands.IndexOf(StartAt(7900));
        Assert.True(routed >= 0 && asked > routed && started > asked);
    }

    [Fact]
    public async Task AnInheritedRateTheSdCardCanTake_IsLoggedAtAsItIs()
    {
        var device = CreateDevice(storedRateReply: "500");
        device.UsbConnection = true;
        await device.ReadCapabilityDocumentAsync();
        device.Responses[DocumentCommand] = [DocumentWithCurrentMaximum(7900)];
        device.SentCommands.Clear();

        await device.StartSdCardLoggingAsync("log.bin", SdCardLogFormat.Protobuf, overwrite: true, CancellationToken.None);

        Assert.Equal(500, device.SampleRateHz);
        Assert.Contains(StartAt(500), device.SentCommands);
    }

    /// <summary>A cap reply Core cannot get a usable maximum from, by the way it went wrong.</summary>
    private static string[] UnusableCapReply(string kind)
    {
        const string Field = "\"current_max_rate_hz\":0,";
        var sample = CapabilityDocumentSamples.Nyquist1Firmware372;
        Assert.Contains(Field, sample);
        return kind switch
        {
            "lost" => [],
            "truncated" => [sample[..(sample.Length / 2)]],
            "no maximum" => [sample.Replace(Field, string.Empty)],
            "zero maximum" => [DocumentWithCurrentMaximum(0)],
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("truncated")]
    [InlineData("no maximum")]
    [InlineData("zero maximum")]
    public async Task WhenTheSdCapCannotBeRead_AnInheritedRateFallsBackToCoresDefault(string kind)
    {
        // The rate was read, but nothing shows the card can take it. Sending it could be refused
        // with -222 and record nothing; Core's default is what this caller sent before #960.
        var device = CreateDevice(storedRateReply: "10000");
        device.UsbConnection = true;
        await device.ReadCapabilityDocumentAsync();
        Assert.Equal(10000, device.SampleRateHz);

        device.Responses[DocumentCommand] = UnusableCapReply(kind);
        device.SentCommands.Clear();

        await device.StartSdCardLoggingAsync("log.bin", SdCardLogFormat.Protobuf, overwrite: true, CancellationToken.None);

        Assert.Contains(DocumentCommand, device.SentCommands);
        Assert.Equal(CoreDefaultHz, device.SampleRateHz);
        Assert.Contains(StartAt(CoreDefaultHz), device.SentCommands);
        Assert.DoesNotContain(StartAt(10000), device.SentCommands);
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("zero maximum")]
    public async Task WhenTheSdCapCannotBeRead_AnInheritedRateBelowCoresDefaultIsKept(string kind)
    {
        // A rate under the default asks less of the device than the start this caller used to send.
        var device = CreateDevice(storedRateReply: "50");
        device.UsbConnection = true;
        await device.ReadCapabilityDocumentAsync();
        device.Responses[DocumentCommand] = UnusableCapReply(kind);
        device.SentCommands.Clear();

        await device.StartSdCardLoggingAsync("log.bin", SdCardLogFormat.Protobuf, overwrite: true, CancellationToken.None);

        Assert.Equal(50, device.SampleRateHz);
        Assert.Contains(StartAt(50), device.SentCommands);
    }

    [Fact]
    public async Task AChosenRate_IsSentToTheSdCardAsItIs_WithoutAskingTheDevice()
    {
        // The caller's rate is theirs to keep; only an inherited one is checked.
        var device = CreateDevice(storedRateReply: "10000");
        device.UsbConnection = true;
        await device.ReadCapabilityDocumentAsync();
        device.SampleRateHz = 10000;
        device.Responses[DocumentCommand] = [DocumentWithCurrentMaximum(7900)];
        device.SentCommands.Clear();

        await device.StartSdCardLoggingAsync("log.bin", SdCardLogFormat.Protobuf, overwrite: true, CancellationToken.None);

        Assert.Equal(10000, device.SampleRateHz);
        Assert.Contains(StartAt(10000), device.SentCommands);
        Assert.DoesNotContain(DocumentCommand, device.SentCommands);
    }

    [Fact]
    public async Task CoresDefault_IsSentToTheSdCardAsItAlwaysWas_WithoutAskingTheDevice()
    {
        // Below 3.9.0 nothing is inherited: the SD start is exactly what it was before #960.
        var device = CreateDevice(firmwareVersion: "3.8.0");
        device.UsbConnection = true;
        await device.ReadCapabilityDocumentAsync();
        device.SentCommands.Clear();

        await device.StartSdCardLoggingAsync("log.bin", SdCardLogFormat.Protobuf, overwrite: true, CancellationToken.None);

        Assert.Contains(StartAt(CoreDefaultHz), device.SentCommands);
        Assert.DoesNotContain(DocumentCommand, device.SentCommands);
    }

    [Fact]
    public async Task OnThePlainDevice_AMissingVersionReplyIsNotStoodInForByTheStoredRate()
    {
        // The version check lives in the base capability read, so the base device is held to it
        // too.
        var device = new PlainDevice();
        device.UpdateMetadata(metadata => metadata with
        {
            FirmwareVersion = "3.9.0",
            PartNumber = "Nq1",
            DeviceType = DeviceType.Nyquist1,
            Capabilities = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1)
        });
        device.Responses[DocumentCommand] = [CapabilityDocumentSamples.Nyquist1Firmware372];
        device.Responses[StoredRateCommand] = ["2"];
        device.Connect();

        Assert.Null(await device.ReadCapabilityDocumentAsync());
        Assert.Null(device.Metadata.CapabilityDocument);
    }

    [Fact]
    public async Task ThePlainDeviceAsksToo_AndIgnoresTheAnswer()
    {
        // The query lives in the base capability read; only the streaming device keeps a rate.
        var device = new PlainDevice();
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

        var document = await device.ReadCapabilityDocumentAsync();

        Assert.NotNull(document);
        Assert.Equal(new[] { ApiVersionCommand, DocumentCommand, StoredRateCommand }, device.SentCommands);
    }

    /// <summary>
    /// Answers each text command from a script, the way the device answers a batched exchange:
    /// every reply in the order the commands went out.
    /// </summary>
    private sealed class StoredRateDevice : DaqifiStreamingDevice
    {
        public StoredRateDevice() : base("BenchNq1") { }

        public List<string> SentCommands { get; } = new();

        public Dictionary<string, string[]> Responses { get; } = new();

        public int TextExchangeCount { get; private set; }

        /// <summary>Stands in for a USB link, which an SD log start requires.</summary>
        public bool UsbConnection { get; set; }

        public override bool IsUsbConnection => UsbConnection;

        // No other client: these tests are about the rate.
        internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken)
            => Task.FromResult(DeviceStreamOwner.ThisConnection);

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentCommands.Add(stringMessage.Data);
            }
        }

        /// <summary>
        /// The error-queue reads an SD log start makes before and after its commands (#1086): a
        /// healthy device with an empty queue. Not counted in <see cref="TextExchangeCount"/>,
        /// which these tests keep for the rate query.
        /// </summary>
        protected override Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Action setupAction,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            Func<CancellationToken, Task>? prepareAsync = null,
            Func<Task>? finalizeAsync = null,
            bool keepBlankLines = false,
            CancellationToken cancellationToken = default)
        {
            var before = SentCommands.Count;
            setupAction();
            return Task.FromResult<IReadOnlyList<string>>(
                SentCommands.Skip(before).Contains("SYSTem:ERRor?")
                    ? new[] { "0,\"No error\"" }
                    : Array.Empty<string>());
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Func<CancellationToken, Task> setupActionAsync,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            CancellationToken cancellationToken = default)
        {
            TextExchangeCount++;
            var before = SentCommands.Count;
            await setupActionAsync(cancellationToken).ConfigureAwait(false);
            return ScriptedReplies.Since(SentCommands, before, Responses);
        }
    }

    /// <summary>The same script on the base device, which keeps no streaming rate.</summary>
    private sealed class PlainDevice : DaqifiDevice
    {
        public PlainDevice() : base("BenchNq1") { }

        public List<string> SentCommands { get; } = new();

        public Dictionary<string, string[]> Responses { get; } = new();

        public override void Send<T>(IOutboundMessage<T> message)
        {
            if (message is IOutboundMessage<string> stringMessage)
            {
                SentCommands.Add(stringMessage.Data);
            }
        }

        protected override async Task<IReadOnlyList<string>> ExecuteTextCommandAsync(
            Func<CancellationToken, Task> setupActionAsync,
            TimeSpan? responseTimeout = null,
            TimeSpan? completionTimeout = null,
            CancellationToken cancellationToken = default)
        {
            var before = SentCommands.Count;
            await setupActionAsync(cancellationToken).ConfigureAwait(false);
            return ScriptedReplies.Since(SentCommands, before, Responses);
        }
    }

    private static class ScriptedReplies
    {
        public static IReadOnlyList<string> Since(
            List<string> sent,
            int firstCommandIndex,
            Dictionary<string, string[]> responses) =>
            sent
                .Skip(firstCommandIndex)
                .SelectMany(command => responses.TryGetValue(command, out var reply) ? reply : Array.Empty<string>())
                .ToList();
    }
}
