using System.IO;

namespace Daqifi.Core.Communication.Transport;

/// <summary>
/// A device handle that no other opener can share, for <see cref="HidOpenMode.RequireExclusive"/>
/// on Windows. HidSharp's Windows stream always opens with read/write sharing, so its
/// <c>OpenOption.Exclusive</c> keeps out only other HidSharp processes; this opens the device path
/// with <see cref="FileShare.None"/> (dwShareMode=0), so the OS refuses every other open while the
/// handle is held, and an open that finds another handle already there fails.
/// </summary>
internal static class ExclusiveDeviceStream
{
    /// <summary>
    /// Opens <paramref name="devicePath"/> for overlapped read and write with no sharing.
    /// </summary>
    /// <exception cref="IOException">Another handle has the device open, or it could not be opened.</exception>
    public static FileStream Open(string devicePath)
    {
        try
        {
            var handle = File.OpenHandle(
                devicePath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None,
                FileOptions.Asynchronous);
            try
            {
                // bufferSize 0: no buffering, so each read and write is one HID report.
                return new FileStream(handle, FileAccess.ReadWrite, bufferSize: 0, isAsync: true);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is UnauthorizedAccessException ||
            ex is ArgumentException ||
            ex is NotSupportedException)
        {
            throw new IOException(
                "The HID device could not be opened exclusively. Another program may have it open.",
                ex);
        }
    }

    /// <summary>
    /// Reads one report of up to <paramref name="reportLength"/> bytes. A read that outlasts
    /// <paramref name="timeoutMs"/> is cancelled, and the result returns after the cancel completes,
    /// so no native read is left running on the handle.
    /// </summary>
    public static HidTransportReadResult Read(FileStream stream, int reportLength, int timeoutMs)
    {
        var buffer = new byte[reportLength];
        using var timeout = new CancellationTokenSource(timeoutMs);
        try
        {
            var count = stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token).GetAwaiter().GetResult();
            if (count < buffer.Length)
            {
                Array.Resize(ref buffer, count);
            }

            return HidTransportReadResult.Success(buffer);
        }
        catch (OperationCanceledException)
        {
            return HidTransportReadResult.TimedOut(Array.Empty<byte>());
        }
        catch (Exception ex) when (
            ex is IOException ||
            ex is ObjectDisposedException)
        {
            return HidTransportReadResult.Error(Array.Empty<byte>(), ex.Message);
        }
    }

    /// <summary>
    /// Writes one report; returns <c>false</c> on a timeout or an I/O failure.
    /// </summary>
    public static bool Write(FileStream stream, byte[] report, int timeoutMs)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        try
        {
            stream.WriteAsync(report, 0, report.Length, timeout.Token).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception ex) when (
            ex is OperationCanceledException ||
            ex is IOException ||
            ex is ObjectDisposedException)
        {
            return false;
        }
    }
}
