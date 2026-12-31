---
schemaVersion: 1
pattern: automation
swimlane: Connection → Connection
status: draft
version: 1
covers: notice-drop, show-lost-connection
---

# Rebuild a connection after a drop

Automatic reconnect is off until the caller sets `ReconnectOptions`. When it is on, Core acts with
nobody at the keyboard. So it needs a stricter rule than a connect that a person asked for.

The board can go on without the link. It keeps its power on a battery or an external supply, and from
the firmware source (3.10.0) a log on the SD card goes on when the USB link drops. Another program can
also have taken the board during the drop.

## Invariants

- INV-RECON-1 — A connect or disconnect of the caller always wins over automatic reconnect.
- INV-RECON-2 — Automatic reconnect restores the enabled channels, the rate and a live stream, and nothing else. It never starts a log, and it never starts a live stream in the place of a log.
- INV-RECON-3 — Automatic reconnect does not end a log that the board kept writing during the drop.
- INV-RECON-4 — Automatic reconnect ends with exactly one report: rebuilt, gave up or cancelled.
- INV-RECON-5 — Automatic reconnect does not stop or configure a board that is not the one it lost. It checks this always when it knows the serial number of the board that it lost.
- INV-RECON-6 — Automatic reconnect never takes the board from another client, and it never asks a person. Decided by the maintainer on 2026-12-24, see [start-stream.md](start-stream.md#decisions).

INV-STREAM-1 in [start-stream.md](start-stream.md) applies here too: a reconnect is not a request to take
the board from another client.

## Decisions

- 2026-12-24, by the maintainer, for Core: automatic reconnect leaves an own log that still runs after the drop alone, and reports it in `Reconnected`. The caller decides when to stop it. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: automatic reconnect always checks the identity of the board when Core knows its serial number, and not only with `RequireSameIdentity`. It costs one question for each attempt. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: when another client uses the board, automatic reconnect ends at once, with that as the reason, so that an app can offer CONNECT. When the board does not say who uses it, only that attempt fails. This decision does not approve the slice.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| A live stream runs | The link drops and comes back | Connection Rebuilt. The same channels stream at the same rate. |
| A live stream runs, and `ResumeStreaming` is off | The link drops and comes back | Connection Rebuilt. The channels are back and no stream runs. |
| The board writes a log of this program | The link drops and comes back | Connection Rebuilt. The log goes on, and the report says that it runs. No live stream starts. |
| A digital output and a PWM output are set | The link drops and comes back | Core sends no output command. The caller decides what the outputs must do now. |
| The reconnect waits for its next attempt | The caller disconnects | The connection stays closed. |
| The reconnect starts an attempt | The caller connects | The connection of the caller stays open. |
| Every attempt fails | The last attempt ends | Reconnect Ended, once. The state is Failed. |
| Another board is on the port now | The reconnect opens the port | Core asks that board who it is, and sends nothing else. |
| The caller set a wait for the USB port, and the port is gone | The board is plugged in again before the wait ends | Connection Rebuilt. The wait used up no attempt. |
| The caller set a wait for the USB port | The port does not come back in that time | Reconnect Ended, once. The state is Failed. |
| The board does not say who uses it | The link comes back | Only this attempt fails. The next one asks again, up to the limit of the policy. |
| Another client streams since the drop | The link comes back | Reconnect Ended at once, with "another client" as the reason. The stream of the other client goes on. |

## Open Questions

- [ ] How does a reconnect get its own live stream back when the frames of that stream hide the answer of the board? The means are there now: before the initialization Core finds the answer among the frames, and on a board with firmware 3.10.0 it recognized its own stream after a drop in 12 of 12 tries ([daqifi-core#1391](https://github.com/daqifi/daqifi-core/pull/1391)). A reconnect does not ask yet. Recommendation: let it ask that way, and test it on a board with a real drop.
