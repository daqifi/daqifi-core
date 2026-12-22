namespace Daqifi.Core.Communication.Transport;

/// <summary>
/// Reads a serial port on macOS and Linux without losing the bytes of a read that timed out.
/// </summary>
/// <remarks>
/// <para>
/// .NET's Unix <c>SerialStream</c> queues each read for its own I/O thread, and a read timeout or a
/// cancellation token only cancels the queued request. The I/O thread can already be past its check
/// of that request. It then takes the bytes out of the driver, finds the request cancelled, and
/// discards them with no error. A process that the OS did not run for longer than the read timeout
/// hits this: the driver's queue filled during the pause, and on wake-up the timeout and the read
/// race. On macOS that lost 1,020 bytes at a time, or 41 frames of 16 channels (issue #1217).
/// </para>
/// <para>
/// So this stream never cancels a read. It keeps one read pending on the port. A caller whose wait
/// ends early leaves that read in place, and the next caller, on any thread, gets its bytes.
/// Every reader of the port must therefore use the same instance.
/// </para>
/// </remarks>
internal sealed class PendingReadStream(Stream inner) : Stream
{
    private readonly Lock _lock = new();

    // The pending read's own buffer: it outlives the call that started it, and so that caller's buffer.
    private readonly byte[] _buffer = new byte[4096];
    private Task<int>? _pending;
    private int _taken;

    /// <summary>The port's own stream.</summary>
    internal Stream Inner => inner;

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        if (count == 0)
        {
            return 0;
        }

        while (true)
        {
            var read = GetPendingRead();
            try
            {
                if (!read.Wait(ReadTimeout))
                {
                    throw new TimeoutException();
                }
            }
            catch (AggregateException)
            {
                // The read failed; Take throws its own exception.
            }

            if (Take(read, buffer.AsSpan(offset, count)) is { } taken)
            {
                return taken;
            }
        }
    }

    /// <inheritdoc />
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        cancellationToken.ThrowIfCancellationRequested();
        if (count == 0)
        {
            return 0;
        }

        while (true)
        {
            var read = GetPendingRead();
            await ((Task)read).WaitAsync(cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!read.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (Take(read, buffer.AsSpan(offset, count)) is { } taken)
            {
                return taken;
            }
        }
    }

    private Task<int> GetPendingRead()
    {
        lock (_lock)
        {
            if (_pending is null)
            {
                _pending = inner.ReadAsync(_buffer, 0, _buffer.Length, CancellationToken.None);
                _taken = 0;

                // Closing the port fails a read that nobody waits for any more. Observe it, or it
                // surfaces later as an unobserved task exception.
                _ = _pending.ContinueWith(
                    static failed => _ = failed.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            return _pending;
        }
    }

    /// <summary>
    /// Moves the bytes of a completed read to a caller; <c>null</c> when another caller took them.
    /// </summary>
    private int? Take(Task<int> read, Span<byte> destination)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(read, _pending))
            {
                return null;
            }

            if (!read.IsCompletedSuccessfully)
            {
                _pending = null;
                return read.GetAwaiter().GetResult(); // Throws the read's own exception.
            }

            var available = _buffer.AsSpan(_taken, read.Result - _taken);
            var count = Math.Min(available.Length, destination.Length);
            available[..count].CopyTo(destination);
            _taken += count;
            if (_taken == read.Result)
            {
                _pending = null;
            }

            return count;
        }
    }

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    /// <inheritdoc />
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);

    /// <inheritdoc />
    public override void Flush() => inner.Flush();

    /// <inheritdoc />
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    /// <inheritdoc />
    public override bool CanRead => inner.CanRead;

    /// <inheritdoc />
    public override bool CanWrite => inner.CanWrite;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanTimeout => inner.CanTimeout;

    /// <inheritdoc />
    public override int ReadTimeout
    {
        get => inner.ReadTimeout;
        set => inner.ReadTimeout = value;
    }

    /// <inheritdoc />
    public override int WriteTimeout
    {
        get => inner.WriteTimeout;
        set => inner.WriteTimeout = value;
    }

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
