using System.IO;
using Daqifi.Core.Communication.Transport;

namespace Daqifi.Core.Tests.Communication.Transport;

public class HidTransportTests
{
    [Fact]
    public void Constructor_DefaultReadTimeout_IsTenSeconds()
    {
        var platform = new FakeHidPlatform([]);
        using var transport = new HidTransport(platform);

        Assert.Equal(TimeSpan.FromSeconds(10), transport.ReadTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), transport.WriteTimeout);
    }

    [Fact]
    public void ForPic32Bootloader_HasThirtySecondTimeoutsAndExclusiveAccess()
    {
        // #1112: a late erase or a bank finalize keeps the bootloader busy for more than the 10 s
        // general default, and the bootloader's CRC check is off, so the flash transport needs both.
        using var transport = HidTransport.ForPic32Bootloader(new FakeHidPlatform([]));

        Assert.Equal(TimeSpan.FromSeconds(30), transport.ReadTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), transport.WriteTimeout);
        Assert.True(transport.ExclusiveAccess);
    }

    [Fact]
    public void ForPic32Bootloader_PublicFactory_HasTheSameConfiguration()
    {
        // Constructing a transport touches no device; the platform adapter is only used on connect.
        using var transport = HidTransport.ForPic32Bootloader();

        Assert.Equal(TimeSpan.FromSeconds(30), transport.ReadTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), transport.WriteTimeout);
        Assert.True(transport.ExclusiveAccess);
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public async Task ForPic32Bootloader_ConnectByPath_OpensTheDeviceExclusivelyAndWritesWithThirtySeconds()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        using var transport = HidTransport.ForPic32Bootloader(new FakeHidPlatform([device]));

        await transport.ConnectByPathAsync("path-a");
        await transport.WriteAsync([0x01]);

        Assert.True(device.LastOpenExclusive);
        Assert.Equal(30_000, device.LastWriteTimeoutMs);
    }

    [Fact]
    public void FirmwareUpdateServiceOptions_DefaultBootloaderResponseTimeout_MatchesTheBootloaderTransport()
    {
        // The service passes BootloaderResponseTimeout to every bootloader read while writes use the
        // transport's WriteTimeout; both must default to the same 30 s window (#1112).
        using var transport = HidTransport.ForPic32Bootloader(new FakeHidPlatform([]));

        Assert.Equal(TimeSpan.FromSeconds(30), new Daqifi.Core.Firmware.FirmwareUpdateServiceOptions().BootloaderResponseTimeout);
        Assert.Equal(transport.ReadTimeout, new Daqifi.Core.Firmware.FirmwareUpdateServiceOptions().BootloaderResponseTimeout);
    }

    [Fact]
    public async Task ConnectAsync_WithMatchingDevice_OpensAndStoresMetadata()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        var platform = new FakeHidPlatform([device]);

        using var transport = new HidTransport(platform);

        await transport.ConnectAsync(0x04D8, 0x003C);

        Assert.True(transport.IsConnected);
        Assert.Equal(0x04D8, transport.VendorId);
        Assert.Equal(0x003C, transport.ProductId);
        Assert.Equal("SN-A", transport.SerialNumber);
        Assert.Equal("path-a", transport.DevicePath);
        Assert.Equal(1, device.OpenCount);
    }

    [Fact]
    public async Task ConnectAsync_ByDefault_OpensDeviceShared()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        var platform = new FakeHidPlatform([device]);

        using var transport = new HidTransport(platform);

        await transport.ConnectAsync(0x04D8, 0x003C);

        // ExclusiveAccess defaults false so non-bootloader HID consumers keep a shared open.
        Assert.False(transport.ExclusiveAccess);
        Assert.False(device.LastOpenExclusive);
    }

    [Fact]
    public async Task ConnectAsync_WhenExclusiveAccessSet_OpensDeviceExclusively()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        var platform = new FakeHidPlatform([device]);

        using var transport = new HidTransport(platform) { ExclusiveAccess = true };

        await transport.ConnectAsync(0x04D8, 0x003C);

        // A2: the bootloader flash must hold the HID handle exclusively. The flag is threaded to the
        // device open so the stray-write guard (and discovery lockout) is actually requested.
        // Best-effort: a refused exclusive open may still fall back to a shared one.
        Assert.Equal(HidOpenMode.PreferExclusive, device.LastOpenMode);
    }

    [Fact]
    public async Task ConnectAsync_WhenRequireExclusiveAccessSet_OpensWithNoSharedFallback()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        var platform = new FakeHidPlatform([device]);

        using var transport = new HidTransport(platform) { RequireExclusiveAccess = true };

        await transport.ConnectAsync(0x04D8, 0x003C);

        Assert.Equal(HidOpenMode.RequireExclusive, device.LastOpenMode);
    }

    [Fact]
    public async Task ConnectAsync_WithSerialFilter_SelectsMatchingDevice()
    {
        var first = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        var second = new FakeHidTransportDevice(0x04D8, 0x003C, "path-b", "SN-B");
        var platform = new FakeHidPlatform([first, second]);

        using var transport = new HidTransport(platform);

        await transport.ConnectAsync(0x04D8, 0x003C, serialNumber: "SN-B");

        Assert.True(transport.IsConnected);
        Assert.Equal("SN-B", transport.SerialNumber);
        Assert.Equal("path-b", transport.DevicePath);
        Assert.Equal(0, first.OpenCount);
        Assert.Equal(1, second.OpenCount);
    }

    [Fact]
    public async Task ConnectAsync_WhenAlreadyConnected_DoesNotOpenAnotherDevice()
    {
        var first = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        var second = new FakeHidTransportDevice(0x04D8, 0x003C, "path-b", "SN-B");
        var platform = new FakeHidPlatform([first, second]);

        using var transport = new HidTransport(platform);
        await transport.ConnectAsync(0x04D8, 0x003C);
        await transport.ConnectAsync(0x04D8, 0x003C);

        Assert.Equal(1, platform.EnumerateCalls);
        Assert.Equal(1, first.OpenCount);
        Assert.Equal(0, second.OpenCount);
    }

    [Fact]
    public async Task ConnectAsync_WhenNoMatchingDevice_ThrowsIOException()
    {
        var platform = new FakeHidPlatform([]);
        using var transport = new HidTransport(platform);

        await Assert.ThrowsAsync<IOException>(() => transport.ConnectAsync(0x04D8, 0x003C));
    }

    [Fact]
    public async Task ConnectByPathAsync_WithMatchingPath_OpensThatExactDevice()
    {
        // Two identical bootloaders (same VID/PID, no serial); only the path tells them apart.
        var deviceA = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", string.Empty);
        var deviceB = new FakeHidTransportDevice(0x04D8, 0x003C, "path-b", string.Empty);
        var platform = new FakeHidPlatform([deviceA, deviceB]);

        using var transport = new HidTransport(platform);

        await transport.ConnectByPathAsync("path-b");

        Assert.True(transport.IsConnected);
        Assert.Equal("path-b", transport.DevicePath);
        Assert.Equal(0, deviceA.OpenCount);
        Assert.Equal(1, deviceB.OpenCount);
    }

    [Fact]
    public async Task ConnectByPathAsync_WhenNoDeviceMatchesPath_ThrowsIOException()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        var platform = new FakeHidPlatform([device]);
        using var transport = new HidTransport(platform);

        await Assert.ThrowsAsync<IOException>(() => transport.ConnectByPathAsync("path-z"));
        Assert.False(transport.IsConnected);
        Assert.Equal(0, device.OpenCount);
    }

    [Fact]
    public async Task ConnectByPathAsync_WithEmptyPath_ThrowsArgumentException()
    {
        var platform = new FakeHidPlatform([]);
        using var transport = new HidTransport(platform);

        await Assert.ThrowsAsync<ArgumentException>(() => transport.ConnectByPathAsync("  "));
    }

    [Fact]
    public async Task WriteAsync_WhenNotConnected_ThrowsInvalidOperationException()
    {
        var platform = new FakeHidPlatform([]);
        using var transport = new HidTransport(platform);

        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.WriteAsync([0x01]));
    }

    [Fact]
    public async Task WriteAsync_WhenWriteFails_ThrowsIOException()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A")
        {
            NextWriteResult = false
        };

        var platform = new FakeHidPlatform([device]);
        using var transport = new HidTransport(platform);
        await transport.ConnectAsync(0x04D8, 0x003C);

        await Assert.ThrowsAsync<IOException>(() => transport.WriteAsync([0xAB, 0xCD]));
    }

    [Fact]
    public async Task WriteAsync_UsesConfiguredWriteTimeout()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        var platform = new FakeHidPlatform([device]);
        using var transport = new HidTransport(platform)
        {
            WriteTimeout = TimeSpan.FromMilliseconds(321)
        };

        await transport.ConnectAsync(0x04D8, 0x003C);
        await transport.WriteAsync([0xAB, 0xCD]);

        Assert.Equal(321, device.LastWriteTimeoutMs);
    }

    [Fact]
    public async Task ReadAsync_WhenTimedOut_ThrowsTimeoutException()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A")
        {
            NextReadResult = HidTransportReadResult.TimedOut(Array.Empty<byte>())
        };

        var platform = new FakeHidPlatform([device]);
        using var transport = new HidTransport(platform);
        await transport.ConnectAsync(0x04D8, 0x003C);

        await Assert.ThrowsAsync<TimeoutException>(() => transport.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_WhenReadFails_ThrowsIOException()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A")
        {
            NextReadResult = HidTransportReadResult.Error(Array.Empty<byte>(), "Read failed")
        };

        var platform = new FakeHidPlatform([device]);
        using var transport = new HidTransport(platform);
        await transport.ConnectAsync(0x04D8, 0x003C);

        await Assert.ThrowsAsync<IOException>(() => transport.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_WithTimeoutOverride_UsesProvidedTimeout()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A")
        {
            NextReadResult = HidTransportReadResult.Success([0xAA])
        };

        var platform = new FakeHidPlatform([device]);
        using var transport = new HidTransport(platform);
        await transport.ConnectAsync(0x04D8, 0x003C);

        var data = await transport.ReadAsync(TimeSpan.FromMilliseconds(250));

        Assert.Equal(new byte[] { 0xAA }, data);
        Assert.Equal(250, device.LastReadTimeoutMs);
    }

    [Fact]
    public async Task DisconnectAsync_ClosesDeviceAndClearsMetadata()
    {
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A");
        var platform = new FakeHidPlatform([device]);

        using var transport = new HidTransport(platform);
        await transport.ConnectAsync(0x04D8, 0x003C);

        await transport.DisconnectAsync();

        Assert.False(transport.IsConnected);
        Assert.Null(transport.VendorId);
        Assert.Null(transport.ProductId);
        Assert.Null(transport.SerialNumber);
        Assert.Null(transport.DevicePath);
        Assert.Equal(1, device.CloseCount);
    }

    [Fact]
    public async Task DisconnectAsync_CanceledWhileAReadIsInFlight_LeavesTheDeviceConnected()
    {
        // Closing the device under a read is what the wait exists to avoid, so giving up the wait
        // gives up the disconnect.
        var device = new FakeHidTransportDevice(0x04D8, 0x003C, "path-a", "SN-A")
        {
            PendingRead = new TaskCompletionSource<HidTransportReadResult>(
                TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var transport = new HidTransport(new FakeHidPlatform([device]));
        await transport.ConnectAsync(0x04D8, 0x003C);
        var read = transport.ReadAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.DisconnectAsync(cts.Token));

        Assert.True(transport.IsConnected);
        Assert.Equal(0, device.CloseCount);

        device.PendingRead.SetResult(HidTransportReadResult.Success([0xAA]));
        Assert.Equal(new byte[] { 0xAA }, await read);
        await transport.DisconnectAsync();
        Assert.False(transport.IsConnected);
    }

    private sealed class FakeHidPlatform : IHidPlatform
    {
        private readonly IReadOnlyList<IHidTransportDevice> _devices;

        public FakeHidPlatform(IReadOnlyList<IHidTransportDevice> devices)
        {
            _devices = devices;
        }

        public int EnumerateCalls { get; private set; }

        public IReadOnlyList<IHidTransportDevice> EnumerateDevices()
        {
            EnumerateCalls++;
            return _devices;
        }
    }

    private sealed class FakeHidTransportDevice : IHidTransportDevice
    {
        public FakeHidTransportDevice(int vendorId, int productId, string devicePath, string serialNumber)
        {
            VendorId = vendorId;
            ProductId = productId;
            DevicePath = devicePath;
            SerialNumber = serialNumber;
            ProductName = "DAQiFi Bootloader";
        }

        public int VendorId { get; }
        public int ProductId { get; }
        public string DevicePath { get; }
        public string? SerialNumber { get; }
        public string? ProductName { get; }
        public bool IsConnected { get; private set; }

        public int OpenCount { get; private set; }
        public int CloseCount { get; private set; }
        public bool LastOpenExclusive => LastOpenMode != HidOpenMode.Shared;
        public HidOpenMode LastOpenMode { get; private set; }
        public int? LastWriteTimeoutMs { get; private set; }
        public int? LastReadTimeoutMs { get; private set; }

        public bool NextWriteResult { get; set; } = true;
        public HidTransportReadResult NextReadResult { get; set; }
            = HidTransportReadResult.Success(Array.Empty<byte>());

        /// <summary>When set, reads stay in flight until the test completes it.</summary>
        public TaskCompletionSource<HidTransportReadResult>? PendingRead { get; init; }

        public void Open(HidOpenMode mode)
        {
            OpenCount++;
            LastOpenMode = mode;
            IsConnected = true;
        }

        public void Close()
        {
            CloseCount++;
            IsConnected = false;
        }

        public bool Write(byte[] data, int timeoutMs)
        {
            LastWriteTimeoutMs = timeoutMs;
            return NextWriteResult;
        }

        public Task<bool> WriteAsync(byte[] data, int timeoutMs)
        {
            LastWriteTimeoutMs = timeoutMs;
            return Task.FromResult(NextWriteResult);
        }

        public HidTransportReadResult Read(int timeoutMs)
        {
            LastReadTimeoutMs = timeoutMs;
            return NextReadResult;
        }

        public Task<HidTransportReadResult> ReadAsync(int timeoutMs)
        {
            LastReadTimeoutMs = timeoutMs;
            return PendingRead?.Task ?? Task.FromResult(NextReadResult);
        }
    }
}
