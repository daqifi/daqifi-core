# Checks on real boards

One command tests the newest `main` of this repository and of [daqifi-app](https://github.com/daqifi/daqifi-app) on the
boards at the USB ports of a computer. It takes 5 to 15 minutes and needs nobody. At the end a short text says what
passed, what failed, and what got slower than usual.

**Start it by hand before a release**, with the commits that you want to release as `core_branch` and `app_branch`. On a
computer that always has boards it can also run [every night](own-computer.md). The code calls each run a night.

## What it does

1. It gets and builds the newest Core, the newest app, and that app with the newest Core in it. What does not build is
   in the result too.
2. On each board it runs the checks of Core (`dotnet run --project src/Daqifi.Core.BoardChecks -- list` names them),
   over USB and, where the board has it, over WiFi. Then it runs the real app with
   [HeadlessBench](https://github.com/daqifi/daqifi-app/blob/main/tools/system-test/HeadlessBench/README.md).
3. A check that fails or is slower than usual runs once more. If it stays bad, an older build that was fine runs on the
   same board. So the result can say whether to look at the code or at the board.
4. It compares the night with the ones before. "Slower" is more than 25% above the median of the last seven nights, and
   also above the noise of that number, in the run and in its repeat.

## What it never does

- **It opens only the boards in its configuration.** It never searches. The boards give no serial number before their
  port is open, and they all look the same, so a board is named by its place on the USB hub. If the place can't be read,
  nothing is opened. Then the board has to answer with the right serial number before it gets anything but that question.
- **No test program can open another port**, even if the code under test tries to, as the app does when it searches for a
  board. macOS refuses it (`sandbox-exec`), and the night does not start if a try with two files shows that it doesn't.
  On Linux there is no such guard, so connect only boards there that may be tested.
- It leaves a board alone that streams or records, or whose port another program has open. If that is so for all boards, or
  if another program has a lock of the bench, the night ends at once. The result says so, and it is not a failure.
- It never drives both ends of a wire between two digital lines, which could damage the board. A configuration that
  would do it is refused.
- It changes no network or calibration setting and no firmware. It writes one file with a new name to an SD card, `nightly_<date>_<number>.bin`,
  never over another one, and deletes only that. The app's run gives the board another name for a moment and puts the old one back.
- It leaves no board busy. After each program that had the board, also one that hung and was killed, `board_link.py` stops the stream and
  the log and releases the outputs, without Core. If a board does not answer for 30 seconds, it is left as it is, and the
  result says `NEEDS A LOOK`. Only with `may_restart` it is restarted. If a night
  broke off and its board is busy at the next one, that can also be a recording that somebody started since. So it is
  left alone, and the result says `NEEDS A LOOK`.
- **Each connection of the checks of Core first asks which board it is**, and whether it is idle, and sends nothing else
  if the answer is not the right one. The tests of that board then end, and nothing stops what it does. That counts for an old WiFi address too.

## Set it up

It needs macOS or Linux, Python 3.9, git and the .NET SDK that the `global.json` of the app names. Write a configuration
and keep it on that computer: it has serial numbers in it.

```json
{
  "work": "~/daqifi-nightly",
  "never_places": ["0-1.3.2"],
  "boards": [
    {
      "name": "board 1",
      "place": "0-1.3.3",
      "serial": "<as *IDN? gives it, hexadecimal>",
      "wifi": true,
      "app": false,
      "sd": false,
      "never_drive": [3],
      "analog_wire": "0:0",
      "digital_wire": "4:3"
    }
  ]
}
```

| Setting | Meaning |
| --- | --- |
| `place` | Where the board is: `0-1.3.3` is port 3 of the hub at `0-1.3`. `ioreg -p IOUSB` shows it, and so does pyserial as `location`. On Linux, give `port` instead |
| `never_places` | A board at one of these places is refused, also when someone writes it into the configuration |
| `never_drive` | Digital lines that must stay inputs. A wire that starts there is refused, and so is the app, which chooses its line itself |
| `may_restart` | A board that does not answer may be restarted |
| `lock_folders` | Folders that other programs of the bench make while they use it. The night makes them too, and does not run if one is there |
| `lock_commands` | Locks that a program takes and releases, for example `[{"take": ["bash", "~/lock.sh", "acquire", "board", "nightly", "10800", "5"], "release": ["bash", "~/lock.sh", "release", "board", "nightly"]}]`. Any exit code but 0 of `take` means that another program has the lock |
| `min_free_gb` | With less free space than this, 20 without it, nothing runs |
| `wifi` | Test over WiFi too. The board says its address over USB |
| `app` | Run the app on this board too |
| `sd` | Test the SD card. Firmware 3.10.0 loses samples on the card while its WiFi joins a network, so leave it out there |
| `analog_wire`, `digital_wire` | `0:0` is a wire from DIO0 to AI0, `4:3` one from DIO4 to DIO3. The first line gets driven: **nothing else may drive it** |
| `rows` | Only these checks of Core |
| `core_branch`, `app_branch` | Test this branch or full commit in place of `main`, for example that of a pull request or a release |
| `max_minutes` | The night ends after this time, 120 without it |
| `results` | A second folder for the results |
| `slack_webhook_file` | A file with the address of a Slack webhook. The result then goes there too |

```bash
python3 scripts/nightly/nightly.py ~/daqifi-nightly/config.json --check   # are the boards there and free?
python3 scripts/nightly/nightly.py ~/daqifi-nightly/config.json           # one night, now
```

`~/daqifi-nightly/latest.md` has the newest result, `nights/` every night with its numbers, and `logs/` all the output of
the last 14. Serial numbers, addresses and ports are taken out of the results, and are still in the logs.

A run keeps the Mac awake. Stop it with Ctrl+C: it still leaves its board idle, which can take some seconds. To keep the
boards for yourself, make a file `hold` in the work folder. No run starts while it is there, and one that is active stops
before its next board.

To run it every night, use a computer of its own: [own-computer.md](own-computer.md).

## Change it

`python3 scripts/nightly/test_nightly.py` runs whole nights against a simulated board, in about three minutes. The
simulated board can lose samples, answer slowly, hang, or have its wires cut
(`dotnet run --project src/Daqifi.Core.BoardChecks -- simulate 9760 --fault lose`). To add a check, add it to `Checks.All`.
Each has a connection of its own and puts back what it changes.
