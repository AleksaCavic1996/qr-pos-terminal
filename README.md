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
| `src/QrPos.Api` | Payment API: payment lifecycle, expiry, idempotency, signed QR tokens | .NET 10, PostgreSQL |
| `tests/` | API and domain tests | xUnit v3, Testcontainers |
| `docs/` | Serial protocol and design notes | |

```
cashier page ──HTTP──▶ payment API ◀──HTTP (HMAC signed)── gateway ◀──USB serial──▶ terminal
                           ▲
customer phone ──HTTP──────┘   (opens the link from the QR code)
```

## Why a gateway

The board's Wi-Fi chip cannot do TLS and, on this unit, does not work at all, so the terminal
never talks to the internet itself. It speaks a small framed protocol over its USB serial port
([docs/protocol.md](docs/protocol.md)) and the gateway on the PC does everything that needs a
network: signing requests, retries, and remembering a cancellation until the API is reachable.

## Status

Work in progress. Phases 0-3 (device, protocol, API, gateway) run locally; the web pages,
webhooks, CI and the Azure deployment come next.

## Running locally

Requirements: .NET SDK 10, Python 3.12+, Docker Desktop, the board on a USB port.

```powershell
# 1. Database
Copy-Item .env.example .env        # then fill in the values
docker compose up -d

# 2. API (http://localhost:5080)
dotnet run --project src/QrPos.Api

# 3. Gateway
cd gateway
python -m venv .venv
.venv\Scripts\pip install -e ".[dev]"
.venv\Scripts\python ..\tools\deploy_device.py --port COM4     # copy the firmware to the board
.venv\Scripts\python -m qrpos_gateway                          # reads gateway/.env
```

Tests:

```powershell
dotnet test                       # API tests start PostgreSQL in Docker
cd gateway; .venv\Scripts\python -m pytest
```

A demo of the terminal without any backend: `python -m qrpos_gateway.demo --port COM4`.
