<#
.SYNOPSIS
Creates .env from .env.example with fresh random secrets. Does nothing if .env already exists.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$target = Join-Path $root '.env'
if (Test-Path $target) {
    Write-Host ".env already exists, leaving it alone."
    return
}

function New-Secret {
    $bytes = New-Object byte[] 32
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

$lines = Get-Content (Join-Path $root '.env.example') | ForEach-Object {
    if ($_ -match '^(POSTGRES_PASSWORD|PAYMENT_TOKEN_SECRET|CASHIER_JWT_KEY|TERMINAL_SECRET)=$') {
        "$($Matches[1])=$(New-Secret)"
    } elseif ($_ -eq 'CASHIER_PASSWORD=') {
        # Shorter, because a person types it.
        "CASHIER_PASSWORD=$((New-Secret).Substring(0, 16))"
    } else {
        $_
    }
}
Set-Content -Path $target -Value $lines -Encoding utf8
Write-Host "Created .env with generated secrets."
