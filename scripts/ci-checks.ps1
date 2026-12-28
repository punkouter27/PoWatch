#Requires -Version 7
# Consolidated local verification matching .github/workflows/deploy.yml plus hygiene, test caps,
# JS tests, Bicep compilation, and the local E2E tiers.
#
#   pwsh scripts/ci-checks.ps1
#   pwsh scripts/ci-checks.ps1 -HygieneOnly
#   pwsh scripts/ci-checks.ps1 -BrowserOnly [-Port 7429] [-Filter <filter>] [-Repeat 1] [-Headed]
param(
    [switch] $HygieneOnly,
    [switch] $BrowserOnly,
    [int] $Port = 7429,
    [string] $Filter = '',
    [int] $Repeat = 1,
    [switch] $Headed
)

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

function Test-Hygiene {
    $sourceRoot = Join-Path $repoRoot 'src'

    foreach ($projectDir in Get-ChildItem -LiteralPath $sourceRoot -Directory | Where-Object Name -notin 'bin', 'obj') {
        if ($projectDir.Name -cnotmatch '^PoWatch\.[A-Z][A-Za-z]+$') {
            throw "Invalid project name: $($projectDir.Name)"
        }
        foreach ($source in Get-ChildItem -LiteralPath $projectDir.FullName -File -Recurse) {
            $relativePath = [IO.Path]::GetRelativePath($projectDir.FullName, $source.FullName)
            $parts = $relativePath -split '[\\/]'
            if ($parts[0] -in 'bin', 'obj', 'wwwroot') { continue }
            if ($parts.Count -gt 3) { throw "Source exceeds two directory levels: $relativePath" }
            if ($source.Extension -eq '.cs' -and $source.BaseName -cnotmatch '^[A-Z][A-Za-z0-9.]*$') {
                throw "Use PascalCase source filenames: $relativePath"
            }
        }
        $projectPath = Join-Path $projectDir.FullName "$($projectDir.Name).csproj"
        [xml]$project = Get-Content -LiteralPath $projectPath -Raw
        if ($project.SelectNodes('//PackageReference[@Version]').Count -gt 0) {
            throw "Package versions must live in Directory.Packages.props: $projectPath"
        }
    }

    foreach ($testProj in Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tests') -Filter '*.csproj' -File -Recurse) {
        [xml]$project = Get-Content -LiteralPath $testProj.FullName -Raw
        if ($project.SelectNodes('//PackageReference[@Version]').Count -gt 0) {
            throw "Package versions must live in Directory.Packages.props: $($testProj.FullName)"
        }
    }

    if (@(Get-ChildItem -LiteralPath $repoRoot -Filter '*.ps1' -File).Count -gt 0) {
        throw 'Developer scripts belong in scripts.'
    }
    foreach ($script in Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.ps1' -File) {
        if ($script.BaseName -cnotmatch '^[a-z]+(-[a-z]+)*$') { throw "Use lowercase script names: $($script.Name)" }
    }

    $indexPath = Join-Path $sourceRoot 'PoWatch.Client/wwwroot/index.html'
    $wwwroot = Split-Path $indexPath -Parent
    $index = Get-Content -LiteralPath $indexPath -Raw
    foreach ($match in [regex]::Matches($index, '(?:href|src)="((?:js|css|lib|media)/[^"]+)"')) {
        $assetPath = Join-Path $wwwroot $match.Groups[1].Value
        if (-not (Test-Path -LiteralPath $assetPath -PathType Leaf)) { throw "Missing shell asset: $assetPath" }
    }
    $safeJsPath = Join-Path $sourceRoot 'PoWatch.Client/Services/SafeJsInterop.cs'
    $safeJs = Get-Content -LiteralPath $safeJsPath -Raw
    foreach ($match in [regex]::Matches($safeJs, '"(js/[^"]+\.js)"')) {
        $assetPath = Join-Path $wwwroot $match.Groups[1].Value
        if (-not (Test-Path -LiteralPath $assetPath -PathType Leaf)) { throw "Missing lazy JS bridge asset: $assetPath" }
    }
    $jsFiles = Get-ChildItem -LiteralPath (Join-Path $wwwroot 'js') -Filter '*.js' -File -Recurse
    $clientRefFiles = Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'PoWatch.Client') -File -Recurse |
        Where-Object { $_.Extension -in '.html', '.js', '.cs', '.razor' -and $_.FullName -notmatch '[\\/](bin|obj|lib)[\\/]' }
    $deadJs = foreach ($jsFile in $jsFiles) {
        $escaped = [regex]::Escape($jsFile.Name)
        $used = @($clientRefFiles | Where-Object { $_.FullName -ne $jsFile.FullName } |
            Where-Object { Select-String -LiteralPath $_.FullName -Pattern $escaped -Quiet })
        if ($used.Count -eq 0) { [IO.Path]::GetRelativePath($wwwroot, $jsFile.FullName) }
    }
    if ($deadJs) {
        $deadJs | ForEach-Object { Write-Host $_ }
        throw "Unreferenced JS files found ($(@($deadJs).Count))."
    }

    $banned = '(?i)caregiver|clinical|handoff|nurse|patient|shift ?(window|clock|report)|mid-shift|acknowledg(e)?ment'
    $scanned = '.cs', '.razor', '.js', '.css', '.json', '.html', '.http'
    $hits = foreach ($root in 'src', 'tests') {
        Get-ChildItem -LiteralPath (Join-Path $repoRoot $root) -File -Recurse |
            Where-Object { $_.Extension -in $scanned -and $_.FullName -notmatch '[\\/](bin|obj|lib)[\\/]' } |
            Select-String -Pattern $banned
    }
    if ($hits) {
        $hits | ForEach-Object { Write-Host "$([IO.Path]::GetRelativePath($repoRoot, $_.Path)):$($_.LineNumber): $($_.Line.Trim())" }
        throw "Caregiver-era vocabulary found ($(@($hits).Count) lines)."
    }

    $clientRoot = Join-Path $sourceRoot 'PoWatch.Client'
    $usage = (Get-ChildItem -LiteralPath $clientRoot -File -Recurse |
        Where-Object { $_.Extension -in '.razor', '.cs', '.js', '.html' -and $_.FullName -notmatch '[\\/](bin|obj|lib)[\\/]' } |
        ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw }) -join "`n"
    $orphans = foreach ($sheet in Get-ChildItem -LiteralPath $clientRoot -Filter '*.css' -File -Recurse | Where-Object { $_.FullName -notmatch '[\\/](bin|obj|lib)[\\/]' -and $_.Name -ne 'po-tokens.css' }) {
        $css = [regex]::Replace((Get-Content -LiteralPath $sheet.FullName -Raw), '/\*[\s\S]*?\*/|url\([^)]*\)', '')
        foreach ($class in [regex]::Matches($css, '\.([A-Za-z][\w-]*)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique) {
            if ($class -like 'rz-*') { continue }
            if ($usage -notmatch "(?<![\w-])$([regex]::Escape($class))(?![\w-])") { "$($sheet.Name): .$class" }
        }
    }
    if ($orphans) {
        $orphans | ForEach-Object { Write-Host $_ }
        throw "Unused CSS classes found ($(@($orphans).Count))."
    }

    $componentPool = @(Get-ChildItem -LiteralPath $clientRoot -File -Recurse |
        Where-Object { $_.Extension -in '.razor', '.cs' -and $_.FullName -notmatch '[\\/](bin|obj)[\\/]' -and $_.BaseName -cnotmatch '^_' })
    $deadComponents = foreach ($component in $componentPool | Where-Object Extension -eq '.razor') {
        $text = Get-Content -LiteralPath $component.FullName -Raw
        if ($text -match '(?m)^\s*@page\b') { continue }
        $name = [regex]::Escape($component.BaseName)
        $pattern = "<$name(?=[\s/>])|typeof\(\s*$name\s*\)|@layout\s+(?:[\w.]+\.)?$name\b"
        $used = @($componentPool | Where-Object { $_.FullName -ne $component.FullName } |
            Where-Object { Select-String -LiteralPath $_.FullName -Pattern $pattern -Quiet })
        if ($used.Count -eq 0) { [IO.Path]::GetRelativePath($clientRoot, $component.FullName) }
    }
    if ($deadComponents) {
        $deadComponents | ForEach-Object { Write-Host $_ }
        throw "Unused components found ($(@($deadComponents).Count))."
    }

    Write-Host 'Directory structure, naming, package versions, shell & JS assets, vocabulary, CSS classes, and components passed.'
}

function Test-Caps([string]$Configuration = 'Release') {
    $previousLanguage = $env:DOTNET_CLI_UI_LANGUAGE
    $env:DOTNET_CLI_UI_LANGUAGE = 'en'
    $maximums = @{ Unit = 100; Integration = 50; E2EAPI = 25; E2EUI = 25 }
    try {
        foreach ($suite in 'Unit', 'Integration', 'E2EAPI', 'E2EUI') {
            $projectPath = Join-Path $repoRoot "tests/PoWatch.$suite/PoWatch.$suite.csproj"
            [xml]$project = Get-Content -LiteralPath $projectPath -Raw
            $limit = [int]$project.SelectSingleNode('//TestCaseLimit').InnerText
            if ($limit -le 0) { throw "$suite must declare a positive TestCaseLimit." }
            if ($limit -gt $maximums[$suite]) { throw "$suite cannot raise its $($maximums[$suite]) maximum." }
            $discovery = & dotnet test $projectPath -c $Configuration --no-build --list-tests 2>&1
            if ($LASTEXITCODE -ne 0) { throw "Test discovery failed for ${suite}: $discovery" }
            $count = @($discovery | Where-Object { "$_" -match '^    PoWatch\.' }).Count
            if ($count -eq 0) { throw "No tests discovered for $suite. Build the solution first." }
            Write-Host "${suite}: $count / $limit discovered test cases"
            if ($count -gt $limit) { throw "$suite exceeds its $limit test-case cap ($count discovered)." }
        }
    }
    finally {
        $env:DOTNET_CLI_UI_LANGUAGE = $previousLanguage
    }
}

function Invoke-BrowserTests {
    $publish = Join-Path ([IO.Path]::GetTempPath()) "powatch-e2eui-$Port"
    $baseUrl = "http://localhost:$Port"
    $envNames = 'ASPNETCORE_ENVIRONMENT', 'ASPNETCORE_URLS', 'AzureStorage__UseInMemory', 'AzureStorage__ConnectionString', 'AzureStorage__ServiceUri',
        'FeatureFlags__DeveloperBypassAuth', 'FeatureFlags__EnableKeyVault', 'AiProvider__Provider', 'AzureOpenAi__Endpoint',
        'ApplicationInsights__ConnectionString', 'E2E_BASE_URL', 'E2E_HEADED'
    $app = $null
    $code = 1

    try {
        Write-Host "Publishing the Release build to $publish"
        if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
        dotnet publish (Join-Path $repoRoot 'src/PoWatch.Api/PoWatch.Api.csproj') -c Release -o $publish --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

        $env:ASPNETCORE_ENVIRONMENT = 'Test'
        $env:ASPNETCORE_URLS = $baseUrl
        $env:AzureStorage__UseInMemory = 'true'
        $env:AzureStorage__ConnectionString = ''
        $env:AzureStorage__ServiceUri = ''
        $env:FeatureFlags__DeveloperBypassAuth = 'true'
        $env:FeatureFlags__EnableKeyVault = 'false'
        $env:AiProvider__Provider = 'Template'
        $env:AzureOpenAi__Endpoint = ''
        $env:ApplicationInsights__ConnectionString = ''
        $app = Start-Process dotnet -ArgumentList (Join-Path $publish 'PoWatch.Api.dll') -WorkingDirectory $publish `
            -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $publish 'app.out.log') -RedirectStandardError (Join-Path $publish 'app.err.log')

        $up = $false
        foreach ($i in 1..90) {
            try { if ((Invoke-WebRequest "$baseUrl/health/live" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200) { $up = $true; break } } catch { }
            Start-Sleep -Seconds 1
        }
        if (-not $up) { throw "The published app did not answer on $baseUrl (see $publish/app.*.log)" }
        Write-Host "Published app is up on $baseUrl"

        $env:E2E_BASE_URL = $baseUrl
        if ($Headed) { $env:E2E_HEADED = '1' }
        $testArgs = @('test', (Join-Path $repoRoot 'tests/PoWatch.E2EUI'), '-c', 'Release', '--nologo')
        if ($Filter) { $testArgs += @('--filter', $Filter) }
        $code = 0
        foreach ($run in 1..$Repeat) {
            Write-Host "E2EUI run $run of $Repeat"
            dotnet @testArgs
            if ($LASTEXITCODE -ne 0) { $code = $LASTEXITCODE }
        }
    }
    finally {
        if ($app -and -not $app.HasExited) { Stop-Process -Id $app.Id -Force }
        foreach ($name in $envNames) { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
    }
    if ($code -ne 0) { throw "Browser tests failed (exit $code)." }
}

if ($HygieneOnly) {
    Test-Hygiene
    return
}

if ($BrowserOnly) {
    Invoke-BrowserTests
    return
}

Invoke-Native 'dotnet format' { dotnet format PoWatch.slnx --verify-no-changes --verbosity minimal }
Invoke-Native 'Release build' { dotnet build PoWatch.slnx -c Release }
Test-Hygiene
Test-Caps -Configuration 'Release'
Invoke-Native 'JS tests' { node scripts/mocap.test.cjs }

$template = Join-Path ([IO.Path]::GetTempPath()) 'powatch-template.json'
Invoke-Native 'Compile infrastructure' { az bicep build --file infra/main.bicep --outfile $template }

$playwright = './tests/PoWatch.E2EUI/bin/Release/net10.0/playwright.ps1'
Invoke-Native 'Install Playwright Chromium' {
    if ($IsLinux) { & $playwright install --with-deps chromium } else { & $playwright install chromium }
}
foreach ($suite in 'Unit', 'Integration', 'E2EAPI', 'E2EUI') {
    Invoke-Native "$suite tests" { dotnet test "tests/PoWatch.$suite/PoWatch.$suite.csproj" -c Release --no-build }
}

Write-Host 'PoWatch CI checks passed.'
