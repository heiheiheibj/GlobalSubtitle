# build-publish.ps1 — 构建并发布 Windows x64 多文件版本（含 runtimes 原生 DLL / Models / 配置模板）
# 用法：powershell -NoProfile -File scripts/build-publish.ps1 [-OutDir dist]
param(
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"

if (-not $OutDir) {
    $OutDir = Join-Path $PSScriptRoot "..\dist"
}
$OutDir = [System.IO.Path]::GetFullPath($OutDir)

dotnet publish (Join-Path $PSScriptRoot "..\src\GlobalSubtitle.App\GlobalSubtitle.App.csproj") `
    -c Release -r win-x64 --self-contained false `
    -o $OutDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }

# 确认原生运行库目录就位
$runtimeVulkan = Join-Path $OutDir "runtimes\vulkan\win-x64"
$runtimeCpu = Join-Path $OutDir "runtimes\win-x64"
if (-not (Test-Path (Join-Path $runtimeVulkan "whisper.dll"))) { Write-Warning "Vulkan 原生 DLL 缺失：$runtimeVulkan" }
if (-not (Test-Path (Join-Path $runtimeCpu "whisper.dll")))   { Write-Warning "CPU 原生 DLL 缺失：$runtimeCpu" }

Write-Host ""
Write-Host "发布完成：$OutDir"
Get-ChildItem $OutDir -Directory | Select-Object Name | Format-Table -AutoSize
