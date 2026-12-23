using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using System.Collections.Concurrent;
using System.Text;

namespace Daqifi.Core.Tests.Communication.Consumers;

/// <summary>
/// <see cref="StreamMessageConsumer{T}.HasFinishedEmptyReadStartedAfter"/>, which a connect
/// relies on to know the reader has read everything the board sent (issue #1141). Each read here
/// is held until the test says how it ends, so every step is ordered by the test, not by timing.
/// </summary>
public class StreamMessageConsumerEmptyReadTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(ReadOutcome.Nothing)]
    [InlineData(ReadOutcome.TimedOut)]
    public void AReadThatBeganAfterTheMarkAndFoundNothing_Counts(ReadOutcome outcome)
    {
        using var stream = new ScriptedStream();
        using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());
        consumer.Start();
        stream.WaitForRead(1);

        var mark = consumer.ReadsStarted;
        stream.End(ReadOutcome.Data);
        stream.WaitForRead(2);
        stream.End(outcome);
        stream.WaitForRead(3);

        Assert.True(consumer.HasFinishedEmptyReadStartedAfter(mark));
        stream.Dispose();
        consumer.Stop();
    }

    [Fact]
    public void AReadAlreadyInProgressAtTheMark_DoesNotCount()
    {
        // It could have come back empty before the mark and only been counted after it, which
        // proves nothing about bytes that arrived in between.
        using var stream = new ScriptedStream();
        using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());
        consumer.Start();
        stream.WaitForRead(1);

        var mark = consumer.ReadsStarted;
        stream.End(ReadOutcome.Nothing);
        stream.WaitForRead(2);

        Assert.False(consumer.HasFinishedEmptyReadStartedAfter(mark));
        stream.Dispose();
        consumer.Stop();
    }

    [Fact]
    public void AReadThatBeganAfterTheMarkAndReturnedData_DoesNotCount()
    {
        using var stream = new ScriptedStream();
        using var consumer = new StreamMessageConsumer<string>(stream, new LineBasedMessageParser());
        var received = new BlockingCollection<string>();
        consumer.MessageReceived += (_, e) => received.Add(e.Message.Data);
        consumer.Start();
        stream.WaitForRead(1);

        var mark = consumer.ReadsStarted;
        stream.End(ReadOutcome.Nothing);
        stream.WaitForRead(2);
        stream.End(ReadOutcome.Data);
        stream.WaitForRead(3);

        Assert.True(received.TryTake(out _, Wait), "the data read was never handed on");
        Assert.False(consumer.HasFinishedEmptyReadStartedAfter(mark));
        stream.Dispose();
        consumer.Stop();
    }

    public enum ReadOutcome
    {
        Data,
        Nothing,
        TimedOut,
    }

    /// <summary>
    /// A stream whose every read waits for the test to say how it ends: with a line of data, with
    /// 0 bytes, or with a read timeout.
    /// </summary>
    private sealed class ScriptedStream : Stream
    {
        private readonly BlockingCollection<ReadOutcome> _outcomes = new();
        private readonly CancellationTokenSource _closed = new();
        private int _readsEntered;

        public void WaitForRead(int number)
        {
            var deadline = DateTime.UtcNow + Wait;
            while (Volatile.Read(ref _readsEntered) < number)
            {
                Assert.True(DateTime.UtcNow < deadline, $"read {number} never began");
                Thread.Sleep(1);
            }
        }

        public void End(ReadOutcome outcome) => _outcomes.Add(outcome);

        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref _readsEntered);
            ReadOutcome outcome;
            try
            {
                outcome = _outcomes.Take(_closed.Token);
            }
            catch (OperationCanceledException)
            {
                return 0;
            }

            switch (outcome)
            {
                case ReadOutcome.Data:
                    var line = Encoding.ASCII.GetBytes("line\r\n");
                    Array.Copy(line, 0, buffer, offset, line.Length);
                    return line.Length;
                case ReadOutcome.TimedOut:
                    throw new TimeoutException();
                default:
                    return 0;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _closed.Cancel();
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
