---
schemaVersion: 1
pattern: state-change
swimlane: Program → Board
status: draft
version: 1
covers: show-update-result
---

# Update the firmware of a board

A board has two kinds of firmware: its main firmware, and the one of its WiFi module. Each has its own update.
For the main firmware, the board restarts into its bootloader, which erases the old firmware first. From then until
the end, the board cannot start. For the WiFi module, the board opens a bridge to the module, and its console is silent meanwhile. Microchip's tool then
writes the module, or Core does it itself when the program asks for that.

So an update is the one operation of Core that can leave a board that does not work. The rules protect other boards first,
this board second, and the caller's convenience last.

## Invariants

- INV-FW-1 — An update erases only the board that the caller chose. When Core cannot tell which bootloader belongs to it, the update stops before the erase.
- INV-FW-2 — Core checks the firmware file, or the version that the WiFi tool needs, before it changes the board. An incomplete file never reaches a board.
- INV-FW-3 — A failure or a cancel after the erase began leaves the bootloader empty and ready for the next try, as long as Core can reach it. Core never erases firmware that it has already checked.
- INV-FW-4 — Each failure says what is on the board now: the old firmware, an empty bootloader, perhaps a part of the new firmware, or the new firmware without a confirmed restart. When Core does not know, it reports the worse case.
- INV-FW-5 — Core reports an update as complete only when it has compared the contents with the file and the board runs the new version.
- INV-FW-6 — When an update of the WiFi module fails or is canceled, Core takes the board out of its update mode again. If it cannot confirm that, it says so.
- INV-FW-7 — One update runs at a time. From the moment that a board goes into update mode, nothing else that this program does reaches it.
- INV-FW-8 — Core offers an update only when the installed version is known and older than the release. An unknown version and a newer one are answers of their own.

INV-STREAM-1 in [start-stream.md](start-stream.md) is about the stream or log of another client. Whether an update must keep it is an open question.

Who keeps the settings and the calibration of a board through an update is not in this document. It has rules of its own.

- INV-FW-9 — Core writes the WiFi module itself only when it has the radio calibration of that module, and has saved the old contents to a file that it can find again for the same board. It writes the calibration back unchanged.
- INV-FW-10 — A WiFi module that Core wrote only in part does not start, and the next update can finish it. After the first erase, Core finishes the write even when the caller cancels.
- INV-FW-11 — The main firmware is written only to the board that it was built for. A file that names another board is refused, and a file that names none is refused for a board that is not a Nyquist.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The board runs its firmware, and no other board is in its bootloader | The program updates it | Firmware Installed. The board is connected again. |
| Another board is already in its bootloader | The program updates a board and names no target | Core does not touch the other board. If the updated board does not appear, the update fails and names the boards that it left alone. |
| Two bootloaders are there, and either can be the board | The program updates without a target | Update Failed Safe. Core erased nothing, and the answer lists both. |
| Core cannot read which bootloaders are there | The program updates without a target | Update Refused before the restart. The board still runs its firmware. |
| The file has no end record | The program updates | Update Refused. Core sent nothing to the board. |
| The file names another board, or names none and the board is not a Nyquist | The program updates | Update Refused. Core sent nothing to the board. |
| The board is in its bootloader and has reported no part number | The program updates | Core accepts the file, because nothing says that it is wrong. |
| The bootloader does not answer | The program updates | Core restarts it one time and tries again. After that: Update Failed Safe. The old firmware is unchanged, and the advice is to unplug the board for 10 seconds. |
| The erase has begun | Writing fails, the contents do not match, or the caller cancels | Core erases again. Update Failed Safe: the board waits in its bootloader. |
| The erase has begun | The USB link is lost | Update Failed Unsafe. The advice is a power cycle and a new update. |
| The contents are checked | The board does not come back in time | Core does not erase. It says that the new firmware is there and that the restart is not confirmed. |
| The board is back | It does not answer the first questions | The update is not complete. Core says that the new firmware is there, and that nobody knows which version runs. |
| The WiFi tool ends without an error, and never says that it was successful | The program updates the WiFi module | The update failed. The end of a tool alone proves nothing. |
| The board is in the update mode of its WiFi module | The tool fails, or the caller cancels | Core takes the board out of that mode, and restarts it when the request cannot be taken back otherwise. |
| Core writes the WiFi module itself, and the package is damaged or of a release that Core does not know | The program updates the WiFi module | Update Refused. Core sent nothing to the board. |
| Core writes the WiFi module itself, and the module has no valid calibration | The program updates the WiFi module | Core takes the calibration from the backup that it noted for an unfinished update of this board, when the rest of the module fits that update. Otherwise it changes nothing and says so. |
| Core writes the WiFi module itself, and the board reports no serial number | The program updates the WiFi module | The update failed, and the module is unchanged: Core could not find its backup again. |
| The flash of the WiFi module ignores the first erase | Core writes the WiFi module itself | Core reads that and stops. The module is unchanged. |
| Core has begun to write the WiFi module | The USB link is lost | The update failed. Core says that the module has no working firmware, and that the same update on the same computer finishes it. |
| Core has opened the port to write the WiFi module, and the USB link was lost | A module answers on the same port again | Core does not go on by itself, because another module could answer by then. A new update asks the board for its serial number first. |
| Core has begun to write the WiFi module | The contents read back wrong | Core writes the wrong parts again, twice. If they stay wrong, the update failed and the module does not start. |
| The WiFi module has the newest version | The program updates the WiFi module | Core writes nothing and reports the update as complete. |
| The release cannot be looked up, and the version of the WiFi module is one that Core supports | The program updates the WiFi module | Core writes nothing and reports the update as complete, with the reason. |
| The installed version cannot be read | The program asks if there is an update | Core offers none and says that the version is unknown. |

## Open Questions

- [ ] May Core write the WiFi module itself (INV-FW-9 and 10)? It is switched off by default. It has written one real module, from a Mac, also after a power cut. Recommendation: on for macOS and Linux, where Microchip's tool does not run. [daqifi-core#271](https://github.com/daqifi/daqifi-core/issues/271)
- [ ] Must an update be refused while another client streams or a log runs, unless the caller allows it? Today Core asks nobody and restarts the board, which ends the work of the other client. Recommendation: yes, with the same answers as for a connect, and with a way to continue, because a board that does not answer needs its update most.
- [ ] Must an update of the WiFi module leave WiFi switched off when it was off before? Today Core switches it on and saves that. Recommendation: yes.
- [ ] What must Core give the caller after an update (INV-FW-5)? Recommendation: the version that the board reports after its restart, and whether it answered. [daqifi-core#1111](https://github.com/daqifi/daqifi-core/issues/1111) has the details.
