# Builds the pages for the API on Azure and uploads them to Static Web Apps.
# Called by deploy.ps1; can also run on its own after a change to web/.
param(
    [string]$ResourceGroupName = 'rg-qr-pos',
    [string]$SiteName,
    [string]$ApiUrl
)

$ErrorActionPreference = 'Stop'
$web = Join-Path (Split-Path $PSScriptRoot -Parent) 'web'

if (-not $SiteName) { $SiteName = az staticwebapp list -g $ResourceGroupName --query "[0].name" -o tsv }
if (-not $ApiUrl) {
    $ApiUrl = 'https://' + (az containerapp show -g $ResourceGroupName -n ca-qrpos-api --query properties.configuration.ingress.fqdn -o tsv)
}

Push-Location $web
try {
    npm ci --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }

    # The address is baked into the build: the pages call the API directly (CORS).
    $env:VITE_API_BASE = $ApiUrl
    npm run build
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

    # The upload token stays in this process's environment; it is never printed or passed as an argument.
    $env:SWA_CLI_DEPLOYMENT_TOKEN = az staticwebapp secrets list -g $ResourceGroupName -n $SiteName --query properties.apiKey -o tsv
    npx --yes @azure/static-web-apps-cli@2 deploy ./dist --env production
    if ($LASTEXITCODE -ne 0) { throw 'Upload to Static Web Apps failed.' }
}
finally {
    Remove-Item env:VITE_API_BASE, env:SWA_CLI_DEPLOYMENT_TOKEN -ErrorAction SilentlyContinue
    Pop-Location
}
