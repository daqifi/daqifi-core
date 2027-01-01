using System.IO;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Device.Internal;
using Daqifi.Core.Firmware;

namespace Daqifi.Core.Tests.Firmware;

// Test doubles used by more than one firmware-update test file. All of these started out nested
// inside FirmwareUpdateServiceTests, which was fine while that file was the only caller;
// WifiModuleUpdaterTests is the second, and a second hand-written IStreamingDevice would be ~145
// lines of duplicated interface surface to keep in step by hand. The HID/bootloader doubles below
// moved out for the same reason when Pic32BootloaderSessionTests / Pic32FirmwareUpdaterTests
// arrived. Moved verbatim (same names, same behavior) so every existing call site still binds to
// the same double; the only additions are the extra observation hooks noted below. Doubles with a
// single caller deliberately stay nested where they are used.

internal class FakeStreamingDevice : IStreamingDevice, ISerialPortNamed
{
    private DeviceState _state = DeviceState.Connected;

    /// <param name="name">The device's display label, the thing <see cref="Name"/> returns.</param>
    /// <param name="serialPortName">
    /// The serial port the double sits on. It defaults to <paramref name="name"/> because most
    /// firmware tests name the double after its port and only care that one port goes through.
    /// The port-resolution tests (issue #842) pass the two apart on purpose: a real device's
    /// label is "DAQiFi Device" and its port is something like COM7, and only a double that can
    /// hold both at once can tell the two sources apart. Pass <c>null</c> for a device that is
    /// not on a serial transport at all, set this property to <c>null</c> after construction.
    /// </param>
    public FakeStreamingDevice(string name, string? serialPortName = null)
    {
        Name = name;
        SerialPortName = serialPortName ?? name;
        IsConnected = true;
    }

    public string Name { get; }

    /// <inheritdoc />
    /// <remarks>
    /// Settable so a test can say "this device is on no serial port" with
    /// <c>{ SerialPortName = null }</c>, which the constructor's fallback cannot express.
    /// </remarks>
    public string? SerialPortName { get; set; }
    public bool IsConnected { get; private set; }
    public DeviceState State => _state;
    public DeviceMetadata Metadata { get; init; } = new();
    public IReadOnlyList<IChannel> Channels => Array.Empty<IChannel>();
    public IReadOnlyList<IChannel> GetChannelsSnapshot() => Array.Empty<IChannel>();
    public int SampleRateHz { get; set; }
    public bool IsStreaming { get; private set; }

    public int ConnectAttempts { get; private set; }
    public int DisconnectCalls { get; private set; }

    public int ConnectFailuresBeforeSuccess { get; set; }
    public List<string> SentCommands { get; } = [];

    /// <summary>
    /// Invoked synchronously after each text command is recorded, so a test can react to a
    /// specific command (e.g. cancel the operation) at the exact point the device sees it.
    /// </summary>
    public Action<string>? OnCommandSent { get; set; }

    public event EventHandler<DeviceStateChangedEventArgs>? StateChanged;
    public event EventHandler<MessageReceivedEventArgs>? MessageReceived
    {
        add { }
        remove { }
    }

    public event EventHandler<DeviceErrorEventArgs>? ErrorOccurred
    {
        add { }
        remove { }
    }

    public event EventHandler<ChannelsPopulatedEventArgs>? ChannelsPopulated
    {
        add { }
        remove { }
    }

    public void Connect()
    {
        ConnectAttempts++;
        if (ConnectFailuresBeforeSuccess > 0)
        {
            ConnectFailuresBeforeSuccess--;
            throw new IOException("Simulated serial reconnect failure.");
        }

        IsConnected = true;
        var previous = _state;
        _state = DeviceState.Connected;
        StateChanged?.Invoke(this, new DeviceStateChangedEventArgs(previous, _state));
    }

    public void Disconnect()
    {
        DisconnectCalls++;
        IsConnected = false;
        var previous = _state;
        _state = DeviceState.Disconnected;
        StateChanged?.Invoke(this, new DeviceStateChangedEventArgs(previous, _state));
    }

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Connect();
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        Disconnect();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Disconnect();
        return ValueTask.CompletedTask;
    }

    public void Send<T>(IOutboundMessage<T> message)
    {
        if (message is IOutboundMessage<string> textMessage)
        {
            SentCommands.Add(textMessage.Data);
            OnCommandSent?.Invoke(textMessage.Data);
        }
    }

    public void StartStreaming()
    {
        IsStreaming = true;
    }

    public void StopStreaming()
    {
        IsStreaming = false;
    }

    public void EnableChannel(IChannel channel) { }
    public void EnableChannels(IEnumerable<IChannel> channels) { }
    public void DisableChannel(IChannel channel) { }
    public void DisableAllChannels() { }
    public void SetDioDirection(IDigitalChannel channel, ChannelDirection direction) { }
    public void SetDioValue(IDigitalChannel channel, bool value) { }
    public void SetPwmEnabled(IDigitalChannel channel, bool enabled) { }
    public void SetPwmDutyCycle(IDigitalChannel channel, int dutyCyclePercent) { }
    public void SetPwmFrequency(int frequencyHz) { }
    public int PwmFrequencyHz => 0;
    public void SetAnalogOutput(IAnalogOutputChannel channel, double voltage) { }
    public int PwmFrequencyFloorHz => 0;
    public void StageAnalogOutput(IAnalogOutputChannel channel, double voltage) { }
    public void LatchAnalogOutputs() { }
    public Task<double> GetAnalogOutputAsync(IAnalogOutputChannel channel, CancellationToken cancellationToken = default) => Task.FromResult(0.0);
    public bool Supports(DeviceFeature feature) => false;
    public Task InitializeAsync(TimeSpan? channelPopulationTimeout = null, CancellationToken cancellationToken = default)
    {
        InitializeCalls++;
        return OnInitialize?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }

    /// <summary>How many times the update asked the device to initialize.</summary>
    public int InitializeCalls { get; private set; }

    /// <summary>What an initialize does, given the token the update passed; nothing by default.</summary>
    public Func<CancellationToken, Task>? OnInitialize { get; init; }

    public Task RefreshDeviceStatusAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<CapabilityDocument?> ReadCapabilityDocumentAsync(CancellationToken cancellationToken = default) => Task.FromResult<CapabilityDocument?>(null);
    public void Reboot() => Disconnect();
    public Task StartStreamingAsync(CancellationToken cancellationToken = default) { StartStreaming(); return Task.CompletedTask; }
    public Task StopStreamingAsync(CancellationToken cancellationToken = default) { StopStreaming(); return Task.CompletedTask; }
    public Task RebootAsync(CancellationToken cancellationToken = default) { Reboot(); return Task.CompletedTask; }

    public Task SaveAdcCalibrationAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task LoadAdcCalibrationAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SetAdcCalibrationSlopeAsync(int channelNumber, double slope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SetAdcCalibrationOffsetAsync(int channelNumber, double offset, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SaveFactoryAdcCalibrationAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task LoadFactoryAdcCalibrationAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task UseAdcCalibrationAsync(AdcCalibrationBank bank, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SaveVoltagePrecisionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task LoadVoltagePrecisionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class FakeFirmwareDownloadService : IFirmwareDownloadService
{
    public FirmwareReleaseInfo? LatestWifiRelease { get; set; }

    /// <summary>
    /// When set, <see cref="GetLatestWifiReleaseAsync"/> faults with this instead of
    /// returning <see cref="LatestWifiRelease"/>. Models the *throwing* half of the
    /// release-lookup failure (offline / DNS / rate limit), which reaches a different
    /// catch block than the null-return half.
    /// </summary>
    public Exception? LatestWifiReleaseException { get; set; }

    public Task<FirmwareReleaseInfo?> GetLatestReleaseAsync(bool includePreRelease = false, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<FirmwareReleaseInfo?>(null);
    }

    public Task<FirmwareUpdateCheckResult> CheckForUpdateAsync(string deviceVersionString, bool includePreRelease = false, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new FirmwareUpdateCheckResult
        {
            UpdateAvailable = false
        });
    }

    public Task<string?> DownloadLatestFirmwareAsync(string destinationDirectory, bool includePreRelease = false, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<string?>(null);
    }

    public Task<string?> DownloadFirmwareByTagAsync(string tagName, string destinationDirectory, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<string?>(null);
    }

    public Task<WifiFirmwareDownloadResult?> DownloadWifiFirmwareAsync(string destinationDirectory, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<WifiFirmwareDownloadResult?>(null);
    }

    /// <summary>
    /// Invoked at the start of <see cref="GetLatestWifiReleaseAsync"/>. Gives a test a hook
    /// inside the WiFi version check — the last thing that runs before the update's device-prep
    /// step — so it can, for example, cancel the operation at exactly that point.
    /// </summary>
    public Action? OnGetLatestWifiRelease { get; set; }

    public Task<FirmwareReleaseInfo?> GetLatestWifiReleaseAsync(CancellationToken cancellationToken = default)
    {
        OnGetLatestWifiRelease?.Invoke();

        return LatestWifiReleaseException is not null
            ? Task.FromException<FirmwareReleaseInfo?>(LatestWifiReleaseException)
            : Task.FromResult(LatestWifiRelease);
    }

    public void InvalidateCache()
    {
    }
}

/// <summary>
/// A <see cref="FakeStreamingDevice"/> that also answers the WiFi chip-info query, for the paths
/// that go through <c>GetWifiChipInfoWithRetryAsync</c>. Derived rather than written from scratch so
/// the plain fake stays the "device that does NOT implement <see cref="IWifiChipInfoProvider"/>"
/// case that <c>DeviceDoesNotSupportWifiQuery</c> depends on.
/// </summary>
internal sealed class FakeWifiChipInfoDevice(string name) : FakeStreamingDevice(name), IWifiChipInfoProvider
{
    /// <summary>
    /// Outcome of every chip-info query. Returning null models an unparseable response;
    /// throwing models a device-reported failure. Tests that assert
    /// <see cref="ChipInfoQueryCount"/> still notice unexpected extra attempts.
    /// </summary>
    public Func<WifiChipInfo?> DefaultChipInfoResponse { get; set; } = () => null;

    public int ChipInfoQueryCount { get; private set; }

    public Task<WifiChipInfo?> GetWifiChipInfoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ChipInfoQueryCount++;

        // Faulted task rather than a synchronous throw: the real provider is async, and the retry
        // loop's `catch` clauses must be exercised through an awaited task like production.
        try
        {
            return Task.FromResult(DefaultChipInfoResponse());
        }
        catch (Exception ex)
        {
            return Task.FromException<WifiChipInfo?>(ex);
        }
    }
}

internal sealed class FakeExternalProcessRunner : IExternalProcessRunner
{
    public ExternalProcessResult NextResult { get; set; } = new(0, false, TimeSpan.Zero, [], []);

    /// <summary>
    /// Optional per-attempt results. When non-empty each <see cref="RunAsync"/> call dequeues
    /// the next result, letting tests model the WINC flash retry path (transient failure →
    /// success). Once the sequence is drained, subsequent calls return <see cref="NextResult"/>
    /// — kept deliberately distinct from the scripted results so a test asserting
    /// <see cref="RunCount"/> can still catch unexpected extra attempts.
    /// </summary>
    public Queue<ExternalProcessResult> ResultSequence { get; } = new();

    public ExternalProcessRequest? LastRequest { get; private set; }
    public int RunCount { get; private set; }

    /// <summary>
    /// Every request seen, in order. <see cref="LastRequest"/> answers "how was the tool invoked",
    /// which is all the facade tests ever needed; a retry test also has to show that each attempt
    /// got its OWN request — the stdin responder is one-shot, so a reused one would be spent.
    /// </summary>
    public List<ExternalProcessRequest> Requests { get; } = [];

    /// <summary>
    /// The non-null answers the request's stdin responder produced, paired with the output line
    /// that triggered them. The responder's return value is what the flash tool actually receives
    /// on stdin, so this is the only way to observe the prompt handshake.
    /// </summary>
    public List<(string Line, string Response)> PromptResponses { get; } = [];

    /// <summary>
    /// Invoked at the start of each <see cref="RunAsync"/> call, before anything else. Lets a test
    /// observe the world as the flash tool sees it — in particular which SCPI commands have
    /// already reached the device by the time the tool is launched, which is the whole question
    /// behind the bridge-entry sequence (#853).
    /// </summary>
    public Action? OnRun { get; set; }

    public Task<ExternalProcessResult> RunAsync(
        ExternalProcessRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OnRun?.Invoke();
        LastRequest = request;
        Requests.Add(request);
        RunCount++;

        var result = ResultSequence.Count > 0 ? ResultSequence.Dequeue() : NextResult;

        foreach (var line in result.StandardOutputLines)
        {
            request.OnStandardOutputLine?.Invoke(line);
            var response = request.StandardInputResponseFactory?.Invoke(line);
            if (response is not null)
            {
                PromptResponses.Add((line, response));
            }
        }

        foreach (var line in result.StandardErrorLines)
        {
            request.OnStandardErrorLine?.Invoke(line);
        }

        return Task.FromResult(result);
    }
}

internal sealed class FakeHidTransport : IHidTransport
{
    private readonly Queue<byte[]> _readQueue = new();

    public bool IsConnected { get; private set; }
    public int? VendorId { get; private set; }
    public int? ProductId { get; private set; }
    public string? SerialNumber { get; private set; }
    public string? DevicePath { get; private set; }
    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan WriteTimeout { get; set; } = TimeSpan.FromSeconds(1);

    public List<byte[]> Writes { get; } = [];
    public int ConnectAttempts { get; private set; }
    public int DisconnectCalls { get; private set; }

    public void EnqueueRead(byte[] response)
    {
        _readQueue.Enqueue(response);
    }

    /// <summary>
    /// Failures to inject into the next connect attempts — one per attempt, either overload —
    /// before a connect is allowed through. This is what makes the HID connect retry policy
    /// observable: which failure kinds buy another attempt and which fail on the spot is only
    /// visible when a connect can actually fail, and with a chosen exception type.
    /// </summary>
    /// <remarks>
    /// An injected failure clears the connection state first. A real transport that fails to
    /// connect is left holding no handle, and leaving the fake reporting <c>IsConnected == true</c>
    /// after a connect that threw would be a state the device can never be in — one where a later
    /// write would succeed against a connection the test believes failed.
    /// </remarks>
    public Queue<Exception> ConnectFailures { get; } = new();

    private void ClearConnectionState()
    {
        IsConnected = false;
        VendorId = null;
        ProductId = null;
        SerialNumber = null;
        DevicePath = null;
    }

    /// <summary>Runs on every connect attempt, either overload, before it is answered.</summary>
    public Action? OnConnect { get; set; }

    public Task ConnectAsync(int vendorId, int productId, string? serialNumber = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OnConnect?.Invoke();
        ConnectAttempts++;
        if (ConnectFailures.Count > 0)
        {
            ClearConnectionState();
            return Task.FromException(ConnectFailures.Dequeue());
        }

        IsConnected = true;
        VendorId = vendorId;
        ProductId = productId;
        SerialNumber = serialNumber;
        DevicePath = "fake-path";
        return Task.CompletedTask;
    }

    public int ConnectByPathAttempts { get; private set; }
    public string? LastConnectByPath { get; private set; }

    public Task ConnectByPathAsync(string devicePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OnConnect?.Invoke();
        ConnectByPathAttempts++;
        LastConnectByPath = devicePath;
        if (ConnectFailures.Count > 0)
        {
            ClearConnectionState();
            return Task.FromException(ConnectFailures.Dequeue());
        }

        IsConnected = true;
        DevicePath = devicePath;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Optional hook invoked by <see cref="WriteAsync"/> before the write is recorded.
    /// Lets a test make a write hang (honoring the linked cancellation token) to verify
    /// per-state timeout enforcement.
    /// </summary>
    public Func<byte[], CancellationToken, Task>? WriteHook { get; set; }

    public async Task WriteAsync(byte[] data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected)
        {
            throw new InvalidOperationException("Not connected.");
        }

        if (WriteHook is not null)
        {
            await WriteHook(data, cancellationToken).ConfigureAwait(false);
        }

        Writes.Add(data.ToArray());
    }

    private bool _dropWhenReadQueueEmpty;

    /// <summary>
    /// Makes the first ReadAsync after the queued responses are exhausted
    /// throw and drop the connection, simulating the device disappearing
    /// from the bus mid-operation.
    /// </summary>
    public void DropWhenReadQueueEmpty() => _dropWhenReadQueueEmpty = true;

    public Task<byte[]> ReadAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsConnected)
        {
            throw new InvalidOperationException("Not connected.");
        }

        if (_readQueue.Count == 0)
        {
            if (_dropWhenReadQueueEmpty)
            {
                _dropWhenReadQueueEmpty = false;
                IsConnected = false;
                throw new IOException("Simulated HID transport drop.");
            }

            throw new InvalidOperationException("No queued HID response available.");
        }

        return Task.FromResult(_readQueue.Dequeue());
    }

    /// <summary>
    /// Optional failure injected by <see cref="DisconnectAsync"/>. Real HID handles do throw on
    /// close (the device was yanked, the handle is already dead), and cleanup paths are supposed
    /// to absorb that rather than let it mask the failure they were cleaning up after — which is
    /// only observable with a disconnect that actually throws.
    /// </summary>
    public Exception? DisconnectFailure { get; set; }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        DisconnectCalls++;
        ClearConnectionState();

        return DisconnectFailure is { } failure
            ? Task.FromException(failure)
            : Task.CompletedTask;
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeHidDeviceEnumerator : IHidDeviceEnumerator
{
    private readonly Queue<IReadOnlyList<HidDeviceInfo>> _responses;
    private readonly IReadOnlyList<HidDeviceInfo> _fallback;

    public FakeHidDeviceEnumerator(
        IReadOnlyList<IReadOnlyList<HidDeviceInfo>> responses,
        IReadOnlyList<HidDeviceInfo>? fallback = null)
    {
        _responses = new Queue<IReadOnlyList<HidDeviceInfo>>(responses);
        _fallback = fallback ?? Array.Empty<HidDeviceInfo>();
    }

    public Task<IReadOnlyList<HidDeviceInfo>> EnumerateAsync(
        int? vendorId = null,
        int? productId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_responses.Count > 0)
        {
            return Task.FromResult(_responses.Dequeue());
        }

        return Task.FromResult(_fallback);
    }
}

internal sealed class ThrowingHidDeviceEnumerator : IHidDeviceEnumerator
{
    private readonly Exception _exception;

    public ThrowingHidDeviceEnumerator(Exception exception)
    {
        _exception = exception;
    }

    public Task<IReadOnlyList<HidDeviceInfo>> EnumerateAsync(
        int? vendorId = null,
        int? productId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException<IReadOnlyList<HidDeviceInfo>>(_exception);
    }
}

internal sealed class FakeUsbLocationProvider : IUsbLocationProvider
{
    private readonly IReadOnlyDictionary<string, string> _locationsByDevicePath;

    public FakeUsbLocationProvider(IReadOnlyDictionary<string, string> locationsByDevicePath)
    {
        _locationsByDevicePath = locationsByDevicePath;
    }

    public List<string> Requests { get; } = [];

    public string? GetLocationKey(string portNameOrDevicePath)
    {
        Requests.Add(portNameOrDevicePath);
        return _locationsByDevicePath.TryGetValue(portNameOrDevicePath, out var location) ? location : null;
    }
}

internal sealed class FakeBootloaderProtocol : IBootloaderProtocol
{
    private readonly IReadOnlyList<byte[]> _hexRecords;
    private readonly IReadOnlyList<FlashCrcRegion> _crcRegions;

    public FakeBootloaderProtocol(
        IReadOnlyList<byte[]> hexRecords,
        IReadOnlyList<FlashCrcRegion>? crcRegions = null)
    {
        _hexRecords = hexRecords;
        _crcRegions = crcRegions ?? Array.Empty<FlashCrcRegion>();
    }

    public byte[] CreateRequestVersionMessage() => [0x11];
    public byte[] CreateEraseFlashMessage() => [0x22];
    public byte[] CreateProgramFlashMessage(byte[] hexRecord) => [0x33, .. hexRecord];
    public byte[] CreateReadCrcMessage(uint address, uint length) =>
        [0x44, .. BitConverter.GetBytes(address), .. BitConverter.GetBytes(length)];
    public byte[] CreateJumpToApplicationMessage() => [0x55];

    /// <summary>
    /// Optional override for <see cref="DecodeVersionResponse"/>. The default decoder only ever
    /// answers the literal "Error", which cannot show whether the session's rejection of a bad
    /// version is case-sensitive — a real protocol implementation is free to spell it differently.
    /// </summary>
    public Func<byte[], string>? VersionDecoder { get; set; }

    public string DecodeVersionResponse(byte[] data)
    {
        if (VersionDecoder is { } decoder)
        {
            return decoder(data);
        }

        if (data.Length == 0 || data[0] == 0xEE)
        {
            return "Error";
        }

        return "1.0";
    }

    public bool DecodeProgramFlashResponse(byte[] data)
    {
        return data.Length >= 2 && data[0] == 0x01 && data[1] == 0x03;
    }

    public bool DecodeEraseFlashResponse(byte[] data)
    {
        return data.Length >= 2 && data[0] == 0x01 && data[1] == 0x02;
    }

    // The enqueued READ_CRC HID response carries the device-reported CRC in
    // its first two bytes (little-endian), so a test drives match/mismatch
    // by enqueuing specific bytes.
    public ushort DecodeReadCrcResponse(byte[] data)
    {
        if (data.Length < 2)
        {
            throw new InvalidDataException("Fake READ_CRC response was too short.");
        }

        return (ushort)(data[0] | (data[1] << 8));
    }

    public IReadOnlyList<FlashCrcRegion> ComputeCrcRegions(string[] hexFileLines) => _crcRegions;

    public List<byte[]> ParseHexFile(string[] hexFileLines)
    {
        return _hexRecords.Select(record => record.ToArray()).ToList();
    }
}

internal sealed class CapturingProgress<T> : IProgress<T>
{
    private readonly ICollection<T> _items;

    public CapturingProgress(ICollection<T> items)
    {
        _items = items;
    }

    public void Report(T value)
    {
        _items.Add(value);
    }
}
