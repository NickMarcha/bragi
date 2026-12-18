"""MCHOSE keyboards behind their 2.4G dongle (SINOWEALTH 41e4:2004): battery,
the sleep timer, and the dongle's sleep/wake notices.

The protocol comes from MCHOSE's web driver (mchose.com.cn, WebHID); see
deck-assistant issue #179, protocol-notes.md. The only write is the sleep
timer.

How it works:
- The dongle's interface 1 has a vendor collection (usage page 0xFF02) with
  report 0x13: 19 bytes in, 19 out. Bragi keeps that hidraw node open; the
  keyboard's typing comes through evdev to the KVM and isn't disturbed.
- Every packet is 20 bytes: 13, command, packet count, sequence, length,
  14 payload bytes, checksum (sum of the first 19 bytes, mod 256). In
  replies the length byte also carries 0x20.
- A read is one request packet; the reply is `count` packets with the same
  command, whose payloads joined in sequence order are the answer.
- The dongle sends command 0x0A on its own: type 2 is the link (1 awake,
  0 asleep), type 5 the battery percent.
- The sleep timer lives in the 128-byte settings block (read 0x44), which
  also holds the lighting and the Windows-key lock. Setting it reads the
  block, changes byte 9 only, and writes the whole block back (0x04) in 10
  packets; the keyboard echoes each one as its ACK. It re-applies its
  lighting from the block, so the lights flash once: Bragi writes only
  when the value changes, then reads the block back to check.

The keyboard that stopped typing on sagehub (#179) stopped sending
anything at all, so a request that goes unanswered while the last notice
said "awake" is logged as "no answer": that's the hang to look for.
"""

from __future__ import annotations

import asyncio
import collections
import contextlib
import logging
import os
import time
from collections.abc import Callable
from pathlib import Path

logger = logging.getLogger("bragi.mchose")

HID_ID = "0003:000041E4:00002004"
REPORT = 0x13
PACKET = 20
PAYLOAD = 14
CMD_MODEL, CMD_SETTINGS, CMD_BATTERY, CMD_NOTICE = 0x05, 0x44, 0x4A, 0x0A
CMD_WRITE_SETTINGS = 0x04
SETTINGS_LENGTH = 128
NOTICE_LINK, NOTICE_BATTERY = 2, 5
SLEEP_BYTE = 9  # in the settings block: minutes x 2, 0 = never
MODELS = {bytes.fromhex("0a000000002b"): "UT98", bytes.fromhex("0a0000000018"): "G98 V2"}

RESCAN_SECONDS = 5
BATTERY_SECONDS = 15 * 60
REQUEST_TIMEOUT = 1.0
ACK_TIMEOUT = 2.0
WRITE_TRIES = 3
# A settings reply is 10 packets over the radio, and one can go missing
# (seen on sagehub): a read that comes back short is asked again once.
READ_TRIES = 2
# The web driver's slider: 0.5 to 20 minutes in half-minute steps, or never (0).
MAX_SLEEP_MINUTES = 20
EVENTS_KEPT = 100


def checksum(data: bytes) -> int:
    return sum(data[:PACKET - 1]) & 0xFF


def request(command: int) -> bytes:
    """A one-packet read request."""
    body = bytes([REPORT, command, 1, 0, 0]).ljust(PACKET - 1, b"\0")
    return body + bytes([checksum(body)])


def parse(frame: bytes) -> tuple[int, int, int, bytes] | None:
    """(command, count, sequence, payload) of a valid packet, else None."""
    if len(frame) < PACKET or frame[0] != REPORT or checksum(frame) != frame[PACKET - 1]:
        return None
    length = min(frame[4] & 0x1F, PAYLOAD)
    return frame[1], frame[2], frame[3], bytes(frame[5:5 + length])


def settings_packets(block: bytes) -> list[bytes]:
    """The write packets for a whole settings block: 14 bytes each."""
    chunks = [block[i:i + PAYLOAD] for i in range(0, len(block), PAYLOAD)]
    out = []
    for seq, chunk in enumerate(chunks):
        body = bytes([REPORT, CMD_WRITE_SETTINGS, len(chunks), seq, len(chunk)]) + chunk.ljust(PAYLOAD, b"\0")
        out.append(body + bytes([checksum(body)]))
    return out


def sleep_value(minutes) -> int:
    """The settings byte for a sleep time in minutes (0 = never)."""
    value = float(minutes) * 2
    if value != int(value) or not 0 <= value <= MAX_SLEEP_MINUTES * 2:
        raise ValueError(f"Sleep time is 0 (never) or 0.5 to {MAX_SLEEP_MINUTES} minutes in half-minute steps.")
    return int(value)


class WriteError(Exception):
    """A settings write the keyboard didn't take."""


def sleep_minutes(settings: bytes) -> float | None:
    """The sleep timer from a settings block: minutes, 0 for never."""
    if len(settings) <= SLEEP_BYTE:
        return None
    return settings[SLEEP_BYTE] / 2


def find_nodes(sys_root: str = "/sys") -> list[str]:
    """The /dev/hidrawN of every MCHOSE dongle's vendor interface."""
    out = []
    base = Path(sys_root) / "class" / "hidraw"
    with contextlib.suppress(OSError):
        for entry in sorted(base.iterdir()):
            try:
                uevent = (entry / "device" / "uevent").read_text()
                descriptor = (entry / "device" / "report_descriptor").read_bytes()
            except OSError:
                continue
            if HID_ID in uevent.upper() and b"\x06\x02\xff" in descriptor and b"\x85\x13" in descriptor:
                out.append(f"/dev/{entry.name}")
    return out


class Link:
    """One open dongle: reads one at a time, and its notices."""

    def __init__(self, path: str, write: Callable[[bytes], None]) -> None:
        self.path = path
        self._write = write
        self._lock = asyncio.Lock()
        # What the request in flight waits for: match(packet, future) takes
        # the packets it wants and sets the future when it's done.
        self._waiting: tuple[Callable[[tuple, asyncio.Future], bool], asyncio.Future] | None = None
        self.model: str | None = None
        self.battery: dict | None = None
        self.awake: bool | None = None
        self.sleep_minutes: float | None = None
        self.answering: bool | None = None
        self.events: collections.deque[dict] = collections.deque(maxlen=EVENTS_KEPT)

    @property
    def name(self) -> str:
        return f"MCHOSE {self.model}" if self.model else "MCHOSE keyboard"

    def _event(self, event: str, detail: str = "", level: int = logging.INFO) -> None:
        self.events.append({"at": time.time(), "event": event, "detail": detail})
        logger.log(level, "mchose: %s %s%s", self.name, event, f" ({detail})" if detail else "")

    async def _send(self, message: bytes, match, timeout: float):
        """Write one packet and wait for match to finish; the caller holds the lock."""
        future = asyncio.get_running_loop().create_future()
        self._waiting = (match, future)
        try:
            self._write(message)
            return await asyncio.wait_for(future, timeout)
        except (OSError, asyncio.TimeoutError):
            return None
        finally:
            self._waiting = None

    async def _read(self, command: int, timeout: float) -> bytes | None:
        for _ in range(READ_TRIES):
            parts: dict[int, bytes] = {}

            def match(packet, future) -> bool:
                cmd, count, sequence, payload = packet
                if cmd != command:
                    return False
                parts[sequence] = payload
                if all(i in parts for i in range(max(count, 1))):
                    future.set_result(b"".join(parts[i] for i in range(max(count, 1))))
                return True

            answer = await self._send(request(command), match, timeout)
            if answer is not None:
                return answer
        return None

    async def _write_packet(self, frame: bytes) -> bool:
        def match(packet, future) -> bool:
            if packet[0] == CMD_WRITE_SETTINGS and packet[2] == frame[3]:
                future.set_result(True)
                return True
            return False

        for attempt in range(1, WRITE_TRIES + 1):
            if await self._send(frame, match, ACK_TIMEOUT):
                return True
            await asyncio.sleep(0.1 * attempt)
        return False

    async def read(self, command: int, timeout: float | None = None) -> bytes | None:
        """The joined payload of a read, or None if the keyboard didn't answer."""
        async with self._lock:
            answer = await self._read(command, REQUEST_TIMEOUT if timeout is None else timeout)
        self._answered(answer is not None, command)
        return answer

    def _answered(self, ok: bool, command: int) -> None:
        if ok and self.answering is False:
            self._event("answering again")
        elif not ok and self.answering is not False and self.awake is not False:
            # Asleep, it may not answer at all; that's expected.
            # A warning, so it reaches the journal (Bragi doesn't show info).
            self._event("no answer", f"command 0x{command:02x}, last link notice: "
                        f"{'awake' if self.awake else 'none yet'}", logging.WARNING)
        self.answering = ok

    def feed(self, frame: bytes) -> None:
        """A report read from the node: part of a reply, or a notice."""
        packet = parse(frame)
        if packet is None:
            return
        command, count, sequence, payload = packet
        if command == CMD_NOTICE:
            self._notice(payload)
            return
        waiting = self._waiting
        if waiting is not None and not waiting[1].done():
            waiting[0](packet, waiting[1])

    def _notice(self, payload: bytes) -> None:
        if len(payload) < 2:
            return
        kind, value = payload[0], payload[1]
        if kind == NOTICE_LINK:
            # Every one is logged, repeats too: after a power cycle the
            # dongle may say "awake" while Bragi already thought so, and a
            # reconnect is what the #179 log is after.
            self.awake = value == 1
            self._event("awake" if self.awake else "asleep")
            if self.awake:
                self.on_wake()
        elif kind == NOTICE_BATTERY:
            self._set_battery(value)

    def on_wake(self) -> None:
        """Replaced by the manager: what to do when the keyboard wakes."""

    def _set_battery(self, percent: int) -> None:
        if not 0 <= percent <= 100:
            return
        if self.battery is None or self.battery["percent"] != percent:
            logger.debug("mchose: %s battery %d%%", self.name, percent)
        self.battery = {"percent": percent, "at": time.time()}

    # --- the reads ---

    async def identify(self) -> None:
        answer = await self.read(CMD_MODEL)
        if answer is not None:
            self.model = MODELS.get(answer[:6], f"keyboard {answer[:6].hex()}")

    async def read_battery(self) -> None:
        answer = await self.read(CMD_BATTERY)
        if answer:
            self._set_battery(answer[0])

    async def read_settings(self) -> None:
        answer = await self.read(CMD_SETTINGS)
        if answer is not None and (minutes := sleep_minutes(answer)) is not None:
            if minutes != self.sleep_minutes:
                self.sleep_minutes = minutes
                self._event("sleep timer", "never" if minutes == 0 else f"{minutes:g} min")

    async def set_sleep(self, minutes) -> None:
        """Set the sleep timer (0 = never). Raises ValueError or WriteError."""
        value = sleep_value(minutes)
        async with self._lock:
            block = await self._read(CMD_SETTINGS, REQUEST_TIMEOUT)
            if block is None or len(block) < SETTINGS_LENGTH:
                raise WriteError("The keyboard didn't send its settings. Press a key to wake it and try again.")
            block = block[:SETTINGS_LENGTH]
            if block[SLEEP_BYTE] != value:
                new = bytearray(block)
                new[SLEEP_BYTE] = value
                for frame in settings_packets(bytes(new)):
                    if not await self._write_packet(frame):
                        raise WriteError(f"The keyboard stopped answering at packet {frame[3] + 1} of 10. "
                                         "Try again; if its lights look wrong, switch it off and on.")
                after = await self._read(CMD_SETTINGS, REQUEST_TIMEOUT)
                if after is None or after[:SETTINGS_LENGTH] != bytes(new):
                    raise WriteError("The keyboard took the write, but its settings read back differently.")
        self.sleep_minutes = value / 2
        self._event("sleep timer set", "never" if value == 0 else f"{value / 2:g} min")

    def view(self) -> dict:
        return {"name": self.name, "node": self.path, "model": self.model, "battery": self.battery,
                "awake": self.awake, "answering": self.answering, "sleep_minutes": self.sleep_minutes,
                "events": list(self.events)}


class Manager:
    def __init__(self) -> None:
        self.links: dict[str, Link] = {}
        self._files: dict[str, int] = {}
        self._tasks: set[asyncio.Task] = set()

    def _spawn(self, coro) -> None:
        task = asyncio.get_running_loop().create_task(coro)
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)

    def _open(self, path: str) -> None:
        dev_root = os.environ.get("BRAGI_HOST_DEV", "/dev")
        try:
            fd = os.open(path.replace("/dev", dev_root, 1), os.O_RDWR | os.O_NONBLOCK | getattr(os, "O_CLOEXEC", 0))
        except OSError as exc:
            logger.warning("mchose: can't open %s: %s", path, exc)
            return
        link = Link(path, lambda data: os.write(fd, data))

        def woke():
            async def later():
                await asyncio.sleep(0.5)
                await link.read_battery()
            self._spawn(later())

        link.on_wake = woke

        def readable():
            while True:
                try:
                    frame = os.read(fd, 64)
                except BlockingIOError:
                    return
                except OSError:  # unplugged: the next rescan closes it
                    with contextlib.suppress(Exception):
                        asyncio.get_running_loop().remove_reader(fd)
                    return
                if not frame:
                    return
                link.feed(frame)

        asyncio.get_running_loop().add_reader(fd, readable)
        self.links[path] = link
        self._files[path] = fd
        logger.info("mchose: dongle on %s", path)

        async def start():
            await link.identify()
            await link.read_settings()
            await link.read_battery()

        self._spawn(start())

    def _close(self, path: str) -> None:
        self.links.pop(path, None)
        fd = self._files.pop(path, None)
        if fd is not None:
            with contextlib.suppress(Exception):
                asyncio.get_running_loop().remove_reader(fd)
            with contextlib.suppress(OSError):
                os.close(fd)
            logger.info("mchose: dongle gone from %s", path)

    async def run(self) -> None:
        last_battery = time.monotonic()
        try:
            while True:
                try:
                    present = set(await asyncio.to_thread(find_nodes))
                    for path in set(self.links) - present:
                        self._close(path)
                    for path in sorted(present - set(self.links)):
                        self._open(path)
                    now = time.monotonic()
                    if now - last_battery >= BATTERY_SECONDS:
                        last_battery = now
                        for link in list(self.links.values()):
                            await link.read_battery()
                            await link.read_settings()
                except asyncio.CancelledError:
                    raise
                except Exception:
                    logger.exception("mchose rescan failed")
                await asyncio.sleep(RESCAN_SECONDS)
        finally:
            for path in list(self.links):
                self._close(path)

    def devices(self) -> list[dict]:
        return [link.view() for link in self.links.values()]

    async def set_sleep(self, minutes, node: str | None = None) -> None:
        links = [link for path, link in self.links.items() if node in (None, path)]
        if not links:
            raise LookupError("No MCHOSE dongle found.")
        if len(links) > 1:
            raise LookupError("More than one MCHOSE dongle: say which node.")
        await links[0].set_sleep(minutes)


manager: Manager | None = None


async def supervise() -> None:
    global manager
    manager = Manager()
    await manager.run()
