<#
.SYNOPSIS
End-to-end check of the local setup: API + gateway + the real terminal.

.DESCRIPTION
Needs the API (scripts/run-api.ps1) and the gateway (python -m qrpos_gateway) running and the board
connected. Creates payments as the cashier, pays or cancels them, and after every step asks the
terminal what is on its screen. Prints one line per check and exits with 1 if any failed.
#>
param(
    [string]$Api = 'http://localhost:5080',
    [string]$Gateway = 'http://127.0.0.1:8787'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$values = @{}
Get-Content (Join-Path $root '.env') | Where-Object { $_ -match '^\s*([A-Z_]+)\s*=(.*)$' } | ForEach-Object {
    $null = $_ -match '^\s*([A-Z_]+)\s*=(.*)$'
    $values[$Matches[1]] = $Matches[2].Trim()
}
$cashier = @{}
$script:failed = 0

function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if (-not $ok) { $script:failed++ }
    '{0}  {1}{2}' -f $(if ($ok) { 'OK  ' } else { 'FAIL' }), $name, $(if ($detail) { "  ($detail)" } else { '' })
}

function Wait-Screen([string]$expected, [int]$seconds = 15) {
    $deadline = (Get-Date).AddSeconds($seconds)
    do {
        $screen = (Invoke-RestMethod "$Gateway/status").terminal.screen
        if ($screen -eq $expected) { return $true }
        Start-Sleep -Milliseconds 400
    } while ((Get-Date) -lt $deadline)
    return $false
}

function New-Payment([string]$amount) {
    $body = @{ terminalId = $values.TERMINAL_ID; amount = $amount; currency = 'RSD' } | ConvertTo-Json
    Invoke-RestMethod -Method Post "$Api/api/payments" -Headers ($cashier + @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }) `
        -ContentType 'application/json' -Body $body
}

# Wait for both processes.
$deadline = (Get-Date).AddSeconds(60)
do {
    try { $ready = (Invoke-WebRequest "$Api/health/ready" -UseBasicParsing).StatusCode -eq 200 -and (Invoke-RestMethod "$Gateway/health").status -eq 'ok' }
    catch { $ready = $false; Start-Sleep 1 }
} while (-not $ready -and (Get-Date) -lt $deadline)
Check 'API and gateway are up' $ready
if (-not $ready) { exit 1 }

$login = Invoke-RestMethod -Method Post "$Api/api/auth/login" -ContentType 'application/json' `
    -Body (@{ password = $values.CASHIER_PASSWORD } | ConvertTo-Json)
$cashier = @{ Authorization = "Bearer $($login.token)" }
Check 'cashier signed in' ([bool]$login.token)

Check 'terminal connected and idle' (Wait-Screen 'idle' 30) ((Invoke-RestMethod "$Gateway/status").terminal | ConvertTo-Json -Compress)

# 1. Pay.
$p = New-Payment '450.00'
Check 'payment created' ($p.status -eq 'Pending') "ref $($p.reference), $($p.secondsLeft) s"
Check 'terminal shows the QR code' (Wait-Screen 'qr')
$seen = Invoke-RestMethod "$Gateway/status/screen"
Check 'the QR code on the screen decodes to the payment link' ($seen.qr.Count -eq 1 -and $seen.qr[0] -eq $p.payUrl) "$($seen.qr.Count) code(s) read"
$token = $p.payUrl.Substring($values.PAY_URL_BASE.Length)
$page = Invoke-RestMethod "$Api/api/pay/$token"
Check 'customer page data' ($page.amount -eq '450.00' -and $page.reference -eq $p.reference) "$($page.merchant), $($page.amount) $($page.currency)"
$paid = Invoke-RestMethod -Method Post "$Api/api/pay/$token/confirm"
Check 'customer confirms' ($paid.status -eq 'Paid')
Check 'terminal shows PLACENO' (Wait-Screen 'paid' 5)
try { $null = Invoke-RestMethod -Method Post "$Api/api/pay/$token/confirm"; $second = 200 } catch { $second = $_.Exception.Response.StatusCode.value__ }
Check 'second confirmation is refused' ($second -eq 409) "HTTP $second"
Check 'terminal returns to idle' (Wait-Screen 'idle' 15)

# 2. Cancel from the cashier side.
$p = New-Payment '99.90'
Check 'second payment: terminal shows the QR code' (Wait-Screen 'qr')
$c = Invoke-RestMethod -Method Post "$Api/api/payments/$($p.id)/cancel" -Headers $cashier
Check 'cashier cancels' ($c.status -eq 'Cancelled')
Check 'terminal shows OTKAZANO' (Wait-Screen 'cancelled' 5)

$status = Invoke-RestMethod "$Gateway/status"
Check 'gateway status is clean' ($status.api.reachable -and $status.queuedCancellations -eq 0) ($status | ConvertTo-Json -Compress -Depth 4)

if ($script:failed) { "`n$($script:failed) check(s) failed"; exit 1 }
"`nAll checks passed"
