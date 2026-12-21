using System.Runtime.InteropServices;
using Daqifi.Core.Communication.Transport;

namespace Daqifi.Core.Tests.Communication.Transport;

/// <summary>
/// A read timeout or a cancellation must not lose the bytes that arrive for that read. .NET's Unix
/// serial stream discards them, which cost 41 frames of a 16-channel stream at a time (issue #1217).
/// </summary>
public class PendingReadStreamTests
{
    [Fact]
    public void Read_AfterATimeout_ReturnsTheBytesOfTheReadThatTimedOut()
    {
        var port = new ScriptedPort();
        using var stream = new PendingReadStream(port) { ReadTimeout = 20 };
        var buffer = new byte[16];

        Assert.Throws<TimeoutException>(() => stream.Read(buffer, 0, buffer.Length));
        Assert.Throws<TimeoutException>(() => stream.Read(buffer, 0, buffer.Length));
        port.Deliver(1, 2, 3);

        Assert.Equal(3, stream.Read(buffer, 0, buffer.Length));
        Assert.Equal([1, 2, 3], buffer[..3]);
        Assert.Equal(1, port.ReadsStarted);
        Assert.False(port.ReadWasCancellable);
    }

    [Fact]
    public async Task ReadAsync_AfterACancellation_LeavesTheBytesForTheNextReader()
    {
        var port = new ScriptedPort();
        using var stream = new PendingReadStream(port) { ReadTimeout = 5000 };
        var buffer = new byte[16];
        using var cancellation = new CancellationTokenSource();

        var cancelled = stream.ReadAsync(buffer, 0, buffer.Length, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        port.Deliver(4, 5);

        Assert.Equal(2, stream.Read(buffer, 0, buffer.Length));
        Assert.Equal([4, 5], buffer[..2]);
    }

    [Fact]
    public async Task ReadAsync_IntoASmallBuffer_ReturnsTheRestOnTheNextRead()
    {
        var port = new ScriptedPort();
        using var stream = new PendingReadStream(port) { ReadTimeout = 5000 };
        var buffer = new byte[2];

        var first = stream.ReadAsync(buffer, 0, 2, CancellationToken.None);
        port.Deliver(1, 2, 3);

        Assert.Equal(2, await first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal([1, 2], buffer);
        Assert.Equal(1, stream.Read(buffer, 0, 2));
        Assert.Equal(3, buffer[0]);
        Assert.Equal(1, port.ReadsStarted);
    }

    [Fact]
    public void Read_WhenThePortFails_ThrowsThePortsOwnException_AndTheNextReadStartsAgain()
    {
        var port = new ScriptedPort();
        using var stream = new PendingReadStream(port) { ReadTimeout = 20 };
        var buffer = new byte[16];

        Assert.Throws<TimeoutException>(() => stream.Read(buffer, 0, buffer.Length));
        port.Fail(new IOException("unplugged"));

        Assert.Equal("unplugged", Assert.Throws<IOException>(() => stream.Read(buffer, 0, buffer.Length)).Message);
        Assert.Throws<TimeoutException>(() => stream.Read(buffer, 0, buffer.Length));
        Assert.Equal(2, port.ReadsStarted);
    }

    [Fact]
    public async Task Transport_OnUnix_GivesEveryReaderOfAPortTheSameStream()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var terminal = posix_openpt(2 /* O_RDWR */);
        Assert.True(terminal >= 0 && grantpt(terminal) == 0 && unlockpt(terminal) == 0);
        try
        {
            using var transport = new SerialStreamTransport(
                Marshal.PtrToStringAnsi(ptsname(terminal))!,
                new SerialTransportOptions { EnableDtr = false, LivenessCheckInterval = TimeSpan.Zero });
            await transport.ConnectAsync();

            var stream = Assert.IsType<PendingReadStream>(transport.Stream);

            Assert.Same(stream, transport.Stream);
            Assert.NotNull(((IStreamSessionSource)transport).GetReaderSession(stream));

            var buffer = new byte[16];
            Assert.Throws<TimeoutException>(() => stream.Read(buffer, 0, buffer.Length));
            Assert.Equal(3, (int)write(terminal, [7, 8, 9], 3));
            Assert.Equal(3, await stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal([7, 8, 9], buffer[..3]);

            // The next connection has its own port, and so its own stream.
            await transport.DisconnectAsync();
            await transport.ConnectAsync();
            var next = Assert.IsType<PendingReadStream>(transport.Stream);
            Assert.NotSame(stream, next);

            // A getter that got the old port before the reconnect, and finishes only now, must not
            // replace the new connection's stream and strand the bytes that stream holds.
            Assert.Equal(3, (int)write(terminal, [4, 5, 6], 3));
            Assert.Equal(1, await next.ReadAsync(buffer, 0, 1, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Same(stream, SerialStreamTransport.GetReadStream(stream.Inner));
            Assert.Same(next, transport.Stream);
            Assert.Equal(2, await transport.Stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal([5, 6], buffer[..2]);
        }
        finally
        {
            _ = close(terminal);
        }
    }

    [DllImport("libc")]
    private static extern int posix_openpt(int flags);

    [DllImport("libc")]
    private static extern int grantpt(int terminal);

    [DllImport("libc")]
    private static extern int unlockpt(int terminal);

    [DllImport("libc")]
    private static extern IntPtr ptsname(int terminal);

    [DllImport("libc")]
    private static extern nint write(int terminal, byte[] bytes, nint count);

    [DllImport("libc")]
    private static extern int close(int terminal);

    /// <summary>A port whose reads end only when the test says so.</summary>
    private sealed class ScriptedPort : MemoryStream
    {
        private TaskCompletionSource<int>? _read;
        private byte[] _target = [];

        public int ReadsStarted { get; private set; }

        public bool ReadWasCancellable { get; private set; }

        public override bool CanTimeout => true;

        public override int ReadTimeout { get; set; }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ReadsStarted++;
            ReadWasCancellable |= cancellationToken.CanBeCanceled;
            _target = buffer;
            _read = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _read.Task;
        }

        public void Deliver(params byte[] bytes)
        {
            bytes.CopyTo(_target, 0);
            _read!.SetResult(bytes.Length);
        }

        public void Fail(Exception error) => _read!.SetException(error);
    }
}
