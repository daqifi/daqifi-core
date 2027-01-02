![DAQiFi Core: the .NET SDK and MCP server for DAQiFi Nyquist devices](https://raw.githubusercontent.com/daqifi/daqifi-core/main/.github/images/readme-banner.webp)

# Daqifi.Mcp

<!-- Ownership token for the MCP Registry: it verifies that whoever publishes the manifest
     in .mcp/server.json also controls this NuGet package, by looking for this line in the
     README of the published version. Keep it in step with the manifest's `name`; the
     relationship is asserted by McpRegistryManifestTests. Do not remove. -->
<!-- mcp-name: io.github.daqifi/daqifi-mcp -->

[![NuGet](https://img.shields.io/nuget/v/Daqifi.Mcp?style=flat-square&color=0083B7)](https://www.nuget.org/packages/Daqifi.Mcp)
[![License: MIT](https://img.shields.io/badge/license-MIT-0083B7?style=flat-square)](https://github.com/daqifi/daqifi-core/blob/main/LICENSE)

**[Install](#install)** · **[Connect your assistant](#connect-your-assistant)** · **[Tools](#tools)** · **[Read-only mode](#flags)** · **[Report a problem](https://github.com/daqifi/daqifi-core/issues)** · **[daqifi.com](https://daqifi.com/)**

An [MCP](https://modelcontextprotocol.io) server that lets an AI assistant work with a
[DAQiFi Nyquist](https://daqifi.com/) data acquisition device. Ask in plain words:

- *"What voltage is on AI1 right now?"*
- *"Capture two seconds off channels 0 to 3 and tell me if anything looks noisy."*
- *"Discover my DAQiFi, enable analog channels 0 to 3 at 1 kHz, and start logging to the SD card."*
- *"Stop the log, then download it and tell me the average on AI0."*

It runs on your computer, and your measurements go only to the assistant you use.

## Install

```bash
dotnet tool install -g Daqifi.Mcp     # provides the `daqifi-mcp` command; needs .NET 10
```

Or run it without installing, with the .NET 10 SDK. A client that found the server in the
[MCP Registry](https://registry.modelcontextprotocol.io) as `io.github.daqifi/daqifi-mcp` starts it like this:

```bash
dnx Daqifi.Mcp --yes
```

[Flags](#flags) go at the end: `dnx Daqifi.Mcp --yes --read-only`.

## Connect your assistant

The assistant starts the server itself, over stdio. It needs only the command.

**Claude Desktop** — `claude_desktop_config.json`:
```json
{
  "mcpServers": {
    "daqifi": { "command": "daqifi-mcp", "args": [] }
  }
}
```

**Claude Code**:
```bash
claude mcp add daqifi -- daqifi-mcp
```

**Cursor** — `~/.cursor/mcp.json` (same shape as Claude Desktop).

**Codex CLI** — `~/.codex/config.toml`:
```toml
[mcp_servers.daqifi]
command = "daqifi-mcp"
args = []
```

To run it from source while you develop, use this instead:
`{ "command": "dotnet", "args": ["run", "--project", "/abs/path/to/src/Daqifi.Mcp"] }`.

Then restart the assistant, plug in a Nyquist over USB, or join its WiFi, and ask.

**If the assistant says that it can't find `daqifi-mcp`** (`ENOENT`, `command not found`), give it the whole path. .NET puts
the command into a folder that a desktop app often doesn't search, and that a terminal finds only after you open a new
one:

| System | `command` |
|---|---|
| macOS, Linux | `/Users/you/.dotnet/tools/daqifi-mcp`, or `/home/you/.dotnet/tools/daqifi-mcp` |
| Windows | `C:\\Users\\you\\.dotnet\\tools\\daqifi-mcp.exe` |

Write your own user name for `you`. A `~` doesn't work in a configuration file.

**Before an output moves**, most assistants ask you, because the server marks these tools as destructive. The server
itself doesn't ask. To make sure that no output moves, start it with [`--read-only`](#flags).

## Tools

| Tool | Purpose |
|---|---|
| `get_server_info` | This server's own version, and whether a newer `Daqifi.Mcp` is published. |
| `get_hardware_info` | Published board specifications: rate ceiling, simultaneous sampling, analog outputs, nominal resolution and range. |
| `discover_devices` | Find devices on USB/serial and WiFi. Call first; returns `deviceId`s. `unavailablePorts` names each USB port that another program has open, or that the user has no permission for. |
| `connect_device` | Connect to a discovered `deviceId`. |
| `list_connected_devices` | List currently-connected devices. |
| `disconnect_device` | Disconnect and release a device. An SD log is not stopped: the board goes on recording until the next connect. |
| `get_device_status` | Connection state, streaming/logging flags, sample rate, enabled channels. |
| `list_channels` | All channels with type/enabled/direction; analog channels also carry the ADC resolution and port range the device declared. |
| `configure_analog_channels` | Enable exactly the given analog channels; disable the rest. `maxSampleRateHz` in the result is the highest rate this set allows. |
| `label_analog_channel` | Name an analog channel and give the unit and scale of what is wired to it. Live values, statistics and CSV columns are then in that unit. |
| `configure_digital_channels` | Enable exactly the given digital channels; disable the rest. |
| `set_digital_direction` | Set a digital channel to `input` or `output`. |
| `set_digital_output` | Drive a digital channel high or low (switches it to output if needed). |
| `set_pwm_output` | Start PWM on a capable channel: duty 1-100%, shared frequency from the device's minimum up to 50000 Hz. The minimum is 6 Hz, or on firmware 3.9.0+ the one the unit reports, which depends on its clock and can differ. A lower frequency is rejected with an error that names the minimum. |
| `disable_pwm_output` | Stop PWM on a channel. A pin set to `output` is then driven low: at once on firmware 3.10.0+, and on older firmware at the next write to that pin or the next streaming tick (until then it is high-impedance). To keep the pin high-impedance, set it to `input`. |
| `list_analog_outputs` | The DAC channels with the voltage range each accepts and the value it is driving. |
| `set_analog_output` | Drive a DAC channel to a voltage (**Nyquist 3 only**); range-checked before it is sent. |
| `latch_analog_outputs` | Apply the voltages staged with `set_analog_output latch=false`, one channel after the other. |
| `get_analog_output` | Ask the device what a DAC channel is holding. |
| `set_sample_rate` | Set sample rate in Hz (`configure_analog_channels` reports the ceiling; over-cap requests are rejected). Refused while the device is streaming or logging; call `stop_sd_logging` first. |
| `read_channel_values` | Latest value on every enabled channel, with the timestamp it was sampled at. |
| `capture_samples` | A block of live data: statistics per channel, and one row per sample tick with one column per channel. `exportCsv` puts the rows in a file instead. |
| `start_capture` | Capture to a file in the background, for up to 24 hours. Returns a `captureId` at once. |
| `stop_capture` | End a background capture early and keep its data. |
| `get_capture` | A capture that goes to a file, by its `captureId`: state, statistics so far, and whether the file is still unchanged. |
| `measure_capture` | Figures of any window of a capture file, with the times of the minimum and maximum; `slices` shows a trend. |
| `find_capture_events` | Where a channel in a capture file was above or below a threshold: count, times, durations and extremes. |
| `test_capture` | Check a capture file against limits: pass, fail or incomplete, with a report as an HTML file. |
| `drive_and_capture` | A `capture_samples` block with a digital edge driven inside it, so an output's effect on an input is in one capture. `exportCsv` keeps it in a file, for `test_capture`. |
| `start_sd_logging` | Start on-device SD logging (**requires a USB/serial connection**). The log ends when this server closes. A name that is already on the card is refused. |
| `stop_sd_logging` | Stop SD logging. |
| `list_sd_files` | List the log files on the SD card, with size, creation date and path. A file in a bucket folder (`P001/`) has a path that is not its name; pass the path to download or delete it. The firmware's `.mfst` manifests are left out, except one whose recording is gone: it blocks logging under that name until it is deleted. |
| `get_sd_storage` | Free/used/total space on the SD card. |
| `download_sd_file` | Fetch a log file to this machine and (by default) parse it into a CSV. Read `csvError` even when there is a `csvPath`: it names rows that were left out, and says when the log does not name its channels. Its `captureId` works with the three tools for capture files. |
| `delete_sd_file` | Delete a file from the SD card, and its `.mfst` manifest with the last part of a recording. A manifest is not deleted on its own while its recording is there. A name the card does not list is refused, not reported as deleted. Destructive; blocked by `--read-only`. |

## How the tools work

**Two ways to get data, for two different jobs.** `read_channel_values` and `capture_samples`
stream live to the agent — good for spot checks and short captures, bounded by a duration and a
row budget so the answer stays a tool result rather than a file. SD logging is on-device: the
device writes to its own card at full rate, and you retrieve it afterwards with `download_sd_file`,
which writes the raw file and a CSV into this machine's temp directory. The log ends when this server
closes, so keep the assistant app open and the computer awake for as long as you want to record.
The CSV has dates and times when the log has its default name, `log_<date>_<time>`. A log with any
other name does not say when it was recorded, so its CSV counts seconds from the first row.

**Judge a capture by its `statistics`, not its rows.** Every capture reports `sampleCount`,
`minimum`, `maximum`, `mean` and `standardDeviation` (n - 1) per channel, over every sample it
received. Analog figures are in volts (`unit` is `V`), or in the unit that `label_analog_channel`
gave the channel. A digital channel has no unit or standard
deviation, and its mean is the fraction of samples that were high. A value that is not a finite
number is left out of the figures and counted in `nonFiniteSampleCount`. A few hundred rows are
already more text than most models can read, so for a longer capture pass `exportCsv`: it runs for
all of `durationMs` (`maxRows` does not apply), writes the rows to a CSV in this machine's temp
directory and returns `csvPath` instead of the rows. No file is written unless you ask for one.

**A file has an ID and a hash.** `captureId` names the capture, so a report can say which data a
figure came from. `sha256` is the hash of the CSV file; `shasum -a 256 <csvPath>` gives the same.
`get_capture` returns the settings and statistics again, reads the file, and says whether it is
`unchanged`, `changed` or `missing`. The server knows the captures it wrote since it started. It
does not delete the files.

**Watch for hours without waiting.** `start_capture` answers as soon as data arrives, and records to
its file for as long as you asked, up to 24 hours. `get_capture` shows the statistics so far, with the
times of the minimum and maximum, and the newest value of each channel, so a fault can be seen while
the capture runs. The state at the end is `complete`, `stopped` or `failed`. A capture is also `failed`
when the data stopped before its end, and `longestSilenceMs` is the longest time without a sample. A
failed capture keeps the rows it had; only when the file itself could not be finished, as on a full
disk, can it not be queried. The capture holds the device: until it ends, the tools that need the
device are refused with the capture's ID. Disconnecting, or closing the server, stops it and finishes
the file. A row of four analog channels is about 115 bytes, so an hour at 1 kHz is about 400 MB in
the temp directory. A capture does not start, and a running one ends as `failed` with its rows kept,
when less than 1 GB of that disk is free. A query reads all of the file, so expect seconds for an hour
and about a minute for a day.

**Ask the file, do not read it.** `measure_capture` gives the statistics of any window, with the
times of the minimum and maximum, or of up to 100 equal slices of it. `find_capture_events` checks
every sample of a channel against a threshold and lists each time it was past it. All times are
milliseconds from the first row, by the device's clock. A query reads the whole file and refuses it
if its hash has changed. `largestGapMs` says whether data is missing: nothing is known about what
happened inside a gap.

**A recording from the SD card works too.** `download_sd_file` returns a `captureId`, so the same three tools answer
for a recording that was made without this server, also by the app. They look at the analog channels; the
digital inputs are in the CSV, all in one column. A recording does not tell the rate it was set to, so
`sampleRateHz` is 0 and `deviceClockRateHz` has the rate of its rows. When `csvError` says that data is missing,
`test_capture` gives no `pass`. When it says that the channels are not known, the verdict is always `incomplete`.

**Test against limits.** `test_capture` compares a capture file with the limits you give, on every
sample or on the mean, the peak-to-peak or the standard deviation, over the whole capture or a part
of it. One sample past a limit is a `fail`; a value equal to a limit is not past it. The verdict is
`pass` only when every limit was checked and data came to the end of the capture. Otherwise it is
`incomplete`, for example when a limit asks about a time after the capture ended, or when a channel had a
value that is not a number, at any time. A sample past a limit is a `fail` also when data is missing; a
mean or a standard deviation is then `incomplete`, because the missing data could change it. `warnings` names samples
that this computer dropped and a capture that was stopped early; neither changes the verdict. The
report is one HTML file in the temp directory, with the limits, the measured values, a plot of each
signal and the hash of the data. It opens in any browser and prints to PDF. It names
the device only with `withDeviceId`, because a `deviceId` has the serial number of the board.

**Say what is wired to an input.** An input reads volts; what matters is often a current or a
temperature. `label_analog_channel` takes a name, a unit, and the sensor's gain and offset: for a
clamp with 100 mV per ampere, `unit: "A", gain: 10`. From then on `read_channel_values`,
`capture_samples` and its CSV report volts * gain + offset in that unit. Results give the name next to
the column; the CSV header has the column and the unit. `list_channels` shows the label in force. This server keeps it until the device disconnects;
the board does not know it, so a log from the SD card is still in volts.

Both live tools start the device's stream only if nothing is streaming yet, and stop it again
afterwards; a session that was already running is read and left alone. Neither works while the
device is logging to its SD card — the data goes to the card instead of to this machine, so those
calls are refused with that explanation rather than returning nothing. When the data stops before
the end of a capture, or never comes, its `warning` says so.

**Driving an output while you measure.** A capture holds the device for its whole window, so a
separate `set_digital_output` can only land before it or after it — never inside the rows.
`drive_and_capture` is the one call that does both: it puts the pin at the opposite level, starts
the capture, drives the pin to `high` `delayMs` after the first sample, and with `pulseWidthMs`
returns it. A pulse is always released, including when the call fails or is cancelled part-way,
and a failed call also undoes a step. An edge that is not due before the capture ends is never
sent: `edgeIssuedAtMs` comes back null and the pin stays at its baseline. A capture that ends
mid-pulse releases the pin on its way out, so the pulse can be shorter than you asked for.

**Who asks before an output moves.** This server does not. It marks each tool that drives a pin as
destructive, and most AI apps then ask you before they call it, unless you told them to always allow
it. The prompt `run_bench_test` tells the agent to show a plan and wait for your yes, but that is an
instruction to the agent and not a lock. To make sure that no output moves, use `--read-only`, or
disconnect what is wired to the pins.

**An output stays on when you disconnect.** `disconnect_device` and closing the server send no command that
switches an output off, so a pin can stay high and a PWM signal can go on. `disconnect_device` names the
outputs in its `note`. Ask the assistant to set them low, and to stop PWM, before you disconnect.

**Find the edge in the `DIO` column, not from the timestamps.** Enable the driven channel with
`configure_digital_channels`: the firmware reads the pin back, so its `DIO` column shows the real
transition, on the device's clock, in the same rows as the analog response. `edgeIssuedAtMs` and
`releaseIssuedAtMs` are only host scheduling information — when this server issued each command,
counted from when it read the first sample. That sample had already waited in the receive path
and the command still had to wait in the write queue and cross the transport, so the transition
sits later in the rows than the offset suggests, by an amount nothing measures; timing a response
from it would bias the result. They are commands, not readings, and so is `lastCommandedHigh`:
nothing in the result confirms the pin followed.

If issuing a scheduled command throws, the baseline is attempted immediately and the capture
stops, rather than leaving the pin asserted until the window runs out. That is as far as the
guarantee goes: a command that was accepted into the write queue and then failed on the wire is
not something this tool sees, so it is neither retried nor reported — one more reason to read the
pin back from its `DIO` column. At least one analog channel has to be enabled — the response is
what the capture is for, and a Nyquist streaming digital channels alone often does not start.

**Retrieve before you stream**, unless `discover_devices` reports a `firmwareVersion` of 3.7.3 or
later (treat an empty or unknown version as older). On older firmware a live streaming session
collapses the device's SD buffer (firmware #703), after which downloads come back empty until the
device is power-cycled or another SD recording re-arms it. Firmware 3.7.3 keeps the buffer large
enough to read through and reports a failed read instead of going silent.

**Analog output is Nyquist 3 hardware.** On any other board `set_analog_output` is refused
outright, because the firmware would otherwise discard the command without saying so and the call
would look like a success. `set_analog_output` applies the voltage immediately unless you pass
`latch=false`, which stages it in this server instead, so several channels can be changed with one
`latch_analog_outputs`. They change shortly after each other, not at the same instant. Neither
the staged value nor `get_analog_output` is a measurement of the pin — the DAC has no readback
path, so the device answers with the value it was last told to drive.

### Names, ids and units

Tool names are `snake_case`; every parameter and result field is `camelCase`. Every tool returns a
named object, and a fixed set of values is listed as an `enum` in the tool's schema, in lowercase
(`serial`, `nyquist1`, `analog_output`); a value outside it is refused. Durations are milliseconds
(`…Ms`), rates hertz (`…Hz`), voltages volts, and `deviceTimestampTicks` is the device's own clock,
verbatim.

A `deviceId` is `<connectionType>:<serial number>`, for example `serial:9090539562…`, so it stays the
same across a replug, a new COM port or a new IP address. One unit reachable over both USB and WiFi
is listed twice, once per transport. A device that does not report a serial number falls back to
where it was found — the port on USB; the MAC address, then the IP address, on WiFi — and that id is
only as stable as the address. After a replug or a network change, call `discover_devices` again
before `connect_device`: the id is the same, but the server has to learn the new address. If another
unit has taken the old address, connecting is refused rather than handing back the wrong device.

## Resources

The server also publishes the **specifications of each board** as MCP resources. A connected device
reports the highest rate for the channels that are enabled (`maxSampleRateHz` from
`configure_analog_channels`). It does not report whether its analog inputs sample simultaneously,
which decides whether two values in one captured row share an instant. An unconnected device cannot answer anything at all, and "which
board do I need for ±10 V?" is a fair question to put to this server.

| Resource | Board |
|---|---|
| `daqifi://hardware/nyquist1` | 16 analog inputs, nominally 12-bit over 0 to 5 V, 5 of them sampled simultaneously, 16 digital I/O. |
| `daqifi://hardware/nyquist2` | 16 analog inputs, nominally 24-bit (AD7173) over 0 to 5 V; 8 DAC outputs this server does not drive. |
| `daqifi://hardware/nyquist3` | 8 simultaneously-sampled analog inputs, nominally 18-bit (AD7609) over -10 to +10 V; 8 drivable DAC outputs. |

These describe the **board model**, not the unit on your bench, and for resolution and range they
are the weaker source. A device declares both in its capability document (`analog_in_res`,
`analog_in_port_range`) and `Daqifi.Core` scales every sample by exactly those numbers, so
**`list_channels` is the authority** for anything connected — which is why the catalog's fields
are named `nominal…`. The same goes for channel counts, PWM capability and DAC ranges. A value
the catalog does not know is `null` rather than guessed. No board has a fixed rate ceiling, so
`maxSampleRateHz` is `null` for all three: the device sets its own limit, and `configure_analog_channels` reports it.

Resources are how a *person* hands this data to an agent: you attach one in your client. Most
clients will not let the model fetch one on its own, which is why the same catalog is also the
`get_hardware_info` tool. Both read the same table.

## Prompts

Ready-made starting points for the jobs people actually bring a DAQ, listed by any client that
supports MCP prompts:

| Prompt | What it asks for |
|---|---|
| `check_for_noise` | Capture a block off some analog channels and report what looks noisy, from its statistics. |
| `start_sd_log` | Discover, connect over USB, configure channels and rate, start SD logging. |
| `summarize_sd_log` | Stop the log, download it, and summarize a channel. |
| `read_voltage_now` | What is on one analog input right now. |
| `drive_and_measure` | Drive a digital output inside a capture (`drive_and_capture`) and report what an analog input did across the edge. |
| `run_bench_test` | Describe a test in words. The agent is told to plan it, wait for your yes before it drives an output, run it and write the report. |

The tool descriptions say what each tool does on its own; what they cannot say is which four to
call, in what order, to answer "is this signal noisy?". That is what these carry.

A **`--read-only` server lists only `summarize_sd_log`**. Every other job opens by enabling
channels or setting a rate, which read-only refuses on the first tool call, so offering them
would advertise dead ends. Retrieving a log survives because `list_sd_files` and
`download_sd_file` are both allowed on a board that is neither streaming nor recording. While a log is
still running, `stop_sd_logging` and the card are both refused, and that prompt tells the agent to say
so and stop there. The board resources are all still served — reading a specification changes nothing.

## Flags

```
--read-only               Block configuration, outputs and logging; connect without changing the board.
--max-sample-rate-hz <n>  Reject set_sample_rate requests above <n> Hz.
--serial-port <name>      Look for devices only on this USB port (COM5, /dev/ttyACM0). Repeatable.
--wifi-host <ip>          Look for devices only at this IP address. Repeatable.
--no-version-check        Do not ask nuget.org at startup whether a newer release exists.
-h, --help                Show help.
```

A flag the server does not recognize — a typo such as `--read-onyl` included — stops it at startup
with a one-line error on stderr naming the flag, and exit code 2, rather than starting it without
the setting you meant. If your MCP client reports that the server failed to start, check its server
log for that line.

The same goes for a value that is missing or that the server can't use, such as `--max-sample-rate-hz 1kHz`:
the limit is a whole number of 1 or more, without a unit or a separator.

**Several devices on one bench.** `discover_devices` normally opens every USB port that can have a
DAQiFi device and sends a broadcast on each network. That can disturb a device that another program is
about to use. With `--serial-port` or `--wifi-host` the server looks only at the ports and addresses
that you name: with a port alone it does not search the network, and with an address alone it opens no
port. A port that is not attached is not an error; the device is found once it is plugged in.

`--read-only` refuses the tools that change the device or the card: channel/rate configuration,
DIO/PWM output (`drive_and_capture` included), analog output (`set_analog_output`, `latch_analog_outputs`), start/stop logging, and
`delete_sd_file`.

**Connecting leaves the board as it is.** Without the flag, `connect_device` takes control: it stops
a stream or an SD recording, powers the board on and sets its stream format. With the flag it does
none of that and only asks the board to describe itself; a board in standby stays in standby. The
one thing it switches off is the command echo of the console it is connected to (USB or WiFi), which
it could not read the replies through. A board that does not describe itself is refused with an error
that says what to do, and is left alone. Firmware 3.10.0 does this while it streams or records.
`disconnect_device` and closing the server send nothing to the board.

**Live values are not available.** `read_channel_values`, `capture_samples` and `start_capture` are refused: starting
the stream is a change, and a stream that another program started cannot be read from here. For the
same reason `get_device_status` does not report another program's stream or recording.

**Reading the SD card works while the board is idle.** `list_sd_files`, `get_sd_storage` and
`download_sd_file` change no file, but the card can only be read by stopping whatever the board is
streaming or recording. So with the flag each first asks the board (`SYSTem:StreamData?`), and is
refused if it is busy or gives no readable answer. A stream or recording that another program starts
in the moment after the answer is still ended. Without the flag these tools, `delete_sd_file` and
`start_sd_logging` are also refused while another program streams or records; to end that from here,
disconnect the device and connect it again. Over USB each also switches the board's WiFi off while
it reads and on again afterwards. The download writes its two files into this machine's temp directory.

**A live capture does not take the board from another program.** Before `read_channel_values`,
`capture_samples` and `drive_and_capture` start the stream, they ask the board. They are refused while
another program streams or records, or when the board gives no readable answer.

`list_analog_outputs` and `get_analog_output` work and change nothing.

## Staying current

The tool list grows with each release, so an old install lacks tools. The server tells you: it reports its version in the MCP handshake, asks nuget.org once at
startup whether a newer release exists and writes one line to stderr if so, and answers
`get_server_info` with the same finding — call that whenever a tool you expected is not there.

```bash
dotnet tool update -g Daqifi.Mcp     # then restart your MCP client
```

That startup check is the only outbound request the server ever makes: one anonymous GET for a
static nuget.org version index, no device data, five-second timeout, and a failure is silent.
`--no-version-check` turns it off, after which `get_server_info` still reports the running version
and says staleness is unknown.

## Notes

- **stdout is reserved** for the MCP JSON-RPC stream; all logging goes to **stderr**.
- The server runs **locally** and sends no measurement, device or configuration data anywhere but to
  the assistant that started it. The one outbound request is
  the startup version check described above, which sends nothing but a user agent and can be
  disabled with `--no-version-check`.

Made by [DAQiFi](https://daqifi.com/) · [Contact](https://daqifi.com/contact) · [MIT license](https://github.com/daqifi/daqifi-core/blob/main/LICENSE)
