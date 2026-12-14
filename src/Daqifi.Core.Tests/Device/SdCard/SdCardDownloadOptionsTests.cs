using Daqifi.Core.Device.SdCard;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// <see cref="SdCardDownloadOptions"/> and the default bodies of the download overloads that take
/// it (#1102).
/// </summary>
public class SdCardDownloadOptionsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(-5000)]
    public void IdleTimeout_ZeroOrNegative_IsRejected(int milliseconds)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => new SdCardDownloadOptions { IdleTimeout = TimeSpan.FromMilliseconds(milliseconds) });
        Assert.Equal(nameof(SdCardDownloadOptions.IdleTimeout), ex.ParamName);
    }

    [Fact]
    public void IdleTimeout_LongerThanACancellationTimerAllows_IsRejected()
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => new SdCardDownloadOptions { IdleTimeout = TimeSpan.FromMilliseconds(int.MaxValue + 1.0) });
        Assert.Equal(nameof(SdCardDownloadOptions.IdleTimeout), ex.ParamName);
    }

    [Fact]
    public void IdleTimeout_AcceptsInfiniteTheLargestTimerAndNull()
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, new SdCardDownloadOptions { IdleTimeout = Timeout.InfiniteTimeSpan }.IdleTimeout);
        Assert.Equal(
            TimeSpan.FromMilliseconds(int.MaxValue),
            new SdCardDownloadOptions { IdleTimeout = TimeSpan.FromMilliseconds(int.MaxValue) }.IdleTimeout);
        Assert.Null(new SdCardDownloadOptions { IdleTimeout = null }.IdleTimeout);
    }

    [Fact]
    public async Task DefaultBody_WithDefaultOptions_RunsTheOverloadWithoutOptions()
    {
        // An implementation written before the options existed still serves a caller that asks
        // for nothing different.
        ISdCardOperations ops = new OptionlessSdCardOperations();
        using var destination = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var progress = new Progress<SdCardTransferProgress>();

        var streamResult = await ops.DownloadSdCardFileAsync("a.bin", destination, progress, new SdCardDownloadOptions(), cts.Token);
        var tempResult = await ops.DownloadSdCardFileAsync("b.bin", progress, new SdCardDownloadOptions(), cts.Token);

        var calls = ((OptionlessSdCardOperations)ops).Calls;
        Assert.Equal(2, calls.Count);
        Assert.Equal(("stream", "a.bin", (object?)destination, (object?)progress, cts.Token), calls[0]);
        Assert.Equal(("temp", "b.bin", (object?)null, (object?)progress, cts.Token), calls[1]);
        Assert.Equal("a.bin", streamResult.FileName);
        Assert.Equal("b.bin", tempResult.FileName);
    }

    [Fact]
    public async Task DefaultBody_WithAnIdleTimeout_IsNotSupported()
    {
        // Running the download without the window the caller asked for would be a silent change;
        // an implementation that cannot honor it says so.
        ISdCardOperations ops = new OptionlessSdCardOperations();
        var options = new SdCardDownloadOptions { IdleTimeout = TimeSpan.FromSeconds(2) };

        await Assert.ThrowsAsync<NotSupportedException>(
            () => ops.DownloadSdCardFileAsync("a.bin", Stream.Null, null, options, CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(
            () => ops.DownloadSdCardFileAsync("a.bin", null, options, CancellationToken.None));
        Assert.Empty(((OptionlessSdCardOperations)ops).Calls);
    }

    [Fact]
    public async Task DefaultBody_WithNullOptions_Throws()
    {
        ISdCardOperations ops = new OptionlessSdCardOperations();

        var stream = await Assert.ThrowsAsync<ArgumentNullException>(
            () => ops.DownloadSdCardFileAsync("a.bin", Stream.Null, null, null!, CancellationToken.None));
        Assert.Equal("options", stream.ParamName);
        var temp = await Assert.ThrowsAsync<ArgumentNullException>(
            () => ops.DownloadSdCardFileAsync("a.bin", (IProgress<SdCardTransferProgress>?)null, null!, CancellationToken.None));
        Assert.Equal("options", temp.ParamName);
    }

    /// <summary>
    /// An implementation written against the interface as it was before the options overloads:
    /// it implements only the members that existed then, and records its download calls.
    /// </summary>
    private sealed class OptionlessSdCardOperations : ISdCardOperations
    {
        public List<(string Overload, string FileName, object? Destination, object? Progress, CancellationToken Token)> Calls { get; } = new();

        public event EventHandler<LowSdSpaceWarningEventArgs>? LowSdSpaceWarning { add { } remove { } }

        public bool IsLoggingToSdCard => false;

        public IReadOnlyList<SdCardFileInfo> SdCardFiles => Array.Empty<SdCardFileInfo>();

        public Task<SdCardDownloadResult> DownloadSdCardFileAsync(
            string fileName,
            Stream destinationStream,
            IProgress<SdCardTransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(("stream", fileName, destinationStream, progress, cancellationToken));
            return Task.FromResult(new SdCardDownloadResult { FileName = fileName, SizeInBytes = 0, Duration = TimeSpan.Zero });
        }

        public Task<SdCardDownloadResult> DownloadSdCardFileAsync(
            string fileName,
            IProgress<SdCardTransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(("temp", fileName, null, progress, cancellationToken));
            return Task.FromResult(new SdCardDownloadResult { FileName = fileName, SizeInBytes = 0, Duration = TimeSpan.Zero });
        }

        public Task<IReadOnlyList<SdCardFileInfo>> GetSdCardFilesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SdCardStorageInfo> GetSdCardStorageAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SdCardSpaceCheckResult> CheckSdCardSpaceAsync(SdCardCaptureEstimate? plannedCapture = null, long minimumFreeBytes = SdCardSpaceCheck.DefaultMinimumFreeBytes, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SetSdCardMinimumFreeSpaceAsync(long bytes, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SdCardCrcProtectionResult> SetSdCardCrcProtectionAsync(bool enabled, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> GetSdCardCrcProtectionAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SdCardRecording> StartSdCardLoggingAsync(string? fileName = null, SdCardLogFormat format = SdCardLogFormat.Protobuf, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task StopSdCardLoggingAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task DeleteSdCardFileAsync(string fileName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task FormatSdCardAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void PrepareSdInterface() => throw new NotImplementedException();
        public void PrepareWifiInterface() => throw new NotImplementedException();
    }
}
