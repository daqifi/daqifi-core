using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Daqifi.Core.Device.Diagnostics;

/// <summary>
/// Exposes the firmware's logging and diagnostics surface — the system log buffer, runtime log
/// levels, SCPI command history, error-queue depth, and streaming/memory performance counters.
/// </summary>
/// <remarks>
/// <para>
/// These values originate on the device; this interface is a typed wrapper over the corresponding
/// SCPI queries, not a client-side instrumentation framework. All methods require an established
/// connection and run as text commands, so avoid issuing them concurrently with each other or with
/// other text-mode operations on the same device.
/// </para>
/// <para>
/// <b>Query while the device is not streaming.</b> These calls do not stop an active capture, but
/// the firmware does not stop either: its stream frames interleave with the reply and can destroy
/// the front of it. The counter queries detect that and throw
/// <see cref="DeviceDiagnosticsCorruptedResponseException"/> rather than return a partial reading
/// as a complete one, so a mid-capture call is best treated as opportunistic — it may fail, and
/// stopping the stream is the only way to be sure of a clean read.
/// </para>
/// </remarks>
public interface IDeviceDiagnostics
{
    /// <summary>
    /// Reads and clears the device system log buffer (<c>SYSTem:LOG?</c>).
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>The buffered log entries, oldest first; empty when the buffer was empty.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    Task<IReadOnlyList<SystemLogEntry>> DrainSystemLogAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears the device system log buffer without reading it (<c>SYSTem:LOG:CLEar</c>).
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="DeviceDiagnosticsException">Thrown when the device's error queue reports that it refused the command, or when no error-queue verdict arrived, so whether it was applied is unknown (the command is not resent).</exception>
    /// <exception cref="DeviceDiagnosticsCorruptedResponseException">Thrown when no verdict could be read because the reply arrived corrupted by an active stream's frames; stop streaming and check the device's state.</exception>
    Task ClearSystemLogAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the runtime log level for a single firmware module (<c>SYSTem:LOG:LEVel</c>).
    /// </summary>
    /// <param name="module">The module name (e.g. <c>STREAM</c>, <c>WIFI</c>, <c>SD</c>). Case-insensitive on the device.</param>
    /// <param name="level">The log level.</param>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>The level actually applied, as read back from the device with <c>SYSTem:LOG:LEVel?</c> (may be capped by the module's ceiling).</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="System.ArgumentException">Thrown when <paramref name="module"/> is null, empty, or contains invalid characters.</exception>
    /// <exception cref="System.ArgumentOutOfRangeException">Thrown when <paramref name="level"/> is not a defined <see cref="DeviceLogLevel"/>.</exception>
    /// <exception cref="DeviceDiagnosticsException">Thrown when the device rejected the request, returned an unparseable response, or sent no error-queue verdict, so whether the level was applied is unknown (the command is not resent).</exception>
    /// <exception cref="DeviceDiagnosticsCorruptedResponseException">Thrown when the reply arrived corrupted by an active stream's frames; stop streaming and query again.</exception>
    Task<LogLevelSetting> SetLogLevelAsync(string module, DeviceLogLevel level, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the device's recent SCPI command history (<c>SYSTem:LOG:CMDHistory?</c>).
    /// </summary>
    /// <remarks>
    /// The device numbers its history lines backwards from the present — <c>1:</c> is the most recent
    /// command — and prints them in descending order, so the newest command arrives last. That numeric
    /// prefix is stripped, and the device's order is preserved: the result reads as a chronological
    /// transcript. The history query itself is the last entry in its own reply.
    /// </remarks>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>The remembered commands, oldest first; empty when there is no history.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="DeviceDiagnosticsException">Thrown when the device returned an error, or answered with no history at all. Firmware 3.10.0 and newer refuses the query during a stream; stop streaming and query again.</exception>
    Task<IReadOnlyList<string>> GetCommandHistoryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Injects a handful of test messages into the system log for pipeline verification (<c>SYSTem:LOG:TEST</c>).
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="DeviceDiagnosticsException">Thrown when the device's error queue reports that it refused the command, or when no error-queue verdict arrived, so whether it was applied is unknown (the command is not resent).</exception>
    /// <exception cref="DeviceDiagnosticsCorruptedResponseException">Thrown when no verdict could be read because the reply arrived corrupted by an active stream's frames; stop streaming and check the device's state.</exception>
    Task TestSystemLogAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the number of entries currently in the SCPI error queue without popping them
    /// (<c>SYSTem:ERRor:COUNt?</c>).
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>The current error-queue depth.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="DeviceDiagnosticsException">Thrown when the device returned an unparseable response.</exception>
    /// <exception cref="DeviceDiagnosticsCorruptedResponseException">Thrown when the reply arrived corrupted by an active stream's frames; stop streaming and query again.</exception>
    Task<int> GetSystemErrorCountAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads streaming performance counters (<c>SYSTem:STReam:STATS?</c>).
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>The parsed streaming statistics.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="DeviceDiagnosticsException">Thrown when the device returned an unparseable response.</exception>
    /// <exception cref="DeviceDiagnosticsCorruptedResponseException">Thrown when the reply arrived corrupted by an active stream's frames; stop streaming and query again.</exception>
    Task<StreamStats> GetStreamStatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads device memory diagnostics (<c>SYSTem:MEMory:FREE?</c>).
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete.</param>
    /// <returns>The parsed memory diagnostics.</returns>
    /// <exception cref="DeviceNotConnectedException">Thrown when the device is not connected.</exception>
    /// <exception cref="DeviceDiagnosticsException">Thrown when the device returned an unparseable response.</exception>
    /// <exception cref="DeviceDiagnosticsCorruptedResponseException">Thrown when the reply arrived corrupted by an active stream's frames; stop streaming and query again.</exception>
    Task<MemoryDiagnostics> GetMemoryDiagnosticsAsync(CancellationToken cancellationToken = default);
}
