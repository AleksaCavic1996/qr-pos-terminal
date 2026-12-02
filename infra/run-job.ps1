# Starts a Container Apps job and waits until it finishes. Fails if the job fails.
# Used for the migration job, by deploy.ps1 and by hand:
#   ./infra/run-job.ps1 -JobName job-qrpos-migrate
param(
    [string]$ResourceGroupName = 'rg-qr-pos',
    [Parameter(Mandatory)][string]$JobName,
    [int]$TimeoutSeconds = 600
)

$ErrorActionPreference = 'Stop'

$execution = az containerapp job start -g $ResourceGroupName -n $JobName --query name -o tsv
if ($LASTEXITCODE -ne 0 -or -not $execution) { throw "Could not start $JobName." }
Write-Host "Started $execution"

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
do {
    Start-Sleep -Seconds 10
    $status = az containerapp job execution show -g $ResourceGroupName -n $JobName `
        --job-execution-name $execution --query properties.status -o tsv
    Write-Host "  $status"
} while ($status -notin @('Succeeded', 'Failed', 'Stopped', 'Degraded') -and (Get-Date) -lt $deadline)

if ($status -ne 'Succeeded') {
    throw "$execution ended as '$status'. Logs: az containerapp job logs show -g $ResourceGroupName -n $JobName --execution $execution"
}
