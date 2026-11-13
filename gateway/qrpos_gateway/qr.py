"""Turns text into the QR module matrix the device draws.

The board cannot afford a QR encoder (memory) and the serial link is slow, so the
gateway encodes and ships only the modules: one bit each, row by row, most significant
bit first, base64 encoded. A 41x41 code is 211 bytes on the wire.
"""
from __future__ import annotations

import base64

import segno

# The device draws at least 2 pixels per module in a 208 pixel wide area with a quiet zone.
MAX_MODULES = 100


def matrix_from_text(text: str, error: str = "m") -> list[list[bool]]:
    code = segno.make(text, error=error, micro=False, boost_error=False)
    return [[bool(cell) for cell in row] for row in code.matrix]


def pack(matrix: list[list[bool]]) -> tuple[int, bytes]:
    n = len(matrix)
    if n == 0 or any(len(row) != n for row in matrix):
        raise ValueError("QR matrix must be square")
    out = bytearray((n * n + 7) // 8)
    for y, row in enumerate(matrix):
        for x, dark in enumerate(row):
            if dark:
                i = y * n + x
                out[i >> 3] |= 0x80 >> (i & 7)
    return n, bytes(out)


def qr_fields(text: str) -> dict:
    """The "n" and "d" fields of a qr message."""
    n, bits = pack(matrix_from_text(text))
    if n > MAX_MODULES:
        raise ValueError(f"QR code with {n} modules per side does not fit the screen")
    return {"n": n, "d": base64.b64encode(bits).decode("ascii")}
