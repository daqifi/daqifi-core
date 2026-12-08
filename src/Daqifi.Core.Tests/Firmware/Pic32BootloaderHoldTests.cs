using System.IO;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Firmware;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>
/// Tests for <see cref="Pic32BootloaderHold"/> (#1112), which keeps a waiting PIC32 bootloader
/// out of Windows USB selective suspend with a pending read. Run over a real
/// <see cref="HidTransport"/> on a fake HID platform, so the exclusive open and the read and close
/// ordering are the transport's own.
/// </summary>
public class Pic32BootloaderHoldTests
{
    private static readonly TimeSpan ShortRead = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task StartAsync_OpensTheDeviceAtThePathExclusively()
    {
        var other = new FakeBootloaderDevice("path-a");
        var target = new FakeBootloaderDevice("path-b");

        await using var hold = await StartAsync([other, target], "path-b");

        Assert.Equal("path-b", hold.DevicePath);
        Assert.True(hold.IsHolding);
        Assert.Equal(1, target.OpenCount);
        Assert.True(target.LastOpenExclusive);
        Assert.Equal(0, other.OpenCount);
    }

    [Fact]
    public async Task WhileHeld_KeepsReadingWithTheKeepAliveTimeout()
    {
        var device = new FakeBootloaderDevice("path-a");

        await using var hold = await StartAsync([device], "path-a");

        // Several reads in a row prove the loop re-issues the read after each timeout, which is what
        // keeps one pending nearly all the time.
        await WaitUntilAsync(() => device.ReadCount >= 3);
        Assert.Equal((int)ShortRead.TotalMilliseconds, device.LastReadTimeoutMs);
        Assert.True(hold.IsHolding);
    }

    [Fact]
    public async Task WhileHeld_NeverWritesToTheDevice()
    {
        // The bootloader's CRC check is off, so any frame the hold wrote could be read as a command.
        var device = new FakeBootloaderDevice("path-a");

        var hold = await StartAsync([device], "path-a");
        await WaitUntilAsync(() => device.ReadCount >= 3);
        await hold.DisposeAsync();

        Assert.Equal(0, device.WriteCount);
    }

    [Fact]
    public async Task WhileHeld_DataFromTheDeviceIsDiscardedAndTheHoldContinues()
    {
        var device = new FakeBootloaderDevice("path-a") { ReturnDataOnRead = 2 };

        await using var hold = await StartAsync([device], "path-a");

        await WaitUntilAsync(() => device.ReadCount >= 4);
        Assert.True(hold.IsHolding);
    }

    [Fact]
    public async Task DisposeAsync_StopsReadingAndClosesTheDevice()
    {
        var device = new FakeBootloaderDevice("path-a");
        var hold = await StartAsync([device], "path-a");
        await WaitUntilAsync(() => device.ReadCount >= 1);

        await hold.DisposeAsync();

        Assert.False(hold.IsHolding);
        Assert.Equal(1, device.CloseCount);
        Assert.False(device.IsConnected);

        var readsAtDispose = device.ReadCount;
        await Task.Delay(ShortRead * 5);
        Assert.Equal(readsAtDispose, device.ReadCount);
    }

    [Fact]
    public async Task DisposeAsync_LetsTheReadInFlightFinishBeforeClosing()
    {
        // Closing the handle under a native read is what the hold avoids by not cancelling it.
        var device = new FakeBootloaderDevice("path-a");
        var hold = await StartAsync([device], "path-a");
        await WaitUntilAsync(() => device.ReadCount >= 1);

        await hold.DisposeAsync();

        Assert.False(device.ClosedWhileReadInFlight);
    }

    [Fact]
    public async Task DisposeAsync_CalledTwice_ClosesTheDeviceOnce()
    {
        var device = new FakeBootloaderDevice("path-a");
        var hold = await StartAsync([device], "path-a");

        await hold.DisposeAsync();
        await hold.DisposeAsync();

        Assert.Equal(1, device.CloseCount);
    }

    [Fact]
    public async Task WhenAReadFails_TheHoldStopsAndReportsIt()
    {
        // The device went away (unplugged, or flashed by another program).
        var device = new FakeBootloaderDevice("path-a");
        var hold = await StartAsync([device], "path-a");
        await WaitUntilAsync(() => device.ReadCount >= 1);

        device.FailReads = true;
        await WaitUntilAsync(() => !hold.IsHolding);

        var readsAfterFailure = device.ReadCount;
        await Task.Delay(ShortRead * 5);
        Assert.Equal(readsAfterFailure, device.ReadCount);

        await hold.DisposeAsync();
        Assert.Equal(1, device.CloseCount);
    }

    [Fact]
    public async Task StartAsync_WhenNoDeviceHasThePath_ThrowsAndDisposesTheTransport()
    {
        var device = new FakeBootloaderDevice("path-a");
        var transport = HidTransport.ForPic32Bootloader(new FakeHidPlatform([device]));

        await Assert.ThrowsAsync<IOException>(() =>
            Pic32BootloaderHold.StartAsync(transport, "path-missing", ShortRead, CancellationToken.None));

        Assert.Equal(0, device.OpenCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => transport.ConnectByPathAsync("path-a"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task StartAsync_WithNoPath_ThrowsArgumentExceptionAndDisposesTheTransport(string? path)
    {
        var device = new FakeBootloaderDevice("path-a");
        var transport = HidTransport.ForPic32Bootloader(new FakeHidPlatform([device]));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            Pic32BootloaderHold.StartAsync(transport, path!, ShortRead, CancellationToken.None));

        Assert.Equal("devicePath", ex.ParamName);
        Assert.Equal(0, device.OpenCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => transport.ConnectByPathAsync("path-a"));
    }

    [Fact]
    public async Task StartAsync_WhenCanceled_ThrowsAndOpensNothing()
    {
        var device = new FakeBootloaderDevice("path-a");
        var transport = HidTransport.ForPic32Bootloader(new FakeHidPlatform([device]));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Pic32BootloaderHold.StartAsync(transport, "path-a", ShortRead, cts.Token));

        Assert.Equal(0, device.OpenCount);
    }

    private static Task<Pic32BootloaderHold> StartAsync(
        IReadOnlyList<IHidTransportDevice> devices,
        string path)
        => Pic32BootloaderHold.StartAsync(
            HidTransport.ForPic32Bootloader(new FakeHidPlatform(devices)),
            path,
            ShortRead,
            CancellationToken.None);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WaitBudget;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not reached in time.");
            }

            await Task.Delay(5);
        }
    }

    private sealed class FakeHidPlatform : IHidPlatform
    {
        private readonly IReadOnlyList<IHidTransportDevice> _devices;

        public FakeHidPlatform(IReadOnlyList<IHidTransportDevice> devices)
        {
            _devices = devices;
        }

        public IReadOnlyList<IHidTransportDevice> EnumerateDevices() => _devices;
    }

    /// <summary>
    /// A bootloader that waits for a flash: it sends nothing, so each read waits out its timeout.
    /// </summary>
    private sealed class FakeBootloaderDevice : IHidTransportDevice
    {
        private int _readCount;
        private int _readsInFlight;
        private int _dataReadsLeft;
        private volatile bool _failReads;

        public FakeBootloaderDevice(string devicePath)
        {
            DevicePath = devicePath;
        }

        public int VendorId => 0x04D8;
        public int ProductId => 0x003C;
        public string DevicePath { get; }
        public string? SerialNumber => null;
        public string? ProductName => "DAQiFi Bootloader";
        public bool IsConnected { get; private set; }

        public int OpenCount { get; private set; }
        public int CloseCount { get; private set; }
        public bool LastOpenExclusive { get; private set; }
        public int WriteCount { get; private set; }
        public int ReadCount => Volatile.Read(ref _readCount);
        public int? LastReadTimeoutMs { get; private set; }
        public bool ClosedWhileReadInFlight { get; private set; }

        public bool FailReads
        {
            get => _failReads;
            set => _failReads = value;
        }

        /// <summary>The first N reads return a byte instead of timing out.</summary>
        public int ReturnDataOnRead
        {
            init => _dataReadsLeft = value;
        }

        public void Open(bool exclusive)
        {
            OpenCount++;
            LastOpenExclusive = exclusive;
            IsConnected = true;
        }

        public void Close()
        {
            CloseCount++;
            if (Volatile.Read(ref _readsInFlight) > 0)
            {
                ClosedWhileReadInFlight = true;
            }

            IsConnected = false;
        }

        public bool Write(byte[] data, int timeoutMs)
        {
            WriteCount++;
            return true;
        }

        public Task<bool> WriteAsync(byte[] data, int timeoutMs)
        {
            WriteCount++;
            return Task.FromResult(true);
        }

        public HidTransportReadResult Read(int timeoutMs) => throw new NotSupportedException();

        public async Task<HidTransportReadResult> ReadAsync(int timeoutMs)
        {
            Interlocked.Increment(ref _readCount);
            Interlocked.Increment(ref _readsInFlight);
            LastReadTimeoutMs = timeoutMs;
            try
            {
                if (_failReads)
                {
                    return HidTransportReadResult.Error([], "device removed");
                }

                if (Interlocked.Decrement(ref _dataReadsLeft) >= 0)
                {
                    return HidTransportReadResult.Success([0x01]);
                }

                await Task.Delay(timeoutMs).ConfigureAwait(false);
                return HidTransportReadResult.TimedOut([]);
            }
            finally
            {
                Interlocked.Decrement(ref _readsInFlight);
            }
        }
    }
}
