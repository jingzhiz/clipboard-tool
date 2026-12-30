param(
    [string]$Exe = '',
    [int]$AliveSeconds = 3,
    [switch]$KeepData
)

# 剪贴桥单文件 standalone 冒烟（锁屏安全）：不读写真实剪贴板、不注入按键。
# 预置发送端模式与新格式分块设置；使用隔离的 CLIPBOARD_BRIDGE_DATA。不触碰真实剪贴板与键盘。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Exe)) { $Exe = Join-Path $root 'artifacts\ClipboardBridge.exe' }
if (-not (Test-Path -LiteralPath $Exe)) { throw "找不到单文件 exe：$Exe" }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$dataDir = Join-Path $root ".tmp\qa-standalone-$stamp-$PID"
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null

$settingsPath = Join-Path $dataDir 'settings.json'
$initial = [ordered]@{
    mode = 'sender'
    chunkThresholdMegabytes = 12
    chunkPayloadChars = 2097152
    autoRestoreOnReceive = $true
    autoPackFiles = $true
    autoPackImages = $true
    autoStart = $false
}
($initial | ConvertTo-Json) | Set-Content -LiteralPath $settingsPath -Encoding utf8

$script:pass = 0
$script:fail = 0
function Check([string]$name, [bool]$condition, [string]$detail = '') {
    if ($condition) {
        $script:pass++
        Write-Host "[PASS] $name"
    }
    else {
        $script:fail++
        Write-Host "[FAIL] $name $detail"
    }
}

if (-not ('QaSmokeWindowProbe' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class QaSmokeWindowProbe {
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    public static int CountVisible(int processId) {
        int count = 0;
        EnumWindows((h, l) => {
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid == (uint)processId && IsWindowVisible(h)) { count++; }
            return true;
        }, IntPtr.Zero);
        return count;
    }
}
"@
}

Write-Host "exe: $Exe"
Write-Host "data: $dataDir"
$env:CLIPBOARD_BRIDGE_DATA = $dataDir

$p1 = $null
$p2 = $null
try {
    $p1 = Start-Process -FilePath $Exe -ArgumentList '--startup' -PassThru
    Start-Sleep -Seconds $AliveSeconds
    $p1.Refresh()

    Check "首个实例存活（$AliveSeconds 秒后）" (-not $p1.HasExited)
    Check '无可见主窗口（MainWindowHandle=0）' ($p1.MainWindowHandle -eq 0) ("actual=" + $p1.MainWindowHandle)
    $visible = [QaSmokeWindowProbe]::CountVisible($p1.Id)
    Check '无可见顶层窗口（窗口枚举=0）' ($visible -eq 0) ("actual=$visible")

    $logPath = Join-Path $dataDir 'logs\bridge.log'
    Check '生成 logs\bridge.log' (Test-Path -LiteralPath $logPath)
    $log = if (Test-Path -LiteralPath $logPath) { Get-Content -LiteralPath $logPath -Raw -Encoding utf8 } else { '' }
    Check '日志含启动记录（剪贴桥已启动）' ($log.Contains('剪贴桥已启动'))
    Check '日志含 --startup=True' ($log.Contains('--startup=True'))
    Check '日志含 模式=sender（按预置设置运行）' ($log.Contains('模式=sender'))
    Check 'sender 模式未注册全局热键' (-not $log.Contains('已注册全局热键'))

    Check '生成 Received 目录' (Test-Path -LiteralPath (Join-Path $dataDir 'Received'))
    Check 'settings.json 仍存在' (Test-Path -LiteralPath $settingsPath)
    $saved = Get-Content -LiteralPath $settingsPath -Raw -Encoding utf8 | ConvertFrom-Json
    Check 'settings.json mode=sender 未被改写' ($saved.mode -eq 'sender')
    Check 'settings.json chunkThresholdMegabytes 未被改写（自定义 12 MB 保留）' ($saved.chunkThresholdMegabytes -eq 12)
Check 'settings.json chunkPayloadChars 未被改写（自定义 2 MB 保留）' ($saved.chunkPayloadChars -eq 2097152)
Check 'settings.json autoRestoreOnReceive 保留' ($saved.autoRestoreOnReceive -eq $true)
Check 'settings.json 不再写出已废弃的 receiverHotkey' ($null -eq $saved.PSObject.Properties['receiverHotkey'])
Check 'settings.json 不再写出 chunkRepeatRounds' ($null -eq $saved.PSObject.Properties['chunkRepeatRounds'])

    # 第二实例（--startup）：按契约应静默快速退出，不弹框、不影响第一实例。
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p2 = Start-Process -FilePath $Exe -ArgumentList '--startup' -PassThru
    $exited = $p2.WaitForExit(8000)
    $sw.Stop()
    if (-not $exited) { try { $p2.Kill() } catch { } }
    Check '第二实例在 8 秒内退出（--startup 静默退出）' $exited ("elapsedMs=" + $sw.ElapsedMilliseconds)
    if ($exited) { Check '第二实例退出码为 0' ($p2.ExitCode -eq 0) ("exit=" + $p2.ExitCode) }
    $p1.Refresh()
    Check '第一实例在第二实例退出后仍存活' (-not $p1.HasExited)

    $killed = $false
    try {
        Stop-Process -Id $p1.Id -Force
        $p1.WaitForExit(5000) | Out-Null
        $killed = $p1.HasExited
    }
    catch {
        Write-Host ("停止第一实例异常: " + $_.Exception.Message)
    }
    Check '已结束本次启动的第一实例' $killed
    $p1 = $null
}
finally {
    if ($p2 -ne $null -and -not $p2.HasExited) { try { $p2.Kill() } catch { } }
    if ($p1 -ne $null -and -not $p1.HasExited) { try { Stop-Process -Id $p1.Id -Force } catch { } }

    if ($KeepData) {
        Write-Host "保留数据目录: $dataDir"
        Write-Host '--- bridge.log ---'
        $logPath = Join-Path $dataDir 'logs\bridge.log'
        if (Test-Path -LiteralPath $logPath) { Get-Content -LiteralPath $logPath -Encoding utf8 }
    }
    else {
        Start-Sleep -Milliseconds 300
        try {
            if (Test-Path -LiteralPath $dataDir) { Remove-Item -LiteralPath $dataDir -Recurse -Force }
        }
        catch {
            Write-Host ("清理数据目录失败（可手动删除）: $dataDir : " + $_.Exception.Message)
        }
    }
}

Write-Host "汇总: 通过 $script:pass，失败 $script:fail"
if ($script:fail -gt 0) { exit 1 }
exit 0
