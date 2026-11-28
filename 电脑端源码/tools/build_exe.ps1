# 构建电脑端发布包：电脑端源码 → 电脑端可运行文件
#
#   pwsh 电脑端源码\tools\build_exe.ps1
#
# 组成：
#   dfy\dfy.exe      看/听/说 合并程序（--onedir，启动约 0.7 秒、不解包）
#   HearWhisper.exe  语音识别（--onefile，沙箱里需要完整权限）
#
# 前置：python -m pip install pyinstaller

param(
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)   # 项目根目录
Set-Location $root

$src = Join-Path $root '电脑端源码'
$out = Join-Path $root '电脑端可运行文件'
if (-not (Test-Path $out)) { New-Item -ItemType Directory -Force -Path $out | Out-Null }

function Invoke-PyInstaller {
    param([string]$Name, [string[]]$Extra, [string]$Script)

    $args = @(
        '-m', 'PyInstaller',
        '--noconfirm', '--console',
        '--name', $Name,
        '--distpath', 'build\dist',
        '--workpath', 'build\pyi',
        '--specpath', 'build\pyi'
    ) + $Extra + @($Script)

    Write-Host "==> 打包 $Name" -ForegroundColor Cyan
    & python @args
    if ($LASTEXITCODE -ne 0) { throw "$Name 打包失败" }
}

Write-Host '==> 打包 dfy（onedir：看 / 听 / 说）' -ForegroundColor Cyan
Invoke-PyInstaller -Name 'dfy' -Script (Join-Path $src 'tools\dfy_app.py') -Extra @(
    '--onedir',
    '--paths', $src,
    '--hidden-import', 'eye_and_ear',
    '--hidden-import', 'eye_ear_and_mouth',
    '--hidden-import', 'eyes_view'
)

Write-Host '==> 打包 HearWhisper（onefile：听懂）' -ForegroundColor Cyan
Invoke-PyInstaller -Name 'HearWhisper' -Script (Join-Path $src 'hear_whisper.py') -Extra @(
    '--onefile',
    '--collect-all', 'faster_whisper',
    '--collect-all', 'ctranslate2',
    '--collect-all', 'onnxruntime',
    '--collect-all', 'tokenizers'
)

Write-Host '==> 组装' -ForegroundColor Cyan
Remove-Item (Join-Path $out 'dfy') -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item 'build\dist\dfy' $out -Recurse
Remove-Item (Join-Path $out 'dfy\shots') -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item 'build\dist\HearWhisper.exe' (Join-Path $out 'HearWhisper.exe') -Force

if ($Zip) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = Join-Path $root '电脑端可运行文件.zip'
    Remove-Item $zip -Force -ErrorAction SilentlyContinue
    [IO.Compression.ZipFile]::CreateFromDirectory($out, $zip, [IO.Compression.CompressionLevel]::Fastest, $false)
    Get-Item $zip | Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
}

$total = (Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum
Write-Host ("完成。{0} 共 {1} MB" -f $out, [math]::Round($total / 1MB, 1)) -ForegroundColor Green
Write-Host '提醒：交付前跑一次 电脑端可运行文件\放行防火墙.ps1（管理员），否则副本会 0 帧。' -ForegroundColor DarkGray
