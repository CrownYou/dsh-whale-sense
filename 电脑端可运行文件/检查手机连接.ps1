# 检查手机是否在线、本机是否放行了音视频端口
#
# 用法（不需要管理员）：
#   powershell -ExecutionPolicy Bypass -File "检查手机连接.ps1"
#   powershell -ExecutionPolicy Bypass -File "检查手机连接.ps1" -PhoneIp 10.232.56.9
#
# 说明：本协议的控制通道是 UDP 8080（不是 TCP）。
#       用 Test-NetConnection -Port 8080 一定失败，不能用它判断手机死活。

param(
    [string]$PhoneIp = "",
    [int]$ControlPort = 8080,
    [int]$VideoPort = 8081,
    [int]$AudioPort = 8082,
    [int]$TimeoutMs = 2500
)

$ErrorActionPreference = 'Continue'

function Write-Section([string]$text) {
    Write-Host ""
    Write-Host "== $text ==" -ForegroundColor Cyan
}

Write-Section "1) 手机是否应答（UDP $ControlPort 查询）"

$payload = '{"_ask_status":1,"video_port":' + $VideoPort + ',"audio_port":' + $AudioPort + '}'
$bytes = [Text.Encoding]::UTF8.GetBytes($payload)

$targets = @()
if ($PhoneIp) { $targets += $PhoneIp }

# 255.255.255.255 + 本网段广播
$targets += '255.255.255.255'
try {
    $local = Get-NetIPAddress -AddressFamily IPv4 |
        Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' } |
        Select-Object -First 1
    if ($local) {
        $parts = $local.IPAddress.Split('.')
        $targets += ($parts[0..2] -join '.') + '.255'
    }
} catch { }

$client = New-Object System.Net.Sockets.UdpClient
$client.EnableBroadcast = $true
$client.Client.ReceiveTimeout = $TimeoutMs

foreach ($t in ($targets | Select-Object -Unique)) {
    try {
        $client.Send($bytes, $bytes.Length, $t, $ControlPort) | Out-Null
    } catch { }
}

$reply = $null
$from = $null
$deadline = (Get-Date).AddMilliseconds($TimeoutMs)
while ((Get-Date) -lt $deadline) {
    try {
        $ep = New-Object System.Net.IPEndPoint([Net.IPAddress]::Any, 0)
        $data = $client.Receive([ref]$ep)
        $text = [Text.Encoding]::UTF8.GetString($data)
        if ($text -match '"cam"|"frames"') {
            $reply = $text
            $from = $ep.Address.ToString()
            break
        }
    } catch {
        break
    }
}
$client.Close()

if ($reply) {
    Write-Host "结果：手机在线（回包来自 $from）" -ForegroundColor Green
    try {
        $j = $reply | ConvertFrom-Json
        Write-Host ("  摄像头={0}  麦克风={1}  分辨率={2}  帧率={3}  已推帧={4}  音频包={5}  密码={6}" -f `
            $j.cam, $j.mic, $j.res, $j.fps, $j.frames, $j.audio_pkts, $j.locked)
        Write-Host ("  控制口={0}  视频口={1}  音频口={2}  嘴巴口={3}  uptime={4}s" -f `
            $j.control_port, $j.video_port, $j.audio_port, $j.mouth_port, $j.uptime)
        if ($j.locked -and -not $j.peer) {
            Write-Host "  注意：手机设了连接密码，电脑端命令要带 --password。" -ForegroundColor Yellow
        }
    } catch {
        Write-Host $reply
    }
} else {
    Write-Host "结果：没收到回包（手机可能没在「启动」，或者不在同一网段）" -ForegroundColor Yellow
    Write-Host "  · 请在人手机上打开 App，点一次「启动」（App 被关掉/切走后要重新点）"
    Write-Host "  · 确认手机和电脑连的是同一个 WiFi / 热点"
    Write-Host "  · 如果手机连的是 5G 且路由开了「AP 隔离」，广播和推流都会失败"
}

Write-Section "2) 网络可达性（ping，只作参考）"
if ($PhoneIp) {
    $ping = Test-Connection -ComputerName $PhoneIp -Count 2 -Quiet -ErrorAction SilentlyContinue
    if ($ping) {
        Write-Host "ping $PhoneIp：通（说明网络没问题；ping 不通也不代表程序不能跑，ICMP 可能被拦）"
    } else {
        Write-Host "ping $PhoneIp：不通（可能是防火墙拦 ICMP，也可能真的不在线）" -ForegroundColor Yellow
    }
} else {
    Write-Host "没指定 -PhoneIp，跳过"
}

Write-Section "3) 本机防火墙（电脑侧）"

$profiles = Get-NetFirewallProfile | Where-Object { $_.Enabled }
if ($profiles) {
    Write-Host ("防火墙已开启的配置文件：{0}" -f (($profiles | ForEach-Object { $_.Name }) -join ', '))
} else {
    Write-Host "防火墙全部关闭（不是问题）"
}

$hasPortRule = $false
try {
    $portFilters = Get-NetFirewallPortFilter -ErrorAction SilentlyContinue
    $hasPortRule = [bool]($portFilters | Where-Object {
            $_.Protocol -eq 'UDP' -and ($_.LocalPort -contains '8081' -or $_.LocalPort -contains '8082')
        })
} catch { }

$hasProgramRule = [bool](Get-NetFirewallRule -DisplayName '大肥鱼*' -ErrorAction SilentlyContinue)

if ($hasPortRule -or $hasProgramRule) {
    Write-Host "已找到放行规则：" -ForegroundColor Green
    Get-NetFirewallRule -DisplayName '大肥鱼*' -ErrorAction SilentlyContinue |
        Select-Object DisplayName, Enabled, Direction, Action | Format-Table -AutoSize | Out-String | Write-Host
} else {
    Write-Host "没有找到「大肥鱼」相关放行规则。" -ForegroundColor Yellow
    Write-Host "  症状：能查到状态（cam=true），但画面 0 帧、声音 0 包 —— 就是这里拦的。"
    Write-Host "  处理（需要管理员）："
    Write-Host "    powershell -ExecutionPolicy Bypass -File `"放行防火墙.ps1`""
}

Write-Host ""
Write-Host "提示：手机能查到状态但收不到画面 = 本机入站防火墙拦了 UDP 8081/8082；" -ForegroundColor DarkGray
Write-Host "      把 1-PC端 文件夹移动/复制过 = 旧的“按程序路径”规则会失效，用端口规则更稳。" -ForegroundColor DarkGray
