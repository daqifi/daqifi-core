# DAQiFi Core: start here

`Daqifi.Core` is the .NET SDK for DAQiFi data acquisition boards: it finds a board, connects, streams,
reads the SD card and updates firmware. `Daqifi.Mcp` is a thin MCP server over it. Everything targets
`net10.0`. Both ship to NuGet, so a public name is a promise.

This page is the entrance. Each rule has one home: here, or in the file a line links to.
`AgentGuideTests` fails when a path on this page does not exist.

## Where things are

| To change… | Go to |
| --- | --- |
| Connect, disconnect, status, the public face of a board | `src/Daqifi.Core/Device/DaqifiDevice.cs`, which delegates to `src/Daqifi.Core/Device/Internal/` |
| Live streaming and channel commands | `src/Daqifi.Core/Device/DaqifiStreamingDevice.cs`, `src/Daqifi.Core/Device/Internal/StreamingSessionController.cs`, `src/Daqifi.Core/Device/Internal/ChannelControlOperations.cs` |
| Wire frames to samples and timestamps | `src/Daqifi.Core/Device/Internal/StreamFrameDecoder.cs`, `src/Daqifi.Core/Device/TimestampProcessor.cs` |
| Question-and-answer text commands | `src/Daqifi.Core/Device/Internal/TextExchangeEngine.cs` (when to stop listening), `src/Daqifi.Core/Device/Internal/ExchangeLines.cs` (which lines count) |
| Automatic reconnect | `src/Daqifi.Core/Device/Internal/ReconnectSupervisor.cs` |
| SD card logs: start, list, download, parse | `src/Daqifi.Core/Device/SdCard/` |
| Finding boards (USB, WiFi, bootloader) | `src/Daqifi.Core/Device/Discovery/` |
| The text of a SCPI command | `src/Daqifi.Core/Communication/Producers/ScpiMessageProducer.cs`, and nowhere else |
| Serial, TCP and HID links | `src/Daqifi.Core/Communication/Transport/` |
| Channels, scaling | `src/Daqifi.Core/Channel/` |
| Rules that switch a digital output | `src/Daqifi.Core/Automation/`, which decides and sends nothing |
| What a custom board reports, and what Core does with it | `docs/adr/0004-custom-boards.md`, `src/Daqifi.Core/Device/Capabilities/`; the simulated one is `src/Daqifi.Core.Tests/Device/CustomBoard.cs` |
| CSV export | `src/Daqifi.Core/Export/` |
| Firmware update | `src/Daqifi.Core/Firmware/` |
| Checks on real boards, before a release | `scripts/nightly/README.md`, `src/Daqifi.Core.BoardChecks/Checks.cs` |
| MCP tools | `src/Daqifi.Mcp/Tools/DaqifiTools.cs` declares; `src/Daqifi.Mcp/DaqifiAgent.cs` (boards, channels, outputs), `src/Daqifi.Mcp/SdLogs.cs` (SD card) and `src/Daqifi.Mcp/Captures.cs` (live data) do |

Tests mirror these folders in `src/Daqifi.Core.Tests/` and `src/Daqifi.Mcp.Tests/`. The larger device
classes are being split into internal collaborators that see the device only through a small host
interface (`ISdCardOperationHost`, `ITextExchangeHost`…). New behavior goes in a collaborator, not in
`DaqifiDevice`.

Usage, thread-safety promises and errors, as a caller sees them: [docs/DEVICE_INTERFACES.md](docs/DEVICE_INTERFACES.md).
Decisions that are closed: [docs/adr/](docs/adr/).

## Build and test one part

```bash
dotnet build src/Daqifi.Core.Tests/Daqifi.Core.Tests.csproj
dotnet test src/Daqifi.Core.Tests/Daqifi.Core.Tests.csproj --filter "FullyQualifiedName~StreamFrameDecoder"
```

A filtered run takes seconds, all Core tests about a minute. Tests of one class can be spread over several
files, so search the tests for its name before you choose the filter. Warnings are errors. No test needs a board;
those that can use one skip themselves unless an environment variable names it. An added or changed MCP
tool changes a snapshot; accept it with
`DAQIFI_UPDATE_MCP_SNAPSHOT=1 dotnet test src/Daqifi.Mcp.Tests --filter FullyQualifiedName~ToolsListSnapshotTests`.

Before you write another fake board, look at these: `src/Daqifi.Core.Tests/Device/SdCard/SdBoardDouble.cs`
(SD card and streaming, by the rules of the firmware), `src/Daqifi.Mcp.Tests/DeviceDouble.cs` and
`src/Daqifi.Mcp.Tests/LoopbackBoard.cs` (MCP). Wait with
`src/Daqifi.Core.Tests/TestSupport/WaitUntil.cs` or a fake `TimeProvider`, never with a fixed sleep.

## Rules that break things

**The compiler does not check these.**

- `Communication`, `Channel` and `Internal` are the lower layers. They never use `Device`, `Firmware` or
  `Export`; code that both sides need goes down, not up.
- One operation at a time talks to a board. A sequence that must not be split runs in `RunExclusiveAsync`,
  which holds the one operation lock (`src/Daqifi.Core/Device/Internal/OperationSerializer.cs`). Don't add
  a second lock for the same purpose.
- `src/Daqifi.Core/Device/Internal/ChannelSet.cs` has the one lock on channels. Under it: no I/O, no
  `Send`, no event. The command gate in `ChannelControlOperations` is taken before it, never after.
- Raise events with `EventRaiser` and with no lock held. One subscriber that throws must not starve the rest.
- "This flow holds the lock" lives in an `AsyncLocal`. Start background work with
  `src/Daqifi.Core/Internal/CallerContextFree.cs`; a plain `Task.Run` inherits the claim and walks past the lock.
- Take delays and timeouts from the device's `TimeProvider`, so a test can drive them.
- What a board can do depends on its firmware. Gate it as
  [ADR 0001](docs/adr/0001-firmware-feature-gating.md) says; the oldest supported firmware is there too.

**The build or CI checks these; the linked section says how to satisfy them.**

- Public API: [the text files](CONTRIBUTING.md#changing-the-public-api-means-updating-publicapitxt) and
  [new members on an interface](CONTRIBUTING.md#adding-a-member-to-a-public-interface), which compile and
  then fail in `dotnet pack`.
- [`ConfigureAwait(false)`](CONTRIBUTING.md#awaits-in-daqificore-must-be-configureawaitfalse) in `Daqifi.Core`.
- [File-scoped namespaces, no underscores in public names](CONTRIBUTING.md#code-style-is-enforced-by-the-build-not-by-review).

## Intended behavior

Before you change how Core starts or stops a stream, reconnects, or logs to the SD card, read the rules in
[model/slices/](model/slices/). If your change alters a rule, a scenario or an outcome, change the slice in the
same pull request and leave its status at `draft`; only the maintainer approves it. A parser, an exporter, a
refactoring or a fix that keeps an existing rule needs no slice. Details:
[When to change the model](model/README.md#when-to-change-the-model). If you rename a test that
`model/evidence.md` cites, run `python3 .github/scripts/check-model-evidence.py`.

## Do not touch

- `src/Daqifi.Core/Communication/Messages/DaqifiOutMessage.cs`: [generated](CONTRIBUTING.md#regenerating-daqifioutmessage).
- `src/Daqifi.Core/PublicAPI.Shipped.txt`: only `scripts/post-release.py` changes it.
- `main`: every change lands by pull request, through [the merge queue](CONTRIBUTING.md#how-main-is-gated).

## Git, for agents

- `git fetch`, then branch from `origin/main`. Local `main` is often old.
- Never `git stash`. All worktrees share one stash, so a `pop` can give you the work of another session.
  Make a WIP commit instead.
- Before you change a large file, look for an open pull request that changes it too.
- Start a pull request description with what was wrong, in the words of a user, then how it was fixed.
  Name the issue (`closes #N`).
- Started on local `main`? `git switch -c fix/description`, then `git branch -f main origin/main`.
