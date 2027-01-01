namespace Daqifi.Core.Device;

/// <summary>
/// Identifies a firmware- or hardware-gated capability that a device may or may not
/// support, carried by <see cref="FeatureNotSupportedException"/> (ADR 0001,
/// docs/adr/0001-firmware-feature-gating.md). New members are added only when
/// daqifi-core starts consuming a command that some supported device might lack.
/// </summary>
/// <remarks>
/// The values start at 1, so a <see cref="DeviceFeature"/> that was never set names no feature and is
/// rejected rather than being read as the first one.
/// </remarks>
public enum DeviceFeature
{
    /// <summary>
    /// Analog output (<c>SOURce:VOLTage:LEVel</c> / <c>CONFigure:DAC:*</c>). Board-gated:
    /// Nyquist3 only.
    /// </summary>
    AnalogOutput = 1,

    /// <summary>
    /// SD card storage capacity query (<c>SYSTem:STORage:SD:SPACe?</c>). Introduced in
    /// firmware v3.4.6b1 — below the <see cref="DaqifiDevice.MinimumSupportedFirmware"/> floor,
    /// so every supported device already has it. The typed-exception backstop only fires
    /// against below-floor devices, and reports <see cref="DaqifiDevice.MinimumSupportedFirmware"/>
    /// (not v3.4.6b1) as the required version, since that floor — not the command's original
    /// introduction version — is what daqifi-core actually guarantees.
    /// </summary>
    SdStorageQuery = 2,

    /// <summary>
    /// Capability document query (<c>CONFigure:CAPabilities:JSON?</c> /
    /// <c>:APIVersion?</c>). Firmware-gated: requires firmware &gt;= v3.5.0.
    /// </summary>
    CapabilityDocument = 3,

    /// <summary>
    /// SD-card access over a WiFi/TCP connection instead of USB — file transfer
    /// (<c>SYSTem:STORage:SD:LIST?</c> / <c>:GET</c> / <c>:DELete</c>) and the storage-space
    /// query (<c>SYSTem:STORage:SD:SPACe?</c>), all of which drive the SD card while WiFi is
    /// active. Before firmware v3.7.0 the SD card and the WiFi module contended for the shared
    /// SPI bus, so these were USB-only; firmware <c>#598/#599</c> disable the enable-level SPI
    /// mutex (the Harmony SPI driver arbitrates transactions) and route the SD reply to the
    /// requesting interface (first released in v3.7.0). On every release up to and including
    /// v3.9.1, though, a WiFi listing can be cut short and leave the board refusing TCP
    /// connections until its power state is cycled (firmware <c>#1380</c>/<c>#881</c>), and
    /// v3.10.0 is not confirmed to be free of it, so Core requires firmware <b>newer than v3.10.0</b>; requires SD
    /// and WiFi hardware. Over USB
    /// these operations are available on all SD-capable firmware and are not gated — a UI can
    /// call <see cref="IDevice.Supports"/> with this feature to tell the user to connect by USB
    /// before it tries.
    /// </summary>
    SdFileTransferOverWifi = 4,

    /// <summary>
    /// The end-of-listing marker on <c>SYSTem:STORage:SD:LISt?</c> (<c>__END_OF_LIST__</c>
    /// followed by <c>OK</c>, <c>INCOMPLETE</c> or <c>FAILED</c>). Firmware-gated: introduced by
    /// firmware <c>#794</c>/<c>#796</c> and first released in <b>v3.8.0</b>; requires SD
    /// hardware.
    /// </summary>
    /// <remarks>
    /// Unlike its siblings this gate does not decide whether to send a command — the listing
    /// query is sent either way — it decides how much a reply can be trusted. On firmware that
    /// emits the marker, a listing that arrives without one did not finish, so Core raises
    /// <see cref="SdCard.SdCardListIncompleteException"/> rather than reporting the entries it
    /// did get as the whole card (closes #887). On older firmware a missing marker is simply
    /// the norm and carries no such information.
    /// </remarks>
    SdListingEndMarker = 5,

    /// <summary>
    /// A truthful PWM frequency floor in the capability document
    /// (<c>channels[].features.pwm.min_freq_hz</c>). Firmware-gated: the firmware computes it
    /// from the peripheral clock the unit actually runs at and refuses <c>DIO:PWM:FREQ</c>
    /// below it, both from firmware <c>#902</c>/<c>#1244</c>, first released in <b>v3.9.0</b>.
    /// </summary>
    /// <remarks>
    /// Like <see cref="SdListingEndMarker"/>, this does not decide whether to send a command; it
    /// decides whether a value the device reports can be believed. Earlier firmware advertises
    /// a fixed 1 Hz that the hardware cannot produce, so there Core keeps
    /// <see cref="DaqifiStreamingDevice.MinimumPwmFrequencyHz"/> as the floor. See
    /// <see cref="IStreamingDevice.PwmFrequencyFloorHz"/>.
    /// </remarks>
    PwmFrequencyFloor = 6,

    /// <summary>
    /// Flashing both LEDs so the physical board can be picked out (<c>SYSTem:IDENtify</c> /
    /// <c>SYSTem:IDENtify?</c>). Firmware-gated: introduced by firmware <c>#1220</c> and first
    /// released in <b>v3.9.0</b>; every board has the LEDs.
    /// </summary>
    Identify = 7,

    /// <summary>
    /// The live WiFi status queries behind <see cref="Network.IWifiLinkStatusProvider"/>: the link
    /// state (<c>SYSTem:COMMunicate:LAN:CONnected?</c>, firmware <c>#951</c>/<c>#1044</c>) and the
    /// active — rather than staged — WiFi mode (<c>SYSTem:COMMunicate:LAN:NETType? 1</c>, firmware
    /// <c>#1186</c>/<c>#1193</c>). Firmware-gated: first released in <b>v3.9.0</b>; requires WiFi
    /// hardware.
    /// </summary>
    WifiLinkStatus = 8,

    /// <summary>
    /// The SCPI error an <c>SYSTem:STORage:SD:GET</c> leaves behind when the device cannot open
    /// the file: <c>-256</c> "File name not found", <c>-257</c> "File name error" or <c>-250</c>
    /// "Mass storage error", queued on the transport that asked and readable with
    /// <c>SYSTem:ERRor?</c>. Firmware-gated: introduced by firmware <c>#914</c> (PR
    /// <c>#1106</c>) and first released in <b>v3.9.0</b>; requires SD hardware.
    /// </summary>
    /// <remarks>
    /// Like <see cref="SdListingEndMarker"/>, this gate decides how to read a reply, not
    /// whether to send a command. An open failure still ends the reply with a bare
    /// <c>__END_OF_FILE__</c>, so on the wire it looks exactly like an empty file. On firmware
    /// that queues the error, Core reads the error queue after an empty download and raises
    /// <see cref="SdCard.SdCardFileNotFoundException"/> or
    /// <see cref="SdCard.SdCardFilesystemException"/> instead of reporting an empty file. Older
    /// firmware queues nothing, so the error queue holds no answer and is not read.
    /// </remarks>
    SdGetOpenFailureError = 9,

    /// <summary>
    /// The stored streaming rate readback (<c>SYSTem:STReam:START?</c>), which answers the rate
    /// the device will stream at — the last one a start set, which a stop deliberately does not
    /// revert, or the 1 Hz boot default before any start. Firmware-gated: introduced by firmware
    /// <c>#1007</c>/<c>#1014</c> and first released in <b>v3.9.0</b>.
    /// </summary>
    /// <remarks>
    /// Core asks it during the capability read so that
    /// <see cref="DaqifiStreamingDevice.SampleRateHz"/> reports the device's rate rather
    /// than Core's own default, for as long as no rate has been chosen on this device object. The
    /// 1 Hz boot placeholder is not adopted. Below v3.9.0 the query is not sent and the default
    /// stands.
    /// </remarks>
    StoredSampleRateQuery = 10,

    /// <summary>
    /// CRC-protected SD card writes (<c>SYSTem:STORage:SD:PROTect</c>), set and read by
    /// <see cref="SdCard.ISdCardOperations.SetSdCardCrcProtectionAsync"/> and
    /// <see cref="SdCard.ISdCardOperations.GetSdCardCrcProtectionAsync"/>. Firmware-gated:
    /// introduced by firmware <c>#1217</c>/<c>#1228</c> and first released in <b>v3.9.0</b>;
    /// requires SD hardware.
    /// </summary>
    SdCardCrcProtection = 11,

    /// <summary>
    /// Stopping a file the device is sending (<c>SYSTem:STORage:SD:ABORt</c>). Firmware-gated:
    /// first released in <b>v3.5.0</b>; requires SD hardware.
    /// </summary>
    /// <remarks>
    /// Core sends it over USB when a download ends before the file does, such as on a cancellation.
    /// Without it the device sends the file to its end, and the next operation waits for that.
    /// </remarks>
    SdTransferAbort = 12,

    /// <summary>
    /// Pulse counters and signal measurements on the digital terminals (<c>DIO:COUNter:*</c> and
    /// <c>DIO:MEASure:*</c>), behind <see cref="IPulseMeasurement"/>. Firmware-gated: introduced by
    /// firmware <c>#666</c>/<c>#667</c> and first released in <b>v3.8.0</b>; every board has them.
    /// </summary>
    PulseMeasurement = 13,

    /// <summary>
    /// The device refuses to start an SD card log with the name of a file that is on the card, unless
    /// the name came with the permission to replace it (<c>SYSTem:STORage:SD:FILE "name",1</c>).
    /// Firmware-gated: introduced by firmware <c>#1124</c> and first released in <b>v3.10.0</b>;
    /// requires SD hardware.
    /// </summary>
    /// <remarks>
    /// Older firmware empties the file and says nothing. There Core looks for the file on the card
    /// itself before it starts a log, and does not send the permission, which that firmware refuses.
    /// </remarks>
    SdLogOverwriteProtection = 14
}
