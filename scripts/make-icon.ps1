# 把仓库根目录的 logo.png 转成多尺寸 ICO（PNG 帧，Vista+ 支持透明通道）。
# 用法：powershell -NoProfile -File scripts/make-icon.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'logo.png'
$outDir = Join-Path $root 'assets'
$out = Join-Path $outDir 'GlobalSubtitle.ico'
if (-not (Test-Path -LiteralPath $src)) { throw "找不到 $src" }
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$frames = @()
foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap($s, $s)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.DrawImage([System.Drawing.Image]::FromFile($src), 0, 0, $s, $s)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $frames += ,$ms.ToArray()
    $ms.Dispose()
}

# ICO: 6 字节头 + 每帧 16 字节目录项 + 各帧 PNG 数据
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0)      # reserved
$bw.Write([uint16]1)      # type: icon
$bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $data = $frames[$i]
    $s = $sizes[$i]
    $bw.Write([byte]($(if ($s -eq 256) { 0 } else { $s })))
    $bw.Write([byte]($(if ($s -eq 256) { 0 } else { $s })))
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$data.Length)
    $bw.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($data in $frames) { $bw.Write($data) }
$bw.Dispose(); $fs.Dispose()
Write-Host ("ICON {0} sizes={1} bytes={2}" -f $out, ($sizes -join ','), (Get-Item $out).Length)
