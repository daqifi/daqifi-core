# Event model of DAQiFi Core

This page is the map: who acts, which workflows Core has, and which of them get written rules. Three are
modelled. They are proposals (`draft`) until the maintainer approves them.

![Event model](model.svg)

## Who acts

| Actor | What it does |
| --- | --- |
| Program | Calls Core: an app, the MCP server or a script. |
| Other client | Another program that is connected to the same board. Core sees only its effect on the board. |
| Board | Has one stream and one set of settings for all programs. It can go on without a link. |
| Reconnect loop | Acts inside Core after a drop, with no person present. |

## Which workflows get a model

A workflow gets a model when more than one actor can change the same thing, or when it goes on after a
failure. There a rule that nobody wrote down becomes a defect. The fixes of the last days show where.

| Workflow | Model? | Why |
| --- | --- | --- |
| Start and stop a stream, and who owns it | [start-stream.md](slices/start-stream.md) | Two programs ended or relabelled each other's data: [daqifi-core#1377](https://github.com/daqifi/daqifi-core/pull/1377), [daqifi-core#1379](https://github.com/daqifi/daqifi-core/pull/1379) |
| Reconnect after a drop | [rebuild-connection.md](slices/rebuild-connection.md) | The loop and the caller overruled each other: [daqifi-core#1331](https://github.com/daqifi/daqifi-core/pull/1331) |
| SD log and download | [start-log.md](slices/start-log.md) | Logs were ended or emptied, and nothing said so: [daqifi-core#1344](https://github.com/daqifi/daqifi-core/pull/1344), [daqifi-core#1380](https://github.com/daqifi/daqifi-core/pull/1380) |
| Firmware update | Next, if the pilot is useful | It has several steps, can stop half-way and can reach the wrong board: [daqifi-core#1359](https://github.com/daqifi/daqifi-core/pull/1359) |
| Connect and take control | After the first open question of [start-stream.md](slices/start-stream.md#open-questions) | The open rule is whether a connect may end the work of another client. |
| Set an output | No | One command and one answer. A sentence in the API documentation and a test are enough: [daqifi-core#1375](https://github.com/daqifi/daqifi-core/pull/1375) |
| Discover boards | No | It reads and changes nothing on the board. |
| Network settings, calibration | No | One caller, one command sequence, and few defects. |
| Parsers, time stamps, exporters, value types | No | Same input, same output. Examples and tests describe them better: [daqifi-core#1349](https://github.com/daqifi/daqifi-core/pull/1349), [daqifi-core#1337](https://github.com/daqifi/daqifi-core/pull/1337) |

The MCP server has no model of its own. It is a program that uses Core, so the same rules apply to it.

## Files

| File | Content |
| --- | --- |
| [model.em](model.em) | The workflows as commands, events and views. Source of the picture. |
| [slices/](slices/) | One document for each workflow: rules, scenarios and open questions. |
| [evidence.md](evidence.md) | For each rule, whether `main` keeps it and the test that shows it. |
| [../docs/intent.md](../docs/intent.md) | What Core is for, and the words that Core and the apps share. |

To change the model, see [CONTRIBUTING.md](../CONTRIBUTING.md#rules-for-workflows).
