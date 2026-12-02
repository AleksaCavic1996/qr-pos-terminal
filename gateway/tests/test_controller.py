import time
from pathlib import Path

import pytest

from fakes import FakeDevice
from qrpos_gateway.api_client import ApiRejected, ApiUnavailable
from qrpos_gateway.config import Settings
from qrpos_gateway.controller import Controller, desired_screen
from qrpos_gateway.link import SerialLink
from qrpos_gateway.outbox import Outbox

NOW = "2026-11-13T12:00:30.1234567+00:00"


def payment(status="Pending", pid="p-1", completed=None, seconds_left=90):
    return {
        "id": pid, "status": status, "amount": "450.00", "currency": "RSD", "reference": "ABC234",
        "secondsLeft": seconds_left if status == "Pending" else 0,
        "completedAt": completed, "payUrl": "http://localhost:5173/p/" + "A" * 50,
    }


def state(pay=None):
    return {"serverTime": NOW, "payment": pay}


class FakeApi:
    def __init__(self):
        self.state = state()
        self.down = False
        self.rejected = False
        self.cancelled: list[str] = []
        self.cancel_result = True
        self.codes: list[tuple[str, str]] = []
        self.code_refusal: str | None = None

    def _check(self):
        if self.rejected:
            raise ApiRejected("401")
        if self.down:
            raise ApiUnavailable("connection refused")

    def get_state(self):
        self._check()
        return self.state

    def cancel(self, payment_id):
        self._check()
        self.cancelled.append(payment_id)
        if self.cancel_result:
            self.state = state(payment("Cancelled", payment_id, completed=NOW))
        return self.cancel_result

    def pay_with_code(self, payment_id, code):
        self._check()
        self.codes.append((payment_id, code))
        if self.code_refusal is None:
            self.state = state(payment("Paid", payment_id, completed=NOW))
        return self.code_refusal


# ---- desired_screen: a pure function --------------------------------------

def test_no_payment_is_idle():
    assert desired_screen(state(), set(), 8).message == {"t": "st", "k": "idle", "l": []}


def test_pending_payment_is_a_qr_screen_with_the_time_left():
    screen = desired_screen(state(payment(seconds_left=90)), set(), 8)
    assert screen.key == ("qr", "p-1")
    assert screen.message["t"] == "qr"
    assert screen.message["ttl"] == 90
    assert (screen.message["amt"], screen.message["cur"], screen.message["ref"]) == ("450.00", "RSD", "ABC234")
    assert screen.message["n"] <= 45        # the link plus a 50 character token still fits the screen


def test_pending_payment_with_a_queued_cancel_hides_the_qr_code():
    screen = desired_screen(state(payment()), {"p-1"}, 8)
    assert screen.key == ("cancelling", "p-1")
    assert screen.message["k"] == "cancelled"


@pytest.mark.parametrize("status,kind", [("Paid", "paid"), ("Expired", "expired"), ("Cancelled", "cancelled")])
def test_a_result_is_shown_for_a_while_then_the_terminal_goes_idle(status, kind):
    fresh = desired_screen(state(payment(status, completed="2026-11-13T12:00:25+00:00")), set(), 8)
    stale = desired_screen(state(payment(status, completed="2026-11-13T12:00:20+00:00")), set(), 8)
    assert fresh.message["k"] == kind
    assert stale.key == ("idle",)


# ---- the control loop against a fake device and a fake API ----------------

@pytest.fixture
def rig(tmp_path: Path):
    device = FakeDevice()
    api = FakeApi()
    outbox = Outbox(tmp_path / "outbox.sqlite3")
    settings = Settings(serial_port="fake", api_base_url="http://api", terminal_id="t", terminal_secret="s",
                        outbox_path=tmp_path / "outbox.sqlite3", ping_seconds=0.0)
    link = SerialLink("fake", serial_factory=lambda: device, ack_timeout=0.1, reopen_delay=0.05)
    controller = Controller(link, api, outbox, settings)
    link.set_button_handler(controller.on_button)
    link.start()
    deadline = time.time() + 2
    while not link.port_open and time.time() < deadline:
        time.sleep(0.01)
    yield controller, device, api, outbox, link
    link.stop()


def shown(device):
    """The screens the device drew, in order (keep-alives left out)."""
    return [m.get("k") if m["t"] == "st" else "qr" for m in device.handled if m["t"] in ("st", "qr")]


def test_screen_follows_the_payment_and_is_not_resent(rig):
    controller, device, api, _, _ = rig
    controller.step()
    assert shown(device) == ["idle"]

    api.state = state(payment())
    controller.step()
    controller.step()
    controller.step()
    assert shown(device) == ["idle", "qr"]          # one QR message, then only keep-alives
    assert [m["t"] for m in device.handled][-2:] == ["ping", "ping"]

    api.state = state(payment("Paid", completed=NOW))
    controller.step()
    assert shown(device) == ["idle", "qr", "paid"]


def test_a_short_api_outage_leaves_the_screen_and_a_long_one_shows_an_error(rig):
    controller, device, api, _, _ = rig
    api.state = state(payment())
    controller.step()

    api.down = True
    controller.step()
    controller.step()
    assert shown(device) == ["qr"]
    controller.step()
    assert shown(device) == ["qr", "error"]
    assert controller.status()["api"]["reachable"] is False

    api.down = False
    controller.step()
    assert shown(device) == ["qr", "error", "qr"]


def test_wrong_credentials_show_an_error_at_once(rig):
    controller, device, api, _, _ = rig
    api.rejected = True
    controller.step()
    assert shown(device) == ["error"]


def test_button_cancels_the_shown_payment(rig):
    controller, device, api, outbox, _ = rig
    api.state = state(payment())
    controller.step()

    controller.on_button()
    assert outbox.pending() == ["p-1"]
    controller.step()

    assert api.cancelled == ["p-1"]
    assert outbox.pending() == []
    assert shown(device) == ["qr", "cancelled"]


def test_button_without_a_pending_payment_does_nothing(rig):
    controller, _, api, outbox, _ = rig
    controller.step()
    controller.on_button()
    controller.step()
    assert outbox.pending() == [] and api.cancelled == []


def test_a_cancel_pressed_during_an_outage_is_kept_and_delivered_later(rig, tmp_path):
    controller, device, api, outbox, _ = rig
    api.state = state(payment())
    controller.step()

    api.down = True
    controller.on_button()
    controller.step()
    assert outbox.pending() == ["p-1"]              # not lost
    assert shown(device) == ["qr", "cancelled"]     # and the QR code is already off the screen

    # The gateway restarts: a new outbox object reads the same file.
    assert Outbox(tmp_path / "outbox.sqlite3").pending() == ["p-1"]

    api.down = False
    controller.step()
    assert api.cancelled == ["p-1"]
    assert outbox.pending() == []


def test_a_cancel_that_came_too_late_is_dropped(rig):
    controller, _, api, outbox, _ = rig
    api.state = state(payment())
    controller.step()
    controller.on_button()
    api.cancel_result = False                        # the customer paid in the meantime: 409
    controller.step()
    assert api.cancelled == ["p-1"] and outbox.pending() == []


def test_a_restarted_device_gets_its_screen_again(rig):
    controller, device, api, _, link = rig
    api.state = state(payment())
    controller.step()
    assert shown(device) == ["qr"]

    device.emit({"t": "boot", "v": 1, "fw": "test", "id": "fake"})
    deadline = time.time() + 2
    while link.connected and time.time() < deadline:
        time.sleep(0.01)
    controller.step()

    assert shown(device) == ["qr", "qr"]


# ---- customer codes read by the camera ---------------------------------------

def test_a_customer_code_pays_the_payment_on_the_screen(rig):
    controller, device, api, _, _ = rig
    api.state = state(payment())
    controller.step()

    controller.on_scan("QRPOS-C:token")
    controller.step()

    assert api.codes == [("p-1", "QRPOS-C:token")]
    assert shown(device) == ["qr", "paid"]


def test_other_qr_codes_and_codes_without_a_payment_are_ignored(rig):
    controller, _, api, _, _ = rig
    controller.step()
    controller.on_scan("QRPOS-C:token")            # nothing to pay
    api.state = state(payment())
    controller.step()
    controller.on_scan("https://example.com/menu")  # not a customer code
    controller.step()
    assert api.codes == []


def test_a_refused_code_is_explained_then_the_qr_code_returns(rig):
    controller, device, api, _, _ = rig
    controller._settings = Settings(**{**controller._settings.__dict__, "notice_seconds": 0.2})
    api.state = state(payment())
    api.code_refusal = "code_used"
    controller.step()

    controller.on_scan("QRPOS-C:token")
    controller.step()
    assert device.handled[-1]["l"] == ["Kod je vec", "iskoriscen"]

    time.sleep(0.25)
    controller.step()
    assert shown(device) == ["qr", "error", "qr"]


def test_a_code_read_while_the_api_is_away_says_so(rig):
    controller, device, api, _, _ = rig
    api.state = state(payment())
    controller.step()
    api.down = True
    controller.on_scan("QRPOS-C:token")
    controller.step()      # one failed state call is only a hiccup, but the code still gets its answer
    assert device.handled[-1]["l"] == ["Nema veze", "sa serverom"]
