# fetch-models.ps1 — 下载随包缺失的多语言 base 模型（small/cantonese 从 IPTV 复制）
# 用法：powershell -NoProfile -File scripts/fetch-models.ps1 [-Proxy http://127.0.0.1:7890]
param(
    [string]$Proxy = "http://127.0.0.1:7890",
    [string]$TargetDir = ""
)

$ErrorActionPreference = "Stop"

if (-not $TargetDir) {
    $TargetDir = Join-Path $PSScriptRoot "..\src\GlobalSubtitle.App\bin\Debug\net8.0-windows\Models"
}
New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null

# Whisper ggml 多语言模型（HuggingFace 官方镜像）：small 为默认模型，base 为低配备选
$models = @(
    @{
        Name = "ggml-small.bin"
        Url  = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin"
        SizeMB = 465
    },
    @{
        Name = "ggml-base.bin"
        Url  = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin"
        SizeMB = 142
    }
)

foreach ($m in $models) {
    $target = Join-Path $TargetDir $m.Name
    if (Test-Path $target) {
        Write-Host "[SKIP] $($m.Name) 已存在"
        continue
    }
    Write-Host "[DOWN] $($m.Name) ($($m.SizeMB) MB) ..."
    try {
        # 走本地代理下载 HuggingFace
        Invoke-WebRequest -Uri $m.Url -OutFile $target -Proxy $Proxy -MaximumRedirection 5
        Write-Host "[OK]   $($m.Name)"
    } catch {
        Write-Warning "[FAIL] $($m.Name)：$($_.Exception.Message)"
        if (Test-Path $target) { Remove-Item $target -Force }
        Write-Host "备选：手动从 $($m.Url) 下载后放到 $TargetDir"
    }
}

Write-Host ""
Write-Host "当前模型目录："
Get-ChildItem $TargetDir | Format-Table Name, @{L="SizeMB";E={[math]::Round($_.Length/1MB)}} -AutoSize
