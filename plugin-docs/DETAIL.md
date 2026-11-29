# 大肥鱼也要看 · 插件

把手机变成 AI 的眼睛、耳朵和嘴巴。装一次插件，运行时在第一次调用时自动下载，
用户不需要敲任何命令。

## 安装

```powershell
# 方式一：DSH 插件命令（本地克隆后 link 安装）
git clone https://github.com/CrownYou/dsh-whale-sense.git C:\dsh-whale-sense
dsh plugin --profile <档案名> add link:C:\dsh-whale-sense

# 方式二：让 AI 调 plugin_manager
#   action: install_bundle, target: C:\dsh-whale-sense

# 方式三：图形界面 Plugins → Add plugin，选克隆下来的目录
```

装完**新开一个会话**，AI 就会多出 5 个工具。

## 运行时（自动下载，Gitee 优先）

调用 `dafeiyu_install`（其他工具缺运行时会提示先调它）：

1. 检查 `%LOCALAPPDATA%\DaFeiYu\dfy\dfy.exe`；
2. 没有 → 先查 **Gitee** 的 Release，再查 GitHub，找到电脑端安装包后下载解压；
3. 之后直接复用，不再下载。

Gitee 单个附件上限 100MB，所以电脑端包会切成 `PC.zip.001`、`PC.zip.002`… 插件按顺序下载后
自动拼接再解压；只要 Gitee Release 里的附件名保持这个格式即可。

下载有 **15 分钟硬上限**，超时会报错并给出提示，不会一直挂着。

插件的 `home` / `source`（`gitee` 或 `github`）/ `releaseUrl` 都可以在配置里改。

## 工具

| 工具 | 作用 |
|---|---|
| `dafeiyu_install` | 只做"准备运行时"这一步（没装才下载） |
| `dafeiyu_see` | 看手机画面：抓一张 JPEG，返回路径和帧数 |
| `dafeiyu_listen` | 听手机说话并转文字（本地 Whisper，离线） |
| `dafeiyu_say` | 给手机发话：弹横幅 + 朗读，带已读回执 |
| `dafeiyu_status` | 查手机在线状态、分辨率、帧率 |

## 手机端要求

- 装好 `大肥鱼也要看` APK（Release 里 `mobile.zip`），打开并点「启动」；
- 手机和电脑在同一个局域网；
- 电脑防火墙放行 UDP 8081 / 8082（`电脑端可运行文件\放行防火墙.ps1` 跑一次）。

## 限制

- 画面（8081）和声音（8082）同一时刻只能被一个进程占用，`see` 与 `listen` 串行调用；
- 帧率 3~10 帧/秒，适合"看一眼"，不适合看快速动作；
- 手机熄屏或 App 被关掉，工具会报"手机没回应"。
