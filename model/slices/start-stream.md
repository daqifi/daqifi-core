---
schemaVersion: 1
pattern: state-change
swimlane: Program → Board
status: draft
version: 1
covers: stop-stream, notice-silence, show-stream-owner
---

# Start and stop the one stream of a board

A board has one stream, one channel set, one rate, one format and one destination. All connected
programs share them. The board accepts a start or a stop from any of them, and it does not tell the
others. So the programs have to keep the peace, and Core is where they all meet the board.

A frame holds values and no channel numbers. A program that is wrong about the channel set stores
good values under the wrong names, and nothing reports it.

A caller can ask for two different stops, and they must not be mixed:

- **Release**: "end my stream". Only the clear answer "another client" holds this stop back. INV-STREAM-1 says when Core asks.
- **Stop the board**: "end whatever runs". The caller accepts that this can end the work of another client.

A start is refused before Core sends it, or by the answer of the board. In both cases nothing changed. A start
or stop is unconfirmed when Core sent it and got no answer. Then the board can be in either state.

A stop without a confirmed end has one of three results, because the caller has to do something different for each:

- **Withheld**: Core sent no stop, because the board said that the stream is that of another client.
- **Not taken**: Core sent the stop, and the board answered that it still streams.
- **Unconfirmed**: Core sent the stop, and no answer came.

## Invariants

- INV-STREAM-1 — Core never ends or changes the stream or log of another client, unless its caller asked for that. A connect counts as such a request for a live stream, and not for a log. There are two exceptions. One is the start without a check, see INV-STREAM-2. The other is the release of a live stream or a log: with no clear answer about the owner, Core sends the stop. When Core asks, only the answer "another client" holds the stop back. Before the first frame of a live stream Core asks. After the first frame Core does not ask, and it sends the stop at once.
- INV-STREAM-2 — Before a live start, Core asks the board who owns the stream. The answers "another client" and "unknown" refuse the start. The synchronous `StartStreaming()` cannot ask. It can take over the live stream of another client, and its documentation says so.
- INV-STREAM-3 — A live start sets everything on the board that decides what a sample means: channels, digital port, format and destination. It also switches a test pattern off. None of these changes during the stream.
- INV-STREAM-4 — Core reports a stream as started or stopped only when the board confirms it. With no answer after the command went out, the result is unconfirmed and the stream owner is unknown. It is never reported as refused or as stopped.
- INV-STREAM-5 — When the frames of a live stream stop and this program did not stop it, Core reports the silence. It changes nothing on the board.
- INV-STREAM-6 — Before the first command that changes the board, a connect can tell its caller who uses it. If the caller then cancels, nothing on the board has changed.

## Decisions

- 2026-12-24, by the maintainer, for the app: when another program uses the board, CONNECT asks "Take over / Cancel", and Cancel is the default. Taking over does what CONNECT did before. An automatic reconnect never asks and never takes over. INV-STREAM-6 and INV-RECON-6 are what Core needs for this. The texts for the person belong to the app. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for the app: CONNECT asks the same question when the board writes a log to its SD card, also when no program is connected. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: when a program starts a stream and releases it before any data arrived, and the board does not clearly say whose stream runs, Core sends the stop. A stop that does nothing is the worse fault. The accepted cost is a small chance that the stop ends the stream of another program. When the board clearly says that another program streams, no stop goes out. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: the same holds when data arrived and then ended. When the board does not say whose stream runs, Core sends the stop. The accepted cost is that the stop can end the stream of a client that took the board over. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: a connect of a caller that does not ask, such as a script or the MCP server, takes over a live stream. When the board writes a log, the connect is refused, and the caller gets a way to continue. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: when the board does not say who uses it, a connect fails, says that the board did not answer, and changes nothing. The caller can try again. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: a live start switches a test pattern of the board off, because the pattern decides what a sample means. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: the synchronous `StartStreaming()` stays without a check of the owner, and its documentation says so. The next major version can remove it, if nobody needs it. This decision does not approve the slice.

Why Core does not ask after the first frame: the frames of a running stream can hide the text answer of the
board, so each normal stop would wait and then go out anyway. Core also cannot tell a takeover from the frames.
When a subscriber is slow, old frames wait in a queue and look new. Three attempts in
[daqifi-core#1377](https://github.com/daqifi/daqifi-core/pull/1377) did not close this gap, and the decision accepts it.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board is idle | The program starts a stream | The board streams the channels of this program. The event is Stream Started. |
| Another client streams or logs | The program starts a stream with `StartStreamingAsync()` | Stream Start Refused. The other client loses no sample. |
| The board does not say who owns the stream | The program starts a stream with `StartStreamingAsync()` | Stream Start Refused. Nothing changed, so the program can try again. |
| Another client streams live | The program calls `StartStreaming()` | Core does not check the owner. The start can take the stream over, and then the other client gets no more data. |
| Another client used other channels and stopped | The program starts a stream | Each value has the name of the channel that it comes from. |
| Frames of the stream of this program still arrive | The program releases its stream | Core sends the stop at once and does not ask. |
| Frames arrived, and then another client took the board over | The program releases its stream | Core sends the stop at once and does not ask, so it ends the stream or log of the other client. This is a known limit. A program that wants to avoid it asks for the stream owner first. |
| The program started a stream, no frame arrived yet, and the board does not say who owns the stream | The program releases its stream | Core sends the stop. In rare cases this ends the stream or log of another client. |
| The program started a stream, no frame arrived yet, and the board says that another client streams or logs | The program releases its stream | Stream Stop Withheld, with "another client" as the reason. The stream or log of the other client goes on. |
| Frames arrived and then ended, and nothing says who owns the stream | The program releases its stream | Core sends the stop at once and does not ask. |
| The board does not say who owns the stream | The program asks to stop the board | Core sends the stop. |
| Another client streams, and the caller wants the board | The program stops the board, then starts | Stream Stopped, then Stream Started. |
| Another client streams or logs | The program connects, asks who uses the board, and cancels | The stream or log of the other client goes on. Nothing on the board changed. |
| Another client streams or logs | The program connects, asks who uses the board, and takes over | The board stops, and the program has the board. |
| The board does not say who uses it | The program connects and asks who uses the board | The connect fails and nothing on the board changed. The program can try again. |
| The firmware is too old to say who uses the board | The program connects and asks who uses the board | Core says that the firmware cannot tell, which is not the same as no answer. The program can still take the board, for example to update it. |
| The board writes a log, and no other program is connected | The program connects, asks who uses the board, and cancels | The log goes on. |
| Another client streams live | A program that does not ask connects | The connect takes the board over, and the stream of the other client ends. |
| The board writes a log | A program that does not ask connects | The connect is refused, and the log goes on. The result names the way to continue. |
| The board does not say who uses it | A program that does not ask connects | The connect fails and nothing on the board changed. The program can try again. |
| A test tool left a test pattern on the board | The program starts a stream | The pattern is off, and the values come from the inputs. |
| This program streams | The program enables a channel | Core refuses, and the channels stay as they are. |
| This program streams | Another client stops the board, or the link goes mute | Stream Went Quiet. The program knows from when its data is missing. |
| Core sent the start, and no frame and no answer came | The program waits for the result | Stream Start Unconfirmed. The board can be streaming, so the program does not treat it as refused. It asks again or stops the board. |
| Core sent the stop, and the board answers that it still streams | The program waits for the result | Stream Stop Not Taken. The stream counts as running. |
| Core sent the stop, and no answer came | The program waits for the result | Stream Stop Unconfirmed. The program does not say that the stream ended. It can repeat the stop. |

## Open Questions

- [x] Do stream frames on a new connection prove that no other client has the stream? No, because they can be old ones that waited in the USB buffer of the board. They do not have to: Core asks in one line and finds the answer among the frames. On a board with firmware 3.10.0 all 300 questions during a stream were answered, over USB and WiFi ([daqifi-core#1391](https://github.com/daqifi/daqifi-core/pull/1391)). Without a clear answer the owner is still unknown.
