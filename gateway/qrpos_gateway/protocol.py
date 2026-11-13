"""Wire format shared with the device (device/pos_terminal.py).

One frame per line:  @@<json>*<crc32 of the json bytes, 8 hex digits>\\n

The serial port doubles as the board's MicroPython console, so boot banners and driver
logs travel on the same wire. The marker tells frames apart from that noise and the
checksum rejects lines damaged in transit; the receiver simply ignores both.
"""
from __future__ import annotations

import json
import zlib

PROTO_VERSION = 1
PREFIX = b"@@"


def encode(msg: dict) -> bytes:
    body = json.dumps(msg, separators=(",", ":"), ensure_ascii=True).encode("ascii")
    return PREFIX + body + b"*" + f"{zlib.crc32(body):08x}".encode("ascii") + b"\n"


def decode(line: bytes) -> dict | None:
    """Returns the message, or None for anything that is not an intact frame."""
    line = line.strip()
    if not line.startswith(PREFIX):
        return None
    star = line.rfind(b"*")
    if star < len(PREFIX):
        return None
    body = line[len(PREFIX):star]
    try:
        if int(line[star + 1:], 16) != zlib.crc32(body):
            return None
        msg = json.loads(body)
    except ValueError:
        return None
    return msg if isinstance(msg, dict) else None
