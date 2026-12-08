# 生成两个给网盘分发的安装包（安装向导：选目录 + 创建快捷方式）：
#  A) 仅模型：主程序+助手+依赖+Whisper 模型（Ollama 由助手首次运行时下载）
#  B) 开箱即用：在 A 基础上把 Ollama 官方绿色版 zip（约 1.74 GB）+ hy-mt3 模型缓存放进
#     payload/ollama-portable/，助手首次运行自动解压并识别已有模型，全程无需联网下载。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$base = Join-Path $root 'publish\patch-app'          # publish-patch.ps1 生成：App+Setup+独立依赖
$models = Join-Path $root 'src\GlobalSubtitle.App\bin\Debug\net8.0-windows\win-x64\Models'
$installer = Join-Path $root 'publish\installer-tmp\GlobalSubtitle.Installer.exe'
$ollamaZip = Join-Path $root 'publish\_ollama\ollama-windows-amd64.zip'
$ollamaModels = Join-Path $env:USERPROFILE '.ollama\models'
$pkgA = Join-Path $root 'publish\GlobalSubtitle-离线包-仅模型'
$pkgB = Join-Path $root 'publish\GlobalSubtitle-开箱即用包'

function Reset-Dir([string]$path) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $path | Out-Null
}
function Step([string]$msg) { Write-Host "[$(Get-Date -Format HH:mm:ss)] $msg" }

foreach ($p in @($base, $models, $installer, $ollamaZip, $ollamaModels)) {
    if (-not (Test-Path -LiteralPath $p)) { throw "缺少输入：$p" }
}
if ((Get-Item $ollamaZip).Length -lt 1500000000) { throw 'Ollama 官方 zip 尚未下载完整' }

Step '[1/3] 仅模型包...'
Reset-Dir $pkgA
Copy-Item -LiteralPath $installer -Destination $pkgA -Force
New-Item -ItemType Directory -Force -Path (Join-Path $pkgA 'payload') | Out-Null
Copy-Item -Path (Join-Path $base '*') -Destination (Join-Path $pkgA 'payload') -Recurse -Force
Copy-Item -Path $models -Destination (Join-Path $pkgA 'payload\Models') -Recurse -Force

Step '[2/3] 开箱即用包（Ollama zip + 模型缓存）...'
Reset-Dir $pkgB
Copy-Item -LiteralPath $installer -Destination $pkgB -Force
New-Item -ItemType Directory -Force -Path (Join-Path $pkgB 'payload') | Out-Null
Copy-Item -Path (Join-Path $pkgA 'payload\*') -Destination (Join-Path $pkgB 'payload') -Recurse -Force
$portable = Join-Path $pkgB 'payload\ollama-portable'
New-Item -ItemType Directory -Force -Path $portable | Out-Null
Copy-Item -LiteralPath $ollamaZip -Destination (Join-Path $portable 'ollama-windows-amd64.zip') -Force
Copy-Item -Path $ollamaModels -Destination (Join-Path $portable 'models') -Recurse -Force

Step '[3/3] 完成'
foreach ($pkg in @($pkgA, $pkgB)) {
    $size = (Get-ChildItem $pkg -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
    Write-Host ("PACKAGE {0} => {1:N0} MB" -f $pkg, $size)
}
Write-Host 'DONE'
