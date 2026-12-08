namespace Daqifi.Core.Firmware;

/// <summary>
/// Options for <see cref="IFirmwareUpdateService.UpdateWifiModuleAsync"/>.
/// </summary>
public sealed record WifiUpdateOptions
{
    /// <summary>
    /// When <c>true</c>, bypasses the internal version probe and always runs the flash flow. Use it
    /// after a separate <see cref="IFirmwareUpdateService.CheckWifiFirmwareStatusAsync"/> call so the
    /// device isn't queried twice (issue #143). The default is <c>false</c>.
    /// </summary>
    public bool SkipVersionCheck { get; init; }

    /// <summary>
    /// The version of the WiFi firmware package being flashed — for a package Core downloaded,
    /// its <see cref="WifiFirmwareDownloadResult.Version"/> (for example <c>19.7.7</c>). It fills
    /// the <c>{version}</c> placeholder of
    /// <see cref="FirmwareUpdateServiceOptions.WifiFlashToolArgumentsTemplate"/>, which the
    /// default template passes to the flash tool as <c>/v {version}</c> to select the release
    /// folder to program.
    /// </summary>
    /// <remarks>
    /// Required for a flash while the template holds <c>{version}</c>, as the default does:
    /// when a flash is needed and it is missing,
    /// <see cref="IFirmwareUpdateService.UpdateWifiModuleAsync"/> throws
    /// <see cref="ArgumentException"/> before it puts the device into update mode, because
    /// the tool exits without programming when it is not told which version to flash
    /// (issue #1113). Ignored by a template without the placeholder.
    /// </remarks>
    public string? FirmwareVersion { get; init; }
}
