# test-all.ps1 — 运行全部单元测试与整解决方案构建检查
$ErrorActionPreference = "Continue"
$root = Split-Path $PSScriptRoot -Parent

Write-Host "=== dotnet build（解决方案） ==="
$sln = Get-ChildItem $root -File | Where-Object { $_.Name -like "GlobalSubtitle.sln*" } | Select-Object -First 1
if ($null -eq $sln) { Write-Error "未找到解决方案文件"; exit 1 }
dotnet build $sln.FullName -v q -nologo
if ($LASTEXITCODE -ne 0) { Write-Error "构建失败"; exit 1 }

Write-Host ""
Write-Host "=== dotnet test ==="
dotnet test (Join-Path $root "tests\GlobalSubtitle.Tests\GlobalSubtitle.Tests.csproj") -v q -nologo
if ($LASTEXITCODE -ne 0) { Write-Error "测试失败"; exit 1 }

Write-Host ""
Write-Host "ALL GREEN"
