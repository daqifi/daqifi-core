using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Daqifi.Core.Firmware;

namespace Daqifi.Core.Tests.Firmware;

public class GitHubFirmwareDownloadServiceTests : IDisposable
{
    private readonly MockHttpMessageHandler _handler = new();
    private readonly HttpClient _httpClient;
    private readonly string _tempDir;

    public GitHubFirmwareDownloadServiceTests()
    {
        _httpClient = new HttpClient(_handler);
        _tempDir = Path.Combine(Path.GetTempPath(), "daqifi-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    #region GetLatestReleaseAsync

    [Fact]
    public async Task GetLatestReleaseAsync_ReturnsLatestNonDraftRelease()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware-3.2.0.hex"),
            MakeRelease("v3.1.0", draft: false, prerelease: false, hexAsset: "firmware-3.1.0.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.GetLatestReleaseAsync();

        Assert.NotNull(result);
        Assert.Equal("v3.2.0", result.TagName);
        Assert.Equal(new FirmwareVersion(3, 2, 0, 0, null, 0), result.Version);
        Assert.Equal("firmware-3.2.0.hex", result.AssetFileName);
        Assert.False(result.IsPreRelease);
    }

    [Fact]
    public async Task GetLatestReleaseAsync_SkipsDrafts()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v4.0.0", draft: true, prerelease: false, hexAsset: "firmware-4.0.0.hex"),
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware-3.2.0.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.GetLatestReleaseAsync();

        Assert.NotNull(result);
        Assert.Equal("v3.2.0", result.TagName);
    }

    [Fact]
    public async Task GetLatestReleaseAsync_ExcludesPreReleaseByDefault()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v4.0.0b1", draft: false, prerelease: true, hexAsset: "firmware-4.0.0b1.hex"),
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware-3.2.0.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.GetLatestReleaseAsync(includePreRelease: false);

        Assert.NotNull(result);
        Assert.Equal("v3.2.0", result.TagName);
    }

    [Fact]
    public async Task GetLatestReleaseAsync_IncludesPreReleaseWhenRequested()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v4.0.0b1", draft: false, prerelease: true, hexAsset: "firmware-4.0.0b1.hex"),
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware-3.2.0.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.GetLatestReleaseAsync(includePreRelease: true);

        Assert.NotNull(result);
        // 4.0.0b1 is still less than 4.0.0 release, but greater than 3.2.0
        Assert.Equal("v4.0.0b1", result.TagName);
    }

    [Fact]
    public async Task GetLatestReleaseAsync_ReturnsNull_WhenNoReleases()
    {
        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, "[]");

        var service = CreateService();
        var result = await service.GetLatestReleaseAsync();

        Assert.Null(result);
    }

    [Fact]
    public async Task GetLatestReleaseAsync_ParsesReleaseNotes()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex",
                body: "Bug fixes and improvements"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.GetLatestReleaseAsync();

        Assert.Equal("Bug fixes and improvements", result?.ReleaseNotes);
    }

    [Fact]
    public async Task GetLatestReleaseAsync_ParsesAssetSize()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex", assetSize: 123456));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.GetLatestReleaseAsync();

        Assert.Equal(123456, result?.AssetSize);
    }

    #endregion

    #region CheckForUpdateAsync

    [Fact]
    public async Task CheckForUpdateAsync_UpdateAvailable_WhenNewerVersionExists()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.CheckForUpdateAsync("3.1.0");

        Assert.True(result.UpdateAvailable);
        Assert.NotNull(result.DeviceVersion);
        Assert.Equal(new FirmwareVersion(3, 1, 0, 0, null, 0), result.DeviceVersion);
        Assert.NotNull(result.LatestRelease);
        Assert.Equal("v3.2.0", result.LatestRelease.TagName);
        Assert.Equal(FirmwareUpdateStatus.UpdateAvailable, result.Status);
    }

    [Fact]
    public async Task CheckForUpdateAsync_NoUpdate_WhenSameVersion()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.CheckForUpdateAsync("3.2.0");

        Assert.False(result.UpdateAvailable);
        Assert.Equal(FirmwareUpdateStatus.UpToDate, result.Status);
    }

    [Fact]
    public async Task CheckForUpdateAsync_NoUpdate_WhenDeviceIsNewer()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.CheckForUpdateAsync("4.0.0");

        Assert.False(result.UpdateAvailable);
        Assert.Equal(FirmwareUpdateStatus.DeviceNewerThanLatest, result.Status);
    }

    /// <summary>
    /// A device whose version cannot be read must NOT be offered an update. A flash can leave
    /// the board unbootable, and the release on offer here (3.7.2) is older than the firmware
    /// the bench device actually runs (3.8.0), so the old behaviour offered a downgrade.
    /// </summary>
    [Theory]
    [InlineData("unknown")]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CheckForUpdateAsync_NoUpdate_WhenDeviceVersionUnparseable(string deviceVersion)
    {
        var service = ServiceWithLiveReleaseSet();

        var result = await service.CheckForUpdateAsync(deviceVersion);

        Assert.False(result.UpdateAvailable);
        Assert.Null(result.DeviceVersion);
        Assert.Equal(FirmwareUpdateStatus.DeviceVersionUnknown, result.Status);
    }

    [Fact]
    public async Task CheckForUpdateAsync_NoUpdate_WhenNoReleases()
    {
        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, "[]");

        var service = CreateService();
        var result = await service.CheckForUpdateAsync("3.2.0");

        Assert.False(result.UpdateAvailable);
        Assert.Null(result.LatestRelease);
        Assert.Equal(FirmwareUpdateStatus.NoReleaseAvailable, result.Status);
    }

    /// <summary>
    /// An unreadable version wins over a missing release: it is true whatever the release
    /// lookup returned, and it is the state a caller must never read as "update available".
    /// </summary>
    [Fact]
    public async Task CheckForUpdateAsync_ReportsUnknownVersion_WhenNoReleasesEither()
    {
        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, "[]");

        var service = CreateService();
        var result = await service.CheckForUpdateAsync("garbage");

        Assert.False(result.UpdateAvailable);
        Assert.Equal(FirmwareUpdateStatus.DeviceVersionUnknown, result.Status);
    }

    /// <summary>
    /// Every row of the table measured against the live GitHub releases in issue #906, with
    /// that release set faked so the test needs no network. The newest release that is not
    /// marked pre-release is 3.7.2, which is older than the 3.8.0 the bench device runs.
    /// </summary>
    [Theory]
    // installed, offered -> does Core offer an update, and why
    [InlineData("3.8.0", false, "3.8.0", FirmwareUpdateStatus.DeviceNewerThanLatest)]
    [InlineData("3.7.2", false, "3.7.2", FirmwareUpdateStatus.UpToDate)]
    [InlineData("3.7.1", true, "3.7.1", FirmwareUpdateStatus.UpdateAvailable)]
    // These two used to report "update available" with a null installed version.
    [InlineData("3.8.0-rc1", false, "3.8.0rc1", FirmwareUpdateStatus.DeviceNewerThanLatest)]
    [InlineData("3.8.0.1", false, "3.8.0.1", FirmwareUpdateStatus.DeviceNewerThanLatest)]
    [InlineData("", false, null, FirmwareUpdateStatus.DeviceVersionUnknown)]
    [InlineData("garbage", false, null, FirmwareUpdateStatus.DeviceVersionUnknown)]
    public async Task CheckForUpdateAsync_MatchesTheMeasuredTable(
        string deviceVersion,
        bool expectedUpdateAvailable,
        string? expectedDeviceVersion,
        FirmwareUpdateStatus expectedStatus)
    {
        var service = ServiceWithLiveReleaseSet();

        var result = await service.CheckForUpdateAsync(deviceVersion);

        Assert.Equal(expectedUpdateAvailable, result.UpdateAvailable);
        Assert.Equal(expectedDeviceVersion, result.DeviceVersion?.ToString());
        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal("v3.7.2", result.LatestRelease?.TagName);
    }

    /// <summary>
    /// UpdateAvailable and Status can never disagree for a result this service produces.
    /// </summary>
    [Theory]
    [InlineData("3.7.1")]
    [InlineData("3.7.2")]
    [InlineData("3.8.0")]
    [InlineData("3.8.0-rc1")]
    [InlineData("garbage")]
    public async Task CheckForUpdateAsync_UpdateAvailableAgreesWithStatus(string deviceVersion)
    {
        var service = ServiceWithLiveReleaseSet();

        var result = await service.CheckForUpdateAsync(deviceVersion);

        Assert.Equal(result.Status == FirmwareUpdateStatus.UpdateAvailable, result.UpdateAvailable);
    }

    /// <summary>
    /// The release set the live check sees: 3.7.3 and 3.8.0 are tagged pre-release, so the
    /// newest release on offer by default is 3.7.2.
    /// </summary>
    private GitHubFirmwareDownloadService ServiceWithLiveReleaseSet()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.8.0", draft: false, prerelease: true, hexAsset: "firmware-3.8.0.hex"),
            MakeRelease("v3.7.3", draft: false, prerelease: true, hexAsset: "firmware-3.7.3.hex"),
            MakeRelease("v3.7.2", draft: false, prerelease: false, hexAsset: "firmware-3.7.2.hex"),
            MakeRelease("v3.7.1", draft: false, prerelease: false, hexAsset: "firmware-3.7.1.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        return CreateService();
    }

    #endregion

    #region Caching

    [Fact]
    public async Task Cache_SecondCallUsesCachedData()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();

        var result1 = await service.GetLatestReleaseAsync();
        var result2 = await service.GetLatestReleaseAsync();

        Assert.Equal(1, _handler.RequestCount);
        Assert.Equal(result1?.TagName, result2?.TagName);
    }

    [Fact]
    public async Task InvalidateCache_ForcesNewApiCall()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();

        await service.GetLatestReleaseAsync();
        service.InvalidateCache();
        await service.GetLatestReleaseAsync();

        Assert.Equal(2, _handler.RequestCount);
    }

    [Fact]
    public async Task Cache_ExpiresAfterTtl()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        // Use a 0-second TTL so cache expires immediately
        var service = new GitHubFirmwareDownloadService(_httpClient, cacheTtl: TimeSpan.Zero);

        await service.GetLatestReleaseAsync();
        await service.GetLatestReleaseAsync();

        Assert.Equal(2, _handler.RequestCount);
    }

    [Fact]
    public async Task Cache_ConcurrentRefresh_FetchesOnce()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);
        // Hold the first HTTP response long enough that every concurrent caller
        // would have missed the unlocked check-then-assign and double-fetched.
        _handler.ResponseDelay = TimeSpan.FromMilliseconds(200);

        var service = CreateService();

        var latestTasks = Enumerable.Range(0, 8)
            .Select(_ => service.GetLatestReleaseAsync())
            .ToArray();
        var checkTasks = Enumerable.Range(0, 4)
            .Select(_ => service.CheckForUpdateAsync("3.1.0"))
            .ToArray();

        var latest = await Task.WhenAll(latestTasks);
        var checks = await Task.WhenAll(checkTasks);

        Assert.Equal(1, _handler.RequestCount);
        Assert.All(latest, result => Assert.Equal("v3.2.0", result?.TagName));
        Assert.All(checks, result =>
        {
            Assert.True(result.UpdateAvailable);
            Assert.Equal("v3.2.0", result.LatestRelease?.TagName);
        });
    }

    [Fact]
    public async Task Cache_ConcurrentWifiRefresh_FetchesOnce()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v19.5.4", draft: false, prerelease: false, hexAsset: null));

        _handler.SetResponse(
            "https://api.github.com/repos/daqifi/winc1500-Manual-UART-Firmware-Update/releases",
            HttpStatusCode.OK, releases);
        _handler.ResponseDelay = TimeSpan.FromMilliseconds(200);

        var service = CreateService();

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => service.GetLatestWifiReleaseAsync()));

        Assert.Equal(1, _handler.RequestCount);
        Assert.All(results, result => Assert.Equal("v19.5.4", result?.TagName));
    }

    [Fact]
    public async Task InvalidateCache_DuringRefresh_DoesNotWaitAndIsNotUndone()
    {
        const string firmwareUrl = "https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases";
        _handler.SetResponse(firmwareUrl, HttpStatusCode.OK,
            BuildReleasesJson(MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex")));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.BeforeRespond = _ => release.Task;

        var service = CreateService();
        var inFlight = service.GetLatestReleaseAsync();
        Assert.True(SpinWait.SpinUntil(() => _handler.RequestCount == 1, TimeSpan.FromSeconds(15)));

        // The refresh is still held open; invalidating must not wait for it. A blocked
        // invalidation surfaces as a TimeoutException.
        await Task.Run(service.InvalidateCache).WaitAsync(TimeSpan.FromSeconds(15));

        release.SetResult();
        Assert.Equal("v3.2.0", (await inFlight)?.TagName);

        // The refresh began before the invalidation, so it must not have repopulated the cache.
        _handler.BeforeRespond = null;
        await service.GetLatestReleaseAsync();
        Assert.Equal(2, _handler.RequestCount);
    }

    [Fact]
    public async Task Cache_SlowFirmwareRefresh_DoesNotBlockWifiLookup()
    {
        const string firmwareUrl = "https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases";
        _handler.SetResponse(firmwareUrl, HttpStatusCode.OK,
            BuildReleasesJson(MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex")));
        _handler.SetResponse(
            "https://api.github.com/repos/daqifi/winc1500-Manual-UART-Firmware-Update/releases",
            HttpStatusCode.OK,
            BuildReleasesJson(MakeRelease("v19.5.4", draft: false, prerelease: false, hexAsset: null)));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.BeforeRespond = url => url == firmwareUrl ? release.Task : Task.CompletedTask;

        var service = CreateService();
        var firmware = service.GetLatestReleaseAsync();

        // The firmware request is still held open; a WiFi lookup queued behind it would
        // surface as a TimeoutException.
        var wifi = await service.GetLatestWifiReleaseAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("v19.5.4", wifi?.TagName);

        release.SetResult();
        Assert.Equal("v3.2.0", (await firmware)?.TagName);
    }

    #endregion

    #region DownloadLatestFirmwareAsync

    [Fact]
    public async Task DownloadLatestFirmwareAsync_DownloadsHexFile()
    {
        var hexContent = ":020000040000FA";
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware-3.2.0.hex",
                assetSize: Encoding.UTF8.GetByteCount(hexContent)));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);
        _handler.SetResponse("https://github.com/daqifi/daqifi-nyquist-firmware/releases/download/v3.2.0/firmware-3.2.0.hex",
            HttpStatusCode.OK, hexContent);

        var service = CreateService();

        var filePath = await service.DownloadLatestFirmwareAsync(_tempDir);

        Assert.NotNull(filePath);
        Assert.True(File.Exists(filePath));
        Assert.Equal("firmware-3.2.0.hex", Path.GetFileName(filePath));
    }

    [Fact]
    public async Task DownloadLatestFirmwareAsync_ReturnsNull_WhenNoRelease()
    {
        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, "[]");

        var service = CreateService();
        var result = await service.DownloadLatestFirmwareAsync(_tempDir);

        Assert.Null(result);
    }

    [Fact]
    public async Task DownloadLatestFirmwareAsync_ReturnsNull_WhenNoHexAsset()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: null));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.DownloadLatestFirmwareAsync(_tempDir);

        Assert.Null(result);
    }

    [Fact]
    public async Task DownloadLatestFirmwareAsync_VerifiesFileSize()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex", assetSize: 99999));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);
        _handler.SetResponse("https://github.com/daqifi/daqifi-nyquist-firmware/releases/download/v3.2.0/firmware.hex",
            HttpStatusCode.OK, "short");

        var service = CreateService();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DownloadLatestFirmwareAsync(_tempDir));
    }

    #endregion

    #region DownloadFirmwareByTagAsync

    [Fact]
    public async Task DownloadFirmwareByTagAsync_DownloadsSpecificVersion()
    {
        var hexContent = "hex content here";
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware-3.2.0.hex"),
            MakeRelease("v3.1.0", draft: false, prerelease: false, hexAsset: "firmware-3.1.0.hex",
                assetSize: Encoding.UTF8.GetByteCount(hexContent)));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);
        _handler.SetResponse("https://github.com/daqifi/daqifi-nyquist-firmware/releases/download/v3.1.0/firmware-3.1.0.hex",
            HttpStatusCode.OK, hexContent);

        var service = CreateService();
        var filePath = await service.DownloadFirmwareByTagAsync("v3.1.0", _tempDir);

        Assert.NotNull(filePath);
        Assert.Contains("firmware-3.1.0.hex", filePath);
        Assert.True(File.Exists(filePath));
    }

    [Fact]
    public async Task DownloadFirmwareByTagAsync_ReturnsNull_WhenTagNotFound()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);

        var service = CreateService();
        var result = await service.DownloadFirmwareByTagAsync("v9.9.9", _tempDir);

        Assert.Null(result);
    }

    #endregion

    #region Interrupted downloads (#1254)

    private const string FirmwareReleasesUrl =
        "https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases";

    private const string FirmwareAssetUrl =
        "https://github.com/daqifi/daqifi-nyquist-firmware/releases/download/v3.2.0/firmware.hex";

    private const string WifiReleasesUrl =
        "https://api.github.com/repos/daqifi/winc1500-Manual-UART-Firmware-Update/releases";

    private const string WifiZipballUrl =
        "https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/zipball/v19.7.7";

    public enum Interruption
    {
        ConnectionReset,
        Silence,
        Cancelled,
        ShorterThanTheReleaseSays,
        ShorterThanTheServerSays
    }

    /// <summary>Each interruption, with and without a good earlier download already in place.</summary>
    public static TheoryData<Interruption, bool> Interruptions
    {
        get
        {
            var data = new TheoryData<Interruption, bool>();
            foreach (var interruption in Enum.GetValues<Interruption>())
            {
                data.Add(interruption, false);
                data.Add(interruption, true);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task DownloadLatestFirmwareAsync_WhenInterrupted_LeavesOnlyWhatWasThereBefore(
        Interruption interruption, bool hasEarlierFile)
    {
        var filePath = Path.Combine(_tempDir, "firmware.hex");
        if (hasEarlierFile)
        {
            await File.WriteAllTextAsync(filePath, "earlier");
        }

        // Without a size in the release, only the server's Content-Length can show a short body.
        var release = MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex", assetSize: 40_000);
        if (interruption == Interruption.ShorterThanTheServerSays)
        {
            release = release.Replace(",\"size\":40000", string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("size", release, StringComparison.Ordinal);
        }

        _handler.SetResponse(FirmwareReleasesUrl, HttpStatusCode.OK, BuildReleasesJson(release));
        using var cancellation = new CancellationTokenSource();
        SetInterruptedBody(FirmwareAssetUrl, new byte[20_000], 40_000, interruption, cancellation);

        var error = await Record.ExceptionAsync(
            () => CreateService(interruption == Interruption.Silence ? 0.2 : 30).DownloadLatestFirmwareAsync(_tempDir, cancellationToken: cancellation.Token));

        AssertIsTheInterruption(error, interruption);
        if (hasEarlierFile)
        {
            Assert.Equal(filePath, Assert.Single(Directory.GetFileSystemEntries(_tempDir)));
            Assert.Equal("earlier", await File.ReadAllTextAsync(filePath));
        }
        else
        {
            Assert.Empty(Directory.GetFileSystemEntries(_tempDir));
        }
    }

    [Fact]
    public async Task DownloadLatestFirmwareAsync_WithAnEarlierFile_ReplacesItAndLeavesNothingElse()
    {
        var filePath = Path.Combine(_tempDir, "firmware.hex");
        await File.WriteAllTextAsync(filePath, "an earlier and longer file");
        _handler.SetResponse(FirmwareReleasesUrl, HttpStatusCode.OK, BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex", assetSize: 3)));
        _handler.SetResponse(FirmwareAssetUrl, HttpStatusCode.OK, "new");

        Assert.Equal(filePath, await CreateService().DownloadLatestFirmwareAsync(_tempDir));

        Assert.Equal(filePath, Assert.Single(Directory.GetFileSystemEntries(_tempDir)));
        Assert.Equal("new", await File.ReadAllTextAsync(filePath));
    }

    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task DownloadWifiFirmwareAsync_WhenInterrupted_LeavesOnlyWhatWasThereBefore(
        Interruption interruption, bool hasEarlierPackage)
    {
        var earlierFile = CreateEarlierWifiPackage(hasEarlierPackage);
        SetWifiRelease();
        var package = ZipPackage(("tool/firmware.bin", new string('x', 20)));
        using var cancellation = new CancellationTokenSource();

        // A WiFi release never states a size. With no Content-Length either, the archive itself
        // is what shows that its end is missing.
        SetInterruptedBody(
            WifiZipballUrl,
            package[..(package.Length / 2)],
            interruption == Interruption.ShorterThanTheReleaseSays ? null : package.Length,
            interruption,
            cancellation);

        var error = await Record.ExceptionAsync(
            () => CreateService(interruption == Interruption.Silence ? 0.2 : 30).DownloadWifiFirmwareAsync(_tempDir, cancellationToken: cancellation.Token));

        if (interruption == Interruption.ShorterThanTheReleaseSays)
        {
            Assert.IsType<InvalidDataException>(error);
        }
        else
        {
            AssertIsTheInterruption(error, interruption);
        }

        AssertOnlyTheEarlierWifiPackageIsLeft(earlierFile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadLatestFirmwareAsync_WhenCancelledAfterTheLastByte_LeavesOnlyWhatWasThereBefore(
        bool hasEarlierFile)
    {
        var filePath = Path.Combine(_tempDir, "firmware.hex");
        if (hasEarlierFile)
        {
            await File.WriteAllTextAsync(filePath, "earlier");
        }

        _handler.SetResponse(FirmwareReleasesUrl, HttpStatusCode.OK, BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex", assetSize: 3)));
        using var cancellation = new CancellationTokenSource();

        // The body is complete and its last read does not report the cancellation.
        _handler.SetContent(FirmwareAssetUrl, () => new StreamContent(
            new InterruptedStream("new"u8.ToArray(), _ => cancellation.CancelAsync())));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService().DownloadLatestFirmwareAsync(_tempDir, cancellationToken: cancellation.Token));

        if (hasEarlierFile)
        {
            Assert.Equal(filePath, Assert.Single(Directory.GetFileSystemEntries(_tempDir)));
            Assert.Equal("earlier", await File.ReadAllTextAsync(filePath));
        }
        else
        {
            Assert.Empty(Directory.GetFileSystemEntries(_tempDir));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadWifiFirmwareAsync_WhenCancelledBeforeExtraction_LeavesOnlyWhatWasThereBefore(
        bool hasEarlierPackage)
    {
        var earlierFile = CreateEarlierWifiPackage(hasEarlierPackage);
        SetWifiRelease();
        _handler.SetContent(WifiZipballUrl, () => new ByteArrayContent(ZipPackage(("tool/firmware.bin", "new"))));
        using var cancellation = new CancellationTokenSource();
        var progress = new CallbackProgress(percent =>
        {
            if (percent == 85)
            {
                cancellation.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService().DownloadWifiFirmwareAsync(_tempDir, progress, cancellation.Token));

        Assert.True(cancellation.IsCancellationRequested);
        AssertOnlyTheEarlierWifiPackageIsLeft(earlierFile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadWifiFirmwareAsync_WhenExtractionFailsPartWay_LeavesOnlyWhatWasThereBefore(
        bool hasEarlierPackage)
    {
        var earlierFile = CreateEarlierWifiPackage(hasEarlierPackage);
        SetWifiRelease();

        // The first entry extracts; the second one names a path outside the package.
        _handler.SetContent(WifiZipballUrl, () => new ByteArrayContent(
            ZipPackage(("tool/firmware.bin", "new"), ("../../escaped.bin", "bad"))));

        await Assert.ThrowsAsync<IOException>(() => CreateService().DownloadWifiFirmwareAsync(_tempDir));

        AssertOnlyTheEarlierWifiPackageIsLeft(earlierFile);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadWifiFirmwareAsync_WithACompletePackage_LeavesOnlyThatPackage(bool hasEarlierPackage)
    {
        CreateEarlierWifiPackage(hasEarlierPackage);
        SetWifiRelease();
        _handler.SetContent(WifiZipballUrl, () => new ByteArrayContent(ZipPackage(("tool/firmware.bin", "new"))));

        var result = await CreateService().DownloadWifiFirmwareAsync(_tempDir);

        Assert.NotNull(result);
        Assert.Equal("v19.7.7", result.Version);
        Assert.Equal(Path.Combine(_tempDir, "wifi-firmware-v19.7.7"), result.ExtractedPath);
        Assert.Equal(result.ExtractedPath, Assert.Single(Directory.GetFileSystemEntries(_tempDir)));
        var file = Assert.Single(Directory.GetFiles(result.ExtractedPath, "*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(result.ExtractedPath, "tool", "firmware.bin"), file);
        Assert.Equal("new", await File.ReadAllTextAsync(file));
    }

    private void SetWifiRelease() =>
        _handler.SetResponse(WifiReleasesUrl, HttpStatusCode.OK, BuildReleasesJson(
            MakeRelease("v19.7.7", draft: false, prerelease: false, hexAsset: null)));

    /// <summary>Puts a package of the same version in place, and returns the one file in it.</summary>
    private string? CreateEarlierWifiPackage(bool create)
    {
        if (!create)
        {
            return null;
        }

        var directory = Path.Combine(_tempDir, "wifi-firmware-v19.7.7");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "earlier.bin");
        File.WriteAllText(file, "earlier");
        return file;
    }

    private void AssertOnlyTheEarlierWifiPackageIsLeft(string? earlierFile)
    {
        if (earlierFile == null)
        {
            Assert.Empty(Directory.GetFileSystemEntries(_tempDir));
            return;
        }

        Assert.Equal(Path.GetDirectoryName(earlierFile), Assert.Single(Directory.GetFileSystemEntries(_tempDir)));
        Assert.Equal(earlierFile, Assert.Single(
            Directory.GetFileSystemEntries(Path.GetDirectoryName(earlierFile)!, "*", SearchOption.AllDirectories)));
        Assert.Equal("earlier", File.ReadAllText(earlierFile));
    }

    private void SetInterruptedBody(
        string url, byte[] received, long? contentLength, Interruption interruption, CancellationTokenSource cancellation)
    {
        _handler.SetContent(url, () =>
        {
            var content = new StreamContent(new InterruptedStream(received, readCancelled =>
            {
                if (interruption == Interruption.ConnectionReset)
                {
                    throw new IOException("Connection reset by the test.");
                }

                if (interruption == Interruption.Silence)
                {
                    return Task.Delay(Timeout.Infinite, readCancelled);
                }

                if (interruption == Interruption.Cancelled)
                {
                    cancellation.Cancel();
                    cancellation.Token.ThrowIfCancellationRequested();
                }

                return Task.CompletedTask;
            }));
            content.Headers.ContentLength = contentLength;
            return content;
        });
    }

    private static void AssertIsTheInterruption(Exception? error, Interruption interruption)
    {
        switch (interruption)
        {
            case Interruption.ConnectionReset:
                Assert.Equal("Connection reset by the test.", Assert.IsType<IOException>(error).Message);
                break;
            case Interruption.Silence:
                Assert.Contains("nothing arrived for 0.2 s", Assert.IsType<HttpRequestException>(error).Message, StringComparison.Ordinal);
                break;
            case Interruption.Cancelled:
                Assert.IsAssignableFrom<OperationCanceledException>(error);
                break;
            default:
                Assert.Contains(
                    "does not match expected size",
                    Assert.IsType<InvalidOperationException>(error).Message,
                    StringComparison.Ordinal);
                break;
        }
    }

    private static byte[] ZipPackage(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(content);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>Reports on the calling thread, which <see cref="Progress{T}"/> does not.</summary>
    private sealed class CallbackProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    /// <summary>
    /// A response body that hands over <paramref name="received"/> and then runs
    /// <paramref name="atTheEnd"/>, which can wait or throw; if it does not throw, the body just ends.
    /// </summary>
    private sealed class InterruptedStream(byte[] received, Func<CancellationToken, Task> atTheEnd) : MemoryStream(received)
    {
        // Not seekable, like a network stream, so the content cannot work out its own length.
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span);
            if (read == 0)
            {
                await atTheEnd(cancellationToken);
            }

            return read;
        }
    }

    #endregion

    #region Error Handling

    [Fact]
    public async Task GetLatestReleaseAsync_ThrowsOnRateLimit()
    {
        _handler.SetRateLimitResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases");

        var service = CreateService();

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => service.GetLatestReleaseAsync());
        Assert.Contains("rate limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetLatestReleaseAsync_ThrowsOnServerError()
    {
        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.InternalServerError, "Server Error");

        var service = CreateService();

        await Assert.ThrowsAsync<HttpRequestException>(
            () => service.GetLatestReleaseAsync());
    }

    [Fact]
    public async Task DownloadLatestFirmwareAsync_ThrowsOnDownloadFailure()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v3.2.0", draft: false, prerelease: false, hexAsset: "firmware.hex"));

        _handler.SetResponse("https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/releases",
            HttpStatusCode.OK, releases);
        _handler.SetResponse("https://github.com/daqifi/daqifi-nyquist-firmware/releases/download/v3.2.0/firmware.hex",
            HttpStatusCode.NotFound, "Not Found");

        var service = CreateService();

        await Assert.ThrowsAsync<HttpRequestException>(
            () => service.DownloadLatestFirmwareAsync(_tempDir));
    }

    #endregion

    #region Configurable Repository

    [Fact]
    public async Task Constructor_UsesCustomRepository()
    {
        var releases = BuildReleasesJson(
            MakeRelease("v1.0.0", draft: false, prerelease: false, hexAsset: "custom.hex"));

        _handler.SetResponse("https://api.github.com/repos/myorg/myrepo/releases",
            HttpStatusCode.OK, releases);

        var service = new GitHubFirmwareDownloadService(_httpClient, firmwareRepo: "myorg/myrepo");
        var result = await service.GetLatestReleaseAsync();

        Assert.NotNull(result);
        Assert.Equal("v1.0.0", result.TagName);
    }

    #endregion

    #region Helpers

    private GitHubFirmwareDownloadService CreateService(double stallSeconds = 30) =>
        new(_httpClient) { StallTimeout = TimeSpan.FromSeconds(stallSeconds) };

    private static string MakeRelease(
        string tagName,
        bool draft,
        bool prerelease,
        string? hexAsset,
        string? body = null,
        long? assetSize = null)
    {
        var assets = new List<object>();
        if (hexAsset != null)
        {
            assets.Add(new
            {
                name = hexAsset,
                browser_download_url = $"https://github.com/daqifi/daqifi-nyquist-firmware/releases/download/{tagName}/{hexAsset}",
                size = assetSize ?? Encoding.UTF8.GetByteCount(hexAsset)
            });
        }

        var release = new Dictionary<string, object?>
        {
            ["tag_name"] = tagName,
            ["draft"] = draft,
            ["prerelease"] = prerelease,
            ["body"] = body,
            ["published_at"] = "2025-01-15T10:00:00Z",
            ["assets"] = assets,
            ["zipball_url"] = $"https://api.github.com/repos/daqifi/daqifi-nyquist-firmware/zipball/{tagName}"
        };

        return JsonSerializer.Serialize(release);
    }

    private static string BuildReleasesJson(params string[] releases)
    {
        return "[" + string.Join(",", releases) + "]";
    }

    #endregion
}

/// <summary>
/// Simple mock HttpMessageHandler for testing.
/// </summary>
internal class MockHttpMessageHandler : HttpMessageHandler
{
    private readonly Dictionary<string, (HttpStatusCode StatusCode, string Content, Dictionary<string, string>? Headers)> _responses = new();
    private readonly Dictionary<string, Func<HttpContent>> _contents = new();
    private int _requestCount;

    public int RequestCount => _requestCount;

    public TimeSpan ResponseDelay { get; set; }

    /// <summary>
    /// Awaited, with the request URL, before responding. Lets a test hold one request open
    /// until it chooses to release it.
    /// </summary>
    public Func<string, Task>? BeforeRespond { get; set; }

    public void SetResponse(string url, HttpStatusCode statusCode, string content)
    {
        _responses[url] = (statusCode, content, null);
    }

    /// <summary>Answers a URL with a body the test builds, for one that breaks part-way.</summary>
    public void SetContent(string url, Func<HttpContent> createContent)
    {
        _contents[url] = createContent;
    }

    public void SetRateLimitResponse(string url)
    {
        var resetTime = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds().ToString();
        _responses[url] = (HttpStatusCode.Forbidden, "Rate limit exceeded",
            new Dictionary<string, string> { ["X-RateLimit-Reset"] = resetTime });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requestCount);

        if (ResponseDelay > TimeSpan.Zero)
        {
            await Task.Delay(ResponseDelay, cancellationToken);
        }

        var url = request.RequestUri!.ToString();

        if (BeforeRespond != null)
        {
            await BeforeRespond(url);
        }

        if (_contents.TryGetValue(url, out var createContent))
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = createContent() };
        }

        if (_responses.TryGetValue(url, out var entry))
        {
            var response = new HttpResponseMessage(entry.StatusCode)
            {
                Content = new StringContent(entry.Content, Encoding.UTF8, "application/json")
            };

            if (entry.Headers != null)
            {
                foreach (var header in entry.Headers)
                {
                    response.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            return response;
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("Not found")
        };
    }
}
