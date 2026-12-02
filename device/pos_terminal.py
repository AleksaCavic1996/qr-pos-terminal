"""QR POS terminal, device side (MaixPy / MicroPython on a Sipeed Maix Dock, K210).

The board is a dumb terminal: it shows what the gateway tells it to show and reports
button presses and the customer codes its camera reads. It talks to the gateway over the USB serial port, which is also the
MicroPython REPL port, so every protocol line carries a marker and a checksum and
everything else on the wire (boot banner, driver logs) is ignored by the other side.

Frame:  @@<json>*<crc32 of json, 8 hex digits>\n      (see docs/protocol.md)
"""
import gc
import time

try:
    import sensor
except ImportError:      # a board without the camera driver still works as a display
    sensor = None

import image
import lcd
import machine
import ubinascii
import ujson
from fpioa_manager import fm
from machine import UART
from Maix import GPIO

PROTO = 1
FW = "0.2.0"

LINK_TIMEOUT_MS = 10000   # no valid frame for this long: show "no link"
BOOT_ANNOUNCE_MS = 2000   # how often an unlinked device announces itself
BTN_PIN = 16              # BOOT key on the Dock, reads 0 while pressed
BTN_DEBOUNCE_MS = 40
BTN_RESEND_MS = 500
BTN_MAX_TRIES = 6
MAX_LINE = 2048

# Customer codes: while a payment's QR code is on the screen, the camera looks for a code the
# customer shows from a phone. Only codes with this prefix are reported; any other QR code in
# view is ignored. The same code is not reported again for a few seconds.
CODE_PREFIX = "QRPOS-C:"
SCAN_REPEAT_MS = 4000

W = 320
H = 240
QR_AREA = 208             # left part of the screen, the rest is the text column
TEXT_X = 212
CHAR_W = 8                # font cell width at scale 1

WHITE = (255, 255, 255)
BLACK = (0, 0, 0)
GREY = (90, 90, 90)

# kind -> (background, title)
KINDS = {
    "boot": ((0, 40, 90), "QR POS"),
    "idle": ((0, 40, 90), "SPREMAN"),
    "paid": ((0, 130, 60), "PLACENO"),
    "expired": ((200, 110, 0), "ISTEKLO"),
    "cancelled": ((90, 90, 90), "OTKAZANO"),
    "error": ((170, 0, 0), "GRESKA"),
    "offline": ((170, 0, 0), "NEMA VEZE"),
}


def encode(msg):
    body = ujson.dumps(msg)
    return "@@%s*%08x\n" % (body, ubinascii.crc32(body.encode()) & 0xFFFFFFFF)


def decode(line):
    """Returns the message dict, or None for anything that is not an intact frame."""
    if not line.startswith(b"@@"):
        return None
    star = line.rfind(b"*")
    if star < 2:
        return None
    body = line[2:star]
    try:
        if int(line[star + 1:], 16) != (ubinascii.crc32(body) & 0xFFFFFFFF):
            return None
        msg = ujson.loads(body)
    except Exception:
        return None
    return msg if isinstance(msg, dict) else None


class Terminal:
    def __init__(self):
        self.uart = UART.repl_uart()
        self.buf = b""
        self.img = image.Image()
        self.device_id = ubinascii.hexlify(machine.unique_id())[:12].decode()

        fm.register(BTN_PIN, fm.fpioa.GPIOHS1, force=True)
        self.key = GPIO(GPIO.GPIOHS1, GPIO.IN, GPIO.PULL_UP)
        self.btn_low_since = None
        self.btn_reported = False

        now = time.ticks_ms()
        self.linked = False
        self.last_rx = now
        self.next_announce = now
        self.last_seq = None      # last gateway sequence number handled
        self.ev_seq = 0
        self.pending_ev = None    # button event waiting for the gateway's ack
        self.pending_scan = None  # customer code waiting for the gateway's ack
        self.last_code = None
        self.last_code_at = now
        self.camera = False

        self.screen = "boot"
        self.deadline = None      # ticks when the shown payment expires
        self.shown_left = None

    # ---- wire -------------------------------------------------------------

    def send(self, msg):
        self.uart.write(encode(msg))

    def poll_rx(self):
        if not self.uart.any():
            return
        data = self.uart.read()
        if not data:
            return
        self.buf += data
        while True:
            i = self.buf.find(b"\n")
            if i < 0:
                break
            line = self.buf[:i].strip()
            self.buf = self.buf[i + 1:]
            if line:
                self.on_line(line)
        if len(self.buf) > MAX_LINE:
            self.buf = b""

    def on_line(self, line):
        msg = decode(line)
        if msg is None:
            return
        self.last_rx = time.ticks_ms()
        t = msg.get("t")
        seq = msg.get("s")

        if t == "ack":
            if self.pending_ev and self.pending_ev["s"] == seq:
                self.pending_ev = None
            if self.pending_scan and self.pending_scan["s"] == seq:
                self.pending_scan = None
            return

        if t == "hello":
            # A hello starts a new session: the gateway may have restarted its numbering.
            self.linked = True
            self.last_seq = None
            self.send({"t": "hello", "s": seq, "v": PROTO, "fw": FW, "id": self.device_id,
                       "scr": self.screen, "cam": self.camera})
            return

        if t == "dbg":
            # Diagnostic: decode the QR code from our own frame buffer, so the gateway can
            # check what is on the screen without anyone looking at it.
            try:
                found = [c.payload() for c in self.img.find_qrcodes()]
            except Exception as e:
                found = ["error: %s" % e]
            self.send({"t": "dbg", "s": seq, "scr": self.screen, "qr": found,
                       "mem": gc.mem_free()})
            return

        if not self.linked:
            # Not acknowledged, so the gateway notices and starts over with a hello.
            return

        self.send({"t": "ack", "s": seq})
        if seq == self.last_seq:
            return   # a retry of something already handled: our ack was lost
        self.last_seq = seq

        if t == "qr":
            self.show_qr(msg)
        elif t == "st":
            self.show_status(msg.get("k", "error"), msg.get("l", []))
        elif t == "exit":
            raise SystemExit
        # "ping" needs nothing beyond the ack

    # ---- screens ----------------------------------------------------------

    def text_centered(self, y, text, scale, color=WHITE):
        x = (W - len(text) * CHAR_W * scale) // 2
        self.img.draw_string(max(0, x), y, text, color=color, scale=scale)

    def show_status(self, kind, lines):
        bg, title = KINDS.get(kind, KINDS["error"])
        self.img.draw_rectangle(0, 0, W, H, color=bg, fill=True)
        self.text_centered(60, title, 3)
        y = 130
        for line in lines[:3]:
            self.text_centered(y, str(line)[:20], 2)
            y += 30
        lcd.display(self.img)
        self.screen = kind
        self.deadline = None
        gc.collect()

    def show_qr(self, msg):
        try:
            n = int(msg["n"])
            bits = ubinascii.a2b_base64(msg["d"])
            m = QR_AREA // (n + 4)          # leave a quiet zone of two modules per side
            if m < 2 or len(bits) * 8 < n * n:
                raise ValueError("qr does not fit")
        except Exception:
            self.show_status("error", ["Neispravan QR"])
            return

        img = self.img
        img.draw_rectangle(0, 0, W, H, color=WHITE, fill=True)
        size = m * n
        ox = (QR_AREA - size) // 2
        oy = (H - size) // 2
        # Draw each horizontal run of dark modules as one rectangle.
        for y in range(n):
            base = y * n
            x = 0
            while x < n:
                i = base + x
                if bits[i >> 3] & (0x80 >> (i & 7)):
                    x0 = x
                    x += 1
                    while x < n:
                        i = base + x
                        if not bits[i >> 3] & (0x80 >> (i & 7)):
                            break
                        x += 1
                    img.draw_rectangle(ox + x0 * m, oy + y * m, (x - x0) * m, m,
                                       color=BLACK, fill=True)
                else:
                    x += 1

        amount = str(msg.get("amt", ""))
        img.draw_string(TEXT_X, 24, "IZNOS", color=GREY, scale=1)
        scale = 2 if len(amount) * CHAR_W * 2 <= W - TEXT_X else 1
        img.draw_string(TEXT_X, 42, amount, color=BLACK, scale=scale)
        img.draw_string(TEXT_X, 76, str(msg.get("cur", "")), color=BLACK, scale=2)
        img.draw_string(TEXT_X, 116, "Ref " + str(msg.get("ref", "")), color=GREY, scale=1)
        if self.camera:
            img.draw_string(TEXT_X, 130, "ili svoj kod", color=GREY, scale=1)
        img.draw_string(TEXT_X, 196, "Dugme:", color=GREY, scale=1)
        img.draw_string(TEXT_X, 210, "otkazi", color=GREY, scale=1)

        self.screen = "qr"
        self.deadline = time.ticks_add(time.ticks_ms(), int(msg.get("ttl", 0)) * 1000)
        self.shown_left = None
        self.update_countdown()
        gc.collect()

    def update_countdown(self):
        if self.deadline is None:
            return
        left = time.ticks_diff(self.deadline, time.ticks_ms()) // 1000
        if left < 0:
            left = 0     # the server decides when it is expired; we only stop counting
        if left == self.shown_left:
            return
        self.shown_left = left
        self.img.draw_rectangle(TEXT_X, 144, W - TEXT_X, 34, color=WHITE, fill=True)
        self.img.draw_string(TEXT_X, 148, "%d s" % left, color=BLACK, scale=2)
        lcd.display(self.img)

    # ---- button -----------------------------------------------------------

    def poll_button(self, now):
        if self.key.value() == 0:
            if self.btn_low_since is None:
                self.btn_low_since = now
            elif (not self.btn_reported
                  and time.ticks_diff(now, self.btn_low_since) >= BTN_DEBOUNCE_MS):
                self.btn_reported = True
                if self.linked:
                    self.ev_seq += 1
                    self.pending_ev = {"s": self.ev_seq, "tries": 0, "next": now}
        else:
            self.btn_low_since = None
            self.btn_reported = False

        ev = self.pending_ev
        if ev and time.ticks_diff(now, ev["next"]) >= 0:
            if ev["tries"] >= BTN_MAX_TRIES:
                self.pending_ev = None
            else:
                ev["tries"] += 1
                ev["next"] = time.ticks_add(now, BTN_RESEND_MS)
                self.send({"t": "btn", "s": ev["s"]})

    # ---- camera -----------------------------------------------------------

    def init_camera(self):
        if sensor is None:
            return
        try:
            sensor.reset()
            sensor.set_pixformat(sensor.GRAYSCALE)   # QR decoding needs no colour, and it halves memory
            sensor.set_framesize(sensor.QVGA)
            sensor.run(1)
            sensor.skip_frames(10)
            self.camera = True
        except Exception as e:
            print("camera not available:", e)

    def poll_camera(self, now):
        """One frame per call, only while a payment's QR code is shown. Decoding takes up to about
        150 ms, so the loop slows down while scanning; the serial port and the button still get
        their turn between frames."""
        if not self.camera or self.screen != "qr" or not self.linked:
            return
        try:
            codes = sensor.snapshot().find_qrcodes()
        except Exception:
            return
        for c in codes:
            text = c.payload()
            if not text.startswith(CODE_PREFIX):
                continue
            if text == self.last_code and time.ticks_diff(now, self.last_code_at) < SCAN_REPEAT_MS:
                continue
            self.last_code = text
            self.last_code_at = now
            self.ev_seq += 1
            self.pending_scan = {"s": self.ev_seq, "c": text, "tries": 0, "next": now}
            # Feedback at once; the gateway's answer (paid, or why not) replaces this screen.
            self.img.draw_rectangle(TEXT_X, 180, W - TEXT_X, 12, color=WHITE, fill=True)
            self.img.draw_string(TEXT_X, 180, "Proveravam...", color=BLACK, scale=1)
            lcd.display(self.img)
            break

    def resend_scan(self, now):
        ev = self.pending_scan
        if ev and time.ticks_diff(now, ev["next"]) >= 0:
            if ev["tries"] >= BTN_MAX_TRIES:
                self.pending_scan = None
            else:
                ev["tries"] += 1
                ev["next"] = time.ticks_add(now, BTN_RESEND_MS)
                self.send({"t": "scan", "s": ev["s"], "c": ev["c"]})

    # ---- link supervision -------------------------------------------------

    def poll_link(self, now):
        if self.linked:
            if time.ticks_diff(now, self.last_rx) > LINK_TIMEOUT_MS:
                self.linked = False
                self.pending_ev = None
                self.pending_scan = None
                self.show_status("offline", ["Posrednik ne odgovara"])
                self.next_announce = now
        elif time.ticks_diff(now, self.next_announce) >= 0:
            self.next_announce = time.ticks_add(now, BOOT_ANNOUNCE_MS)
            self.send({"t": "boot", "v": PROTO, "fw": FW, "id": self.device_id})

    def run(self):
        lcd.init()
        self.show_status("boot", ["Cekam posrednik..."])
        self.init_camera()
        while True:
            self.poll_rx()
            now = time.ticks_ms()
            self.poll_button(now)
            self.poll_camera(now)
            self.resend_scan(now)
            self.poll_link(now)
            self.update_countdown()
            time.sleep_ms(5)


def run():
    try:
        Terminal().run()
    except (KeyboardInterrupt, SystemExit):
        print("pos_terminal stopped, REPL is free")
