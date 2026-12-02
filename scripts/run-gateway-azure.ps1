<#
.SYNOPSIS
Runs the gateway on this PC against the API on Azure.

.DESCRIPTION
The board stays on the USB cable; only the API the gateway talks to changes. The API address
and the terminal's secret are read from Azure each time, so the Azure secret is never written
to .env or to disk. The serial port still comes from .env (SERIAL_PORT).
Button presses that wait for the API go to a separate outbox file, so a queue built up against
the local API is never sent to Azure, or the other way round.
#>
param(
    [string]$ResourceGroupName = 'rg-qr-pos',
    [string]$TerminalId = 'term-01'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

$apiHost = az containerapp show -g $ResourceGroupName -n ca-qrpos-api --query properties.configuration.ingress.fqdn -o tsv
if (-not $apiHost) { throw 'API not found. Run infra/deploy.ps1 first (and az login).' }
$vault = az keyvault list -g $ResourceGroupName --query "[0].name" -o tsv

$env:API_BASE_URL = "https://$apiHost"
$env:TERMINAL_ID = $TerminalId
$env:TERMINAL_SECRET = az keyvault secret show --vault-name $vault --name terminal-secret --query value -o tsv
$env:OUTBOX_PATH = Join-Path $root 'gateway\outbox-azure.sqlite3'
if (-not $env:TERMINAL_SECRET) { throw "Could not read terminal-secret from $vault." }

Write-Host "Gateway -> $env:API_BASE_URL (terminal $TerminalId). Status: http://127.0.0.1:8787/status"
# The gateway logs to stderr; with 'Stop', Windows PowerShell would treat every log line as an error.
$ErrorActionPreference = 'Continue'
Push-Location (Join-Path $root 'gateway')
try {
    & .venv\Scripts\python -m qrpos_gateway
}
finally {
    Pop-Location
    Remove-Item env:TERMINAL_SECRET -ErrorAction SilentlyContinue
}
