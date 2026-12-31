# Event model of DAQiFi Core

This page is the map: who acts, which workflows Core has, and which of them get written rules. Four are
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
| Firmware update | [update-firmware.md](slices/update-firmware.md) | It has several steps, can stop half-way and can reach the wrong board: [daqifi-core#1359](https://github.com/daqifi/daqifi-core/pull/1359) |
| Connect and take control | One rule, INV-STREAM-6 in [start-stream.md](slices/start-stream.md) | The rule that was missing is that the caller hears who uses the board before a connect changes it. |
| Set an output | No | One command and one answer. A sentence in the API documentation and a test are enough: [daqifi-core#1375](https://github.com/daqifi/daqifi-core/pull/1375) |
| Discover boards | No | It reads and changes nothing on the board. |
| Network settings, calibration | No | One caller, one command sequence, and few defects. |
| Parsers, time stamps, exporters, value types | No | Same input, same output. Examples and tests describe them better: [daqifi-core#1349](https://github.com/daqifi/daqifi-core/pull/1349), [daqifi-core#1337](https://github.com/daqifi/daqifi-core/pull/1337) |

The MCP server has no model of its own. It is a program that uses Core, so the same rules apply to it.

Decided by the maintainer on 2026-12-24: Core keeps this method, only for workflows with several actors. The
firmware update workflow is written since 2026-12-31, so the decision if the picture stays is due.
The `model` check is not a required check during the pilot.

## Files

| File | Content |
| --- | --- |
| [model.em](model.em) | The workflows as commands, events and views. Source of the picture. |
| [slices/](slices/) | One document for each workflow: rules, scenarios and open questions. |
| [evidence.md](evidence.md) | For each rule, whether `main` keeps it and the test that shows it. |
| [../docs/intent.md](../docs/intent.md) | What Core is for, and the words that Core and the apps share. |

## When to change the model

A rule has an ID that is never used again, such as `INV-STREAM-1`.

You need to change a slice document only when your change makes one of these true:

- A rule, a scenario or an open question in it is no longer right.
- A modelled workflow gets a new command, a new outcome, or a new actor that can change the board.

You do not need one for a typo, a parser, an exporter, a refactoring, or a fix that makes the code keep a rule
that is already there. For such a fix, add the test to [evidence.md](evidence.md).

Write the rule in the same pull request, before the code. Leave its status at `draft`. Only the maintainer
approves a slice. An agent never changes a status and never writes an approval.

Each kind of decision has one place:

| Decision | Place |
| --- | --- |
| What must always be true in a workflow | An `INV-` rule in a slice document |
| Why we chose one design or policy for the whole library | An ADR in [docs/adr/](../docs/adr/) |
| Which types and members a caller has | `PublicAPI.*.txt` |

A rule names behavior and no types, so it can stay when the API changes. If a rule needs a break of the public
API, [ADR 0002](../docs/adr/0002-binary-compatibility-policy.md) decides when that can ship.

After a change in `model/`, check it and draw the picture again. You need Node.js 24. The version of
[em](https://github.com/milehimikey/em) is in `.em-version`:

```
npx --yes --ignore-scripts "@milehimikey/em@$(cat .em-version)" validate model/model.em --strict
npx --yes --ignore-scripts "@milehimikey/em@$(cat .em-version)" render model/model.em -o model/model.svg
python3 .github/scripts/check-model-evidence.py
```
