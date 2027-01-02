# Set up a computer that tests every night

[README.md](README.md) says what a run does, and how to start one by hand. This page is for a computer that always has
boards and that nobody needs for other work, for example a Mac mini. There the same run starts by itself every night.
Don't do this on a computer that somebody works on: the run needs its boards at 4:00 AM, and it takes their USB ports.

**State:** runs by hand passed on a Mac with two boards. The start by `launchd` has not been tried yet, so step 6 is the
first real test of it.

## What it needs

| | |
| --- | --- |
| Computer | A Mac. Only macOS keeps the test programs away from other USB ports (`sandbox-exec`) and finds a board by its place on the hub. Linux works too, but connect only boards there that may be tested, and name each by its `port` |
| Disk | 20 GB free. After two runs the work folder had 1.6 GB, and it grows until four builds of each kind are kept |
| Boards | One is enough. Two are better: one with wires for the output checks, and one without wires for the app, which chooses the output that it drives |
| USB hub | One with its own power. A board is known by its port on the hub, so don't move cables after the setup |
| Wires | DIO0 to AI0, and DIO4 to DIO3, on the first board. Nothing else on these lines. Two outputs on one wire can damage the board, so DIO3 has to stay an input: `never_drive` |
| SD card | In the board that has `"sd": true`. The run writes one new file and deletes it |
| Internet | To get the code from GitHub and packages from NuGet |

It is not a runner for GitHub Actions, and must not become one: this repository is public, and a runner would run the
code of every pull request next to the boards.

## Steps

1. **Let the Mac stay awake and come back after a power cut.** Run `sudo pmset -a sleep 0 autorestart 1`. Turn on automatic
   login for the user that runs the tests, because the job starts only when that user is logged in. macOS offers this
   only with FileVault off, so keep nothing private on that Mac.
2. **Install the tools.** `xcode-select --install` brings git and Python. Install the .NET SDK that the `global.json` of
   daqifi-app names into `~/.dotnet`.
3. **Get the program**, in a clone that nobody works in:
   `git clone https://github.com/daqifi/daqifi-core.git ~/daqifi-nightly/runner`.
   The run gets the code under test itself. This clone only has the program that runs the tests, so update it now and then.
4. **Write `~/daqifi-nightly/config.json`**, as the [README](README.md#set-it-up) shows. Give each board its place and its
   serial number. Put the place of every board that must not be tested into `never_places`.
5. **Run it by hand.** First with `--check`, then one whole run, then a second one. The second compares itself with the
   first: nothing should be "slower".
6. **Start it as a job, while you are there.** Adapt `com.daqifi.nightly.plist`, copy it to `~/Library/LaunchAgents/`, and:

   ```bash
   plutil -lint ~/Library/LaunchAgents/com.daqifi.nightly.plist
   launchctl bootstrap gui/$(id -u) ~/Library/LaunchAgents/com.daqifi.nightly.plist
   launchctl kickstart gui/$(id -u)/com.daqifi.nightly        # one run now, without waiting for the night
   ```

   Read `~/daqifi-nightly/launchd.log` and `latest.md`. macOS may ask whether the program may use the local network. Say
   yes, or checks over WiFi can't work. Set `wifi` only after that.
   Then start it once more and stop it during the tests, as [below](#stop-it). `nightly.py` with `--check` has to call
   each board free afterwards. This has not been tried with a real board either.
7. **Choose where the result goes**: `results` names a second folder, and `slack_webhook_file` a file with the address of a
   Slack webhook.

From then on it runs at 4:00 AM.

## Stop it

- **For some nights:** `touch ~/daqifi-nightly/hold`. Delete the file to go on.
- **Now:** `launchctl kill SIGTERM gui/$(id -u)/com.daqifi.nightly`. It still leaves its board idle, which can take some
  minutes. Never use `SIGKILL`.
- **For good:** `launchctl bootout gui/$(id -u)/com.daqifi.nightly`, and delete the plist.

After a power cut in the middle of a run, a folder of `lock_folders` can be left over, and every run then says that the
boards are in use. Delete that folder when no run is active.
