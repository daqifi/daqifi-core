using System.IO;
using Daqifi.Core.Communication.Transport;

namespace Daqifi.Core.Firmware;

/// <summary>
/// Keeps a PIC32 bootloader that waits for a flash awake: it opens the bootloader exclusively by
/// device path and keeps one HID read pending until it is disposed.
/// </summary>
/// <remarks>
/// <para>
/// On Windows, USB selective suspend can suspend a bootloader that waits with no I/O. The
/// bootloader does not recover from that suspend, so the version handshake of the next flash
/// times out (daqifi/daqifi-nyquist-firmware#568). An open handle alone does not stop the suspend;
/// a pending read does. The hold never writes to the device: a read carries no data to the
/// bootloader, so it cannot be read as a command. On other platforms the pending read is
/// harmless.
/// </para>
/// <para>
/// The hold opens the device exclusively, so it also keeps other programs from writing to it.
/// It requires the exclusive handle: if another program has the device open, or the platform
/// refuses exclusive access, <see cref="StartAsync(string, CancellationToken)"/> fails rather than
/// hold the device with a shared handle. The exclusive handle also keeps out the flasher: dispose the hold before you call
/// <see cref="IFirmwareUpdateService.UpdateFirmwareAsync"/> for the same device. Disposal stops
/// the read and closes the handle; it takes up to one keep-alive read (about 1 s) because the
/// hold lets the read in flight finish instead of abandoning it.
/// </para>
/// <para>
/// If the device goes away (it is unplugged, or another program flashes it), the read fails and
/// the hold stops. <see cref="IsHolding"/> then returns <c>false</c>. Dispose the hold and start a
/// new one if you still need it.
/// </para>
/// </remarks>
public sealed class Pic32BootloaderHold : IAsyncDisposable
{
    /// <summary>
    /// How long each keep-alive read waits. Short, so a read is pending nearly all the time and
    /// disposal is quick; long enough that the loop does not spin. A waiting bootloader sends
    /// nothing, so each read times out and is issued again at once.
    /// </summary>
    internal static readonly TimeSpan DefaultKeepAliveReadTimeout = TimeSpan.FromSeconds(1);

    private readonly HidTransport _transport;
    private readonly TimeSpan _keepAliveReadTimeout;
    private readonly Task _keepAliveLoop;
    private volatile bool _stopRequested;

    // Set once, by the first DisposeAsync; completes after the handle is closed. Every later caller
    // awaits it, so no caller's DisposeAsync returns while the handle is still open.
    private TaskCompletionSource? _disposal;

    private Pic32BootloaderHold(HidTransport transport, string devicePath, TimeSpan keepAliveReadTimeout)
    {
        _transport = transport;
        _keepAliveReadTimeout = keepAliveReadTimeout;
        DevicePath = devicePath;

        // A dedicated loop off the caller's context, so a caller that blocks its thread does not
        // stall the reads that keep the device awake.
        _keepAliveLoop = Task.Run(KeepAliveLoopAsync);
    }

    /// <summary>
    /// Gets the HID device path of the held bootloader.
    /// </summary>
    public string DevicePath { get; }

    /// <summary>
    /// Gets whether the hold still has the device open with a read pending. Returns <c>false</c>
    /// after disposal, and after a read failed because the device went away.
    /// </summary>
    public bool IsHolding => Volatile.Read(ref _disposal) == null && !_keepAliveLoop.IsCompleted;

    /// <summary>
    /// Opens the PIC32 bootloader at <paramref name="devicePath"/> exclusively and starts keeping
    /// it awake.
    /// </summary>
    /// <param name="devicePath">
    /// The HID device path of the bootloader, for example
    /// <see cref="Device.Discovery.IDeviceInfo.DevicePath"/> from HID discovery or an entry of
    /// <see cref="AmbiguousBootloaderTargetException.CandidateDevicePaths"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The running hold. Dispose it to release the device.</returns>
    /// <exception cref="ArgumentException"><paramref name="devicePath"/> is null or white space.</exception>
    /// <exception cref="IOException">
    /// No HID device has that path, or it could not be opened exclusively (another program has it
    /// open, or the platform refuses exclusive access).
    /// </exception>
    public static Task<Pic32BootloaderHold> StartAsync(
        string devicePath,
        CancellationToken cancellationToken = default)
        => StartAsync(
            HidTransport.ForPic32Bootloader(),
            devicePath,
            DefaultKeepAliveReadTimeout,
            cancellationToken);

    /// <summary>
    /// Test seam: opens <paramref name="devicePath"/> exclusively on <paramref name="transport"/>,
    /// which the hold then owns and disposes (also when the open fails).
    /// </summary>
    internal static async Task<Pic32BootloaderHold> StartAsync(
        HidTransport transport,
        string devicePath,
        TimeSpan keepAliveReadTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transport);
        try
        {
            if (string.IsNullOrWhiteSpace(devicePath))
            {
                throw new ArgumentException("Device path cannot be null or empty.", nameof(devicePath));
            }

            // No shared-open fallback: IsHolding must not report a hold another program can write
            // through.
            transport.RequireExclusiveAccess = true;
            await transport.ConnectByPathAsync(devicePath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            transport.Dispose();
            throw;
        }

        return new Pic32BootloaderHold(transport, devicePath, keepAliveReadTimeout);
    }

    /// <summary>
    /// Stops the keep-alive read and closes the device handle, so a flasher can open the device.
    /// Waits for the read in flight to finish (up to one keep-alive read, about 1 s). Safe to call
    /// more than once and from several threads at once: every call returns only after the handle
    /// is closed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        var disposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Interlocked.CompareExchange(ref _disposal, disposal, null);
        if (first != null)
        {
            // Another call is closing the handle. Return when it has, not before: a caller that
            // starts the flasher on return must find the device free.
            await first.Task.ConfigureAwait(false);
            return;
        }

        _stopRequested = true;

        try
        {
            // The read is not cancelled. Cancelling abandons the native read with the handle still
            // open, and the close below would then run under it. Each read is bounded by the
            // keep-alive read timeout, so the loop sees the flag within one read.
            await _keepAliveLoop.ConfigureAwait(false);

            _transport.Dispose();
        }
        finally
        {
            // The loop catches every exception and HidTransport.Dispose swallows close errors, so
            // this does not hide a failure; it keeps the other callers from waiting forever.
            disposal.TrySetResult();
        }
    }

    private async Task KeepAliveLoopAsync()
    {
        while (!_stopRequested)
        {
            try
            {
                // A waiting bootloader sends nothing, so this normally times out. Anything it does
                // return is discarded: no command is in flight.
                await _transport.ReadAsync(_keepAliveReadTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The expected result. Issue the next read at once.
            }
            catch (Exception)
            {
                // The device went away or the handle failed. Stop; IsHolding reports it.
                return;
            }
        }
    }
}
