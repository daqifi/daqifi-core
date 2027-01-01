"""Talks to a board in plain text, without Core.

The nightly run uses it before and after each test: to see that the right board is there and that nobody uses it, and
to leave it idle. It must not depend on the code under test, so there is no Core here.
"""
from __future__ import annotations

import errno
import os
import plistlib
import re
import select
import socket
import subprocess
import sys
import tempfile
import time

# One question, as Core asks it at a connect: who are you, do you stream, and does the SD card log?
STATE = "*IDN?;:SYST:StreamData?;:SYST:STOR:SD:ENA?"
STATE_ANSWER = re.compile(rb"DAQiFi,[^,;\r\n]*,([0-9A-Fa-f]+),[^;\r\n]*;\s*(\d)\s*;\s*(\d)")


class LinkError(Exception):
    """The board can't be used. The message is for a person."""


class InUse(LinkError):
    """Another program uses the board. Nothing is wrong."""


class Link:
    """A serial port (a path), or a simulated board (sim:127.0.0.1:port)."""

    def __init__(self, target: str):
        self._socket = None
        if target.startswith("sim:"):
            host, port = target[4:].rsplit(":", 1)
            try:
                self._socket = socket.create_connection((host, int(port)), timeout=5)
            except OSError as e:
                raise LinkError(f"cannot connect: {e.strerror or e}") from e
            self._fd = self._socket.fileno()
        else:
            self._fd = _open_port(target)

    def __enter__(self) -> Link:
        return self

    def __exit__(self, *_) -> None:
        if self._socket is not None:
            self._socket.close()
        else:
            import fcntl
            import termios

            try:
                fcntl.ioctl(self._fd, termios.TIOCNXCL)  # the test program opens the port next
            except OSError:
                pass  # The board is gone, and its port with it.
            os.close(self._fd)

    def send(self, command: str) -> None:
        try:
            os.write(self._fd, command.encode("ascii") + b"\r\n")
        except OSError as e:
            raise LinkError(f"the connection broke: {e.strerror}") from e
        time.sleep(0.1)

    def ask(self, question: str, answer: re.Pattern, seconds: float = 2) -> re.Match | None:
        """Sends the question and looks for the answer in all that comes, also between the frames of a stream."""
        self._read(0.05)
        self.send(question)
        got = b""
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            got = got[-4096:] + self._read(0.1)
            found = answer.search(got)
            if found:
                return found
        return None

    def _read(self, seconds: float) -> bytes:
        try:
            if not select.select([self._fd], [], [], seconds)[0]:
                return b""
            return os.read(self._fd, 65536)
        except OSError as e:
            raise LinkError(f"the connection broke: {e.strerror}") from e


def _open_port(path: str) -> int:
    import fcntl
    import termios

    if not os.path.exists(path):
        raise LinkError("its USB port is not there")
    try:
        # Not every program locks the port that it opens, so a port that opens can still be in use.
        if subprocess.run(["lsof", "-t", path], capture_output=True, text=True, check=False).stdout.split():
            raise InUse("another program uses it")
    except FileNotFoundError:
        pass  # A Mac has lsof, a small Linux can be without.
    try:
        fd = os.open(path, os.O_RDWR | os.O_NOCTTY | os.O_NONBLOCK)
    except OSError as e:
        if e.errno == errno.EBUSY:
            raise InUse("another program uses it") from e
        raise LinkError(f"its USB port does not open: {e.strerror}") from e
    try:
        fcntl.ioctl(fd, termios.TIOCEXCL)
        mode = termios.tcgetattr(fd)
        mode[0] = mode[1] = mode[3] = 0  # as it comes, with no echo
        mode[2] = termios.CS8 | termios.CREAD | termios.CLOCAL
        mode[4] = mode[5] = termios.B115200
        termios.tcsetattr(fd, termios.TCSANOW, mode)
        os.set_blocking(fd, True)
    except (OSError, termios.error) as e:
        os.close(fd)
        raise LinkError(f"its USB port does not open: {e}") from e
    return fd


def ports_by_place(tree: list) -> dict[str, str]:
    """The serial ports of `ioreg -a`, each by its place on the USB hubs: 0-1.3.2 is port 2 of a hub at port 3 of ..."""
    found: dict[str, str] = {}

    def walk(nodes: list, location: int | None) -> None:
        for node in nodes:
            here = node.get("locationID", location)
            if "IOCalloutDevice" in node and here is not None:
                steps = []
                rest = here
                while rest & 0xF00000:
                    steps.append(str(rest >> 20 & 0xF))
                    rest = rest << 4 & 0xFFFFFF
                found[f"{here >> 24}-{'.'.join(steps)}"] = node["IOCalloutDevice"]
            walk(node.get("IORegistryEntryChildren", []), here)
    walk(tree, None)
    return found


def port_at(place: str) -> str:
    """The boards say no serial number before their port is open, and they all look the same. The place opens nothing."""
    answer = subprocess.run(["ioreg", "-a", "-l", "-r", "-c", "IOUSBHostDevice"], capture_output=True, check=False)
    try:
        ports = ports_by_place(plistlib.loads(answer.stdout))
    except (ValueError, TypeError, AttributeError) as e:
        raise LinkError("the places on the USB hub can't be read") from e
    if place not in ports:
        raise LinkError("there is no board at its place on the USB hub")
    return ports[place]


def guard(hidden: str, allowed: list[str]) -> list[str]:
    """In front of a program on a Mac: macOS then refuses it each file that matches `hidden`, but for the allowed ones."""
    names = " ".join(f'(literal "{a}")' for a in allowed)
    rules = f'(version 1)(allow default)(deny file-read-data file-write* (regex #"{hidden}"))(allow file-read-data file-write* {names})'
    return ["/usr/bin/sandbox-exec", "-p", rules]


def check_guard() -> None:
    """Sees with two ordinary files that macOS still does what `guard` asks for. Raises if it does not."""
    with tempfile.TemporaryDirectory() as folder:
        real = os.path.realpath(folder)
        for name in ("port.1", "port.2"):
            with open(os.path.join(real, name), "w", encoding="ascii") as file:
                file.write(name)
        for name, readable in (("port.1", True), ("port.2", False)):
            shown = subprocess.run([*guard(f"^{re.escape(real)}/port", [f"{real}/port.1"]), "/bin/cat", f"{real}/{name}"],
                                   capture_output=True, check=False).stdout
            if (shown == name.encode()) != readable:
                raise LinkError("macOS does not keep a program away from the other ports")


def lines_of(name: str, settings: dict, wire: str) -> tuple[int, int] | None:
    """The two ends of a wire as numbers: other programs read "03:4" as 3, so nothing may compare the text."""
    if not settings.get(wire):
        return None
    found = re.fullmatch(r"([0-9]{1,2}):([0-9]{1,2})", str(settings[wire]))
    if not found or max(ends := (int(found.group(1)), int(found.group(2)))) > 15:
        raise LinkError(f"{name}: {wire} has to be two numbers from 0 to 15, for example 4:3")
    return ends


class Board:
    """One board of the configuration. Nothing else is ever opened, so no other board can be disturbed."""

    # A board can need some seconds after a start that went wrong.
    PATIENCE_SECONDS = 30

    def __init__(self, settings: dict, never_places: list[str]):
        self.name: str = settings["name"]
        self.serial = int(settings["serial"], 16)
        self.settings = settings
        if ("place" in settings) == ("port" in settings):
            raise LinkError(f"{self.name} needs a place or a port in the configuration, and not both")
        if settings.get("place") in never_places:
            raise LinkError(f"{self.name} is at a place that is never used")
        if sys.platform == "darwin" and not settings.get("port", "sim:").startswith("sim:"):
            raise LinkError(f"{self.name} needs its place on the USB hub: a port can belong to another board after a cable was moved")
        fixed = settings.get("never_drive", [])
        if not isinstance(fixed, list) or any(type(line) is not int or not 0 <= line <= 15 for line in fixed):
            raise LinkError(f"{self.name}: never_drive has to be a list of numbers from 0 to 15, for example [3]")
        wires = {wire: lines_of(self.name, settings, wire) for wire in ("analog_wire", "digital_wire")}
        self.wires = {wire: ends for wire, ends in wires.items() if ends}
        for wire, ends in self.wires.items():
            if ends[0] in fixed:
                raise LinkError(f"{self.name}: {wire} drives a line that is in never_drive")
        # Two outputs on one wire work against each other and can damage the board.
        read = self.wires.get("digital_wire", (None, None))[1]
        if read is not None and read in [ends[0] for ends in self.wires.values()]:
            raise LinkError(f"{self.name}: a line at the reading end of digital_wire would be driven too")
        if fixed and settings.get("app"):
            raise LinkError(f"{self.name} has never_drive, and the run of the app chooses the line that it drives itself")

    @property
    def target(self) -> str:
        """Its port. It is looked up each time, because a board can come back with another one."""
        return self.settings["port"] if "port" in self.settings else port_at(self.settings["place"])

    def only_this_port(self) -> list[str]:
        """What goes in front of a test program, so that it can't open the port of another board even if it tries."""
        if sys.platform != "darwin" or self.target.startswith("sim:"):
            return []
        return guard(r"^/dev/(cu|tty)\.", [self.target, self.target.replace("/cu.", "/tty.")])

    def state(self, link: Link) -> tuple[bool, bool]:
        """Whether the board streams, and whether its SD card logs. Raises if it is another board."""
        for _ in range(3):
            found = link.ask(STATE, STATE_ANSWER)
            if found:
                if int(found.group(1), 16) != self.serial:
                    raise LinkError("another board is at its port")
                return found.group(2) != b"0", found.group(3) != b"0"
        raise LinkError("it does not answer")

    def check_free(self) -> None:
        """Raises with the reason if the board can't be used now. Sends it questions only."""
        with Link(self.target) as link:
            streams, logs = self.state(link)
            if streams or logs:
                raise InUse("it streams or records for another program")

    def wifi_address(self) -> str | None:
        with Link(self.target) as link:
            self.state(link)
            found = link.ask("SYSTem:COMMunicate:LAN:ADDRess?", re.compile(rb"(\d+\.\d+\.\d+\.\d+)"))
        address = found.group(1).decode() if found else None
        return None if address == "0.0.0.0" else address

    def release_lines(self) -> None:
        """Makes the wired lines inputs again after a night that broke off. A board that is busy by now is left alone."""
        with Link(self.target) as link:
            if any(self.state(link)):
                raise InUse("it streams or records for another program")
            self._release_lines(link)

    def _release_lines(self, link: Link) -> None:
        lines = {ends[0] for ends in self.wires.values()} | set(self.wires.get("digital_wire", ()))
        for line in sorted(lines):
            link.send(f"DIO:PORT:DIRection {line},0")

    def leave_idle(self) -> str:
        """Only right after a test. Stops all that it can have left behind: 'idle', 'restarted', or LinkError if nothing helps."""
        try:
            self._quiet_within(self.PATIENCE_SECONDS)
            return "idle"
        except LinkError as e:
            if isinstance(e, InUse) or str(e) == "another board is at its port" or not self.settings.get("may_restart"):
                raise
        # This board said who it is before the test, and nobody was there to move a cable.
        try:
            with Link(self.target) as link:
                link.send("SYSTem:REBoot")
        except LinkError:
            pass  # It can be on its way back already.
        time.sleep(2)
        self._quiet_within(60)
        return "restarted"

    def _quiet_within(self, seconds: float) -> None:
        end = time.monotonic() + seconds
        while True:
            try:
                self._quiet()
                return
            except LinkError as e:
                if isinstance(e, InUse) or time.monotonic() > end or str(e) == "another board is at its port":
                    raise
            time.sleep(2)

    def _quiet(self) -> None:
        with Link(self.target) as link:
            self.state(link)
            link.send("SYSTem:StopStreamData")
            time.sleep(0.5)  # It may still close a log.
            link.send("SYSTem:STORage:SD:ENAble 0")
            link.send("SYSTem:STReam:INTerface 0")
            self._release_lines(link)
            if any(self.state(link)):
                raise LinkError("it does not stop")
