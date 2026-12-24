using System;
using System.Threading;

namespace Daqifi.Core.Device.SdCard;

/// <summary>
/// Options for one SD card file download (<see cref="ISdCardOperations.DownloadSdCardFileAsync(string, System.IO.Stream, IProgress{SdCardTransferProgress}?, SdCardDownloadOptions, CancellationToken)"/>).
/// </summary>
/// <remarks>
/// <para>
/// A download has two time limits. The <b>idle timeout</b> (<see cref="IdleTimeout"/>) is how long
/// the transfer may go without a single byte arriving; its default is 20 s. The <b>overall
/// deadline</b> is 30 minutes, every retry included, and is not configurable. It starts again each
/// time bytes of the file arrive, so a large file can take longer. Either one ends the download with
/// <see cref="SdCardTransferStalledException"/>.
/// </para>
/// <para>
/// Immutable: set what you need in the initializer, or change a copy with a <c>with</c>
/// expression.
/// </para>
/// </remarks>
public sealed record SdCardDownloadOptions
{
    private readonly TimeSpan? _idleTimeout;

    /// <summary>
    /// Gets how long the transfer may go without receiving a byte before it is declared stalled,
    /// or <c>null</c> for Core's default of 20 s.
    /// <see cref="Timeout.InfiniteTimeSpan"/> turns the window off, which leaves only the 30-minute
    /// overall deadline, the caller's cancellation token and a lost connection to end a silent
    /// transfer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The window matters most over WiFi: a socket never reports that the device went quiet, so
    /// without it a silent device holds the download until the overall deadline. Over USB the
    /// serial port's own read timeout notices silence first, so there a window longer than that
    /// changes nothing and a shorter one ends the transfer sooner.
    /// </para>
    /// <para>
    /// When the window expires the download fails with <see cref="SdCardTransferStalledException"/>
    /// whose <see cref="SdCardTransferStalledException.Reason"/> is
    /// <see cref="SdCardTransferStallReason.NoDataReceived"/> and whose
    /// <see cref="SdCardTransferStalledException.Timeout"/> is this value.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when the value is zero, negative (other than <see cref="Timeout.InfiniteTimeSpan"/>),
    /// or longer than <see cref="int.MaxValue"/> milliseconds.
    /// </exception>
    public TimeSpan? IdleTimeout
    {
        get => _idleTimeout;
        init
        {
            if (value is { } window
                && window != Timeout.InfiniteTimeSpan
                && (window <= TimeSpan.Zero || window.TotalMilliseconds > int.MaxValue))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(IdleTimeout),
                    window,
                    "The idle timeout must be positive and at most int.MaxValue milliseconds, or Timeout.InfiniteTimeSpan to turn it off.");
            }

            _idleTimeout = value;
        }
    }
}
