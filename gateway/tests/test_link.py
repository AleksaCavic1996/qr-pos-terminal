import threading
import time

import pytest

from fakes import FakeDevice
from qrpos_gateway.link import SerialLink


@pytest.fixture
def rig():
    device = FakeDevice()
    presses: list[float] = []
    link = SerialLink("fake", serial_factory=lambda: device, on_button=lambda: presses.append(time.time()),
                      ack_timeout=0.1, retries=3, reopen_delay=0.05)
    link.start()
    deadline = time.time() + 2
    while not link.port_open and time.time() < deadline:
        time.sleep(0.01)
    yield link, device, presses
    link.stop()


def wait_for(condition, timeout=2.0):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if condition():
            return True
        time.sleep(0.01)
    return False


def test_send_before_handshake_is_refused(rig):
    link, device, _ = rig
    assert link.send({"t": "ping"}) is False
    assert device.received == []


def test_handshake_then_send(rig):
    link, device, _ = rig
    assert link.handshake() is True
    assert link.device["id"] == "fake"
    assert link.send({"t": "st", "k": "idle", "l": []}) is True
    assert [m["t"] for m in device.handled] == ["st"]


def test_lost_ack_is_retried_but_handled_once(rig):
    link, device, _ = rig
    link.handshake()
    device.drop_acks = 2
    assert link.send({"t": "st", "k": "paid", "l": []}) is True
    assert len([m for m in device.received if m["t"] == "st"]) == 3   # sent three times
    assert len(device.handled) == 1                                    # acted on once


def test_silent_device_fails_the_send_and_drops_the_session(rig):
    link, device, _ = rig
    link.handshake()
    device.silent = True
    assert link.send({"t": "ping"}) is False
    assert link.connected is False


def test_button_press_is_acknowledged_and_reported_once(rig):
    link, device, presses = rig
    link.handshake()
    device.emit({"t": "btn", "s": 1})
    device.emit({"t": "btn", "s": 1})      # the device repeats until it sees our ack
    assert wait_for(lambda: len([m for m in device.received if m["t"] == "ack"]) == 2)
    assert len(presses) == 1
    device.emit({"t": "btn", "s": 2})
    assert wait_for(lambda: len(presses) == 2)


def test_device_restart_ends_the_session(rig):
    link, device, _ = rig
    link.handshake()
    device.emit({"t": "boot", "v": 1, "fw": "test", "id": "fake"})
    assert wait_for(lambda: link.connected is False)
    assert link.handshake() is True


def test_console_noise_between_frames_is_harmless(rig):
    link, device, presses = rig
    link.handshake()
    device.emit_raw(b"[MAIXPY]: find gc0328\r\n>>> \r\n")
    device.emit_raw(b'@@{"t":"btn","s":9}*00000000\n')     # wrong checksum
    assert link.send({"t": "ping"}) is True
    assert presses == []


def test_concurrent_senders_do_not_interleave(rig):
    link, device, _ = rig
    link.handshake()
    results: list[bool] = []
    threads = [threading.Thread(target=lambda: results.append(link.send({"t": "ping"}))) for _ in range(8)]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    assert results == [True] * 8
    assert len(device.handled) == 8


def test_a_scanned_code_is_acknowledged_and_reported_once(rig):
    link, device, _ = rig
    scans: list[str] = []
    link.set_scan_handler(scans.append)
    link.handshake()
    device.emit({"t": "scan", "s": 7, "c": "QRPOS-C:abc"})
    device.emit({"t": "scan", "s": 7, "c": "QRPOS-C:abc"})    # repeated until acknowledged
    assert wait_for(lambda: len([m for m in device.received if m["t"] == "ack" and m["s"] == 7]) == 2)
    assert scans == ["QRPOS-C:abc"]
