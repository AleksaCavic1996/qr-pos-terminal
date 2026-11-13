"""Keeps the terminal's screen in step with the payment API.

One loop, once a second: deliver queued cancellations, ask the API what the terminal should
show, and send a screen only when it differs from the one already shown. The API is the single
source of truth; the gateway holds no payment state of its own beyond the cancel outbox.
"""
from __future__ import annotations

import logging
import re
import threading
import time
from dataclasses import dataclass
from datetime import datetime

from .api_client import ApiClient, ApiRejected, ApiUnavailable
from .config import Settings
from .link import SerialLink
from .outbox import Outbox
from .qr import qr_fields

log = logging.getLogger("qrpos.controller")


@dataclass(frozen=True)
class Screen:
    key: tuple          # identifies the screen; an unchanged key is not sent again
    message: dict       # the protocol message that draws it


def _parse_time(text: str) -> datetime:
    # .NET writes up to seven fractional digits; keep six.
    return datetime.fromisoformat(re.sub(r"(\.\d{6})\d+", r"\1", text))


def desired_screen(state: dict, cancelling: set[str], result_seconds: float) -> Screen:
    """Pure mapping from the API's answer to what the terminal should show."""
    payment = state.get("payment")
    if payment is None:
        return Screen(("idle",), {"t": "st", "k": "idle", "l": []})

    pid = payment["id"]
    status = payment["status"]
    amount = f"{payment['amount']} {payment['currency']}"

    if status == "Pending":
        if pid in cancelling:
            # The button was pressed but the API has not confirmed yet. Take the QR code off the
            # screen at once, so nobody scans a payment the cashier has already given up on.
            return Screen(("cancelling", pid), {"t": "st", "k": "cancelled", "l": ["Saljem serveru..."]})
        return Screen(("qr", pid), {
            "t": "qr", **qr_fields(payment["payUrl"]),
            "amt": payment["amount"], "cur": payment["currency"],
            "ref": payment["reference"], "ttl": int(payment["secondsLeft"]),
        })

    completed = payment.get("completedAt")
    age = (_parse_time(state["serverTime"]) - _parse_time(completed)).total_seconds() if completed else 0.0
    if age >= result_seconds:
        return Screen(("idle",), {"t": "st", "k": "idle", "l": []})

    if status == "Paid":
        return Screen(("paid", pid), {"t": "st", "k": "paid", "l": [amount, "Ref " + payment["reference"]]})
    if status == "Expired":
        return Screen(("expired", pid), {"t": "st", "k": "expired", "l": ["Vreme je isteklo"]})
    return Screen(("cancelled", pid), {"t": "st", "k": "cancelled", "l": [amount]})


class Controller:
    def __init__(self, link: SerialLink, api: ApiClient, outbox: Outbox, settings: Settings) -> None:
        self._link = link
        self._api = api
        self._outbox = outbox
        self._settings = settings
        self._stop = threading.Event()
        self._wake = threading.Event()
        self._thread: threading.Thread | None = None

        self._shown: tuple | None = None          # key of the screen the device confirmed
        self._last_sent = 0.0
        self._pending_id: str | None = None        # the payment the QR code on the screen belongs to
        self._api_failures = 0
        self.api_ok = False
        self.last_api_error: str | None = None

    # ---- lifecycle ----------------------------------------------------------

    def start(self) -> None:
        self._thread = threading.Thread(target=self._run, name="controller", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stop.set()
        self._wake.set()
        if self._thread:
            self._thread.join(timeout=5)

    def _run(self) -> None:
        while not self._stop.is_set():
            try:
                self.step()
            except Exception:
                log.exception("control loop error")
            self._wake.wait(self._settings.poll_seconds)
            self._wake.clear()

    # ---- events -------------------------------------------------------------

    def on_button(self) -> None:
        """Called on the link's reader thread, so it only records the press and returns."""
        pid = self._pending_id
        if pid is None:
            return
        self._outbox.add(pid)
        log.info("cancel requested on the terminal for payment %s", pid)
        self._wake.set()

    # ---- one iteration ------------------------------------------------------

    def step(self) -> None:
        if not self._link.connected and self._link.handshake():
            self._shown = None      # a freshly started device shows its boot screen

        self._deliver_cancellations()
        screen = self._decide()
        if screen is not None:
            self._show(screen)

    def _deliver_cancellations(self) -> None:
        for pid in self._outbox.pending():
            try:
                cancelled = self._api.cancel(pid)
            except (ApiUnavailable, ApiRejected) as exc:
                self._outbox.record_failure(pid, str(exc))
                return              # keep the order and try again on the next iteration
            self._outbox.remove(pid)
            log.info("cancel for %s %s", pid, "accepted" if cancelled else "no longer needed")

    def _decide(self) -> Screen | None:
        try:
            state = self._api.get_state()
        except ApiRejected as exc:
            self._note_api_failure(str(exc))
            return Screen(("error", "rejected"), {"t": "st", "k": "error", "l": ["Server odbija", "terminal"]})
        except ApiUnavailable as exc:
            self._note_api_failure(str(exc))
            if self._api_failures < self._settings.api_failures_before_error:
                pid = self._pending_id
                if pid is not None and pid in self._outbox.pending():
                    # Cancel pressed while the API is briefly away: still hide the QR code now.
                    return Screen(("cancelling", pid), {"t": "st", "k": "cancelled", "l": ["Saljem serveru..."]})
                return None         # a short hiccup: leave the screen as it is
            self._pending_id = None
            return Screen(("error", "unreachable"), {"t": "st", "k": "error", "l": ["Nema veze", "sa serverom"]})

        if not self.api_ok:
            log.info("payment API reachable")
        self.api_ok = True
        self._api_failures = 0
        self.last_api_error = None

        payment = state.get("payment")
        self._pending_id = payment["id"] if payment and payment["status"] == "Pending" else None
        return desired_screen(state, set(self._outbox.pending()), self._settings.result_seconds)

    def _note_api_failure(self, error: str) -> None:
        if self.api_ok or self._api_failures == 0:
            log.warning("payment API problem: %s", error)
        self.api_ok = False
        self._api_failures += 1
        self.last_api_error = error

    def _show(self, screen: Screen) -> None:
        if not self._link.connected:
            return
        now = time.monotonic()
        if screen.key != self._shown:
            if self._link.send(screen.message):
                log.info("screen: %s", screen.key[0])
                self._shown = screen.key
                self._last_sent = now
        elif now - self._last_sent >= self._settings.ping_seconds:
            if self._link.send({"t": "ping"}):
                self._last_sent = now

    # ---- status -------------------------------------------------------------

    def status(self) -> dict:
        last_seen = self._link.last_seen
        return {
            "terminal": {
                "portOpen": self._link.port_open,
                "connected": self._link.connected,
                "device": self._link.device,
                "secondsSinceLastFrame": None if last_seen is None else round(time.time() - last_seen, 1),
                "screen": self._shown[0] if self._shown else None,
            },
            "api": {"reachable": self.api_ok, "lastError": self.last_api_error},
            "queuedCancellations": len(self._outbox.pending()),
        }
