# 生成完整安装包：publish/GlobalSubtitle-安装包/（安装向导 EXE + payload）
# payload = 主程序 + 环境助手 + 全部 .NET 独立依赖 + Whisper 模型。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $root 'src\GlobalSubtitle.App\GlobalSubtitle.App.csproj'
$setupProj = Join-Path $root 'src\GlobalSubtitle.Setup\GlobalSubtitle.Setup.csproj'
$installerProj = Join-Path $root 'src\GlobalSubtitle.Installer\GlobalSubtitle.Installer.csproj'
$publish = Join-Path $root 'publish'
$appOut = Join-Path $publish 'app'
$setupOut = Join-Path $publish 'setup'
$insOut = Join-Path $publish 'installer-tmp'
$pkg = Join-Path $publish 'GlobalSubtitle-安装包'

function Reset-Dir([string]$path) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $path | Out-Null
}

Write-Host '[1/4] 发布主程序（框架依赖，小 EXE + 独立 dll）...'
Reset-Dir $appOut
dotnet publish $appProj -c Release -r win-x64 --self-contained false -o $appOut
if ($LASTEXITCODE -ne 0) { throw '主程序发布失败' }

Write-Host '[2/4] 发布环境助手（同上）...'
Reset-Dir $setupOut
dotnet publish $setupProj -c Release -r win-x64 --self-contained false -o $setupOut
if ($LASTEXITCODE -ne 0) { throw '助手发布失败' }
Copy-Item -Path (Join-Path $setupOut '*') -Destination $appOut -Recurse -Force

# 模型体积大且不在 csproj 内容里，从调试目录拷入（若存在）
$modelSrc = Join-Path $root 'src\GlobalSubtitle.App\bin\Debug\net8.0-windows\win-x64\Models'
if (Test-Path -LiteralPath $modelSrc) {
    Copy-Item -Path $modelSrc -Destination (Join-Path $appOut 'Models') -Recurse -Force
}

Write-Host '[3/4] 发布安装向导（自包含单文件，作为安装包本体）...'
Reset-Dir $insOut
dotnet publish $installerProj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $insOut
if ($LASTEXITCODE -ne 0) { throw '安装向导发布失败' }

Write-Host '[4/4] 组装安装包...'
Reset-Dir $pkg
Copy-Item -Path (Join-Path $insOut 'GlobalSubtitle.Installer.exe') -Destination $pkg -Force
Copy-Item -Path $appOut -Destination (Join-Path $pkg 'payload') -Recurse -Force

$size = (Get-ChildItem $pkg -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("DONE package={0} size={1:N0} MB" -f $pkg, $size)
