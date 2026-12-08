using System.IO;
using HidSharp;

namespace Daqifi.Core.Communication.Transport;

internal interface IHidPlatform
{
    IReadOnlyList<IHidTransportDevice> EnumerateDevices();
}

internal interface IHidTransportDevice
{
    // Implementations are not thread-safe. Callers should synchronize access.
    int VendorId { get; }
    int ProductId { get; }
    string DevicePath { get; }
    string? SerialNumber { get; }
    string? ProductName { get; }
    bool IsConnected { get; }

    // PreferExclusive asks for a best-effort exclusive open and falls back to a shared open when it is
    // refused (HidSharp: its interprocess lock, which only other HidSharp openers honour; macOS: an
    // IOKit seize). RequireExclusive must keep every other user-mode opener out (Windows: a native
    // open with dwShareMode=0; macOS: an IOKit seize) and throws an IOException when it cannot,
    // including on Linux, where no open can.
    void Open(HidOpenMode mode);
    void Close();
    bool Write(byte[] data, int timeoutMs);
    Task<bool> WriteAsync(byte[] data, int timeoutMs);
    HidTransportReadResult Read(int timeoutMs);
    Task<HidTransportReadResult> ReadAsync(int timeoutMs);
}

/// <summary>
/// How <see cref="IHidTransportDevice.Open"/> shares the device with other openers.
/// </summary>
internal enum HidOpenMode
{
    /// <summary>A shared open.</summary>
    Shared,

    /// <summary>An exclusive open, or a shared open when the exclusive open is refused.</summary>
    PreferExclusive,

    /// <summary>An exclusive open; the open fails when exclusive access is refused.</summary>
    RequireExclusive
}

internal enum HidTransportReadStatus
{
    Success,
    TimedOut,
    Error
}

internal readonly record struct HidTransportReadResult(
    HidTransportReadStatus Status,
    byte[] Data,
    string? ErrorMessage = null)
{
    public static HidTransportReadResult Success(byte[] data)
        => new(HidTransportReadStatus.Success, data);

    public static HidTransportReadResult TimedOut(byte[] data)
        => new(HidTransportReadStatus.TimedOut, data, "HID read timed out.");

    public static HidTransportReadResult Error(byte[] data, string message)
        => new(HidTransportReadStatus.Error, data, message);
}

internal sealed class HidSharpPlatform : IHidPlatform
{
    public IReadOnlyList<IHidTransportDevice> EnumerateDevices()
    {
        try
        {
            return DeviceList.Local.GetHidDevices()
                .Select(device => (IHidTransportDevice)new HidSharpTransportDevice(device))
                .ToList();
        }
        catch (Exception ex) when (
            ex is DllNotFoundException ||
            ex is PlatformNotSupportedException ||
            ex is EntryPointNotFoundException ||
            ex is BadImageFormatException ||
            ex is TypeInitializationException)
        {
            throw new InvalidOperationException(
                "HID backend is unavailable. USB HID enumeration could not be initialized in this process.",
                ex);
        }
    }
}

internal sealed class HidSharpTransportDevice : IHidTransportDevice
{
    private readonly HidDevice _device;
    private HidStream? _stream;

    // The Windows RequireExclusive handle. HidSharp's own Windows stream always opens with
    // FILE_SHARE_READ | FILE_SHARE_WRITE (its OpenOption.Exclusive is only an interprocess lock among
    // HidSharp processes), so a strict open bypasses it.
    private FileStream? _exclusiveStream;

    public HidSharpTransportDevice(HidDevice device)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        VendorId = _device.VendorID;
        ProductId = _device.ProductID;
        DevicePath = _device.DevicePath;
        SerialNumber = ReadSerialNumber(_device);
        ProductName = ReadProductName(_device);
    }

    public int VendorId { get; }
    public int ProductId { get; }
    public string DevicePath { get; }
    public string? SerialNumber { get; }
    public string? ProductName { get; }
    public bool IsConnected
    {
        get
        {
            Stream? stream = _exclusiveStream;
            stream ??= _stream;
            if (stream == null)
            {
                return false;
            }

            try
            {
                return stream.CanRead && stream.CanWrite;
            }
            catch (Exception ex) when (
                ex is ObjectDisposedException ||
                ex is IOException)
            {
                return false;
            }
        }
    }

    public void Open(HidOpenMode mode)
    {
        if (_stream != null || _exclusiveStream != null)
        {
            return;
        }

        if (mode == HidOpenMode.RequireExclusive)
        {
            if (!OperatingSystem.IsWindows())
            {
                // HidSharp's exclusive option is only an interprocess lock among HidSharp processes,
                // and hidraw has no share modes, so no open here can keep every other program out.
                throw new IOException(
                    "An exclusive HID open is not available on this platform; other programs could still open the device.");
            }

            _exclusiveStream = ExclusiveDeviceStream.Open(DevicePath);
            return;
        }

        HidStream? opened = null;
        Exception? exclusiveOpenError = null;

        if (mode != HidOpenMode.Shared)
        {
            // A2 (stray-write guard): open the bootloader's vendor collection with HidSharp's
            // exclusive option so no other HidSharp opener — the desktop's own HID discovery loop, a
            // second app instance — can open or write to the device while this handle is held. On
            // Windows this is HidSharp's interprocess lock, not dwShareMode=0: its stream still opens
            // with read/write sharing (RequireExclusive takes the native path above instead). The
            // PIC32 bootloader's CRC check is disabled, so a stray SOH…EOT frame from another opener could be mis-parsed as an ERASE; the exclusive handle guards
            // against that. A vendor-defined top-level collection (Usage Page 0xFF00) permits
            // exclusive access, unlike the system keyboard/mouse collections hidclass keeps shared.
            var exclusiveConfig = new OpenConfiguration();
            exclusiveConfig.SetOption(OpenOption.Exclusive, true);

            // Best-effort: a refused exclusive open falls through to the shared open below, so a flash
            // that works today is never regressed by the added guard. This covers BOTH ways HidSharp can
            // refuse — TryOpen returning false AND TryOpen throwing (e.g. a sharing-violation surfaced as
            // an exception) — otherwise an exclusive-open throw would become a hard connection failure.
            try
            {
                if (_device.TryOpen(exclusiveConfig, out var exclusiveStream) && exclusiveStream != null)
                {
                    opened = exclusiveStream;
                }
                else
                {
                    // TryOpen reported failure; dispose any partial stream so it isn't leaked.
                    exclusiveStream?.Dispose();
                }
            }
            catch (Exception ex)
            {
                // Exclusive open threw; remember why and leave opened == null so the shared open below
                // is attempted. The cause is chained into the final throw if the shared open also fails.
                exclusiveOpenError = ex;
            }
        }

        if (opened == null)
        {
            // The shared open can also throw (not just return false); catch it so a throwing shared
            // fallback still routes through our normalized IOException and never drops the exclusive cause.
            HidStream? sharedStream = null;
            Exception? sharedOpenError = null;
            try
            {
                if (!_device.TryOpen(out sharedStream) || sharedStream == null)
                {
                    // TryOpen reported failure; dispose any partial stream and fall through to the throw.
                    sharedStream?.Dispose();
                    sharedStream = null;
                }
            }
            catch (Exception ex)
            {
                sharedOpenError = ex;
            }

            if (sharedStream == null)
            {
                // Both opens failed — preserve whatever cause(s) we have. When both threw, chain both via
                // an AggregateException so neither root cause is lost for diagnosis.
                var cause = exclusiveOpenError != null && sharedOpenError != null
                    ? new AggregateException(exclusiveOpenError, sharedOpenError)
                    : sharedOpenError ?? exclusiveOpenError;
                throw new IOException("Failed to open HID device.", cause);
            }

            opened = sharedStream;
        }

        _stream = opened;
    }

    public void Close()
    {
        var exclusiveStream = _exclusiveStream;
        _exclusiveStream = null;
        exclusiveStream?.Dispose();

        var stream = _stream;
        _stream = null;
        stream?.Dispose();
    }

    public bool Write(byte[] data, int timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (_exclusiveStream is { } exclusiveStream)
        {
            return ExclusiveDeviceStream.Write(exclusiveStream, FormatOutputReport(data), timeoutMs);
        }

        var stream = GetOpenStream();
        stream.WriteTimeout = timeoutMs;
        var payload = FormatOutputReport(data);

        try
        {
            stream.Write(payload);
            return true;
        }
        catch (Exception ex) when (
            ex is TimeoutException ||
            ex is IOException ||
            ex is ObjectDisposedException)
        {
            return false;
        }
    }

    public Task<bool> WriteAsync(byte[] data, int timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Task.FromResult(Write(data, timeoutMs));
    }

    public HidTransportReadResult Read(int timeoutMs)
    {
        if (_exclusiveStream is { } exclusiveStream)
        {
            var reportLength = _device.GetMaxInputReportLength();
            if (reportLength <= 0)
            {
                return HidTransportReadResult.Error(Array.Empty<byte>(), "Can't read from this device.");
            }

            var result = ExclusiveDeviceStream.Read(exclusiveStream, reportLength, timeoutMs);
            return result.Status == HidTransportReadStatus.Success
                ? HidTransportReadResult.Success(ExtractInputPayload(result.Data))
                : result;
        }

        var stream = GetOpenStream();
        stream.ReadTimeout = timeoutMs;

        try
        {
            var report = stream.Read() ?? Array.Empty<byte>();
            var payload = ExtractInputPayload(report);
            return HidTransportReadResult.Success(payload);
        }
        catch (TimeoutException)
        {
            return HidTransportReadResult.TimedOut(Array.Empty<byte>());
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is ObjectDisposedException)
        {
            return HidTransportReadResult.Error(
                Array.Empty<byte>(),
                ex.Message);
        }
    }

    public Task<HidTransportReadResult> ReadAsync(int timeoutMs)
    {
        return Task.FromResult(Read(timeoutMs));
    }

    private static string? ReadSerialNumber(HidDevice device)
    {
        try
        {
            return HidStringNormalization.Normalize(device.GetSerialNumber());
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadProductName(HidDevice device)
    {
        try
        {
            return HidStringNormalization.Normalize(device.GetProductName());
        }
        catch
        {
            return null;
        }
    }

    private HidStream GetOpenStream()
    {
        if (_stream == null)
        {
            throw new InvalidOperationException("HID device stream is not open.");
        }

        return _stream;
    }

    private byte[] FormatOutputReport(byte[] payload)
    {
        var reportLength = _device.GetMaxOutputReportLength();
        if (reportLength <= 0)
        {
            return payload;
        }

        var maxPayloadLength = reportLength - 1;
        if (payload.Length > maxPayloadLength)
        {
            throw new IOException(
                $"HID payload length {payload.Length} exceeds max report payload size {maxPayloadLength}.");
        }

        // Keep compatibility with the previous transport behavior:
        // callers provide protocol payload only; prepend report ID byte and pad.
        var formatted = new byte[reportLength];
        Array.Copy(payload, 0, formatted, 1, payload.Length);
        return formatted;
    }

    private static byte[] ExtractInputPayload(byte[] report)
    {
        if (report.Length <= 1)
        {
            return Array.Empty<byte>();
        }

        // Report ID is the first byte for HID APIs; protocol payload starts after it.
        var payload = new byte[report.Length - 1];
        Array.Copy(report, 1, payload, 0, payload.Length);
        return payload;
    }
}
