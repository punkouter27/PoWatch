#Requires -Version 7
# Local pre-push verification matching .github/workflows/deploy.yml plus the local E2E tiers
# (E2EAPI and E2EUI run locally against in-memory Test storage and Playwright, not in GitHub Actions).
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
Set-Location $repoRoot

function Invoke-Native([string]$What, [scriptblock]$Command) {
    Write-Host "::group::$What"
    & $Command
    $code = $LASTEXITCODE
    Write-Host '::endgroup::'
    if ($code -ne 0) { throw "$What failed (exit $code)." }
}

Invoke-Native 'dotnet format' { dotnet format PoWatch.slnx --verify-no-changes --verbosity minimal }
Invoke-Native 'Release build' { dotnet build PoWatch.slnx -c Release }
./scripts/check-hygiene.ps1
./scripts/check-test-caps.ps1
Invoke-Native 'Sensory JS tests' {
    node scripts/sensory-audio.test.cjs
    node scripts/sensory-visual.test.cjs
}

$template = Join-Path ([IO.Path]::GetTempPath()) 'powatch-template.json'
Invoke-Native 'Compile infrastructure' { az bicep build --file infra/main.bicep --outfile $template }

$trimOut = Join-Path ([IO.Path]::GetTempPath()) 'powatch-trim-gate'
Invoke-Native 'Trim gate (client publish)' {
    dotnet publish src/PoWatch.Client/PoWatch.Client.csproj -c Release --no-build -p:PublishTrimmed=true -o $trimOut
}

$playwright = './tests/PoWatch.E2EUI/bin/Release/net10.0/playwright.ps1'
Invoke-Native 'Install Playwright Chromium' {
    if ($IsLinux) { & $playwright install --with-deps chromium } else { & $playwright install chromium }
}
foreach ($suite in 'Unit', 'Integration', 'E2EAPI', 'E2EUI') {
    Invoke-Native "$suite tests" { dotnet test "tests/PoWatch.$suite/PoWatch.$suite.csproj" -c Release --no-build }
}

Write-Host 'PoWatch CI checks passed.'
