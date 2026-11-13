"""Phase 1 demo: drives the terminal without any backend.

    python -m qrpos_gateway.demo --port COM4

Shows a QR code for a made-up payment and waits for the button on the board.
"""
from __future__ import annotations

import argparse
import logging
import sys
import threading
import time

from .link import SerialLink
from .qr import qr_fields


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--port", default="COM4")
    parser.add_argument("--text", default="https://example.invalid/p/DEMO-0001-not-a-real-payment")
    parser.add_argument("--amount", default="450.00")
    parser.add_argument("--wait", type=int, default=30, help="seconds to wait for the button")
    args = parser.parse_args()
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(name)s %(message)s")

    pressed = threading.Event()
    link = SerialLink(args.port, on_button=pressed.set)
    link.start()
    try:
        deadline = time.time() + 20
        while not link.handshake():
            if time.time() > deadline:
                print("FAIL: the terminal did not answer the handshake")
                return 1
            time.sleep(0.5)
        print(f"OK handshake: {link.device}")

        ok = link.send({"t": "st", "k": "idle", "l": ["Demo bez servera"]})
        print(f"{'OK' if ok else 'FAIL'} idle screen")
        time.sleep(1.5)

        started = time.time()
        ok = link.send({"t": "qr", **qr_fields(args.text), "amt": args.amount, "cur": "RSD",
                        "ref": "DEMO01", "ttl": args.wait})
        print(f"{'OK' if ok else 'FAIL'} qr screen ({time.time() - started:.2f} s to acknowledge)")
        if not ok:
            return 1
        check = link.screen_check()
        if check is None:
            print("FAIL: no answer to the screen check")
        else:
            verdict = "OK" if check.get("qr") == [args.text] else "FAIL"
            print(f"{verdict} screen check: the device reads back {check.get('qr')} "
                  f"(free memory {check.get('mem')})")

        print(f"Press the BOOT button on the board within {args.wait} s ...")
        while time.time() - started < args.wait and not pressed.is_set():
            if not link.send({"t": "ping"}):
                print("FAIL: lost the terminal")
                return 1
            pressed.wait(1.0)

        if pressed.is_set():
            print("OK button press received")
            link.send({"t": "st", "k": "cancelled", "l": ["Dugme pritisnuto"]})
        else:
            print("no button press (timeout)")
            link.send({"t": "st", "k": "expired", "l": ["Vreme je isteklo"]})
        time.sleep(2)
        link.send({"t": "st", "k": "idle", "l": ["Demo zavrsen"]})
        return 0
    finally:
        link.stop()


if __name__ == "__main__":
    sys.exit(main())
