using BenchmarkDotNet.Attributes;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Internal;
using Google.Protobuf;

namespace Daqifi.Core.Benchmarks;

/// <summary>
/// The whole receive path of a streaming device: bytes read from the stream going in, samples in
/// the hands of an application coming out, for each way an application can subscribe (issue #1265).
/// </summary>
/// <remarks>
/// <para>
/// Built from the parts a connected device uses, wired the way it wires them: a
/// <see cref="StreamMessageConsumer{T}"/> with a <see cref="DeviceWireParser"/>, its internal
/// <see cref="StreamMessageConsumer{T}.MessageParsed"/> event, a
/// <see cref="ProtobufProtocolHandler"/>, and the decoder of a real streaming device. They are put
/// together here rather than by <c>Connect</c> and <c>InitializeAsync</c>, because initializing
/// means a scripted SCPI conversation with real waits in it.
/// </para>
/// <para>
/// The consumer runs for the whole benchmark, and its stream blocks while it has nothing to hand
/// out. So neither the reader's start and stop nor its 10 ms no-data pause is ever measured. Each
/// invocation includes one hand-off to the reader thread and one back, the same for every case.
/// </para>
/// <para>
/// The time is elapsed time, not CPU time. <see cref="SubscriberKind.StreamSamplesAsync"/> does part
/// of its work on a second thread, so it uses more CPU than its time shows.
/// </para>
/// </remarks>
[MemoryDiagnoser]
public class ReceivePathBenchmarks
{
    /// <summary>
    /// How the application listens for samples.
    /// </summary>
    public enum SubscriberKind
    {
        /// <summary>Nobody listens; the device still decodes every frame.</summary>
        None,

        /// <summary><see cref="IChannel.SampleReceived"/> on every channel.</summary>
        SampleReceived,

        /// <summary><c>StreamFrameDecoded</c> on the device.</summary>
        StreamFrameDecoded,

        /// <summary><c>await foreach</c> over <c>StreamSamplesAsync</c>, default buffer.</summary>
        StreamSamplesAsync,
    }

    /// <summary>
    /// Frames per invocation: as many as fit the default <c>StreamSamplesAsync</c> buffer (4,096
    /// samples), so a slow reader can never make it drop one and change what is measured.
    /// </summary>
    private const int FramesPerBatch = 256;

    private const int SamplesPerBatch = FramesPerBatch * SyntheticFrames.AnalogChannelCount;

    /// <summary>
    /// Bytes handed out per read, a non-multiple of the frame size so that reads end mid-frame.
    /// </summary>
    private const int ChunkSize = 511;

    /// <summary>
    /// 65,536 frames of 65,536 ticks are exactly one turn of the device's 32-bit counter. Replaying
    /// them in a loop is therefore one endless stream (763 Hz), which wraps where a real one does.
    /// </summary>
    private const int FramesPerClockCycle = 65_536;

    private const uint TicksPerFrame = 65_536;

    /// <summary>
    /// Backstop for a lost sample, which would otherwise hang the run. Never reached normally.
    /// </summary>
    private static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(30);

    private readonly AutoResetEvent _framesDone = new(false);
    private readonly AutoResetEvent _samplesDone = new(false);

    private StreamDecodeBenchmarks.BenchmarkStreamingDevice _device = null!;
    private BatchedStream _stream = null!;
    private StreamMessageConsumer<WireMessage> _consumer = null!;
    private Task _sampleReader = Task.CompletedTask;

    private int _frameCount;
    private int _sampleCount;

    /// <summary>
    /// Keeps the values the subscribers read alive, so the JIT cannot drop the reads.
    /// </summary>
    private double _sink;

    [ParamsAllValues]
    public SubscriberKind Subscriber { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _device = new StreamDecodeBenchmarks.BenchmarkStreamingDevice();
        _device.Connect();
        _device.PopulateChannelsFromStatus(StreamDecodeBenchmarks.StatusMessage(digitalPortCount: 0));
        foreach (var channel in _device.Channels)
        {
            ((IChannelEnablementNotifier)channel).SetEnabled(true);
        }

        Subscribe();
        _device.StartStreaming();

        var handler = new ProtobufProtocolHandler(streamMessageHandler: _device.InjectStreamFrame);
        _stream = BuildStream();
        _consumer = new StreamMessageConsumer<WireMessage>(_stream, new DeviceWireParser());
        _consumer.MessageParsed += message =>
        {
            handler.Handle(message.Data.Frame!);
            if (++_frameCount == FramesPerBatch)
            {
                _framesDone.Set();
            }
        };
        _consumer.Start();

        // One batch before anything is measured, to prove that the frames really are decoded even
        // when nobody listens. ReceiveBatch itself checks what the subscriber got.
        ReceiveBatch();
        if (_device.Channels.Any(c => c.ActiveSample?.DeviceTimestamp != Timestamp(FramesPerBatch - 1)))
        {
            throw new InvalidOperationException("The last frame of the first batch was not decoded.");
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stream.Finish();
        _consumer.Dispose();
        _device.Dispose(); // also ends the StreamSamplesAsync loop
        _sampleReader.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Releases one batch of bytes to the reader and waits until the subscriber has every sample.
    /// </summary>
    [Benchmark(OperationsPerInvoke = FramesPerBatch)]
    public void ReceiveBatch()
    {
        _frameCount = 0;
        _sampleCount = 0;
        _stream.ReleaseBatch();

        var complete = _framesDone.WaitOne(BatchTimeout)
            && (Subscriber != SubscriberKind.StreamSamplesAsync || _samplesDone.WaitOne(BatchTimeout));

        var expectedSamples = Subscriber == SubscriberKind.None ? 0 : SamplesPerBatch;
        if (!complete || _sampleCount != expectedSamples || _device.DiscardedStreamFrameCount != 0)
        {
            throw new InvalidOperationException(
                $"{Subscriber}: {_frameCount} of {FramesPerBatch} frames and {_sampleCount} of " +
                $"{expectedSamples} samples arrived; {_device.DiscardedStreamFrameCount} frames discarded.");
        }
    }

    private void Subscribe()
    {
        switch (Subscriber)
        {
            case SubscriberKind.SampleReceived:
                foreach (var channel in _device.Channels)
                {
                    channel.SampleReceived += (_, e) => CountSample(e.Sample);
                }

                break;

            case SubscriberKind.StreamFrameDecoded:
                _device.StreamFrameDecoded += (_, e) =>
                {
                    foreach (var sample in e.Samples)
                    {
                        CountSample(sample.Sample);
                    }
                };
                break;

            case SubscriberKind.StreamSamplesAsync:
                // Runs up to its first wait before it returns, so it is subscribed by then.
                _sampleReader = ReadSamplesAsync();
                break;
        }
    }

    private async Task ReadSamplesAsync()
    {
        await foreach (var sample in _device.StreamSamplesAsync().ConfigureAwait(false))
        {
            CountSample(sample.Sample);
            if (_sampleCount == SamplesPerBatch)
            {
                _samplesDone.Set();
            }
        }
    }

    private void CountSample(IDataSample sample)
    {
        _sink = sample.Value;
        _sampleCount++;
    }

    private static uint Timestamp(int frame) => unchecked((uint)frame * TicksPerFrame + 1);

    private static BatchedStream BuildStream()
    {
        using var buffer = new MemoryStream();
        var batchEnds = new int[FramesPerClockCycle / FramesPerBatch];

        for (var frame = 0; frame < FramesPerClockCycle; frame++)
        {
            var message = new DaqifiOutMessage { MsgTimeStamp = Timestamp(frame) };
            for (var channel = 0; channel < SyntheticFrames.AnalogChannelCount; channel++)
            {
                message.AnalogInData.Add(1_000 + channel);
            }

            message.WriteDelimitedTo(buffer);
            batchEnds[frame / FramesPerBatch] = (int)buffer.Length;
        }

        return new BatchedStream(buffer.ToArray(), batchEnds);
    }

    /// <summary>
    /// Stands in for the serial port: hands out the current batch in chunks, then blocks until the
    /// next one is released. Starts again at the first batch after the last.
    /// </summary>
    private sealed class BatchedStream(byte[] data, int[] batchEnds) : Stream
    {
        private readonly AutoResetEvent _released = new(false);
        private int _nextBatch;
        private int _position;
        private int _end;
        private volatile bool _finished;

        /// <summary>Lets the reader have one more batch. The last one must have been read.</summary>
        public void ReleaseBatch() => _released.Set();

        /// <summary>Unblocks the reader for good; every read from here on returns no data.</summary>
        public void Finish()
        {
            _finished = true;
            _released.Set();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position == _end)
            {
                if (!_finished)
                {
                    _released.WaitOne();
                }

                if (_finished)
                {
                    return 0;
                }

                _position = _nextBatch == 0 ? 0 : _end;
                _end = batchEnds[_nextBatch];
                _nextBatch = (_nextBatch + 1) % batchEnds.Length;
            }

            var length = Math.Min(Math.Min(count, ChunkSize), _end - _position);
            Array.Copy(data, _position, buffer, offset, length);
            _position += length;
            return length;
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

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
