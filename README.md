# QR POS Terminal

A small point-of-sale system built around a real device: a Sipeed Maix Dock (K210, MicroPython)
shows a QR code for a payment, the customer scans it with a phone and confirms, and the terminal
shows the outcome.

**The payments are simulated.** No real money moves, the QR format is this project's own, and
nothing here talks to a bank or a payment scheme.

## Parts

| Folder | What | Stack |
|---|---|---|
| `device/` | Terminal firmware: draws the QR code and status screens, reports the button | MicroPython (MaixPy) |
| `gateway/` | Local gateway between the terminal (USB serial) and the API (HTTP) | Python, FastAPI |
| `src/QrPos.Api` | Payment API: payment lifecycle, expiry, idempotency, signed QR tokens, webhook outbox | .NET 10, PostgreSQL |
| `web/` | Cashier page and the customer's payment page | TypeScript, React, Vite |
| `tests/` | API and domain tests | xUnit v3, Testcontainers |
| `docs/` | Serial protocol | |

```
cashier page ──HTTP (JWT)──▶ payment API ◀──HTTP (HMAC signed)── gateway ◀──USB serial──▶ terminal
                                ▲    │
customer phone ──HTTP───────────┘    └──signed webhooks──▶ azure-webhook-processor
(opens the link from the QR code)
```

## How a payment works

1. The cashier enters an amount. The API creates a payment in state `Pending` with a two-minute
   deadline and returns a link with a signed token.
2. The gateway polls the API, sees the pending payment and sends the QR code to the terminal.
3. The customer scans the code, checks the amount and reference, and confirms.
4. The API moves the payment to `Paid` with one conditional `UPDATE`; a second confirmation, a late
   one, or one racing with a cancellation finds nothing to update and is refused.
5. The terminal and the cashier page show the outcome. The same statement that changed the payment
   wrote an event to the outbox, and the dispatcher delivers it to the webhook receiver.

A payment ends in exactly one of `Paid`, `Expired` or `Cancelled` and never changes again.

## Why a gateway

The board's Wi-Fi chip cannot do TLS and, on this unit, does not work at all, so the terminal
never talks to the internet itself. It speaks a small framed protocol over its USB serial port
([docs/protocol.md](docs/protocol.md)) and the gateway on the PC does everything that needs a
network: signing requests, retries, and remembering a cancellation until the API is reachable.

## Status

Work in progress. Everything runs locally and is covered by tests; the Azure deployment comes next.

## Running locally

Requirements: .NET SDK 10, Python 3.12+, Node.js 22+, Docker Desktop, the board on a USB port.

```powershell
# Once
.\scripts\new-dev-env.ps1                       # creates .env with generated secrets
cd gateway; python -m venv .venv; .venv\Scripts\pip install -e ".[dev]"; cd ..
cd web; npm install; cd ..
gateway\.venv\Scripts\python tools\deploy_device.py --port COM4    # firmware to the board

# Every time, one window each
docker compose up -d                            # PostgreSQL on port 5433
.\scripts\run-api.ps1                           # API on http://localhost:5080
cd gateway; .venv\Scripts\python -m qrpos_gateway
cd web; npm run dev                             # pages on http://localhost:5173
```

Open `http://localhost:5173/` and sign in with `CASHIER_PASSWORD` from `.env`. To scan the code
with a phone, set `PAY_URL_BASE` in `.env` to this PC's address on the local network
(for example `http://192.168.0.10:5173/p/`) and restart the API.

## Tests

```powershell
dotnet test                                     # API tests start PostgreSQL in Docker
cd gateway; .venv\Scripts\python -m pytest
cd web; npm test
.\scripts\e2e-local.ps1                         # the whole flow on the real board
```

`e2e-local.ps1` creates and pays or cancels payments and, after each step, asks the terminal to
decode the QR code from its own frame buffer, so the screen is checked without anyone looking at it.

A demo of the terminal without any backend: `python -m qrpos_gateway.demo --port COM4`.
