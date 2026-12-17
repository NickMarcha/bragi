"""MCHOSE keyboards behind their 2.4G dongle (app/mchose.py), against a
simulated dongle that answers with the frames a real UT98 sent on sagehub
(deck-assistant #179)."""

from __future__ import annotations

import asyncio

import pytest

from app import hardware, mchose
from app.mchose import Link

# Real replies, captured from /dev/hidraw9 on 2026-12-17.
MODEL = ["13 05 01 00 06 0a 00 00 00 00 2b 00 00 00 00 00 00 00 00 54"]
BATTERY = ["13 4a 01 00 02 54 00 00 00 00 00 00 00 00 00 00 00 00 00 b4"]
SETTINGS = [
    "13 44 0a 00 2e 00 00 03 0a 00 00 00 00 00 00 3c 00 00 00 d8",
    "13 44 0a 01 2e 00 00 00 00 00 00 00 00 00 00 00 00 00 00 90",
    "13 44 0a 02 2e 00 00 07 10 00 0b 07 14 01 01 00 04 01 01 d6",
    "13 44 0a 03 2e 07 04 01 00 00 00 00 00 00 00 00 00 00 00 9e",
    "13 44 0a 04 2e 00 00 00 00 00 00 13 01 00 00 00 00 00 00 a7",
    "13 44 0a 05 2e 00 00 00 ff ff 04 17 04 17 04 17 04 17 ff fd",
    "13 44 0a 06 2e ff 14 17 14 17 14 17 14 17 14 17 14 17 14 aa",
    "13 44 0a 07 2e 17 14 17 14 17 14 17 14 17 14 17 14 17 14 c3",
    "13 44 0a 08 2e 17 14 17 14 17 14 17 14 17 14 14 14 14 14 be",
    "13 44 0a 09 22 5a a5 00 00 00 00 00 00 00 00 00 00 00 00 8b",
]
# The dongle's interface 1 report descriptor, from sysfs.
DESCRIPTOR = bytes.fromhex("0602ff0902a101851315002600ff7508951309028100090291 00c0".replace(" ", ""))


@pytest.fixture(autouse=True)
def quick(monkeypatch):
    """The simulated dongle answers at once; only lost replies wait."""
    monkeypatch.setattr(mchose, "REQUEST_TIMEOUT", 0.1)
    monkeypatch.setattr(mchose, "ACK_TIMEOUT", 0.05)


def frames(lines):
    return [bytes.fromhex(line.replace(" ", "")) for line in lines]


def notice(kind: int, value: int) -> bytes:
    body = bytes([0x13, 0x0A, 1, 0, 4, kind, value]).ljust(19, b"\0")
    return body + bytes([mchose.checksum(body)])


# The first and last packets the real keyboard took to set 10 minutes.
WRITE_FIRST = "13 04 0a 00 0e 00 00 03 0a 00 00 00 00 00 14 3c 00 00 00 8c"
WRITE_LAST = "13 04 0a 09 02 5a a5 00 00 00 00 00 00 00 00 00 00 00 00 2b"


def block_of(lines):
    return b"".join(mchose.parse(f)[3] for f in frames(lines))


def settings_reply(block: bytes) -> list[bytes]:
    """The dongle's 0x44 reply for a block: the length byte carries 0x20."""
    out = []
    chunks = [block[i:i + 14] for i in range(0, len(block), 14)]
    for seq, chunk in enumerate(chunks):
        body = bytes([0x13, 0x44, len(chunks), seq, 0x20 | len(chunk)]) + chunk.ljust(14, b"\0")
        out.append(body + bytes([mchose.checksum(body)]))
    return out


class Dongle:
    """Answers like the real dongle: reads, and settings writes it echoes as
    ACKs and keeps. `silent` is the hung keyboard; `drop_ack` loses one ACK
    for good."""

    def __init__(self, settings=SETTINGS):
        self.link: Link | None = None
        self.sent: list[bytes] = []
        self.silent = False
        self.drop_ack: int | None = None
        self.block = bytearray(block_of(settings))
        self._incoming = bytearray(128)
        self.replies = {mchose.CMD_MODEL: MODEL, mchose.CMD_BATTERY: BATTERY}

    def write(self, message: bytes) -> None:
        message = bytes(message)
        self.sent.append(message)
        if self.silent:
            return
        loop = asyncio.get_running_loop()
        if message[1] == mchose.CMD_WRITE_SETTINGS:
            seq, length = message[3], message[4]
            if seq == self.drop_ack:
                return
            self._incoming[seq * 14:seq * 14 + length] = message[5:5 + length]
            if seq == message[2] - 1:
                self.block = bytearray(self._incoming)
            loop.call_soon(self.link.feed, message)  # the ACK is the packet echoed
            return
        if message[1] == mchose.CMD_SETTINGS:
            reply = settings_reply(bytes(self.block))
        else:
            reply = frames(self.replies.get(message[1], []))
        # Out of order on purpose: the reply is joined by sequence number.
        for frame in reversed(reply):
            loop.call_soon(self.link.feed, frame)


def make_link(**kw):
    dongle = Dongle(**kw)
    link = Link("/dev/hidraw9", dongle.write)
    dongle.link = link
    return dongle, link


def test_requests_carry_the_drivers_checksum():
    # The exact bytes sent to the real dongle, which answered them.
    assert mchose.request(mchose.CMD_BATTERY).hex(" ") == "13 4a 01 00 00" + " 00" * 14 + " 5e"
    assert mchose.request(mchose.CMD_SETTINGS)[-1] == 0x58
    assert mchose.request(mchose.CMD_MODEL)[-1] == 0x19


def test_model_battery_and_sleep_timer_are_read():
    dongle, link = make_link()

    async def run():
        await link.identify()
        await link.read_settings()
        await link.read_battery()

    asyncio.run(run())
    assert link.name == "MCHOSE UT98"
    assert link.battery["percent"] == 0x54
    assert link.sleep_minutes == 0  # never sleep, as set in the web driver
    assert link.answering is True
    assert [e["event"] for e in link.events] == ["sleep timer"]
    assert link.events[0]["detail"] == "never"
    assert [m[1] for m in dongle.sent] == [0x05, 0x44, 0x4A]


def test_a_settings_block_is_128_bytes_and_byte_9_is_the_sleep_timer():
    settings = list(SETTINGS)
    first = bytearray(bytes.fromhex(settings[0].replace(" ", "")))
    first[5 + 9] = 20  # 10 minutes
    first[19] = mchose.checksum(first)
    settings[0] = first.hex(" ")
    _, link = make_link(settings=settings)
    asyncio.run(link.read_settings())
    assert link.sleep_minutes == 10

    joined = b"".join(mchose.parse(f)[3] for f in frames(SETTINGS))
    assert len(joined) == 128


def test_a_bad_checksum_or_foreign_report_is_ignored():
    good = frames(BATTERY)[0]
    assert mchose.parse(good) == (0x4A, 1, 0, bytes([0x54, 0]))
    assert mchose.parse(good[:-1] + b"\x00") is None
    assert mchose.parse(b"\x01" + good[1:]) is None
    assert mchose.parse(good[:10]) is None


def test_sleep_and_wake_notices_are_logged_and_a_wake_reads_the_battery():
    _, link = make_link()
    woke = []
    link.on_wake = lambda: woke.append(True)
    link.feed(notice(mchose.NOTICE_LINK, 1))
    link.feed(notice(mchose.NOTICE_LINK, 1))  # a reconnect: logged too
    link.feed(notice(mchose.NOTICE_BATTERY, 0x57))
    link.feed(notice(mchose.NOTICE_LINK, 0))
    assert [e["event"] for e in link.events] == ["awake", "awake", "asleep"]
    assert link.awake is False and link.battery["percent"] == 0x57
    assert woke == [True, True]


def test_a_silent_keyboard_that_said_it_was_awake_is_flagged_once(caplog):
    dongle, link = make_link()
    dongle.silent = True
    link.feed(notice(mchose.NOTICE_LINK, 1))

    async def run():
        await link.read(mchose.CMD_BATTERY, timeout=0.05)
        await link.read(mchose.CMD_BATTERY, timeout=0.05)
        dongle.silent = False
        await link.read_battery()

    asyncio.run(run())
    assert [e["event"] for e in link.events] == ["awake", "no answer", "answering again"]
    # Only "no answer" is a warning: Bragi's journal shows warnings, not info.
    assert [r.levelname for r in caplog.records if "no answer" in r.getMessage()] == ["WARNING"]


def test_no_answer_while_asleep_is_expected():
    dongle, link = make_link()
    dongle.silent = True
    link.feed(notice(mchose.NOTICE_LINK, 0))
    asyncio.run(link.read(mchose.CMD_BATTERY, timeout=0.05))
    assert [e["event"] for e in link.events] == ["asleep"]


def test_only_the_dongles_vendor_interface_is_found(tmp_path):
    def node(name, hid_id, descriptor):
        d = tmp_path / "class" / "hidraw" / name / "device"
        d.mkdir(parents=True)
        (d / "uevent").write_text(f"DRIVER=hid-generic\nHID_ID={hid_id}\nHID_NAME=x\n")
        (d / "report_descriptor").write_bytes(descriptor)

    node("hidraw8", "0003:000041E4:00002004", bytes.fromhex("05010906a101"))  # boot keyboard
    node("hidraw9", "0003:000041E4:00002004", DESCRIPTOR)
    node("hidraw3", "0003:0000046D:0000C548", DESCRIPTOR)  # someone else's
    assert mchose.find_nodes(str(tmp_path)) == ["/dev/hidraw9"]


def test_the_inventory_names_the_dongle_and_shows_the_battery():
    proc = '''I: Bus=0003 Vendor=41e4 Product=2004 Version=0111
N: Name="SINOWEALTH MCHOSE 2.4G Wireless"
P: Phys=usb-0000:00:12.2-2.4/input0
S: Sysfs=/devices/pci0000:00/0000:00:12.2/usb1/1-2/1-2.4/1-2.4:1.0/0003:41E4:2004.0048/input/input96
U: Uniq=
H: Handlers=sysrq kbd leds event14
B: PROP=0
B: EV=120013
'''
    devices = hardware.inventory({"kvm": True}, proc_text=proc, headsets=[], engine_status={}, bluetooth=[],
                                 batteries=[], mchose=[{"name": "MCHOSE UT98", "battery": {"percent": 84}}])
    keyboard = next(d for d in devices if d["vendor"] == "41e4")
    assert keyboard["name"] == "MCHOSE UT98"
    assert keyboard["kinds"] == ["keyboard"]
    assert keyboard["battery"]["percent"] == 84
    assert keyboard["owner"] == "kvm"


def test_the_simulated_settings_reply_is_the_real_one():
    assert settings_reply(block_of(SETTINGS)) == frames(SETTINGS)


def test_setting_the_sleep_timer_sends_what_the_real_keyboard_took():
    dongle, link = make_link()
    before = bytes(dongle.block)
    asyncio.run(link.set_sleep(10))
    writes = [m for m in dongle.sent if m[1] == mchose.CMD_WRITE_SETTINGS]
    assert len(writes) == 10
    assert writes[0].hex(" ") == WRITE_FIRST and writes[-1].hex(" ") == WRITE_LAST
    assert [i for i in range(128) if dongle.block[i] != before[i]] == [9]
    assert dongle.block[9] == 20
    assert link.sleep_minutes == 10
    assert link.events[-1]["event"] == "sleep timer set" and link.events[-1]["detail"] == "10 min"
    # Read, write, read back.
    assert [m[1] for m in dongle.sent if m[1] != mchose.CMD_WRITE_SETTINGS] == [0x44, 0x44]


def test_the_same_value_is_not_written_again():
    dongle, link = make_link()  # never, already
    asyncio.run(link.set_sleep(0))
    assert [m[1] for m in dongle.sent] == [0x44]
    assert link.sleep_minutes == 0


def test_a_lost_ack_stops_the_write_with_a_clear_error(monkeypatch):
    monkeypatch.setattr(mchose, "ACK_TIMEOUT", 0.05)
    dongle, link = make_link()
    dongle.drop_ack = 3

    async def run():
        with pytest.raises(mchose.WriteError, match="packet 4 of 10"):
            await link.set_sleep(5)

    asyncio.run(run())
    sent = [m[3] for m in dongle.sent if m[1] == mchose.CMD_WRITE_SETTINGS]
    assert sent == [0, 1, 2, 3, 3, 3]  # three tries, then nothing after it
    assert dongle.block[9] == 0 and link.sleep_minutes is None


def test_a_silent_keyboard_is_not_written_to():
    dongle, link = make_link()
    dongle.silent = True

    async def run():
        with pytest.raises(mchose.WriteError, match="didn't send its settings"):
            await link.set_sleep(5)

    asyncio.run(run())
    assert all(m[1] != mchose.CMD_WRITE_SETTINGS for m in dongle.sent)


@pytest.mark.parametrize("minutes", [-1, 0.25, 20.5, 60, "x"])
def test_sleep_times_outside_the_drivers_slider_are_refused(minutes):
    with pytest.raises(ValueError):
        mchose.sleep_value(minutes)


def test_a_settings_reply_missing_a_packet_is_asked_again():
    dongle, link = make_link()
    real_write = dongle.write
    lost = []

    def lossy(message):
        if message[1] == mchose.CMD_SETTINGS and not lost:
            lost.append(True)
            loop = asyncio.get_running_loop()
            for frame in settings_reply(bytes(dongle.block))[:-1]:  # the last one never arrives
                loop.call_soon(link.feed, frame)
            dongle.sent.append(bytes(message))
            return
        real_write(message)

    dongle.write = lossy
    link._write = lossy
    asyncio.run(link.read_settings())
    assert link.sleep_minutes == 0 and link.answering is True
    assert [m[1] for m in dongle.sent] == [0x44, 0x44]
    assert all(e["event"] != "no answer" for e in link.events)
