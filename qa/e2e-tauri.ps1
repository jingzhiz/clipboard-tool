#requires -Version 5.1
<#
.SYNOPSIS
Real Windows desktop smoke test for the new Tauri ClipboardBridge (sender + receiver).

.DESCRIPTION
Uses an isolated CLIPBOARD_BRIDGE_DATA directory, real WinForms clipboard calls, the
old C# Core (as an independent encoder/oracle) and the already-built golden CLI.
The script never launches a replacement app and does not modify source files.

The Tauri v2 contract says a SENDER NEVER PACKS PLAIN TEXT (S3). Therefore S-01
asserts pass-through text; incoming T=T envelopes are exercised on the receiver.

The script relaunches itself with Windows PowerShell 5.1 -STA when needed.
Run qa/E2E_TAURI.md for prerequisites, examples and limitations.
#>
[CmdletBinding()]
param(
    [string]$Exe = '',
    [string]$DataDir = '',
    [switch]$SkipIfMissing,
    [switch]$KeepData,
    [switch]$IncludeImage,
    [switch]$IncludeChunked,
    [switch]$StopExisting,
    [switch]$CleanDataDir,
    [ValidateRange(5, 180)][int]$StartupTimeoutSec = 40,
    [ValidateRange(5, 120)][int]$StepTimeoutSec = 20
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# ---------------------------------------------------------------------------
# Relaunch into Windows PowerShell 5.1 STA before touching WinForms/clipboard.
# The old Core is a net48 assembly and is loaded from bytes in that host.
# ---------------------------------------------------------------------------
$apartment = [System.Threading.Thread]::CurrentThread.GetApartmentState()
if ($PSVersionTable.PSEdition -ne 'Desktop' -or $apartment -ne [System.Threading.ApartmentState]::STA) {
    $winPs = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (-not (Test-Path -LiteralPath $winPs -PathType Leaf)) {
        throw 'This E2E script needs Windows PowerShell 5.1 (powershell.exe) on Windows.'
    }
    $forward = @()
    foreach ($key in @('Exe', 'DataDir', 'SkipIfMissing', 'KeepData', 'IncludeImage', 'IncludeChunked',
                       'StopExisting', 'CleanDataDir', 'StartupTimeoutSec', 'StepTimeoutSec')) {
        if (-not $PSBoundParameters.ContainsKey($key)) { continue }
        $value = $PSBoundParameters[$key]
        if ($value -is [System.Management.Automation.SwitchParameter]) {
            if ($value.IsPresent) { $forward += "-$key" }
        }
        else {
            $forward += "-$key"
            $forward += [string]$value
        }
    }
    & $winPs -NoProfile -ExecutionPolicy Bypass -STA -File $PSCommandPath @forward
    exit $LASTEXITCODE
}

if ($KeepData -and $CleanDataDir) {
    throw '-KeepData and -CleanDataDir are mutually exclusive.'
}

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$script:RepoRoot = [System.IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$script:RunStamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$script:Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$script:Results = New-Object System.Collections.ArrayList
$script:HasFailure = $false
$script:BridgeProc = $null
$script:ClipboardSnapshot = $null
$script:ClipboardSnapshotTaken = $false
$script:RestoreWarning = $null
$script:CoreLoaded = $false
$script:AutoDataDir = $false
$script:Chinese = [string][char[]]@(0x6D4B, 0x8BD5)
$script:Emoji = [char]::ConvertFromUtf32(0x1F680)

# Test names are built from code points so this .ps1 stays ASCII-only and works
# identically in Windows PowerShell 5.1 without relying on a UTF-8 BOM.
$script:SingleName = "xcb-e2e single $($script:Chinese).txt"
$script:NameA = "xcb-e2e alpha $($script:Chinese) file.txt"
$script:NameB = "xcb-e2e beta-$($script:Emoji).bin"

function Resolve-InputPath {
    param([string]$Path)
    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }
    return [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $Path))
}

function Find-FirstExistingPath {
    param([string[]]$Candidates)
    foreach ($candidate in $Candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
    return $null
}

$script:ExePath = if ($Exe) {
    Resolve-InputPath $Exe
} else {
    Join-Path $script:RepoRoot 'desktop\src-tauri\target\debug\clipboardbridge.exe'
}

$script:GoldenDll = Join-Path $PSScriptRoot 'golden\bin\Release\net8.0\ClipboardBridge.Golden.dll'
$script:CoreDll = Find-FirstExistingPath @(
    (Join-Path $script:RepoRoot 'src\ClipboardBridge.Core\bin\Release\net48\ClipboardBridge.Core.dll'),
    (Join-Path $script:RepoRoot 'src\ClipboardBridge.Core\bin\Debug\net48\ClipboardBridge.Core.dll'),
    (Join-Path $script:RepoRoot 'src\ClipboardBridge.App\bin\Release\net48\ClipboardBridge.Core.dll'),
    (Join-Path $script:RepoRoot 'src\ClipboardBridge.App\bin\Debug\net48\ClipboardBridge.Core.dll')
)

$dotnetCmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
$script:DotnetPath = if ($dotnetCmd) { $dotnetCmd.Source } else {
    Find-FirstExistingPath @(
        (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'),
        (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe')
    )
}

$missing = @()
if (-not (Test-Path -LiteralPath $script:ExePath -PathType Leaf)) { $missing += "app exe: $($script:ExePath)" }
if (-not $script:CoreDll) { $missing += 'old C# Core DLL (build ClipboardBridge.Core Release/net48)' }
if (-not (Test-Path -LiteralPath $script:GoldenDll -PathType Leaf)) { $missing += "golden verifier DLL: $($script:GoldenDll) (dotnet build qa/golden -c Release)" }
if (-not $script:DotnetPath) { $missing += '.NET host (dotnet.exe)' }
if ($missing.Count -gt 0) {
    if ($SkipIfMissing) {
        Write-Host ('SKIP: missing prerequisites: ' + ($missing -join '; '))
        exit 0
    }
    throw ('Missing E2E prerequisites: ' + ($missing -join '; ') + ' . Build them first or pass -SkipIfMissing.')
}

# ---------------------------------------------------------------------------
# Isolated data directory and safety guards
# ---------------------------------------------------------------------------
$script:DataDirWasExplicit = [bool]$DataDir
if (-not $DataDir) {
    $tempRoot = if ($env:TEMP) { $env:TEMP } else { [System.IO.Path]::GetTempPath() }
    $DataDir = Join-Path $tempRoot ("xcb-tauri-e2e-{0}-{1}" -f $script:RunStamp, $PID)
    $script:AutoDataDir = $true
}
$script:DataDir = [System.IO.Path]::GetFullPath($DataDir)

function Test-IsSamePath {
    param([string]$Left, [string]$Right)
    $l = [System.IO.Path]::GetFullPath($Left).TrimEnd('\')
    $r = [System.IO.Path]::GetFullPath($Right).TrimEnd('\')
    return [string]::Equals($l, $r, [System.StringComparison]::OrdinalIgnoreCase)
}

$realData = Join-Path $env:LOCALAPPDATA 'ClipboardBridge'
if (Test-IsSamePath $script:DataDir $realData) {
    throw "Refusing to use the real ClipboardBridge data directory: $realData"
}
$dataTrimmed = $script:DataDir.TrimEnd('\')
if ($dataTrimmed.Length -le 2 -or $dataTrimmed -eq [System.IO.Path]::GetPathRoot($script:DataDir).TrimEnd('\')) {
    throw "Refusing to use a drive/filesystem root as -DataDir: $($script:DataDir)"
}

$willPossiblyDelete = $script:AutoDataDir -or $CleanDataDir
if ($willPossiblyDelete) {
    $repoNorm = $script:RepoRoot.TrimEnd('\')
    $tempNorm = [System.IO.Path]::GetFullPath($env:TEMP).TrimEnd('\')
    if (($repoNorm + '\').StartsWith($dataTrimmed + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a data directory that is the repository root or an ancestor of it: $dataTrimmed"
    }
    if ($dataTrimmed -ieq $tempNorm) {
        throw "Refusing to clean the TEMP root itself: $dataTrimmed"
    }
    if (Test-Path -LiteralPath $script:DataDir) {
        $existingItem = Get-Item -LiteralPath $script:DataDir -Force
        if ($existingItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            throw "Refusing to use a junction/symlink as a disposable -DataDir: $($script:DataDir)"
        }
    }
}

if (Test-Path -LiteralPath $script:DataDir -PathType Leaf) {
    throw "-DataDir points to a file: $($script:DataDir)"
}
if (Test-Path -LiteralPath $script:DataDir -PathType Container) {
    $existingChildren = @(Get-ChildItem -LiteralPath $script:DataDir -Force)
    if ($existingChildren.Count -gt 0) {
        if ($CleanDataDir) {
            Remove-Item -LiteralPath $script:DataDir -Recurse -Force
        }
        else {
            throw "-DataDir must be absent or empty for a clean run: $($script:DataDir). Pick a new directory or pass -CleanDataDir explicitly."
        }
    }
}
else {
    $null = New-Item -ItemType Directory -Path $script:DataDir -Force
}
$script:FixtureDir = Join-Path $script:DataDir 'fixtures'
$script:VerifyDir = Join-Path $script:DataDir 'verify'
$null = New-Item -ItemType Directory -Path $script:FixtureDir -Force
$null = New-Item -ItemType Directory -Path $script:VerifyDir -Force
$script:LogPath = Join-Path $script:DataDir 'logs\bridge.log'
$script:ReceivedRoot = Join-Path $script:DataDir 'Received'
$script:LastClipboardFilesError = ''

# ---------------------------------------------------------------------------
# Logging / report helpers
# ---------------------------------------------------------------------------
function Write-Info {
    param([string]$Message)
    Write-Host $Message
}

function Add-Result {
    param([string]$Id, [string]$Title, [string]$Status, [string]$Details)
    $item = [pscustomobject]@{ Id = $Id; Title = $Title; Status = $Status; Details = $Details }
    [void]$script:Results.Add($item)
    $color = if ($Status -eq 'PASS') { 'Green' } elseif ($Status -eq 'FAIL') { 'Red' } else { 'Yellow' }
    Write-Host ("[{0}] {1} {2} -- {3}" -f $Status, $Id, $Title, $Details) -ForegroundColor $color
}

function Read-BridgeLog {
    if (-not [System.IO.File]::Exists($script:LogPath)) { return '' }
    $fs = $null
    $sr = $null
    try {
        $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
        $fs = [System.IO.File]::Open($script:LogPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
        $sr = New-Object System.IO.StreamReader -ArgumentList $fs, (New-Object System.Text.UTF8Encoding($false)), $true
        return $sr.ReadToEnd()
    }
    finally {
        if ($null -ne $sr) { $sr.Dispose() }
        if ($null -ne $fs) { $fs.Dispose() }
    }
}

function Get-TextTail {
    param([string]$Text, [int]$Lines = 35)
    if (-not $Text) { return '(log is empty or not present)' }
    $parts = @($Text -split "\r?\n" | Where-Object { $_ -ne '' })
    if ($parts.Count -le $Lines) { return ($parts -join "`n") }
    return (($parts | Select-Object -Last $Lines) -join "`n")
}

function Write-FinalReport {
    $passed = @($script:Results | Where-Object { $_.Status -eq 'PASS' }).Count
    $failed = @($script:Results | Where-Object { $_.Status -eq 'FAIL' }).Count
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add('ClipboardBridge Tauri desktop E2E report')
    $lines.Add("GeneratedLocal={0}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'))
    $lines.Add("Exe=$($script:ExePath)")
    $lines.Add("DataDir=$($script:DataDir)")
    $lines.Add("GoldenDll=$($script:GoldenDll)")
    $lines.Add("CoreDll=$($script:CoreDll)")
    $lines.Add("Options: Image=$IncludeImage Chunked=$IncludeChunked")
    $lines.Add("Total=$($script:Results.Count) Passed=$passed Failed=$failed")
    $lines.Add('')
    foreach ($r in $script:Results) {
        $lines.Add(("[{0}] {1} {2} -- {3}" -f $r.Status, $r.Id, $r.Title, $r.Details))
    }
    if ($script:RestoreWarning) {
        $lines.Add('')
        $lines.Add("Clipboard restore warning: $($script:RestoreWarning)")
    }
    if ($failed -gt 0) {
        $lines.Add('')
        $lines.Add('--- bridge.log tail ---')
        $lines.Add((Get-TextTail (Read-BridgeLog) 50))
        $lines.Add('--- end bridge.log tail ---')
    }
    $reportPath = Join-Path $script:DataDir 'e2e-tauri-report.txt'
    try {
        [System.IO.File]::WriteAllLines($reportPath, [string[]]$lines, $script:Utf8NoBom)
    }
    catch {
        Write-Warning "Could not write report: $($_.Exception.Message)"
    }
    Write-Host ''
    Write-Host ("===== E2E RESULT: {0}/{1} passed, {2} failed =====" -f $passed, ($passed + $failed), $failed)
    if ($failed -gt 0) {
        Write-Host '--- last bridge.log lines ---'
        Write-Host (Get-TextTail (Read-BridgeLog) 35)
        Write-Host '--- end log tail ---'
    }
}

# ---------------------------------------------------------------------------
# Clipboard helpers (all in STA)
# ---------------------------------------------------------------------------
function Invoke-ClipboardRetry {
    param([scriptblock]$Action, [string]$Label)
    $last = $null
    for ($attempt = 1; $attempt -le 15; $attempt++) {
        try {
            & $Action
            return
        }
        catch {
            $last = $_
            Start-Sleep -Milliseconds 70
        }
    }
    throw "Clipboard action '$Label' failed after 15 attempts: $($last.Exception.Message)"
}

function Get-ClipboardTextSafe {
    try { return [System.Windows.Forms.Clipboard]::GetText() } catch { return $null }
}

function Get-ClipboardFilesSafe {
    $script:LastClipboardFilesError = ''
    try {
        $list = [System.Windows.Forms.Clipboard]::GetFileDropList()
        $result = @()
        foreach ($entry in $list) { $result += [string]$entry }
        return $result
    }
    catch {
        $script:LastClipboardFilesError = $_.Exception.Message
        return @()
    }
}

function Get-ClipboardHasImageSafe {
    try { return [System.Windows.Forms.Clipboard]::ContainsImage() } catch { return $false }
}

function Set-ClipboardText {
    param([string]$Text)
    Invoke-ClipboardRetry -Label 'SetText' -Action { [System.Windows.Forms.Clipboard]::SetText($Text) }
}

function Set-ClipboardFiles {
    param([string[]]$Paths)
    $collection = New-Object System.Collections.Specialized.StringCollection
    foreach ($p in $Paths) { [void]$collection.Add([string]$p) }
    Invoke-ClipboardRetry -Label 'SetFileDropList' -Action {
        [System.Windows.Forms.Clipboard]::SetFileDropList($collection)
    }
}

function Set-IdleClipboard {
    $idle = "xcb-e2e idle $([guid]::NewGuid().ToString('N'))"
    Set-ClipboardText $idle
    Start-Sleep -Milliseconds 150
}

function Get-ClipboardSnapshotOnce {
    $snap = [pscustomobject]@{
        DataObject = $null
        HasText = $false
        Text = $null
        HasFiles = $false
        Files = @()
        HasImage = $false
        Image = $null
    }
    $snap.DataObject = [System.Windows.Forms.Clipboard]::GetDataObject()
    $snap.HasFiles = [System.Windows.Forms.Clipboard]::ContainsFileDropList()
    if ($snap.HasFiles) {
        $files = @()
        foreach ($f in [System.Windows.Forms.Clipboard]::GetFileDropList()) { $files += [string]$f }
        $snap.Files = $files
        if ($files.Count -eq 0) { $snap.HasFiles = $false }
    }
    $snap.HasImage = [System.Windows.Forms.Clipboard]::ContainsImage()
    if ($snap.HasImage) {
        $img = [System.Windows.Forms.Clipboard]::GetImage()
        if ($null -ne $img) { $snap.Image = $img } else { $snap.HasImage = $false }
    }
    $snap.HasText = [System.Windows.Forms.Clipboard]::ContainsText()
    if ($snap.HasText) { $snap.Text = [System.Windows.Forms.Clipboard]::GetText() }
    return $snap
}

function Save-ClipboardSnapshot {
    $last = $null
    for ($attempt = 1; $attempt -le 8; $attempt++) {
        try { return (Get-ClipboardSnapshotOnce) }
        catch {
            $last = $_
            Start-Sleep -Milliseconds 100
        }
    }
    throw "Could not snapshot the clipboard: $($last.Exception.Message)"
}

function Test-SnapshotVisible {
    param($Snapshot)
    try {
        if ($Snapshot.HasFiles) {
            $now = @()
            foreach ($f in [System.Windows.Forms.Clipboard]::GetFileDropList()) { $now += [string]$f }
            if ($now.Count -eq 0) { return $false }
            return (Test-PathSetEqual $now $Snapshot.Files)
        }
        if ($Snapshot.HasImage) { return [System.Windows.Forms.Clipboard]::ContainsImage() }
        if ($Snapshot.HasText) {
            return ([System.Windows.Forms.Clipboard]::ContainsText() -and
                    [string]::Equals([System.Windows.Forms.Clipboard]::GetText(), $Snapshot.Text, [System.StringComparison]::Ordinal))
        }
        return $false
    }
    catch { return $false }
}

function Restore-ClipboardSnapshot {
    param($Snapshot)
    if ($null -eq $Snapshot) { return }
    $done = $false
    # Best effort 1: put the original IDataObject back, preserving multi-format
    # clipboard data. Some source apps do not support delayed rendering here.
    if ($null -ne $Snapshot.DataObject) {
        try {
            Invoke-ClipboardRetry -Label 'restore original IDataObject' -Action {
                [System.Windows.Forms.Clipboard]::SetDataObject($Snapshot.DataObject, $true)
            }
            Start-Sleep -Milliseconds 100
            if (Test-SnapshotVisible $Snapshot) { $done = $true }
        }
        catch { $done = $false }
    }
    if (-not $done) {
        # Fallback: one primary format, in file > image > text priority.
        if ($Snapshot.HasFiles) {
            Set-ClipboardFiles -Paths $Snapshot.Files
        }
        elseif ($Snapshot.HasImage) {
            Invoke-ClipboardRetry -Label 'restore image' -Action {
                [System.Windows.Forms.Clipboard]::SetImage($Snapshot.Image)
            }
        }
        elseif ($Snapshot.HasText) {
            Set-ClipboardText $Snapshot.Text
        }
        else {
            Invoke-ClipboardRetry -Label 'clear clipboard to original empty state' -Action {
                [System.Windows.Forms.Clipboard]::Clear()
            }
        }
    }
}

# ---------------------------------------------------------------------------
# Envelope / old C# Core / golden helpers
# ---------------------------------------------------------------------------
function Initialize-Core {
    if ($script:CoreLoaded) { return }
    [void][System.Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($script:CoreDll))
    $script:CoreLoaded = $true
}

function New-TransferPackage {
    param([ValidateSet('Text', 'Image')][string]$KindType, [string]$Name, [byte[]]$Payload)
    $pkg = New-Object ClipboardBridge.Core.TransferPackage
    $pkg.Kind = [ClipboardBridge.Core.TransferKind]$KindType
    $pkg.Name = $Name
    $pkg.Payload = $Payload
    return $pkg
}

function Get-EnvelopeHeader {
    param([string]$Text)
    if (-not $Text) { return $null }
    $match = [regex]::Match($Text, '^@@XCB1\|ID=([^|]+)\|P=(\d+)\|N=(\d+)\|T=([FIT])\|')
    if (-not $match.Success) { return $null }
    return [pscustomobject]@{
        Id = $match.Groups[1].Value
        P = [int]$match.Groups[2].Value
        N = [int]$match.Groups[3].Value
        Kind = $match.Groups[4].Value
    }
}

function ConvertFrom-EnvelopeText {
    param([string]$Text)
    $part = $null
    $parseError = ''
    if (-not [ClipboardBridge.Core.EnvelopeCodec]::TryParse($Text, [ref]$part, [ref]$parseError)) {
        throw "Old C# TryParse rejected envelope: $parseError"
    }
    return $part
}

function Invoke-EncodeParts {
    param($Package, [int]$MaxPayloadChars = 0, [int]$ThresholdChars = 0)
    # EncodeParts returns List<string>. Copy it to a real string[] and stop the
    # PowerShell pipeline from treating the list as one scalar object.
    # The two-argument overload only chunks above its built-in 10 MB threshold.
    # Receiver fixtures use the three-argument overload to force several parts
    # with a small threshold (otherwise a few-hundred-byte text is always N=1).
    if ($ThresholdChars -gt 0) {
        $encoded = [ClipboardBridge.Core.EnvelopeCodec]::EncodeParts($Package, $ThresholdChars, $MaxPayloadChars)
    }
    else {
        $encoded = [ClipboardBridge.Core.EnvelopeCodec]::EncodeParts($Package, $MaxPayloadChars)
    }
    $result = New-Object 'System.Collections.Generic.List[string]'
    foreach ($item in $encoded) { $result.Add([string]$item) }
    return ,$result.ToArray()
}

function Invoke-GoldenVerify {
    param([string]$Kind, [string]$Name, [byte[]]$PayloadBytes, [string[]]$Parts)
    $manifest = [ordered]@{
        exports = @(
            [ordered]@{
                id = 'e2e-tauri'
                kind = $Kind
                name = $Name
                payloadBase64 = [Convert]::ToBase64String($PayloadBytes)
                parts = @($Parts)
            }
        )
    }
    $json = $manifest | ConvertTo-Json -Depth 6 -Compress
    $path = Join-Path $script:VerifyDir ("verify-{0}.json" -f [guid]::NewGuid().ToString('N'))
    [System.IO.File]::WriteAllText($path, $json, $script:Utf8NoBom)
    $output = & $script:DotnetPath $script:GoldenDll 'verify' $path 2>&1 | Out-String
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        throw "Old C# golden verifier failed (exit $code): $(($output).Trim())"
    }
    return (($output).Trim())
}

function Get-Sha256Hex {
    param([byte[]]$Bytes)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($Bytes))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Test-BytesEqual {
    param([byte[]]$Left, [byte[]]$Right)
    if ($Left.Length -ne $Right.Length) { return $false }
    return ((Get-Sha256Hex $Left) -eq (Get-Sha256Hex $Right))
}

function Read-ZipEntries {
    param([byte[]]$ZipBytes)
    $zipPath = Join-Path $script:VerifyDir ("payload-{0}.zip" -f [guid]::NewGuid().ToString('N'))
    [System.IO.File]::WriteAllBytes($zipPath, $ZipBytes)
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $items = @()
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName.EndsWith('/')) { continue }
            $stream = $entry.Open()
            $ms = New-Object System.IO.MemoryStream
            try {
                $stream.CopyTo($ms)
                $data = $ms.ToArray()
            }
            finally {
                $ms.Dispose()
                $stream.Dispose()
            }
            $items += [pscustomobject]@{ Name = $entry.FullName; Data = [byte[]]$data }
        }
        return $items
    }
    finally { $archive.Dispose() }
}

function Assert-ZipMatchesFiles {
    param([byte[]]$ZipBytes, [string[]]$SourceFiles)
    $entries = @(Read-ZipEntries $ZipBytes)
    if ($entries.Count -ne $SourceFiles.Count) {
        throw "ZIP entry count mismatch: expected $($SourceFiles.Count), got $($entries.Count) ($((@($entries | ForEach-Object { $_.Name })) -join ', '))."
    }
    foreach ($src in $SourceFiles) {
        $baseName = [System.IO.Path]::GetFileName($src)
        $matches = @($entries | Where-Object { $_.Name -ceq $baseName })
        if ($matches.Count -ne 1) {
            throw "ZIP entry '$baseName' missing/duplicated; got: $((@($entries | ForEach-Object { $_.Name })) -join ', ')."
        }
        $original = [System.IO.File]::ReadAllBytes($src)
        if (-not (Test-BytesEqual $original $matches[0].Data)) {
            throw "ZIP entry '$baseName' content differs from source file."
        }
    }
    return $entries.Count
}

function Assert-SentFilePackage {
    param($Group, [string[]]$SourceFiles, [string]$ExpectedName)
    $asm = New-Object ClipboardBridge.Core.EnvelopeAssembler
    $last = $null
    foreach ($raw in $Group.Parts) {
        $part = ConvertFrom-EnvelopeText ([string]$raw)
        $last = $asm.AddPart($part)
    }
    if ($null -eq $last -or -not $last.Complete -or $null -eq $last.Package) {
        throw 'Old C# assembler did not reach Complete for sender output.'
    }
    $pkg = $last.Package
    if ($pkg.Kind -ne [ClipboardBridge.Core.TransferKind]::Files) {
        throw "Sender package kind mismatch: expected Files, got $($pkg.Kind)."
    }
    if ($pkg.Name -cne $ExpectedName) {
        throw "Sender package name mismatch: expected '$ExpectedName', got '$($pkg.Name)'."
    }
    $zipBytes = [byte[]]$pkg.Payload
    $entryCount = Assert-ZipMatchesFiles $zipBytes $SourceFiles
    $verifyText = Invoke-GoldenVerify -Kind 'F' -Name $ExpectedName -PayloadBytes $zipBytes -Parts $Group.Parts
    return [pscustomobject]@{
        Payload = $zipBytes
        Entries = $entryCount
        Verify = $verifyText
    }
}

# ---------------------------------------------------------------------------
# Wait helpers
# ---------------------------------------------------------------------------
function Assert-AppAlive {
    if ($null -ne $script:BridgeProc) {
        $script:BridgeProc.Refresh()
        if ($script:BridgeProc.HasExited) {
            throw "clipboardbridge.exe exited unexpectedly (exit code $($script:BridgeProc.ExitCode)). Log tail:`n$(Get-TextTail (Read-BridgeLog) 20)"
        }
    }
}

function Wait-Until {
    param([scriptblock]$Condition, [double]$TimeoutSec, [string]$Description)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
        Assert-AppAlive
        $value = & $Condition
        if ($value) { return $value }
        Start-Sleep -Milliseconds 65
    }
    throw "Timed out after $TimeoutSec s waiting for: $Description"
}

function Wait-EnvelopeGroup {
    param([ValidateSet('F', 'I', 'T')][string]$Kind, [double]$TimeoutSec)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $id = $null
    $total = 0
    $seen = @{}
    $firstSeen = @{}
    $order = @()
    $lastText = $null
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
        Assert-AppAlive
        $text = Get-ClipboardTextSafe
        $lastText = $text
        if ($text) {
            $hdr = Get-EnvelopeHeader $text
            if ($null -ne $hdr -and $hdr.Kind -eq $Kind) {
                if ($null -eq $id) {
                    if ($hdr.N -lt 1 -or $hdr.N -gt 128 -or $hdr.P -lt 1 -or $hdr.P -gt $hdr.N) {
                        throw "Sender wrote invalid P/N header: P=$($hdr.P) N=$($hdr.N)"
                    }
                    $id = $hdr.Id
                    $total = $hdr.N
                }
                elseif ($hdr.Id -ne $id) {
                    # A different transfer while waiting for ours: ignore it until timeout.
                    $text = $null
                }
                if ($text -and $hdr.Id -eq $id) {
                    $slot = [int]$hdr.P
                    if ($hdr.N -ne $total) { throw "Inconsistent N for id ${id}: saw $total then $($hdr.N)." }
                    if (-not $seen.ContainsKey($slot)) {
                        $seen[$slot] = $text
                        $firstSeen[$slot] = $sw.ElapsedMilliseconds
                        $order += $slot
                        if ($seen.Count -eq $total) {
                            $parts = @()
                            for ($p = 1; $p -le $total; $p++) { $parts += [string]$seen[$p] }
                            return [pscustomobject]@{
                                Id = $id
                                Kind = $Kind
                                Total = $total
                                Parts = $parts
                                Order = $order
                                FirstSeenMs = $firstSeen
                                ElapsedMs = $sw.ElapsedMilliseconds
                            }
                        }
                    }
                }
            }
        }
        Start-Sleep -Milliseconds 45
    }
    $observed = if ($order.Count -gt 0) { $order -join ',' } else { '(none)' }
    throw "Timed out after $TimeoutSec s waiting for T=$Kind envelope group; id=$id collected=$($seen.Count)/$total parts=[$observed]. Last clipboard prefix: $((Get-TextTail ([string]$lastText) 1).Substring(0, [Math]::Min(70, (Get-TextTail ([string]$lastText) 1).Length)))"
}

function Wait-NativeFilesRestored {
    param([string[]]$OriginalPaths, [double]$TimeoutSec = 8)
    return (Wait-Until -TimeoutSec $TimeoutSec -Description 'sender native FileDropList restore' -Condition {
        $actual = @(Get-ClipboardFilesSafe)
        return (Test-PathSetEqual $actual $OriginalPaths)
    })
}

# ---------------------------------------------------------------------------
# Path comparison helpers (used by clipboard assertions)
# ---------------------------------------------------------------------------
function ConvertTo-PathKey {
    param([string]$Path)
    try { return [System.IO.Path]::GetFullPath($Path).TrimEnd('\').ToLowerInvariant() }
    catch { return ([string]$Path).TrimEnd('\').ToLowerInvariant() }
}

function Test-PathSetEqual {
    param([string[]]$Actual, [string[]]$Expected)
    if ($Actual.Count -ne $Expected.Count) { return $false }
    $normalizedActual = @($Actual | ForEach-Object { ConvertTo-PathKey $_ })
    foreach ($item in $Expected) {
        $key = ConvertTo-PathKey $item
        if ($normalizedActual -notcontains $key) { return $false }
    }
    return $true
}

function Assert-PathSetEqual {
    param([string[]]$Actual, [string[]]$Expected, [string]$Label)
    if (-not (Test-PathSetEqual $Actual $Expected)) {
        throw "$Label mismatch: expected [$($Expected -join '; ')], got [$($Actual -join '; ')]."
    }
}

function Wait-ClipboardFilesEqual {
    param([string[]]$Expected, [double]$TimeoutSec, [string]$Description)
    try {
        [void](Wait-Until -TimeoutSec $TimeoutSec -Description $Description -Condition {
            $actual = @(Get-ClipboardFilesSafe)
            return (Test-PathSetEqual $actual $Expected)
        })
    }
    catch {
        $actual = @(Get-ClipboardFilesSafe)
        $hasFiles = try { [System.Windows.Forms.Clipboard]::ContainsFileDropList() } catch { "ERR:$($_.Exception.Message)" }
        $text = Get-ClipboardTextSafe
        $textLen = if ($null -eq $text) { -1 } else { ([string]$text).Length }
        $formats = try { ([System.Windows.Forms.Clipboard]::GetDataObject()).GetFormats($false) -join ',' } catch { "ERR:$($_.Exception.Message)" }
        $rawDrop = try { ([System.Windows.Forms.Clipboard]::GetDataObject()).GetData([System.Windows.Forms.DataFormats]::FileDrop) } catch { "ERR:$($_.Exception.Message)" }
        $rawDropInfo = if ($rawDrop -is [string[]]) { "string[$($rawDrop.Count)]: $($rawDrop -join '; ')" } elseif ($null -eq $rawDrop) { 'null' } else { "$($rawDrop.GetType().FullName): $rawDrop" }
        throw "$($_.Exception.Message) Actual FileDropList=[$($actual -join '; ')]; ContainsFileDropList=$hasFiles; ClipboardError=[$script:LastClipboardFilesError]; TextLength=$textLen; Formats=[$formats]; RawFileDrop=$rawDropInfo; Expected=[$($Expected -join '; ')]."
    }
}

function Assert-ExtractedFlatFiles {
    param([string]$Directory, [string[]]$SourceFiles)
    $actualFiles = @(Get-ChildItem -LiteralPath $Directory -Recurse -File -Force)
    if ($actualFiles.Count -ne $SourceFiles.Count) {
        throw "Expected $($SourceFiles.Count) extracted files in $Directory, got $($actualFiles.Count)."
    }
    foreach ($src in $SourceFiles) {
        $target = Join-Path $Directory ([System.IO.Path]::GetFileName($src))
        if (-not [System.IO.File]::Exists($target)) { throw "Extracted file missing: $target" }
        if (-not (Test-BytesEqual ([System.IO.File]::ReadAllBytes($src)) ([System.IO.File]::ReadAllBytes($target)))) {
            throw "Extracted file content differs: $target"
        }
    }
    return $actualFiles.Count
}

function Wait-ReceiveCompletedLog {
    param([string]$Id, [double]$TimeoutSec)
    $pattern = '(?m)^.*completed id=' + [regex]::Escape($Id) + ' kind=\S+ saved=(true|false) restored=(true|false)\s*$'
    $line = Wait-Until -TimeoutSec $TimeoutSec -Description "receiver log line completed id=$Id" -Condition {
        $m = [regex]::Match((Read-BridgeLog), $pattern)
        if ($m.Success) { return $m.Value }
        return $null
    }
    $m2 = [regex]::Match([string]$line, 'saved=(true|false) restored=(true|false)')
    return [pscustomobject]@{
        Line = [string]$line
        Saved = $m2.Groups[1].Value
        Restored = $m2.Groups[2].Value
    }
}

# ---------------------------------------------------------------------------
# App lifecycle and settings helpers
# ---------------------------------------------------------------------------
function Stop-Bridge {
    if ($null -eq $script:BridgeProc) { return }
    $proc = $script:BridgeProc
    $script:BridgeProc = $null
    try {
        $proc.Refresh()
        if (-not $proc.HasExited) {
            Stop-Process -Id $proc.Id -Force -ErrorAction Stop
            Wait-Process -Id $proc.Id -Timeout 10 -ErrorAction SilentlyContinue
        }
    }
    catch {
        # It may already have exited; never let cleanup mask test results.
    }
    Start-Sleep -Milliseconds 200
}

function Stop-ExistingBridgeProcesses {
    $processName = [System.IO.Path]::GetFileNameWithoutExtension($script:ExePath)
    $existing = @(Get-Process -Name $processName -ErrorAction SilentlyContinue)
    if ($existing.Count -eq 0) { return }
    $desc = @()
    foreach ($p in $existing) {
        $pPath = try { $p.Path } catch { '<path unavailable>' }
        $desc += "PID=$($p.Id) path=$pPath"
    }
    if (-not $StopExisting) {
        throw "Existing $processName process(es) detected: $($desc -join '; '). Close the running ClipboardBridge (single-instance may swallow this launch), or rerun with -StopExisting to stop same-named processes."
    }
    Write-Info ("Stopping existing $processName process(es): " + ($desc -join '; '))
    foreach ($p in $existing) {
        try {
            Stop-Process -Id $p.Id -Force -ErrorAction Stop
            Wait-Process -Id $p.Id -Timeout 10 -ErrorAction SilentlyContinue
        }
        catch { }
    }
    Start-Sleep -Milliseconds 300
}

function Set-TestSettings {
    param([ValidateSet('sender', 'receiver')][string]$Mode, [hashtable]$Overrides = @{})
    $obj = [ordered]@{ mode = $Mode }
    foreach ($key in $Overrides.Keys) { $obj[$key] = $Overrides[$key] }
    $json = $obj | ConvertTo-Json -Compress
    $settingsPath = Join-Path $script:DataDir 'settings.json'
    [System.IO.File]::WriteAllText($settingsPath, $json, $script:Utf8NoBom)
}

function Start-Bridge {
    param([ValidateSet('sender', 'receiver')][string]$Mode)
    Stop-Bridge
    $beforeLog = Read-BridgeLog
    $beforeSetup = [regex]::Matches($beforeLog, 'app: setup complete').Count
    $beforeLoop = [regex]::Matches($beforeLog, 'actor loop started').Count

    $previousData = [Environment]::GetEnvironmentVariable('CLIPBOARD_BRIDGE_DATA', 'Process')
    try {
        [Environment]::SetEnvironmentVariable('CLIPBOARD_BRIDGE_DATA', $script:DataDir, 'Process')
        $proc = Start-Process -FilePath $script:ExePath -WorkingDirectory (Split-Path -Parent $script:ExePath) `
            -WindowStyle Hidden -PassThru
    }
    finally {
        [Environment]::SetEnvironmentVariable('CLIPBOARD_BRIDGE_DATA', $previousData, 'Process')
    }
    $script:BridgeProc = $proc
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $ready = $false
    while ($sw.Elapsed.TotalSeconds -lt $StartupTimeoutSec) {
        $proc.Refresh()
        if ($proc.HasExited) {
            throw "clipboardbridge.exe exited during startup (exit code $($proc.ExitCode)). Another instance/data-dir issue or startup panic? Log tail:`n$(Get-TextTail (Read-BridgeLog) 30)"
        }
        $log = Read-BridgeLog
        $setup = [regex]::Matches($log, 'app: setup complete').Count
        $loop = [regex]::Matches($log, 'actor loop started').Count
        if ($setup -gt $beforeSetup -and $loop -gt $beforeLoop) { $ready = $true; break }
        Start-Sleep -Milliseconds 130
    }
    if (-not $ready) {
        throw "Timed out after $StartupTimeoutSec s waiting for app startup logs (setup complete + actor loop started). Check process/data directory. Log tail:`n$(Get-TextTail (Read-BridgeLog) 30)"
    }
    Start-Sleep -Milliseconds 300
    Write-Info ("Started PID=$($proc.Id) mode=$Mode data=$($script:DataDir)")
}

# ---------------------------------------------------------------------------
# Fixture helpers (all generated on the fly inside the isolated DataDir)
# ---------------------------------------------------------------------------
function Write-RandomFixture {
    param([string]$Path, [int]$Size)
    $bytes = New-Object byte[] $Size
    $rng = New-Object System.Security.Cryptography.RNGCryptoServiceProvider
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    [System.IO.File]::WriteAllBytes($Path, $bytes)
}

function New-ExampleBitmap {
    param([int]$Width = 96, [int]$Height = 64)
    $bmp = New-Object System.Drawing.Bitmap -ArgumentList $Width, $Height
    $graphics = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $graphics.Clear([System.Drawing.Color]::FromArgb(255, 36, 112, 180))
        $pen = New-Object System.Drawing.Pen -ArgumentList ([System.Drawing.Color]::FromArgb(255, 250, 190, 40)), 5
        try { $graphics.DrawLine($pen, 5, 5, $Width - 6, $Height - 6) } finally { $pen.Dispose() }
    }
    finally { $graphics.Dispose() }
    return $bmp
}

function New-ExamplePngBytes {
    param([int]$Width = 96, [int]$Height = 64)
    $bmp = New-ExampleBitmap -Width $Width -Height $Height
    $ms = New-Object System.IO.MemoryStream
    try {
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        return [byte[]]$ms.ToArray()
    }
    finally {
        $ms.Dispose()
        $bmp.Dispose()
    }
}

function Get-ImageBytesInfo {
    param([byte[]]$Bytes)
    $kind = 'unknown'
    if ($Bytes.Length -ge 8 -and $Bytes[0] -eq 0x89 -and $Bytes[1] -eq 0x50 -and $Bytes[2] -eq 0x4E -and $Bytes[3] -eq 0x47) {
        $kind = 'png'
    }
    elseif ($Bytes.Length -ge 3 -and $Bytes[0] -eq 0xFF -and $Bytes[1] -eq 0xD8 -and $Bytes[2] -eq 0xFF) {
        $kind = 'jpeg'
    }
    else { throw "Sender image payload is neither PNG nor JPEG (first bytes: $(([BitConverter]::ToString($Bytes, 0, [Math]::Min(8, $Bytes.Length))))) ." }
    $ms = New-Object System.IO.MemoryStream -ArgumentList (, $Bytes)
    $img = $null
    try {
        $img = [System.Drawing.Image]::FromStream($ms)
        return [pscustomobject]@{ Kind = $kind; Width = $img.Width; Height = $img.Height; ByteLength = $Bytes.Length }
    }
    finally {
        if ($null -ne $img) { $img.Dispose() }
        $ms.Dispose()
    }
}

# ---------------------------------------------------------------------------
# Sender test cases
# ---------------------------------------------------------------------------
function Send-FilesCase {
    param([string[]]$SourceFiles, [string]$ExpectedName)
    Set-IdleClipboard
    $paths = @($SourceFiles | ForEach-Object { [System.IO.Path]::GetFullPath($_) })
    Set-ClipboardFiles -Paths $paths
    $group = Wait-EnvelopeGroup -Kind 'F' -TimeoutSec $StepTimeoutSec
    $verified = Assert-SentFilePackage -Group $group -SourceFiles $paths -ExpectedName $ExpectedName
    [void](Wait-NativeFilesRestored -OriginalPaths $paths -TimeoutSec 8)
    return "id=$($group.Id) blocks=$($group.Total) name='$ExpectedName' zip=$($verified.Payload.Length)B entries=$($verified.Entries) csharpGolden=OK nativeRestore=OK"
}

function Send-ImageCase {
    Set-IdleClipboard
    $bmp = New-ExampleBitmap -Width 96 -Height 64
    try {
        Invoke-ClipboardRetry -Label 'SetImage' -Action { [System.Windows.Forms.Clipboard]::SetImage($bmp) }
    }
    finally { $bmp.Dispose() }
    $group = Wait-EnvelopeGroup -Kind 'I' -TimeoutSec $StepTimeoutSec
    $asm = New-Object ClipboardBridge.Core.EnvelopeAssembler
    $last = $null
    foreach ($raw in $group.Parts) {
        $part = ConvertFrom-EnvelopeText ([string]$raw)
        $last = $asm.AddPart($part)
    }
    if ($null -eq $last -or -not $last.Complete -or $null -eq $last.Package) {
        throw 'Old C# assembler did not reach Complete for sender image output.'
    }
    $pkg = $last.Package
    if ($pkg.Kind -ne [ClipboardBridge.Core.TransferKind]::Image) { throw "Sender package kind mismatch: $($pkg.Kind)." }
    $payload = [byte[]]$pkg.Payload
    $info = Get-ImageBytesInfo -Bytes $payload
    if ($info.Width -ne 96 -or $info.Height -ne 64) {
        throw "Sender image dimensions changed: got $($info.Width)x$($info.Height), expected 96x64."
    }
    $verify = Invoke-GoldenVerify -Kind 'I' -Name $pkg.Name -PayloadBytes $payload -Parts $group.Parts
    [void](Wait-Until -TimeoutSec 8 -Description 'sender restored native bitmap after ~1.5 s' -Condition {
        $hasImg = Get-ClipboardHasImageSafe
        $txt = Get-ClipboardTextSafe
        return ($hasImg -and $null -eq (Get-EnvelopeHeader ([string]$txt)))
    })
    return "id=$($group.Id) blocks=$($group.Total) image=$($info.Kind) $($info.Width)x$($info.Height) payload=$($payload.Length)B name='$($pkg.Name)' csharpGolden=OK nativeImageRestore=OK"
}

function Send-ChunkedFileCase {
    Set-IdleClipboard
    $paths = @([System.IO.Path]::GetFullPath($script:FixtureChunk))
    Set-ClipboardFiles -Paths $paths
    $group = Wait-EnvelopeGroup -Kind 'F' -TimeoutSec ([Math]::Max($StepTimeoutSec, 30))
    if ($group.Total -lt 2) {
        throw "Chunking was expected for the incompressible $([System.IO.FileInfo]$paths[0]).Length B file with threshold=1 MB / payloadChars=600000, but sender emitted N=$($group.Total)."
    }
    if (($group.Order -join ',') -ne ((1..$group.Total) -join ',')) {
        throw "Sender block order was not P=1..N: first-seen order [$($group.Order -join ',')], N=$($group.Total)."
    }
    $gaps = @()
    for ($p = 2; $p -le $group.Total; $p++) {
        $gaps += [int]($group.FirstSeenMs[$p] - $group.FirstSeenMs[$p - 1])
    }
    $tooFast = @($gaps | Where-Object { $_ -lt 150 })
    if ($tooFast.Count -gt 0) {
        throw "Sender blocks arrived faster than the 300 ms pacing allows (observed gaps ms: $($gaps -join ','))."
    }
    $expectedName = [System.IO.Path]::GetFileName($paths[0])
    $verified = Assert-SentFilePackage -Group $group -SourceFiles $paths -ExpectedName $expectedName
    [void](Wait-NativeFilesRestored -OriginalPaths $paths -TimeoutSec 12)
    return "id=$($group.Id) blocks=$($group.Total) order=1..N gapsMs=[$($gaps -join ',')] zip=$($verified.Payload.Length)B entries=$($verified.Entries) csharpGolden=OK nativeRestore=OK"
}

# ---------------------------------------------------------------------------
# Receiver test cases
# ---------------------------------------------------------------------------
function Send-EnvelopePartsToClipboard {
    param([string[]]$Parts, [int]$GapMs = 400)
    for ($i = 0; $i -lt $Parts.Count; $i++) {
        Set-ClipboardText $Parts[$i]
        if ($i -lt ($Parts.Count - 1)) { Start-Sleep -Milliseconds $GapMs }
    }
}

function Receive-TextCase {
    Set-IdleClipboard
    $text = "xcb-e2e receiver text $($script:Chinese) $($script:Emoji)`r`n"
    for ($i = 0; $i -lt 16; $i++) {
        $text += [guid]::NewGuid().ToString('N') + " $($script:Chinese) row $i`r`n"
    }
    $payload = [System.Text.Encoding]::UTF8.GetBytes($text)
    $pkg = New-TransferPackage -KindType Text -Name '' -Payload $payload
    $parts = Invoke-EncodeParts -Package $pkg -MaxPayloadChars 160 -ThresholdChars 160
    if ($parts.Count -lt 2) { throw "Old C# fixture did not split into multiple T parts (N=$($parts.Count))." }
    $first = ConvertFrom-EnvelopeText $parts[0]
    $id = [string]$first.Id
    Send-EnvelopePartsToClipboard -Parts $parts -GapMs 400
    [void](Wait-Until -TimeoutSec $StepTimeoutSec -Description 'receiver restored original Unicode text after multi-part assembly' -Condition {
        return [string]::Equals([string](Get-ClipboardTextSafe), $text, [System.StringComparison]::Ordinal)
    })
    $done = Wait-ReceiveCompletedLog -Id $id -TimeoutSec 5
    if ($done.Restored -ne 'true') { throw "Receiver completed T session with restored=$($done.Restored): $($done.Line)" }
    $dir = Join-Path $script:ReceivedRoot $id
    if (Test-Path -LiteralPath $dir) { throw "T text session unexpectedly created $dir (v2 keeps text only in memory)." }
    return "id=$id kind=T parts=$($parts.Count) bytes=$($payload.Length) clipboardTextRestored=OK noReceivedDir=OK log='saved=$($done.Saved) restored=$($done.Restored)'"
}

function Receive-FilesCase {
    param([string[]]$SourceFiles)
    Set-IdleClipboard
    $paths = @($SourceFiles | ForEach-Object { [System.IO.Path]::GetFullPath($_) })
    $pkg = [ClipboardBridge.Core.ArchiveHelper]::PackPaths([string[]]$paths)
    $parts = Invoke-EncodeParts -Package $pkg -MaxPayloadChars 0
    if ($parts.Count -ne 1) { throw "Old C# file fixture unexpectedly has $($parts.Count) parts; test expects one complete envelope." }
    $first = ConvertFrom-EnvelopeText ([string]$parts[0])
    $id = [string]$first.Id
    Set-ClipboardText ([string]$parts[0])
    $done = Wait-ReceiveCompletedLog -Id $id -TimeoutSec $StepTimeoutSec
    if ($done.Restored -ne 'true') { throw "Receiver completed F session with restored=$($done.Restored): $($done.Line)" }
    $recvDir = Join-Path $script:ReceivedRoot $id
    if (-not (Test-Path -LiteralPath $recvDir -PathType Container)) { throw "Receiver did not create $recvDir." }
    $count = Assert-ExtractedFlatFiles -Directory $recvDir -SourceFiles $paths
    $expectedRestored = @($paths | ForEach-Object { Join-Path $recvDir ([System.IO.Path]::GetFileName($_)) })
    Wait-ClipboardFilesEqual -Expected $expectedRestored -TimeoutSec 6 -Description 'receiver FileDropList restoration'
    $actualRestored = @(Get-ClipboardFilesSafe)
    Assert-PathSetEqual -Actual $actualRestored -Expected $expectedRestored -Label 'restored FileDropList'
    $envTitle = if ($paths.Count -eq 1) { [System.IO.Path]::GetFileName($paths[0]) } else { "2 $([char]0x9879)" }
    return "id=$id kind=F name='$envTitle' extracted=$count forwardedFiles=[$($actualRestored -join '; ')] log='saved=$($done.Saved) restored=$($done.Restored)'"
}

function Receive-ImageCase {
    Set-IdleClipboard
    $png = New-ExamplePngBytes -Width 96 -Height 64
    $name = "xcb-e2e-image-$($script:RunStamp).png"
    $pkg = New-TransferPackage -KindType Image -Name $name -Payload $png
    $parts = Invoke-EncodeParts -Package $pkg -MaxPayloadChars 0
    if ($parts.Count -ne 1) { throw "Old C# PNG fixture unexpectedly has $($parts.Count) parts." }
    $first = ConvertFrom-EnvelopeText ([string]$parts[0])
    $id = [string]$first.Id
    Set-ClipboardText ([string]$parts[0])
    $done = Wait-ReceiveCompletedLog -Id $id -TimeoutSec $StepTimeoutSec
    if ($done.Restored -ne 'true') { throw "Receiver completed I session with restored=$($done.Restored): $($done.Line)" }
    $recvDir = Join-Path $script:ReceivedRoot $id
    if (-not (Test-Path -LiteralPath $recvDir -PathType Container)) { throw "Receiver did not create $recvDir." }
    $files = @(Get-ChildItem -LiteralPath $recvDir -File -Force)
    if ($files.Count -ne 1) { throw "Expected one saved image file in $recvDir, got $($files.Count)." }
    $written = $files[0]
    if (-not (Test-BytesEqual ([System.IO.File]::ReadAllBytes($written.FullName)) $png)) {
        throw "Saved image bytes differ from the PNG payload: $($written.FullName)"
    }
    $expectedPath = [string]$written.FullName
    [void](Wait-Until -TimeoutSec 8 -Description 'receiver clipboard contains bitmap AND image file drop' -Condition {
        $hasImg = Get-ClipboardHasImageSafe
        $nowFiles = @(Get-ClipboardFilesSafe)
        return ($hasImg -and (Test-PathSetEqual $nowFiles @($expectedPath)))
    })
    $img = [System.Windows.Forms.Clipboard]::GetImage()
    if ($null -eq $img) { throw 'Clipboard.ContainsImage was true, but GetImage returned null.' }
    try {
        if ($img.Width -ne 96 -or $img.Height -ne 64) { throw "Clipboard image dimensions changed: $($img.Width)x$($img.Height)." }
    }
    finally { $img.Dispose() }
    $actualFiles = @(Get-ClipboardFilesSafe)
    return "id=$id kind=I savedFile='$($written.Name)' bytes=$($png.Length) clipboardBitmap=96x64 clipboardFileDrop=[$($actualFiles -join '; ')] log='saved=$($done.Saved) restored=$($done.Restored)'"
}

# ---------------------------------------------------------------------------
# Test orchestration
# ---------------------------------------------------------------------------
function Invoke-Case {
    param([string]$Id, [string]$Title, [scriptblock]$Body)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        $out = & $Body
        $detail = ((@($out) | ForEach-Object { [string]$_ }) -join '; ')
        $sw.Stop()
        Add-Result -Id $Id -Title $Title -Status 'PASS' -Details ("{0} ({1} ms)" -f $detail, $sw.ElapsedMilliseconds)
        return $true
    }
    catch {
        $sw.Stop()
        Add-Result -Id $Id -Title $Title -Status 'FAIL' -Details ("{0} ({1} ms)" -f $_.Exception.Message, $sw.ElapsedMilliseconds)
        $script:HasFailure = $true
        return $false
    }
}

function New-TestFixtures {
    $script:FixtureSingle = Join-Path $script:FixtureDir $script:SingleName
    $script:FixtureA = Join-Path $script:FixtureDir $script:NameA
    $script:FixtureB = Join-Path $script:FixtureDir $script:NameB
    Write-RandomFixture -Path $script:FixtureSingle -Size 2048
    Write-RandomFixture -Path $script:FixtureA -Size 4096
    Write-RandomFixture -Path $script:FixtureB -Size 1537
    if ($IncludeChunked) {
        $script:FixtureChunk = Join-Path $script:FixtureDir 'xcb-e2e-chunk.bin'
        Write-RandomFixture -Path $script:FixtureChunk -Size 1250000
    }
}

function Invoke-Suite {
    Initialize-Core
    New-TestFixtures
    Stop-ExistingBridgeProcesses

    Write-Info '--- Sender phase: minimal settings {"mode":"sender"} ---'
    Set-TestSettings -Mode 'sender'
    Start-Bridge -Mode 'sender'

    if (-not (Invoke-Case 'S-01' 'sender leaves plain text untouched (v2 S3; no T=T sender envelope)' {
        Set-IdleClipboard
        $plain = "xcb-e2e plain sender text $($script:Chinese) $($script:Emoji) " + [guid]::NewGuid().ToString('N')
        Set-ClipboardText $plain
        Start-Sleep -Milliseconds 900
        $got = Get-ClipboardTextSafe
        if (-not [string]::Equals([string]$got, $plain, [System.StringComparison]::Ordinal)) {
            throw 'Sender modified plain clipboard text (v2 S3 forbids packing text).'
        }
        for ($i = 0; $i -lt 5; $i++) {
            $now = Get-ClipboardTextSafe
            if ($null -ne (Get-EnvelopeHeader ([string]$now))) { throw 'Sender unexpectedly generated an envelope for plain text.' }
            Start-Sleep -Milliseconds 80
        }
        return 'plain text byte-for-byte unchanged for ~1.3 s; no envelope emitted'
    })) { return }

    if (-not (Invoke-Case 'S-F1' 'sender single file -> verified F envelope + native FileDrop restore' {
        Send-FilesCase -SourceFiles @($script:FixtureSingle) -ExpectedName $script:SingleName
    })) { return }

    if (-not (Invoke-Case 'S-F2' 'sender two Unicode-named files -> multi-top-level F package name and restore' {
        Send-FilesCase -SourceFiles @($script:FixtureA, $script:FixtureB) -ExpectedName ("2 {0}" -f [char]0x9879)
    })) { return }

    if ($IncludeImage) {
        if (-not (Invoke-Case 'S-I1' 'sender opaque bitmap -> T=I envelope, decodable image, native image restore' {
            Send-ImageCase
        })) { return }
    }

    if ($IncludeChunked) {
        Write-Info '--- Sender chunking phase: threshold=1 MB, payloadChars=600000, interval=300 ms ---'
        Stop-Bridge
        Set-TestSettings -Mode 'sender' -Overrides @{
            chunkThresholdMegabytes = 1
            chunkPayloadChars = 600000
            chunkIntervalMs = 300
        }
        Start-Bridge -Mode 'sender'
        if (-not (Invoke-Case 'S-C1' 'sender forces N>1 chunks in order with ~300 ms pacing; packaging/reassembly intact' {
            Send-ChunkedFileCase
        })) { return }
    }

    Write-Info '--- Receiver phase: minimal settings {"mode":"receiver"} ---'
    Stop-Bridge
    Set-TestSettings -Mode 'receiver'
    Start-Bridge -Mode 'receiver'

    if (-not (Invoke-Case 'R-T1' 'receiver multi-part T=T envelope -> restored Unicode text + no Received dir' {
        Receive-TextCase
    })) { return }

    if (-not (Invoke-Case 'R-F1' 'receiver F envelope -> Received/<ID> extraction + FileDropList restore' {
        Receive-FilesCase -SourceFiles @($script:FixtureSingle)
    })) { return }

    if (-not (Invoke-Case 'R-F2' 'receiver two-file F envelope -> two extracted files + two paths restored' {
        Receive-FilesCase -SourceFiles @($script:FixtureA, $script:FixtureB)
    })) { return }

    if ($IncludeImage) {
        if (-not (Invoke-Case 'R-I1' 'receiver PNG I envelope -> Received/<ID>/<name>.png, bitmap+file restore' {
            Receive-ImageCase
        })) { return }
    }
}

# ---------------------------------------------------------------------------
# Entry point: snapshot clipboard, run, always stop app / restore clipboard.
# ---------------------------------------------------------------------------
Write-Info "ClipboardBridge Tauri E2E: exe=$($script:ExePath)"
Write-Info "Isolated data dir: $($script:DataDir)"
try {
    $script:ClipboardSnapshot = Save-ClipboardSnapshot
    $script:ClipboardSnapshotTaken = $true
    Invoke-Suite
}
catch {
    if (-not $script:HasFailure) {
        Add-Result -Id 'RUN' -Title 'harness/setup failure' -Status 'FAIL' -Details $_.Exception.Message
        $script:HasFailure = $true
    }
    Write-Warning "E2E aborted: $($_.Exception.Message)"
}
finally {
    try { Stop-Bridge } catch { Write-Warning "Could not stop app: $($_.Exception.Message)" }
    if ($script:ClipboardSnapshotTaken) {
        try { Restore-ClipboardSnapshot -Snapshot $script:ClipboardSnapshot }
        catch {
            $script:RestoreWarning = $_.Exception.Message
            Write-Warning "Could not fully restore the original clipboard: $($script:RestoreWarning)"
        }
        if ($null -ne $script:ClipboardSnapshot -and $null -ne $script:ClipboardSnapshot.Image) {
            try { $script:ClipboardSnapshot.Image.Dispose() } catch { }
        }
    }
    Write-FinalReport

    $deleteAfter = $false
    if ($script:AutoDataDir) { $deleteAfter = $true }
    if ($CleanDataDir) { $deleteAfter = $true }
    if ($KeepData) { $deleteAfter = $false }
    if ($script:HasFailure -and $script:AutoDataDir -and -not $CleanDataDir) {
        # Keep an auto-created temp dir on failure for logs/report; pass -CleanDataDir to override.
        $deleteAfter = $false
    }
    if ($deleteAfter) {
        try {
            if (Test-Path -LiteralPath $script:DataDir) {
                Remove-Item -LiteralPath $script:DataDir -Recurse -Force
            }
            Write-Info "Removed test data dir: $($script:DataDir)"
        }
        catch {
            Write-Warning "Could not remove test data dir $($script:DataDir): $($_.Exception.Message)"
        }
    }
    else {
        Write-Info "Artifacts retained: $($script:DataDir)"
        Write-Info "Report: $(Join-Path $script:DataDir 'e2e-tauri-report.txt')"
        Write-Info "App log: $($script:LogPath)"
    }
}

if ($script:HasFailure) { exit 1 }
exit 0
