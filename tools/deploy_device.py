"""Copies device/*.py to the board's flash over the serial port and restarts it.

    python tools/deploy_device.py [--port COM4]

Uses the MicroPython raw REPL (Ctrl-A), so it needs nothing installed on the board.
Needs pyserial; the gateway's virtual environment has it.
"""
from __future__ import annotations

import argparse
import sys
import time
import zlib
from pathlib import Path

import serial

DEVICE_DIR = Path(__file__).resolve().parent.parent / "device"


def read_until(ser: serial.Serial, marker: bytes, timeout: float) -> bytes:
    data = b""
    end = time.time() + timeout
    while time.time() < end:
        data += ser.read(256)
        if marker in data:
            return data
    raise TimeoutError(f"no {marker!r} from the board, got: {data[-200:]!r}")


def raw_exec(ser: serial.Serial, code: str, timeout: float = 10.0) -> str:
    payload = code.encode("utf-8")
    for i in range(0, len(payload), 128):      # no flow control on this port: go gently
        ser.write(payload[i:i + 128])
        time.sleep(0.02)
    ser.write(b"\x04")
    data = read_until(ser, b"\x04>", timeout)
    if not data.startswith(b"OK"):
        data = data[data.find(b"OK"):]
    out, _, err = data[2:-2].partition(b"\x04")
    if err.strip():
        raise RuntimeError(err.decode("utf-8", "replace"))
    return out.decode("utf-8", "replace")


def enter_raw_repl(ser: serial.Serial) -> None:
    time.sleep(3.0)                            # opening the port resets the board
    # A newline first: a gateway that was killed mid-frame leaves half a line in the board's
    # buffer, and our first frame would be glued to it and ignored.
    ser.write(b"\n")
    time.sleep(0.2)
    # Stop the terminal program if it is running. It reads the port itself, so Ctrl-C does
    # not reach the interpreter: open a session and send the protocol's exit message.
    for body in (b'{"t":"hello","s":1,"v":1}', b'{"t":"exit","s":2}'):
        ser.write(b"@@" + body + b"*" + f"{zlib.crc32(body):08x}".encode() + b"\n")
        time.sleep(0.4)
    ser.write(b"\r\x03\x03")
    time.sleep(0.5)
    ser.reset_input_buffer()
    ser.write(b"\r\x01")
    read_until(ser, b"raw REPL; CTRL-B to exit\r\n>", 5)


def put_file(ser: serial.Serial, source: Path, target: str) -> None:
    data = source.read_bytes().replace(b"\r\n", b"\n")
    raw_exec(ser, f"f = open({target!r}, 'wb')")
    for i in range(0, len(data), 256):
        raw_exec(ser, f"f.write({data[i:i + 256]!r})")
    raw_exec(ser, "f.close()")
    size = raw_exec(ser, f"import os\nprint(os.stat({target!r})[6])").strip()
    if int(size) != len(data):
        raise RuntimeError(f"{target}: wrote {len(data)} bytes, the board has {size}")
    print(f"  {source.name} -> {target} ({len(data)} bytes)")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--port", default="COM4")
    args = parser.parse_args()

    ser = serial.Serial()
    ser.port = args.port
    ser.baudrate = 115200
    ser.timeout = 0.2
    ser.dtr = False
    ser.rts = False
    ser.open()
    try:
        enter_raw_repl(ser)
        # main.py goes last: if anything before it fails, the old program still boots.
        files = sorted(DEVICE_DIR.glob("*.py"), key=lambda p: (p.name == "main.py", p.name))
        for source in files:
            put_file(ser, source, "/flash/" + source.name)
        print("restarting the board")
        ser.write(b"import machine\nmachine.reset()\n\x04")
        time.sleep(0.5)
    finally:
        ser.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
