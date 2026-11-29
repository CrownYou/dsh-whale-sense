# 打国内镜像用的发布包（Gitee Release）
#
#   powershell -ExecutionPolicy Bypass -File scripts\pack_gitee.ps1
#
# 产出到 dist-gitee\：
#   mobile.zip        手机端（≤100MB，直接传）
#   PC.zip            电脑端完整包（约 325MB，Gitee 单附件上限 100MB，需切段）
#   PC.zip.001..00N   切好的分段（每段 90MB，全部传上去，插件会自己拼接）
#
# 传完以后，Gitee Release 里的附件名要一模一样（插件按 PC.zip.001 这种规则识别）。

param(
    [int]$PartMB = 90
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'dist-gitee'
New-Item -ItemType Directory -Force -Path $out | Out-Null

$pcSrc = Join-Path $root '电脑端可运行文件'
$mobileSrc = Join-Path $root '手机端可运行文件'
foreach ($dir in @($pcSrc, $mobileSrc)) {
    if (-not (Test-Path $dir)) { throw "找不到目录：$dir" }
}

function New-ZipFromDir {
    param([string]$Source, [string]$ZipPath)
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    Write-Host "==> 压缩 $(Split-Path -Leaf $Source)" -ForegroundColor Cyan
    Compress-Archive -Path (Join-Path $Source '*') -DestinationPath $ZipPath -CompressionLevel Optimal
    # Compress-Archive 不会带上顶层目录名，这里补一个同层目录结构不影响解压；
    # 插件的查找逻辑是「找到 dfy\dfy.exe」，所以有没有顶层目录都能装。
    Get-Item $ZipPath | Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
}

function Split-File {
    param([string]$Path, [int]$PartBytes)
    $parts = New-Object System.Collections.Generic.List[string]
    $in = [IO.File]::OpenRead($Path)
    try {
        $buffer = New-Object byte[] (4MB)
        $index = 1
        $written = 0
        $outPart = $null
        $partPath = $null
        while ($true) {
            if ($null -eq $outPart -or $written -ge $PartBytes) {
                if ($null -ne $outPart) { $outPart.Close() }
                $partPath = '{0}.{1:D3}' -f $Path, $index
                $outPart = [IO.File]::Create($partPath)
                $parts.Add($partPath)
                $written = 0
                $index++
            }
            $read = $in.Read($buffer, 0, [Math]::Min($buffer.Length, $PartBytes - $written))
            if ($read -le 0) { break }
            $outPart.Write($buffer, 0, $read)
            $written += $read
        }
        if ($null -ne $outPart) { $outPart.Close() }
    } finally {
        $in.Close()
    }
    return $parts
}

New-ZipFromDir -Source $mobileSrc -ZipPath (Join-Path $out 'mobile.zip')
New-ZipFromDir -Source $pcSrc -ZipPath (Join-Path $out 'PC.zip')

$pcZip = Join-Path $out 'PC.zip'
$sizeMB = [math]::Round((Get-Item $pcZip).Length / 1MB, 1)
Write-Host ""
if ($sizeMB -le 100) {
    Write-Host "PC.zip 只有 $sizeMB MB，直接传一个文件就行，不用切段。" -ForegroundColor Green
} else {
    Write-Host "PC.zip 有 $sizeMB MB，超过 Gitee 单附件 100MB，切成 ${PartMB}MB 一段：" -ForegroundColor Yellow
    Get-ChildItem $out -File | Where-Object { $_.Name -match '^PC\.zip\.\d{3}$' } | Remove-Item -Force
    $parts = Split-File -Path $pcZip -PartBytes ($PartMB * 1MB)
    foreach ($p in $parts) {
        Get-Item $p | Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
    }
}

Write-Host ""
Write-Host "要把这些文件传到 Gitee Release（附件名保持一致）：" -ForegroundColor Green
Get-ChildItem $out -File | Sort-Object Name | Select-Object Name, @{n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
