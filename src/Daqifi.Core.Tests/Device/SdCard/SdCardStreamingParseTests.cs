using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Pins the lazy-read contract the three SD card parsers promise: a session hands back samples
/// as the file is read, rather than decoding the whole file before the first one appears.
/// </summary>
public class SdCardStreamingParseTests
{
    /// <summary>
    /// A file big enough that reading all of it is obvious in the byte counter, while still
    /// building fast enough for a unit test.
    /// </summary>
    private const int LargeFileMessageCount = 20_000;

    #region Protobuf

    [Fact]
    public async Task ParseAsync_LargeBinFile_FirstSampleDoesNotReadWholeFile()
    {
        var builder = new SdCardTestFileBuilder();
        builder.AddMessage(SdCardTestFileBuilder.CreateStatusMessage());
        for (var i = 0; i < LargeFileMessageCount; i++)
        {
            builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: (uint)((i + 1) * 1000),
                analogFloatValues: new[] { (float)i, i + 0.5f, i + 1.5f, i + 2.5f }));
        }

        using var inner = builder.Build();
        await using var counting = new CountingStream(inner);
        var options = new SdCardParseOptions { BufferSize = 4096 };

        var session = await new SdCardFileParser().ParseAsync(counting, "big.bin", options);

        var enumerator = session.Samples.GetAsyncEnumerator();
        await using (enumerator.ConfigureAwait(false))
        {
            Assert.True(await enumerator.MoveNextAsync());
        }

        // The configuration look-ahead plus one read buffer — nowhere near the whole file.
        Assert.True(
            counting.BytesRead < counting.Length / 4,
            $"Read {counting.BytesRead} of {counting.Length} bytes to produce one sample.");
    }

    [Fact]
    public async Task ParseAsync_LargeBinFile_StreamsEverySampleWithoutHoldingTheFile()
    {
        var builder = new SdCardTestFileBuilder();
        builder.AddMessage(SdCardTestFileBuilder.CreateStatusMessage());
        for (var i = 0; i < LargeFileMessageCount; i++)
        {
            builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: (uint)((i + 1) * 1000),
                analogFloatValues: new[] { (float)i }));
        }

        using var stream = builder.Build();
        var session = await new SdCardFileParser().ParseAsync(stream, "big.bin");

        var count = 0;
        var lastValue = double.NaN;
        await foreach (var sample in session.Samples)
        {
            count++;
            lastValue = sample.AnalogValues[0];
        }

        Assert.Equal(LargeFileMessageCount, count);
        Assert.Equal(LargeFileMessageCount - 1, lastValue);
    }

    [Fact]
    public async Task ParseAsync_BinSamples_CanBeEnumeratedMoreThanOnce()
    {
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 1000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(2000, analogFloatValues: new[] { 2.0f }));

        using var stream = builder.Build();
        var session = await new SdCardFileParser().ParseAsync(stream, "twice.bin");

        var first = await ToListAsync(session.Samples);
        var second = await ToListAsync(session.Samples);

        Assert.Equal(2, first.Count);
        Assert.Equal(
            first.Select(s => (s.Timestamp, s.AnalogValues[0])),
            second.Select(s => (s.Timestamp, s.AnalogValues[0])));
    }

    [Fact]
    public async Task ParseAsync_ForwardOnlyStream_StillParses()
    {
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 1000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(2000, analogFloatValues: new[] { 2.0f }));

        using var inner = builder.Build();
        await using var forwardOnly = new ForwardOnlyStream(inner);

        var session = await new SdCardFileParser().ParseAsync(forwardOnly, "forward.bin");
        var samples = await ToListAsync(session.Samples);

        Assert.Equal(2, samples.Count);
        Assert.Equal(1000u, session.DeviceConfig!.TimestampFrequencyHz);
    }

    /// <summary>
    /// Issue #1274. A tick can be split into an analog and a digital message, which the parser
    /// merges. A forward-only stream is decoded once and its messages are read again on every
    /// enumeration, so merging must leave them as they were.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ParseAsync_SplitTicks_ReadTheSameOnEveryEnumeration(bool isForwardOnly, bool analogFirst)
    {
        var status = SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 1000);
        status.AnalogInPortEnabled = Google.Protobuf.ByteString.CopyFrom(0b1010_0001); // AI0, AI5, AI7
        var builder = new SdCardTestFileBuilder().AddMessage(status);
        for (var tick = 1; tick <= 3; tick++)
        {
            var analog = SdCardTestFileBuilder.CreateStreamMessage(
                (uint)tick * 1000, analogIntValues: [tick, tick * 10], analogTimestamps: [7, 8]);
            analog.AnalogInDataMask = 0b110; // AI5 and AI7
            var digital = SdCardTestFileBuilder.CreateStreamMessage((uint)tick * 1000, digitalData: [(byte)tick]);
            builder.AddMessage(analogFirst ? analog : digital).AddMessage(analogFirst ? digital : analog);
        }

        using var inner = builder.Build();
        await using var forwardOnly = new ForwardOnlyStream(inner);

        var session = await new SdCardFileParser().ParseAsync(isForwardOnly ? forwardOnly : inner, "log.bin");

        for (var pass = 0; pass < 3; pass++)
        {
            var samples = await ToListAsync(session.Samples);

            Assert.Equal([1u, 2u, 3u], samples.Select(s => s.DigitalData));
            for (var i = 0; i < samples.Count; i++)
            {
                Assert.True(samples[i].HasDigitalData);
                Assert.Equal([i + 1.0, (i + 1) * 10.0], samples[i].AnalogValues);
                Assert.Equal([5, 7], samples[i].AnalogChannelNumbers);
                Assert.Equal([7u, 8u], samples[i].AnalogTimestamps);
            }
        }
    }

    [Fact]
    public async Task ParseAsync_ConfigurationScanLimit_BoundsHowFarTheConfigScanReads()
    {
        // The serial number only shows up well past the look-ahead window.
        var builder = new SdCardTestFileBuilder();
        for (var i = 0; i < 40; i++)
        {
            builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: (uint)((i + 1) * 1000),
                analogFloatValues: new[] { (float)i }));
        }

        var late = SdCardTestFileBuilder.CreateStreamMessage(41_000, analogFloatValues: new[] { 41f });
        late.DeviceSn = 4242;
        builder.AddMessage(late);

        using var bounded = builder.Build();
        var boundedSession = await new SdCardFileParser().ParseAsync(
            bounded, "late.bin", new SdCardParseOptions { ConfigurationScanMessageLimit = 10 });

        using var unbounded = builder.Build();
        var unboundedSession = await new SdCardFileParser().ParseAsync(
            unbounded, "late.bin", new SdCardParseOptions { ConfigurationScanMessageLimit = 0 });

        Assert.Null(boundedSession.DeviceConfig?.DeviceSerialNumber);
        Assert.Equal("4242", unboundedSession.DeviceConfig?.DeviceSerialNumber);

        // Bounding the config scan must not cost samples.
        Assert.Equal(41, (await ToListAsync(boundedSession.Samples)).Count);
    }

    [Fact]
    public async Task ParseAsync_StatusMessageStatesTheClock_ConfigScanStopsAtIt()
    {
        // Issue #697. When the log opens with a status message that states the timestamp clock,
        // that message settles the configuration on its own — the embedded-field scan over the
        // following messages is skipped, and whatever it would have found is discarded unread.
        // The scan used to read ConfigurationScanMessageLimit messages (512 by default) anyway,
        // so opening such a log decoded 512 messages and threw 511 of them away before the
        // caller saw a single sample.
        //
        // A small read buffer turns that into a byte count: stopping at the status message is
        // one buffer, while grinding through the whole look-ahead window is dozens.
        var builder = new SdCardTestFileBuilder();
        builder.AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 1000));
        for (var i = 0; i < 2_000; i++)
        {
            builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: (uint)((i + 1) * 1000),
                analogFloatValues: new[] { (float)i }));
        }

        using var inner = builder.Build();
        await using var counting = new CountingStream(inner);

        const int bufferSize = 256;
        var session = await new SdCardFileParser().ParseAsync(
            counting, "status_first.bin", new SdCardParseOptions { BufferSize = bufferSize });

        var enumerator = session.Samples.GetAsyncEnumerator();
        await using (enumerator.ConfigureAwait(false))
        {
            Assert.True(await enumerator.MoveNextAsync());
        }

        // The config pass stops at the status message and the sample pass stops at the first
        // sample: one read buffer each, with room to spare for a straddling frame.
        Assert.True(
            counting.BytesRead <= bufferSize * 4,
            $"Read {counting.BytesRead} bytes to produce one sample; the configuration scan " +
            "should have stopped at the leading status message.");

        // ...and stopping early cost nothing: the configuration is the one the file states.
        Assert.Equal(1000u, session.DeviceConfig!.TimestampFrequencyHz);
        Assert.Equal(8, session.DeviceConfig.AnalogPortCount);
        Assert.Equal("12345", session.DeviceConfig.DeviceSerialNumber);
    }

    [Fact]
    public async Task ParseAsync_StatusMessageWithoutTheClock_ConfigScanKeepsReading()
    {
        // The other side of the early exit above: a status message that does NOT state the
        // clock settles nothing, so the scan must go on reading until it finds one. Pinning
        // this keeps the #697 optimization from being widened into "stop at the first message",
        // which would silently drop the timestamp frequency for this firmware shape.
        var statusMessage = new DaqifiOutMessage { AnalogInPortNum = 4, DigitalPortNum = 2 };

        var builder = new SdCardTestFileBuilder().AddMessage(statusMessage);
        for (var i = 0; i < 300; i++)
        {
            builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: (uint)((i + 1) * 1000),
                analogFloatValues: new[] { (float)i }));
        }

        // The clock only turns up well past the first message.
        var late = SdCardTestFileBuilder.CreateStreamMessage(301_000, analogFloatValues: new[] { 301f });
        late.TimestampFreq = 1000;
        builder.AddMessage(late);

        using var stream = builder.Build();
        var session = await new SdCardFileParser().ParseAsync(stream, "late_clock.bin");

        Assert.Equal(1000u, session.DeviceConfig!.TimestampFrequencyHz);
        Assert.Equal(4, session.DeviceConfig.AnalogPortCount);
        Assert.Equal(2, session.DeviceConfig.DigitalPortCount);
    }

    [Fact]
    public async Task ParseFileAsync_Bin_SamplesReadableAfterTheCallReturns()
    {
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 1000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(2000, analogFloatValues: new[] { 2.0f }));

        using var temp = new TempFile(".bin");
        await File.WriteAllBytesAsync(temp.Path, builder.Build().ToArray());

        var session = await new SdCardFileParser().ParseFileAsync(temp.Path);
        var samples = await ToListAsync(session.Samples);

        Assert.Equal(2, samples.Count);
    }

    #endregion

    #region CSV

    [Fact]
    public async Task ParseAsync_LargeCsvFile_FirstSampleDoesNotReadWholeFile()
    {
        var rows = Enumerable.Range(0, LargeFileMessageCount)
            .Select(i => ((uint)(i * 100), new[] { (double)i, i + 1.0, i + 2.0, i + 3.0 }))
            .ToArray();

        using var inner = SdCardTestCsvFileBuilder.BuildCsvFileSharedTimestamp("Nq1", "SN1", 1000u, rows);
        await using var counting = new CountingStream(inner);

        var session = await new SdCardCsvFileParser().ParseAsync(counting, "big.csv");

        var enumerator = session.Samples.GetAsyncEnumerator();
        await using (enumerator.ConfigureAwait(false))
        {
            Assert.True(await enumerator.MoveNextAsync());
        }

        Assert.True(
            counting.BytesRead < counting.Length / 4,
            $"Read {counting.BytesRead} of {counting.Length} bytes to produce one sample.");
    }

    [Fact]
    public async Task ParseAsync_CsvSamples_CanBeEnumeratedMoreThanOnce()
    {
        using var stream = SdCardTestCsvFileBuilder.BuildCsvFileSharedTimestamp(
            "Nq1", "SN1", 1000u,
            new[] { (0u, new[] { 1.0 }), (100u, new[] { 2.0 }) });

        var session = await new SdCardCsvFileParser().ParseAsync(stream, "twice.csv");

        var first = await ToListAsync(session.Samples);
        var second = await ToListAsync(session.Samples);

        Assert.Equal(2, first.Count);
        Assert.Equal(
            first.Select(s => (s.Timestamp, s.AnalogValues[0])),
            second.Select(s => (s.Timestamp, s.AnalogValues[0])));
    }

    [Fact]
    public async Task ParseAsync_CsvForwardOnlyStream_StillParses()
    {
        using var inner = SdCardTestCsvFileBuilder.BuildCsvFileSharedTimestamp(
            "Nq1", "SN1", 1000u,
            new[] { (0u, new[] { 1.0 }), (100u, new[] { 2.0 }) });
        await using var forwardOnly = new ForwardOnlyStream(inner);

        var session = await new SdCardCsvFileParser().ParseAsync(forwardOnly, "forward.csv");
        var samples = await ToListAsync(session.Samples);

        Assert.Equal(2, samples.Count);
        Assert.Equal("SN1", session.DeviceConfig!.DeviceSerialNumber);
    }

    [Fact]
    public async Task ParseFileAsync_Csv_SamplesReadableAfterTheCallReturns()
    {
        using var built = SdCardTestCsvFileBuilder.BuildCsvFileSharedTimestamp(
            "Nq1", "SN1", 1000u,
            new[] { (0u, new[] { 1.0 }), (100u, new[] { 2.0 }) });

        using var temp = new TempFile(".csv");
        await File.WriteAllBytesAsync(temp.Path, built.ToArray());

        var session = await new SdCardCsvFileParser().ParseFileAsync(temp.Path);
        var samples = await ToListAsync(session.Samples);

        Assert.Equal(2, samples.Count);
    }

    #endregion

    #region JSON

    [Fact]
    public async Task ParseAsync_LargeJsonFile_FirstSampleDoesNotReadWholeFile()
    {
        var lines = Enumerable.Range(0, LargeFileMessageCount)
            .Select(i => ((uint)i, new[] { (double)i, i + 1.0, i + 2.0, i + 3.0 }, "01"))
            .ToArray();

        using var inner = SdCardTestJsonFileBuilder.BuildJsonFile(lines);
        await using var counting = new CountingStream(inner);

        var session = await new SdCardJsonFileParser().ParseAsync(
            counting, "big.json", new SdCardParseOptions { FallbackTimestampFrequencyHz = 1000 });

        var enumerator = session.Samples.GetAsyncEnumerator();
        await using (enumerator.ConfigureAwait(false))
        {
            Assert.True(await enumerator.MoveNextAsync());
        }

        Assert.True(
            counting.BytesRead < counting.Length / 4,
            $"Read {counting.BytesRead} of {counting.Length} bytes to produce one sample.");
    }

    [Fact]
    public async Task ParseAsync_JsonSamples_CanBeEnumeratedMoreThanOnce()
    {
        using var stream = SdCardTestJsonFileBuilder.BuildJsonFile(
            (0u, new[] { 1.0 }, ""),
            (100u, new[] { 2.0 }, ""));

        var session = await new SdCardJsonFileParser().ParseAsync(
            stream, "twice.json", new SdCardParseOptions { FallbackTimestampFrequencyHz = 1000 });

        var first = await ToListAsync(session.Samples);
        var second = await ToListAsync(session.Samples);

        Assert.Equal(2, first.Count);
        Assert.Equal(
            first.Select(s => (s.Timestamp, s.AnalogValues[0])),
            second.Select(s => (s.Timestamp, s.AnalogValues[0])));
    }

    [Fact]
    public async Task ParseAsync_JsonForwardOnlyStream_StillParses()
    {
        using var inner = SdCardTestJsonFileBuilder.BuildJsonFile(
            (0u, new[] { 1.0 }, ""),
            (100u, new[] { 2.0 }, ""));
        await using var forwardOnly = new ForwardOnlyStream(inner);

        var session = await new SdCardJsonFileParser().ParseAsync(
            forwardOnly, "forward.json", new SdCardParseOptions { FallbackTimestampFrequencyHz = 1000 });
        var samples = await ToListAsync(session.Samples);

        Assert.Equal(2, samples.Count);
    }

    [Fact]
    public async Task ParseFileAsync_Json_SamplesReadableAfterTheCallReturns()
    {
        using var built = SdCardTestJsonFileBuilder.BuildJsonFile(
            (0u, new[] { 1.0 }, ""),
            (100u, new[] { 2.0 }, ""));

        using var temp = new TempFile(".json");
        await File.WriteAllBytesAsync(temp.Path, built.ToArray());

        var session = await new SdCardJsonFileParser().ParseFileAsync(
            temp.Path, new SdCardParseOptions { FallbackTimestampFrequencyHz = 1000 });
        var samples = await ToListAsync(session.Samples);

        Assert.Equal(2, samples.Count);
    }

    #endregion

    #region Shared-stream safety and progress

    [Fact]
    public async Task ParseAsync_StreamBackedSession_RefusesOverlappingEnumerations()
    {
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 1000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(2000, analogFloatValues: new[] { 2.0f }));

        using var stream = builder.Build();
        var session = await new SdCardFileParser().ParseAsync(stream, "overlap.bin");

        // One stream, one read position: a second reader while the first is mid-file would
        // silently interleave, so it is refused instead.
        var first = session.Samples.GetAsyncEnumerator();
        await using (first.ConfigureAwait(false))
        {
            Assert.True(await first.MoveNextAsync());

            var second = session.Samples.GetAsyncEnumerator();
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await second.MoveNextAsync());
            await second.DisposeAsync();
        }

        // Once the first enumeration is disposed, the session is readable again.
        Assert.Equal(2, (await ToListAsync(session.Samples)).Count);
    }

    [Fact]
    public async Task ParseFileAsync_FileBackedSession_AllowsOverlappingEnumerations()
    {
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 1000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(2000, analogFloatValues: new[] { 2.0f }));

        using var temp = new TempFile(".bin");
        await File.WriteAllBytesAsync(temp.Path, builder.Build().ToArray());

        var session = await new SdCardFileParser().ParseFileAsync(temp.Path);

        // A path-backed session reads the file independently for each enumeration, so two
        // readers cannot interfere.
        var a = session.Samples.GetAsyncEnumerator();
        var b = session.Samples.GetAsyncEnumerator();
        await using (a.ConfigureAwait(false))
        await using (b.ConfigureAwait(false))
        {
            Assert.True(await a.MoveNextAsync());
            Assert.True(await b.MoveNextAsync());
            Assert.Equal(a.Current.AnalogValues[0], b.Current.AnalogValues[0]);
        }
    }

    [Theory]
    [InlineData(".csv")]
    [InlineData(".json")]
    public async Task ParseAsync_TextProgress_ReachesTheFileLength(string extension)
    {
        var bytes = extension == ".csv"
            ? BuildCsvRows(500)
            : BuildJsonRows(500);

        using var stream = new MemoryStream(bytes);

        SdCardParseProgress? last = null;
        var options = new SdCardParseOptions
        {
            FallbackTimestampFrequencyHz = 1000,
            Progress = new SynchronousProgress<SdCardParseProgress>(p => last = p)
        };

        var session = await SdCardLogFile.ParseAsync(stream, $"log_20240101_120000{extension}", options);
        var samples = await ToListAsync(session.Samples);

        Assert.Equal(500, samples.Count);
        Assert.NotNull(last);
        Assert.Equal(500, last!.MessagesRead);

        // Progress is in bytes and the preamble is part of the file, so a completed read has to
        // land on the file's length rather than stopping short of it.
        Assert.Equal(bytes.Length, last.TotalBytes);
        Assert.Equal(bytes.Length, last.BytesRead);
    }

    private static byte[] BuildCsvRows(int rows)
    {
        using var stream = SdCardTestCsvFileBuilder.BuildCsvFileSharedTimestamp(
            "Nq1", "SN1", 1000u,
            Enumerable.Range(0, rows).Select(i => ((uint)(i * 10), new[] { (double)i })).ToArray());
        return stream.ToArray();
    }

    private static byte[] BuildJsonRows(int rows)
    {
        using var stream = SdCardTestJsonFileBuilder.BuildJsonFile(
            Enumerable.Range(0, rows).Select(i => ((uint)(i * 10), new[] { (double)i }, "")).ToArray());
        return stream.ToArray();
    }

    #endregion

    #region Factory

    [Theory]
    [InlineData(".bin")]
    [InlineData(".csv")]
    [InlineData(".json")]
    public async Task Factory_ParseFileAsync_SamplesReadableAfterTheCallReturns(string extension)
    {
        using var temp = new TempFile(extension);
        await File.WriteAllBytesAsync(temp.Path, BuildTwoSampleFile(extension));

        var session = await SdCardLogFile.ParseFileAsync(
            temp.Path, new SdCardParseOptions { FallbackTimestampFrequencyHz = 1000 });
        var samples = await ToListAsync(session.Samples);

        Assert.Equal(2, samples.Count);
    }

    private static byte[] BuildTwoSampleFile(string extension)
    {
        switch (extension)
        {
            case ".bin":
                using (var bin = new SdCardTestFileBuilder()
                           .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 1000))
                           .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(1000, analogFloatValues: new[] { 1.0f }))
                           .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(2000, analogFloatValues: new[] { 2.0f }))
                           .Build())
                {
                    return bin.ToArray();
                }

            case ".csv":
                using (var csv = SdCardTestCsvFileBuilder.BuildCsvFileSharedTimestamp(
                           "Nq1", "SN1", 1000u,
                           new[] { (0u, new[] { 1.0 }), (100u, new[] { 2.0 }) }))
                {
                    return csv.ToArray();
                }

            default:
                using (var json = SdCardTestJsonFileBuilder.BuildJsonFile(
                           (0u, new[] { 1.0 }, ""),
                           (100u, new[] { 2.0 }, "")))
                {
                    return json.ToArray();
                }
        }
    }

    #endregion

    #region Helpers

    private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source)
        {
            list.Add(item);
        }

        return list;
    }

    /// <summary>
    /// A seekable pass-through that records how many bytes the parser actually pulled.
    /// Byte counting is what makes "does not read the whole file" a deterministic assertion
    /// rather than an allocation measurement at the mercy of the GC.
    /// </summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            BytesRead += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void Flush() => inner.Flush();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A stream that cannot be rewound, standing in for a pipe or socket.
    /// </summary>
    private sealed class ForwardOnlyStream(Stream inner) : Stream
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

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void Flush() => inner.Flush();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TempFile : IDisposable
    {
        public TempFile(string extension)
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"daqifi_sd_{Guid.NewGuid():N}{extension}");
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                File.Delete(Path);
            }
            catch (IOException)
            {
                // A leftover temp file is not worth failing a test over.
            }
        }
    }

    #endregion
}
