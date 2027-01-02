![DAQiFi Core: the .NET SDK and MCP server for DAQiFi Nyquist devices](https://raw.githubusercontent.com/daqifi/daqifi-core/main/.github/images/readme-banner.webp)

# DAQiFi Core

[![NuGet](https://img.shields.io/nuget/v/Daqifi.Core?style=flat-square&color=0083B7)](https://www.nuget.org/packages/Daqifi.Core)
[![Downloads](https://img.shields.io/nuget/dt/Daqifi.Core?style=flat-square&color=0083B7)](https://www.nuget.org/packages/Daqifi.Core)
[![Build](https://img.shields.io/github/actions/workflow/status/daqifi/daqifi-core/ci.yml?style=flat-square&label=build)](https://github.com/daqifi/daqifi-core/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-0083B7?style=flat-square)](https://github.com/daqifi/daqifi-core/blob/main/LICENSE)

**[See it in 30 seconds](#see-it-in-30-seconds)** · **[Recipes](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md)** · **[Device interfaces](https://github.com/daqifi/daqifi-core/blob/main/docs/DEVICE_INTERFACES.md)** · **[Report a problem](https://github.com/daqifi/daqifi-core/issues)** · **[daqifi.com](https://daqifi.com/)**

The .NET SDK for [DAQiFi Nyquist](https://daqifi.com/) data acquisition devices. Find a device, connect over WiFi or USB,
stream its inputs as decoded values, drive its outputs, and record, from your own dashboard, test rig or service. It runs
on Windows, macOS and Linux.

To work with a device from an AI assistant instead, use the
[MCP server](https://github.com/daqifi/daqifi-core/tree/main/src/Daqifi.Mcp) in this repository. To work without code, use
the [DAQiFi app](https://github.com/daqifi/daqifi-app), which is built on this SDK.

## See it in 30 seconds

```shell
dotnet add package Daqifi.Core
```

```csharp
using Daqifi.Core.Device;
using Daqifi.Core.Channel;

// Connect — transport and device initialization handled for you.
await using var device = await DaqifiDeviceFactory.ConnectTcpAsync("192.168.1.100", 9760);

// Subscribe to decoded, per-channel samples
var ai0 = device.GetChannelsSnapshot().First(c => c.Type == ChannelType.Analog && c.ChannelNumber == 0);
ai0.SampleReceived += (_, e) => Console.WriteLine($"{e.Sample.Timestamp}: {e.Sample.Value} V");

// Enable channel 0, then stream at 100 Hz
device.EnableChannel(ai0);
device.SampleRateHz = 100;
await device.StartStreamingAsync();

// Let samples arrive for a while before the device is disposed
await Task.Delay(TimeSpan.FromSeconds(10));
```

Over USB, connect with `ConnectSerialAsync("COM3")`, `"/dev/ttyACM0"` or `"/dev/cu.usbmodem1"`. If you don't know the
address, [let the SDK find the device](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#device-discovery).

## What you can do

| | |
| --- | --- |
| **[Find devices](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#device-discovery)** | On the network by broadcast and mDNS, and on USB |
| **[Connect](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#connection-options)** | One call for the link and the setup of the device, with [retries](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#custom-retry-options) if you want them |
| **[Stream](https://github.com/daqifi/daqifi-core/blob/main/docs/DEVICE_INTERFACES.md#streaming-data)** | An event for each sample of each channel, in volts, or the raw protobuf frames |
| **[Record to CSV](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#record-a-live-stream-to-csv)** | The rows go to the file as they arrive, and the result says if samples were dropped |
| **[Check the stream](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#acquisition-statistics)** | The rate that you really get, the jitter and the range of each channel |
| **[Drive digital outputs](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#digital-output) and [PWM](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#pwm-output)** | On the terminals of the device, while you stream |
| **[Count pulses and measure frequency](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#pulse-counting-and-frequency)** | In the hardware of the device, with firmware 3.8.0 or newer |
| **Use the SD card** | Start and stop recordings, then list, download, parse and delete them |
| **[Set up WiFi](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#network-configuration)** | Network name, password and fixed addresses |
| **[Update firmware](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#firmware-updates)** | With progress, cancellation and recovery after a failure |

SD recordings start over USB. Over WiFi, the SDK works with files on the card if the firmware is newer than 3.10.0.

## Use it with an AI assistant

`Daqifi.Mcp` lets Claude, Cursor, Codex and other MCP clients find a Nyquist, read and capture its inputs, drive its
outputs and fetch its SD recordings:

```shell
dotnet tool install -g Daqifi.Mcp
claude mcp add daqifi -- daqifi-mcp
```

[Its README](https://github.com/daqifi/daqifi-core/tree/main/src/Daqifi.Mcp#readme) has the setup of the other clients, all
tools, and a read-only mode.

## Supported devices

| Device | Analog inputs | Resolution | Range |
| --- | --- | --- | --- |
| **Nyquist 1** | 16 | 12-bit | 0 to 5 V |
| **Nyquist 2** | 16 | 24-bit | 0 to 5 V |
| **Nyquist 3** | 8 | 18-bit | ±10 V |

A connected device reports its own channels, resolution and ranges. The SDK scales the samples with those, and you can
read them in `device.Metadata.Capabilities`.

A custom board from DAQiFi works with the same SDK. It reports its own product name, channel names and built-in sensors:
[how a custom board describes itself](https://github.com/daqifi/daqifi-core/blob/main/docs/adr/0004-custom-boards.md).

## Requirements

- .NET 10 or later on Windows, macOS or Linux. Other frameworks, such as .NET Framework and Unity, are not supported.
- To find devices on the network, a firewall must allow UDP port 30303, and UDP port 5353 for mDNS.
- Trimmed and NativeAOT apps are supported, with [some limits in two dependencies](https://github.com/daqifi/daqifi-core/blob/main/docs/RECIPES.md#trimmed-and-nativeaot-apps).

Coming from version 1? [Migrating from 1.x to 2.0](https://github.com/daqifi/daqifi-core/blob/main/docs/migration/2.0.md) lists every change. Versions follow
semantic versioning for source code, so [compile again for each new version](https://github.com/daqifi/daqifi-core/blob/main/docs/adr/0002-binary-compatibility-policy.md).

## Work on it

[CONTRIBUTING.md](https://github.com/daqifi/daqifi-core/blob/main/CONTRIBUTING.md) has the build, the style rules and how a change gets to `main`.
[SECURITY.md](https://github.com/daqifi/daqifi-core/blob/main/SECURITY.md) says how to report a vulnerability. For an integration or custom hardware,
[contact DAQiFi](https://daqifi.com/contact-us/).

## The DAQiFi family

| Project | What it is |
| --- | --- |
| [DAQiFi App](https://github.com/daqifi/daqifi-app) | See, record and analyze live signals on Windows, macOS, Linux, Android and iOS |
| [DAQiFi Live](https://github.com/daqifi/daqifi-live) | The same signals in a web page, with nothing to install: [live.daqifi.com](https://live.daqifi.com/) |
| [DAQiFi Monitor](https://github.com/daqifi/daqifi-monitor) | Long recordings on the device, collected for you and readable from anywhere (beta) |
| **DAQiFi Core** (this repository) | The .NET SDK, and an MCP server for AI assistants |
| [DAQiFi Python](https://github.com/daqifi/daqifi-python-core) | The Python library, with notebooks, Home Assistant and Node-RED |
| [DAQiFi for LabVIEW](https://github.com/daqifi/daqifi-labview) | A module for the Python Node, and VIs |
| [DAQiFi for MATLAB](https://github.com/daqifi/daqifi-matlab) | A MATLAB package to read, record and stream, and to open recordings (beta) |
| [Nyquist Firmware](https://github.com/daqifi/daqifi-nyquist-firmware) | The firmware that runs on every Nyquist |
| [Nyquist Hardware](https://github.com/daqifi/daqifi-nyquist-hardware) | Open schematics |

---

Made by [DAQiFi](https://daqifi.com/) · [Contact](https://daqifi.com/contact-us/) · [MIT license](https://github.com/daqifi/daqifi-core/blob/main/LICENSE)
