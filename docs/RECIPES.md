# Recipes

Short, complete pieces of code for the common jobs. Start with
[the example in the README](../README.md#see-it-in-30-seconds), which connects and streams one channel.
[DAQiFi device interfaces](DEVICE_INTERFACES.md) explains the layer below: reconnecting, thread safety and errors.

- [Connection options](#connection-options)
- [Custom retry options](#custom-retry-options)
- [Device discovery](#device-discovery)
- [Acquisition statistics](#acquisition-statistics)
- [Record a live stream to CSV](#record-a-live-stream-to-csv)
- [Digital output](#digital-output)
- [PWM output](#pwm-output)
- [Pulse counting and frequency](#pulse-counting-and-frequency)
- [Network configuration](#network-configuration)
- [Firmware updates](#firmware-updates)
- [Trimmed and NativeAOT apps](#trimmed-and-nativeaot-apps)

## Connection options

Pick whichever transport fits your setup — each snippet is a standalone, copy-paste-ready starting point.

**TCP with a resilient retry preset** (5 attempts, longer timeouts):

```csharp
await using var device = await DaqifiDeviceFactory.ConnectTcpAsync(
    "192.168.1.100", 9760, DeviceConnectionOptions.Resilient);
```

**Serial / USB:**

```csharp
// Replace with your OS-specific port:
//   Windows: "COM3"   •   macOS: "/dev/cu.usbmodem1"   •   Linux: "/dev/ttyACM0"
await using var device = await DaqifiDeviceFactory.ConnectSerialAsync("COM3");
```

**From a discovered device:**

```csharp
using var finder = new WifiDeviceFinder();
var devices = await finder.DiscoverAsync(TimeSpan.FromSeconds(5));
var found = devices.FirstOrDefault()
    ?? throw new InvalidOperationException("No device found. Is it on, and on this network?");
await using var device = await DaqifiDeviceFactory.ConnectFromDeviceInfoAsync(found);
```

## Custom retry options

```csharp
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;

var options = new DeviceConnectionOptions
{
    DeviceName = "My DAQiFi",
    ConnectionRetry = new ConnectionRetryOptions
    {
        MaximumAttempts = 3,
        ConnectionTimeout = TimeSpan.FromSeconds(10)
    },
    InitializeDevice = true
};
await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760, options);
```

> **Connecting takes control of the device.** A DAQiFi unit has a single global acquisition, and the
> default connect sequence stops it — so connecting to a device another session is already streaming
> silently ends that session's data. Use `DeviceConnectionOptions.Observing` for a secondary session
> that only needs to look, and `DaqifiDeviceRegistry` to avoid opening the same unit twice in one
> process. To ask first whose stream runs, connect with `InitializeDevice = false`, call
> `GetStreamOwnerAsync()`, and then `InitializeAsync()` to take over or a dispose to leave it alone. See
> [Connecting stops any stream already running](DEVICE_INTERFACES.md#connecting-stops-any-stream-already-running).

## Device discovery

```csharp
using Daqifi.Core.Device.Discovery;

// WiFi — UDP broadcast on port 30303 by default
using var wifiFinder = new WifiDeviceFinder();
wifiFinder.DeviceDiscovered += (_, e) =>
    Console.WriteLine($"Found: {e.DeviceInfo.Name} at {e.DeviceInfo.IpAddress}");

var wifiDevices = await wifiFinder.DiscoverAsync(TimeSpan.FromSeconds(5));

// USB / Serial
using var serialFinder = new SerialDeviceFinder();
var serialDevices = await serialFinder.DiscoverAsync();
```

**On a home or multi-AP network, browse with mDNS as well.** UDP broadcast does not reliably
cross an access-point boundary — a device associated to a second AP is online and healthy, yet the
broadcast sweep returns nothing — so `MdnsDeviceFinder` browses the `_daqifi._tcp.local.` service
over multicast instead, which is the traffic consumer routers already reflect across APs, SSIDs and
VLANs. It produces the same `IDeviceInfo` shape, so anything that connects to a broadcast-discovered
device connects to an mDNS-discovered one unchanged.

```csharp
using var mdnsFinder = new MdnsDeviceFinder();
var mdnsDevices = await mdnsFinder.DiscoverAsync(TimeSpan.FromSeconds(5));
```

Run both — devices on firmware without an mDNS responder are still found over UDP broadcast, so the
two paths together cover more networks than either alone:

```csharp
using var finder = new AllTransportsDeviceFinder(
    [new WifiDeviceFinder(), new MdnsDeviceFinder(), new SerialDeviceFinder()],
    identitySelector: device => device.SerialNumber);

var devices = await finder.DiscoverAsync(TimeSpan.FromSeconds(5));
```

The `identitySelector` is what collapses a board that answers on *both* network paths into a single
entry. Without one, the default per-transport identity prefers the MAC address, which the broadcast
reply carries and the mDNS advertisement does not, so the same board is reported twice — as two
entries that are both genuinely connectable, but still two.

Two caveats worth knowing: the device must be on firmware that advertises the service (see
[daqifi-nyquist-firmware#345](https://github.com/daqifi/daqifi-nyquist-firmware/issues/345)), and some hardened corporate or guest networks filter multicast
entirely — connect by IP address directly when they do.

The timeout is a normal end of the pass: you get whatever was found by then. Cancelling is not — it
throws `OperationCanceledException`. Pass both to let a user abandon a pass early:

```csharp
using var cts = new CancellationTokenSource(); // cancelled by your "Stop" button
var devices = await wifiFinder.DiscoverAsync(TimeSpan.FromSeconds(10), cts.Token);

using var customFinder = new WifiDeviceFinder(discoveryPort: 12345);
```

## Acquisition statistics

"Am I actually getting 1 kHz?" — attach an `AcquisitionStatistics` for the duration of a stream and
read a snapshot whenever you want the answer. It observes the same per-channel sample events
streaming already raises, so nothing changes for consumers that do not attach one.

```csharp
using Daqifi.Core.Device;

using var stats = new AcquisitionStatistics(device);

device.SampleRateHz = 1000;
await device.StartStreamingAsync();
await Task.Delay(TimeSpan.FromSeconds(5));
device.StopStreaming();

var snapshot = stats.Snapshot();
foreach (var channel in snapshot.Channels)
{
    Console.WriteLine(
        $"{channel.Name}: {channel.SampleCount} samples, " +
        $"{channel.MeasuredSampleRateHz:F1} Hz measured vs {channel.DeviceClockSampleRateHz:F1} Hz by the device clock, " +
        $"{channel.MinimumValue:F3}..{channel.MaximumValue:F3} V, worst gap {channel.MaximumSampleInterval.TotalMilliseconds:F2} ms");
}
```

The two rates are reported side by side on purpose. Both dropping below the commanded rate means
samples went missing; the two disagreeing means the device's own clock is not keeping real time, and
it is `MeasuredSampleRateHz` that describes what your application actually received. `Reset()` starts
a fresh window mid-session, and `stats.Record(sample)` feeds one by hand from `StreamSamplesAsync`
instead of attaching.

## Record a live stream to CSV

`RecordLiveSamplesToCsvAsync` writes rows through `CsvExporter` as frames decode, so the recording's memory does not
grow with its length, and it hands back what reached the file and what did not.

```csharp
using Daqifi.Core.Export;

device.SampleRateHz = 100;
await device.StartStreamingAsync();

await using var writer = new StreamWriter("run.csv");
var result = await device.RecordLiveSamplesToCsvAsync(writer, duration: TimeSpan.FromSeconds(30));

device.StopStreaming();

Console.WriteLine($"{result.RowCount} rows from {result.SampleCount} samples");
if (result.DroppedSampleCount > 0)
{
    Console.WriteLine($"{result.DroppedSampleCount} samples dropped — raise bufferCapacity or lower the rate");
}
```

The columns are the channels that were enabled when the call started, in device order. `duration`
elapsing is a clean finish — the last frame is written and the result comes back; cancelling the
`CancellationToken` is an abort and throws, so a recording cut short is never mistaken for a complete
one. Need the rows somewhere other than a `TextWriter`? Build a `LiveStreamSampleSource` over
`StreamSamplesAsync` and hand it to `CsvExporter` (or any other `ISampleSource` consumer) yourself.

Columns are named `{device name}:{serial number}:{channel}`, with the serial in decimal. To export a
downloaded SD-card log under the same column names, give it the device's name, which the log does not
record:

```csharp
await using var log = File.OpenRead(path);
var session = await SdCardLogFile.ParseAsync(log, "run.csv", SdCardParseOptions.ForDevice(device));
var source = session.AsSampleSource(SdCardDeviceConfiguration.FromDevice(device), device.Name);
await new CsvExporter().ExportAsync(source, writer, new CsvExportOptions());
```

At its size limit, and after a write error, the board goes on in a new file (`log_….csv`,
`log_…-1.csv`, `log_…-2.csv`). `SdCardLogFile.Join` makes one log of them again: pass it the parsed
logs in their order, with none left out. The board's tick counter says how long the pause between two
files was, if it was shorter than one turn of the counter (102 s at 42 MHz). With analog and digital
samples in one log, the last second before that turn can come out as a small step back.

A device connected through discovery is named after what that transport reported (a part number over
USB, a host name over WiFi). Set `DeviceConnectionOptions.DeviceName` to keep one name everywhere, or
join on the serial number, which is the same in every export.

Each absolute time carries its UTC offset (`2026-12-07T10:00:00.0000000-07:00`), in the host's time
zone unless `CsvExportOptions.TimeZone` names another, so a live recording and an SD-card log of the
same instant read the same. A recording that runs across a daylight-saving change keeps naming the right
instants. For readable headers, set `TimeHeader` and `ColumnHeader`; Core escapes
the text you return, and `CsvExporter.EscapeField` applies the same rules to rows of your own:

```csharp
var options = new CsvExportOptions
{
    TimeHeader = "Local time",
    ColumnHeader = (channel, unit) => unit is null ? channel.ChannelName : $"{channel.ChannelName} ({unit})",
};
```

## Digital output

Digital channels default to inputs. Set the level first and then flip the channel to output: the
device keeps the level of an input, and drives it as soon as the channel is an output. In the other
order the pin drives its old level for a moment. Flipping back to input releases the pin to
high-impedance.

```csharp
using Daqifi.Core.Channel;

var channels = device.GetChannelsSnapshot();
var dio3 = channels.OfType<IDigitalChannel>().First(c => c.ChannelNumber == 3);

device.SetDioValue(dio3, true);
device.SetDioDirection(dio3, ChannelDirection.Output); // drive high
device.SetDioValue(dio3, false);                       // drive low

device.SetDioDirection(dio3, ChannelDirection.Input); // back to a streamed input
```

These calls send and return; none of them waits for the device. Where the interface has an `...Async`
member (`StartStreamingAsync`, `StopStreamingAsync`, `RebootAsync` and the calibration commands), it
completes once the device has confirmed the command — see
[IStreamingDevice](DEVICE_INTERFACES.md#istreamingdevice).

## PWM output

PWM runs on capable DIO pins (`IDigitalChannel.IsPwmCapable` — channels 0, 3, 4, 5, 6 and 7 on
Nyquist hardware). Duty cycle is per channel; the frequency is shared by all PWM channels, since
one hardware timer drives them all.

```csharp
using Daqifi.Core.Channel;

var pwm = device.GetChannelsSnapshot()
    .OfType<IDigitalChannel>()
    .First(c => c.IsPwmCapable);

device.SetPwmDutyCycle(pwm, 25);  // 1-100 percent
device.SetPwmFrequency(1000);     // device.PwmFrequencyFloorHz up to 50000 Hz, applies to every PWM channel
device.SetPwmEnabled(pwm, true);  // start

device.SetPwmDutyCycle(pwm, 75);  // duty changes take effect live

device.SetPwmEnabled(pwm, false); // stop — a pin set to output is then driven low (see below)
```

After a stop, a pin whose `Direction` is `Output` goes back to a driven output, at low level: at once
on firmware 3.10.0 and newer, and on older firmware at the next write to that pin or the next
streaming tick, until which it is high-impedance. A pin whose direction is `Input` is released.

`IDigitalChannel.Mode` gives the pin's one mode — `Input`, `Output` or `Pwm` — and changes only
once the command has been sent. Core records PWM as off when a connection ends, because the device
stops PWM if it restarts and Core cannot tell; a device that only lost the link keeps its PWM
running. The next connect asks the device which pins have PWM running and records that. If the
device does not answer, PWM stays recorded as off; call `SetPwmEnabled` then to be sure. Core does
not ask for the duty cycle and the frequency.

## Pulse counting and frequency

The board counts pulses and measures signals on its digital terminals in hardware, on firmware 3.8.0 and
newer. `DaqifiStreamingDevice` implements `IPulseMeasurement` for both.

```csharp
using Daqifi.Core.Channel;

var pin = device.GetChannelsSnapshot()
    .OfType<IDigitalChannel>()
    .First(c => c.ChannelNumber == 3);

double hertz = await device.MeasureFrequencyHzAsync(pin);
double highPercent = await device.MeasureDutyCyclePercentAsync(pin);

await device.StartPulseCounterAsync(pin);
long? pulses = await device.GetPulseCountAsync(pin); // null when no counter runs on the terminal
await device.StopPulseCounterAsync(pin);
```

- **Terminals:** DIO 0, 3, 11 and 12 can count. DIO 0 and 11 share one counter, and so do 3 and 12, so only one
  of each pair counts at a time. DIO 0, 2 to 7, 11, 12, 14 and 15 can measure.
- **Range:** about 0.4 Hz to 100 kHz for a measurement. Without a signal it fails after 7.5 seconds with a
  `DeviceCommandFailedException`; it never returns 0.
- **While streaming:** these calls throw during a stream or an SD log. A counter that was started before goes on
  counting, so read it after the stop.

## Network configuration

`DaqifiStreamingDevice` implements `INetworkConfigurable` for programmatic WiFi and LAN configuration. `Mode`, `Ssid`, `SecurityType`, and (for a WPA network, the default) `Password` are always applied on every call; only `StaticIpAddress`, `SubnetMask`, and `Gateway` honor `null` as "leave unchanged" — so DHCP-only callers can omit the static-IP fields without affecting their DHCP setup.

```csharp
using System.Net;
using Daqifi.Core.Device.Network;

var config = new NetworkConfiguration
{
    Ssid            = "MyNetwork",
    Password        = "my-password", // 8 to 63 characters
    Mode            = WifiMode.ExistingNetwork,
    StaticIpAddress = IPAddress.Parse("192.168.1.42"),
    SubnetMask      = IPAddress.Parse("255.255.255.0"),
    Gateway         = IPAddress.Parse("192.168.1.1"),
};
await device.UpdateNetworkConfigurationAsync(config);
```

To show the settings the device has, read `device.Metadata.Ssid`, `WifiInfrastructureMode` (`WifiMode?`) and `WifiSecurityMode` (`WifiSecurityType?`). They come from the status message the device sends at connect; the two modes are `null` if it did not report them, or reported a value this version does not know. `UpdateNetworkConfigurationAsync` sets all three to the values it applied, because the device sends no status message after the apply. The device never reports the password.

On firmware v3.9.0 and later, `IWifiLinkStatusProvider` (also implemented by `DaqifiStreamingDevice`) reports whether the change actually took: `GetWifiLinkStateAsync()` returns the live link state (`Connected`, `AccessPointIdle`, `NoLink`, `Initializing`, `InitializationFault`, or `Unavailable` while WiFi is off or the device is in standby), and `GetActiveWifiModeAsync()` returns the mode the radio is running rather than the staged one (`null` when none is up). Over a WiFi connection the apply usually drops the control link, so poll these over USB. Older firmware gets a `FeatureNotSupportedException`; check `device.Supports(DeviceFeature.WifiLinkStatus)` first.

```csharp
if (device.Supports(DeviceFeature.WifiLinkStatus))
{
    var state = await device.GetWifiLinkStateAsync();
    var mode  = await device.GetActiveWifiModeAsync();
}
```

## Firmware updates

`IFirmwareUpdateService` orchestrates both PIC32 and WiFi-module flashing with explicit state transitions and `IProgress<FirmwareUpdateProgress>` for UI / CLI reporting.

- `UpdateFirmwareAsync(...)` — PIC32 firmware flashing from a local Intel HEX file. Pass a `FirmwareUpdateTarget` to name the board when more than one is in its bootloader.
- `UpdateWifiModuleAsync(...)` — WiFi module flashing via an external tool runner. Automatically checks the device's current WiFi-chip firmware against the latest GitHub release and skips the flash if already up to date; `WifiUpdateOptions.SkipVersionCheck` flashes regardless. Pass the version being flashed as `WifiUpdateOptions.FirmwareVersion` (for a package from `DownloadWifiFirmwareAsync`, its `WifiFirmwareDownloadResult.Version`): the default tool arguments hand it to the tool as `/v {version}`, and when a flash is needed the call refuses to start without it (a board that is already current still completes without one).

**Safe failure cleanup (PIC32).** If a PIC32 update fails — or is canceled — after the erase command has been sent (in `ErasingFlash`, `Programming`, or `Verifying`) and the HID bootloader is still connected, the service automatically re-erases the application flash so the device is never abandoned half-flashed: a half-flashed image would otherwise boot into garbage on the next power cycle, recoverable only by the physical button-hold procedure. A failure or cancel in `ErasingFlash` *before* the erase command is sent leaves the existing firmware untouched: nothing is re-erased, and the update ends in `Failed` with `Pic32FlashCondition.NotChanged`. The flow surfaces two extra states:

- `CleaningUp` — the re-erase is running; progress percent stays frozen at the failure point (never 100) so a percent-only UI can't mistake cleanup for success
- `Recovered` — terminal: the update **failed** (the call still throws), but the device is in a clean bootloader state and safe to simply re-flash

`FirmwareUpdateException.RecoveryGuidance` tells the operator whether to just re-run the update (`Recovered`) or power-cycle into bootloader mode first (cleanup couldn't run — the device may be half-flashed). `FirmwareUpdateException.FailedState` always reports where the original failure occurred, independent of cleanup outcome.

> **Note:** The default WiFi flash tool config uses `winc_flash_tool.cmd` conventions, a Windows program. On macOS / Linux `WifiFlashToolLocator.IsAvailable` reports a Windows-only tool as unavailable; supply a compatible executable and argument template via `FirmwareUpdateServiceOptions`.

> **Experimental:** `FirmwareUpdateServiceOptions.UseBuiltInWifiModuleWriter = true` writes the WiFi module without that tool, on any platform. It is off by default. So far it has written one real module, from a Mac, also after a power cut in the middle of a write; Windows and Linux are not tried. It accepts only WiFi firmware 19.7.7 with the exact contents of that release. Before it changes anything it saves the module's flash to `WifiModuleBackupDirectory`; keep that file, because the radio calibration of the module may exist only there after a write that failed. If a write is cut off, the board works but its WiFi does not: start the same update again on the same computer.

A bootloader is a USB HID device. Give `FirmwareUpdateService` a transport from `HidTransport.ForPic32Bootloader()`
(30 s timeouts, exclusive open). To keep a board that waits in its bootloader awake on Windows, hold it with
`Pic32BootloaderHold.StartAsync(devicePath)` and dispose the hold before you flash.

## Trimmed and NativeAOT apps

The assembly is marked trimmable and NativeAOT-compatible, and the build enforces that for its own code. Two dependencies
make no such promise: HidSharp (firmware update on Windows and Linux) and System.Management (USB port lookup on Windows).
Test those paths in your published app before relying on them. A trimmed app that reaches this library's types by
reflection (a XAML reflection binding, for example) must keep them with `<TrimmerRootAssembly Include="Daqifi.Core" />`.
[ADR 0003](adr/0003-packaging-and-frameworks.md) has the reasoning.
