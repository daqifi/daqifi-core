---
schemaVersion: 1
pattern: state-change
swimlane: Program → Board
status: draft
version: 1
covers: stop-log, download-log, show-download
---

# Record to the SD card and get the file back

A log is a stream that the board writes to a file. It is often the only copy of the data, so the rules
here protect the file first and the caller's convenience second.

The card, the WiFi module and the stream share hardware on the board. List, download, delete and format
need the stream to stop. A WiFi module that uses an existing network can make the card fail during a log, a listing or a download. The firmware before 3.10.0 empties a file when a log starts with its name.

## Invariants

- INV-LOG-1 — Starting a log or a live stream never empties or replaces a file that is on the card, unless the caller asked for that file to be replaced.
- INV-LOG-2 — A file operation never ends a running log. It is refused until the log ends.
- INV-LOG-3 — A download gives the complete file, or it fails. Core never reports a part of a file, or an error text of the board, as the file.
- INV-LOG-4 — Core reports a log as started or ended only when the board confirms it. With no answer after the command went out, the result is unconfirmed, and it is never reported as refused or ended.

INV-STREAM-1 in [start-stream.md](start-stream.md) applies here too: a log or a file operation does not
take the board from another client. Its exception for a release applies to a log: with no clear answer about
the owner, Core sends the stop. It does not apply to a file operation, which is refused then.

The three results of a stop without a confirmed end (withheld, not taken, unconfirmed) mean the same for a log.

## Decisions

- 2026-12-24, by the maintainer, for Core: when a program releases its log and the board gives no clear answer about the owner, Core sends the stop, as for a live stream. The accepted cost is that the stop can end the recording of another program. A clear answer that another client has the board holds the stop back, where Core asks. This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: Core itself checks that the name of a log is free, and refuses a name that is on the card. A new option lets a caller replace the file ([daqifi-core#1130](https://github.com/daqifi/daqifi-core/issues/1130)). This decision does not approve the slice.
- 2026-12-24, by the maintainer, for Core: `StopSdCardLoggingAsync` waits until the board confirms the end of the log, as `StopStreamingAsync` does. This decision does not approve the slice.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The card is free | The program starts a log | Log Started, with the file name, the format and the channels that the board records. |
| The board is on an existing WiFi network or set up for one, and the program is connected over USB | The program starts a log, lists, downloads or deletes | Core switches the WiFi module off before the board uses the card, and on again shortly after the last use, before a live stream, or when the program disconnects. Core leaves it alone when the board is its own access point, or gives no clear answer. A module that stays on does not hold the log or the file operation back. |
| Core switched the WiFi module off, and the USB connection ends before it is on again | The same program connects over USB again | Core switches the module on again. Until then WiFi is off. |
| The card has a file with that name | The program starts a log with the name | Log Start Refused. The file is unchanged. |
| The card has a file with that name | The program starts a log with the name and asks to replace the file | Log Started. The new log replaces the file. |
| The board refuses the start | The program starts a log | Log Start Refused, with the reason of the board. A live stream that ran before runs again. |
| A log runs | The program lists, downloads, deletes or formats | Core refuses and sends nothing. The log goes on. |
| A file operation waits for the board | Another thread starts a log | The file operation does not end the log. |
| A log runs | The program stops it | Log Ended, when the board has closed the file. |
| The board lost its card and ended the log by itself | The program stops the log | Core sends the stop, because the board can still stream over USB. Log Ended. When the board or its samples show it, Core says that the log ended before the stop. |
| Core sent the start, and the answer is lost | The program waits for the result | Log Start Unconfirmed. Core sends a stop, so that no log runs that nobody knows about. The file can have a part of a log. |
| The board says that another client has it | The program releases its log | Log Stop Withheld. Core sends no stop. |
| The board does not say who has it | The program releases its log | Core sends the stop. This can end the stream or log of another client. |
| Another client ended the log of this program and started its own | The program releases its log | Core sends the stop, and it ends the log of the other client. This is a known limit: Core takes a log on the card for its own while it has one. |
| Core sent the stop, and the board answers that it still records | The program waits for the result | Log Stop Not Taken. The log counts as running. |
| Core sent the stop, and no answer came | The program waits for the result | Log Stop Unconfirmed. The program does not read the file as complete. |
| The card has the file | The program downloads it | Log Downloaded, with every byte up to the end marker. |
| The transfer stops part-way | The program downloads a file | Log Download Failed. The file on the card is unchanged. |

## Open Questions

- Is WiFi off during a log and a file operation by default, or only when a program asks for it? The rows above say by default.
