# Deploys the QR POS terminal to Azure: infrastructure, database migration and the pages.
#
# The API's secrets are never typed or printed:
#   - first run: random values are generated and stored in Key Vault by the template
#   - later runs: the existing values are read back from Key Vault and reused
# PostgreSQL has no passwords; the API and the migration job sign in with managed identities.
#
# Needs the webhook processor (azure-webhook-processor) deployed first: this project uses its
# PostgreSQL server, Container Apps environment and webhook signing secret.
#
# Usage (from the repository root, after `az login`):
#   ./infra/deploy.ps1                      deploy the image of the latest commit on origin/main
#   ./infra/deploy.ps1 -ImageTag sha-<sha>  deploy a specific image
#   ./infra/deploy.ps1 -WhatIf              show what would change, create nothing
param(
    [string]$Location = 'northeurope',
    [string]$ResourceGroupName = 'rg-qr-pos',
    [string]$SharedResourceGroupName = 'rg-webhook-processor',
    [string]$ImageTag,
    [switch]$SkipWeb,
    [switch]$WhatIf
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$template = Join-Path $PSScriptRoot 'main.bicep'

function New-RandomSecret([int]$Length = 40) {
    # Letters and digits only: nothing that needs escaping anywhere.
    $alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'.ToCharArray()
    $bytes = New-Object byte[] $Length
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
}

function Get-VaultSecret([string]$Vault, [string]$Name) {
    # Returns $null when the secret does not exist.
    $ErrorActionPreference = 'Continue'
    az keyvault secret show --vault-name $Vault --name $Name --query value -o tsv 2>$null
}

function Get-Single([string]$What, [string]$Value) {
    if (-not $Value) { throw "$What not found in $SharedResourceGroupName. Deploy azure-webhook-processor first." }
    $Value
}

$deployerId = az ad signed-in-user show --query id -o tsv
if (-not $deployerId) { throw 'Not logged in. Run az login first.' }

if (-not $ImageTag) {
    # CI publishes an image tagged with the full commit SHA for every commit on main.
    $sha = git -C $root rev-parse origin/main
    if (-not $sha) { throw 'Could not resolve origin/main. Pass -ImageTag explicitly.' }
    $ImageTag = "sha-$sha"
}
Write-Host "Image tag: $ImageTag"

# ---- The webhook processor's resources this project shares ------------------------------------
$postgresServer = Get-Single 'PostgreSQL server' (az postgres flexible-server list -g $SharedResourceGroupName --query "[0].name" -o tsv)
$environment = Get-Single 'Container Apps environment' (az containerapp env list -g $SharedResourceGroupName --query "[0].name" -o tsv)
$sharedVault = Get-Single 'Key Vault' (az keyvault list -g $SharedResourceGroupName --query "[0].name" -o tsv)
$receiverHost = Get-Single 'Webhook API' (az containerapp show -g $SharedResourceGroupName -n ca-webhook-api --query properties.configuration.ingress.fqdn -o tsv)
$webhookUrl = "https://$receiverHost/webhooks/payments"
Write-Host "Shared: $postgresServer, $environment, $sharedVault"
Write-Host "Webhooks go to $webhookUrl"

# ---- Secrets: reuse what an earlier deployment stored, otherwise generate -----------------------
$names = [ordered]@{
    paymentTokenSecret = 'payment-token-secret'
    cashierPassword    = 'cashier-password'
    cashierJwtKey      = 'cashier-jwt-key'
    terminalSecret     = 'terminal-secret'
}
$secrets = @{}
$vaultName = az keyvault list --resource-group $ResourceGroupName --query "[0].name" -o tsv 2>$null
if ($vaultName) {
    foreach ($key in $names.Keys) {
        $secrets[$key] = Get-VaultSecret $vaultName $names[$key]
        if (-not $secrets[$key]) {
            throw "Key Vault $vaultName exists, but $($names[$key]) could not be read. Refusing to rotate it silently."
        }
    }
    Write-Host "Reusing the secrets stored in $vaultName."
}
else {
    foreach ($key in $names.Keys) { $secrets[$key] = New-RandomSecret }
    $secrets.cashierPassword = New-RandomSecret 16
    Write-Host 'Generated new secrets.'
}

# Secure values go through a parameters file, so they never appear on a command line.
$parametersFile = New-TemporaryFile
try {
    @{
        '$schema'      = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'
        contentVersion = '1.0.0.0'
        parameters     = @{
            paymentTokenSecret = @{ value = $secrets.paymentTokenSecret }
            cashierPassword    = @{ value = $secrets.cashierPassword }
            cashierJwtKey      = @{ value = $secrets.cashierJwtKey }
            terminalSecret     = @{ value = $secrets.terminalSecret }
        }
    } | ConvertTo-Json -Depth 5 | Set-Content -Path $parametersFile -Encoding utf8

    $arguments = @(
        '--name', 'qr-pos-terminal', '--location', $Location, '--template-file', $template,
        '--parameters', "@$parametersFile",
        '--parameters', "location=$Location", "resourceGroupName=$ResourceGroupName", "imageTag=$ImageTag",
        "sharedResourceGroupName=$SharedResourceGroupName", "sharedPostgresServerName=$postgresServer",
        "sharedEnvironmentName=$environment", "sharedVaultName=$sharedVault", "webhookUrl=$webhookUrl",
        "deployerPrincipalId=$deployerId"
    )
    if ($WhatIf) {
        az deployment sub what-if @arguments
        if ($LASTEXITCODE -ne 0) { throw 'What-if failed.' }
        return
    }

    $outputs = az deployment sub create @arguments --query properties.outputs -o json
    if ($LASTEXITCODE -ne 0) { throw 'Deployment failed.' }
}
finally {
    Remove-Item $parametersFile -ErrorAction SilentlyContinue
}

$out = $outputs | ConvertFrom-Json

# ---- Database: migrations and the API's role ------------------------------------------------------
Write-Host 'Running the migration job...'
& (Join-Path $PSScriptRoot 'run-job.ps1') -ResourceGroupName $ResourceGroupName -JobName $out.migrateJobName.value

# ---- Pages ----------------------------------------------------------------------------------------
if (-not $SkipWeb) {
    & (Join-Path $PSScriptRoot 'deploy-web.ps1') -ResourceGroupName $ResourceGroupName `
        -SiteName $out.webSiteName.value -ApiUrl $out.apiUrl.value
}

Write-Host ''
Write-Host "API:      $($out.apiUrl.value)"
Write-Host "Pages:    $($out.webUrl.value)"
Write-Host "Gateway:  ./scripts/run-gateway-azure.ps1"
Write-Host "Cashier password: az keyvault secret show --vault-name $($out.keyVaultName.value) --name cashier-password --query value -o tsv"
