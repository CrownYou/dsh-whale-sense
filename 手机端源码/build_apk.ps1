# 构建手机端 APK
#
#   pwsh 手机端源码\build_apk.ps1
#
# 为什么要绕一下：Android 的 aapt2 不支持包含中文的工程路径（报 APT2265），
# 所以先把源码复制到一个纯英文的临时目录再编译，编完把 APK 拷回 手机端可运行文件\。

param(
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'

$here = $PSScriptRoot                       # ...\手机端源码
$root = Split-Path -Parent $here            # 项目根目录
$out = Join-Path $root '手机端可运行文件'
$work = Join-Path $env:TEMP 'dfy-mobile-build'

if (-not (Test-Path (Join-Path $here 'MauiApp1.csproj'))) {
    throw "这里应该是手机端源码目录：$here"
}

Write-Host "==> 复制源码到英文路径：$work" -ForegroundColor Cyan
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Force -Path $work | Out-Null
& robocopy $here $work /E /XD bin obj .vs /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "复制源码失败（robocopy $LASTEXITCODE）" }

if (-not $env:ANDROID_HOME) {
    $sdk = 'C:\Program Files (x86)\Android\android-sdk'
    if (Test-Path $sdk) {
        $env:ANDROID_HOME = $sdk
        $env:ANDROID_SDK_ROOT = $sdk
    }
}

Write-Host "==> 编译 $Configuration" -ForegroundColor Cyan
& dotnet build (Join-Path $work 'MauiApp1.csproj') -f net10.0-android -c $Configuration -p:EmbedAssembliesIntoApk=true -v m
if ($LASTEXITCODE -ne 0) { throw '编译失败' }

$apk = Join-Path $work "bin\$Configuration\net10.0-android\com.eyes.cameraserver-Signed.apk"
if (-not (Test-Path $apk)) { throw "没找到 APK：$apk" }

if (-not (Test-Path $out)) { New-Item -ItemType Directory -Force -Path $out | Out-Null }
$target = Join-Path $out '大肥鱼也要看-v1.0.apk'
Copy-Item $apk $target -Force

Get-Item $target | Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }, LastWriteTime
Write-Host "完成：$target" -ForegroundColor Green
