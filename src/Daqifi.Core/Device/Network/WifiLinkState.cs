namespace Daqifi.Core.Device.Network;

/// <summary>
/// What a device's WiFi link is actually doing, as reported by
/// <see cref="IWifiLinkStatusProvider.GetWifiLinkStateAsync"/> (firmware v3.9.0+,
/// <c>SYSTem:COMMunicate:LAN:CONnected?</c>).
/// </summary>
/// <remarks>
/// This is the live state, not the configuration: after
/// <see cref="INetworkConfigurable.UpdateNetworkConfigurationAsync"/> applies new settings, it is
/// how a caller confirms the device actually joined (or started) the network instead of guessing
/// from elapsed time.
/// </remarks>
public enum WifiLinkState
{
    /// <summary>
    /// The WiFi link cannot be reported because WiFi is disabled or the device is in standby. The
    /// device answers SCPI error <c>-200</c> rather than a state. Power the device up
    /// (<c>SYSTem:POWer:STATe 1</c>) and enable the LAN interface before polling again; this is
    /// not a fault.
    /// </summary>
    Unavailable = 0,

    /// <summary>
    /// The WiFi module is still being brought up — normal for a couple of seconds after power-up
    /// or after new settings are applied. Expect it to clear; poll again. Firmware mnemonic
    /// <c>INIT</c>.
    /// </summary>
    Initializing = 1,

    /// <summary>
    /// The WiFi module failed to initialise, so no network is running. Firmware from 3.10.0 on
    /// resets the module and tries again, so this can clear on its own; older firmware needs a
    /// reset. Firmware mnemonic <c>INITFAULT</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Firmware from 3.10.0 on waits 2 s before the first retry and doubles the wait each time, up
    /// to 60 s, until a start-up succeeds. The state stays <see cref="InitializationFault"/>
    /// through the waits and reads <see cref="Initializing"/> while a retry runs, so poll again. A
    /// fault that persists for several minutes points to a module that cannot start, for example
    /// one with blank or mismatched WiFi firmware: reflash it.
    /// </para>
    /// <para>
    /// It retries only while WiFi is enabled. When the start-up failed with WiFi disabled, applying
    /// settings that enable WiFi does not recover it; reboot the device
    /// (daqifi-nyquist-firmware #1609).
    /// </para>
    /// <para>
    /// Do not start a WiFi module update while the state is <see cref="InitializationFault"/> or
    /// <see cref="Initializing"/>: one that meets a retry can fail, and the device then needs a
    /// reboot (daqifi-nyquist-firmware #1610).
    /// </para>
    /// </remarks>
    InitializationFault = 2,

    /// <summary>
    /// The radio is up but has no link: a device joining an existing network has not associated
    /// with it yet, or a self-hosted access point has not finished starting. Firmware mnemonic
    /// <c>NOLINK</c>.
    /// </summary>
    NoLink = 3,

    /// <summary>
    /// The device's self-hosted access point is up and beaconing, with nobody connected to it.
    /// Unlike <see cref="NoLink"/>, this confirms the module is live without needing a peer.
    /// Firmware mnemonic <c>APIDLE</c>.
    /// </summary>
    AccessPointIdle = 4,

    /// <summary>
    /// A peer is attached: the device has associated with an existing network, or a station has
    /// joined its self-hosted access point. Firmware mnemonic <c>CONNECTED</c>.
    /// </summary>
    /// <remarks>
    /// The firmware latches this from association events rather than measuring it live, and it
    /// documents a path (an in-place access-point restart) that can leave it reported after the
    /// peer has gone (daqifi-nyquist-firmware #1060). Treat it as "a peer attached", not as proof
    /// that one is attached right now.
    /// </remarks>
    Connected = 5
}
