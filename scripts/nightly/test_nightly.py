#!/usr/bin/env python3
"""Tests the nightly run without a board: python3 scripts/nightly/test_nightly.py

The tests of whole nights build Daqifi.Core.BoardChecks and use its simulated board.
"""
from __future__ import annotations

import contextlib
import json
import os
import pty
import re
import shutil
import signal
import socketserver
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))

import compare  # noqa: E402
import nightly  # noqa: E402
from board_link import STATE, Board, Link, LinkError, ports_by_place  # noqa: E402

Board.PATIENCE_SECONDS = 1
ROOT = Path(__file__).resolve().parents[2]


def check(status: str = "pass", value: float | None = None, commit: str = "a", higher: bool = False) -> dict:
    metrics = [] if value is None else [{"name": "time", "value": value, "unit": "ms", "slack": 20, "higher_is_better": higher}]
    return {"status": status, "message": "text", "metrics": metrics, "commit": commit}


def night(date: str, **checks: dict) -> dict:
    return {"date": date, "commits": {"core": "a" * 40}, "checks": checks, "notes": [], "boards": {"board 1": "idle"}}


class Compare(unittest.TestCase):
    def test_slower_needs_a_quarter_more_and_more_than_the_noise(self):
        nights = [night("1", c=check(value=v)) for v in (100, 102, 500, 98)]  # one odd night does not count
        self.assertEqual(compare.earlier_value(nights, "c", "time"), 101)
        for value, worse in ((125, False), (130, True), (90, False)):
            self.assertEqual(bool(compare.worse_metrics(check(value=value), nights, "c")), worse, value)
        small = [night("1", c=check(value=10))]
        self.assertFalse(compare.worse_metrics(check(value=29), small, "c"))

    def test_a_rate_is_worse_when_it_is_lower(self):
        nights = [night("1", c=check(value=900, higher=True))]
        self.assertTrue(compare.worse_metrics(check(value=600, higher=True), nights, "c"))
        self.assertFalse(compare.worse_metrics(check(value=2000, higher=True), nights, "c"))

    def test_a_failed_night_says_nothing_about_the_usual_time(self):
        nights = [night("2", c=check("fail", 9000)), night("1", c=check(value=100))]
        self.assertEqual(compare.earlier_value(nights, "c", "time"), 100)

    def test_summary_sorts_what_is_new(self):
        nights = [
            night("Jan 3", old=check("fail"), fixed=check("fail"), new=check(), slow=check(value=100), gone=check()),
            night("Jan 2", old=check("fail"), fixed=check(), new=check(), slow=check(value=100), gone=check()),
            night("Jan 1", old=check(), fixed=check(), new=check(), slow=check(value=100), gone=check()),
        ]
        text = compare.summary(night("Jan 4", old=check("fail"), fixed=check(), new=check("fail"), slow=check(value=300)), nights)
        self.assertIn("1 new failure, 1 still failing, 1 slower, 2 passed", text)
        self.assertIn("New failures:\n- new: text.\n", text)
        self.assertIn("- old: text. Since Jan 2.\n", text)
        self.assertIn("Works again:\n- fixed\n", text)
        self.assertIn("- slow, time: 300 ms, usually 100.\n", text)
        self.assertIn("not tonight:\n- gone\n", text)

    def test_many_checks_that_did_not_run_are_one_line(self):
        before = {f"board 3 / USB / c{i}": check() for i in range(9)} | {"board 1 / USB / x": check()}
        text = compare.summary(night("2", y=check()), [night("1", **before)])
        self.assertIn("not tonight:\n- board 3 / USB: 9 checks\n- board 1 / USB / x\n", text)

    def test_the_first_night_has_nothing_to_compare_with(self):
        self.assertIn("1 passed", compare.summary(night("Jan 1", c=check(value=5)), []))


class Results(unittest.TestCase):
    def setUp(self):
        self.folder = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.folder)

    def test_a_check_that_hangs_is_named(self):
        file = self.folder / "core.json"
        row = '{"name": "%s", "status": "%s", "message": "", "metrics": []}'
        file.write_text('{"rows": [' + row % ("restart", "running") + ", " + row % ("sd-card", "waiting") + "]}")
        results, left = nightly.read_core(file, None, "")
        self.assertIn("did not end in time", results["restart"]["message"])
        self.assertEqual((list(results), left), (["restart"], ["sd-card"]))

    def test_no_result_at_all_is_a_failure(self):
        self.assertEqual(nightly.read_core(self.folder / "none", 134, "it crashed")[0]["the program"]["status"], "fail")
        self.assertEqual(nightly.read_app(self.folder / "none", 134, "it crashed")["the program"]["status"], "fail")

    def test_the_lines_of_the_app(self):
        file = self.folder / "results.jsonl"
        rows = [("CH-DIO", "works", "pass"), ("CH-DIO", "works", "fail"), ("SD-LIST", "works", "not-run"), ("STREAM-AI", "unexpected", "finding")]
        lines = [json.dumps({"row": r, "check": c, "status": s, "evidence": "e"}) for r, c, s in rows]
        file.write_text("\n".join(lines) + '\n{"row": "CONN')
        results = nightly.read_app(file, 1, "")
        self.assertEqual({k: v["status"] for k, v in results.items()},
                         {"CH-DIO/works": "fail", "SD-LIST/works": "skip", "STREAM-AI/unexpected": "pass", "the program": "pass"})

    def test_the_app_had_the_board_only_if_it_connected(self):
        file = self.folder / "results.jsonl"
        self.assertFalse(nightly.app_had_it(file))
        for row, status, had in (("CONN-USB", "fail", False), ("CONN-USB", "pass", True), ("DEV-NAME", "pass", True)):
            file.write_text(json.dumps({"row": row, "check": "works", "status": status, "evidence": ""}))
            self.assertEqual(nightly.app_had_it(file), had)

    def test_a_branch_or_a_commit_can_be_chosen(self):
        origin = self.folder / "origin"
        git = ["git", "-C", str(origin), "-c", "user.name=t", "-c", "user.email=t@example.com"]
        subprocess.run(["git", "init", "--quiet", "--initial-branch=main", origin], check=True)
        commits = []
        for text in ("first", "second"):
            subprocess.run([*git, "commit", "--quiet", "--allow-empty", "-m", text], check=True)
            commits.append(subprocess.run([*git, "rev-parse", "HEAD"], check=True, capture_output=True, text=True).stdout.strip())
        made = nightly.Night({"work": str(self.folder / "work"), "boards": [], "app_branch": commits[0]})
        self.assertEqual(made.fetch("core", str(origin))[1], commits[1])
        self.assertEqual(made.fetch("app", str(origin))[1], commits[0])

    def test_what_is_private_does_not_leave_the_computer(self):
        made = nightly.Night({"work": str(self.folder), "boards": [{"name": "b", "port": "/dev/cu.usbmodem42", "serial": "00AB12CD34EF5678"}]})
        text = made.hide(f"serial ab12cd34ef5678 or {0xAB12CD34EF5678} at 192.168.1.20, /dev/cu.usbmodem42 and {Path.home()}/x")
        self.assertEqual(text, "serial <serial> or <serial> at <address>, <port> and ~/x")

    def test_a_program_that_hangs_is_killed_with_its_children(self):
        made = nightly.Night({"work": str(self.folder), "boards": []})
        code, output = made.run(["sh", "-c", "sleep 987 & echo $!; wait"], 0.02)
        self.assertIsNone(code)
        child = int(output.splitlines()[-1])
        time.sleep(0.2)
        state = subprocess.run(["ps", "-o", "stat=", "-p", str(child)], capture_output=True, text=True, check=False).stdout.strip()
        self.assertIn(state[:1], ("", "Z"))


class SerialPort(unittest.TestCase):
    """A real terminal device in place of the USB port, with a board at its other end."""

    def open(self, answer: bytes) -> tuple[str, list[bytes]]:
        ours, theirs = pty.openpty()
        got: list[bytes] = []

        def board() -> None:
            try:
                while True:
                    line = os.read(ours, 1000)
                    got.append(line)
                    if b"*IDN?" in line:
                        os.write(ours, answer)
            except OSError:
                pass
        path = os.ttyname(theirs)
        os.close(theirs)
        keep = os.open(path, os.O_RDWR | os.O_NOCTTY)  # or the first close ends the terminal
        threading.Thread(target=board, daemon=True).start()
        self.addCleanup(os.close, keep)
        return path, got

    def board(self, path: str) -> Board:
        # On a Mac only a place is accepted, and a terminal has none.
        board = Board({"name": "board 1", "port": "sim:", "serial": "3039"}, [])
        board.settings["port"] = path
        return board

    def setUp(self):
        # The test itself holds the other end, which lsof would take for another program.
        empty = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, empty)
        path = os.environ["PATH"]
        os.environ["PATH"] = empty
        self.addCleanup(os.environ.__setitem__, "PATH", path)

    def test_finds_the_answer_between_the_frames_of_a_stream(self):
        path, _ = self.open(b"\x08\x00\xffDAQi\x0a\r\nDAQiFi,Nq1,0000000000003039,3.10.0;1;0\r\n\x01\x02")
        with Link(path) as link:
            self.assertEqual(self.board(path).state(link), (True, False))

    def test_another_board_gets_questions_only(self):
        path, got = self.open(b"DAQiFi,Nq1,0000000000003040,3.10.0;0;0\r\n")
        for use in (self.board(path).check_free, self.board(path).leave_idle):
            with self.assertRaisesRegex(LinkError, "another board"):
                use()
        self.assertTrue(got)
        self.assertTrue(all(b"*IDN?" in line for line in got), got)

    def test_a_port_that_is_not_there(self):
        with self.assertRaisesRegex(LinkError, "not there"):
            self.board("/dev/none").check_free()


class Places(unittest.TestCase):
    def test_a_port_belongs_to_the_nearest_device_above_it(self):
        def device(location: int, *children: dict) -> dict:
            return {"locationID": location, "IORegistryEntryChildren": list(children)}

        def port(name: str) -> dict:
            return {"IORegistryEntryChildren": [{"IOCalloutDevice": name}]}
        tree = [device(0x00130000, device(0x00132000, port("/dev/cu.usbmodem13201")), device(0x00133000, port("/dev/cu.usbmodem13301"))),
                device(0x02100000, port("/dev/cu.other"))]
        self.assertEqual(ports_by_place(tree), {
            "0-1.3.2": "/dev/cu.usbmodem13201", "0-1.3.3": "/dev/cu.usbmodem13301", "2-1": "/dev/cu.other"})

    def test_a_configuration_that_could_do_harm_is_refused(self):
        good = {"name": "board 1", "place": "0-1.3.3", "serial": "3039", "never_drive": [3], "digital_wire": "4:3"}
        Board(good, ["0-1.3.2"])
        for change, why in (({"place": "0-1.3.2"}, "never used"), ({"digital_wire": "3:4"}, "never_drive"),
                            ({"digital_wire": "4:4"}, "driven too"),
                            ({"analog_wire": "3:0", "never_drive": []}, "driven too"),
                            ({"digital_wire": "03:4"}, "never_drive"), ({"analog_wire": "03:0"}, "never_drive"),
                            ({"digital_wire": "+3:4"}, "two numbers"), ({"analog_wire": " 3:0"}, "two numbers"),
                            ({"digital_wire": "4:16"}, "two numbers"), ({"digital_wire": "4"}, "two numbers"),
                            ({"never_drive": ["3"]}, "list of numbers"), ({"never_drive": 3}, "list of numbers"),
                            ({"app": True}, "chooses the line"), ({"port": "/dev/x"}, "not both")):
            with self.assertRaisesRegex(LinkError, why):
                Board({**good, **change}, ["0-1.3.2"])

    def test_the_lock_of_another_program_stops_the_night(self):
        folder = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, folder)
        config = {"lock_folders": [str(folder / "a"), str(folder / "b")]}
        with nightly.bench_locks(config):
            self.assertTrue((folder / "b").exists())
        self.assertEqual(list(folder.iterdir()), [])
        (folder / "b").mkdir()
        with self.assertRaisesRegex(nightly.Busy, "another program"), nightly.bench_locks(config):
            self.fail("it ran")
        self.assertEqual([f.name for f in folder.iterdir()], ["b"])  # and only its own lock is gone

    def test_a_lock_that_is_a_program_is_released_and_respected(self):
        folder = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, folder)
        held = folder / "held"
        config = {"lock_folders": [str(folder / "a")], "lock_commands": [{"take": ["mkdir", str(held)], "release": ["rmdir", str(held)]}]}
        with nightly.bench_locks(config):
            self.assertTrue(held.exists())
        self.assertEqual(list(folder.iterdir()), [])
        held.mkdir()
        with self.assertRaisesRegex(nightly.Busy, "holds the lock"), nightly.bench_locks(config):
            self.fail("it ran")
        self.assertEqual(list(folder.iterdir()), [held])


class WholeNight(unittest.TestCase):
    """The real checks against the simulated board."""

    program: Path

    @classmethod
    def setUpClass(cls):
        cls.folder = Path(tempfile.mkdtemp())
        cls.addClassCleanup(shutil.rmtree, cls.folder)
        if "DAQIFI_BOARD_CHECKS" in os.environ:  # a build that is there already
            cls.program = Path(os.environ["DAQIFI_BOARD_CHECKS"])
            return
        cls.program = cls.folder / "program"
        subprocess.run(["dotnet", "publish", ROOT / "src/Daqifi.Core.BoardChecks", "-c", "Release", "-o", cls.program],
                       check=True, stdout=subprocess.DEVNULL)

    def start_board(self, fault: str | None = None, port: int = 0) -> int:
        process = subprocess.Popen(
            ["dotnet", self.program / "Daqifi.Core.BoardChecks.dll", "simulate", str(port), *(["--fault", fault] if fault else [])],
            stdout=subprocess.PIPE, text=True)
        self.addCleanup(process.stdout.close)
        self.addCleanup(process.wait)
        self.addCleanup(process.kill)
        self.process = process
        return int(process.stdout.readline().rsplit(":", 1)[1])

    def config(self, port: int, rows: list[str], **more) -> dict:
        work = Path(tempfile.mkdtemp(dir=self.folder))
        return {"work": str(work), "boards": [{"name": "board 1", "port": f"sim:127.0.0.1:{port}", "serial": "3039", "rows": rows, **more}]}

    def run_night(self, config: dict, commit: str = "a") -> tuple[dict, str]:
        made = nightly.Night(config)
        build = made.work / "builds" / f"core-{commit}"
        if not build.exists():
            build.symlink_to(self.program)

        def prepare() -> dict:
            made.record["commits"]["core"] = commit
            return {"core": (build, commit)}
        made.prepare = prepare
        made.go()
        text = made.save()
        time.sleep(1)  # the name of a night has its second
        return made.record, text

    def test_two_good_nights_over_both_links(self):
        port = self.start_board()
        config = self.config(port, ["connect", "digital-wire"], digital_wire="3:4", wifi=True, wifi_address=f"127.0.0.1:{port}")
        for _ in range(2):
            record, text = self.run_night(config)
            self.assertEqual({c["status"] for c in record["checks"].values()}, {"pass"}, text)
            self.assertEqual(len(record["checks"]), 4)
            self.assertEqual(record["boards"], {"board 1": "idle"})
        self.assertIn("core a, no change", text)

    def test_a_board_that_hangs_is_restarted_and_works_again(self):
        config = self.config(self.start_board("deaf"), ["stream-16-inputs"], may_restart=True)
        record, text = self.run_night(config)
        self.assertEqual(record["checks"]["board 1 / USB / stream-16-inputs"]["status"], "fail")
        self.assertEqual(record["boards"], {"board 1": "idle"}, text)
        self.assertIn("was restarted", text)
        Board(config["boards"][0], []).check_free()

    def test_a_board_that_may_not_be_restarted_is_reported(self):
        config = self.config(self.start_board("deaf"), ["stream-16-inputs"])
        record, text = self.run_night(config)
        self.assertIn("NEEDS A LOOK: it does not answer", record["boards"]["board 1"])
        self.assertIn("board 1 / left working", text)
        self.assertTrue((Path(config["work"]) / "state" / "in-use-board-1").exists())

    def test_the_checks_after_one_that_hangs_still_run(self):
        # The result of the first run is changed to that of a program that hung in its first check.
        config = self.config(self.start_board(), ["left-streaming", "connect"])
        made = nightly.Night(config)
        run = made.run

        def run_and_hang(command: list, minutes: float, **more) -> tuple[int | None, str]:
            code, output = run(command, minutes, **more)
            file = Path(command[command.index("--out") + 1])
            report = json.loads(file.read_text())
            rows = report["rows"]
            if len(rows) == 2:
                rows[0]["status"], rows[1]["status"] = "running", "waiting"
                file.write_text(json.dumps(report))
                return None, output
            return code, output
        made.run = run_and_hang
        board = Board(config["boards"][0], [])
        results = made.core_checks(board, None)(self.program, None)
        self.assertEqual([(c, r["status"]) for c, r in results.items()], [("connect", "fail"), ("left-streaming", "pass")])

    def test_a_fault_of_the_board_is_not_blamed_on_the_code(self):
        port = self.start_board()
        config = self.config(port, ["digital-wire"], digital_wire="3:4")
        self.run_night(config, "old")
        self.process.kill()
        self.process.wait()
        self.start_board("cut-wire", port)
        record, _ = self.run_night(config, "new")
        found = record["checks"]["board 1 / USB / digital-wire"]
        self.assertEqual(found["status"], "fail")
        self.assertIn("old, which was fine", found["cause"])
        self.assertIn("look at the board", found["cause"])

    def test_a_board_in_use_is_left_alone(self):
        config = self.config(self.start_board(), ["connect"])
        with Link(config["boards"][0]["port"]) as link:
            link.send("SYSTem:StartStreamData 10")
        file = Path(config["work"]) / "config.json"
        file.write_text(json.dumps(config))
        self.assertEqual(nightly.main([str(file)]), 0)  # no failure, and it ends before it gets or builds anything
        text = (Path(config["work"]) / "latest.md").read_text()
        self.assertIn("nothing was tested, because the boards are in use", text)
        self.assertIn("streams or records for another program", text)
        self.assertFalse((Path(config["work"]) / "src").exists())
        with self.assertRaisesRegex(LinkError, "streams or records"):  # and the stream goes on
            Board(config["boards"][0], []).check_free()

    def test_a_stop_during_a_build_starts_nothing_else(self):
        port = self.start_board()
        for number in (signal.SIGTERM, signal.SIGINT):
            self.addCleanup(signal.signal, number, signal.getsignal(number))
        for moment in ("the build of core", "the build of app", "the package of core"):
            config = self.config(port, ["connect"], app=True)
            work = Path(config["work"])
            config["lock_folders"] = [str(work / "lock-folder")]
            config["lock_commands"] = [{"take": ["mkdir", str(work / "lock-command")], "release": ["rmdir", str(work / "lock-command")]}]
            file = work / "config.json"
            file.write_text(json.dumps(config))

            def must(_, command, minutes, what, cwd=None, moment=moment, work=work):
                self.assertTrue((work / "lock-folder").exists() and (work / "lock-command").exists())
                if "-o" in command:
                    Path(command[command.index("-o") + 1]).mkdir(parents=True)
                if what == moment:
                    os.kill(os.getpid(), signal.SIGTERM)
                return ""
            with (mock.patch.object(nightly.Night, "must", must),
                  mock.patch.object(nightly.Night, "fetch", lambda *_: (Path(work), "a" * 40)),
                  mock.patch.object(nightly.Night, "test_board") as test_board):
                self.assertEqual(nightly.main([str(file)]), 1)
            test_board.assert_not_called()
            self.assertIn("it was stopped from outside", (work / "latest.md").read_text())
            self.assertFalse((work / "lock-folder").exists() or (work / "lock-command").exists())

    def test_a_recording_that_started_after_a_broken_night_goes_on(self):
        config = self.config(self.start_board(), ["connect"])
        with Link(config["boards"][0]["port"]) as link:
            link.send("SYSTem:StartStreamData 10")
        mark = Path(config["work"]) / "state" / "in-use-board-1"
        mark.parent.mkdir()
        mark.touch()
        record, text = self.run_night(config)
        self.assertIn("NEEDS A LOOK: it streams or records for another program", record["boards"]["board 1"])
        self.assertIn("board 1 / left working", text)
        self.assertTrue(mark.exists())
        with Link(config["boards"][0]["port"]) as link:
            self.assertTrue(Board(config["boards"][0], []).state(link)[0])
            link.send("SYSTem:StopStreamData")  # a person had a look
        record, _ = self.run_night(config)
        self.assertEqual(record["checks"]["board 1 / USB / connect"]["status"], "pass")
        self.assertFalse(mark.exists())

    def checks(self, target: str, *more: str) -> tuple[subprocess.Popen, Path]:
        out = Path(tempfile.mkdtemp(dir=self.folder)) / "out.json"
        process = subprocess.Popen(["dotnet", self.program / "Daqifi.Core.BoardChecks.dll", "run", target, "--serial", "3039", "--out", out, *more],
                                   stdout=subprocess.DEVNULL)
        self.addCleanup(process.wait)
        self.addCleanup(process.kill)
        return process, out

    def test_a_board_that_is_not_ours_gets_questions_only(self):
        for state, why in (("0000000000003040,3.10.0;0;0", "another board"), ("0000000000003039,3.10.0;1;0", "another program"),
                           ("0000000000003039,3.10.0;0;1", "another program"), ("", "does not say")):
            with self.other_board(lambda _, state=state: state) as (server, got):
                for link in ("tcp", "sim"):
                    process, out = self.checks(f"{link}:127.0.0.1:{server.server_address[1]}", "--rows", "connect,left-streaming")
                    self.assertEqual(process.wait(60), nightly.NOT_OUR_BOARD)
                    report = json.loads(out.read_text())
                    self.assertIn(why, report["rows"][0]["message"])
                    self.assertEqual((report["ours"], report["rows"][1]["status"]), (False, "waiting"))
            self.assertEqual(set(got), {STATE.encode()})

    def test_a_recording_that_starts_during_the_night_goes_on(self):
        for before in (2, 3):  # the night looks twice before the tests, and the tests look at each connection
            with self.other_board(lambda count, before=before: f"0000000000003039,3.10.0;{int(count > before)};0") as (server, got):
                config = self.config(server.server_address[1], ["left-streaming"] if before == 2 else ["connect"], digital_wire="3:4")
                record, text = self.run_night(config)
            self.assertIn("NEEDS A LOOK", record["boards"]["board 1"], text)
            self.assertTrue((Path(config["work"]) / "state" / "in-use-board-1").exists())
            if before == 2:
                self.assertEqual(set(got), {STATE.encode()})

    @contextlib.contextmanager
    def other_board(self, state):
        """A board that only says who it is. `state` gets the number of the question."""
        got: list[bytes] = []

        class Other(socketserver.StreamRequestHandler):
            def handle(self):
                for line in self.rfile:
                    if line.strip():
                        got.append(line.strip())
                    if b"*IDN?" in line and (answer := state(got.count(STATE.encode()))):
                        self.wfile.write(f"DAQiFi,Nq1,{answer}\r\n".encode())
        with socketserver.ThreadingTCPServer(("127.0.0.1", 0), Other) as server:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            try:
                yield server, got
            finally:
                server.shutdown()

    def test_the_lines_are_released_after_a_program_that_was_killed(self):
        config = self.config(self.start_board(), [], analog_wire="0:0", digital_wire="3:4")["boards"][0]
        board = Board(config, [])

        def outputs() -> int:
            with Link(config["port"]) as link:
                return int(link.ask("DIO:PORT:DIRection?", re.compile(rb"(?:^|\n)(\d+)\r\n")).group(1))
        for wire, line in (("analog", 0), ("digital", 3)):
            for seconds in (1.5, 2, 2.5, 3, 4):  # until it is stopped while it drives the line
                process, _ = self.checks(config["port"], f"--{wire}-wire", f"{line}:{line + line // 3}", "--rows", f"{wire}-wire")
                time.sleep(seconds)
                process.kill()
                process.wait()
                if outputs():
                    break
            self.assertEqual(outputs(), 1 << line)
            board.leave_idle()
            self.assertEqual(outputs(), 0)

    def test_the_card_keeps_what_was_on_it(self):
        port = self.start_board()
        process, out = self.checks(f"sim:127.0.0.1:{port}", "--sd", "--rows", "sd-card")
        self.assertEqual(process.wait(90), 0, out.read_text())
        with Link(f"sim:127.0.0.1:{port}") as link:
            files = link.ask("SYSTem:STORage:SD:LIST?", re.compile(rb"((?:Daqifi/.*\r\n)*)__END_OF_LIST__")).group(1)
            self.assertEqual(files, b"Daqifi/nightly.bin 23\r\n")
            self.assertTrue(link.ask('SYSTem:STORage:SD:GET "nightly.bin"', re.compile(b"a recording of somebody__END_OF_FILE__")))


if __name__ == "__main__":
    unittest.main()
