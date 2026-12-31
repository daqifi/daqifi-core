using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Device.SdCard;

namespace Daqifi.Mcp.Tests;

/// <summary>
/// A <see cref="DaqifiStreamingDevice"/> that behaves like an attached Nyquist without a wire:
/// channels are populated from a status message, outbound SCPI is captured instead of written,
/// and the capability document is re-issued on request the way real firmware re-issues it.
/// </summary>
/// <remarks>
/// <para>
/// This is what lets the MCP tool surface be tested past <c>Require</c> (#465). Everything the
/// tools actually decide — which channel numbers exist, what order the digital/PWM commands go
/// out in, whether a live sample rate still fits under the device's cap — is downstream of a
/// connected device, so without a double the suite could only ever assert the "nothing is
/// connected" refusals.
/// </para>
/// <para>
/// It is deliberately a real <see cref="DaqifiStreamingDevice"/> rather than a hand-written
/// <c>IStreamingDevice</c>: the bitmask arithmetic, the PWM-capability mask, the channel
/// snapshotting and <see cref="SampleRateCap"/> are Core's own and are exactly the parts a fake
/// would get to re-specify (and therefore never catch).
/// </para>
/// </remarks>
internal sealed class FakeStreamingDevice : DaqifiStreamingDevice, ISdCardOperations, ILiveSampleSource
{
    /// <summary>Board ceiling, high enough that the per-configuration cap is what binds.</summary>
    internal const int HardwareMaximumRateHz = 30_000;

    private readonly ConcurrentQueue<string> _sent = new();

    private FakeStreamingDevice(string name) : base(name)
    {
    }

    /// <summary>Plugged in, as the SD card tools need it. Its transport is none, so it has to say so.</summary>
    public override bool IsUsbConnection => true;

    /// <summary>Every SCPI command the tools caused, in the order they were issued.</summary>
    internal IReadOnlyList<string> Sent => _sent.ToList();

    /// <summary>How many times a tool asked the device to re-read its capability document.</summary>
    internal int CapabilityReads { get; private set; }

    /// <summary>
    /// When set, runs before the document is applied, with the token the tool passed into the
    /// re-read. Lets a test hold the re-read open, the way a real text exchange takes time.
    /// </summary>
    internal Func<CancellationToken, Task>? BeforeCapabilityRead { get; set; }

    /// <summary>
    /// What the device answers as its cap for the analog channels enabled at the moment it is
    /// asked. Default mirrors an NQ1: a fixed per-tick budget shared by the enabled inputs.
    /// </summary>
    internal Func<int, int> CapForEnabledAnalogCount { get; set; } =
        enabled => enabled == 0 ? 0 : 20_000 / enabled;

    internal void ClearSent()
    {
        while (_sent.TryDequeue(out _))
        {
        }
    }

    /// <summary>
    /// The analog outputs this device's capability document describes, in document order. Empty by
    /// default, which is what every board but a Nyquist 3 reports.
    /// </summary>
    internal List<CapabilityChannel> AnalogOutputDescriptors { get; } = new();

    /// <summary>
    /// Canned answers for <c>SOURce:VOLTage:LEVel?</c>, keyed by channel number — what the firmware
    /// says it is holding. A channel with no entry answers nothing, which is how a device that
    /// ignores the query behaves.
    /// </summary>
    internal Dictionary<int, string> AnalogOutputReadbacks { get; } = new();

    /// <summary>
    /// Builds a connected device with <paramref name="analogChannels"/> analog inputs and
    /// <paramref name="digitalChannels"/> digital channels, and its capability document already
    /// read once — the state a device is in the moment <c>connect_device</c> returns.
    /// </summary>
    /// <param name="analogOutputs">
    /// Analog-output (DAC) channels for the capability document to describe, each 0-10 V at 12 bits.
    /// Defaults to none, matching the Nyquist 1 the rest of these tests model; the board is left
    /// <see cref="DeviceType.Unknown"/> either way, so the analog-output feature gate lets a write
    /// through (an unidentified board is not a refusal — see <c>DaqifiDevice.Supports</c>).
    /// </param>
    /// <param name="analogResolution">
    /// The <c>analog_in_res</c> the capability document states, as a maximum raw count. 0 models
    /// a device that omits it, which makes Core fall back to an assumed resolution and mark the
    /// channels <c>ResolutionIsAssumed</c>.
    /// </param>
    internal static FakeStreamingDevice CreateConnected(
        int analogChannels = 4, int digitalChannels = 8, int analogOutputs = 0,
        uint analogResolution = 65535)
    {
        var device = new FakeStreamingDevice("Fake Nq1");
        device.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = (uint)analogChannels,
            AnalogInRes = analogResolution,
            DigitalPortNum = (uint)digitalChannels,
        });

        for (var id = 0; id < analogOutputs; id++)
        {
            device.AnalogOutputDescriptors.Add(new CapabilityChannel
            {
                Id = id,
                Kind = CapabilityChannelKind.AnalogOutput,
                SignalType = "voltage",
                Unit = "V",
                ResolutionBits = 12,
                RangeMinimum = 0,
                RangeMaximum = 10,
            });
        }

        device.UpdateMetadata(metadata => metadata with
        {
            Capabilities = metadata.Capabilities with { MaximumSampleRateHz = HardwareMaximumRateHz }
        });
        device.Connect();
        device.ApplyCapabilityDocumentForCurrentChannels();
        device.ClearSent();
        return device;
    }

    /// <summary>No other program uses this device, and it could not answer the question.</summary>
    internal override Task<DeviceStreamOwner> AskStreamOwnerAsync(CancellationToken cancellationToken) =>
        Task.FromResult(IsStreaming ? DeviceStreamOwner.ThisConnection : DeviceStreamOwner.None);

    /// <summary>
    /// Runs on the sending flow as each command goes out, before it is recorded. Lets a test ask
    /// something only that flow can answer — whether it holds the device's operation lock, say.
    /// </summary>
    internal Action<string>? OnSend { get; set; }

    public override void Send<T>(IOutboundMessage<T> message)
    {
        if (message is IOutboundMessage<string> text)
        {
            OnSend?.Invoke(text.Data);
            _sent.Enqueue(text.Data);
        }
    }

    /// <summary>
    /// Re-issues the capability document for the channel set enabled right now, which is what a
    /// real device does: <c>CurrentMaximumSampleRateHz</c> describes the selection that was live when
    /// the document was read, so the number only moves when the document is re-read.
    /// </summary>
    public override async Task<CapabilityDocument?> ReadCapabilityDocumentAsync(
        CancellationToken cancellationToken = default)
    {
        CapabilityReads++;
        if (BeforeCapabilityRead is { } before)
        {
            await before(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ApplyCapabilityDocumentForCurrentChannels();
    }

    /// <summary>
    /// Answers a text exchange the way the firmware would: the query still goes into
    /// <see cref="Sent"/> (so the tests can assert what reached the wire), and the reply comes from
    /// <see cref="AnalogOutputReadbacks"/>. A channel with no canned answer replies with nothing,
    /// which is a device that ignored the query rather than one that answered zero. A
    /// <c>SYSTem:ERRor?</c> sent with the readback (#991) gets an empty queue's reply.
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
        cancellationToken.ThrowIfCancellationRequested();
        var sentBefore = _sent.Count;
        setupAction();

        // What this exchange sent, not just its last command: the readback goes out followed by
        // the SYSTem:ERRor? that confirms it.
        var exchange = Sent.Skip(sentBefore).ToList();
        const string readbackPrefix = "SOURce:VOLTage:LEVel? ";
        var query = exchange.FirstOrDefault(q => q.StartsWith(readbackPrefix, StringComparison.Ordinal));
        if (query != null
            && int.TryParse(query[readbackPrefix.Length..], out var channel)
            && AnalogOutputReadbacks.TryGetValue(channel, out var answer))
        {
            return Task.FromResult<IReadOnlyList<string>>(
                exchange.Contains("SYSTem:ERRor?") ? new[] { answer, "0,\"No error\"" } : new[] { answer });
        }

        return Task.FromResult(
            exchange.Contains("SYSTem:STReam:STATS?") ? StreamStatsAnswer : Array.Empty<string>());
    }

    /// <summary>What the device answers when it is asked for the counters of its stream.</summary>
    internal IReadOnlyList<string> StreamStatsAnswer { get; set; } = [];

    // ----------------------------------------------------------------- live samples

    /// <summary>
    /// When set, awaited as a live-sample enumeration is torn down, before Core's own teardown
    /// runs. Stands in for the time that teardown can really take, so a test can see what happens
    /// in the gap between a capture taking its last row and the stream being let go of.
    /// </summary>
    internal Func<Task>? BeforeLiveStreamTeardown { get; set; }

    // Re-implemented for the same reason as the SD members below: the base method is not
    // virtual. The samples are Core's own; only the teardown is given somewhere to wait. Core
    // subscribes in the synchronous prefix of its iterator, and awaiting it from here keeps that
    // inside this iterator's own first MoveNextAsync, which the capture relies on.
    async IAsyncEnumerable<LiveSample> ILiveSampleSource.StreamSamplesAsync(
        int? bufferCapacity, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var sample in StreamSamplesAsync(bufferCapacity, cancellationToken).ConfigureAwait(false))
            {
                yield return sample;
            }
        }
        finally
        {
            if (BeforeLiveStreamTeardown is { } hold)
            {
                await hold().ConfigureAwait(false);
            }
        }
    }

    // --------------------------------------------------------------------- SD card
    //
    // Re-implemented rather than overridden: Core's SD members are non-virtual forwards to an
    // internal collaborator, so an explicit re-implementation of the interface is the only way to
    // give the tool layer a card to talk to. Only the members the tools call are replaced; the
    // rest keep their inherited behavior.

    /// <summary>Files the card reports; empty by default, which the tools must read as an empty card.</summary>
    internal List<SdCardFileInfo> SdFiles { get; } = new();

    /// <summary>Storage figures the card reports.</summary>
    internal SdCardStorageInfo SdStorage { get; set; } = new() { FreeBytes = 750, TotalBytes = 1000 };

    /// <summary>When set, every card query fails with it — how a busy or collapsed card behaves.</summary>
    internal Exception? SdFailure { get; set; }

    /// <summary>When set, only the listing fails with it. A download goes on.</summary>
    internal Exception? SdListingFailure { get; set; }

    /// <summary>When set, a log start fails with it, as one the device does not confirm.</summary>
    internal Exception? SdStartFailure { get; set; }

    /// <summary>The logging session the last <c>start_sd_logging</c> opened, if any.</summary>
    internal SdCardRecording? StartedSession { get; private set; }

    /// <summary>
    /// The names <c>delete_sd_file</c> actually put on the wire, in order. The firmware accepts a
    /// delete for a name that is not on the card without complaint, so what the card was asked to
    /// remove is the only way a test can see that a refusal stopped short of the wire.
    /// </summary>
    internal List<string> DeletedFiles { get; } = new();

    private bool _logging;

    private SdCardBusyException? BusyWithALog => _logging ? new SdCardBusyException(Array.Empty<string>()) : null;

    bool ISdCardOperations.IsLoggingToSdCard => _logging;

    // A list and a start are refused during a log, as in Core.
    Task<IReadOnlyList<SdCardFileInfo>> ISdCardOperations.GetSdCardFilesAsync(CancellationToken cancellationToken) =>
        (SdFailure ?? SdListingFailure ?? BusyWithALog) is { } failure
            ? Task.FromException<IReadOnlyList<SdCardFileInfo>>(failure)
            : Task.FromResult(_listing = SdFiles.ToList());

    private IReadOnlyList<SdCardFileInfo> _listing = [];

    /// <summary>The last listing, which is all that Core knows of the card.</summary>
    IReadOnlyList<SdCardFileInfo> ISdCardOperations.SdCardFiles => _listing;

    Task<IReadOnlyList<SdCardFileInfo>> ISdCardOperations.GetSdCardFilesWithManifestsAsync(CancellationToken cancellationToken) =>
        ((ISdCardOperations)this).GetSdCardFilesAsync(cancellationToken);

    Task<SdCardStorageInfo> ISdCardOperations.GetSdCardStorageAsync(CancellationToken cancellationToken) =>
        SdFailure is { } failure
            ? Task.FromException<SdCardStorageInfo>(failure)
            : Task.FromResult(SdStorage);

    Task<SdCardRecording> ISdCardOperations.StartSdCardLoggingAsync(
        string? fileName, SdCardLogFormat format, CancellationToken cancellationToken)
    {
        if ((SdFailure ?? SdStartFailure ?? BusyWithALog) is { } failure)
        {
            return Task.FromException<SdCardRecording>(failure);
        }

        _logging = true;
        StartedSession = new SdCardRecording(
            string.IsNullOrWhiteSpace(fileName) ? "log_20260813_000000" : fileName!, format)
        {
            AnalogChannelNumbers = GetChannelsSnapshot()
                .Where(c => c.Type == ChannelType.Analog && c.Direction == ChannelDirection.Input && c.IsEnabled)
                .Select(c => c.ChannelNumber)
                .Order()
                .ToList(),
        };
        return Task.FromResult(StartedSession);
    }

    /// <summary>Whether a stop finds that another program has the board.</summary>
    internal bool LogWasTakenOver { get; set; }

    internal override bool LastSdCardLogWasTakenOver => LogWasTakenOver && !_logging;

    /// <summary>Whether a stop finds that the board has ended the log by itself.</summary>
    internal bool LogEndedByTheBoard { get; set; }

    internal override bool SdCardLogEndedEarly => LogEndedByTheBoard && !_logging;

    Task ISdCardOperations.StopSdCardLoggingAsync(CancellationToken cancellationToken)
    {
        _logging = false;
        return Task.CompletedTask;
    }

    internal List<string> DownloadedFiles { get; } = new();

    /// <summary>The local file a download reports. By default a path where there is no file.</summary>
    internal string DownloadPath { get; set; } = Path.Combine(Path.GetTempPath(), "fake-download.bin");

    Task<SdCardDownloadResult> ISdCardOperations.DownloadSdCardFileAsync(
        string fileName, IProgress<SdCardTransferProgress>? progress, CancellationToken cancellationToken)
    {
        if (SdFailure is { } failure)
        {
            return Task.FromException<SdCardDownloadResult>(failure);
        }

        DownloadedFiles.Add(fileName);
        return Task.FromResult(new SdCardDownloadResult
        {
            FileName = fileName,
            FilePath = DownloadPath,
            SizeInBytes = 0,
            Duration = TimeSpan.Zero,
        });
    }

    // Deliberately forgiving, exactly like the firmware: a name that is not on the card is
    // accepted and reported as a success. Anything that keeps a mistyped name from reaching the
    // card has to be above this line.
    Task ISdCardOperations.DeleteSdCardFileAsync(string fileName, CancellationToken cancellationToken)
    {
        if (SdFailure is { } failure)
        {
            return Task.FromException(failure);
        }

        DeletedFiles.Add(fileName);
        SdFiles.RemoveAll(f => string.Equals(f.RelativePath, fileName, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    /// <summary>Opens the device's protected metadata update to the tests.</summary>
    public new void UpdateMetadata(Func<DeviceMetadata, DeviceMetadata> change) => base.UpdateMetadata(change);

    private CapabilityDocument ApplyCapabilityDocumentForCurrentChannels()
    {
        var enabledAnalog = GetChannelsSnapshot()
            .Count(c => c.Type == ChannelType.Analog && c.Direction == ChannelDirection.Input && c.IsEnabled);

        var document = new CapabilityDocument
        {
            SchemaVersion = 1,
            Channels = AnalogOutputDescriptors.ToList(),
            Streaming = new CapabilityStreaming
            {
                MaximumSampleRateHz = HardwareMaximumRateHz,
                CurrentMaximumSampleRateHz = CapForEnabledAnalogCount(enabledAnalog),
            },
        };

        UpdateMetadata(metadata => metadata with { CapabilityDocument = document });

        // Both halves of what the real ReadCapabilityDocumentAsync does: the document is the only
        // place a device describes its DACs, so applying it without this sync would leave the
        // outputs unmodelled and the analog-output tools with nothing to find.
        SyncAnalogOutputChannelsFromCapabilities();
        return document;
    }
}

/// <summary>
/// Convenience for the contract tests: an agent with one device already filed under
/// <c>serial:FAKE</c>, so a test can go straight to the tool call it is about.
/// </summary>
/// <remarks>
/// Nothing here needs disposing. The double is connected without a transport, so it owns no OS
/// handle and starts no reader; the registry that takes ownership of it is collected with the
/// agent. Tests that are <i>about</i> teardown (disconnect, shutdown) drive it through the tools,
/// which is the behavior they are checking rather than cleanup.
/// </remarks>
internal static class AgentHarness
{
    internal const string DeviceId = "serial:FAKE";

    internal static (DaqifiAgent Agent, FakeStreamingDevice Device) WithConnectedDevice(
        bool readOnly = false,
        int? maxSampleRateHz = null,
        int analogChannels = 4,
        int digitalChannels = 8,
        int analogOutputs = 0,
        uint analogResolution = 65535)
    {
        var agent = new DaqifiAgent(new ServerOptions
        {
            ReadOnly = readOnly,
            MaxSampleRateHz = maxSampleRateHz,
        });

        var device = FakeStreamingDevice.CreateConnected(
            analogChannels, digitalChannels, analogOutputs, analogResolution);
        agent.RegisterConnectedDevice(DeviceId, device);
        return (agent, device);
    }
}
