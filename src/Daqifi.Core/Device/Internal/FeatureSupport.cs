using Daqifi.Core.Device.Capabilities;
using Daqifi.Core.Firmware;
using System;
using System.Collections.Generic;

namespace Daqifi.Core.Device.Internal;

/// <summary>
/// Which requirement axis a device failed for a feature. Determines what the typed
/// exception is allowed to claim: only a <see cref="FirmwareVersion"/> failure may report a
/// required firmware version, since attributing a board or hardware shortfall to the
/// firmware would tell the caller to perform an upgrade that cannot fix it.
/// </summary>
internal enum SupportFailure
{
    /// <summary>Every requirement is met.</summary>
    None,

    /// <summary>The reported firmware is absent, unparseable, or older than the minimum.</summary>
    FirmwareVersion,

    /// <summary>The board variant is not on the feature's allow-list.</summary>
    Board,

    /// <summary>The device lacks hardware the feature drives.</summary>
    Hardware
}

/// <summary>
/// Compares what a device said about itself with what a feature needs
/// (ADR 0001, docs/adr/0001-firmware-feature-gating.md). Extracted from <see cref="DaqifiDevice"/>
/// (issue #480).
/// </summary>
/// <remarks>
/// Every method takes the metadata once, so the board, its capabilities and its firmware version come
/// from the same status message.
/// </remarks>
internal static class FeatureSupport
{
    /// <summary>
    /// Evaluates every requirement for <paramref name="feature"/> and reports the first axis that
    /// failed. The single evaluation path behind both <see cref="DaqifiDevice.Supports"/> and
    /// <see cref="DaqifiDevice.EnsureSupported"/>, so the two can never disagree about whether — or
    /// why — a feature is unavailable.
    /// </summary>
    internal static SupportFailure Evaluate(DeviceMetadata metadata, DeviceFeature feature)
    {
        var requirement = DeviceFeatureRequirements.For(feature);

        if (requirement.MinVersion.HasValue
            && (!FirmwareVersion.TryParse(metadata.FirmwareVersion, out var firmware)
                || firmware < requirement.MinVersion.Value))
        {
            return SupportFailure.FirmwareVersion;
        }

        var board = metadata.DeviceType;
        if (board == DeviceType.Unknown)
        {
            return StatesItLacks(requirement.Hardware, metadata.CapabilityDocument)
                ? SupportFailure.Hardware
                : SupportFailure.None;
        }

        if (requirement.Boards.HasValue && !requirement.Boards.Value.Contains(board))
        {
            return SupportFailure.Board;
        }

        var capabilities = metadata.Capabilities;
        if (requirement.Hardware.HasFlag(HardwareRequirement.SdCard) && !capabilities.HasSdCard)
        {
            return SupportFailure.Hardware;
        }

        if (requirement.Hardware.HasFlag(HardwareRequirement.Wifi) && !capabilities.HasWifi)
        {
            return SupportFailure.Hardware;
        }

        return SupportFailure.None;
    }

    /// <summary>
    /// Whether a board of no known type says itself that it does not have the hardware. What it does not
    /// state is not known, which is no reason to refuse (ADR 0001).
    /// </summary>
    private static bool StatesItLacks(HardwareRequirement hardware, CapabilityDocument? document) =>
        document != null
        && ((hardware.HasFlag(HardwareRequirement.SdCard) && document.SdSupported == false)
            || (hardware.HasFlag(HardwareRequirement.Wifi) && document.WifiSupported == false)
            || (hardware.HasFlag(HardwareRequirement.AnalogOutput)
                && document.Channels.Count > 0
                && document.CountChannels(CapabilityChannelKind.AnalogOutput) == 0));

    /// <inheritdoc cref="DaqifiDevice.EnsureSupported"/>
    internal static void Ensure(DeviceMetadata metadata, DeviceFeature feature)
    {
        var failure = Evaluate(metadata, feature);
        if (failure == SupportFailure.None)
        {
            return;
        }

        // Report a required firmware version only when the version is what failed. A board or
        // hardware shortfall on a device whose firmware already meets the minimum would
        // otherwise produce a self-contradictory "Requires firmware >= 3.7.0; the device
        // reports '3.7.0'" — pointing the caller at an upgrade that cannot help.
        throw NotSupported(
            metadata,
            feature,
            failure == SupportFailure.FirmwareVersion
                ? DeviceFeatureRequirements.For(feature).MinVersion
                : null);
    }

    /// <inheritdoc cref="DaqifiDevice.CreateFeatureNotSupportedException"/>
    internal static FeatureNotSupportedException RefusedByFirmware(
        DeviceMetadata metadata,
        DeviceFeature feature,
        IReadOnlyList<string> rawDeviceResponse) =>
        NotSupported(metadata, feature, DeviceFeatureRequirements.For(feature).MinVersion, rawDeviceResponse);

    /// <summary>
    /// Assembles the exception, with the required version supplied by the caller so each entry
    /// point controls whether a firmware version is claimed as the cause.
    /// </summary>
    private static FeatureNotSupportedException NotSupported(
        DeviceMetadata metadata,
        DeviceFeature feature,
        FirmwareVersion? requiredVersion,
        IReadOnlyList<string>? rawDeviceResponse = null) =>
        new(
            feature,
            requiredVersion,
            metadata.FirmwareVersion,
            metadata.DeviceType == DeviceType.Unknown ? null : metadata.DeviceType,
            rawDeviceResponse);
}
