using Daqifi.Core.Firmware;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Daqifi.Core.Device;

/// <summary>
/// Physical hardware a <see cref="DeviceFeature"/> requires the device to have, independent of
/// firmware version. Evaluated against <see cref="DeviceMetadata.Capabilities"/>, which is
/// derived from the board variant by <see cref="DeviceCapabilities.FromDeviceType"/>.
/// </summary>
[Flags]
internal enum HardwareRequirement
{
    /// <summary>No hardware requirement beyond being a DAQiFi device.</summary>
    None = 0,

    /// <summary>Requires an SD card slot (<see cref="DeviceCapabilities.HasSdCard"/>).</summary>
    SdCard = 1 << 0,

    /// <summary>Requires WiFi connectivity (<see cref="DeviceCapabilities.HasWifi"/>).</summary>
    Wifi = 1 << 1,

    /// <summary>
    /// Requires analog outputs. Of the Nyquist boards only the Nyquist 3 has them, which
    /// <see cref="FeatureRequirement.Boards"/> says; this is for a custom board, which states them in
    /// its capability document.
    /// </summary>
    AnalogOutput = 1 << 2
}

/// <summary>
/// What a device must satisfy to support one <see cref="DeviceFeature"/>: a minimum firmware
/// version, a board-variant allow-list, and/or physical hardware. A <c>null</c> version or
/// board list means that axis places no constraint on the feature.
/// </summary>
/// <param name="MinVersion">
/// Minimum firmware version, or <c>null</c> when the feature is not version-gated. Compared
/// against the device's reported version with <see cref="FirmwareVersion.TryParse"/>; an
/// absent or unparseable version fails the check (see <see cref="DaqifiDevice.Supports"/>).
/// </param>
/// <param name="Boards">
/// Board variants that have the feature, or <c>null</c> when every board does. Immutable: the
/// table hands the same instance to every caller, so a mutable array here would let any
/// friend-assembly code silently re-gate the feature process-wide.
/// </param>
/// <param name="Hardware">Physical hardware the feature drives.</param>
internal readonly record struct FeatureRequirement(
    FirmwareVersion? MinVersion,
    ImmutableArray<DeviceType>? Boards,
    HardwareRequirement Hardware);

/// <summary>
/// The <see cref="DeviceFeature"/> → <see cref="FeatureRequirement"/> table behind
/// <see cref="DaqifiDevice.Supports"/> (ADR 0001, docs/adr/0001-firmware-feature-gating.md).
/// Sourced from the firmware audit table in that ADR; when daqifi-core starts consuming a new
/// firmware-gated command, its <see cref="DeviceFeature"/> member and its entry here are added
/// together — <see cref="For"/> throws for a member with no entry, and
/// <c>DeviceFeatureRequirementsTests</c> asserts the table stays exhaustive.
/// </summary>
internal static class DeviceFeatureRequirements
{
    /// <summary>
    /// Minimum firmware for SD-card access (file transfer and the storage-space query) over a
    /// WiFi/TCP connection: <b>v3.10.1</b>, i.e. anything newer than v3.10.0. Two firmware
    /// histories set it:
    /// <list type="bullet">
    /// <item>Firmware <c>#598/#599</c> (first released v3.7.0) route the SD reply to the
    /// requesting interface; before that the SD card and WiFi contend for the shared SPI bus.</item>
    /// <item>On every release up to and including v3.9.1, a WiFi <c>SYSTem:STORage:SD:LISt?</c>
    /// reply can be cut short (~640 bytes, mid-line), and within minutes the board stops
    /// accepting TCP connections until its power state is cycled (daqifi-app <c>#857</c>;
    /// firmware <c>#1380</c>, <c>#881</c>). v3.10.0 fixes one cause of a WiFi side that goes silent
    /// (firmware <c>#1259</c>), but no soak has confirmed it, nothing in it is known to fix the cut
    /// listing, and both issues are still open. So is <c>#1234</c>, a WiFi control session that
    /// stalls while SD is logging (#1236).</item>
    /// </list>
    /// This is "newer than the last version not confirmed to be safe", not a known-good version. Set
    /// it to the first release that is confirmed. When another release ships before that, move this
    /// past it: the comparison alone lets every newer version through.
    /// </summary>
    internal static readonly FirmwareVersion SdOverWifiMinFirmware = new(3, 10, 1, 0, null, 0);

    /// <summary>
    /// Minimum firmware for the capability document (<c>CONFigure:CAPabilities:JSON?</c> /
    /// <c>:APIVersion?</c>), first released in v3.5.0 (firmware #327/#343).
    /// </summary>
    internal static readonly FirmwareVersion CapabilityDocumentMinFirmware = new(3, 5, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware that appends the end-of-listing marker to
    /// <c>SYSTem:STORage:SD:LISt?</c> (<c>__END_OF_LIST__ &lt;status&gt;</c>, firmware
    /// <c>#794</c>/<c>#796</c>), first released in <b>v3.8.0</b>. Below this version a listing
    /// simply stops, so its absence says nothing; at or above it, its absence means the walk did
    /// not finish.
    /// </summary>
    internal static readonly FirmwareVersion SdListingEndMarkerMinFirmware = new(3, 8, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware for <c>SYSTem:STORage:SD:ABORt</c>, first released in <b>v3.5.0</b>. Older
    /// firmware answers it with <c>-113</c> (undefined header).
    /// </summary>
    internal static readonly FirmwareVersion SdTransferAbortMinFirmware = new(3, 5, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware that refuses an SD card log with the name of a file on the card and takes the
    /// permission to replace it (firmware <c>#1124</c>), first released in <b>v3.10.0</b>.
    /// </summary>
    internal static readonly FirmwareVersion SdLogOverwriteProtectionMinFirmware = new(3, 10, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware whose capability document advertises the PWM frequency floor it actually
    /// enforces (<c>features.pwm.min_freq_hz</c>, computed from the real peripheral clock;
    /// firmware <c>#902</c>/<c>#1244</c>), first released in <b>v3.9.0</b>. Below this version the
    /// field is a fixed 1 Hz the hardware cannot produce.
    /// </summary>
    internal static readonly FirmwareVersion PwmFrequencyFloorMinFirmware = new(3, 9, 0, 0, null, 0);
    /// <summary>
    /// Minimum firmware for CRC-protected SD writes (<c>SYSTem:STORage:SD:PROTect</c>, firmware
    /// <c>#1217</c>/<c>#1228</c>), first released in <b>v3.9.0</b>. Older firmware answers the
    /// command with <c>-113</c> (undefined header).
    /// </summary>
    internal static readonly FirmwareVersion SdCardCrcProtectionMinFirmware = new(3, 9, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware for <c>SYSTem:IDENtify</c> / <c>SYSTem:IDENtify?</c> (firmware
    /// <c>#1220</c>), first released in <b>v3.9.0</b>. Older firmware answers either with
    /// <c>-113</c> "Undefined header".
    /// </summary>
    internal static readonly FirmwareVersion IdentifyMinFirmware = new(3, 9, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware for the live WiFi status queries (<c>SYSTem:COMMunicate:LAN:CONnected?</c>
    /// and <c>SYSTem:COMMunicate:LAN:NETType? 1</c>, firmware <c>#951</c>/<c>#1186</c>), first
    /// released in <b>v3.9.0</b>. Below it <c>CONnected?</c> is an undefined header, and
    /// <c>NETType? 1</c> answers the <em>staged</em> mode before rejecting the argument.
    /// </summary>
    internal static readonly FirmwareVersion WifiLinkStatusMinFirmware = new(3, 9, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware that queues a SCPI error when <c>SYSTem:STORage:SD:GET</c> cannot open
    /// its file (<c>-256</c>, <c>-257</c> or <c>-250</c>; firmware <c>#914</c>, PR <c>#1106</c>),
    /// first released in <b>v3.9.0</b>. Below it an open failure leaves the error queue reading
    /// "No error", exactly as a genuinely empty file does.
    /// </summary>
    internal static readonly FirmwareVersion SdGetOpenFailureErrorMinFirmware = new(3, 9, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware that answers <c>SYSTem:STReam:START?</c> with the stored streaming rate
    /// (firmware <c>#1007</c>/<c>#1014</c>), first released in <b>v3.9.0</b>. Below this version
    /// the query is an undefined header.
    /// </summary>
    internal static readonly FirmwareVersion StoredStreamingRateQueryMinFirmware = new(3, 9, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware that refuses the stream format, the stream interface and the digital port
    /// enable while it streams, first released in <b>v3.9.0</b> (the first two in v3.8.0). Older
    /// firmware takes them in the middle of a stream or of an SD log, also from another client. The
    /// analog enable mask is refused by all supported firmware.
    /// </summary>
    internal static readonly FirmwareVersion SettingsRefusedDuringStreamMinFirmware = new(3, 9, 0, 0, null, 0);

    /// <summary>
    /// Minimum firmware for the pulse counters and signal measurements (<c>DIO:COUNter:*</c>,
    /// <c>DIO:MEASure:*</c>; firmware <c>#666</c>/<c>#667</c>), first released in <b>v3.8.0</b>. Older
    /// firmware answers them with <c>-113</c> (undefined header).
    /// </summary>
    internal static readonly FirmwareVersion PulseMeasurementMinFirmware = new(3, 8, 0, 0, null, 0);

    private static readonly ImmutableArray<DeviceType> Nyquist3Only =
        ImmutableArray.Create(DeviceType.Nyquist3);

    private static readonly IReadOnlyDictionary<DeviceFeature, FeatureRequirement> Table =
        new Dictionary<DeviceFeature, FeatureRequirement>
        {
            // Board-gated, not version-gated: the DAC commands shipped in v3.2.0 (below the
            // floor) but the firmware rejects them on any board that isn't NQ3.
            [DeviceFeature.AnalogOutput] = new(
                MinVersion: null,
                Boards: Nyquist3Only,
                Hardware: HardwareRequirement.AnalogOutput),

            // Introduced in v3.4.6b1, below the floor, so this entry is a backstop against
            // below-floor devices only. It reports the floor — not v3.4.6b1 — as the required
            // version, since the floor is what daqifi-core actually guarantees.
            [DeviceFeature.SdStorageQuery] = new(
                MinVersion: DaqifiDevice.MinimumSupportedFirmware,
                Boards: null,
                Hardware: HardwareRequirement.SdCard),

            [DeviceFeature.CapabilityDocument] = new(
                MinVersion: CapabilityDocumentMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.None),

            // The first above-floor gate (ADR 0001's trigger for building this table).
            [DeviceFeature.SdFileTransferOverWifi] = new(
                MinVersion: SdOverWifiMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.SdCard | HardwareRequirement.Wifi),

            // Not a "may I send this?" gate like the rest of the table — the listing query goes
            // out either way. It answers "may I believe a reply that carries no marker?", so an
            // unparseable or absent firmware version resolves to not-supported, which is the
            // same direction the other entries fail in and the safe one here: the pre-#794
            // reading, where a missing marker is the norm and is not treated as a short walk.
            [DeviceFeature.SdListingEndMarker] = new(
                MinVersion: SdListingEndMarkerMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.SdCard),

            // Also a "may I believe this value?" gate. An absent or unparseable version resolves
            // to not-supported, which keeps the fixed MinimumPwmFrequencyHz floor — the reading that
            // is correct for every firmware before v3.9.0.
            [DeviceFeature.PwmFrequencyFloor] = new(
                MinVersion: PwmFrequencyFloorMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.None),

            [DeviceFeature.Identify] = new(
                MinVersion: IdentifyMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.None),

            [DeviceFeature.WifiLinkStatus] = new(
                MinVersion: WifiLinkStatusMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.Wifi),

            // Another reply-reading gate. Below it the error queue never says why an SD:GET came
            // back empty, so reading it would cost an exchange and tell Core nothing; an
            // unparseable version takes that same pre-#914 reading.
            [DeviceFeature.SdGetOpenFailureError] = new(
                MinVersion: SdGetOpenFailureErrorMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.SdCard),

            [DeviceFeature.StoredSampleRateQuery] = new(
                MinVersion: StoredStreamingRateQueryMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.None),

            [DeviceFeature.SdCardCrcProtection] = new(
                MinVersion: SdCardCrcProtectionMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.SdCard),

            [DeviceFeature.SdTransferAbort] = new(
                MinVersion: SdTransferAbortMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.SdCard),

            [DeviceFeature.PulseMeasurement] = new(
                MinVersion: PulseMeasurementMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.None),

            // An absent or unparseable version resolves to not-supported, which is the safe side: Core
            // then looks for the file itself.
            [DeviceFeature.SdLogOverwriteProtection] = new(
                MinVersion: SdLogOverwriteProtectionMinFirmware,
                Boards: null,
                Hardware: HardwareRequirement.SdCard)
        };

    /// <summary>
    /// Gets the requirement for <paramref name="feature"/>.
    /// </summary>
    /// <param name="feature">The feature to look up.</param>
    /// <returns>The feature's <see cref="FeatureRequirement"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="feature"/> has no table entry. This is a programming error
    /// — a new <see cref="DeviceFeature"/> member added without its requirement — and throws
    /// rather than defaulting, so the omission can't silently mis-gate the feature in either
    /// direction.
    /// </exception>
    internal static FeatureRequirement For(DeviceFeature feature)
    {
        if (!Table.TryGetValue(feature, out var requirement))
        {
            throw new ArgumentOutOfRangeException(
                nameof(feature),
                feature,
                $"No feature requirement is defined for '{feature}'. Add an entry to {nameof(DeviceFeatureRequirements)}.");
        }

        return requirement;
    }

    /// <summary>
    /// Gets the features that have a table entry. Used by tests to assert the table covers
    /// every <see cref="DeviceFeature"/> member.
    /// </summary>
    internal static IEnumerable<DeviceFeature> DefinedFeatures => Table.Keys;
}
