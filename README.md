# QR POS Terminal

A small point-of-sale system built around a real device. A Sipeed Maix Dock (K210, MicroPython)
shows a QR code for a payment, the customer scans it with a phone and confirms, and the terminal
shows the outcome. It also works the other way round: the customer shows a one-time code from
the phone, and the terminal's camera reads it. The API runs on Azure and reports every payment, with signed webhooks, to
[azure-webhook-processor](https://github.com/AleksaCavic1996/azure-webhook-processor), the
project this one builds on.

**The payments are simulated.** No real money moves, the QR format is this project's own, and
nothing here talks to a bank or a payment scheme.

## In action

One payment of 8,774.00 RSD, reference `3S3XHQ`, on the Azure deployment.

The cashier enters the amount. The page follows the payment live and lists the recent ones:

<img src="docs/images/cashier.png" alt="Cashier page: keypad, the pending payment on the terminal, recent payments" width="720">

| 1. The terminal shows the QR code | 2. The customer's phone opens the link | 3. The terminal shows the outcome |
|---|---|---|
| <img src="docs/images/terminal-qr.jpg" alt="Terminal with the QR code, amount, reference and countdown" width="300"> | <img src="docs/images/phone-pay.jpg" alt="Customer's payment page on a phone with the amount, reference and Pay button" width="180"> | <img src="docs/images/terminal-paid.jpg" alt="Terminal showing PLACENO (paid) with the amount and reference" width="300"> |

The reference is shown on both screens, so the customer can check that the phone shows the
payment on the terminal in front of them. Between payments the terminal shows `SPREMAN` (ready);
the button on the board cancels the payment on the screen.

### The other way round: the terminal reads the customer's code

The customer opens `/kod` and gets a one-time code, valid for 60 seconds. While a payment is on
the screen, the terminal's camera looks for such a code, and reading it pays the payment.

| 1. The customer's code | 2. After the terminal read it | A forged code is refused |
|---|---|---|
| <img src="docs/images/phone-code.jpg" alt="Customer's phone showing a one-time QR code, valid 55 more seconds" width="180"> | <img src="docs/images/phone-code-paid.jpg" alt="Customer's phone: paid 858.00 RSD to Demo prodavnica" width="180"> | <img src="docs/images/terminal-code-refused.jpg" alt="Terminal showing GRESKA, Kod nije vazeci (the code is not valid)" width="300"> |

The cashier sees how each payment was paid (`kodom` = with the customer's code):

<img src="docs/images/cashier-code.png" alt="Cashier page: recent payments, two of them paid with the customer's code" width="640">

## Architecture

```mermaid
flowchart LR
    cashier([Cashier<br/>browser]) -- "HTTPS, JWT" --> api
    phone([Customer<br/>phone]) -- "HTTPS, link from the QR code" --> api
    cashier -. "pages" .-> swa
    phone -. "pages" .-> swa
    github([GitHub Actions]) -- "OIDC: migrate, new image, pages" --> qrpos

    subgraph desk [On the desk]
        terminal["Terminal<br/>Maix Dock, MicroPython<br/>screen, button, camera"]
        gateway["Gateway<br/>Python, FastAPI"]
        terminal <-- "USB serial<br/>framed, acknowledged" --> gateway
    end
    gateway -- "HTTPS, HMAC-signed requests" --> api

    subgraph qrpos [Azure: rg-qr-pos]
        swa["Static Web Apps<br/>cashier and customer pages"]
        api["Payment API<br/>Container App, scales to zero"]
        migrate["Migration job<br/>before each deployment"]
        background["Background job<br/>every 5 minutes"]
        vault["Key Vault<br/>API secrets"]
    end

    subgraph shared [Azure: rg-webhook-processor, shared]
        db[("PostgreSQL<br/>database qrpos<br/>no public endpoint")]
        receiver["Webhook processor<br/>API, Service Bus, worker"]
    end

    api -- "identity, rows only" --> db
    migrate -- "identity, schema" --> db
    background -- "identity" --> db
    api -- "signed webhooks<br/>from the outbox" --> receiver
    background -- "retries while<br/>the API sleeps" --> receiver
    vault -. "secrets via identity" .-> api
```

| Part | What | Stack |
|---|---|---|
| `device/` | Terminal firmware: draws the QR code and status screens, reports the button and the codes its camera reads | MicroPython (MaixPy) |
| `gateway/` | Runs on the PC next to the terminal; everything that needs a network | Python, FastAPI |
| `src/QrPos.Api` | Payment lifecycle, expiry, idempotency, signed QR tokens, webhook outbox | .NET 10, PostgreSQL |
| `web/` | Cashier page, the customer's payment page and the customer's own code | TypeScript, React, Vite |
| `infra/` | All Azure resources and the deployment scripts | Bicep, PowerShell |
| `tests/` | API and domain tests against a real PostgreSQL | xUnit v3, Testcontainers |
| `docs/` | The serial protocol | |

## How a payment works

1. The cashier enters an amount. The API creates a payment in state `Pending` with a two-minute
   deadline and returns a link that carries a signed token.
2. The gateway asks the API once a second what the terminal should show, sees the pending payment
   and sends the QR code to the terminal over USB.
3. The customer scans the code, checks the amount and the reference against the terminal, and
   confirms.
4. The API moves the payment to `Paid` with one conditional `UPDATE`. A second confirmation, a late
   one, or one racing with a cancellation finds nothing to update and is refused.
5. The terminal and the cashier page show the outcome. The same statement that changed the payment
   wrote an event to the outbox, and the dispatcher delivers it to the webhook processor.

A payment ends in exactly one of `Paid`, `Expired` or `Cancelled` and never changes again. The
cashier can cancel from the page, and the terminal's button cancels too.

Paying with the customer's code replaces steps 3 and 4: the camera reads the code, the terminal
sends it to the gateway, and the gateway asks the API, with a signed request, to pay the payment
on the screen with it.

## Design

**The terminal is a display, not the brain.** It has about 500 KB of memory for Python, no reliable
clock and, on this board, no working Wi-Fi. It only draws what it is told and reports the button;
every rule about payments lives in the API, where it is tested and changed without flashing.

**Why a gateway.** The board's Wi-Fi chip cannot do TLS and does not work on this unit, so the
terminal never talks to the internet. It speaks a small framed protocol over USB
([docs/protocol.md](docs/protocol.md)): every frame has a CRC and a sequence number, and is resent
until it is acknowledged. The gateway does everything that needs a network: it signs requests with
the terminal's secret, retries, and keeps a button press in a local SQLite outbox until the API has
it. A restarted board or gateway reconnects on its own.

**Correct under races, without locks held across calls.** Every state change is one SQL statement
whose `WHERE` states the precondition (still pending, deadline not passed). A unique partial index
allows one pending payment per terminal. Creating a payment takes an `Idempotency-Key`: a repeated
request returns the first payment, and the same key with a different amount is refused.

**Transactional outbox.** The statement that changes a payment also inserts its webhook event, so a
change and its event are stored together or not at all. The dispatcher claims due events with
`FOR UPDATE SKIP LOCKED` and a lease, sends them signed (HMAC-SHA256 over timestamp and body),
retries with backoff (5 s, 10 s, 20 s ... up to 10 minutes, 8 attempts), and does not retry a `4xx`.
Delivery is at least once; the receiver ignores an event id it has already processed.

**Customer codes are single-use by construction.** A code is an id and an expiry with a truncated
HMAC, like the payment link, but with its own version byte, so neither can pass for the other. The
statement that pays a payment with a code also inserts the code into a table whose primary key is
the code id, and only for a payment that really changed. A second use finds the row; two terminals
reading the same code at the same moment end with one payment and one unique-key violation. The
camera runs only while a payment is on the screen, reports only codes with the `QRPOS-C:` prefix,
and a refused code is explained on the terminal for three seconds before the QR code returns.

**Time comes from the caller.** The API never asks the database for the time, so tests move a fake
clock instead of waiting two minutes for a payment to expire.

## Azure

```powershell
az login
.\infra\deploy.ps1                 # infrastructure, migration, pages; -WhatIf only shows the changes
.\scripts\run-gateway-azure.ps1    # the gateway on this PC, against the API on Azure
```

| Resource | Purpose |
|---|---|
| Container App `ca-qrpos-api` | The API. Public HTTPS, scales to zero, one replica at most. |
| Container Apps job `job-qrpos-migrate` | Same image, command `migrate`. Runs before every rollout. |
| Container Apps job `job-qrpos-background` | Same image, command `background-pass`, every 5 minutes. |
| Static Web Apps (Free) | The pages, with SPA routing and security headers. |
| Key Vault | The API's secrets, generated on the first deployment and never typed. |
| Managed identities | `id-qrpos-api`, `id-qrpos-migrator`, `id-qrpos-deploy`. |
| *Shared:* PostgreSQL, Container Apps environment | From azure-webhook-processor (below). |

**Shared with the webhook processor.** The two projects share one PostgreSQL server and one
Container Apps environment. The server has no public endpoint and accepts only Microsoft Entra
sign-in, so the apps must run in the environment inside the same private network; and one
Burstable server is covered by the free offer where a second would not be. This project gets its
own database, `qrpos`. Everything it takes from the other resource group is in one file,
[infra/modules/shared.bicep](infra/modules/shared.bicep).

**Scale to zero, and the work that cannot sleep.** While the API runs, it expires overdue payments
and dispatches webhooks every few seconds. When nobody calls it, it scales to zero, and then nothing
would retry a failed webhook. A scheduled job runs one round of the same work every 5 minutes. It is
safe next to a live API: expiring is a conditional `UPDATE`, and events are claimed with
`SKIP LOCKED`.

### Security

- **No passwords for the database.** The API and the jobs sign in to PostgreSQL with managed
  identities and short-lived Entra tokens.
- **Least privilege in the database.** Only the migration job's identity can change the schema. It
  creates the API's role and grants it `SELECT, INSERT, UPDATE, DELETE` on the tables, so the
  internet-facing process cannot drop or alter a table.
- **Secrets stay in Key Vault.** Container Apps reads them with the API's identity. The webhook
  signing secret is read from the receiver's own vault, with a role on that one secret, so the two
  projects can never disagree about it.
- **Every caller is authenticated its own way.** The terminal signs each request (HMAC over method,
  path, timestamp and body, accepted within five minutes). The cashier signs in with a password and
  gets a JWT. The customer holds a signed, unguessable token for one payment, or a signed code
  that pays once and expires in a minute, so a screenshot of it is of no use later.
- **Rate limits count the real caller.** Behind the Container Apps ingress the API takes the client
  address from `X-Forwarded-For`, using only the entry the ingress itself appended. A client that
  sends the header itself cannot pick a fresh bucket; this was checked against the live deployment.
- **The pages** send `Referrer-Policy: no-referrer` (the payment token is in the URL),
  `frame-ancestors 'none'` (the pay button cannot be framed) and a CSP limited to the site and the
  API. CORS on the API allows only the pages' origin.
- **No stored credentials in CI.** GitHub Actions signs in with OIDC as `id-qrpos-deploy`, which may
  only update the API, the two jobs and the pages.

### Deployment

[CI](.github/workflows/ci.yml) runs the .NET, Python and TypeScript tests in parallel, validates the
Bicep templates, builds the image and, on `main`, publishes it to GHCR tagged with the commit SHA.
Then it rolls out:

1. the migration job with the new image; if it fails, nothing else changes,
2. the API and the background job with the new image, then waits for `/health/ready`,
3. the pages, built with the API's address, to Static Web Apps.

Changes to `infra/` are applied with `infra/deploy.ps1`. It reuses the secrets already in Key Vault,
and a repeated run changes nothing.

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

The API tests run the real API in memory against a throwaway PostgreSQL with the real migrations,
and cover races, idempotency, expiry, signatures, rate limits and webhook retries. The gateway tests
replace the board with an in-memory device that follows the protocol, including lost
acknowledgements and a board that restarts. `e2e-local.ps1` creates, pays and cancels payments on
the real board and, after each step, asks the terminal to decode the QR code from its own frame
buffer, so the screen is checked without anyone looking at it.

A demo of the terminal without any backend: `python -m qrpos_gateway.demo --port COM4`.

## Trade-offs

| Choice | Instead of | Cost |
|---|---|---|
| Gateway on a PC, board on USB | Terminal online on its own | The terminal needs a PC next to it. |
| Gateway polls the API every second | Push (WebSocket, SignalR) | Up to a second of delay; the API does not sleep while a terminal is on. |
| Outbox and dispatcher in the API | A message broker | Delivery rides on PostgreSQL; fine at this volume. |
| Background job every 5 minutes | An always-on worker | While the API sleeps, a retry can wait up to 5 minutes. |
| Shared PostgreSQL server | A server per project | Deleting the other project removes this database too; the migrator is a server admin. |
| One API replica | Horizontal scaling | Rate limits are counted in memory; a second replica would double them. |
| Static Web Apps Free, API on its own origin | Linked backend (Standard tier) | CORS, and the API address is built into the pages. |
| Customer code without an account | A wallet with sign-in | Anyone can get a code; in this simulation it stands for a wallet with unlimited funds. |
| Camera only while a payment is shown | Scanning all the time | No code is read between payments; decoding slows the device loop to about 7 frames a second while it runs. |
| Simulated payments, own QR format | A real scheme (IPS, card) | Shows the mechanics, not a certified integration. |
