# 生成自更新补丁：publish/GlobalSubtitle-patch-<版本>.zip
# 补丁包含主程序与助手的小 EXE + 独立依赖（不含模型、不含 runtimes 原生库）。
# 上传到 GitHub Release 时 tag 用 v<版本>，GitHub 会自动生成 asset 的 sha256 digest，
# 客户端 UpdateService 从 releases/latest 的 assets[].digest 读取并校验。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $root 'src\GlobalSubtitle.App\GlobalSubtitle.App.csproj'
$setupProj = Join-Path $root 'src\GlobalSubtitle.Setup\GlobalSubtitle.Setup.csproj'
$appOut = Join-Path $root 'publish\patch-app'
$setupOut = Join-Path $root 'publish\patch-setup'
$publish = Join-Path $root 'publish'

[xml]$appXml = Get-Content -LiteralPath $appProj -Encoding UTF8
$version = $appXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw '未找到 <Version>' }
Write-Host "version=$version"

foreach ($p in @($appOut, $setupOut)) { if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force } }
dotnet publish $appProj -c Release -r win-x64 --self-contained false -o $appOut
if ($LASTEXITCODE -ne 0) { throw '主程序发布失败' }
dotnet publish $setupProj -c Release -r win-x64 --self-contained false -o $setupOut
if ($LASTEXITCODE -ne 0) { throw '助手发布失败' }
Copy-Item -Path (Join-Path $setupOut '*') -Destination $appOut -Recurse -Force

$zip = Join-Path $publish "GlobalSubtitle-patch-$version.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path (Join-Path $appOut '*') -DestinationPath $zip -CompressionLevel Optimal
$sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "DONE $zip"
Write-Host "SHA256=$sha"
Write-Host "发布到 GitHub Release：tag = v$version，上传该 zip 作为 asset"
