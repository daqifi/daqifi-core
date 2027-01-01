using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;

namespace Daqifi.Core.Firmware;

/// <summary>
/// Configuration options for <see cref="FirmwareUpdateService"/>.
/// </summary>
public sealed class FirmwareUpdateServiceOptions
{
    /// <summary>
    /// DAQiFi PIC32 bootloader USB vendor identifier.
    /// </summary>
    public int BootloaderVendorId { get; set; } = DaqifiUsbIds.VendorId;

    /// <summary>
    /// DAQiFi PIC32 bootloader USB product identifier.
    /// </summary>
    public int BootloaderProductId { get; set; } = DaqifiUsbIds.BootloaderProductId;

    /// <summary>
    /// Poll interval used while waiting for bootloader and serial re-enumeration.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Timeout for the <see cref="FirmwareUpdateState.PreparingDevice"/> state. The WiFi module
    /// update confirms the USB-to-WINC bridge inside this state, so it has to cover
    /// <see cref="WifiBridgeConfirmationTimeout"/> plus the waits before the apply; the default
    /// leaves room for both.
    /// </summary>
    public TimeSpan PreparingDeviceTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Timeout for the <see cref="FirmwareUpdateState.WaitingForBootloader"/> state.
    /// </summary>
    public TimeSpan WaitingForBootloaderTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Timeout for the <see cref="FirmwareUpdateState.Connecting"/> state.
    /// </summary>
    public TimeSpan ConnectingTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Timeout for the <see cref="FirmwareUpdateState.ErasingFlash"/> state.
    /// </summary>
    public TimeSpan ErasingFlashTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Timeout for the <see cref="FirmwareUpdateState.Programming"/> state.
    /// </summary>
    public TimeSpan ProgrammingTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Timeout for the <see cref="FirmwareUpdateState.Verifying"/> state.
    /// </summary>
    public TimeSpan VerifyingTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Timeout for the <see cref="FirmwareUpdateState.JumpingToApplication"/> state.
    /// </summary>
    public TimeSpan JumpingToApplicationTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Timeout used for individual bootloader read operations. Defaults to 30 s: the PIC32
    /// bootloader can take more than 10 s to answer a late erase or a bank finalize. Writes use the
    /// transport's own <see cref="Communication.Transport.IHidTransport.WriteTimeout"/>, so build the
    /// transport with <see cref="Communication.Transport.HidTransport.ForPic32Bootloader()"/> to give
    /// writes the same window.
    /// </summary>
    public TimeSpan BootloaderResponseTimeout { get; set; } = Communication.Transport.HidTransport.Pic32BootloaderTimeout;

    /// <summary>
    /// Delay after sending SCPI FORCEBOOT before disconnecting serial.
    /// </summary>
    public TimeSpan PostForceBootDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// Delay between <c>SYSTem:COMMUnicate:LAN:FWUpdate</c> (which only *requests* WiFi
    /// firmware-update mode) and the <c>SYSTem:COMMunicate:LAN:APPLY</c> that acts on the request
    /// and takes the device into the USB-to-WINC bridge. The managed-connection twin of the pause
    /// <see cref="WifiBridgeActivator"/> keeps between the same two commands on a raw serial port:
    /// the firmware sets the request flag in its SCPI handler and its WiFi manager reads it on the
    /// next REINIT, so the two commands are paced rather than written back to back. See
    /// <see cref="PostWifiBridgeEntryDelay"/> for the wait that follows the apply.
    /// </summary>
    public TimeSpan PostWifiFirmwareModeDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The pace of the WiFi bridge confirmation: how long the update waits between one
    /// <c>SYSTem:COMMunicate:LAN:APPLY</c> the device refused and the next, and between two checks
    /// of whether the device's console still answers. Entering the USB-to-WINC bridge is a
    /// device-side mode transition, not an instantaneous one, and a board that cannot reach its
    /// access point defers it by up to its station retry backoff (about 30 seconds). The update
    /// therefore reads the device back instead of guessing: it reads <c>SYSTem:ERRor?</c> after
    /// each apply, sends the apply again while the answer is <c>-200</c>, and then waits for the
    /// console to go quiet, which is the only sign the bridge is up. See
    /// <see cref="WifiBridgeConfirmationTimeout"/> for the budget. Set to
    /// <see cref="TimeSpan.Zero"/> to check without pausing (e.g. unit tests).
    /// <para>
    /// A device that cannot answer that query (a custom <see cref="Device.IStreamingDevice"/>
    /// rather than a <see cref="Device.DaqifiStreamingDevice"/>) cannot be read back. For it this
    /// stays what it was before the confirmation existed: a fixed wait after the apply and before
    /// the disconnect, spent inside the <see cref="FirmwareUpdateState.PreparingDevice"/> step, and
    /// spent once more by failure recovery when an update fails or is canceled inside that window,
    /// so the queued transition lands before the recovery <c>LAN:APPLY</c> goes out.
    /// </para>
    /// </summary>
    public TimeSpan PostWifiBridgeEntryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the WiFi module update keeps trying to confirm the USB-to-WINC bridge before it
    /// gives up. Covers both directions: entering the bridge before the flash (the device must
    /// accept a <c>LAN:APPLY</c> and then stop answering its console), and leaving it again after
    /// a failed or canceled update (the device must accept the exit and answer again). The default
    /// is longer than the longest deferral the firmware applies to the entry, its 30-second station
    /// retry backoff.
    /// <para>
    /// When the entry is not confirmed in time the update fails in
    /// <see cref="FirmwareUpdateState.PreparingDevice"/> without starting the flash tool, and the
    /// device is rebooted to clear its pending update request. The entry is spent inside
    /// <see cref="PreparingDeviceTimeout"/>, so a host that lengthens this must raise that budget
    /// too. A failed update can spend this budget twice in recovery (once to see whether a late
    /// bridge came up, once to leave it); when the exit cannot be confirmed in time, recovery logs
    /// that the device needs a power cycle. Unused for a device that cannot answer
    /// <c>SYSTem:ERRor?</c>; see <see cref="PostWifiBridgeEntryDelay"/>.
    /// </para>
    /// </summary>
    public TimeSpan WifiBridgeConfirmationTimeout { get; set; } = TimeSpan.FromSeconds(40);

    /// <summary>
    /// How long one console check of the WiFi bridge confirmation waits for the reply to its
    /// <c>SYSTem:ERRor?</c>. A device that is not bridged answers in milliseconds, so a check that
    /// gets nothing in this time counts as a quiet console. Internal so unit tests can shorten it.
    /// </summary>
    internal TimeSpan WifiConsoleProbeTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Delay after the managed serial connection is disconnected (entering WiFi update mode)
    /// and before the external WINC flash tool is launched. The OS does not free the USB-CDC
    /// COM handle the instant the device's serial connection is disconnected; without this pause
    /// the flash tool tries to open the port before it is released, fails to open it,
    /// and exits within ~1s producing no programming output — which the output-based success
    /// verification (see <see cref="WifiFlashSuccessMarker"/>) then correctly reports as a
    /// failure. Set to <see cref="TimeSpan.Zero"/> to skip the wait (e.g. unit tests, or
    /// transports that release the port synchronously).
    /// </summary>
    public TimeSpan PostWifiDisconnectPortReleaseDelay { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Delay before attempting to reconnect serial after WiFi tool execution.
    /// </summary>
    public TimeSpan PostWifiReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Delay after <see cref="Communication.Producers.ScpiMessageProducer.SetUsbTransparencyMode"/>
    /// <c>0</c> and before the LAN command that follows it. Applies to both the successful
    /// post-flash restore (<c>LAN:ENAbled</c> / <c>APPLY</c> / <c>SAVE</c>) and the failure-path
    /// bridge exit (<c>LAN:APPLY</c> only). Leaving the USB-to-WINC transparent bridge is a
    /// device-side mode transition, not an instantaneous one: until the SCPI console path is
    /// re-established, bytes arriving on the port are still forwarded to the WINC as raw data, so
    /// a LAN command sent too soon is swallowed by the bridge. The failure-path wait does not
    /// observe the caller token — that token is already cancelled when a flash is cancelled, and
    /// cancelling the settle would skip the exit.
    /// <see cref="WifiBridgeActivator.DeactivateAsync(string, System.Threading.CancellationToken)"/>
    /// paces the same transition over a raw serial port; this is the managed-connection equivalent
    /// and defaults to that pace. Set to <see cref="TimeSpan.Zero"/> to skip the wait (e.g. unit
    /// tests).
    /// </summary>
    public TimeSpan PostUsbTransparentModeExitDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Delay observed at the WINC "Power cycle WINC and set to bootloader mode" prompt before the
    /// empty continue line is sent to the flash tool. Gives the WiFi firmware time to finish its
    /// bridge-mode initialization — especially after <see cref="WifiBridgeActivationCallback"/>
    /// fires — before the tool issues its first serial bridge query. Set to
    /// <see cref="TimeSpan.Zero"/> to respond immediately.
    /// </summary>
    public TimeSpan WifiBootPromptResponseDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Optional callback awaited when the WINC "Power cycle WINC" prompt is detected, before the
    /// <see cref="WifiBootPromptResponseDelay"/> wait; the flash tool stays parked at its prompt
    /// until the returned task completes. Intended for the host to open a
    /// raw serial port and send the bridge-activation commands (LAN:FWUpdate / LAN:APPLY) that
    /// trigger the device's bridge-mode state machine immediately before the tool starts
    /// programming. No longer required to get into the bridge at all: prep now sends the
    /// <c>LAN:APPLY</c> that enters it (#853), so a callback that re-sends the pair bounces an
    /// already-up bridge — the firmware's REINIT tears the bridge down and the preserved request
    /// flag brings it straight back, which is what
    /// <see cref="WifiBootPromptResponseDelay"/> then waits out. Leave it unset unless the board
    /// genuinely needs that bounce at the prompt. Kept injectable so the raw-serial specifics stay in the host while Core owns
    /// the flash lifecycle, prompt detection, and response timing. Exceptions from the callback are
    /// logged and swallowed — they must not abort the flash.
    /// <para>
    /// The token is the flash run's own: it is signalled when the run is canceled or times out, and
    /// the callback must observe it, because the run cannot finish unwinding until the callback
    /// returns. <see cref="WifiBridgeActivator.ActivateAsync(string, System.Threading.CancellationToken)"/>
    /// does.
    /// </para>
    /// </summary>
    public Func<CancellationToken, Task>? WifiBridgeActivationCallback { get; set; }

    /// <summary>
    /// Sends the WiFi bridge exit on a raw serial port. The failed-update recovery uses it when the
    /// device never reconnects (#1114). Internal so unit tests can observe the call without
    /// opening a real serial port.
    /// </summary>
    internal Func<string, CancellationToken, Task> RawWifiBridgeExit { get; set; } = WifiBridgeActivator.DeactivateAsync;

    /// <summary>
    /// Total attempts (initial + retries) for the external WINC flash process when an attempt fails
    /// with a transient bridge-init failure (e.g. "failed to read serial bridge ID query response"
    /// or "failed to initialise programming firmware"). A second attempt typically succeeds because
    /// the device has since settled into bridge mode. Must be at least 1.
    /// </summary>
    public int WifiFlashAttempts { get; set; } = 2;

    /// <summary>
    /// Delay between WINC flash retry attempts. Only consulted when <see cref="WifiFlashAttempts"/>
    /// is greater than 1.
    /// </summary>
    public TimeSpan WifiFlashRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Output line (case-insensitive substring) that the WINC flash tool emits on a fully
    /// successful program. Success is verified from the tool's own output rather than from its exit
    /// code or run duration: a genuine flash ends with "verify passed" then this marker, whereas a
    /// tool that cannot reach the WINC (e.g. because the device never released the serial port)
    /// produces none of these. Defaults to the shipped WINC Programming Tool 2.0.1 terminal line.
    /// </summary>
    public string WifiFlashSuccessMarker { get; set; } = "Operation completed successfully";

    /// <summary>
    /// Maximum HID connection attempts during bootloader connect, including the initial attempt.
    /// </summary>
    public int HidConnectRetryCount { get; set; } = 3;

    /// <summary>
    /// Delay between HID connection attempts.
    /// </summary>
    public TimeSpan HidConnectRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Maximum programming attempts per flash record, including the initial attempt.
    /// </summary>
    public int FlashWriteRetryCount { get; set; } = 3;

    /// <summary>
    /// Delay between flash record retry attempts.
    /// </summary>
    public TimeSpan FlashWriteRetryDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Timeout for the external WiFi flashing process.
    /// </summary>
    public TimeSpan WifiProcessTimeout { get; set; } = TimeSpan.FromMinutes(8);

    /// <summary>
    /// File name used when <c>firmwarePath</c> points to a directory containing WiFi tools.
    /// </summary>
    public string WifiFlashToolFileName { get; set; } = "winc_flash_tool.cmd";

    /// <summary>
    /// Whether <see cref="IFirmwareUpdateService.UpdateWifiModuleAsync"/> writes the WiFi module itself
    /// instead of running Microchip's flash tool. Off by default. It works the same on Windows, macOS and
    /// Linux, and needs no tool.
    /// </summary>
    /// <remarks>
    /// <b>Not yet tested on a real module.</b> It has been tested against a simulated one, and the image that
    /// it writes is identical to the one of Microchip's tool. Before its first write it saves the contents of
    /// the module in <see cref="WifiModuleBackupDirectory"/>. Once writing has begun, the update runs to its
    /// end even when it is canceled, because a module that is written halfway has no WiFi.
    /// </remarks>
    public bool UseBuiltInWifiModuleWriter { get; set; }

    /// <summary>
    /// The folder where the built-in writer keeps the contents of each WiFi module from before the write.
    /// When null, a folder in the user's local application data. Keep it: when a write fails, the radio
    /// calibration of the module may exist only there. A backup can hold the password of a WiFi network.
    /// </summary>
    public string? WifiModuleBackupDirectory { get; set; }

    /// <summary>
    /// Arguments template for WiFi flash tool execution.
    /// Supports the <c>{port}</c>, <c>{version}</c> and optional <c>{firmwarePath}</c> placeholders.
    /// The default WINC script-based flow discovers firmware artifacts from its working directory
    /// and therefore does not require <c>{firmwarePath}</c>, but it does need <c>/v {version}</c>
    /// to pick the release folder to flash: without it the tool exits without programming.
    /// </summary>
    /// <remarks>
    /// <c>{version}</c> is filled from <see cref="WifiUpdateOptions.FirmwareVersion"/> — pass the
    /// <see cref="WifiFirmwareDownloadResult.Version"/> of the package being flashed. While the
    /// template holds <c>{version}</c>, <see cref="IFirmwareUpdateService.UpdateWifiModuleAsync"/>
    /// refuses to start without a version rather than launch a flash that cannot program
    /// (issue #1113).
    /// </remarks>
    public string WifiFlashToolArgumentsTemplate { get; set; } = "/p {port} /d WINC1500 /v {version} /k /e /i aio /w";

    /// <summary>
    /// Optional explicit serial port override for WiFi updates.
    /// Defaults to <see cref="Device.IDevice.Name"/> when null/empty.
    /// </summary>
    public string? WifiPortOverride { get; set; }

    /// <summary>
    /// Optional callback that returns true once the device is ready to
    /// answer normal application commands after PIC32 firmware update +
    /// reconnect (closes #145). The serial transport can re-enumerate
    /// well before the application firmware is actually ready to respond
    /// to protobuf status queries — without this probe, the next steps
    /// in a downstream flow (LAN chip-info, WiFi prep) hit a half-started
    /// device and have to retry. When set, the firmware service polls
    /// the probe with bounded retry after each PIC32 reconnect; if it
    /// never returns true within <see cref="PostReconnectReadinessTimeout"/>,
    /// the update transitions to Failed with a clear timeout exception
    /// rather than silently handing back a half-ready device. When null,
    /// reconnect succeeds as soon as the serial port reopens (legacy
    /// behavior).
    /// </summary>
    public Func<IStreamingDevice, CancellationToken, Task<bool>>? PostReconnectReadinessProbe { get; set; }

    /// <summary>
    /// Wall-clock budget for the post-reconnect readiness probe. Default
    /// 30s covers a slow PIC32 boot and downstream-firmware initialization.
    /// </summary>
    /// <remarks>
    /// This budget runs INSIDE the JumpingToApplication state, so the effective
    /// upper bound is <c>JumpingToApplicationTimeout - (serial reconnect
    /// elapsed)</c>. With the defaults (45s state timeout, ~1-5s typical
    /// reconnect, 30s readiness budget) the readiness probe gets its full
    /// budget; if you raise this near or above the state timeout, the
    /// outer state-timeout will fire first and callers will see a generic
    /// JumpingToApplication timeout instead of the readiness-specific message.
    /// </remarks>
    public TimeSpan PostReconnectReadinessTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Delay between readiness-probe attempts (cancellation-aware).
    /// </summary>
    public TimeSpan PostReconnectReadinessRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Settling delay between discarding the race-winning serial handle
    /// and re-opening the port after a PIC32 reset (closes the macOS-USB-CDC
    /// shadow-handle problem). After PIC32 firmware update completes the
    /// device's USB CDC interface re-enumerates; on macOS the first
    /// SerialPort.Open() that succeeds during that window is typically a
    /// "shadow" handle — IsOpen==true but writes silently drop and reads
    /// see zero bytes. Closing and re-opening after a brief delay yields
    /// a clean kernel binding. Default 2s covers macOS-observed timing;
    /// set to TimeSpan.Zero on platforms (notably Windows) where the
    /// first open is already clean and the extra cycle is pure latency.
    /// </summary>
    public TimeSpan PostReconnectStaleHandleDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Total attempts (initial + retries) for LAN chip-info queries before
    /// the WiFi version decision falls through to "couldn't check, proceed
    /// with flash". Right after a PIC32 firmware update the application is
    /// typically up while the WiFi subsystem is still finishing startup, so
    /// the first chip-info query can transiently fail; bounded retry covers
    /// that window so callers don't unnecessarily reflash up-to-date WiFi
    /// firmware (closes #144).
    /// </summary>
    /// <remarks>
    /// Each attempt also takes up to the device implementation's own
    /// per-attempt time (<c>DaqifiStreamingDevice.GetWifiChipInfoAsync</c>:
    /// an error-queue drain, then the query and its error-queue read, about
    /// 4.25s at worst). Total wall-clock budget is therefore
    /// <c>sum(attempt durations) + (MaximumAttempts-1) * RetryDelay</c>; with the
    /// defaults, 3 attempts and 2s delays sum to ~16.75s in the worst
    /// case. The retry loop holds <c>_operationLock</c>, so use
    /// <see cref="WifiChipInfoTotalTimeout"/> to cap the actual wall-clock
    /// time independent of attempt counts.
    /// </remarks>
    public int WifiChipInfoMaximumAttempts { get; set; } = 3;

    /// <summary>
    /// Delay between LAN chip-info retry attempts (cancellation-aware).
    /// </summary>
    public TimeSpan WifiChipInfoRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Hard upper bound on wall-clock time spent in the LAN chip-info
    /// probe (including per-attempt query timeouts and retry delays).
    /// When exceeded, the loop short-circuits to ChipInfoUnavailable
    /// regardless of remaining attempts. Keeps a raised attempt count or
    /// delay from stalling firmware flows or UI status probes that hold
    /// the operation lock.
    /// </summary>
    /// <remarks>
    /// The default covers the default attempts: 3 attempts of up to 4.25s
    /// each (an error-queue drain, then the query and its error-queue read,
    /// #1162) + 2 × 2s delays is ~16.75s. It was 15s while an attempt was
    /// the query alone (2s), and before that 8s, which cut the third attempt
    /// short and reported a module that would have answered as unreadable
    /// (#1113).
    /// </remarks>
    public TimeSpan WifiChipInfoTotalTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// When true, <see cref="FirmwareUpdateService.CheckWifiFirmwareStatusAsync"/> sends
    /// <see cref="Communication.Producers.ScpiMessageProducer.TurnDeviceOn"/> and waits
    /// <see cref="PowerOnWifiModuleSettleDelay"/> before the first chip-info probe, when the
    /// device is connected. Right after a PIC32 reflash the WINC module comes back powered
    /// off, so every <c>GETChipInfo?</c> query fails, the probe reports
    /// <see cref="WifiFirmwareStatusReason.ChipInfoUnavailable"/>, and callers conservatively
    /// default to "needs flash" — producing a needless multi-minute WiFi reflash. Powering the
    /// module on first closes that gap. Defaults to <c>true</c>; set to <c>false</c> to restore
    /// the legacy behavior of probing without a preceding power-on.
    /// </summary>
    public bool PowerOnWifiModuleBeforeProbe { get; set; } = true;

    /// <summary>
    /// When true, the WiFi-update prep sequence sends
    /// <see cref="Communication.Producers.ScpiMessageProducer.TurnDeviceOn"/> and waits
    /// <see cref="PowerOnWifiModuleSettleDelay"/> before
    /// <see cref="Communication.Producers.ScpiMessageProducer.SetLanFirmwareUpdateMode"/>.
    /// The WINC module is powered off in standby and right after a PIC32 reflash, and LAN
    /// commands issued in that state are rejected (SCPI <c>-200</c>), so the update-mode flag
    /// never takes effect and the external flash tool then finds no bridge to talk to. Powering
    /// the module on first — the same order <c>daqifi-desktop</c> hand-rolls today — closes that
    /// gap. Defaults to <c>true</c>; set to <c>false</c> for consumers that have already powered
    /// the module on themselves and want the legacy prep sequence.
    /// </summary>
    public bool PowerOnWifiModuleBeforeUpdateMode { get; set; } = true;

    /// <summary>
    /// Delay after sending the WINC power-on command, giving the module time to power up before
    /// the next command reaches it. Consulted in both places Core powers the module on: before
    /// the first chip-info probe (see <see cref="PowerOnWifiModuleBeforeProbe"/>) and before the
    /// LAN firmware-update mode command (see <see cref="PowerOnWifiModuleBeforeUpdateMode"/>).
    /// Set to <see cref="TimeSpan.Zero"/> to skip the wait.
    /// </summary>
    public TimeSpan PowerOnWifiModuleSettleDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// When true, the LAN chip-info retry loop sends
    /// <see cref="Communication.Producers.ScpiMessageProducer.ApplyNetworkLan"/> once, the
    /// first time a <c>GETChipInfo?</c> probe reports SCPI <c>-200</c> (the WINC1500 state
    /// machine is not yet initialized even though <c>LAN:ENAbled? = 1</c>), then continues
    /// retrying within the existing budget. Without this, that steady-state condition (as
    /// opposed to the post-reboot transient #144 already retries for) exhausts the retry
    /// budget and reports <see cref="WifiFirmwareStatusReason.WifiNotInitialized"/>, sending
    /// callers into a needless multi-minute reflash of already-current WiFi firmware
    /// (closes #203). Sent at most once per probe to avoid repeatedly tearing down and
    /// re-initializing an already-associated WiFi link. Defaults to <c>true</c>; set to
    /// <c>false</c> to restore the legacy behavior of retrying without ever sending APPLY.
    /// </summary>
    public bool KickWifiApplyOnNotInitialized { get; set; } = true;

    /// <summary>
    /// The minimum WINC1500 firmware version DAQiFi supports. This is a firmware-contract
    /// fact rather than a tuning knob, so Core owns the value instead of leaving every
    /// consumer to hard-code its own copy.
    /// </summary>
    public static readonly FirmwareVersion DefaultMinimumSupportedWifiFirmwareVersion = new(19, 7, 7, 0, null, 0);

    /// <summary>
    /// Minimum WINC firmware version treated as supported, used to populate
    /// <see cref="WifiFirmwareStatus.MeetsMinimumSupportedVersion"/>. Defaults to
    /// <see cref="DefaultMinimumSupportedWifiFirmwareVersion"/>.
    /// </summary>
    /// <remarks>
    /// This exists because "is the module supported" and "is the module newest" are
    /// different questions, and only the first can be answered without a network. The
    /// latest-release comparison behind <see cref="WifiFirmwareStatus.IsUpToDate"/> needs a
    /// GitHub lookup; when that lookup fails (offline bench, rate limit, blocked egress)
    /// Core previously had no version opinion at all and callers defaulted to "needs
    /// flash", reflashing modules whose reported version was already fine. Comparing
    /// against this minimum keeps the check answerable offline.
    ///
    /// Raising this rejects modules Core would otherwise accept, so it is a policy
    /// decision; it is settable so a manufacturing line can raise the bar without waiting
    /// on a Core release.
    /// </remarks>
    public FirmwareVersion MinimumSupportedWifiFirmwareVersion { get; set; } = DefaultMinimumSupportedWifiFirmwareVersion;

    /// <summary>
    /// Gets the configured timeout for a given firmware update state.
    /// </summary>
    /// <param name="state">The target state.</param>
    /// <returns>The configured timeout.</returns>
    public TimeSpan GetStateTimeout(FirmwareUpdateState state)
    {
        return state switch
        {
            FirmwareUpdateState.PreparingDevice => PreparingDeviceTimeout,
            FirmwareUpdateState.WaitingForBootloader => WaitingForBootloaderTimeout,
            FirmwareUpdateState.Connecting => ConnectingTimeout,
            FirmwareUpdateState.ErasingFlash => ErasingFlashTimeout,
            FirmwareUpdateState.Programming => ProgrammingTimeout,
            FirmwareUpdateState.Verifying => VerifyingTimeout,
            // The post-WiFi-flash reconnect ran under Verifying before it got its own state,
            // so it keeps the same budget — a host that tuned VerifyingTimeout for a slow
            // re-enumeration keeps that tuning.
            FirmwareUpdateState.ReconnectingAfterFlash => VerifyingTimeout,
            FirmwareUpdateState.JumpingToApplication => JumpingToApplicationTimeout,
            // Cleanup re-erases the application flash, so it is bounded by the
            // same budget as a normal erase.
            FirmwareUpdateState.CleaningUp => ErasingFlashTimeout,
            _ => TimeSpan.FromMinutes(5)
        };
    }

    /// <summary>
    /// Validates option values and throws when a value is invalid.
    /// </summary>
    public void Validate()
    {
        ValidatePositive(PollInterval, nameof(PollInterval));
        ValidatePositive(PreparingDeviceTimeout, nameof(PreparingDeviceTimeout));
        ValidatePositive(WaitingForBootloaderTimeout, nameof(WaitingForBootloaderTimeout));
        ValidatePositive(ConnectingTimeout, nameof(ConnectingTimeout));
        ValidatePositive(ErasingFlashTimeout, nameof(ErasingFlashTimeout));
        ValidatePositive(ProgrammingTimeout, nameof(ProgrammingTimeout));
        ValidatePositive(VerifyingTimeout, nameof(VerifyingTimeout));
        ValidatePositive(JumpingToApplicationTimeout, nameof(JumpingToApplicationTimeout));
        ValidatePositive(BootloaderResponseTimeout, nameof(BootloaderResponseTimeout));
        ValidatePositive(PostForceBootDelay, nameof(PostForceBootDelay));
        ValidatePositive(PostWifiFirmwareModeDelay, nameof(PostWifiFirmwareModeDelay));
        ValidatePositive(PostWifiReconnectDelay, nameof(PostWifiReconnectDelay));
        ValidatePositive(HidConnectRetryDelay, nameof(HidConnectRetryDelay));
        ValidatePositive(FlashWriteRetryDelay, nameof(FlashWriteRetryDelay));
        ValidatePositive(WifiProcessTimeout, nameof(WifiProcessTimeout));
        ValidatePositive(WifiFlashRetryDelay, nameof(WifiFlashRetryDelay));
        ValidatePositive(WifiBridgeConfirmationTimeout, nameof(WifiBridgeConfirmationTimeout));

        // These four permit Zero (= "skip the wait"); only reject negatives.
        ValidateNonNegative(PostWifiDisconnectPortReleaseDelay, nameof(PostWifiDisconnectPortReleaseDelay));
        ValidateNonNegative(WifiBootPromptResponseDelay, nameof(WifiBootPromptResponseDelay));
        ValidateNonNegative(PostUsbTransparentModeExitDelay, nameof(PostUsbTransparentModeExitDelay));
        ValidateNonNegative(PostWifiBridgeEntryDelay, nameof(PostWifiBridgeEntryDelay));

        if (WifiFlashAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(WifiFlashAttempts),
                WifiFlashAttempts,
                "WiFi flash attempts must be at least 1.");
        }

        if (string.IsNullOrWhiteSpace(WifiFlashSuccessMarker))
        {
            throw new ArgumentException("WiFi flash success marker cannot be empty.", nameof(WifiFlashSuccessMarker));
        }

        // The readiness options only matter when a probe is configured —
        // gate every readiness validation behind that, both the positive
        // checks and the cross-property constraint, so callers that don't
        // use the probe never have to think about these timeouts.
        if (PostReconnectReadinessProbe is not null)
        {
            ValidatePositive(PostReconnectReadinessTimeout, nameof(PostReconnectReadinessTimeout));
            ValidatePositive(PostReconnectReadinessRetryDelay, nameof(PostReconnectReadinessRetryDelay));

            // The whole JumpToApp step is wrapped by JumpingToApplicationTimeout,
            // so a probe budget that meets or exceeds it would always be cut off
            // by the outer state-timeout — surfacing a generic JumpingToApplication error
            // instead of the readiness-specific message. Reject the configuration
            // up front so misconfigurations fail fast.
            if (PostReconnectReadinessTimeout >= JumpingToApplicationTimeout)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(PostReconnectReadinessTimeout),
                    PostReconnectReadinessTimeout,
                    $"{nameof(PostReconnectReadinessTimeout)} must be strictly less than {nameof(JumpingToApplicationTimeout)} when {nameof(PostReconnectReadinessProbe)} is set, " +
                    "otherwise the outer state-timeout fires first and masks the readiness-specific timeout.");
            }
        }

        if (HidConnectRetryCount < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(HidConnectRetryCount),
                HidConnectRetryCount,
                "HID connect retry count must be at least 1.");
        }

        if (FlashWriteRetryCount < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(FlashWriteRetryCount),
                FlashWriteRetryCount,
                "Flash write retry count must be at least 1.");
        }

        if (WifiChipInfoMaximumAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(WifiChipInfoMaximumAttempts),
                WifiChipInfoMaximumAttempts,
                "LAN chip-info max attempts must be at least 1.");
        }

        ValidatePositive(WifiChipInfoRetryDelay, nameof(WifiChipInfoRetryDelay));
        ValidatePositive(WifiChipInfoTotalTimeout, nameof(WifiChipInfoTotalTimeout));

        // Only consulted when PowerOnWifiModuleBeforeProbe or
        // PowerOnWifiModuleBeforeUpdateMode is true, but validated
        // unconditionally so a misconfiguration surfaces even if a flag is
        // toggled on later without re-touching this value.
        ValidateNonNegative(PowerOnWifiModuleSettleDelay, nameof(PowerOnWifiModuleSettleDelay));

        if (BootloaderVendorId < 0 || BootloaderVendorId > 0xFFFF)
        {
            throw new ArgumentOutOfRangeException(
                nameof(BootloaderVendorId),
                BootloaderVendorId,
                "Bootloader vendor ID must be in range 0..65535.");
        }

        if (BootloaderProductId < 0 || BootloaderProductId > 0xFFFF)
        {
            throw new ArgumentOutOfRangeException(
                nameof(BootloaderProductId),
                BootloaderProductId,
                "Bootloader product ID must be in range 0..65535.");
        }

        if (string.IsNullOrWhiteSpace(WifiFlashToolFileName))
        {
            throw new ArgumentException("WiFi flash tool file name cannot be empty.", nameof(WifiFlashToolFileName));
        }
    }

    private static void ValidatePositive(TimeSpan value, string parameterName)
    {
        if (value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, "Timeouts and delays must be greater than zero.");
        }
    }

    private static void ValidateNonNegative(TimeSpan value, string parameterName)
    {
        if (value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, "Delay must not be negative.");
        }
    }
}
