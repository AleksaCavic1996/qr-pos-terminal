<#
.SYNOPSIS
Runs the payment API locally with settings taken from .env.

.DESCRIPTION
"dotnet run" does not read .env, so this maps the values to the names ASP.NET Core expects.
The secrets live only in .env (not committed) and in this process's environment.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$envFile = Join-Path $root '.env'
if (-not (Test-Path $envFile)) {
    throw ".env not found. Run scripts/new-dev-env.ps1 first."
}

$values = @{}
Get-Content $envFile | Where-Object { $_ -match '^\s*([A-Z_]+)\s*=(.*)$' } | ForEach-Object {
    $null = $_ -match '^\s*([A-Z_]+)\s*=(.*)$'
    $values[$Matches[1]] = $Matches[2].Trim()
}

$env:ConnectionStrings__Postgres = "Host=localhost;Port=5433;Database=qrpos;Username=qrpos;Password=$($values.POSTGRES_PASSWORD)"
$env:Payments__TokenSecret = $values.PAYMENT_TOKEN_SECRET
$env:Payments__PayUrlBase = $values.PAY_URL_BASE
$env:Webhooks__Url = "$($values.WEBHOOK_URL)"
$env:Webhooks__SigningSecret = "$($values.WEBHOOK_SIGNING_SECRET)"
$env:Cashier__Password = $values.CASHIER_PASSWORD
$env:Cashier__JwtSigningKey = $values.CASHIER_JWT_KEY
$i = 0
foreach ($origin in ("$($values.CORS_ORIGINS)" -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
    Set-Item "env:Cors__Origins__$i" $origin
    $i++
}
$env:Terminals__0__Id = $values.TERMINAL_ID
$env:Terminals__0__Name = $values.TERMINAL_NAME
$env:Terminals__0__Secret = $values.TERMINAL_SECRET

dotnet run --project (Join-Path $root 'src\QrPos.Api') @args
