"""An in-memory stand-in for the serial port with a scripted terminal on the other end."""
from __future__ import annotations

import queue

from qrpos_gateway import protocol


class FakeDevice:
    """Behaves like device/pos_terminal.py at the protocol level."""

    def __init__(self) -> None:
        self._to_gateway: queue.Queue[bytes] = queue.Queue()
        self.handled: list[dict] = []      # messages acted on (duplicates excluded)
        self.received: list[dict] = []     # every intact frame, duplicates included
        self.drop_acks = 0                 # swallow this many acknowledgements
        self.silent = False                # answer nothing at all
        self.linked = False
        self._last_seq = None
        self.closed = False

    # ---- serial port interface ------------------------------------------------

    def read(self, size: int) -> bytes:
        try:
            return self._to_gateway.get(timeout=0.02)
        except queue.Empty:
            return b""

    def write(self, data: bytes) -> None:
        for line in data.split(b"\n"):
            msg = protocol.decode(line)
            if msg is not None:
                self._on_frame(msg)

    def close(self) -> None:
        self.closed = True

    # ---- device behaviour -----------------------------------------------------

    def emit(self, msg: dict) -> None:
        self._to_gateway.put(protocol.encode(msg))

    def emit_raw(self, data: bytes) -> None:
        self._to_gateway.put(data)

    def _on_frame(self, msg: dict) -> None:
        self.received.append(msg)
        if self.silent or msg["t"] == "ack":
            return
        if msg["t"] == "hello":
            self.linked = True
            self._last_seq = None
            self.emit({"t": "hello", "s": msg["s"], "v": 1, "fw": "test", "id": "fake"})
            return
        if not self.linked:
            return
        if self.drop_acks > 0:
            self.drop_acks -= 1
        else:
            self.emit({"t": "ack", "s": msg["s"]})
        if msg["s"] != self._last_seq:
            self._last_seq = msg["s"]
            self.handled.append(msg)
