# What DAQiFi Core is for

Core lets a .NET program use a DAQiFi board without knowledge of its commands or its wire format. A person who
reads a value in that program must be able to trust three things: which input it came from, when it was
measured, and whether something is missing.

That gives an order when two goals conflict:

1. Do not lose or mislabel measured data, also not the data of another program.
2. Say what is known, what is not known and what failed.
3. Be simple to call.

Core does not decide what a person sees, and it does not store recordings. The programs do.

## Words

Core owns the names of facts about the board and the connection. The apps use the same names and link here.

| Word | Meaning |
| --- | --- |
| Board | One physical DAQiFi device. "Device" is the object in the code. |
| Program | Anything that uses a board through Core. |
| Other client | A program on another connection to the same board. |
| Connection | From a successful connect to a disconnect or a drop. |
| Stream | The one acquisition of the board, wherever its data goes. |
| Live stream | A stream whose data goes to a program. |
| Log | A stream that the board writes to a file on its SD card. |
| Recording | Data that an app stores. Core has none. The type `SdCardRecording` is a log. |
| Stream owner | Nobody, this connection, another client, the SD card (a log that this connection did not start), or unknown. Old firmware cannot say it, and then Core says that. The board says where its stream goes, not who started it. |
| Update mode | The state in which the board takes new firmware: its bootloader for the main firmware, or the bridge to its WiFi module. It does not measure then. |

Do not use "session" alone in a rule. In the code it can mean a connection or a stream, and in the apps a recording.

## Events

| Event | Fact |
| --- | --- |
| Stream Started | The board confirmed a live stream that this program asked for. |
| Stream Start Refused | Core did not send a live start, or the board answered that it refused it. Nothing changed. |
| Stream Start Unconfirmed | Core sent a live start, and no frame and no answer came. The board can be streaming. |
| Stream Stopped | The board confirmed that it does not stream. |
| Stream Stop Unconfirmed | Core sent a stop, and no answer came. The stream can still run. |
| Stream Stop Not Taken | Core sent a stop, and the board answered that it still streams. |
| Stream Stop Withheld | Core sent no stop, because the board said that the stream is that of another client. |
| Stream Went Quiet | Frames of a live stream no longer arrive, and this program did not stop it. |
| Log Started | The board confirmed a log. |
| Log Start Refused | No log started, because of the name, the card or the stream owner. |
| Log Start Unconfirmed | Core sent the start of a log, and the answer is lost. Core then sends a stop. |
| Log Ended | The board confirmed that it closed the file of the log. |
| Log Stop Unconfirmed | Core sent a stop, and no answer came. The file can still be open. |
| Log Stop Not Taken | Core sent a stop, and the board answered that it still records. |
| Log Stop Withheld | Core sent no stop, because the board said that another client has it. |
| Log Downloaded | All bytes of a file arrived. |
| Log Download Failed | The download ended without all bytes. The file on the card is unchanged. |
| Update Refused | Core sent nothing that starts an update, because of the file, the board or a missing version. |
| Firmware Installed | The new firmware is on the board and its contents were checked. |
| Update Failed Safe | The update failed, and the old firmware is still there, or the board waits in its bootloader for the next try. |
| Update Failed Unsafe | The update failed, and Core cannot say that the board starts or can be updated again without a power cycle. |
| Connection Lost | The connection ended and nobody asked for it. |
| Connection Rebuilt | Automatic reconnect has the board and its settings back. |
| Reconnect Ended | Automatic reconnect stopped without a connection. |

## Rules

The [event model](../model/README.md) has the rules for the workflows in which several programs, or Core itself,
can act on one board.
