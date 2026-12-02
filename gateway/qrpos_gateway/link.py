"""Serial link to the terminal: framing, acknowledgements, retries and reconnects.

Every message the gateway sends carries a sequence number and is repeated until the
device acknowledges it. The device ignores a repeated number (it only acknowledges
again), so a lost acknowledgement never makes it draw or act twice. Button presses
travel the other way under the same rule.
"""
from __future__ import annotations

import logging
import threading
import time
from collections.abc import Callable
from typing import Any

from . import protocol

log = logging.getLogger("qrpos.link")


class _Waiter:
    def __init__(self) -> None:
        self.event = threading.Event()
        self.reply: dict | None = None


def _open_serial(port: str, baudrate: int) -> Any:
    import serial  # imported here so tests can run without a serial port

    ser = serial.Serial()
    ser.port = port
    ser.baudrate = baudrate
    ser.timeout = 0.1
    ser.write_timeout = 1.0
    # On the Maix Dock these lines drive RESET and BOOT. Opening the port still resets
    # the board once; the device then announces itself with a "boot" frame.
    ser.dtr = False
    ser.rts = False
    ser.open()
    return ser


class SerialLink:
    def __init__(
        self,
        port: str,
        *,
        baudrate: int = 115200,
        on_button: Callable[[], None] | None = None,
        serial_factory: Callable[[], Any] | None = None,
        ack_timeout: float = 1.5,
        retries: int = 3,
        reopen_delay: float = 2.0,
    ) -> None:
        self._factory = serial_factory or (lambda: _open_serial(port, baudrate))
        self._on_button = on_button
        self._on_scan: Callable[[str], None] | None = None
        self._ack_timeout = ack_timeout
        self._retries = retries
        self._reopen_delay = reopen_delay

        self._ser: Any = None
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        self._write_lock = threading.Lock()
        self._send_lock = threading.Lock()   # one request in flight at a time
        self._waiters: dict[int, _Waiter] = {}
        self._seq = 0
        self._last_btn_seq: int | None = None
        self._last_scan_seq: int | None = None

        self.connected = False               # handshake done and the last send was acknowledged
        self.device: dict = {}
        self.last_seen: float | None = None  # time.time() of the last intact frame
        self.port_open = False

    # ---- lifecycle ----------------------------------------------------------

    def set_button_handler(self, handler: Callable[[], None]) -> None:
        """The handler runs on the reader thread, so it must return quickly."""
        self._on_button = handler

    def set_scan_handler(self, handler: Callable[[str], None]) -> None:
        """Called with the text of a QR code the terminal's camera read. Runs on the reader thread."""
        self._on_scan = handler

    def start(self) -> None:
        self._thread = threading.Thread(target=self._reader, name="serial-link", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stop.set()
        if self._thread:
            self._thread.join(timeout=3)
        self._close_port()

    # ---- sending ------------------------------------------------------------

    def handshake(self) -> bool:
        """Starts a session. Must succeed before send() does anything."""
        reply = self._request({"t": "hello", "v": protocol.PROTO_VERSION}, retries=2)
        if reply is None or reply.get("t") != "hello":
            self.connected = False
            return False
        self.device = {k: reply.get(k) for k in ("id", "fw", "v", "cam")}
        self._last_btn_seq = None
        self._last_scan_seq = None
        self.connected = True
        log.info("terminal connected: id=%s fw=%s", self.device.get("id"), self.device.get("fw"))
        return True

    def send(self, msg: dict) -> bool:
        """Delivers one message. False means the device did not acknowledge it."""
        if not self.connected:
            return False
        if self._request(msg, retries=self._retries) is None:
            log.warning("terminal stopped acknowledging (%s)", msg.get("t"))
            self.connected = False
            return False
        return True

    def screen_check(self) -> dict | None:
        """Asks the device what is on its screen; it decodes the QR code from its own frame buffer."""
        return self._request({"t": "dbg"}, retries=1, timeout=8.0)

    def _request(self, msg: dict, retries: int, timeout: float | None = None) -> dict | None:
        with self._send_lock:
            self._seq += 1
            seq = self._seq
            frame = protocol.encode({**msg, "s": seq})
            waiter = _Waiter()
            self._waiters[seq] = waiter
            try:
                for _ in range(retries):
                    if not self._write(frame):
                        time.sleep(0.2)
                        continue
                    if waiter.event.wait(timeout or self._ack_timeout):
                        return waiter.reply
                return None
            finally:
                self._waiters.pop(seq, None)

    def _write(self, frame: bytes) -> bool:
        ser = self._ser
        if ser is None:
            return False
        try:
            with self._write_lock:
                ser.write(frame)
            return True
        except Exception as exc:  # the port vanished (cable pulled, board reset)
            log.warning("serial write failed: %s", exc)
            self._close_port()
            return False

    # ---- receiving ----------------------------------------------------------

    def _reader(self) -> None:
        buf = b""
        while not self._stop.is_set():
            if self._ser is None:
                try:
                    self._ser = self._factory()
                    self.port_open = True
                    buf = b""
                    log.info("serial port open")
                except Exception as exc:
                    log.warning("cannot open serial port: %s", exc)
                    self._stop.wait(self._reopen_delay)
                    continue
            try:
                chunk = self._ser.read(256)
            except Exception as exc:
                log.warning("serial read failed: %s", exc)
                self._close_port()
                continue
            if not chunk:
                continue
            buf += chunk
            while True:
                i = buf.find(b"\n")
                if i < 0:
                    break
                line, buf = buf[:i], buf[i + 1:]
                self._on_line(line)
            if len(buf) > 8192:
                buf = b""

    def _on_line(self, line: bytes) -> None:
        msg = protocol.decode(line)
        if msg is None:
            text = line.decode("ascii", "replace").strip()
            if text:
                log.debug("device: %s", text)
            return
        self.last_seen = time.time()
        kind = msg.get("t")
        if kind in ("ack", "hello", "dbg"):
            waiter = self._waiters.get(msg.get("s"))
            if waiter is not None:
                waiter.reply = msg
                waiter.event.set()
        elif kind == "btn":
            self._write(protocol.encode({"t": "ack", "s": msg.get("s")}))
            if msg.get("s") != self._last_btn_seq:      # a repeat means our ack was lost
                self._last_btn_seq = msg.get("s")
                if self._on_button is not None:
                    self._on_button()
        elif kind == "scan":
            # The camera read a QR code. Same delivery rules as the button: acknowledged, and
            # resent by the device until it is, so a repeated sequence number is dropped.
            self._write(protocol.encode({"t": "ack", "s": msg.get("s")}))
            if msg.get("s") != self._last_scan_seq:
                self._last_scan_seq = msg.get("s")
                if self._on_scan is not None and isinstance(msg.get("c"), str):
                    self._on_scan(msg["c"])
        elif kind == "boot":
            # The device (re)started and has forgotten its screen: a new session is needed.
            if self.connected:
                log.info("terminal restarted")
            self.connected = False

    def _close_port(self) -> None:
        ser, self._ser = self._ser, None
        self.port_open = False
        self.connected = False
        if ser is not None:
            try:
                ser.close()
            except Exception:
                pass
