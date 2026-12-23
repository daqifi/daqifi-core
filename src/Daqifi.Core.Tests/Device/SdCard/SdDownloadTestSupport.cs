using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>What the tests of the SD download and of the live stream after it share.</summary>
internal static class SdDownloadTestSupport
{
    private const string FileName = "log.bin";

    public static bool IsStart(string command) => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal);

    public static async Task CancelDownloadAsync(SdBoardDouble board, SdBoardDevice device)
    {
        using var cancel = new CancellationTokenSource();
        var download = device.DownloadSdCardFileAsync(FileName, new MemoryStream(), null, cancel.Token);
        await board.Received("SYSTem:STORage:SD:GET");
        board.SendFileBytes(1000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(SdBoardDouble.Bound));
    }
}

/// <summary>A destination on a full disk: each write fails.</summary>
internal sealed class FullDiskStream : MemoryStream
{
    public const string Message = "The disk is full.";

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => throw new IOException(Message);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => throw new IOException(Message);
}
