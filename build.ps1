param(
    [string]$Configuration = 'Release',
    [switch]$SkipTests,
    [switch]$SkipStandalone
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$localDotnet = Join-Path $root '.tools\dotnet\dotnet.exe'
$dotnet = if (Test-Path $localDotnet) { $localDotnet } else { 'dotnet' }
if (-not (Get-Command $dotnet -ErrorAction SilentlyContinue)) {
    throw '.NET SDK not found. Install .NET SDK 8 (or later) and retry.'
}

Write-Host "== dotnet $(& $dotnet --version) =="
Write-Host '== restore solution =='
& $dotnet restore .\ClipboardBridge.sln
if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed' }

Write-Host "== build solution ($Configuration) =="
& $dotnet build .\ClipboardBridge.sln -c $Configuration --no-restore
if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed' }

if (-not $SkipTests) {
    $tests = @(
        'tests\ClipboardBridge.Core.Tests\ClipboardBridge.Core.Tests.csproj',
        'tests\ClipboardBridge.Native.Tests\ClipboardBridge.Native.Tests.csproj'
    )
    $qaTestProject = 'tests\ClipboardBridge.QA\ClipboardBridge.QA.csproj'
    if (Test-Path $qaTestProject) { $tests += $qaTestProject }

    foreach ($test in $tests) {
        if (-not (Test-Path $test)) { continue }
        Write-Host "== run $test =="
        & $dotnet run --project $test -c $Configuration --no-build
        if ($LASTEXITCODE -ne 0) { throw "Test project failed (exit $LASTEXITCODE): $test" }
    }
}

if (-not $SkipStandalone) {
    Write-Host "== build single-file standalone exe ($Configuration) =="
    & $dotnet build .\ClipboardBridge.Standalone.csproj -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'standalone build failed' }

    $standalone = Join-Path $root "bin\$Configuration\net48\ClipboardBridge.exe"
    if (-not (Test-Path $standalone)) { throw "standalone exe not found: $standalone" }
    $artifacts = Join-Path $root 'artifacts'
    New-Item -ItemType Directory -Force $artifacts | Out-Null
    $target = Join-Path $artifacts 'ClipboardBridge.exe'
    Copy-Item $standalone $target -Force
    $releaseDir = Join-Path $root 'release'
    New-Item -ItemType Directory -Force $releaseDir | Out-Null
    Copy-Item $standalone (Join-Path $releaseDir 'ClipboardBridge.exe') -Force
    Copy-Item (Join-Path $root 'README.md') (Join-Path $releaseDir 'README.md') -Force
    $size = [math]::Round((Get-Item $target).Length / 1KB)
    Write-Host "== artifact: $target ($size KB) =="
}

Write-Host 'ALL DONE'
