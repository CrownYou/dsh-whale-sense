# 构建电脑端发布包（不需要目标机器装 Python）
#
#   pwsh tools\build_exe.ps1            # 构建 + 组装到 dist\交付\1-PC端（不打包 zip）
#   pwsh tools\build_exe.ps1 -Zip       # 另外压一个 zip（默认不压缩）
#
# 组成：
#   dfy\dfy.exe      看/听/说 合并程序（PyInstaller --onedir，启动约 0.7 秒、不解包）
#   HearWhisper.exe  语音识别（--onefile，沙箱里需要完整权限）
#
# 前置：python -m pip install pyinstaller

param(
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Invoke-PyInstaller {
    param([string]$Name, [string[]]$Extra, [string]$Script)

    $args = @(
        '-m', 'PyInstaller',
        '--noconfirm', '--console',
        '--name', $Name,
        '--distpath', 'dist',
        '--workpath', 'build\pyi',
        '--specpath', 'build\pyi'
    ) + $Extra + @($Script)

    Write-Host "==> 打包 $Name" -ForegroundColor Cyan
    & python @args
    if ($LASTEXITCODE -ne 0) { throw "$Name 打包失败" }
}

Write-Host '==> 打包 dfy（onedir：看 / 听 / 说）' -ForegroundColor Cyan
Invoke-PyInstaller -Name 'dfy' -Script 'tools\dfy_app.py' -Extra @(
    '--onedir',
    '--paths', 'eyes',
    '--hidden-import', 'eye_and_ear',
    '--hidden-import', 'eye_ear_and_mouth',
    '--hidden-import', 'eyes_view'
)

Write-Host '==> 打包 HearWhisper（onefile：听懂）' -ForegroundColor Cyan
Invoke-PyInstaller -Name 'HearWhisper' -Script 'eyes\hear_whisper.py' -Extra @(
    '--onefile',
    '--collect-all', 'faster_whisper',
    '--collect-all', 'ctranslate2',
    '--collect-all', 'onnxruntime',
    '--collect-all', 'tokenizers'
)

# 组装到发布目录（文档、脚本、模型都在里面，这里只覆盖程序本体）
$pkg = 'dist\交付\1-PC端'
if (-not (Test-Path $pkg)) {
    throw "找不到发布目录 $pkg（文档/说明不在构建脚本里维护）"
}

Write-Host '==> 组装' -ForegroundColor Cyan
Remove-Item "$pkg\dfy" -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item 'dist\dfy' "$pkg\dfy" -Recurse
Remove-Item "$pkg\dfy\shots" -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item 'dist\HearWhisper.exe' "$pkg\HearWhisper.exe" -Force

if ($Zip) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = 'dist\交付\1-PC端.zip'
    Remove-Item $zip -Force -ErrorAction SilentlyContinue
    Write-Host '==> 压缩' -ForegroundColor Cyan
    [IO.Compression.ZipFile]::CreateFromDirectory(
        $pkg, $zip, [IO.Compression.CompressionLevel]::Fastest, $false)
    Get-Item $zip | Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
}

$total = (Get-ChildItem $pkg -Recurse -File | Measure-Object Length -Sum).Sum
Write-Host ("完成。{0} 共 {1} MB" -f $pkg, [math]::Round($total / 1MB, 1)) -ForegroundColor Green
Write-Host '提醒：交付前跑一次 dist\交付\1-PC端\放行防火墙.ps1（管理员），否则副本会 0 帧。' -ForegroundColor DarkGray
