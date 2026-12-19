#Requires -Version 7
param(
    [switch]$NoBuild,
    [string]$Urls
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repoRoot 'src/PoWatch.Api/PoWatch.Api.csproj'

# Ensure DefaultAzureCredential targets powatchsa2's tenant without changing the global `az` default.
if ([string]::IsNullOrWhiteSpace($env:AZURE_TENANT_ID)) {
    $env:AZURE_TENANT_ID = '28e2074a-9756-49cb-9bde-314aba4d2bbe'
}

$runArgs = @('run', '--project', $project)
if ($NoBuild) { $runArgs += '--no-build' }
if (-not [string]::IsNullOrWhiteSpace($Urls)) { $runArgs += @('--urls', $Urls) }

Write-Host "Starting PoWatch locally (AZURE_TENANT_ID=$env:AZURE_TENANT_ID)..." -ForegroundColor Cyan
& dotnet @runArgs
