# 放行本机入站端口 / 程序（只需运行一次，需要管理员）
#
# 用法（右键“以管理员身份运行 PowerShell”，或让 AI 提权执行）：
#   powershell -ExecutionPolicy Bypass -File "放行防火墙.ps1"
#
# 加两类规则：
#   1) 按端口（推荐）：UDP 8081/8082，仅本网段 —— 文件夹被移动/复制也不受影响
#   2) 按程序：dfy\dfy.exe 与 HearWhisper.exe 的入站放行
#
# 都是“先删同名规则再新建”，可以反复运行。

#Requires -RunAsAdministrator

$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot

# 旧名字（大肥鱼在召唤）留下的规则先删掉，免得新旧两套并存
Get-NetFirewallRule -DisplayName '大肥鱼在召唤*' -ErrorAction SilentlyContinue | ForEach-Object {
    Write-Host "  清理旧规则：$($_.DisplayName)" -ForegroundColor DarkGray
    $_ | Remove-NetFirewallRule
}

Write-Host "== 放行 UDP 8081（画面）/ 8082（声音），仅本网段 ==" -ForegroundColor Cyan
$portRules = @(
    @{ Name = '大肥鱼也要看 - 视频 UDP 8081'; Port = 8081 },
    @{ Name = '大肥鱼也要看 - 声音 UDP 8082'; Port = 8082 }
)

foreach ($rule in $portRules) {
    $existing = Get-NetFirewallRule -DisplayName $rule.Name -ErrorAction SilentlyContinue
    if ($existing) {
        $existing | Remove-NetFirewallRule
    }

    New-NetFirewallRule -DisplayName $rule.Name `
        -Description '大肥鱼也要看：接收手机推来的画面/声音' `
        -Direction Inbound -Action Allow -Protocol UDP -LocalPort $rule.Port `
        -Profile Any -RemoteAddress LocalSubnet | Out-Null

    Write-Host "  OK  $($rule.Name)  (UDP $($rule.Port), LocalSubnet)"
}

Write-Host ""
Write-Host "== 按程序放行（与同事配置一致，All profiles / TCP+UDP） ==" -ForegroundColor Cyan

foreach ($rel in @('dfy\dfy.exe', 'HearWhisper.exe')) {
    $path = Join-Path $dir $rel
    $exe = $rel
    if (-not (Test-Path -LiteralPath $path)) {
        Write-Host "  跳过（不存在）：$exe" -ForegroundColor Yellow
        continue
    }

    $name = "大肥鱼也要看 - $exe"
    $existing = Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue
    if ($existing) {
        $existing | Remove-NetFirewallRule
    }

    New-NetFirewallRule -DisplayName $name `
        -Description '大肥鱼也要看：程序级入站放行' `
        -Direction Inbound -Action Allow -Program $path -Profile Any | Out-Null

    Write-Host "  OK  $name"
}

Write-Host ""
Write-Host "== 当前规则 ==" -ForegroundColor Cyan
Get-NetFirewallRule -DisplayName '大肥鱼*' -ErrorAction SilentlyContinue |
    Select-Object DisplayName, Enabled, Direction, Action, Profile |
    Format-Table -AutoSize

Write-Host "完成。现在直接运行 dfy\dfy.exe view 应该能收到画面和声音。" -ForegroundColor Green
Write-Host "如果还收不到：先跑 检查手机连接.ps1，确认手机在「启动」状态。" -ForegroundColor DarkGray
