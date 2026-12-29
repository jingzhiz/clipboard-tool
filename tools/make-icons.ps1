# Generates multi-size PNG-compressed ICO files for ClipboardBridge.
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-RoundedPath([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [single]($r * 2)
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc(($x + $w - $d), $y, $d, $d, 270, 90)
    $path.AddArc(($x + $w - $d), ($y + $h - $d), $d, $d, 0, 90)
    $path.AddArc($x, ($y + $h - $d), $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconBitmap([int]$size, [string]$from, [string]$to, [string]$label, [single]$fontFactor) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $g.Clear([System.Drawing.Color]::Transparent)
    $pad = [single]([Math]::Max(1.0, $size * 0.045))
    $rect = New-Object System.Drawing.RectangleF($pad, $pad, ($size - 2 * $pad), ($size - 2 * $pad))
    $path = New-RoundedPath $rect.X $rect.Y $rect.Width $rect.Height ([single]($size * 0.22))
    $c1 = [System.Drawing.ColorTranslator]::FromHtml($from)
    $c2 = [System.Drawing.ColorTranslator]::FromHtml($to)
    $p1 = New-Object System.Drawing.PointF(0, 0)
    $p2 = New-Object System.Drawing.PointF($size, $size)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($p1, $p2, $c1, $c2)
    $g.FillPath($brush, $path)
    $font = New-Object System.Drawing.Font('Segoe UI', ([single]($size * $fontFactor)), [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $fmt = New-Object System.Drawing.StringFormat
    $fmt.Alignment = [System.Drawing.StringAlignment]::Center
    $fmt.LineAlignment = [System.Drawing.StringAlignment]::Center
    $fmt.FormatFlags = [System.Drawing.StringFormatFlags]::NoWrap -bor [System.Drawing.StringFormatFlags]::NoClip
    $layout = New-Object System.Drawing.RectangleF(0, ([single](-0.02 * $size)), $size, $size)
    $g.DrawString($label, $font, [System.Drawing.Brushes]::White, $layout, $fmt)
    $font.Dispose(); $fmt.Dispose(); $brush.Dispose(); $path.Dispose(); $g.Dispose()
    return $bmp
}

function Write-Ico([string]$outputPath, [string]$from, [string]$to, [string]$label, [single]$fontFactor, [int[]]$sizes) {
    $images = @()
    foreach ($size in $sizes) {
        $bmp = New-IconBitmap $size $from $to $label $fontFactor
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $images += ,@($size, $ms.ToArray())
        $ms.Dispose(); $bmp.Dispose()
    }
    $out = New-Object System.IO.FileStream($outputPath, [System.IO.FileMode]::Create)
    $bw = New-Object System.IO.BinaryWriter($out)
    $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$images.Count)
    $offset = 6 + 16 * $images.Count
    foreach ($img in $images) {
        $size = [int]$img[0]; $bytes = [byte[]]$img[1]
        $w = if ($size -ge 256) { 0 } else { $size }
        $bw.Write([byte]$w); $bw.Write([byte]$w); $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([uint16]1); $bw.Write([uint16]32)
        $bw.Write([uint32]$bytes.Length); $bw.Write([uint32]$offset)
        $offset += $bytes.Length
    }
    foreach ($img in $images) { $bw.Write([byte[]]$img[1]) }
    $bw.Flush(); $bw.Dispose(); $out.Dispose()
}

$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root 'src\ClipboardBridge.App\Assets'
New-Item -ItemType Directory -Force $assets | Out-Null
$sizes = @(16, 24, 32, 48, 64, 128, 256)
Write-Ico (Join-Path $assets 'sender.ico')   '#F97316' '#DC2626' 'S'  0.56 $sizes
Write-Ico (Join-Path $assets 'receiver.ico') '#2563EB' '#0891B2' 'R'  0.56 $sizes
Write-Ico (Join-Path $assets 'app.ico')      '#2563EB' '#7C3AED' 'CB' 0.40 $sizes

# sanity check: make sure .NET can load the generated icons
foreach ($name in 'sender.ico', 'receiver.ico', 'app.ico') {
    $p = Join-Path $assets $name
    $icon = New-Object System.Drawing.Icon($p)
    Write-Output "$name -> $($icon.Width)x$($icon.Height), $((Get-Item $p).Length) bytes"
    $icon.Dispose()
}
