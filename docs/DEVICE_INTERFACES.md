# DAQiFi Device Interfaces

This document provides examples and usage guidance for the DAQiFi device interfaces in the `daqifi-core` library.

## Overview

The device interfaces provide a consistent API for discovering, connecting to, and communicating with DAQiFi hardware devices. They abstract away hardware implementation details and provide a clean interface for application developers.

## Start here

Connecting, enabling a channel and streaming is a handful of lines — the root README's
[See it in 30 seconds](../README.md#see-it-in-30-seconds) is the copy-paste version, and it
is kept current there rather than in two places.

This document is the layer under it: the interfaces themselves, discovery beyond one call,
reconnect, feature gating, thread-safety rules, and diagnostics.

## Core Interfaces

### IDevice

The base interface for all DAQiFi devices, providing fundamental connection and communication capabilities:

- `Name` - Device identifier
- `IsConnected` - Whether the device has a session up
- `State` - Where the device is in its life, as one `DeviceState` (see
  [Connection State Monitoring](#connection-state-monitoring))
- `Supports(DeviceFeature)` - Whether the device can do something (see [Feature support](#feature-support))
- `Connect()` / `Disconnect()` - Blocking connection management
- `ConnectAsync(CancellationToken)` / `DisconnectAsync(CancellationToken)` - Non-blocking, cancellable
  connection management. These are genuine interface members, not default-interface-method shims over
  the blocking calls — every implementer honors the token.
- `InitializeAsync(...)` - Puts a connected device into a known state and waits for it to describe
  itself. The factory does this for you unless `DeviceConnectionOptions.InitializeDevice` is off.
- `IAsyncDisposable.DisposeAsync()` - `IDevice` extends `IAsyncDisposable`, so any consumer coding
  against the interface (not just the concrete `DaqifiDevice`) can tear a device down with
  `await using`/`await device.DisposeAsync()` — no cast required.
- `Send<T>(IOutboundMessage<T>)` - Send commands to device
- `StateChanged` event - Every change of `State`, with the previous and the current value
- `MessageReceived` event - Incoming data notifications
- `ErrorOccurred` event - Background read/parse/decode failures (see [Error Surface](#error-surface))

`IDevice` carries nothing that depends on how the device is attached. A network address is a
WiFi/TCP fact, so it lives on the `INetworkAddressedDevice` capability interface. Every device
`DaqifiDeviceFactory` connects over TCP (including WiFi devices from discovery) implements it and
reports the address it connected to; a device it connects over serial does not:

```csharp
if (device is INetworkAddressedDevice { IpAddress: { } address })
{
    Console.WriteLine($"Reached at {address}");
}
```

### IStreamingDevice

Extends `IDevice` with data streaming functionality for devices that support continuous data acquisition:
starting/stopping a stream, per-channel enable/disable, digital I/O, PWM, and analog output, plus
`Metadata` and the two reads that refresh it, `RefreshDeviceStatusAsync` and
`ReadCapabilityDocumentAsync`.
`DaqifiStreamingDevice` implements it in this library — see [DaqifiStreamingDevice](#daqifistreamingdevice)
below.

The synchronous methods (`StartStreaming()`, `EnableChannel()`, `SetDioValue()`, ...) are
fire-and-forget: each sends its command and returns without waiting for the device.

An `...Async` member means one thing: the task completes once **the device confirmed the command**, and
fails with `DeviceCommandFailedException` when the device refused it or did not confirm it. There are
three on the interface itself:

| Member | What counts as confirmation |
|--------|-----------------------------|
| `StartStreamingAsync` | A stream frame arrived, or the device answered that it is streaming. Asks first whose stream the device runs; see [Connecting stops any stream already running](#connecting-stops-any-stream-already-running). |
| `StopStreamingAsync` | The device answered, after the stop, that it is not streaming. Sent even when `IsStreaming` is `false`. |
| `RebootAsync` | The device went silent or dropped its link after the reboot, instead of answering the error-queue query sent behind it. The connection is closed by then. It does not wait for the device to come back. |

```csharp
try
{
    await streamingDevice.StartStreamingAsync(cancellationToken);
}
catch (DeviceCommandFailedException ex)
{
    Console.WriteLine($"Not streaming: {ex.Message}"); // ex.ErrorCode, ex.RawDeviceResponse
}
```

A confirmation is a text exchange, so `StopStreamingAsync` takes a few hundred milliseconds (seconds when
it ends an SD log, which the device closes first) and waits its turn behind another operation on the
device. `StartStreamingAsync` needs one before the start, and a second one only when no frame arrives
promptly.

`RebootAsync` closes the connection once the command has been sent, even when it throws, unless the device
answered. A device that answers is still there: a non-zero error code is its refusal, and `0,"No error"`
means it did not restart. The firmware's `System reset initiated` text decides nothing (it is going away,
daqifi-nyquist-firmware#1274): an answer after it still fails the reboot. A board that replaced the original
during the call is sent nothing and left connected.

`IStreamingDevice` also extends `IConfirmingDeviceAdministration`, so the calibration and
voltage-precision commands (`SaveAdcCalibrationAsync`, `LoadAdcCalibrationAsync`,
`SetAdcCalibrationSlopeAsync`, and the rest) are reachable directly off an `IStreamingDevice` reference
with the same meaning. They have no fire-and-forget form; to send one without asking, send the matching
`ScpiMessageProducer` message.

## Implementation Classes

### DaqifiDevice

The primary device class that provides:

- TCP connection management via transport layer
- Message producer/consumer for bidirectional communication
- Device initialization sequence
- Protocol buffer message handling
- Channel population from device status

The constructors that take no transport are protected: they are for a derived class that stands in
for a device, such as a test double. `Connect()` on one opens nothing and reports connected, and
`Send` throws unless the class overrides it.

### DaqifiStreamingDevice

Extends `DaqifiDevice` with the full streaming/configuration surface — this is the class
`DaqifiDeviceFactory` constructs for a connection, and the type its `Connect*` methods return
directly (no cast required). It implements:

- `IStreamingDevice` — streaming start/stop, channel enable/disable, digital I/O, PWM, analog output
  (see [Channel Management](#channel-management) below)
- `IDeviceIdentification` — the stored friendly name, and flashing the LEDs to find a board
- `IPulseMeasurement` — pulse counters, and frequency, period, pulse width and duty cycle on the digital
  terminals (firmware v3.8.0+, see the [recipe](RECIPES.md#pulse-counting-and-frequency) in the root README)
- `INetworkConfigurable` — applies, loads and resets the WiFi/LAN configuration (see the
  [Network configuration](RECIPES.md#network-configuration) recipe in the root README)
- `IWifiLinkStatusProvider` — live WiFi link state and the mode the radio is actually running
  (firmware v3.9.0+, gated by `DeviceFeature.WifiLinkStatus`)
- `ISdCardOperations` — list/download/delete/format SD card contents, start/stop on-device logging, opt in to CRC-protected SD writes, and hand the shared SPI bus between the SD card and the LAN
- `IWifiChipInfoProvider` — WiFi-module firmware/version info used during firmware updates
- `IAdcCalibrationBackup` — reads the stored calibration, and restores what an update erased
  (see [Calibration backup](#calibration-backup) below)
- `IDeviceDiagnostics` — system log, runtime log levels, command history, and performance counters
  (see [Device Diagnostics](#device-diagnostics) below)

#### Calibration backup

A firmware update over an old bootloader (1.4, for example) erases everything the board has stored, its factory
calibration too. Read the calibration before the update and restore it afterwards:

```csharp
var backup = await device.ReadAdcCalibrationAsync();
await File.WriteAllTextAsync(path, JsonSerializer.Serialize(backup)); // so that a crash cannot lose it

// ... update the firmware and connect again ...

if (backup.HasCalibration)
{
    AdcCalibrationRestoreResult result = await device.RestoreAdcCalibrationAsync(backup);
    Console.WriteLine($"factory: {result.Factory}, user: {result.User}");
}
```

- Both calls refuse while the device streams or logs. For another program's stream or log they throw
  `DeviceInUseByOtherClientException`, and that stream goes on.
- Reading writes nothing to the flash memory, but it is not strictly read-only: it loads each stored calibration
  into the board's working memory for a moment and then writes the values that were in use back. If the link drops
  in between, the board can keep the loaded values until it restarts.
- A restore writes only into an empty place. A calibration that is still there is `AlreadyPresent`, or `KeptOther` when it
  is not the one of the backup, and is never written over.
- What was written is read back and compared. A failed restore throws `DeviceCommandFailedException` and can be repeated.
- A backup belongs to one serial number. Core refuses that of another board, or one with a
  channel missing, with `ArgumentException`, before it writes.
- A board that was never calibrated gives a backup with `HasCalibration` false.
- Each call is many short exchanges and takes some seconds.

### BootloaderSessionDevice

Stands in for a device that is **already sitting in its bootloader**, so a manual bootloader-only
firmware update can go through the same `IFirmwareUpdateService` entry points as a normal update.
Every operation is a no-op and every collection is empty — a device in bootloader mode has no SCPI
transport to talk to.

```csharp
await using var session = new BootloaderSessionDevice("DAQiFi Bootloader");
await firmwareUpdateService.UpdateFirmwareAsync(session, hexFilePath, progress: progress);
```

Three of its behaviours are load-bearing rather than incidental, because the PIC32 update flow
touches the device before it ever reaches the bootloader:

| Member | Value | Why |
|--------|-------|-----|
| `IsConnected` | starts `true` | The flow rejects a disconnected device before it starts |
| `IsStreaming` | always `false` | Lets the flow skip its `StopStreaming()` call |
| `Send(...)` | discards silently | The flow sends force-bootloader unconditionally; throwing would abort a valid update |

Prefer this over hand-writing an `IStreamingDevice` stub in your own application. It is the only
hand-written implementation of that interface shipped with the product, so a member added to
`IStreamingDevice` is resolved here — in the change that adds it — instead of breaking your build on
your next Core upgrade.

### DaqifiDeviceFactory

Static factory class for simplified device connections:

| Method | Description |
|--------|-------------|
| `ConnectTcpAsync(host, port, options?, token?)` | Connect by hostname |
| `ConnectTcpAsync(ipAddress, port, options?, token?)` | Connect by IP address |
| `ConnectSerialAsync(portName, options?, token?)` | Connect over serial/USB at the default baud rate (9600) |
| `ConnectSerialAsync(portName, baudRate, options?, token?)` | Connect over serial/USB at an explicit baud rate |
| `ConnectFromDeviceInfoAsync(deviceInfo, options?, token?)` | Connect from discovery result |

### DeviceConnectionOptions

Configuration for connection behavior:

```csharp
var options = new DeviceConnectionOptions
{
    DeviceName = "My DAQiFi",           // Device identifier
    ConnectionRetry = new ConnectionRetryOptions
    {
        MaximumAttempts = 3,
        ConnectionTimeout = TimeSpan.FromSeconds(10)
    },
    InitializeDevice = true,             // Run init sequence after connect
    PreserveActiveStream = false         // Take control of the device (see the warning below)
};
```

Pre-configured presets:
- `DeviceConnectionOptions.Default` - One attempt, no retry
- `DeviceConnectionOptions.Fast` - Up to 3 attempts, with a short timeout (3 s) and short delays between them
- `DeviceConnectionOptions.Resilient` - Up to 5 attempts, with a longer timeout (10 s) and longer delays
- `DeviceConnectionOptions.Observing` - Connect without disturbing a stream already running
  (see [Connecting stops any stream already running](#connecting-stops-any-stream-already-running))

> **Connecting stops whatever the device was streaming.** With the default options, initialization
> takes control of the device. If another session — another app, another process, another machine —
> was already streaming from that unit, its data stops, silently.
> See [Connecting stops any stream already running](#connecting-stops-any-stream-already-running).

### Verify a selected board before taking control

An address can change hands after discovery. If the selected unit has a known nonzero
firmware serial, pass its unsigned numeric value when connecting.

```csharp
var options = new DeviceConnectionOptions { ExpectedSerialNumber = 9090539562006014104UL };
await using var device = await DaqifiDeviceFactory.ConnectFromDeviceInfoAsync(info, options);
```

Initialization first reads `SYSTem:SYSInfoPB?` on the very same transport. If no status
comes, it asks `*IDN?`, because some firmware builds refuse the status request while the
board streams or records. A missing or different serial in the answer raises
`DeviceIdentityMismatchException`. No answer to either query
within the channel population timeout raises `DeviceIdentityTimeoutException`, a
`TimeoutException`: the unit that is there may be another one, so search again before you
switch it off. The normal wait for channels has its own timeout after the check. Until a match, initialization leaves any
running stream, power state and stream format alone. A match still allows normal takeover.
Leaving the option unset preserves existing behavior.

With `InitializeDevice = false` the factory opens an **unverified** connection. Await
`device.InitializeAsync()` before sending commands and dispose the device on failure.
The serial requirement follows the device through subsequent initializations.

A device on a transport of your own takes the same number as a property, and makes the
same check in `InitializeAsync()`:

```csharp
var device = new DaqifiStreamingDevice("Bench", transport) { ExpectedSerialNumber = 9090539562006014104UL };
```

## Usage Examples

### Device Discovery and Connection

Find-and-connect recipes (WiFi broadcast, serial, mDNS, `AllTransportsDeviceFinder`) live
in the root README under [Device discovery](RECIPES.md#device-discovery). The sections
below are what that page does not cover: USB `LocationKey` correlation, continuous
discovery, and the deeper network-finder notes.

### USB Physical-Location Correlation

`IDeviceInfo.LocationKey` is a stable, topology-derived identifier for the physical USB port a
device is plugged into (e.g. `Port_#0001.Hub_#0001` on Windows). Unlike `PortName`, `DevicePath`,
and `SerialNumber` — which are transport-scoped and don't survive a device switching identities —
`LocationKey` stays the same for the same physical port across a device's transitions between
serial (app) mode and HID bootloader mode, and across re-enumerations. Use it to correlate the
same physical unit across a firmware update's mode switch, or to disambiguate multiple identical
HID bootloaders (same VID/PID, no serial number) plugged into different ports:

```csharp
// Pick the board the operator chose (e.g. by port), not whichever enumerated first.
using var serialFinder = new SerialDeviceFinder();
var deviceInfo = (await serialFinder.DiscoverAsync()).Single(d => d.PortName == selectedPort);
var targetLocation = deviceInfo.LocationKey; // resolved while still in serial/app mode
await using var device = await DaqifiDeviceFactory.ConnectFromDeviceInfoAsync(deviceInfo);

// Hand over the device while it is still in application mode: UpdateFirmwareAsync sends
// ForceBootloader itself, then targets the bootloader that came from the SAME physical
// port, even though its HID device path didn't exist until after the reboot.
await firmwareUpdateService.UpdateFirmwareAsync(
    device, hexFilePath, new FirmwareUpdateTarget { LocationKey = targetLocation });
```

Core resolves `LocationKey` from the USB topology during discovery. It is Windows-only in v1;
on Linux and macOS it is `null`.

Naming a board is required whenever more than one is in bootloader mode. An update that names
neither a device path nor a location key stops with `AmbiguousBootloaderTargetException` — which
lists the candidate device paths — rather than erase whichever board enumerated first
([#837](https://github.com/daqifi/daqifi-core/issues/837)). A single bootloader needs no target.
A bootloader that was present before the updated board rebooted is another board, so an update with no
target never takes it. If Core cannot read which bootloaders are present, the update stops before the
reboot.

> **Verification status:** the serial ⇄ HID-bootloader stability claim above is this feature's
> core design assumption ([#285](https://github.com/daqifi/daqifi-core/issues/285)), but it has
> **not yet been empirically confirmed on Windows hardware** in this repo — the environment this
> was built in has no Windows machine. `WindowsUsbLocationProvider`'s WMI query path is likewise
> unverified against a real device. CI runs ubuntu, windows, and macos, which covers the
> platform-independent parsing/fallback logic; it is not a hardware confirmation. Confirm both
> on a Windows bench with real hardware before relying on this for anything safety-critical.

### Discover Across All Transports

The README's [Device discovery](RECIPES.md#device-discovery) recipe constructs
`AllTransportsDeviceFinder` from the individual finders. Two helpers live only here:

```csharp
using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;

// One-shot across the default WiFi + serial set (no mDNS):
using var finder = AllTransportsDeviceFinder.CreateDefault();
var devices = await finder.DiscoverAsync(TimeSpan.FromSeconds(3));

// Or the common "find one and connect" case in a single call:
var device = await DaqifiDeviceFactory.DiscoverAndConnectAsync(
    filter: d => d.ConnectionType == ConnectionType.Serial,   // optional; first match otherwise
    timeout: TimeSpan.FromSeconds(5));
```

`DiscoverAndConnectAsync` stops discovery at the first device that matches, so `timeout` is the
longest wait for a match, not a fixed delay. The first match is the first device to **answer**. When
several boards match, or one board is reachable on both USB and WiFi, that can differ from call to
call: name the board (`d => d.SerialNumber == "..."`) or the transport in the filter if it matters.
It tries one device, and throws the connection's exception if that fails.

Because `AllTransportsDeviceFinder` is itself an `IDeviceFinder`, wrapping it in a
`ContinuousDeviceFinder` (below) gives deduplicated *continuous* discovery across every
transport for free. A transport finder that fails (e.g. WiFi discovery with no network) is
logged and skipped, so the other transports still return. Deduplication reuses
`ContinuousDeviceFinder`'s per-transport identity, so the same physical unit reachable over
both WiFi and USB appears as two connection options; pass a custom `identitySelector` (e.g.
by serial number) to collapse them.

`DeviceDiscovered` is raised while the pass runs: a board that USB finds in 0.3 s is announced
then, not when the WiFi listen window ends. `DiscoverAsync` still returns the whole list when the
slowest transport ends. Each identity is announced once per pass, and one handler call of a pass
runs at a time. If two finders report the same identity, the event carries the report that came
first; the list keeps the one from the finder you listed first, so the two can differ.

### Naming a Discovered Device

`IDeviceInfo.Name` is kept for compatibility, but its source depends on the finder: the part
number over USB, the WiFi module's host name over the UDP broadcast, and the friendly name over
mDNS. To show one name for one board on every transport, use the explicit fields
([#1092](https://github.com/daqifi/daqifi-core/issues/1092)):

| Property | Serial | WiFi broadcast | mDNS |
|---|---|---|---|
| `FriendlyName` | `friendly_device_name` | `friendly_device_name` | TXT `friendly` |
| `PartNumber` | `device_pn` | `device_pn` | TXT `pn` |
| `HostName` | `host_name` | `host_name` | SRV target, first label |

Each one is null when the device did not report it. `FriendlyName` is the value that
`DeviceMetadata.FriendlyName` has after connect, so a renamed board can show one name before and
after connect. Compare `HostName` without case: the mDNS advertisement can use a different case.

```csharp
var label = info.FriendlyName ?? $"{info.Type} {info.SerialNumber}";
```

### Network Discovery Notes

The short mDNS + broadcast recipe is in the README. These are the notes that page does not
keep:

- **Why broadcast fails on a multi-AP home network.** `WifiDeviceFinder` sends `DAQiFi?\r\n`
  to the subnet broadcast address on UDP 30303. On a single-SSID, two-AP network with the
  host on 5 GHz at one AP and the device on 2.4 GHz at the other, enough broadcast frames
  are dropped crossing the AP boundary that ARP itself fails to resolve; discovery then
  returns zero devices while the device is associated, healthy and holding a DHCP lease
  ([#183](https://github.com/daqifi/daqifi-core/issues/183)). Nothing the library does with
  sockets can fix that — the frames never survive the radio. `MdnsDeviceFinder` browses
  `_daqifi._tcp.local.` on 224.0.0.251:5353 instead, which consumer routers already reflect
  across APs and which also survives WSL2 NAT (broadcast is dropped) and client-isolated
  guest networks.
- **The WiFi query is repeated.** `WifiDeviceFinder` asks when the pass starts and again about
  1 s and 2 s later, so one lost packet does not hide a board. A pass shorter than that asks
  fewer times; use 3 s or more on a lossy network.
- **What the mDNS finder reads.** The device answers with PTR + SRV + TXT + A in one reply;
  the finder takes the port from SRV, the address from A, and `sn` / `pn` / `fw` /
  `friendly` from TXT, and reports the result as `ConnectionType.Wifi`.
- **Same board, two entries.** The default per-transport identity prefers the MAC address,
  which the broadcast reply carries and the mDNS advertisement does not, so a unit answering
  on both paths stays as two connectable entries. Pass `identitySelector: d => d.SerialNumber`
  to collapse them. The firmware publishes the board's 64-bit serial in TXT as 16 hex digits
  while the protobuf path carries the same integer numerically, so the advertised value is
  converted to the decimal form the rest of the library uses (`0x7E2815916200E898` is
  `9090539562006014104`, one board, not two).
- **The mDNS port is shared, not seized.** The finder binds UDP 5353 with `SO_REUSEADDR`
  (plus `SO_REUSEPORT` on Linux/macOS, which BSD-derived stacks require) and joins the group
  on every eligible NIC. Multicast datagrams are delivered to *every* socket joined to the
  group, so running alongside the host's own mDNS daemon (mDNSResponder, Avahi) takes no
  traffic from it. If the port cannot be shared at all, the pass throws: an empty
  list would read as "no devices" when nothing was asked.
- **`LocalInterfaceAddress`** is resolved by matching the device's address against each local
  interface's subnet, rather than read off the socket as the broadcast finder does — a
  multicast listener has to be bound to the wildcard address to receive anything on Linux
  and macOS.
- **Firmware.** The device-side responder is
  [daqifi-nyquist-firmware#345](https://github.com/daqifi/daqifi-nyquist-firmware/issues/345).
  On firmware without it, this finder simply returns nothing — use the broadcast path.

### Continuous Discovery (Live Device Set)

`IDeviceFinder.DiscoverAsync` is a single pass, and every finder ends one the same way:

| The pass… | `DiscoverAsync` |
|---|---|
| finishes | returns the devices found |
| reaches its `timeout` | returns the devices found so far, which may be none; running out of time never throws |
| is cancelled | throws `OperationCanceledException`, whatever had been found |
| cannot scan the transport at all | throws the transport's own exception |

With no timeout, the serial and HID finders run to their natural end and the two that only listen
(`WifiDeviceFinder`, `MdnsDeviceFinder`) listen for 5 seconds. `DiscoveryCompleted` is raised once per
pass, whichever way it ended.

For a UI that shows a live, self-updating
list of devices, wrap a finder in a `ContinuousDeviceFinder`. It owns the scan cadence,
keeps a deduplicated set across passes, raises `DeviceDiscovered` the first time each device
appears, raises `DeviceUpdated` when a device it already holds comes back with different
metadata (a new port after a replug, a new IP, a new firmware version after a flash), and
raises `DeviceLost` once a device has been absent for a configurable number of consecutive
passes:

```csharp
using Daqifi.Core.Device.Discovery;

var continuous = new ContinuousDeviceFinder(
    new WifiDeviceFinder(),
    new ContinuousDiscoveryOptions
    {
        PassTimeout = TimeSpan.FromSeconds(3), // listen window per pass
        Interval = TimeSpan.FromSeconds(1),    // gap between passes
        MissThreshold = 2                      // passes a device may be absent before "lost"
    });

continuous.DeviceDiscovered += (_, e) => devices.Add(e.DeviceInfo);     // bind to your UI list
continuous.DeviceUpdated += (_, e) =>                                   // same device, new metadata
    devices.Replace(e.PreviousDeviceInfo, e.DeviceInfo);
continuous.DeviceLost += (_, e) => devices.RemoveBySerial(e.DeviceInfo);
continuous.ScanError += (_, e) => logger.LogWarning(e.Error, "Discovery pass failed");

continuous.Start();
// ... later, when the view closes:
await continuous.DisposeAsync(); // also disposes the wrapped finder unless LeaveInnerFinderOpen is set
```

Prefer `DisposeAsync` on a UI thread: `Dispose` blocks the caller for up to `PassTimeout` while the
in-flight pass ends. To pause without disposing, use `StopAsync`; its cancellation token abandons the
wait, not the stop. You can connect as soon as either returns: a serial connect waits (at most 3 s)
for a probe of the stopped scan that is still closing the port. `DeviceInfo` is an immutable record, so the instances handed out by the events and
by `Devices` cannot be used to change the finder's own set.

One instance wraps one finder, so it represents a single transport's cadence and live set.
To track WiFi, Serial, and HID together, prefer wrapping an `AllTransportsDeviceFinder` (above)
in a single `ContinuousDeviceFinder` — one cadence, one deduplicated live set across every
transport. (Only reach for the advanced path of one `ContinuousDeviceFinder` *per* transport when
you need a different interval per transport.) Devices are deduplicated per transport: the same
physical unit seen over both WiFi and Serial appears as two distinct connection options.
`continuous.Devices` returns a thread-safe snapshot of the current set at any time.

### Managing Multiple Devices (`DaqifiDeviceRegistry`)

Multi-device is the normal DAQ case, and `DaqifiDeviceFactory` hands back one device at a time
without tracking the live set. `DaqifiDeviceRegistry` is that missing layer: a thread-safe set of
connected devices that owns their lifetime, raises add/remove events, and — the part every
consumer otherwise reimplements — recognizes **the same physical unit reached over two transports
at once**, the classic "already connected via USB, now discovered over WiFi" support trap.

```csharp
using Daqifi.Core.Device;

using var registry = new DaqifiDeviceRegistry();

registry.DeviceAdded += (_, e) => devices.Add(e.Registration);       // bind to your UI list
registry.DeviceRemoved += (_, e) => devices.Remove(e.Registration);  // e.Reason says why

foreach (var info in await finder.DiscoverAsync(TimeSpan.FromSeconds(3)))
{
    var result = await registry.ConnectAsync(info);

    // Not an error: the unit was already connected over another transport, and the registry
    // handed back that live connection instead of opening a redundant second one.
    if (result.Outcome == DeviceRegistrationOutcome.DuplicateRejected)
    {
        logger.LogInformation("{Name} is already connected as {Key}", info.Name, result.Key);
    }
}

// Later: the registry disconnects and disposes whatever it removes.
registry.Remove(key);
```

**Keys vs. identity.** Two separate concepts run through the API:

| | What it is | Used for |
|---|---|---|
| **Key** (`DeviceRegistration.Key`) | The handle you look a device up by. Defaults to `DeviceIdentity.Key`; pass your own to `ConnectAsync`/`Register` if you already mint device ids. | `TryGet`, `Remove` |
| **Identity** (`DeviceIdentity`) | The fingerprint of the physical unit: serial number → MAC address → USB `LocationKey`. | Duplicate detection |

Identity matching walks those three discriminators and is decided by the first one **both** sides
report: serial numbers compare case-insensitively and decisively (different serials are different
units, full stop), MAC comparison ignores separators, and the USB location key is the last resort
for identical units that report no serial. A device that reports none of the three never matches
another — two unidentifiable devices are treated as two devices, not one.

**Duplicate policy.** The check runs twice: once from `IDeviceInfo` before connecting (free to
reject — nothing is open yet) and again from `DaqifiDevice.Metadata` afterwards, because a
serial-port device's serial number is often only known once it has answered its first status
message. With no callback set the existing connection wins and the new one is rejected. To decide
yourself — for example by prompting the user:

```csharp
registry.DuplicatePolicy = check =>
{
    var message = $"{check.Existing.Device.Name} is already connected via " +
                  $"{check.ExistingConnectionType}. Switch to {check.NewConnectionType}?";

    return PromptUser(message)
        ? DuplicateDeviceAction.SwitchToNew   // drop the existing connection, keep the new one
        : DuplicateDeviceAction.KeepExisting; // or Cancel to abandon the attempt entirely
};
```

`SwitchToNew` opens the replacement *before* dropping the existing connection, so switching to a
transport that turns out not to answer leaves the original in place rather than costing you both.
The trade-off is that switching to a connection needing the same resource the old one holds (the
same serial port) fails instead of freeing it first — for that, `Remove(key)` then `ConnectAsync`.
The policy is asked once per connection attempt, not again after connecting.

**Ownership and liveness.** The registry disconnects and disposes every device it removes,
including duplicates it rejects — once a device is passed to `ConnectAsync` or `Register`, don't
dispose it yourself. Registrations whose device stops reporting `IsConnected` are pruned before
every registration attempt (and by `PruneDisconnected()` on demand). Pruning covers a physically
unplugged USB device: the transport detects the drop itself (see
[Detecting a dropped connection](#detecting-a-dropped-connection)) and stops reporting
`IsConnected`, within the bounds documented there.

**Automatic reconnect.** The registry does not reconnect a device on its own. A device that dropped
and is being [brought back by its `ReconnectOptions`](#reconnecting-automatically-after-a-drop) stays
registered when you register another device, so check `IsConnected` before you use a device you
looked up. Once its reconnect gives up or is cancelled, the next registration attempt prunes it.
Two things end a reconnect early:

- Connecting to or registering the same board, the same key, or the same address (serial port, or IP
  address and port). The new connection takes the old one's place, and the duplicate policy is not
  asked.
- `PruneDisconnected()`, which removes every device that is not connected right now. To keep the
  reconnecting ones, check `IsReconnecting` and call `Remove(device)` for the devices to drop.

All members are safe to call from any thread; reads return snapshots, and the duplicate policy is
always invoked without the internal lock held, so a policy that blocks on a user prompt never
blocks other threads. Two concurrent `ConnectAsync` calls for the *same* physical device may both
open a connection — the loser is detected after connecting and disposed — so serialize your own
calls if a single connect attempt matters.

### Connecting stops any stream already running

A DAQiFi device has **one** acquisition: one ADC, one sample rate, one destination interface. There
is no per-connection stream. So the connect-time initialization sequence, which stops streaming,
sets the power state, fixes the stream format, and (over USB) routes the stream to this connection,
acts on the device as a whole — not on your connection.

That is the right default when your session owns the device: it also clears a stream orphaned by a
previously crashed session, so a stale acquisition never leaks into a fresh one. But when a
**second** session connects to a device that is already streaming, the same sequence ends the first
session's acquisition. Neither side is told. The first app's data simply stops.

Realistic ways to hit this, all silent to the victim:

- A desktop app on USB while a script or second app talks to the same unit over WiFi
- Two instances of the same application
- A second viewer attaching to a unit a logger is already streaming

**If you only need to look, connect as an observer.** `PreserveActiveStream` skips every
initialization command that writes global stream state:

```csharp
// A secondary session that must not disturb whoever is already streaming.
var device = await DaqifiDeviceFactory.ConnectTcpAsync(
    ip, DaqifiDeviceFactory.DefaultTcpDataPort, DeviceConnectionOptions.Observing);

// Connecting manually? Set it before InitializeAsync.
device.PreserveActiveStream = true;
await device.InitializeAsync();
```

| Initialization step | Default | `PreserveActiveStream` |
|---|---|---|
| `SYSTem:ECHO -1` | sent | sent — text-mode only, no stream state |
| `SYSTem:StopStreamData` | sent | **skipped** — this is what kills the other session |
| `SYSTem:POWer:STATe 1` | sent | **skipped** |
| `SYSTem:STReam:FORmat 0` | sent | **skipped** |
| `SYSTem:ERRor?` | sent | **skipped** — would pop the other session's error |
| `SYSTem:STReam:INTerface` (USB routing) | sent | **skipped** — would steal the stream |
| `SYSTem:SYSInfoPB?` + capability query (+ `SYSTem:STReam:START?` on firmware 3.9.0+) | sent | sent — read-only |

**To ask before you take over**, connect without the initialization, ask, and then go on or close:

```csharp
var options = new DeviceConnectionOptions { InitializeDevice = false };
await using var device = await DaqifiDeviceFactory.ConnectTcpAsync(ip, DaqifiDeviceFactory.DefaultTcpDataPort, options);

var owner = await device.GetStreamOwnerAsync();   // Only questions. Nothing on the board changes.
var isFree = owner is DeviceStreamOwner.None or DeviceStreamOwner.ThisConnection;
if (!isFree && !UserWantsToTakeOver(owner))
{
    return;                                       // Closes the link. The board goes on as it was.
}

await device.InitializeAsync();                   // Takes control, as a connect with the default options does.
```

| `GetStreamOwnerAsync()` | What the board does |
|---|---|
| `None` | It does not stream. |
| `ThisConnection` | Its stream comes to this link only, so no other program gets it. For example, a program ended without a stop. |
| `OtherClient` | It streams to the other link. |
| `SdCard` | It records to its SD card, and this connection did not start that. It can be a log that the same user started earlier. The board can stream to USB at the same time. |
| `NotSupported` | It answers and streams, but its firmware (before 3.5.0) is too old to say where all of the stream goes. |
| `Unknown` | It gave no complete answer in time. This is not an error, and `InitializeAsync()` can still work. |

The answer also says which board it is: `device.Metadata.SerialNumber` is set then, before the initialization.
So a program that has the same board on another link can find that out and leave its own stream alone.
Firmware before 3.5.0 does not say it here.

Leave `PreserveActiveStream` off for this: an observing session that is `Ready` cannot take control later.
WiFi takes one client. While another program is connected over WiFi, the board closes a second WiFi
connection, so there is nothing to ask. Another program can still start a stream after the answer.

**The SD card operations ask first.** List, download, delete, format, storage query and log start all
have to stop the device's stream. When another client streams, or the board records and this connection
did not start that, they change nothing and throw `SdCardInUseByOtherClientException`, a
`SdCardBusyException`. This holds also when this object started a
stream and the other client has taken it over since. A device that does not say whose stream it runs is
left alone too, and the operation throws `SdCardOperationException`. So does an answer that takes longer
than a second; right after a stop of this object, which can close a log first, the device has seven. When
the device leaves the question open about four times in a row, this connection asks it again only after 30
seconds without a question. A new connection asks at once. The frames of a live stream can hide the answer, so stop your own
stream before you use the card. To take the device over on purpose, call
`StopStreamingAsync()`, which stops it whoever started the stream, and then do the operation again. To
ask the same question yourself, use `GetStreamOwnerAsync()`, which only reads.

**A live start asks first too, when it is `StartStreamingAsync()`.** The device takes a start during the
stream of another client. It then runs that stream again with the channels of the other client, and can
send it to this connection, where the values are taken for those of other channels. So
`StartStreamingAsync()` throws `DeviceInUseByOtherClientException` and changes nothing. With no answer it
throws `DeviceCommandFailedException`, and you can try again. `StartStreaming()` cannot ask. Use it only
where no other program can use the device.

**A board in standby refuses a start.** Its button puts it in standby, and over USB it stays connected.
`WakeAsync()` asks the board, switches it on when it has to, and waits until it is on, which takes about
1 s. Call it before a start. Ask `GetStreamOwnerAsync()` again after `Woken`: another program can have
started a stream in the meantime. Right after standby a board can refuse a log to its SD card, and then a
second start works.

`StopStreaming()` sends the stop at once when a frame has come in since the start. Before that it asks,
and sends no stop when the device streams or records for another client; a device that gives no answer is
stopped. It does not notice a program that takes a running stream away: its stop then ends the stream of
that program. A program that starts with `StartStreamingAsync()` does not take a running stream.
`StopStreamingAsync()` always stops the device.

**The stop of an SD log asks too**, with `StopSdCardLoggingAsync()` and with `StopStreaming()`. When the
device says that its stream goes to another client, nothing is sent, and `IsLoggingToSdCard` becomes
`false`. In each other case the stop is sent, also with no answer. The device does not say which log it
writes, so a log that another program started after this one is ended.

A board that loses its card during a log ends the log by itself and streams to USB instead. Read
`LastSdCardLogEndedEarly` after the stop: `true` means that the file is shorter than the time between the
start and the stop. `false` is no proof that it is complete.

After a write error the board goes on with the log in a new file, with a gap. Its state looks healthy
then. Only `SdDroppedBytes` of `GetStreamStatsAsync()` shows it, during the log and after the stop, until
the next start. A log with no loss has 0.

The observing session is fully usable for status, metadata, and channel inspection, and reaches
`DeviceState.Ready` exactly as a normal connection does. What it is **not** is configured to stream:
the format and destination interface are left as the other session set them, and frames keep going
wherever they were already going. A session that later wants to stream itself has to take control,
which necessarily stops the other one — reconnect with the default options for that.

**Firmware 3.10.0.** During a session this firmware can refuse `SYSTem:ECHO -1` and
`SYSTem:SYSInfoPB?` with `-221`. No query it does answer reports the channel layout, so an observing
connection then fails: with `ScpiInitializationErrorException`, or with `TimeoutException` on the
connection that carries the stream, where the firmware does not report the refusal.

**Limits.** This is a courtesy, not arbitration. It stops *this* library from clobbering a stream;
it cannot stop anything else from doing so, and the firmware does not currently reject or announce
a second controlling session. Within one process, prefer
[`DaqifiDeviceRegistry`](#managing-multiple-devices-daqifideviceregistry) — it refuses to open the
same physical unit twice at all, so the conflict never arises. Across processes there is no
protection beyond both sides opting in to `PreserveActiveStream`.

### The streaming rate a new connection reports

The stopped stream keeps its rate: the device stores the last rate it was started at, and a stop
does not revert it. On firmware **3.9.0 and newer**, initialization reads that stored rate
(`SYSTem:STReam:START?`) and `SampleRateHz` reports it — so a device another client, an SD
log, or an earlier session left at 1000 Hz reads 1000 Hz, and a `StartStreaming()` without setting a
rate keeps it there.

Until something starts a stream after power-up, the device stores a 1 Hz placeholder. Core does not
adopt that: a freshly powered device reads 100 Hz, as it always has. A 1 Hz that somebody did start
at is adopted — the capability document read in the same exchange says whether any rate has been
configured since power-up (`streaming.timing.actual_rate_millihz` is 0 until one has).

This only replaces Core's own 100 Hz default. Once a rate is chosen on the device object — set
through `SampleRateHz`, or used to start a stream, typed or raw — it stands, and a reconnect
resumes at it whatever the device reports when it comes back. On firmware below 3.9.0 the device
cannot be asked, so `SampleRateHz` starts at 100 Hz until you set it.

A stored rate was accepted for the stream that set it, which is often a USB one, and an SD log can
have a lower ceiling: on an NQ1, one channel with onboard diagnostics off logs protobuf to the card
at no more than 7,900 Hz. So when the rate is still the inherited one,
`StartSdCardLoggingAsync` asks the device for its maximum once the stream is routed to the
card and lowers the rate to it if needed, rather than send a start the device would refuse with
nothing recorded. If that answer is lost or gives no usable maximum, a rate above 100 Hz is lowered
to 100 Hz, the rate such a start sent before the stored rate could be read. A rate you chose is
sent as it is.

`StartSdCardLoggingAsync` never replaces a file on the card. With a name that is taken it throws
`SdCardLogStartRefusedException`, and the file stays as it is. Firmware 3.10.0 and newer refuses the
name itself. Older firmware would empty the file, so Core lists the card first; when it cannot, it
starts no log. Without a name, Core makes one from the date and the time, and on older firmware takes a
later second when that name is on the card. To replace a file on purpose:

```csharp
await device.StartSdCardLoggingAsync("run.bin", SdCardLogFormat.Protobuf, overwrite: true, cancellationToken);
```

### Manual Device Connection (Advanced)

For cases where you need more control over the connection process:

```csharp
using Daqifi.Core.Device;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Communication.Transport;

// Create and connect transport manually. Every step takes a CancellationToken, so a user who
// cancels stops the attempt where it stands instead of waiting out the retries.
var transport = new TcpStreamTransport("192.168.1.100", 9760);
await transport.ConnectAsync(new ConnectionRetryOptions { MaximumAttempts = 3 }, cancellationToken);

// Create device with transport
await using var device = new DaqifiDevice("My Device", transport);
await device.ConnectAsync(cancellationToken);

// InitializeAsync takes control of the device and stops any stream it was already running.
// Set device.PreserveActiveStream = true first if another session may be streaming — see
// "Connecting stops any stream already running" above.
await device.InitializeAsync(cancellationToken: cancellationToken);

// Now ready to send commands
device.Send(ScpiMessageProducer.GetDeviceInfo);
```

### Connecting and disconnecting without blocking

`ConnectAsync`, `DisconnectAsync` and `DisposeAsync` are the non-blocking forms of `Connect`,
`Disconnect` and `Dispose`. Prefer them on a UI thread: the synchronous disconnect waits (up to ten
seconds) for any command exchange still in flight, which on a UI thread is a visible freeze.

```csharp
// Disposal never blocks the caller — this is the recommended pattern.
await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);
```

A cancelled `ConnectAsync` throws `OperationCanceledException` and leaves nothing half-open — if the
transport had already come up when the cancel landed, it is closed again.

`DisconnectAsync` treats its token differently, and deliberately: cancelling it skips the wait for an
in-flight command exchange and proceeds straight to teardown. It never aborts the disconnect and
never throws `OperationCanceledException`, because a teardown abandoned part-way would leave the
device in an indeterminate state. On return the device is always disconnected.

The synchronous `Connect`, `Disconnect` and `Dispose` remain on the device for code that has no
async caller. They are the only blocking connection members left: `IStreamTransport`,
`IHidTransport` and `DaqifiDeviceFactory` are async-only.

### Cancelling a transport connect

`IStreamTransport` has one connect and one disconnect member:

```csharp
Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default);
Task DisconnectAsync(CancellationToken cancellationToken = default);
```

Cancelling a connect aborts the attempt in flight, and the transport can be connected again
afterwards:

- **TCP** — the dial itself (including the name lookup) is aborted and its socket closed.
- **Serial** — `SerialPort.Open` cannot be interrupted, so it runs on its own thread and is
  abandoned: `ConnectAsync` throws at once and the port is closed when the open returns. The next
  connect waits for that first, for at most `ConnectionRetryOptions.ConnectionTimeout`. An open that
  had already begun may still pulse DTR.

A custom transport must honour the token the same way. `DaqifiDevice.Connect()` and `Disconnect()`
block on these members, with the caller's `SynchronizationContext` set aside, so an implementation
must not need the thread it was called on in order to finish.

`ConnectAsync` and `DisconnectAsync` are declared directly on `IDevice` (not default-interface-method
shims over `Connect`/`Disconnect`), and `IDevice` extends `IAsyncDisposable`, so all three are reachable
through the interface with no cast to `DaqifiDevice`:

```csharp
IDevice device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);
await device.DisconnectAsync(cancellationToken);
await device.DisposeAsync();
```

### Error Handling

```csharp
try
{
    await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);
    device.Send(ScpiMessageProducer.StartStreaming(100));
}
catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "port")
{
    Console.WriteLine("Invalid port number");
}
catch (SocketException ex)
{
    Console.WriteLine($"Connection failed: {ex.Message}");
}
catch (TimeoutException ex)
{
    Console.WriteLine($"Connection timed out: {ex.Message}");
}
catch (OperationCanceledException)
{
    Console.WriteLine("Connection was cancelled");
}
```

#### Telling "the device went away" apart from a bug

Every device operation opens with a connectivity guard. When it fails, it throws
`DeviceNotConnectedException` — a typed exception, so a disconnect can be classified without
matching on the exception message:

```csharp
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;

var sdCard = (ISdCardOperations)device;

try
{
    IReadOnlyList<SdCardFileInfo> files = await sdCard.GetSdCardFilesAsync();
}
catch (DeviceNotConnectedException ex)
{
    // Ordinary and expected: the user pressed Disconnect mid-refresh, or WiFi dropped.
    // Log at warning with reconnect guidance — do NOT raise an error-tracker issue.
    logger.LogWarning(ex, ex.IsShuttingDown
        ? "Device is disconnecting; skipping refresh."
        : "Device is not connected. Reconnect and try again.");
}
catch (InvalidOperationException ex)
{
    // Everything else on this path really is a defect — e.g. calling a text command
    // re-entrantly, or using a device constructed without a transport.
    logger.LogError(ex, "Bug: invalid SD card operation.");
}
```

Notes:

- `DeviceNotConnectedException` derives from `InvalidOperationException`, which is what these
  guards threw before, so existing `catch (InvalidOperationException)` blocks keep working. Order
  the `catch` clauses most-specific-first, as above.
- `IsShuttingDown` is `true` when the guard fired because a `Disconnect()` or `Dispose()` is in
  flight (or already finished) rather than because the device was never connected. Both mean "the
  device is unavailable"; the flag is there for callers that want to suppress a retry prompt when
  the user initiated the disconnect themselves.
- `TransportNotConnectedException` is its sibling, not its base: it reports that the underlying
  stream is gone (a serial unplug, a dropped TCP socket) while the device still believed it was
  connected. Catch `DeviceNotConnectedException` for the device-state case and
  `TransportNotConnectedException` for the transport case — or both, since they classify the same
  way for reporting purposes.

#### Catching what the device refused or failed at

The exceptions that mean the device refused an operation, failed at it, or cannot do it share the
base class `DaqifiDeviceException`, so one `catch` covers them, and `RawDeviceResponse` holds the
lines the device sent about it (empty when it sent none):

```csharp
try
{
    await device.SaveAdcCalibrationAsync();
    var files = await device.GetSdCardFilesAsync();
}
catch (FeatureNotSupportedException ex)
{
    // A derived type first, where it calls for something specific.
    logger.LogWarning(ex, "Update the firmware to use {Feature}.", ex.Feature);
}
catch (DaqifiDeviceException ex)
{
    logger.LogError(ex, "The device reported: {Response}", string.Join(" | ", ex.RawDeviceResponse));
}
```

| Derives from `DaqifiDeviceException` | Reports |
| --- | --- |
| `DeviceCommandFailedException` | A confirmed command or a pulse measurement the device refused, or never answered |
| `ScpiInitializationErrorException` | A SCPI error during `InitializeAsync` |
| `FeatureNotSupportedException` | A feature this firmware or board does not have |
| `SdCardOperationException` and its subclasses | An SD card operation that failed or was refused |
| `DeviceDiagnosticsException` and its subclass | A diagnostics query that failed or could not be read |
| `WifiNotInitializedException` | A WiFi chip that is not initialized yet |
| `DeviceReconnectFailedException` | Automatic reconnect gave up (on `ErrorOccurred`, never thrown) |
| `DeviceIdentityMismatchException` | Initialization could not confirm `ExpectedSerialNumber`, or a reconnect failed its identity check (reported on the reconnect events) |

Connection failures keep the framework type they always had, and need their own `catch`:
`DeviceNotConnectedException` (`InvalidOperationException`), `ChannelPopulationTimeoutException`
(`TimeoutException`, with a `RawDeviceResponse` of its own), `DeviceIdentityTimeoutException`
(`TimeoutException`) and `SerialPortConnectException` (`IOException`). `FirmwareUpdateException` is separate too. `GetAnalogOutputAsync` and
`GetIdentifyAsync` still report a rejected query as a plain `InvalidOperationException`.

### Connection State Monitoring

`IDevice.State` is the one answer to where a device is in its life:

| `DeviceState` | Meaning | `IsConnected` |
|---|---|---|
| `Disconnected` | No session, and nothing is trying to build one | `false` |
| `Connecting` | A connect is opening the transport | `false` |
| `Connected` | The session is up and not initialized | `true` |
| `Initializing` | The initialization sequence is running | `true` |
| `Ready` | Initialization succeeded: the device is usable | `true` |
| `InitializationFailed` | Initialization failed; the session is still up, so it can be retried | `true` |
| `Disconnecting` | A live session is being torn down | `true` |
| `Lost` | The connection dropped without anyone asking for it | `false` |
| `Retrying` | Between automatic reconnect attempts | `false` |
| `Failed` | Automatic reconnection gave up | `false` |
| `Disposed` | The device was disposed. Terminal | `false` |

`Retrying` and `Failed` are only ever reported once reconnection is turned on — see
[Reconnecting automatically after a drop](#reconnecting-automatically-after-a-drop). To ask only
whether there is a session, use `IsConnected`, or `state.IsConnected()` on a value you already hold;
comparing `State` with `Connected` misses a device that has gone on to `Ready`.

`StateChanged` is raised for every change:

```csharp
using var transport = new SerialStreamTransport("COM3");
await using var device = new DaqifiStreamingDevice("Device", transport);

device.StateChanged += (sender, args) =>
{
    Console.WriteLine($"{args.PreviousState} -> {args.CurrentState}");

    if (args.CurrentState == DeviceState.Ready)
    {
        Console.WriteLine("Device is usable");
    }
};

await device.ConnectAsync();     // Disconnected -> Connecting -> Connected
await device.InitializeAsync();  // Connected -> Initializing -> Ready
```

`DaqifiDeviceFactory` connects and initializes before it hands a device over, so a handler attached
to one of its devices starts from `Ready`.

Events arrive one at a time, in the order the changes were made, on an arbitrary thread. A change made
while a handler runs, by that handler or by another thread, is raised after the handler returns. So a
handler must not wait for a later event, and `device.State` may already be further on than
`args.CurrentState`.

`Connecting` and `Disconnecting` are raised by a connect or disconnect that is still running and waits
for the handler. A handler of these two must not block on another connect or disconnect made from
another thread, which cannot start until this one ends. For every other event it may.

### Detecting a dropped connection

`DeviceState.Lost` means the connection ended without anyone asking it to — the USB cable was
pulled, the device lost power, the network dropped. `Disconnect()` reports
`DeviceState.Disconnected` instead, never `Lost`, so the two are always distinguishable.

Neither OS handle is a liveness signal on its own: `SerialPort.IsOpen` stays `true` after a USB
device is physically unplugged, and `TcpClient.Connected` describes the last completed operation
rather than the current link. The transports therefore watch for a drop directly, and the detection
time is bounded:

| Transport | Drop | Reported within |
|---|---|---|
| Serial | Cable unplugged / device re-enumerated | **~3 s** — port-presence poll (1 s cadence, 2 consecutive misses) |
| Serial | Reads or writes failing while traffic flows | **< 1 s** — 5 consecutive I/O failures with no successful transfer between them |
| TCP | Peer closed, connection reset | **< 1 s** — same I/O fault escalation |
| TCP | Link silently severed (power loss, WiFi drop) | **~20 s** — TCP keep-alive (10 s idle, 3 s probes, 3 retries) |

Both serial detectors are cross-platform and behave identically on Windows, macOS, and Linux: port
presence is `SerialPort.GetPortNames()` (falling back to the device node on Unix), with no WMI or
other OS-specific device-change watcher. The presence poll is armed only if the port is visible to
that probe at connect time, so an exotic port-name spelling disables the check rather than
producing a false drop.

A single failed read never disconnects anything. Escalation requires a *run* of failures with no
successful transfer in between, so a stream that glitches and recovers stays connected. A read or
write *timeout* is not a failure at all — it is what an idle or momentarily busy device looks
like. To disable the serial presence poll and rely on I/O escalation alone, construct the transport
with `new SerialTransportOptions { LivenessCheckInterval = TimeSpan.Zero }`.

When a drop is detected the transport closes its handle, so `IsConnected` already reads `false` by
the time `StateChanged` fires. The device's message consumer and producer are *not* stopped
automatically — call `Disconnect()` (or `Dispose()`) once you have handled `Lost` to release them.

`Lost` is raised on an internal thread — the reader loop or the liveness timer, whichever detected
the drop — so treat the handler like any background callback: do the minimum, and push teardown or
reconnection onto your own thread rather than blocking inside it.

```csharp
device.StateChanged += (_, e) =>
{
    if (e.CurrentState != DeviceState.Lost) return;
    _ = Task.Run(() => device.Disconnect());   // don't tear down inside the callback
};
```

Because that callback runs on a background thread, a UI handler that touches a bound control from it
throws — so the raise is isolated. A `StateChanged` subscriber that throws cannot stop the
transition, cannot stop automatic reconnection from starting, and cannot keep the transport from
releasing its handle; the exception is reported on `ErrorOccurred` as
`DeviceErrorSource.StateNotification` and written to the device logger. Each subscriber is isolated on
its own, so the others still hear about the change.

Custom transports can opt into the same escalation by implementing `ITransportHealthSink`; the
reader and writer loops report every read/write outcome to a transport that does.

The failures that feed this escalation are also reported individually, as they happen, on
`IDevice.ErrorOccurred` — see [Error Surface](#error-surface). That event is diagnostics only;
`DeviceState.Lost` remains the single signal that means "the connection is over".

### Reconnecting automatically after a drop

By default a drop is where the story ends: `Lost` is reported and nothing else happens. Set
`ReconnectOptions` and the device will rebuild the session by itself — reconnect the transport,
re-initialize, put the channel configuration back, and restart a stream that was interrupted — with
no code from you in the loop.

```csharp
device.ReconnectOptions = ReconnectOptions.Default;   // 5 attempts, 1 s backing off to 30 s

device.Reconnected += (_, e) =>
    Console.WriteLine($"back after {e.Outage.TotalSeconds:0.#}s (attempt {e.AttemptNumber})");

device.ReconnectFailed += (_, e) =>
    Console.WriteLine($"gave up after {e.AttemptsMade} attempts: {e.LastError?.Message}");
```

`ReconnectOptions.Fast` and `ReconnectOptions.Resilient` are ready-made policies for links that
blip briefly and for unattended long runs respectively; build your own for anything else.
`ReconnectOptions.Disabled` (the default) says so explicitly.

**What you can watch.** `ReconnectAttempt` fires before each attempt with its number and the wait
that precedes it; `Reconnected` fires once the session is fully back; `ReconnectFailed` fires when
it stops without one. `State` follows along, so a UI can show progress without subscribing to
anything new:

| `State` | Meaning |
|---|---|
| `Lost` | The drop was detected. Also where a cancelled reconnect leaves the device. |
| `Retrying` | Waiting out the backoff before the next attempt. |
| `Ready` | The session is up and initialized again. The channel configuration and the stream are restored after that; `Reconnected` fires when they are back. |
| `Failed` | Every attempt failed. Terminal — nothing more will be tried. |

Running out of attempts is deliberately hard to miss: as well as `ReconnectFailed` and the `Failed`
state, it is logged as an error and raised on `ErrorOccurred` with source
`DeviceErrorSource.Reconnect`, carrying a `DeviceReconnectFailedException` whose inner exception is
whatever ended the final attempt.

**What gets restored.** Only what the library itself owns:

- the set of enabled channels (analog and digital),
- the streaming frequency, and
- an active stream, unless `ResumeStreaming` is turned off.

It does not matter whether you established that state through the typed API
(`EnableChannels`, `StartStreaming`) or by sending the SCPI yourself with
`Send(ScpiMessageProducer.StartStreaming(...))` — the device recognizes its own streaming and
ADC-enable commands whichever way they were sent, so a session driven entirely by raw commands is
restored just the same. The one exception is the global DIO enable: it is a single switch for the
whole port rather than a per-channel mask, so sending it directly tells the device nothing about
*which* digital channels you wanted. Use `EnableChannels` for those.

**What does not.** Everything else is the device's own state, and Core does not presume to know
what it should be after an outage of unknown length:

- DIO directions and output levels, PWM enable/duty/frequency, analog outputs, and calibration
  written only to device RAM (each connect does ask the device which pins have PWM running, so
  `IsPwmEnabled` says what it does). A board keeps an output on when a connection ends, and its status
  gives the direction of a terminal but not its level: ask with `GetHighDigitalChannelsAsync()`;
- an SD card logging session — the device keeps logging or does not, entirely on its own;
- **any operation that was in flight.** An SD card download interrupted by a drop fails, and is
  neither resumed nor retried; run it again once `Reconnected` says the device is back.

A resumed stream is a genuinely new session: timestamp reconstruction re-anchors and the gap
detector resets, because the device's tick counter may well have restarted while it was away.
`Reconnected.Outage` is the measure of the interruption, not a `GapDetected` event.

**Same endpoint only.** Reconnection re-opens the endpoint the device was already using. It cannot
follow a device that moved: a serial device that comes back on a different port path, or one whose
IP address changed after a reboot, is a new endpoint and needs a fresh `DaqifiDeviceFactory`
connect. Failing over from one transport to another (USB to WiFi, say) is out of scope.

**Unplugging and plugging back in.** Two opt-in settings cover a USB board that is unplugged and
plugged back in. `ReplugTimeout` lets the loop wait for the serial port to come back instead of
failing attempts against a port that is not there: an attempt that finds the port gone waits for
it, and neither the wait nor an open that fails because the port vanished uses up an attempt,
until the port is listed again or the timeout (counted from the drop) runs out, which ends the
loop with a `TimeoutException`. Windows can keep listing the port while the cable is out, so an open
that fails on a listed port is free too until the timeout. `RequireSameIdentity` makes each attempt ask the board that
answers which unit it is — a status request and nothing else — and check that it has the serial
number (or MAC address) of the one that was lost, before initializing it. A different board on
the port fails the attempt with a `DeviceIdentityMismatchException` and is left exactly as it was
(its stream keeps running, nothing is configured on it); the next attempt may find the right
board back.

```csharp
device.ReconnectOptions = new ReconnectOptions
{
    Enabled = true,
    ReplugTimeout = TimeSpan.FromMinutes(2),
    RequireSameIdentity = true
};
```

**Stopping it.** `CancelReconnect()` stops the loop at its next checkpoint and leaves the device on
`Lost`; `Disconnect()` and `Dispose()` do the same and then tear down. A caller-issued `Connect()`
or `Disconnect()` always wins — the loop unwinds without touching the session the caller
established, and a `Disconnect()` issued from inside a `Lost` handler stops the reconnect before it
even starts.

Which is the other half of the rule: with reconnect enabled, **stop tearing down on `Lost`
yourself**. The teardown shown under [Detecting a dropped
connection](#detecting-a-dropped-connection) is for devices without a reconnect policy. Here the
device does it for you, between attempts, and doing it as well just cancels the recovery you asked
for.

```csharp
device.ReconnectOptions = new ReconnectOptions
{
    Enabled = true,
    MaximumAttempts = 10,
    InitialDelay = TimeSpan.FromSeconds(2),
    MaximumDelay = TimeSpan.FromMinutes(1),
    ResumeStreaming = true
};
```

All three events are raised on a background thread, and a handler that throws is caught and
ignored — it cannot stop a reconnect in progress.

### Working with Device Metadata

After initialization, device metadata is populated:

```csharp
await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);

// Access device information
Console.WriteLine($"Part Number: {device.Metadata.PartNumber}");
Console.WriteLine($"Serial Number: {device.Metadata.SerialNumber}");
Console.WriteLine($"Firmware: {device.Metadata.FirmwareVersion}");

// Check capabilities
var caps = device.Metadata.Capabilities;
Console.WriteLine($"Analog Inputs: {caps.AnalogInputChannelCount}");
Console.WriteLine($"Digital I/O: {caps.DigitalChannelCount}");
```

`Metadata` is an immutable snapshot. The device replaces it whole when a status message arrives, so
a snapshot never mixes two messages, whichever thread reads it. Read `device.Metadata` again for the
latest values. To keep a changed copy of your own, use a `with` expression:

```csharp
var mine = device.Metadata with { IpAddress = "192.168.1.100" }; // does not change the device
```

A subclass that stands in for a device, such as a simulator or a test double, sets its metadata with
the protected `UpdateMetadata`:

```csharp
UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.9.1" });
```

### Streaming Data

Three ways to consume streamed data: decoded per-channel samples via `IChannel.SampleReceived`
(event, recommended for most consumers), a pull-based async stream via `StreamSamplesAsync`
(`await foreach` with cancellation and backpressure), or the raw protobuf frame via `MessageReceived`
(for hand-decoding or bridging into another pipeline).

#### Per-channel samples (recommended)

While a stream is active, `DaqifiStreamingDevice` decodes every frame and raises `SampleReceived` on
each enabled channel — no protobuf field names or ADC bitmasks to interpret client-side. Decoding is
gated on the device's own `IsStreaming` flag and each channel's `IsEnabled` flag.

```csharp
using Daqifi.Core.Channel;
using Daqifi.Core.Device;

await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);

var ai0 = device.GetChannelsSnapshot().First(c => c.Type == ChannelType.Analog && c.ChannelNumber == 0);
ai0.SampleReceived += (sender, e) =>
{
    Console.WriteLine($"{e.Channel.Name}: {e.Sample.Value} (raw: {e.Sample.RawValue}, {e.Sample.Timestamp})");
};

device.EnableChannel(ai0);
device.SampleRateHz = 100; // Hz
device.StartStreaming();

await Task.Delay(TimeSpan.FromSeconds(10));

device.StopStreaming();
```

`IDataSample.Value` is already scaled (volts for analog, 0/1 for digital). `RawValue` carries the raw
ADC count or bit when one exists — every supported firmware streams raw ADC counts, on USB and WiFi
alike, so a streamed analog sample always carries one and its `Value` is the result of Core's own
calibration formula. `DeviceTimestamp` carries the raw device tick count alongside the
rollover-adjusted host `Timestamp`. A stray frame that arrives outside a streaming session is still
re-raised via `MessageReceived` but is not decoded into samples. `GetChannelsSnapshot()` is used
above (rather than the live `Channels` property) because the channel list can be repopulated
concurrently when a new device status message arrives.

#### Engineering units (`ChannelScaling`)

A raw reading is volts; what the terminal is actually measuring depends on what is wired to it. Give
an analog channel a `ChannelScaling` and every sample decoded from then on carries the converted
reading and its unit alongside the volts:

```csharp
using Daqifi.Core.Channel;

var ai0 = device.GetChannelsSnapshot().First(c => c.Type == ChannelType.Analog && c.ChannelNumber == 0);

// 0-5 V from a 0-100 PSI transducer.
((IScaledChannel)ai0).Scaling = new ChannelScaling(gain: 20.0, offset: 0.0, unit: "PSI");

ai0.SampleReceived += (sender, e) =>
{
    // e.g. "AI0: 49.6 PSI (2.48 V)"
    Console.WriteLine($"{e.Channel.Name}: {e.Sample.ScaledValue} {e.Sample.Unit} ({e.Sample.Value} V)");
};
```

- `Value` is unchanged — the volts the device reported. `ScaledValue` is `Value * Gain + Offset`, and
  equals `Value` when no scaling is configured, so existing consumers see exactly what they saw before.
- `Scaling` is immutable and is stamped onto each sample as it is decoded, so reconfiguring a channel
  never retroactively reinterprets readings that were already taken. Nothing is mutated in place.
- Reading the device's capability document (which `InitializeAsync` does on connect, firmware v3.5.0+)
  fills in the device's own unit — `"V"` on a Nyquist — as an identity scaling, so `Unit` is populated
  before anyone configures anything. It never overwrites a scaling you have set.
- A configuration whose arithmetic overflows for a particular reading yields the unscaled value for
  that reading rather than `NaN`/`Infinity`; the decode thread never throws over scaling.
- `IScaledChannel` is a capability interface — test for it with `if (channel is IScaledChannel scaled)`.
  Digital channels do not implement it (a pin's 0/1 state has no engineering quantity to convert).

#### Live async stream (`await foreach`)

`StreamSamplesAsync` exposes the same decoded samples as an `IAsyncEnumerable<LiveSample>`, so a
consumer can pull them with `await foreach` — the idiom the SD-card/export paths already use — with
cancellation and backpressure instead of hand-building an event/queue bridge. Each `LiveSample` pairs
the decoded `IDataSample` with the `IChannel` that produced it.

```csharp
await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);

device.EnableChannels(device.GetChannelsSnapshot().Where(c => c.Type == ChannelType.Analog));
device.SampleRateHz = 100; // Hz
device.StartStreaming();

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await foreach (var s in device.StreamSamplesAsync(cancellationToken: cts.Token))
{
    Console.WriteLine($"{s.Channel.Name}: {s.Sample.Value} (tick {s.Sample.DeviceTimestamp})");
}
```

Samples are buffered in a bounded channel (`DefaultLiveSampleBufferCapacity`, override via the
`bufferCapacity` argument) with a **drop-oldest** overflow policy — if the consumer falls behind, the
oldest buffered samples are discarded (memory never grows unbounded) and `DroppedLiveSampleCount`
increments; the decode thread is never blocked. Cancelling the token takes no further samples, yields
the ones already buffered, then ends the enumeration (surfaced as `OperationCanceledException`) and
unsubscribes, but does **not** stop the device stream — call `StopStreaming()` for that. This is additive: `SampleReceived` and `MessageReceived` are unaffected.

**An enumeration is bound to the connected session it starts in.** Samples only ever arrive on one, so
the loop ends as soon as the device stops being connected, after yielding whatever was already
buffered:

| What happened | What the `await foreach` does |
| --- | --- |
| `Disconnect()` / `DisconnectAsync()` / `Dispose()` | Ends normally |
| Unplug, WiFi loss, a reconnect that gave up | Throws `DeviceNotConnectedException` |
| Started while the device is not connected | Throws `DeviceNotConnectedException` on the first `MoveNextAsync` |
| Token cancelled | Throws `OperationCanceledException`, as before |

A drop is deliberately not silent: an acquisition cut short by a pulled cable must not look identical
to one that finished. Automatic reconnection (`ReconnectOptions`) does **not** resume an enumeration —
the drop ends it, and a consumer that wants live samples from the restored session starts a new
`await foreach` once `State` reads `Ready` again.

#### Raw protobuf frames

```csharp
using Daqifi.Core.Communication.Messages; // DaqifiOutMessage

await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);

var sampleCount = 0;
device.MessageReceived += (sender, e) =>
{
    DaqifiOutMessage msg = e.Message;
    if (msg.AnalogInData.Count > 0)
    {
        sampleCount++;
        Console.WriteLine($"Sample {sampleCount}: {string.Join(", ", msg.AnalogInData)}");
    }
};

// Enable channels (decimal bitmask: each bit enables a channel)
device.Send(ScpiMessageProducer.EnableAdcChannels(3)); // Channels 0 and 1 (bitmask 0b11 = 3)

// Start streaming at 100 Hz
device.Send(ScpiMessageProducer.StartStreaming(100));

// Stream for 10 seconds
await Task.Delay(TimeSpan.FromSeconds(10));

// Stop streaming
device.Send(ScpiMessageProducer.StopStreaming);
Console.WriteLine($"Received {sampleCount} samples");
```

### Channel Management

`IStreamingDevice` exposes device-level channel methods that operate over the device's own
`Channels` collection, so callers no longer need to hand-encode the ADC enable bitmask. Enabling
or disabling analog channels recomputes the full `ENAble:VOLTage:DC` bitmask internally; digital
channels are toggled via the global DIO enable.

`Channels`/`GetChannelsSnapshot()`, along with the rest of the members below, are declared directly
on `IStreamingDevice` (#333) — no cast to the concrete device type needed, whether `device` came
from `DaqifiDeviceFactory` or is held only as an `IStreamingDevice` reference.

```csharp
using Daqifi.Core.Channel;

// Channels are populated after a status message is received from the device. Channels itself is
// a live view that can be repopulated concurrently on the consumer thread, so a snapshot (rather
// than the live property) is what's safe to run LINQ queries against off that thread.
var channels = device.GetChannelsSnapshot();
var ai0 = channels.First(c => c.Type == ChannelType.Analog && c.ChannelNumber == 0);
var ai2 = channels.First(c => c.Type == ChannelType.Analog && c.ChannelNumber == 2);

// Enable analog input channels (the device receives the combined bitmask, e.g. "5").
device.EnableChannels(new[] { ai0, ai2 });

// Disable a single channel — the recomputed mask reflects the remaining enabled channels.
device.DisableChannel(ai0);

// Turn everything off.
device.DisableAllChannels();

// Analog output (NQ3 only); the voltage is applied immediately. The channels come from the
// device's capability document, so a device without a DAC has none.
var dac0 = channels.OfType<IAnalogOutputChannel>().FirstOrDefault(c => c.ChannelNumber == 0);
if (dac0 is not null)
{
    device.SetAnalogOutput(dac0, 2.5);
}

// Reboot the device (also disconnects, since the device drops its link while restarting).
device.Reboot();
```

Digital I/O and PWM recipes live in the root README
([Digital output](RECIPES.md#digital-output), [PWM output](RECIPES.md#pwm-output)).
The `SetDio*` / `SetPwm*` members are on `IStreamingDevice` the same way the enable/disable
calls above are.

> Channel objects passed to these methods must belong to the device's `Channels` collection (so the
> internal state and bitmask stay in sync).

Channel state is read-only: `IsEnabled`, `Direction`, the PWM mode and the duty cycle change through
these methods, and through what the device reports. It changes once the command has gone out, which
is as the method returns unless another caller's operation has the device (see
[Thread safety](#thread-safety)). A command that is dropped instead changes nothing.

`Reboot()` sends and disconnects without knowing whether the device took the command;
`await device.RebootAsync(cancellationToken)` waits to see whether the device restarts or answers instead.
If another operation has the device for 10 seconds, `Reboot()` sends nothing, throws `TimeoutException`
and leaves the connection open.

### Switching an output from a rule

`OutputRuleSet` decides the level of one digital output from the values that its rules look at. It does no
I/O: give it the values, call `TakeLevel()` regularly, and send what that returns.

```csharp
using Daqifi.Core.Automation;

// High while AI0 is above 3 V, low below 2.8 V, and low when the values stop.
var rule = new OutputRule(LimitSide.Above, level: 3, hysteresis: 0.2,
    outputLevel: true, switchesBack: true, levelWhenBlind: false);
var rules = new OutputRuleSet([rule], silence: TimeSpan.FromSeconds(5));

// For each value of AI0:
rules.AddValue(0, value);

// Some times in a second, also when no value came:
if (rules.TakeLevel() is { } level)
{
    device.SetDioValue(pin, level);
}

// Before the stream stops or the device disconnects:
rules.End();
if (rules.TakeLevel() is { } last)
{
    device.SetDioValue(pin, last);
}
```

A level that stays the same is not sent again, and two levels are at least 500 ms apart. The set is not safe for
use from several threads at the same time. When the link or the program fails, the board keeps the last level that
it was given, so do not use a rule as a safety device.

### Feature support

Some surfaces are board- or firmware-gated. Branch on `device.Supports(DeviceFeature)`, a member
of `IDevice` — do not compare firmware strings yourself. `Supports` answers for the device, not for the
link it is on, and not every gated call enforces its own gate in every case:

- **SD list / download / delete and the storage-space query** enforce theirs, and only on a
  WiFi/TCP link: there they throw `FeatureNotSupportedException` (feature, required version,
  reported version, board) unless the device supports `SdFileTransferOverWifi`. Over USB
  that gate does not apply — the SD card is reachable on any supported firmware.
- **CRC-protected SD writes** (`SetSdCardCrcProtectionAsync` / `GetSdCardCrcProtectionAsync`)
  enforce theirs on every link: below firmware v3.9.0, or on a board with no SD slot, they throw
  `FeatureNotSupportedException` for `SdCardCrcProtection` before sending anything. Protection
  costs about two thirds of the SD write speed, makes WiFi commands stall during an SD log, and
  is forgotten every time the device boots: Core does not re-apply it, so set it after each
  connect.
- **`SetAnalogOutput`** enforces its gate only once the board is identified: on a Nyquist 1 or 2,
  or a custom board whose capability document lists no analog output, it throws `FeatureNotSupportedException` for `AnalogOutput` before
  sending anything, but while the board is still unidentified it sends the command anyway,
  and a board without a DAC rejects it on the device without an exception reaching you.

One more subtlety: board and hardware requirements are only evaluated once the board is
identified. While `device.Metadata.DeviceType` is still `Unknown` (no part number reported
yet) and the board has not described itself, `Supports` does not hold that against the device — the firmware-version requirement
still applies, but a board-only gate such as `AnalogOutput` answers `true`. Where nothing
downstream will refuse the call, require an identified board too.

```csharp
await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);

// Ask before you offer it: of the Nyquist boards only the Nyquist 3 has analog outputs, and a custom
// board can have them too. The channel is there only when the board has described it.
if (device.Supports(DeviceFeature.AnalogOutput)
    && device.GetChannelsSnapshot().OfType<IAnalogOutputChannel>().FirstOrDefault() is { } output)
{
    device.SetAnalogOutput(output, 2.5);
}

// SdFileTransferOverWifi (firmware newer than 3.10.0 plus SD and WiFi hardware) is the gate only
// on a network link. Don't ask it over USB: it would say no for a 3.10.0 device whose SD card USB
// reads fine. When it says no over WiFi, tell the user to connect by USB.
if (device.IsUsbConnection || device.Supports(DeviceFeature.SdFileTransferOverWifi))
{
    var files = await device.GetSdCardFilesAsync();
}
```

For the SD calls you can also skip the check and let the call tell you — the exception
carries everything needed to say why, which is usually what a UI wants to show:

```csharp
try
{
    var files = await device.GetSdCardFilesAsync();
}
catch (FeatureNotSupportedException ex)
{
    // RequiredVersion is set only when the firmware is what falls short. A board or hardware
    // shortfall leaves it null, since no upgrade would help. (ex.Message already covers both.)
    var why = ex.RequiredVersion is { } required
        ? $"needs firmware {required}, device reports {ex.ActualVersion}"  // e.g. 3.7.0 vs 3.6.1
        : $"not available on this hardware ({ex.Board})";
    Console.WriteLine($"{ex.Feature}: {why}");
}
```

`DaqifiDeviceFactory` returns `DaqifiStreamingDevice`, which inherits `Supports` from
`DaqifiDevice` and adds `IsUsbConnection`. Neither is declared on `IStreamingDevice`, so code
holding only the interface needs the concrete type. `IsUsbConnection` asks the transport
(`IStreamTransport.IsUsbConnection`), which every transport must implement: a custom transport
over a USB link returns `true`. The requirement table and `-113` backstop live in [ADR 0001](adr/0001-firmware-feature-gating.md) — this is the call-site
pattern only.

## SCPI Commands

Use `ScpiMessageProducer` for device commands:

```csharp
// Device control
device.Send(ScpiMessageProducer.TurnDeviceOn);
device.Send(ScpiMessageProducer.GetDeviceInfo);

// Streaming control
device.Send(ScpiMessageProducer.StartStreaming(1000));  // Start at 1000 Hz
device.Send(ScpiMessageProducer.StopStreaming);

// Channel configuration
device.Send(ScpiMessageProducer.EnableAdcChannels(255)); // Enable 8 channels (bitmask 0xFF = 255)
device.Send(ScpiMessageProducer.DisableDeviceEcho);
device.Send(ScpiMessageProducer.SetProtobufStreamFormat);
```

## Device Diagnostics

`IDeviceDiagnostics` (implemented by `DaqifiStreamingDevice`) is a typed wrapper over the firmware's
logging and diagnostics SCPI surface — the system log, runtime log levels, SCPI command history,
error-queue depth, and streaming/memory performance counters. These values originate **on the
device**; this is not a client-side instrumentation framework.

`DaqifiDeviceFactory` returns `DaqifiStreamingDevice` directly, which implements
`IDeviceDiagnostics` — no cast needed to reach these members.

```csharp
using Daqifi.Core.Device;
using Daqifi.Core.Device.Diagnostics;

await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);

// System log (reading the log also clears the device buffer).
IReadOnlyList<SystemLogEntry> log = await device.DrainSystemLogAsync();
foreach (var entry in log) Console.WriteLine(entry.Message);
await device.ClearSystemLogAsync();

// Runtime log levels. The returned setting reflects the level actually applied, which a module's ceiling may cap.
LogLevelSetting applied = await device.SetLogLevelAsync("STREAM", DeviceLogLevel.Info);
Console.WriteLine($"{applied.Module}: {applied.Level} (ceiling {applied.Ceiling})");

// SCPI command history (oldest first — the device numbers lines backwards from
// the present, so the newest command is last) and error-queue depth (non-destructive).
IReadOnlyList<string> history = await device.GetCommandHistoryAsync();
int queuedErrors = await device.GetSystemErrorCountAsync();

// Performance counters. Headline fields are typed (nullable when the running
// firmware doesn't emit them); the full set is available via Values.
StreamStats stream = await device.GetStreamStatsAsync();
Console.WriteLine($"Samples: {stream.TotalSamplesStreamed}, dropped: {stream.QueueDroppedSamples}");
// Unrounded loss. The firmware's own SampleLossPercent (in Values) is a whole
// number, so any loss under 1% reads 0 there.
Console.WriteLine($"Loss: {stream.PreciseSampleLossPercent:0.###}%");

MemoryDiagnostics mem = await device.GetMemoryDiagnosticsAsync();
Console.WriteLine($"Heap free: {mem.HeapFree}/{mem.HeapTotal}");
foreach (var (key, value) in mem.Values) Console.WriteLine($"{key} = {value}");
```

Notes:
- The `StreamStats`/`MemoryDiagnostics` parsers are **forward-compatible**: the device emits a set of
  `Key=Value` lines whose membership grows between firmware versions, so every numeric pair is exposed
  through `Values` and the typed properties return `null` for fields the running firmware omits.
- Each call runs as a text command (the device's reader frames reply lines instead of protobuf for the
  exchange, like the SD and LAN-chip queries). Avoid issuing them concurrently.
- **Query while the device is not streaming.** These calls do not stop an active capture, but the
  firmware does not stop either: while Core's reader frames the reply as text, the device keeps
  emitting stream frames, and they arrive in the reply as unreadable lines (and are lost to the stream). A mid-capture call
  is therefore opportunistic — it may fail, and stopping the stream is the only way to be sure of a
  clean read.
- A `DeviceDiagnosticsException` (carrying `RawDeviceResponse`) is thrown when the device returns a
  SCPI error or an unparseable response for the structured queries. Its subclass
  `DeviceDiagnosticsCorruptedResponseException` is thrown by the four counter queries
  (`GetStreamStatsAsync`, `GetMemoryDiagnosticsAsync`, `GetSystemErrorCountAsync`, `SetLogLevelAsync`)
  when the reply arrived with stream frames welded into it — previously those queries silently dropped
  the mangled line and reported the rest as a complete reading.
- `SYSTem:OS:Stats?` (FreeRTOS task stats) is intentionally **not** wrapped: it is commented out in the
  current firmware. It can be added once the firmware re-enables it.

## Thread Safety

`DaqifiDevice` and `DaqifiStreamingDevice` are safe to use from multiple threads. The contract has
three parts, and the third one is the part people get wrong.

### 1. Any single operation is safe to call from any thread

Enable a channel on one thread, drive a DIO pin on another, run a text query on a third — nothing
you can do with individual calls will produce corrupt SCPI on the wire, and a query's reply always
belongs to that query. Core enforces this itself:

- Every string command goes onto one background queue drained by one writer thread, so two commands
  can never be spliced together mid-command.
- Text queries (SD card listings, diagnostics, LAN chip info, the capability document — anything
  that reads a reply) run one at a time per device. They take the device's operation lock, and a
  `Send()` from another thread while one is running is **held back and delivered afterwards** rather
  than written into the middle of somebody else's answer.

```csharp
// Safe. Nothing here needs coordinating.
Parallel.For(0, 10, i => device.Send(ScpiMessageProducer.GetDeviceInfo));
```

### 2. A sequence that must not be split goes in `RunExclusiveAsync`

The one thing a single call cannot express is "these commands belong together". Two threads each
doing set-value-then-set-direction can have their commands interleaved, and the pin ends up in a
state neither thread asked for. Wrap the sequence:

```csharp
await device.RunExclusiveAsync(_ =>
{
    streaming.SetDioValue(channel, true);
    streaming.SetDioDirection(channel, ChannelDirection.Output);
    return Task.CompletedTask;
});

// Bodies can be async and can return a value. Text queries nest freely inside —
// the lock is reentrant on the same logical flow.
var (space, files) = await device.RunExclusiveAsync(async ct =>
{
    var storage = await sd.GetSdCardStorageAsync(ct);
    return (storage, await sd.GetSdCardFilesAsync(ct));
});
```

The lock does not lift the rules of the calls inside it: while an SD log runs,
`GetSdCardStorageAsync` and `GetSdCardFilesAsync` throw `SdCardBusyException`, in a body as well.

While the body runs, other threads' `Send()` calls are deferred (they still return immediately) and
other threads' text queries wait. Keep bodies short, and do not start background work inside one:
a `Task.Run` launched from the body inherits the flow's ownership of the lock, so its commands would
*not* be deferred and could still interleave.

The deferred backlog is capped at `DaqifiDevice.DefaultMaximumDeferredSends` (1024) messages and
overflows **drop-oldest**. This only matters for the genuinely long exclusive operations — an SD card
download of a large file can take hours, a firmware update many minutes — where a UI or agent polling at even
10 Hz would otherwise park tens of thousands of commands and then fire all of them at the device at
once. Keeping the newest is the right way round for the level-setting commands that get parked ("set
this pin", "set that duty cycle"), where a superseded instruction is worth less than the memory it
costs. Discards are counted by `device.DroppedDeferredSendCount`; a non-zero and growing value means
you are commanding faster than the operation in progress can let the commands out.

To know that deferred commands are done with, await `device.WhenHeldBackSendsSettledAsync()`. It
completes when every message deferred at the time of the call has gone out or was dropped, and when
the connection ends.

`RunExclusiveAsync` is per device. Two devices always run in parallel — there is no global lock.

### 3. Connect / Disconnect / Dispose serialize themselves, but do not wait forever

The device never drives its transport from two threads at once, so you do not have to funnel
lifecycle calls through one thread. What you should know:

- `Connect()` throws `TimeoutException` if another connect or disconnect is still in flight after
  10 seconds. Nothing was opened, so retrying is safe.
- `Disconnect()` / `Dispose()` give an in-flight text query or `RunExclusiveAsync` block a bounded
  courtesy wait (10 seconds) and then tear down regardless. A teardown that waited forever would
  hang on a wedged serial port, which is worse. Calling `Disconnect()` from *inside* your own
  `RunExclusiveAsync` body is fine and does not wait at all.
- Deferred sends belonging to an operation that was still running when the device went away are
  logged and dropped, consistent with `Send()` never having guaranteed delivery.

### What is *not* covered

- Streaming callbacks (`StreamSamplesAsync`, sample events, decode) never take the operation lock
  and are never blocked by it. A live stream keeps flowing while control operations run.
- `IChannel` objects are shared, and change as commands and status messages do. Reading `channel.IsEnabled` while another thread
  reconfigures it can give you a torn view; use `GetChannelsSnapshot()` for a consistent one.
- Two `DaqifiDevice` instances pointed at the *same* physical unit over two transports are two
  independent locks and will fight. Use `DaqifiDeviceRegistry`, which detects that duplicate.

### Reference implementation

`src/Daqifi.Mcp/DaqifiAgent.cs` is the worked example of a fully concurrent consumer: the MCP
transport dispatches tool calls in parallel, and every multi-command tool goes through
`RunExclusiveAsync`. Its remaining `SemaphoreSlim` guards only its own connection registry, not the
devices.

## Delivery Failures

`Send()` is fire-and-forget: it queues the message and returns before the background thread
writes it, so delivery is not guaranteed. If the write fails — including a timeout, meaning the
device isn't draining its receive buffer right now — `Send()` does not throw. `DaqifiDevice` logs
a warning through its `ILogger` for every failed write, and code that needs to react to a
delivery failure (not just read it from logs) can subscribe to `DaqifiDevice.SendFailed`:

```csharp
device.SendFailed += (_, e) =>
{
    Console.WriteLine($"Delivery failed (timeout: {e.IsTimeout}): {e.Error.Message}");
};
```

A single failed write does not stop the queue: the producer keeps draining the remaining
messages regardless of whether anything observes the failure.

`Send()` also never blocks — including when another thread holds the device (see Thread Safety
above), where the message is held back and queued as soon as that finishes. So "returned" has always
meant "accepted", never "delivered", and now it can also mean "delivered a little later".

## Error Surface

Reading from the device and decoding its frames both happen on background threads, where an
exception has nobody to throw to. Those failures used to be invisible: a stream that could not be
read and a stream that could not be decoded both looked exactly like a device sending nothing.
`IDevice.ErrorOccurred` is the one place to answer *"why am I getting no samples"*.

```csharp
device.ErrorOccurred += (_, e) =>
{
    Console.WriteLine($"[{e.Source}] {e.Error.Message}");
    if (e.SuppressedCount > 0)
    {
        Console.WriteLine($"  ...and {e.SuppressedCount} more like it since the last report");
    }
};
```

`DeviceErrorEventArgs.Source` says which stage failed:

| Source | What it means |
|---|---|
| `MessageConsumer` | A read from the transport stream failed, a frame could not be parsed, or a `MessageReceived` or `ChannelsPopulated` subscriber threw. That frame is still decoded, and the other subscribers still get it |
| `StreamDecode` | A streaming frame could not be decoded into channel samples, and is dropped; or a `SampleReceived` handler threw on one, and every other subscriber still gets it. The stream continues |
| `StateNotification` | A `StateChanged` subscriber threw. The state change itself still completed |
| `Reconnect` | Automatic reconnection ran out of attempts (see [Reconnecting automatically after a drop](#reconnecting-automatically-after-a-drop)) |

### Observational, never escalating

Raising this event changes nothing about what the device does. There is no tear-down, no retry, no
`State` change, and per-frame isolation is unchanged — a single malformed frame is still dropped on
its own without disturbing the stream. Deciding that a link is genuinely dead is a separate
mechanism with its own signal: `DeviceState.Lost` on `StateChanged` (see
[Detecting a dropped connection](#detecting-a-dropped-connection)). The two often fire together on a
real drop — the same failing reads feed both — but neither implies the other, and an `ErrorOccurred`
on its own is not a reason to reconnect.

Every error is also written to the device's `ILogger` at warning level, so it stays visible with no
subscriber attached.

### Throttle policy

A systematic failure repeats at the frame rate, so raises are collapsed per **bucket**, where a
bucket is (`Source`, exception type):

- The **first** occurrence in a bucket is always raised, immediately.
- After that, a bucket raises **at most once every five seconds**. Occurrences in between are
  counted and reported as `SuppressedCount` on the next raise — so a storm shows up as a number
  rather than as thousands of events.
- Buckets are independent: a *new* kind of failure is raised at once even while another kind is
  being collapsed.
- Connecting resets the throttle, so a reconnect reports its first failure immediately.

### Decode failure counter

`DaqifiStreamingDevice.DecodeFailureCount` is the always-on companion to the event: the number of
frames in the current streaming session that could not be decoded, or on which a `SampleReceived`
handler threw. It is reset by `StartStreaming()`, and a healthy stream leaves it at zero — so a
non-zero value while samples are missing is the fastest confirmation that frames are arriving but not
decoding.

A handler that throws costs only itself: the other handlers, the other channels, `StreamSamplesAsync`
and `StreamFrameDecoded` still get every sample of that frame. The frame counts once, however many
handlers threw on it.

```csharp
device.StartStreaming();
// ...
if (device.DecodeFailureCount > 0)
{
    Console.WriteLine($"{device.DecodeFailureCount} frame(s) went wrong this session");
}
```

`ErrorOccurred` is raised on a background thread, so handlers should do the minimum and push real
work elsewhere. A handler that throws is caught and ignored — it can never disturb reading or
streaming.
