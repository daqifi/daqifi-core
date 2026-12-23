using System.Text;
using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Tests.TestSupport;
using Google.Protobuf;

namespace Daqifi.Core.Tests.Communication.Consumers;

/// <summary>
/// Integration tests demonstrating the full message consumer pipeline:
/// Stream -> StreamMessageConsumer -> ProtobufMessageParser -> MessageReceived event
///
/// These tests verify that StreamMessageConsumer + ProtobufMessageParser fully encapsulates
/// protobuf internals, allowing consumers to interact only through core's abstractions.
/// </summary>
public class StreamMessageConsumerIntegrationTests
{
    /// <summary>Only a test that fails waits this long; a busy machine can need more than 1 s.</summary>
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Demonstrates the complete pipeline: valid protobuf data flows from stream through
    /// parser and arrives as a strongly-typed message via the MessageReceived event.
    /// This proves consumers don't need direct Google.Protobuf references for basic usage.
    /// </summary>
    [Fact]
    public void FullPipeline_ValidProtobufMessage_RaisesMessageReceivedEvent()
    {
        // Arrange - Create a valid protobuf message with device info
        var originalMessage = new DaqifiOutMessage
        {
            MsgTimeStamp = 12345678,
            DeviceStatus = 1,
            DevicePort = 9760,
            TimestampFreq = 80000000
        };

        // Serialize with length-delimited format (as the device sends)
        var protobufData = SerializeWithLengthPrefix(originalMessage);
        using var stream = new MemoryStream(protobufData);
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        IInboundMessage<DaqifiOutMessage>? receivedMessage = null;
        byte[]? receivedRawData = null;
        DateTime receivedTimestamp = default;
        var messageReceived = new ManualResetEventSlim(false);

        consumer.MessageReceived += (sender, args) =>
        {
            receivedMessage = args.Message;
            receivedRawData = args.RawData;
            receivedTimestamp = args.Timestamp;
            messageReceived.Set();
        };

        // Act
        consumer.Start();
        var eventFired = messageReceived.Wait(EventTimeout);
        consumer.Stop();

        // Assert
        Assert.True(eventFired, "MessageReceived event should have fired");
        Assert.NotNull(receivedMessage);
        Assert.IsType<ProtobufMessage>(receivedMessage);

        // Verify the message data is accessible through core abstractions
        var data = receivedMessage.Data;
        Assert.Equal(12345678u, data.MsgTimeStamp);
        Assert.Equal(1u, data.DeviceStatus);
        Assert.Equal(9760u, data.DevicePort);
        Assert.Equal(80000000u, data.TimestampFreq);

        // Verify event args contain useful metadata
        Assert.NotNull(receivedRawData);
        Assert.True(receivedRawData.Length > 0);
        Assert.True(receivedTimestamp > DateTime.MinValue);
    }

    /// <summary>
    /// Demonstrates that malformed protobuf data is handled gracefully without
    /// leaking InvalidProtocolBufferException to consumers.
    /// </summary>
    [Fact]
    public void FullPipeline_MalformedData_HandledGracefullyWithoutException()
    {
        // Arrange - Create intentionally malformed data
        var malformedData = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x01, 0x02, 0x03 };
        using var stream = new MemoryStream(malformedData);
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        var messagesReceived = new List<IInboundMessage<DaqifiOutMessage>>();
        var errorsReceived = new List<Exception>();
        var processingComplete = new ManualResetEventSlim(false);

        consumer.MessageReceived += (sender, args) =>
        {
            messagesReceived.Add(args.Message);
            processingComplete.Set();
        };
        consumer.ErrorOccurred += (sender, args) =>
        {
            errorsReceived.Add(args.Error);
            processingComplete.Set();
        };

        // Act - Should not throw, parser handles malformed data internally
        // We wait briefly for any potential events; timeout is expected since malformed data
        // produces neither valid messages nor stream errors (parser skips bad bytes internally)
        consumer.Start();
        processingComplete.Wait(TimeSpan.FromMilliseconds(200));
        consumer.Stop();

        // Assert - No messages parsed from garbage data, but no crash either
        Assert.Empty(messagesReceived);
        // Note: ErrorOccurred may or may not fire depending on implementation
        // The key is that no InvalidProtocolBufferException propagates to consumer
    }

    /// <summary>
    /// Demonstrates that multiple consecutive messages are all delivered correctly.
    /// </summary>
    [Fact]
    public void FullPipeline_MultipleMessages_AllDeliveredInOrder()
    {
        // Arrange - Create multiple valid protobuf messages
        var messages = new List<DaqifiOutMessage>
        {
            new() { MsgTimeStamp = 1000, DeviceStatus = 1 },
            new() { MsgTimeStamp = 2000, DeviceStatus = 2 },
            new() { MsgTimeStamp = 3000, DeviceStatus = 3 }
        };

        using var stream = new MemoryStream();
        foreach (var msg in messages)
        {
            var data = SerializeWithLengthPrefix(msg);
            stream.Write(data, 0, data.Length);
        }
        stream.Position = 0;

        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        var receivedMessages = new List<DaqifiOutMessage>();
        var allReceived = new CountdownEvent(3);

        consumer.MessageReceived += (sender, args) =>
        {
            lock (receivedMessages)
            {
                receivedMessages.Add(args.Message.Data);
            }
            allReceived.Signal();
        };

        // Act
        consumer.Start();
        var allEventsReceived = allReceived.Wait(TimeSpan.FromSeconds(15));
        consumer.Stop();

        // Assert
        Assert.True(allEventsReceived, "All 3 messages should have been received");
        Assert.Equal(3, receivedMessages.Count);
        Assert.Equal(1000u, receivedMessages[0].MsgTimeStamp);
        Assert.Equal(2000u, receivedMessages[1].MsgTimeStamp);
        Assert.Equal(3000u, receivedMessages[2].MsgTimeStamp);
    }

    /// <summary>
    /// Demonstrates recovery from a single corrupted byte followed by valid data.
    /// The ProtobufMessageParser uses byte-skipping to recover from malformed data.
    /// This test uses a single garbage byte (0x00 = empty message length) which the parser
    /// handles by skipping to the next byte.
    /// </summary>
    [Fact]
    public void FullPipeline_SingleCorruptedByte_ThenValidData_RecoversAndParsesValidMessage()
    {
        // Arrange - Single zero byte (interpreted as empty length) followed by valid message
        var validMessage = new DaqifiOutMessage { MsgTimeStamp = 99999, DeviceStatus = 5 };
        var validData = SerializeWithLengthPrefix(validMessage);

        // Prepend single 0x00 byte - parser sees this as "length 0" message, skips it
        var combinedData = new byte[1 + validData.Length];
        combinedData[0] = 0x00;
        Array.Copy(validData, 0, combinedData, 1, validData.Length);

        using var stream = new MemoryStream(combinedData);
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        DaqifiOutMessage? receivedData = null;
        var messageReceived = new ManualResetEventSlim(false);

        consumer.MessageReceived += (sender, args) =>
        {
            receivedData = args.Message.Data;
            messageReceived.Set();
        };

        // Act
        consumer.Start();
        var eventFired = messageReceived.Wait(EventTimeout);
        consumer.Stop();

        // Assert - Should recover and parse the valid message after skipping the zero byte
        Assert.True(eventFired, "Should have recovered and parsed valid message");
        Assert.NotNull(receivedData);
        Assert.Equal(99999u, receivedData.MsgTimeStamp);
        Assert.Equal(5u, receivedData.DeviceStatus);
    }

    /// <summary>
    /// Demonstrates that ErrorOccurred event provides sufficient context for logging,
    /// including the exception, raw data, and timestamp.
    /// </summary>
    [Fact]
    public void FullPipeline_StreamError_ErrorEventProvidesLoggingContext()
    {
        // Arrange - Create a stream that throws on read
        var errorStream = new ErrorThrowingStream();
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(errorStream, parser);

        MessageConsumerErrorEventArgs? errorArgs = null;
        var errorReceived = new ManualResetEventSlim(false);

        consumer.ErrorOccurred += (sender, args) =>
        {
            errorArgs = args;
            errorReceived.Set();
        };

        // Act
        consumer.Start();
        var eventFired = errorReceived.Wait(EventTimeout);
        consumer.Stop();

        // Assert
        Assert.True(eventFired, "ErrorOccurred event should have fired");
        Assert.NotNull(errorArgs);
        Assert.NotNull(errorArgs.Error);
        Assert.IsType<IOException>(errorArgs.Error);
        Assert.True(errorArgs.Timestamp > DateTime.MinValue);
        // RawData may be null for stream read errors (no data was read)
    }

    /// <summary>
    /// Demonstrates that ClearBuffer() is accessible via the IMessageConsumer interface
    /// and clears the internal message buffer. This is essential for reconnection scenarios
    /// where residual partial data from a previous session needs to be discarded.
    /// </summary>
    /// <remarks>
    /// While the consumer thread is running, ClearBuffer() marshals the clear onto that thread
    /// (issue #332) rather than mutating the buffer from the caller — so the clear takes effect on
    /// the next consumer-loop iteration rather than synchronously on return. The test polls for it.
    /// </remarks>
    [Fact]
    public void ClearBuffer_CalledViaInterface_ClearsInternalBuffer()
    {
        // Arrange - Create a stream with partial/incomplete message data
        // This simulates residual data from a disconnected session
        var partialData = new byte[] { 0x05, 0x08, 0x01 }; // Incomplete protobuf (length prefix says 5 bytes, only 2 provided)
        using var stream = new MemoryStream(partialData);
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        // Start the consumer to let it read the partial data into internal buffer
        consumer.Start();

        // Wait for the bytes to be in the consumer's buffer, not merely read off the stream: the
        // read advances Position before the append, so a Position check can pass while the buffer
        // is still empty, and the zero-count check below would then pass without a clear.
        WaitUntil.That(
            () => consumer.QueuedMessageCount == partialData.Length,
            () => $"the consumer never buffered the leftover bytes ({consumer.QueuedMessageCount} of {partialData.Length})");

        // Act - Call ClearBuffer via interface (as desktop would do during reconnection)
        IMessageConsumer<DaqifiOutMessage> interfaceRef = consumer;
        interfaceRef.ClearBuffer();

        // Assert - Internal buffer should be cleared once the consumer thread honors the request.
        WaitUntil.That(
            () => consumer.QueuedMessageCount == 0,
            "ClearBuffer() should drain the internal buffer within the timeout.",
            TimeSpan.FromSeconds(15));

        // Additional verification: consumer should still be functional after clear
        Assert.True(consumer.IsRunning);

        consumer.Stop();
    }

    /// <summary>
    /// Exercises the reconnection race directly (issue #332): hammer ClearBuffer() from the caller
    /// thread while the consumer thread is actively reading and parsing a continuous stream. Before
    /// the fix this concurrently mutated the underlying <see cref="System.Collections.Generic.List{T}"/>
    /// and issued a second overlapping Stream.Read; now the clear is marshaled onto the consumer
    /// thread, so no concurrency exception should ever surface and the consumer should keep running.
    /// </summary>
    [Fact]
    public void ClearBuffer_DuringActiveConsumption_IsThreadSafe()
    {
        // Arrange - a stream that never ends, so the consumer thread is continuously reading. A
        // benign parser keeps a running remainder buffered (returns no messages, consumes only part
        // of the data) so the internal List<byte> is genuinely being appended to and drained while
        // we hammer it — without protobuf parse errors confounding the concurrency assertion.
        using var stream = new ContinuousDataStream();
        var parser = new PartialConsumingParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        var errors = new List<Exception>();
        consumer.ErrorOccurred += (_, e) =>
        {
            lock (errors) { errors.Add(e.Error); }
        };

        consumer.Start();

        // Act - hammer ClearBuffer AND QueuedMessageCount from this thread (both touch the shared
        // buffer state) while the consumer thread appends/drains it.
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
        var clearCalls = 0;
        while (DateTime.UtcNow < deadline)
        {
            consumer.ClearBuffer();
            _ = consumer.QueuedMessageCount;
            clearCalls++;
        }

        // Let the consumer honor the last ClearBuffer, then stop. The pending-clear check runs at
        // the top of each iteration, before its read; the read after next is the first one whose
        // iteration provably began after the last request, so its check cannot have missed it.
        var readsAfterHammer = stream.ReadCount;
        WaitUntil.That(
            () => stream.ReadCount > readsAfterHammer + 1,
            "the consumer never ran another iteration after the last clear");
        var stoppedCleanly = consumer.StopSafely(15_000);

        // Assert - no concurrency exceptions (List corruption, torn reads) were ever reported.
        lock (errors)
        {
            Assert.True(errors.Count == 0,
                $"Consumer reported {errors.Count} error(s) during concurrent ClearBuffer; first: {(errors.Count > 0 ? errors[0].ToString() : "none")}");
        }
        Assert.True(clearCalls > 0);
        Assert.True(stoppedCleanly);
    }

    /// <summary>
    /// When the stop path's time-bounded Join can't reap a stuck reader (issue #332 follow-up):
    /// StopSafely reports the timeout, and a subsequent Start() must refuse to spawn a second
    /// reader over the still-alive one rather than reintroduce overlapping Stream.Read loops.
    /// </summary>
    [Fact]
    public void StopSafely_StuckReader_TimesOut_AndStartRefusesSecondReader()
    {
        using var stream = new BlockingReadStream();
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        consumer.Start();
        WaitUntil.That(
            () => stream.IsBlockedInRead,
            "reader should have entered a blocking Read",
            TimeSpan.FromSeconds(15));

        // The reader is stuck in Read, so a bounded stop can't join it.
        Assert.False(consumer.StopSafely(100));

        // A second Start must not create a concurrent reader against the same stream. The refusal
        // is typed (issue #383) so a caller that owns the consumer can recover by discarding this
        // instance, while still deriving from InvalidOperationException for existing catch sites.
        var ex = Assert.Throws<ConsumerThreadNotExitedException>(() => consumer.Start());
        Assert.IsAssignableFrom<InvalidOperationException>(ex);
        Assert.Contains("not yet exited", ex.Message);

        // Cleanup: release the reader so the background thread can exit.
        stream.Release();
    }

    /// <summary>
    /// A read-only stream that always returns bytes, so the consumer thread stays in a tight
    /// read/parse loop for the duration of the concurrency test.
    /// </summary>
    private sealed class ContinuousDataStream : Stream
    {
        private byte _next;
        private int _readCount;

        public int ReadCount => Volatile.Read(ref _readCount);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref _readCount);

            // Return a modest chunk each call so the buffer both grows and gets parsed/drained.
            var n = Math.Min(count, 64);
            for (var i = 0; i < n; i++)
            {
                buffer[offset + i] = _next++;
            }
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A read-only stream whose <see cref="Read"/> blocks until <see cref="Release"/> is called,
    /// used to simulate a consumer thread stuck in a blocking read that a bounded Join can't reap.
    /// </summary>
    private sealed class BlockingReadStream : Stream
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private volatile bool _isBlockedInRead;

        // volatile-backed so the polling test thread is guaranteed to observe the consumer
        // thread's write (a plain auto-property has no happens-before guarantee here).
        public bool IsBlockedInRead => _isBlockedInRead;

        public void Release() => _gate.Set();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _isBlockedInRead = true;
            _gate.Wait();
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _gate.Set();
            _gate.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// A parser that never throws: it consumes all but a small trailing remainder each pass and
    /// yields no messages, so the consumer keeps a non-empty buffer to append/drain under load.
    /// </summary>
    private sealed class PartialConsumingParser : IMessageParser<DaqifiOutMessage>
    {
        public IEnumerable<IInboundMessage<DaqifiOutMessage>> ParseMessages(byte[] data, out int consumedBytes)
        {
            // Leave a few bytes "pending" so the buffer never fully empties between reads.
            consumedBytes = data.Length > 4 ? data.Length - 4 : 0;
            return Array.Empty<IInboundMessage<DaqifiOutMessage>>();
        }
    }

    /// <summary>
    /// Demonstrates that ClearBuffer() can be called safely when consumer is not running.
    /// </summary>
    [Fact]
    public void ClearBuffer_WhenNotRunning_DoesNotThrow()
    {
        // Arrange
        using var stream = new MemoryStream();
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        // Act & Assert - Should not throw when called on non-running consumer
        IMessageConsumer<DaqifiOutMessage> interfaceRef = consumer;
        var exception = Record.Exception(() => interfaceRef.ClearBuffer());

        Assert.Null(exception);
        Assert.Equal(0, consumer.QueuedMessageCount);
    }

    /// <summary>
    /// <see cref="StreamMessageConsumer{T}.MessageReceived"/> is raised on the consumer thread, so a
    /// subscriber can legally call back into <see cref="StreamMessageConsumer{T}.ClearBuffer"/>. That
    /// must never block the consumer thread (issue #332 round 2: the not-running path must not
    /// <c>Join</c> the current thread on itself).
    /// </summary>
    [Fact]
    public void ClearBuffer_CalledFromMessageReceivedCallback_DoesNotBlockConsumerThread()
    {
        var oneMessage = SerializeWithLengthPrefix(new DaqifiOutMessage { MsgTimeStamp = 42 });
        using var stream = new MemoryStream(oneMessage);
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        var handlerReturned = new ManualResetEventSlim(false);
        Exception? handlerError = null;
        consumer.MessageReceived += (_, _) =>
        {
            try { consumer.ClearBuffer(); }
            catch (Exception ex) { handlerError = ex; }
            finally { handlerReturned.Set(); }
        };

        consumer.Start();

        Assert.True(handlerReturned.Wait(TimeSpan.FromSeconds(15)),
            "ClearBuffer() invoked from the consumer-thread callback must return promptly, not self-join.");
        Assert.Null(handlerError);

        consumer.Stop();
    }

    /// <summary>
    /// Demonstrates that StopSafely() returns true for clean shutdown and false on timeout.
    /// </summary>
    [Fact]
    public void StopSafely_CleanShutdown_ReturnsTrue()
    {
        // Arrange
        using var stream = new MemoryStream();
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);
        consumer.Start();

        // Act
        var result = consumer.StopSafely(timeoutMs: 15_000);

        // Assert
        Assert.True(result, "StopSafely should return true for clean shutdown");
        Assert.False(consumer.IsRunning);
    }

    /// <summary>
    /// Demonstrates that the consumer properly implements IDisposable.
    /// </summary>
    [Fact]
    public void Dispose_StopsConsumerAndCleansUp()
    {
        // Arrange
        using var stream = new MemoryStream();
        var parser = new ProtobufMessageParser();
        var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);
        consumer.Start();
        Assert.True(consumer.IsRunning);

        // Act
        consumer.Dispose();

        // Assert
        Assert.False(consumer.IsRunning);
        Assert.Throws<ObjectDisposedException>(() => consumer.Start());
        Assert.Throws<ObjectDisposedException>(() => consumer.ClearBuffer());
    }

    /// <summary>
    /// Closes #268 at the pipeline level: an echo-on device wraps its SYSInfoPB?
    /// reply in the echoed ASCII command text and a trailing "DAQIFI>" prompt. The
    /// full consumer + parser pipeline must skip that non-protobuf noise and still
    /// deliver the embedded status message — this is what lets serial discovery stay
    /// GetDeviceInfo-only without toggling device echo.
    /// </summary>
    [Fact]
    public void FullPipeline_EchoWrappedStatusReply_StillDeliversStatusMessage()
    {
        // Arrange - status reply framed exactly as an echo-on device emits it.
        var status = new DaqifiOutMessage
        {
            DevicePn = "Nq1",
            DeviceSn = 4242,
            DeviceFwRev = "3.5.0",
            AnalogInPortNum = 16,
            DigitalPortNum = 16,
        };

        var wireData = Encoding.ASCII.GetBytes("SYSTem:SYSInfoPB?\r\n")
            .Concat(SerializeWithLengthPrefix(status))
            .Concat(Encoding.ASCII.GetBytes("\r\nDAQIFI>"))
            .ToArray();

        using var stream = new MemoryStream(wireData);
        var parser = new ProtobufMessageParser();
        using var consumer = new StreamMessageConsumer<DaqifiOutMessage>(stream, parser);

        DaqifiOutMessage? received = null;
        var messageReceived = new ManualResetEventSlim(false);
        consumer.MessageReceived += (sender, args) =>
        {
            if (ProtobufProtocolHandler.DetectMessageType(args.Message.Data) == ProtobufMessageType.Status)
            {
                received = args.Message.Data;
                messageReceived.Set();
            }
        };

        // Act
        consumer.Start();
        var eventFired = messageReceived.Wait(EventTimeout);
        consumer.Stop();

        // Assert - the device is identified despite the echo/prompt wrapper.
        Assert.True(eventFired, "Status message should be delivered despite echo/prompt wrapper");
        Assert.NotNull(received);
        Assert.Equal("Nq1", received!.DevicePn);
        Assert.Equal(4242u, received.DeviceSn);
    }

    /// <summary>
    /// Helper method to serialize a protobuf message with length-delimited format.
    /// This is how the DAQiFi device sends data over the wire.
    /// </summary>
    private static byte[] SerializeWithLengthPrefix(DaqifiOutMessage message)
    {
        using var stream = new MemoryStream();
        message.WriteDelimitedTo(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Test helper stream that throws IOException on read.
    /// </summary>
    private class ErrorThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new IOException("Simulated stream read error");
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
