#!/usr/bin/env python3
"""Tests the newest Core and the newest app on the boards of a bench, with nobody there. See README.md.

  nightly.py <config.json>          one night
  nightly.py <config.json> --check  looks at the boards, tests nothing

Exit codes: 0 nothing new is wrong, 1 something is, 2 it could not run.
"""
from __future__ import annotations

import contextlib
import fcntl
import functools
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import time
import urllib.request
from datetime import datetime
from pathlib import Path

import compare
from board_link import Board, InUse, LinkError, check_guard

CORE = "https://github.com/daqifi/daqifi-core.git"
APP = "https://github.com/daqifi/daqifi-app.git"
BUILDS_TO_KEEP = 4
NOT_OUR_BOARD = 4  # the exit code of the checks of Core
NIGHTS_TO_KEEP = 90


class Stopped(Exception):
    """The night has to end early. The message is for a person."""


class Cancelled(Stopped):
    """Somebody stopped the run and may want the boards now, so nothing else may start."""


class Busy(Stopped):
    """Other programs use the bench. That is no failure, and the next night tries again."""


class Night:
    def __init__(self, config: dict):
        self.config = config
        self.work = Path(config["work"]).expanduser()
        self.end = time.monotonic() + config.get("max_minutes", 120) * 60
        self.started = datetime.now()
        self.logs = self.work / "logs" / self.started.strftime("%Y-%m-%d-%H%M%S")
        self.nights = self._earlier_nights()
        self.record: dict = {
            "date": self.started.strftime("%Y-%m-%d"), "commits": {}, "checks": {}, "notes": [], "boards": {},
        }
        self.runs = 0
        self.ours = False  # whether a test of this night left the board as it is now
        for folder in (self.logs, self.work / "nights", self.work / "builds", self.work / "state"):
            folder.mkdir(parents=True, exist_ok=True)

    # ---- files

    def _earlier_nights(self) -> list[dict]:
        nights = []
        for file in sorted((self.work / "nights").glob("*.json"), reverse=True)[:30]:
            try:
                night = json.loads(file.read_text())
                if "busy" not in night:  # such a night has nothing to compare with
                    nights.append(night)
            except ValueError:
                print(f"{file} can't be read, and does not count")
        return nights

    def note(self, text: str) -> None:
        print(text, flush=True)
        self.record["notes"].append(text)

    def hide(self, text: str) -> str:
        """Takes out what must not leave the computer: serial numbers, addresses, ports and the home folder."""
        for board in self.config["boards"]:
            serial = int(board["serial"], 16)
            text = re.sub(rf"(?i)\b(0x)?0*{serial:x}\b|\b{serial}\b", "<serial>", text)
        text = re.sub(r"/dev/\S+?(?=['\",;\s]|$)", "<port>", text)
        text = re.sub(r"\b\d{1,3}(\.\d{1,3}){3}\b", "<address>", text)
        return text.replace(str(Path.home()), "~")

    def save(self) -> str:
        """Writes the night and its summary, and returns the summary."""
        record = json.loads(self.hide(json.dumps(self.record)))
        text = compare.summary(record, self.nights)
        name = self.started.strftime("%Y-%m-%d-%H%M%S")
        (self.work / "nights" / f"{name}.json").write_text(json.dumps(record, indent=1))
        for folder in {self.work, Path(self.config.get("results", self.work)).expanduser()}:
            folder.mkdir(parents=True, exist_ok=True)
            (folder / "latest.md").write_text(text)
            if folder != self.work:
                (folder / f"{name}.md").write_text(text)
        return text

    def clean_up(self) -> None:
        """Deletes old files of its own, in its own folder."""
        for pattern, keep in (("nights/*.json", NIGHTS_TO_KEEP), ("logs/*", 14)):
            for old in sorted(self.work.glob(pattern), reverse=True)[keep:]:
                shutil.rmtree(old) if old.is_dir() else old.unlink()
        for kind in ("core", "app", "both"):
            builds = sorted((self.work / "builds").glob(f"{kind}-*"), key=lambda b: b.stat().st_mtime, reverse=True)
            for old in builds[BUILDS_TO_KEEP:]:
                shutil.rmtree(old)

    # ---- programs

    def run(self, command: list, minutes: float, cwd: Path | None = None, env: dict | None = None) -> tuple[int | None, str]:
        """The exit code and the output. No code: it did not end in time, and it and all that it started were killed."""
        left = self.end - time.monotonic()
        if left < 30:
            raise Stopped("the time for this night is over")
        self.runs += 1
        log = self.logs / f"{self.runs:02}-{Path(str(command[0])).name}.log"
        with open(log, "w", encoding="utf-8") as out:
            out.write(" ".join(map(str, command)) + "\n")
            out.flush()
            process = subprocess.Popen(
                [str(c) for c in command], cwd=cwd, env={**os.environ, "DOTNET_CLI_TELEMETRY_OPTOUT": "1", **(env or {})},
                stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT, start_new_session=True)
            try:
                code: int | None = process.wait(min(minutes * 60, left))
            except subprocess.TimeoutExpired:
                if left < minutes * 60:
                    raise Stopped("the time for this night is over") from None
                code = None
            finally:
                # Also what the program left running, and also when this run is being stopped: it holds the port.
                try:
                    os.killpg(process.pid, signal.SIGKILL)
                except (ProcessLookupError, PermissionError):
                    pass
                process.wait()
        return code, log.read_text(encoding="utf-8", errors="replace")

    def must(self, command: list, minutes: float, what: str, cwd: Path | None = None) -> str:
        code, output = self.run(command, minutes, cwd)
        if code != 0:
            errors = [line.strip() for line in output.splitlines() if re.search(r"\berror\b|fatal:", line)]
            detail = re.sub(r"\s*\[[^\]]*\]$", "", errors[0])[:300] if errors else "see the log"
            raise Stopped(f"{what}{' did not end in time' if code is None else ' failed'}: {detail}")
        return output

    # ---- code

    def fetch(self, name: str, url: str) -> tuple[Path, str]:
        folder = self.work / "src" / name
        if not (folder / ".git").exists():
            self.must(["git", "clone", "--quiet", url, folder], 15, f"the clone of {name}")
        branch = self.config.get("core_branch" if name == "core" else "app_branch", "main")
        self.must(["git", "fetch", "--quiet", "origin", branch], 10, f"the fetch of {name}", folder)
        self.must(["git", "checkout", "--quiet", "--force", "--detach", "FETCH_HEAD"], 5, f"the checkout of {name}", folder)
        return folder, subprocess.run(["git", "rev-parse", "HEAD"], cwd=folder, capture_output=True, text=True, check=True).stdout.strip()

    def build(self, name: str, project: str, folder: Path, commit: str, options: tuple = ()) -> Path:
        """The folder with the program. One that is there already is used again."""
        target = self.work / "builds" / f"{name}-{commit}"
        if target.exists():
            os.utime(target)
            return target
        part = target.with_name("part-" + target.name)
        shutil.rmtree(part, ignore_errors=True)
        self.must(["dotnet", "publish", folder / project, "-c", "Release", "-o", part, *options],
                  25, f"the build of {name}", folder)  # in its folder, where its global.json counts
        # The app comes with native files for 40 kinds of computer, 600 MB, and this is one of them.
        ours = ("osx", "unix") if sys.platform == "darwin" else ("linux", "unix")
        for other in (part / "runtimes").glob("*"):
            if not other.name.startswith(ours):
                shutil.rmtree(other)
        part.rename(target)
        return target

    def prepare(self) -> dict[str, tuple[Path, str]]:
        """The programs to test with and the commit of each. What does not build is a failure of the night."""
        programs = {}

        def attempt(key: str, make) -> None:
            try:
                programs[key] = make()
                self.record["checks"][f"build / {key}"] = result("pass", "")
            except Cancelled:
                raise
            except Stopped as e:
                if self.end - time.monotonic() < 30:
                    raise
                self.record["checks"][f"build / {key}"] = result("fail", str(e))

        core, core_commit = self.fetch("core", self.config.get("core", CORE))
        self.record["commits"]["core"] = core_commit
        attempt("core", lambda: (self.build("core", "src/Daqifi.Core.BoardChecks", core, core_commit), core_commit))
        if not any(b.get("app") for b in self.config["boards"]):
            return programs

        app, app_commit = self.fetch("app", self.config.get("app", APP))
        self.record["commits"]["app"] = app_commit
        bench = "tools/system-test/HeadlessBench"
        attempt("app", lambda: (self.build("app", bench, app, app_commit), app_commit))

        def both() -> tuple[Path, str]:
            """The app with the newest Core in place of the one that it asks for: what its next update will do."""
            commit = f"{app_commit[:12]}-{core_commit[:12]}"
            if (self.work / "builds" / f"both-{commit}").exists():
                return self.build("both", bench, app, commit), commit
            folder, _ = self.fetch("app-with-core", self.config.get("app", APP))
            self.must(["git", "checkout", "--quiet", "--force", app_commit], 5, "the checkout of the app", folder)
            feed = self.work / "feed"
            shutil.rmtree(feed, ignore_errors=True)
            version = f"99.0.0-nightly.g{core_commit[:12]}"
            self.must(["dotnet", "pack", core / "src/Daqifi.Core", "-c", "Release", "-o", feed, f"-p:PackageVersion={version}",
                       "-p:EnablePackageValidation=false"], 10, "the package of core")
            project = folder / "Daqifi.Avalonia/Daqifi.Avalonia.csproj"
            text, count = re.subn(r'(Include="Daqifi\.Core" Version=")[^"]+', rf"\g<1>{version}", project.read_text())
            if count != 1:
                raise Stopped("the app does not name its version of core where it did")
            project.write_text(text)
            options = (f"-p:RestoreAdditionalProjectSources={feed}", "-p:RestoreLockedMode=false", "-p:RestoreForceEvaluate=true")
            built = self.build("both", bench, folder, commit, options)
            for package in (Path.home() / ".nuget/packages/daqifi.core").glob("99.0.0-nightly.*"):
                shutil.rmtree(package)  # NuGet keeps each one for ever
            return built, commit

        attempt("app with the newest core", both)
        return programs

    # ---- checks

    def older_build(self, kind: str, key: str, commit: str) -> tuple[Path, str, str] | None:
        """The newest build of another commit that passed this check and is still here, with its commit and date."""
        for night in self.nights:
            check = night["checks"].get(key)
            if check and check["status"] in ("pass", "flaky") and check.get("commit") not in (None, commit):
                folder = self.work / "builds" / f"{kind}-{check['commit']}"
                if folder.exists():
                    return folder, check["commit"], night["date"]
        return None

    def same_code_passed(self, key: str, commit: str) -> str | None:
        for night in self.nights:
            check = night["checks"].get(key)
            if check and check["status"] in ("pass", "flaky") and check.get("commit") == commit:
                return night["date"]
        return None

    def test(self, board: Board, link: str, kind: str, program: Path, commit: str, run) -> None:
        """Runs all checks of a program, the bad ones again, and those that stay bad with an older build.

        `run(program, rows)` gives {check: result}, for all checks when rows is None.
        """
        def key(check: str) -> str:
            return f"{board.name} / {link} / {check}"

        def bad(results: dict) -> list[str]:
            return [c for c, r in results.items()
                    if r["status"] == "fail" or r["status"] == "pass" and compare.worse_metrics(r, self.nights, key(c))]

        results = run(program, None)
        for check, found in results.items():
            self.record["checks"][key(check)] = {**found, "commit": commit}
        again = bad(results)
        if not again:
            return

        second = run(program, again)
        for check in again:
            one, two = results[check], second.get(check, result("fail", "it did not run again"))
            if one["status"] == "fail" and two["status"] == "pass":
                results[check] = {**two, "status": "flaky", "message": f"The first time: {one['message']}"}
            elif one["status"] == "pass" and two["status"] == "pass":
                results[check] = compare.better_of(one, two)
            elif one["status"] == "pass":
                results[check] = {**one, "status": "flaky", "message": f"The second time: {two['message']}"}
            self.record["checks"][key(check)] = {**results[check], "commit": commit}

        # Is it the code, or the board? An older build that passed once says it, on the same board a minute later.
        older: dict[Path, list[str]] = {}
        for check in bad({c: results[c] for c in again}):
            entry = self.record["checks"][key(check)]
            same = self.same_code_passed(key(check), commit)
            found = self.older_build(kind, key(check), commit)
            if same:
                entry["cause"] = f"The same code was fine on {same}, so look at the board."
            elif found:
                older.setdefault(found[0], []).append(check)
        for folder, rows in older.items():
            before = run(folder, rows)
            for check in rows:
                entry = self.record["checks"][key(check)]
                _, old_commit, date = self.older_build(kind, key(check), commit)
                is_bad = check not in before or check in bad({check: before[check]})
                entry["cause"] = (f"{short(old_commit)}, which was fine on {date}, has it now too, so look at the board."
                                  if is_bad else f"{short(old_commit)} does not have it, so look at the changes since then.")

    def core_checks(self, board: Board, address: str | None):
        """Over WiFi with an address, and over USB without one."""
        def run(program: Path, rows: list[str] | None) -> dict:
            target = f"tcp:{address}" if address else board.target
            command = [*board.only_this_port(), "dotnet", program / "Daqifi.Core.BoardChecks.dll", "run", target, "--serial", board.settings["serial"]]
            for wire, (driven, read) in board.wires.items():
                command += ["--" + wire.replace("_", "-"), f"{driven}:{read}"]
            if board.settings.get("sd"):
                command.append("--sd")
            rows = rows or board.settings.get("rows")
            results: dict = {}
            while True:
                out = self.logs / f"core-{self.runs + 1}.json"
                code, output = self.use(board, [*command, "--out", out, *(["--rows", ",".join(rows)] if rows else [])], 12, lambda: is_ours(out))
                found, left = read_core(out, code, output)
                if code == NOT_OUR_BOARD:
                    raise InUse(f"over {'WiFi' if address else 'USB'}, {next(reversed(found.values()))['message']}")
                results.update(found)
                if not left or left == rows:
                    return results
                rows = left  # One check hung. The ones after it get a board that is idle again.
        return run

    def app_checks(self, board: Board):
        memory = self.work / "state" / f"name-of-{board.name.replace(' ', '-')}"

        def run(program: Path, rows: list[str] | None) -> dict:
            out = self.logs / f"app-{self.runs + 1}"
            command = [*board.only_this_port(), "dotnet", program / "HeadlessBench.dll", "--port", board.target, "--out"]
            board.check_free()  # the app does not ask before it takes a board
            code, output = self.use(board, [*command, out, "--rate", "100", "--seconds", "10"], 8, lambda: app_had_it(out / "results.jsonl"))
            results = read_app(out / "results.jsonl", code, output)
            # The run gives the board another name for a moment. If it was stopped then, the old name has to come back.
            name = re.search(r"name='([^']*)'", results.get("DEV-INFO/works", {}).get("message", ""))
            stuck = name and name.group(1).startswith("HeadlessBench-")
            if name and not stuck:
                memory.write_text(name.group(1))
            if memory.exists() and (stuck or results.get("DEV-NAME/cleanup", {}).get("status") == "fail"):
                folder = self.logs / f"name-{self.runs}"
                code, _ = self.use(board, [*command, folder], 3, lambda: app_had_it(folder / "results.jsonl"),
                                   {"DAQIFI_RESTORE_NAME": memory.read_text()})
                self.note(f"{board.name}: its name was {'put back' if code == 0 else 'NOT put back'} after a run of the app")
            return {c: r for c, r in results.items() if rows is None or c in rows}
        return run

    # ---- boards

    def dirty(self, board: Board) -> Path:
        """This file is there while a test uses the board, so also after a night that ended in the middle."""
        return self.work / "state" / f"in-use-{board.name.replace(' ', '-')}"

    def use(self, board: Board, command: list, minutes: float, is_ours, env: dict | None = None) -> tuple[int | None, str]:
        """Runs a program that uses the board, and leaves the board idle. What the program did not start is not stopped."""
        try:
            return self.run(command, minutes, env=env)
        finally:
            self.ours = is_ours()
            if self.ours:
                self.leave_idle(board)
            else:
                board.check_free()

    def leave_idle(self, board: Board) -> None:
        state = board.leave_idle()
        self.ours = False
        if state == "restarted":
            self.note(f"{board.name} did not answer after a test, and was restarted")

    def test_board(self, board: Board, programs: dict) -> None:
        if self.dirty(board).exists():
            # The last night broke off. What the board does now can be that, or a recording that somebody started since.
            board.release_lines()
        board.check_free()
        self.dirty(board).touch()
        self.record["boards"][board.name] = "in use"
        try:
            if "core" in programs:
                self.test(board, "USB", "core", *programs["core"], self.core_checks(board, None))
                if board.settings.get("wifi"):
                    address = board.settings.get("wifi_address") or board.wifi_address()
                    if address:
                        self.test(board, "WiFi", "core", *programs["core"], self.core_checks(board, address))
                    else:
                        self.note(f"{board.name} is not on the WiFi, so nothing was tested over it")
            if board.settings.get("app"):
                if "app" in programs:
                    self.test(board, "app", "app", *programs["app"], self.app_checks(board))
                if "app with the newest core" in programs:
                    self.test(board, "app with the newest core", "both", *programs["app with the newest core"], self.app_checks(board))
        finally:
            if self.ours:  # it was stopped from outside before the board was idle
                self.leave_idle(board)
            if not isinstance(sys.exc_info()[1], LinkError):
                self.dirty(board).unlink()
                self.record["boards"][board.name] = "idle"

    def in_use(self, board: Board) -> str | None:
        """Why the board can't be had now. None if it is free, or if a person has to know more, which its test will say."""
        try:
            board.check_free()
        except InUse as e:
            return None if self.dirty(board).exists() else str(e)
        except LinkError:
            pass
        return None

    def go(self) -> None:
        try:
            boards = [Board(settings, self.config.get("never_places", [])) for settings in self.config["boards"]]
            self.record["boards"] = {board.name: "not touched" for board in boards}
            free = shutil.disk_usage(self.work).free / 1e9
            if free < self.config.get("min_free_gb", 20):
                raise Stopped(f"only {free:.0f} GB of the disk are free")
            if sys.platform == "darwin":
                check_guard()
            used = {board.name: self.in_use(board) for board in boards}
            if boards and all(used.values()):
                raise Busy("; ".join(f"{name}: {why}" for name, why in used.items()))
            programs = self.prepare()
            for board in boards:
                if (self.work / "hold").exists():
                    raise Stopped(f"the file {self.work / 'hold'} says to leave the boards alone")
                try:
                    self.test_board(board, programs)
                except LinkError as e:
                    if self.dirty(board).exists():
                        if self.record["boards"][board.name] == "not touched":
                            e = LinkError(f"{e}. An earlier night broke off on it, so nothing was stopped: stop the board yourself "
                                          f"if that is what still runs, and then delete {self.dirty(board)}")
                        self.record["boards"][board.name] = f"NEEDS A LOOK: {e}"
                        self.record["checks"][f"{board.name} / left working"] = result("fail", str(e))
                    else:
                        self.note(f"{board.name} was not tested: {e}")
                    cause: BaseException | None = e
                    while cause and not isinstance(cause, Stopped):
                        cause = cause.__context__
                    if cause:  # the board did not get idle after a stop from outside, and the stop still counts
                        raise cause from None
        except Busy:
            raise
        except (Stopped, LinkError) as e:
            # A failure also when all before it passed: what did not run is not known.
            self.record["checks"][compare.ABOUT_THE_NIGHT[0]] = result("fail", f"it ended early: {e}")


def short(commit: str) -> str:
    """A build of two repositories has both commits in its name."""
    return "-".join(part[:8] for part in commit.split("-"))


def result(status: str, message: str, metrics: list | None = None) -> dict:
    return {"status": status, "message": message.rstrip("."), "metrics": metrics or []}


def is_ours(file: Path) -> bool:
    """Whether the checks of Core had the board: it was the right one and idle when they opened it."""
    return file.exists() and json.loads(file.read_text())["ours"]


def app_had_it(file: Path) -> bool:
    """Whether the app was connected: that row passed, or one of the name, which a run that puts the name back has alone."""
    return any(r["status"] == "pass" and name.startswith(("CONN-USB/works", "DEV-NAME/")) for name, r in read_app(file, 0, "").items())


def read_core(file: Path, code: int | None, output: str) -> tuple[dict, list[str]]:
    """The results, and the checks that did not run because one before them took the program with it."""
    rows = json.loads(file.read_text())["rows"] if file.exists() else []
    results = {}
    left = [row["name"] for row in rows if row["status"] == "waiting"]
    for row in rows:
        if row["status"] == "waiting":
            continue
        if row["status"] == "running":
            why = "it did not end in time" if code is None else f"the program ended in the middle of it, with code {code}"
            row = {**row, "status": "fail", "message": why}
        results[row["name"]] = result(row["status"], row["message"], row["metrics"])
    if not rows:
        results["the program"] = result("fail", (output.strip().splitlines() or ["no output"])[-1][:300])
    return results, left


def read_app(file: Path, code: int | None, output: str) -> dict:
    results: dict = {}
    for line in file.read_text().splitlines() if file.exists() else []:
        try:
            row = json.loads(line)
        except ValueError:
            continue  # it was killed while it wrote
        # A finding is a measurement to look at, and does not fail the app's own run either.
        status = {"pass": "pass", "finding": "pass", "fail": "fail"}.get(row["status"], "skip")
        name = f"{row['row']}/{row['check']}"
        if results.get(name, {}).get("status") != "fail":
            time_taken = [{"name": "time", "value": row["seconds"] * 1000, "unit": "ms", "slack": 1000,
                           "higher_is_better": False}] if "seconds" in row else []
            results[name] = result(status, row["evidence"][:300], time_taken)
    if code is None or code not in (0, 1) or code == 1 and all(r["status"] != "fail" for r in results.values()):
        last = (output.strip().splitlines() or ["no output"])[-1][:300]
        results["the program"] = result("fail", "it did not end in time" if code is None else f"it ended with code {code}: {last}")
    else:
        results["the program"] = result("pass", "")
    return results


def post(config: dict, text: str) -> None:
    """To Slack, when the configuration names a file with the address of a webhook."""
    if "slack_webhook_file" not in config:
        return
    url = Path(config["slack_webhook_file"]).expanduser().read_text().strip()
    body = json.dumps({"text": text.replace("**", "*")}).encode()
    try:
        urllib.request.urlopen(urllib.request.Request(url, body, {"Content-Type": "application/json"}), timeout=30).close()
    except (OSError, ValueError) as e:
        print(f"the result was not posted: {type(e).__name__}")  # without the address, which is a secret


@contextlib.contextmanager
def undisturbed():
    """A stop from outside waits until the end of this block."""
    before = signal.pthread_sigmask(signal.SIG_BLOCK, {signal.SIGTERM, signal.SIGINT})
    try:
        yield
    finally:
        signal.pthread_sigmask(signal.SIG_SETMASK, before)


@contextlib.contextmanager
def bench_locks(config: dict):
    """Takes the locks of the other programs of this bench, or raises Busy if one of them is taken."""
    undo = []
    try:
        for name in config.get("lock_folders", []):
            folder = Path(name).expanduser()
            with undisturbed():
                try:
                    folder.mkdir()
                except FileExistsError:
                    raise Busy(f"another program uses the bench: {folder} is there") from None
                undo.append(folder.rmdir)
        for lock in config.get("lock_commands", []):
            take, release = ([os.path.expanduser(part) for part in lock[key]] for key in ("take", "release"))
            with undisturbed():
                try:
                    taken = subprocess.run(take, stdin=subprocess.DEVNULL, capture_output=True, timeout=60, check=False).returncode == 0
                except (OSError, subprocess.TimeoutExpired) as e:
                    raise Stopped(f"a lock of the bench can't be taken: {type(e).__name__}") from None
                if not taken:
                    raise Busy("another program holds the lock of the bench")
                undo.append(functools.partial(subprocess.run, release, stdin=subprocess.DEVNULL, timeout=60, check=False))
        yield
    finally:
        with undisturbed():
            for step in reversed(undo):
                try:
                    step()
                except (OSError, subprocess.TimeoutExpired) as e:
                    print(f"a lock of the bench was not released: {type(e).__name__}")


def look(config: dict) -> int:
    all_free = True
    if sys.platform == "darwin":
        check_guard()
        print("macOS keeps the test programs away from all other ports")
    for settings in config["boards"]:
        try:
            board = Board(settings, config.get("never_places", []))
            board.check_free()
            print(f"{board.name}: free" + (f", WiFi {'on' if board.wifi_address() else 'off'}" if settings.get("wifi") else ""))
        except LinkError as e:
            all_free = False
            print(f"{settings['name']}: {e}")
    return 0 if all_free else 1


def main(arguments: list[str]) -> int:
    if len(arguments) not in (1, 2) or arguments[1:] not in ([], ["--check"]):
        print(__doc__)
        return 2
    config = json.loads(Path(arguments[0]).expanduser().read_text())
    work = Path(config["work"]).expanduser()
    work.mkdir(parents=True, exist_ok=True)
    with open(work / "lock", "w", encoding="utf-8") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            print("another nightly run is not done yet")
            return 2
        if len(arguments) == 2:
            return look(config)
        if (work / "hold").exists():
            print("the file 'hold' is there: no run tonight")
            return 2

        # A stop from outside has to leave the boards idle too, and only once: a second signal must not cut that short.
        def stop(*_):
            signal.signal(signal.SIGTERM, signal.SIG_IGN)
            signal.signal(signal.SIGINT, signal.SIG_IGN)
            raise Cancelled("it was stopped from outside")
        signal.signal(signal.SIGTERM, stop)
        signal.signal(signal.SIGINT, stop)

        night = Night(config)
        if sys.platform == "darwin":  # no sleep while this program runs
            subprocess.Popen(["/usr/bin/caffeinate", "-is", "-w", str(os.getpid())], start_new_session=True)
        try:
            with bench_locks(config):
                night.go()
        except Busy as e:
            night.record["busy"] = str(e)
        except Stopped as e:
            night.note(f"Nothing was tested: {e}")
            night.record["checks"][compare.ABOUT_THE_NIGHT[0]] = result("fail", str(e))
        except Exception as e:  # noqa: BLE001 - a night with a fault in this script still has a result
            night.note(f"The nightly script has a fault: {type(e).__name__}: {e}")
            night.record["checks"][compare.ABOUT_THE_NIGHT[1]] = result("fail", f"{type(e).__name__}: {e}")
        text = night.save()
        night.clean_up()
        print(text)
        post(config, text)
        return 1 if any(c["status"] == "fail" for c in night.record["checks"].values()) else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
