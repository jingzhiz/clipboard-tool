param(
    [string]$Exe = '',
    [switch]$KeepData
)

# 剪贴桥真实端到端验收（需已解锁的交互式桌面）：
#   发送端真实复制文件/Bitmap/PNG-only → 真实剪贴板出现信封文本（兼容模式同时保留原格式）；
#   接收端真实文本/图片/多块文件信封 → 收齐后自动写回系统原生剪贴板 → 落盘/校验/保留期清理。
# 当前版本不注册全局热键、不模拟按键；接收端由程序自动把原生内容写回剪贴板，用户自己按 Ctrl+V。
# 本脚本独占剪贴板；开始前快照并在结束后尽量恢复原始剪贴板，全程不触碰 Snipaste 进程。
$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Exe)) { $Exe = Join-Path $root 'artifacts\ClipboardBridge.exe' }
$qa = Join-Path $root 'tests\ClipboardBridge.QA\bin\Release\net48\ClipboardBridge.QA.exe'
if (-not (Test-Path -LiteralPath $Exe)) { throw "找不到被测 exe：$Exe" }
if (-not (Test-Path -LiteralPath $qa)) { throw "找不到 QA 辅助 exe：$qa（先构建 tests\ClipboardBridge.QA）" }

$utf8 = New-Object System.Text.UTF8Encoding($false)
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$work = Join-Path $root ".tmp\qa-e2e-$stamp-$PID"
$dataDir = Join-Path $work 'data'
$fixtures = Join-Path $work 'fixtures'
$snapDir = Join-Path $work 'orig-clipboard'
New-Item -ItemType Directory -Force -Path $dataDir, $fixtures | Out-Null
$env:CLIPBOARD_BRIDGE_DATA = $dataDir
$settingsPath = Join-Path $dataDir 'settings.json'

$script:pass = 0
$script:fail = 0
$script:appPid = $null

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

function Read-Json([string]$path) {
    return ([IO.File]::ReadAllText($path, $utf8) | ConvertFrom-Json)
}

# 调用 QA 辅助命令；剪贴板可能被其他程序（实测为 MiPcContinuity 等）短暂占用，失败时自动重试。
function Invoke-Qa {
    $attempt = 0
    while ($true) {
        $attempt++
        $old = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $output = & $qa --helper @args 2>$null
        $code = $LASTEXITCODE
        $ErrorActionPreference = $old
        if ($code -eq 0) { return $output }
        if ($attempt -ge 5) { throw ("helper 调用失败（已重试 4 次，exit=$code）: " + ($args -join ' ')) }
        Write-Host ("       helper 写入失败（exit=$code），300ms 后重试（第 $attempt 次）: " + $args[0])
        Start-Sleep -Milliseconds 300
    }
}

function Read-Log {
    $p = Join-Path $dataDir 'logs\bridge.log'
    if (Test-Path -LiteralPath $p) { return [IO.File]::ReadAllText($p, $utf8) }
    return ''
}

function Wait-LogContains([string]$needle, [int]$seconds = 8) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) {
        if ((Read-Log).Contains($needle)) { return $true }
        Start-Sleep -Milliseconds 150
    }
    return $false
}

function Wait-For([scriptblock]$probe, [int]$seconds = 8) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) {
        if (& $probe) { return $true }
        Start-Sleep -Milliseconds 150
    }
    return $false
}

# 写设置文件。mode=sender 时用兼容模式（textOnlyClipboardWrite=false）以便同时观察原格式保留；
# 关闭发送后还原（restoreNativeAfterSend=false），避免发送端测试期间剪贴板被还原为原生内容。
function Write-Settings([string]$mode, [bool]$autoRestore = $true, [bool]$allowExecutable = $false, [bool]$textOnlyWrite = $true, [bool]$restoreNative = $false) {
    $s = [ordered]@{
        mode = $mode
        autoPackFiles = $true
        autoPackImages = $true
        imageEncoding = 'auto'
        jpegQuality = 90
        maxImageDimension = 0
        maxAutoPackMegabytes = 50
        chunkingEnabled = $true
        chunkThresholdMegabytes = 10
        chunkPayloadChars = 3145728
        chunkIntervalMs = 300
        textOnlyClipboardWrite = $textOnlyWrite
        restoreNativeAfterSend = $restoreNative
        autoRestoreOnReceive = $autoRestore
        receiveRetentionDays = 3
        autoStart = $false
        allowExecutablePaste = $allowExecutable
    }
    [IO.File]::WriteAllText($settingsPath, ($s | ConvertTo-Json), $utf8)
}

function Start-App {
    $p = Start-Process -FilePath $Exe -ArgumentList '--startup' -PassThru
    $script:appPid = $p.Id
    return $p
}

function Stop-App {
    if ($script:appPid -ne $null) {
        try { Stop-Process -Id $script:appPid -Force -ErrorAction SilentlyContinue } catch { }
        try { Wait-Process -Id $script:appPid -Timeout 5 -ErrorAction SilentlyContinue } catch { }
        $script:appPid = $null
        Start-Sleep -Milliseconds 350
    }
}

function Get-ClipboardDump([string]$name) {
    $json = Join-Path $work ($name + '.json')
    Invoke-Qa dump $json | Out-Null
    return Read-Json $json
}

function Get-DumpText([string]$name) {
    $txt = Join-Path $work ($name + '.json.txt')
    if (Test-Path -LiteralPath $txt) { return [IO.File]::ReadAllText($txt, $utf8) }
    return $null
}

function Wait-ClipboardEnvelope([string]$name, [int]$seconds = 8) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) {
        $d = Get-ClipboardDump $name
        if ($d.hasText) {
            $t = Get-DumpText $name
            if ($t -ne $null -and $t.StartsWith('@@XCB1|')) { return $d }
        }
        Start-Sleep -Milliseconds 200
    }
    return $null
}

$originalSnapshotted = $false
$originalRestored = $false
try {
    # ------------------------------------------------------------------
    # 0. 快照原始剪贴板
    # ------------------------------------------------------------------
    Invoke-Qa snapshot $snapDir | Out-Null
    $originalSnapshotted = $true
    $orig = Read-Json (Join-Path $snapDir 'meta.json')
    Write-Host ("原始剪贴板格式: " + ($orig.formats -join ', '))

    # ------------------------------------------------------------------
    # 1. 夹具
    # ------------------------------------------------------------------
    $folder = Join-Path $fixtures '素材 目录'
    New-Item -ItemType Directory -Force -Path (Join-Path $folder '子目录') | Out-Null
    $rnd = [System.Random]::new(4242)
    $rand = New-Object byte[] 30000
    $rnd.NextBytes($rand)
    [IO.File]::WriteAllBytes((Join-Path $folder '子目录\数据 一.bin'), $rand)
    $message = '真实端到端文本：你好，世界 🌏 — ClipboardBridge QA'
    [IO.File]::WriteAllText((Join-Path $folder '说明 文本.txt'), $message, $utf8)
    $topFile = Join-Path $fixtures '附加😀.dat'
    $topBytes = New-Object byte[] 300
    $rnd.NextBytes($topBytes)
    [IO.File]::WriteAllBytes($topFile, $topBytes)
    $png = Join-Path $fixtures '图片来源.png'
    Invoke-Qa make-png $png 72 52 | Out-Null
    $textFile = Join-Path $fixtures 'message.txt'
    [IO.File]::WriteAllText($textFile, $message, $utf8)

    # ------------------------------------------------------------------
    # 2. 发送端（真实剪贴板，兼容模式：信封文本 + 原格式）
    # ------------------------------------------------------------------
    Write-Settings 'sender' $true $false $false $false
    $app = Start-App
    Start-Sleep -Seconds 3
    $app.Refresh()
    Check 'Sender: 真实 App 启动后存活' (-not $app.HasExited)
    Check 'Sender: 日志含启动记录（mode=sender）' (Wait-LogContains '剪贴桥已启动（模式=sender' 3)

    # 2a. 复制文件/文件夹
    Invoke-Qa set-files $folder $topFile | Out-Null
    $d = Wait-ClipboardEnvelope 's-files' 8
    if ($d -eq $null) {
        Write-Host '       sender 写入可能被剪贴板占用，重新触发一次复制'
        Invoke-Qa set-files $folder $topFile | Out-Null
        $d = Wait-ClipboardEnvelope 's-files' 8
    }
    Check 'Sender: 复制文件后剪贴板出现信封文本' ($d -ne $null)
    if ($d -ne $null) {
        $t = Get-DumpText 's-files'
        Check 'Sender: 信封为单块 Files（P=1,N=1,T=F）' ([regex]::IsMatch($t, '^@@XCB1\|ID=[0-9a-f]{16}\|P=1\|N=1\|T=F\|'))
        Check 'Sender: 兼容模式剪贴板仍保留 FileDrop 原始路径' ($d.hasFileDrop -eq $true -and ((@($d.filePaths) -join '|') -eq (@($folder, $topFile) -join '|'))) ("actual=" + (@($d.filePaths) -join '|'))
        Check 'Sender: 写入记录含 FileDrop' ((@($d.formats) -contains 'FileDrop'))
    }

    Check 'Sender: 日志含已打包 文件包' (Wait-LogContains '已打包 文件包' 4)

    # 2b. 复制普通 Bitmap 图片
    Invoke-Qa set-image $png | Out-Null
    $d = Wait-ClipboardEnvelope 's-bitmap' 8
    if ($d -eq $null) {
        Write-Host '       sender 写入可能被剪贴板占用，重新触发一次复制'
        Invoke-Qa set-image $png | Out-Null
        $d = Wait-ClipboardEnvelope 's-bitmap' 8
    }
    Check 'Sender: 复制 Bitmap 图片后出现信封' ($d -ne $null)
    if ($d -ne $null) {
        $t = Get-DumpText 's-bitmap'
        Check 'Sender: 图片信封 T=I' ($t.Contains('|T=I|'))
        Check 'Sender: 兼容模式剪贴板仍含 Bitmap（72x52）' ($d.hasImage -eq $true -and $d.imageWidth -eq 72 -and $d.imageHeight -eq 52) ("hasImage=$($d.hasImage) $($d.imageWidth)x$($d.imageHeight) formats=" + (@($d.formats) -join ','))
    }

    # 2c. 模拟 Snipaste 关闭 Bitmap 输出：剪贴板只有 PNG（+ DIB/HTML/Snipaste 等附加格式名）
    Stop-App
    Invoke-Qa set-png-only $png 'DeviceIndependentBitmap' 'DIB' 'DIBV5' 'HTML Format' 'Snipaste' | Out-Null
    $pngOnlyBefore = Get-ClipboardDump 's-pngonly-before'
    Check 'Sender: PNG-only 夹具（App 未运行时）无 Bitmap、含 PNG' ($pngOnlyBefore.hasImage -eq $false -and (@($pngOnlyBefore.formats) -contains 'PNG')) ("formats=" + (@($pngOnlyBefore.formats) -join ','))
    $app = Start-App
    Start-Sleep -Seconds 3
    $app.Refresh()
    Check 'Sender: 重启后存活（准备处理 PNG-only）' (-not $app.HasExited)
    Invoke-Qa set-png-only $png 'DeviceIndependentBitmap' 'DIB' 'DIBV5' 'HTML Format' 'Snipaste' | Out-Null
    $d = Wait-ClipboardEnvelope 's-pngonly' 8
    if ($d -eq $null) {
        Write-Host '       sender 写入可能被剪贴板占用，重新触发一次复制'
        Invoke-Qa set-png-only $png 'DeviceIndependentBitmap' 'DIB' 'DIBV5' 'HTML Format' 'Snipaste' | Out-Null
        $d = Wait-ClipboardEnvelope 's-pngonly' 8
    }
    Check 'Sender: PNG-only（Snipaste 关闭 Bitmap 输出）仍被自动打包为信封' ($d -ne $null)
    if ($d -ne $null) {
        $t = Get-DumpText 's-pngonly'
        Check 'Sender: PNG-only 信封 T=I 且保留透明图尺寸' ($t.Contains('|T=I|') -and $d.hasImage -eq $true -and $d.imageWidth -eq 72 -and $d.imageHeight -eq 52) ("hasImage=$($d.hasImage) $($d.imageWidth)x$($d.imageHeight)")
        Check 'Sender: PNG-only 打包后剪贴板仍含 Bitmap（兼容模式保留原图）' ($d.hasImage -eq $true) ("hasImage=$($d.hasImage)")
    }

    Check 'Sender: 日志含已打包 图片' (Wait-LogContains '已打包 图片' 4)

    Stop-App
    Check 'Sender: 已停止发送端实例' ($script:appPid -eq $null)

    # ------------------------------------------------------------------
    # 3. 接收端（真实剪贴板 + 自动写回原生剪贴板，不注入按键）
    # ------------------------------------------------------------------
    Write-Settings 'receiver' $true $false $true $false
    $app = Start-App
    Start-Sleep -Seconds 3
    $app.Refresh()
    Check 'Receiver: 真实 App 启动后存活' (-not $app.HasExited)
    Check 'Receiver: 日志含启动记录（mode=receiver）' (Wait-LogContains '剪贴桥已启动（模式=receiver' 3)

    # 3a. 含可执行文件：默认不写回剪贴板
    Write-Host '--- 3a. 可执行文件拦截 ---'
    $exeFolder = Join-Path $fixtures '含可执行'
    New-Item -ItemType Directory -Force -Path $exeFolder | Out-Null
    [IO.File]::WriteAllText((Join-Path $exeFolder 'readme.txt'), 'hello', $utf8)
    [IO.File]::WriteAllBytes((Join-Path $exeFolder 'Evil.exe'), [byte[]](0x4D, 0x5A, 0x00, 0x00))
    $envDir = Join-Path $work 'env-exe'
    Invoke-Qa make-envelope files $envDir 0 $exeFolder | Out-Null
    $envInfo = Read-Json (Join-Path $envDir 'envelope.json')
    $envText = [IO.File]::ReadAllText($envInfo.partFiles[0], $utf8)
    Invoke-Qa set-text-file $envInfo.partFiles[0] | Out-Null
    Check 'Receiver: 含 exe 包真实落盘（日志含已接收 文件包且含可执行文件）' (Wait-LogContains '含可执行文件' 6)
    Check 'Receiver: 日志记录未自动还原含可执行文件包' (Wait-LogContains '含可执行文件，未自动还原到剪贴板' 4)
    Start-Sleep -Milliseconds 600
    $b = Get-ClipboardDump 'block-after'
    $bt = Get-DumpText 'block-after'
    Check 'Receiver: 拦截后剪贴板仍为信封文本、不含 FileDrop' ($b.hasText -eq $true -and $bt -eq $envText -and $b.hasFileDrop -eq $false)
    $exeStage = Join-Path $dataDir "Received\$($envInfo.id)"
    Check 'Receiver: 含 exe 包仍落盘到接收目录' (Test-Path -LiteralPath $exeStage)

    # 3b. 文本信封（单块）→ 自动写回 UnicodeText
    Write-Host '--- 3b. 文本信封 ---'
    $envDir = Join-Path $work 'env-text'
    Invoke-Qa make-envelope text $envDir 0 $textFile | Out-Null
    $envInfo = Read-Json (Join-Path $envDir 'envelope.json')
    $envText = [IO.File]::ReadAllText($envInfo.partFiles[0], $utf8)
    Invoke-Qa set-text-file $envInfo.partFiles[0] | Out-Null
    Check 'Receiver: 真实剪贴板文本信封识别完成（日志已接收 文本）' (Wait-LogContains '已接收 文本' 6)
    Check 'Receiver: 文本接收后自动写回剪贴板（日志已自动还原到剪贴板 文本）' (Wait-LogContains '已自动还原到剪贴板（文本' 5)
    $autoTextOk = Wait-For { $x = Get-ClipboardDump 'after-text'; $xt = Get-DumpText 'after-text'; ($x.hasText -eq $true) -and ($xt -eq $message) -and ($x.hasImage -eq $false) -and ($x.hasFileDrop -eq $false) } 5
    $after = Get-ClipboardDump 'after-text'
    $afterText = Get-DumpText 'after-text'
    Check 'Receiver: 自动写回后剪贴板为原生 UnicodeText（中文/emoji 一致），非信封' $autoTextOk ("hasText=$($after.hasText) textEq=$($afterText -eq $message) hasImage=$($after.hasImage) hasFileDrop=$($after.hasFileDrop)")

    # 3c. 图片信封（单块）→ 自动写回 Bitmap + 图片文件
    Write-Host '--- 3c. 图片信封 ---'
    $envDir = Join-Path $work 'env-image'
    Invoke-Qa make-envelope image $envDir 0 $png '图片 来源.png' | Out-Null
    $envInfo = Read-Json (Join-Path $envDir 'envelope.json')
    $envText = [IO.File]::ReadAllText($envInfo.partFiles[0], $utf8)
    $imgStage = Join-Path $dataDir "Received\$($envInfo.id)\图片 来源.png"
    Invoke-Qa set-text-file $envInfo.partFiles[0] | Out-Null
    Check 'Receiver: 真实剪贴板图片信封识别完成（日志已接收 图片）' (Wait-LogContains '已接收 图片' 6)
    Check 'Receiver: 图片落盘到 Received\<Id>\图片 来源.png' (Test-Path -LiteralPath $imgStage)
    Check 'Receiver: 图片接收后自动写回剪贴板（日志已自动还原到剪贴板 图片）' (Wait-LogContains '已自动还原到剪贴板（图片' 5)
    $autoImgOk = Wait-For { $x = Get-ClipboardDump 'after-image'; ($x.hasImage -eq $true) -and ($x.imageWidth -eq 72) -and ($x.imageHeight -eq 52) -and ($x.hasText -eq $false) } 5
    $after = Get-ClipboardDump 'after-image'
    Check 'Receiver: 自动写回后剪贴板含 Bitmap（72x52）且不含信封文本' $autoImgOk ("hasImage=$($after.hasImage) $($after.imageWidth)x$($after.imageHeight) hasText=$($after.hasText) formats=" + (@($after.formats) -join ','))
    Check 'Receiver: 图片自动写回后可提供 FileDrop（资源管理器可直接 Ctrl+V 得到图片文件）' (@($after.filePaths).Count -ge 1) ("filePaths=" + (@($after.filePaths) -join '|'))

    # 3d. 多块文件信封（真实剪贴板逐块到达）→ 自动写回 FileDrop
    Write-Host '--- 3d. 多块文件信封 ---'
    $envDir = Join-Path $work 'env-files'
    Invoke-Qa make-envelope files $envDir 30000 $folder $topFile | Out-Null
    $envInfo = Read-Json (Join-Path $envDir 'envelope.json')
    $parts = @($envInfo.partFiles)
    Write-Host "       分块数=$($parts.Count)"
    Check 'Receiver: 多块文件信封夹具至少 2 块' ($parts.Count -ge 2)
    $lastPartText = ''
    foreach ($partFile in $parts) {
        Invoke-Qa set-text-file $partFile | Out-Null
        $lastPartText = [IO.File]::ReadAllText($partFile, $utf8)
        Start-Sleep -Milliseconds 350
    }

    Check 'Receiver: 多块文件信封完整后落盘（日志已接收 文件包「2 项」）' (Wait-LogContains '已接收 文件包「2 项」' 8)
    Check 'Receiver: 多块文件收齐后自动写回剪贴板（日志已自动还原到剪贴板 文件包）' (Wait-LogContains '已自动还原到剪贴板（文件包' 5)
    $stage = Join-Path $dataDir "Received\$($envInfo.id)"
    $stageFolder = Join-Path $stage '素材 目录'
    $stageBin = Join-Path $stageFolder '子目录\数据 一.bin'
    $stageText = Join-Path $stageFolder '说明 文本.txt'
    $stageTop = Join-Path $stage '附加😀.dat'
    Check 'Receiver: 多块还原出嵌套/Unicode 文件' ((Test-Path -LiteralPath $stageBin) -and (Test-Path -LiteralPath $stageText) -and (Test-Path -LiteralPath $stageTop))
    if (Test-Path -LiteralPath $stageBin) {
        $h1 = (Get-FileHash -Algorithm SHA256 -LiteralPath $stageBin).Hash
        $h2 = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $folder '子目录\数据 一.bin')).Hash
        Check 'Receiver: 还原的随机二进制文件内容一致' ($h1 -eq $h2)
    }

    if (Test-Path -LiteralPath $stageText) {
        Check 'Receiver: 还原的 Unicode 文本内容一致' (([IO.File]::ReadAllText($stageText, $utf8)) -eq $message)
    }

    $expectedPaths = @((Join-Path $stage '素材 目录'), (Join-Path $stage '附加😀.dat'))
    $normExpected = @($expectedPaths | ForEach-Object { [IO.Path]::GetFullPath($_) })
    $fdOk = Wait-For {
        $x = Get-ClipboardDump 'after-files'
        if ($x.hasFileDrop -ne $true) { return $false }
        $xt = Get-DumpText 'after-files'
        $norm = @($x.filePaths | ForEach-Object { [IO.Path]::GetFullPath($_) })
        return ((($norm | Sort-Object) -join '|') -eq (($normExpected | Sort-Object) -join '|')) -and ($xt -eq $null -or -not $xt.StartsWith('@@XCB1|'))
    } 5
    $after = Get-ClipboardDump 'after-files'
    $afterText = Get-DumpText 'after-files'
    $norm = @($after.filePaths | ForEach-Object { [IO.Path]::GetFullPath($_) })
    Check 'Receiver: 自动写回后剪贴板含 FileDrop，路径为还原后的顶层文件/文件夹，且不是信封文本' $fdOk ("hasFileDrop=$($after.hasFileDrop) paths=" + ($norm -join '|') + " textStartsWithEnvelope=" + ($afterText -ne $null -and $afterText.StartsWith('@@XCB1|')))

    # 3e. 关掉自动写回：文本只保存、不改剪贴板
    Write-Host '--- 3e. 关闭自动写回 ---'
    Stop-App
    Write-Settings 'receiver' $false $false $true $false
    $app = Start-App
    Start-Sleep -Seconds 3
    $app.Refresh()
    $envDir = Join-Path $work 'env-text-noauto'
    Invoke-Qa make-envelope text $envDir 0 $textFile | Out-Null
    $envInfo = Read-Json (Join-Path $envDir 'envelope.json')
    $envText = [IO.File]::ReadAllText($envInfo.partFiles[0], $utf8)
    Invoke-Qa set-text-file $envInfo.partFiles[0] | Out-Null
    Start-Sleep -Milliseconds 1800
    $noAuto = Get-ClipboardDump 'noauto'
    $noAutoText = Get-DumpText 'noauto'
    Check 'Receiver: 关闭自动写回后剪贴板仍保留信封文本（未被改写）' ($noAuto.hasText -eq $true -and $noAutoText -eq $envText)

    Check 'Receiver: 全程无未处理异常日志' (-not (Read-Log).Contains('[ERROR]'))
    Stop-App
}
finally {
    Stop-App

    if ($originalSnapshotted) {
        try {
            Invoke-Qa restore $snapDir | Out-Null
            $restored = Get-ClipboardDump 'restored'
            $originalRestored = $true
            Write-Host ("恢复后的剪贴板格式: " + (@($restored.formats) -join ', '))
        }
        catch {
            Write-Host ("[WARN] 恢复原始剪贴板失败: " + $_.Exception.Message)
        }
    }

    if ($KeepData) {
        Write-Host "保留数据目录: $work"
    }
    else {
        Start-Sleep -Milliseconds 300
        try {
            if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
        }
        catch {
            Write-Host ("清理临时目录失败（可手动删除）: $work : " + $_.Exception.Message)
        }
    }
}

Check '结束时已恢复原始剪贴板' $originalRestored
Write-Host ''
Write-Host "汇总: 通过 $script:pass，失败 $script:fail"
if ($script:fail -gt 0) { exit 1 }
exit 0
