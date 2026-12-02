# Serial protocol (gateway ⇄ terminal)

Transport: the board's USB serial port, 115200 8N1. The same port is the MicroPython console,
so boot banners and driver logs share the wire with the protocol.

## Frame

```
@@<json>*<crc32>\n
```

- `@@` marks a protocol line; anything else on the wire is console noise and is ignored.
- `<json>` is one JSON object, ASCII only.
- `<crc32>` is the CRC-32 of the JSON bytes as 8 lowercase hex digits. A line whose checksum
  does not match is ignored, exactly like noise.

Every message has a type `t`. Messages that need delivery carry a sequence number `s`.

## Delivery

- The sender repeats a message until it gets `{"t":"ack","s":<same s>}` (gateway: 3 tries,
  1.5 s apart; device events `btn` and `scan`: 6 tries, 0.5 s apart).
- The receiver acknowledges every intact message, but acts only once per sequence number.
  A repeat therefore means "your acknowledgement was lost" and causes no second action.
- If the gateway runs out of tries it drops the session and starts again with `hello`.

## Gateway → terminal

| `t` | Fields | Meaning |
|---|---|---|
| `hello` | `v` | Starts a session. The terminal answers with its own `hello` (`v`, `fw`, `id`, `scr`, `cam`: whether the camera works) instead of an ack and forgets the previous sequence number. |
| `qr` | `n`, `d`, `amt`, `cur`, `ref`, `ttl` | Show a payment. `n` is the modules per side, `d` the modules as bits (row by row, most significant bit first) in base64. `ttl` is the seconds left; the terminal only counts down, it never decides that a payment expired. |
| `st` | `k`, `l` | Show a status screen. `k` is `idle`, `paid`, `expired`, `cancelled` or `error`; `l` is up to three text lines. |
| `ping` | | Keep-alive. The terminal shows "no link" after 10 s without an intact frame. |
| `dbg` | | Diagnostic. The terminal decodes the QR code from its own frame buffer and answers `dbg` with `scr`, `qr` and `mem`. |
| `exit` | | Stops the terminal program and frees the console (used by `tools/deploy_device.py`). |

## Terminal → gateway

| `t` | Fields | Meaning |
|---|---|---|
| `boot` | `v`, `fw`, `id` | Sent every 2 s while there is no session: after power-up, a reset, or a lost link. |
| `btn` | | The button was pressed. What it means is the gateway's decision (today: cancel the shown payment). |
| `scan` | `c` | The camera read a customer's code while a payment was on the screen. `c` is the text of the QR code; only codes starting with `QRPOS-C:` are sent, and the same code is not sent again for 4 s. The gateway pays the shown payment with it, and answers with the next screen (paid, or why not). |
| `ack` | | Acknowledges the message with the same `s`. |

## Why the QR code travels as modules

The board has about 500 KB of Python heap and a slow link. Encoding a QR code on it would cost
memory it needs for the screen buffer, and sending a picture would take seconds. The gateway
encodes the text and sends one bit per module: a 41×41 code is 211 bytes.
