# ADR 0004: A custom board describes itself

- **Status:** Accepted (2027-01-02)
- **Builds on:** [ADR 0001](0001-firmware-feature-gating.md), which reads the capability document
- **Supersedes:** nothing

## Context

DAQiFi can build a board for one customer: other inputs, another converter, a sensor on the board, other
outputs, no SD card. The customer must be able to use the same app, Core, MCP server and other programs as
everybody else, and DAQiFi must not maintain a copy of any of them for one customer.

The firmware already has the right place for the differences. Its board configuration lists the inputs,
outputs and pins, and `CONFigure:CAPabilities:JSON?` reports them. Core read that document but still took some
facts from the three Nyquist boards: which pins do PWM, that only a Nyquist 3 has analog outputs, and that
every board without a known part number might have anything. Programs had nothing better to show than
"Unknown". And nothing stopped a program from writing the image of one board to another.

## Decision

**A board states what is special about it, and programs read that.** Core gets no list of custom boards, no
plug-ins and no profile files. A new board changes the firmware's board configuration and nothing else.

### What a custom board must report

| Fact | Where | Rule |
| --- | --- | --- |
| Part number | `*IDN?`, and `device_pn` in the status and the discovery reply | Its own: 1 to 15 letters and digits. `Nq1`, `Nq2` and `Nq3` belong to the Nyquist boards. |
| Firmware version | the same places | The DAQiFi version that it was built from. The gates of ADR 0001 compare it, so a version of its own would switch features on or off by accident. |
| USB | VID and PID | Those of the Nyquist. Discovery looks for them. |
| Number of inputs, pins, outputs | status message and document | At most 32 analog inputs and 32 digital pins. The masks on the wire have 32 bits. |
| Input scaling | status message | One `analog_in_res` for the board, in counts, never 0. An input with a coarser converter has the ratio in `analog_in_int_scale_m`, and so has a divider in front of an input. The port range is at most 50 V, and the factor at most 1,000,000. |
| SD card and WiFi | `storage.sd_supported`, `transports.wifi.supported` | Stated, also when `false`. |
| Analog outputs, PWM | `channels[]` | All channels are listed. A pin that can do PWM has `features.pwm`. |
| Name of the product | `identity.product_name` | New, optional. The text that people see, at most 64 characters. |
| Name of a channel | `channels[].name` | New, optional. For example `"Pump pressure"`. |
| Built-in sensor | `channels[].sensor` | New, optional: `{"quantity":"pressure","unit":"psi","slope":25,"intercept":-12.5}`. The reading is `volts * slope + intercept`. `unit` and `slope` are required. |
| Board of a firmware image | the text `DAQIFI-IMAGE-BOARD:`, the part number and a zero byte, in flash | New. Once in each image. |

The new fields are additions, so the schema version stays. A program that does not know them ignores them.

An input with a sensor keeps `"unit":"V"`, and its ranges and calibration stay in volts. An older program then
shows a voltage, which is true. With `"unit":"psi"` there it would show volts with the label psi.

### What Core does with it

- `DeviceMetadata.ProductName` is the name to show: the board's own, else that of the Nyquist, else the part
  number. A custom board keeps `DeviceType.Unknown`. That value means "not a Nyquist, or not known yet".
- A channel starts with the board's name and the board's sensor. A name or a scaling that the program sets
  stays, also when the document is read again.
- `Supports` refuses what an unknown board says it lacks. What it does not state is not refused, as in ADR 0001.
- On a board that is not a Nyquist, the document decides which pins do PWM.
- Two different part numbers are two boards, also when Core knows neither. Nothing of the first stays.
- `UpdateFirmwareAsync` refuses an image that names another board, before it sends anything. An image that names
  no board is accepted for a Nyquist only. All images that DAQiFi published before this decision name none.

## Alternatives considered

| Option | Why not |
| --- | --- |
| A profile file for each board, shipped with the app or imported by the customer | A second description that can be missing, old or of another board. Each program would need it, and a phone too. |
| A `DeviceType` for each custom board | A release of Core and of each program for each customer, and customers' names in public code. |
| Plug-ins | Each of them is code to build, sign and test on four systems. None of the differences needs code in a program. |
| A resolution for each input | The ratio fits in a factor that every released program already applies, to recordings on the SD card too. |
| The sensor in the calibration factors | The user's own calibration is there, and an offset has no other place. Older programs would call the result volts. |

## Consequences

- Released versions of Core and the app connect to such a board too. They show volts, the pin names and
  "Unknown", and they offer PWM on the pins of the Nyquist.
- A recording on the SD card holds volts. The names and sensors are not in the file.
- A customer with special needs on the screen, such as a page of its own, is not covered. That is a feature
  for all users or a program on top of Core.
- `CustomBoard` in the tests is such a board on a TCP port. Extend it when a real board has something that it
  has not.
