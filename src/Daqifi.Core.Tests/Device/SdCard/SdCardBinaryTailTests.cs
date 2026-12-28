using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Device.SdCard;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

public class SdCardBinaryTailTests
{
    // A real final frame from a Nyquist 1 at 100 Hz (#1194). The five-byte prefix of this
    // ten-byte frame is the cut that originally looked like a successful, complete import.
    private static readonly byte[] FinalFrame = Convert.FromHexString("0908E1D2CDF203120112");

    private static byte[] Log(byte[] tail)
    {
        using var file = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(timestamp: 1000, analogFloatValues: new[] { 1f }))
            .AddRawBytes(tail)
            .Build();
        return file.ToArray();
    }

    private readonly List<SdCardParseProgress> _reports = new();

    private SdCardParseOptions Options(int size) => new()
    {
        BufferSize = size,
        Progress = new SynchronousProgress<SdCardParseProgress>(_reports.Add)
    };

    private static async Task<int> ReadAllAsync(SdCardLogSession session)
    {
        var count = 0;
        await foreach (var sample in session.Samples)
        {
            if (count == 0) Assert.Equal(1d, Assert.Single(sample.AnalogValues));
            count++;
        }
        return count;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(65536)]
    public async Task EveryCutPreservesCompleteFramesAndReportsOnlyAtEof(int bufferSize)
    {
        for (var length = 0; length <= FinalFrame.Length; length++)
        {
            _reports.Clear();
            using var stream = new MemoryStream(Log(FinalFrame[..length]));
            var session = await SdCardLogFile.ParseAsync(stream, "log.bin", Options(bufferSize));
            Assert.Empty(_reports);
            Assert.Equal(length == FinalFrame.Length ? 2 : 1, await ReadAllAsync(session));
            Assert.Equal(length > 0 && length < FinalFrame.Length, _reports[^1].TruncatedFinalRow);
            Assert.Equal(stream.Length, _reports[^1].BytesRead);
            Assert.Equal(0, _reports[^1].RowsSkipped);
            Assert.DoesNotContain(_reports.SkipLast(1), report => report.TruncatedFinalRow);
        }
    }

    [Theory]
    [InlineData("8001", true)] // length 128 without a body
    [InlineData("80", true)]   // a cut multi-byte length prefix
    [InlineData("00000000", false)]
    [InlineData("FFFFFFFFFFFFFFFF", false)]
    [InlineData("0D0A", false)]
    public async Task ForwardOnlyStreamDistinguishesPrefixesAndPadding(string hex, bool truncated)
    {
        using var stream = new ForwardOnlyStream(Log(Convert.FromHexString(hex)));
        var session = await SdCardLogFile.ParseAsync(stream, "log.bin", Options(1));
        Assert.Equal(1, await ReadAllAsync(session));
        Assert.Equal(truncated, _reports[^1].TruncatedFinalRow);
        Assert.Equal(-1, _reports[^1].TotalBytes);
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(4, "")]
    [InlineData(65536, "")]
    [InlineData(1, "\r\n")]
    [InlineData(4, "\r\n")]
    [InlineData(65536, "\r\n")]
    public async Task TransferMarkerIsNotAPartialFrame(int size, string ending)
    {
        using var stream = new MemoryStream(Log(Encoding.ASCII.GetBytes("__END_OF_FILE__" + ending)));
        var session = await SdCardLogFile.ParseAsync(stream, "log.bin", Options(size));
        Assert.Equal(1, await ReadAllAsync(session));
        Assert.False(_reports[^1].TruncatedFinalRow);
    }

    private static byte[] FloatFrame(float[] values)
    {
        using var frame = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(timestamp: 100_000, analogFloatValues: values))
            .Build();
        return frame.ToArray();
    }

    [Theory]
    [InlineData(8, 1)]
    [InlineData(8, 7)]
    [InlineData(8, 65536)]
    [InlineData(16, 37)]
    public async Task ZeroFillCannotSupplyTheMissingBytesOfTheLastFrame(int width, int size)
    {
        var frame = FloatFrame(Enumerable.Range(0, width).Select(i => i + 0.5f).ToArray());
        Assert.Equal(7 + width * sizeof(float), frame.Length);
        for (var cut = 1; cut < frame.Length; cut++)
        {
            _reports.Clear();
            var bytes = Log([.. frame[..cut], .. new byte[512]]);
            using var file = new MemoryStream(bytes);
            var session = await SdCardLogFile.ParseAsync(file, "log.bin", Options(size));
            Assert.Equal(1, await ReadAllAsync(session));
            Assert.True(_reports[^1].TruncatedFinalRow, $"Cut at byte {cut} of {frame.Length}");
            Assert.Equal(1, _reports[^1].MessagesRead);
            Assert.Equal(bytes.Length, _reports[^1].BytesRead);
            Assert.DoesNotContain(_reports.SkipLast(1), p => p.TruncatedFinalRow);
        }
    }

    [Fact]
    public async Task ForwardOnlyPaddedCutDoesNotInventReadingsInTheLastOfTwoHundredFrames()
    {
        var frame = FloatFrame(Enumerable.Range(0, 8).Select(i => i + 0.5f).ToArray());
        var bytes = Enumerable.Range(0, 199).SelectMany(_ => frame).Concat(frame[..20]).Concat(new byte[512]).ToArray();
        using var file = new ForwardOnlyStream(bytes);
        var session = await SdCardLogFile.ParseAsync(file, "log.bin", Options(13));
        var count = 0;
        await foreach (var sample in session.Samples)
        {
            Assert.Equal(7.5, sample.AnalogValues[7]);
            count++;
        }
        Assert.Equal(199, count);
        Assert.True(_reports[^1].TruncatedFinalRow);
        Assert.Equal(199, _reports[^1].MessagesRead);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(65536)]
    public async Task LegitimateZeroReadingsAndInteriorPaddingSurvive(int size)
    {
        var zero = FloatFrame(new float[8]);
        using var file = new MemoryStream(Log([.. zero, .. new byte[512], .. zero]));
        var session = await SdCardLogFile.ParseAsync(file, "log.bin", Options(size));
        Assert.Equal(3, await ReadAllAsync(session));
        Assert.False(_reports[^1].TruncatedFinalRow);
        Assert.Equal(3, _reports[^1].MessagesRead);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(65536)]
    public async Task CompleteFrameFollowedByPaddingOnlyIsNotTruncated(int size)
    {
        using var file = new MemoryStream(Log([.. FinalFrame, .. new byte[512]]));
        var session = await SdCardLogFile.ParseAsync(file, "log.bin", Options(size));
        Assert.Equal(2, await ReadAllAsync(session));
        Assert.False(_reports[^1].TruncatedFinalRow);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(512, true)]
    public async Task OnlyExcessZerosSpanningTheFrameBoundaryAreAmbiguous(int extra, bool suspect)
    {
        var frame = FloatFrame([0.5f, 0f]);
        var bytes = Log([.. frame, .. new byte[extra]]);
        using var file = new MemoryStream(bytes);
        // Split the read exactly at the boundary between the measurement and padding.
        var session = await SdCardLogFile.ParseAsync(file, "log.bin", Options(bytes.Length - extra));
        Assert.Equal(suspect ? 1 : 2, await ReadAllAsync(session));
        Assert.Equal(suspect, _reports[^1].TruncatedFinalRow);
    }

    [Fact]
    public async Task PathReopensAndReportsTheCurrentFileOnly()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(path, Log(FinalFrame[..5]));
            var session = await SdCardLogFile.ParseFileAsync(path, Options(3));
            Assert.Empty(_reports);
            Assert.Equal(1, await ReadAllAsync(session));
            Assert.True(_reports[^1].TruncatedFinalRow);
            Assert.Equal(new FileInfo(path).Length, _reports[^1].TotalBytes);

            await File.WriteAllBytesAsync(path, Log(FinalFrame));
            Assert.Equal(2, await ReadAllAsync(session));
            Assert.False(_reports[^1].TruncatedFinalRow);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CancellationDoesNotReportATruncatedTail()
    {
        using var source = new CancellationTokenSource();
        using var stream = new MemoryStream(Log(FinalFrame[..5]));
        var options = Options(65536) with
        {
            Progress = new SynchronousProgress<SdCardParseProgress>(report =>
            {
                _reports.Add(report);
                source.Cancel();
            })
        };
        var session = await SdCardLogFile.ParseAsync(stream, "log.bin", options, source.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAllAsync(session));
        Assert.DoesNotContain(_reports, report => report.TruncatedFinalRow);
    }

    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    // The length reads as 2,568 bytes, more than the file has left.
    [Theory]
    [InlineData(7, true)]
    [InlineData(65536, true)]
    [InlineData(7, false)]
    public async Task DamagedLengthNearTheEnd_CostsOneSampleAndNotTheRest(int size, bool seekable)
    {
        var log = Log([.. DamagedRecord, .. Enumerable.Repeat(FinalFrame, 20).SelectMany(f => f)]);
        using Stream file = seekable ? new MemoryStream(log) : new ForwardOnlyStream(log);

        var session = await SdCardLogFile.ParseAsync(file, "log.bin", Options(size));

        Assert.Equal(21, await ReadAllAsync(session));
        Assert.False(_reports[^1].TruncatedFinalRow);
        Assert.Equal(1, _reports[^1].RowsSkipped);
        Assert.Equal(21, _reports[^1].MessagesRead);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(512)]
    public async Task DamagedLengthBeforeACutLastRecord_InventsNoReading(int padding)
    {
        var last = FloatFrame(Enumerable.Range(0, 8).Select(i => i + 0.5f).ToArray());
        for (var cut = 1; cut < last.Length; cut++)
        {
            _reports.Clear();
            using var file = new MemoryStream(
                Log([.. DamagedRecord, .. FinalFrame, .. FinalFrame, .. last[..cut], .. new byte[padding]]));

            var session = await SdCardLogFile.ParseAsync(file, "log.bin", Options(65536));

            Assert.Equal(3, await ReadAllAsync(session));
            Assert.True(_reports[^1].TruncatedFinalRow, $"Cut at byte {cut} of {last.Length}");
        }
    }

    private static readonly byte[] DamagedRecord = Convert.FromHexString("881408E1D2CDF2031200");
}
