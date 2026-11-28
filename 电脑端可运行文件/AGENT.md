# AGENT.md — 给 AI 代理的使用契约（PC 端）

> 一句话：**跑一条命令 → 读一个固定路径的文件 → 你就"看见"、"听见"、"听懂"、"说得出"了。**
> 手机端不用你操作，但**手机上的 App 必须已经点过「启动」**，并且和这台电脑在同一个局域网。

本文件面向会调用 shell、会读图的 AI 代理。人类说明见同目录 `使用说明.md`。

---

## 0. 环境与路径约定

| 项 | 值 |
|---|---|
| 工作目录 | **本文件夹**（`dfy\`、`HearWhisper.exe` 所在目录），下文用 `<PC>` 表示 |
| 产物目录 | 默认 `<PC>\shots\`（`latest.jpg`、`latest.wav`、`heard.log`）；**写不进去时自动回退到 `%TEMP%\大肥鱼也要看\shots`** 并打印提示 |
| 模型目录 | `<PC>\models\`（**已内置 base 模型**，离线可用；换 small 会自动下载） |
| 系统 | Windows 10/11 64 位 |
| 手机 | 同一 WiFi，App 里点过「启动」；可设连接密码 |

> 大部分命令都是「跑完就退出」。唯一会常驻的是 `HearWhisper.exe --resident`（一直听），适合需要持续听人说话的场景；其余情况每次调用即可，想看持续画面就重复调用 `dfy view`。
>
> **连接密码**：如果手机设了密码，人类会口头告诉你（比如「手机密码是 1234」）。
> 你自己把 `--password 1234` 加进命令即可，**不要要求人类去改文件、改 bat 或自己敲命令**。

---

## 0.1 连不上？按这个顺序查（很重要，能省掉 90% 的误判）

### ① 手机到底活没活：用 UDP 查，别用 TCP

```powershell
powershell -ExecutionPolicy Bypass -File "检查手机连接.ps1"
```

有回执（JSON）就是在线。**不要用 `Test-NetConnection 手机IP -Port 8080`**——
控制通道是 **UDP** 8080，TCP 探测永远是 False，会把你带到"手机没开"的错误结论上。

脚本还会顺带检查本机防火墙有没有放行 UDP 8081/8082。

### ② 能查到状态，但视频 0 帧 / 音频 0 包 → **本机入站防火墙**

这是最常见的"假故障"：控制包（PC→手机、手机→PC 的回执）走的是**出站**，防火墙默认放行；
而画面（UDP 8081）、声音（UDP 8082）是**入站**，没规则就被丢。

判断特征：状态 JSON 正常（`cam:true`、`peer` 就是本机 IP），但 `frames`/`audio_pkts` 不动。

处理（需要管理员，会弹一次 UAC）：

```powershell
powershell -ExecutionPolicy Bypass -File "放行防火墙.ps1"
```

脚本会加两类规则：
- **按端口**（推荐）：UDP 8081/8082，仅 `LocalSubnet` —— **文件夹被移动/复制也不失效**；
- 按程序：`dfy\dfy.exe` 与 `HearWhisper.exe` 的入站放行（和人工配置的等价）。

> ⚠️ 只加"按程序路径"的规则时：把 `电脑端可运行文件` 挪到别的目录、或复制一份去测试，规则就匹配不上了，
> 又会变回 0 帧。**所以优先用端口规则。**
>
> 实测（同事 A/B）：同一个 exe、同一秒交替跑——原路径 4/4 成功，复制到另一个目录 5/5 全部 0 帧。
> 症状就是"状态 JSON 正常、`frames` 不动"。**结论：交付后第一件事就是跑一次 `放行防火墙.ps1`。**

### ③ 连回执都没有 → 手机那边的问题

- App 没点「启动」，或者**被人关掉了**（很常见：用完随手关掉，或者切走后被系统清理）；
- 手机和电脑不在同一网段，或路由开了「AP 隔离」；
- **程序分不出"被关掉""掉线""网络不通"**——三者表现完全一样：查不到状态、`uptime` 归零。

处理：**先提醒人类这一条**，不要一上来就断定网络故障或程序坏了。推荐说法：

> 手机上的「大肥鱼也要看」可能被关掉了，麻烦打开它、点一次「启动」，我再试一次。

人类点完再跑 `检查手机连接.ps1` 确认有回执。

### ④ 受限沙箱里 exe 起不来（`Failed to create parent directory structure`）

报 `[PYI-xxxx:ERROR] Failed to create parent directory structure.` —— 这是 **PyInstaller 单文件程序的已知限制**，不是"目录没权限"的表面问题：

- 单文件 exe 每次启动都要把自身解包到临时目录下的 `_MEIxxxxx`；
- PyInstaller 给这个目录设的 DACL **只给属主**（运行它的那个 Windows 用户）完全控制；
- 受限令牌（如 `CodexSandboxUsers` + 能力 SID，`crown` 是 deny-only）就算"自己刚建了这个目录"，也写不进去。

> ⚠️ **改 `TEMP`/`TMP`、换短路径、换目录运行都无效**——DACL 是启动器自己设的，跟 TEMP 指哪无关。
> （这一条以前写错过，实测已证伪。）

**本包的情况**：`dfy\dfy.exe`（看/听/说）就是 onedir 版，受限沙箱里可直接跑；
只有 `HearWhisper.exe`（听懂）是单文件，沙箱里需要完整权限。

可行的两条路：

1. **用完整权限运行**（已验证）：让 exe 在非受限令牌下跑一次（danger-full-access / 普通用户会话），
   退出码 0、画面正常。**人类双击运行不受影响**（普通用户令牌就是属主）。
2. **用免解包的 onedir 版**（如果随包提供）：`*Dir\` 目录里 exe 旁边直接是 `_internal\`，
   启动时不写 `_MEI`，受限沙箱可直接跑、不需要提权。代价是文件多（约 1000 个/程序）、体积更大。

### ⑤ 产物目录写不进去（`PermissionError: [WinError 5]`）

现象：程序能启动、也能收到画面，但一开跑就抛 `PermissionError: ... shots`（或者目录里没有 `latest.jpg`）。

原因：目标目录的**完整性级别 / ACL 不允许当前进程写**——受限沙箱（Low IL）遇到 Medium 级别的目录时，
No-Write-Up 会直接拒绝，连 `mkdir` 都不行。

现在的处理：**程序会自动回退**到 `%TEMP%\大肥鱼也要看\shots`，并在开始接收前打印：

```
提示：...\shots 写不进去（权限不足），产物改存到 C:\...\Temp\大肥鱼也要看\shots
      想指定别处，用 --out-dir 给一个可写目录。
```

所以：

- **读图/读录音时，用 stdout 里「已保存：…」打印的路径**，不要假设一定是 `<PC>\shots\`；
- 想固定位置就加 `--out-dir <可写目录>`（例如沙箱工作区里你自己新建的目录）；
- 回退目录里的 `latest.jpg` 每次运行都会被覆盖，别当成历史记录用。

## 1. 入口：一个 dfy.exe + 一个 HearWhisper.exe

看/听/说是**同一个程序**的两种模式（onedir 版，启动约 0.7 秒、不解包、受限沙箱可直接跑）：

```bat
:: 看 + 听（收画面和声音，无界面，收 6 秒）
dfy\dfy.exe view --ip auto --no-gui --seconds 6

:: 只看画面（不占 8082，可以和常驻 HearWhisper 同时跑）
dfy\dfy.exe view --ip auto --no-gui --no-audio --seconds 6

:: 说（给手机发一条提示，手机会弹横幅 + 朗读）
dfy\dfy.exe talk --ip auto --send-text "该喝水了" --ttl 15
```

"听懂"是**单独的程序**（Whisper 太大，没合进去）：

```bat
:: 听懂（把手机声音转成文字，听 25 秒）
HearWhisper.exe --ip auto --model base --seconds 25
```

> ⚠️ `HearWhisper.exe` 是**单文件**程序，在受限沙箱里需要完整权限才能启动（见 §0.1④）；
> `dfy\dfy.exe` 是 onedir，受限沙箱里可以直接跑。
>
> **常驻模式**（推荐）：`HearWhisper.exe --ip auto --model base --resident`
> 启动一次就一直听，模型只加载一次（首次约 40~60 秒），之后每句话约 0.5 秒出文字。
> 用 `--seconds N` 才是"听完 N 秒就退出"。
>
> **自动收摊**：手机 App 关掉服务、或被关/断网之后，连续 12 秒收不到状态回执，
> `HearWhisper` 会自己退出并打印「手机已经 N 秒没有回应（可能关闭了服务），自动退出。」
> 这个时长可以用 `--offline-exit 20` 调整，给 `0` 就是一直等（调试用）。

三条命令都可以加：

```bat
--password 你的密码      :: 手机设了连接密码时必须加
--control-port 8080 --port 8081 --audio-port 8082 --mouth-port 8083   :: 端口改了才需要
```

---

## 2. 看（眼睛）

```bat
cd /d <PC>
dfy\dfy.exe view --ip auto --no-gui --seconds 6
```

- 退出码 `0` = 收到了画面；`1` = 超时/没收到。
- 产物：`<PC>\shots\latest.jpg`（每帧覆盖，转正后的画面）。
- **判断成功的标准**（不要只看退出码）：
  1. 退出码 0；
  2. `latest.jpg` 存在且 10 秒内被写过；
  3. 文件 > 512 字节，且是 JPEG（`FFD8` 开头 / `FFD9` 结尾）。
- 然后用你的读图工具读 `<PC>\shots\latest.jpg`，这就是手机摄像头现在的画面。

> 分辨率默认 320×240（手机设置里可到 800×600）。帧率默认 3 帧/秒。
> 连续看：重复执行上面的命令即可；每次 6 秒的开销很小。

---

## 3. 听（耳朵）

同一条 `dfy\dfy.exe view` 命令也会把声音存下来：

- 产物：`<PC>\shots\latest.wav`（16 kHz / 单声道 / 16 位，最近一段）。
- 用 `--seconds 10` 就能拿到 10 秒左右的录音。
- **你自己听不了 wav**，要"听懂"请走下一节。

---

## 4. 听懂（Whisper 转文字）

### 4.1 实时听 + 转（推荐）

```bat
cd /d <PC>
HearWhisper.exe --ip auto --model base --seconds 25
```

- 它会监听手机麦克风，用能量 VAD 切句，逐句转写成文字。
- 产物：`<PC>\shots\heard.log`，一行一条，格式 `YYYY-MM-DD HH:MM:SS 文字`。
- 退出码 0 表示正常跑完；**内容看 `heard.log`**（stdout 里也有 `[HH:MM:SS] 你（x.x 秒）：...`）。
- 包里已内置 base 模型（`models\`），**正常情况下不需要联网下载**；只有换 `small`/`medium` 才会下：
  ```bat
  set HF_ENDPOINT=https://hf-mirror.com
  ```
  （`听见.bat` 已经帮你设好了，双击它也一样。）

### 4.2 转写已有录音

```bat
HearWhisper.exe --from-wav "shots\latest.wav" --model base
```

- 输入任意 wav（会自动转成 16k/单声道），输出到 stdout，并把结果写 `heard.log`。

### 4.3 模型选择

| 模型 | 大小 | 速度（这台机器） | 说明 |
|---|---|---|---|
| `tiny` | 75MB | 很快 | 准确率低，只适合听"有没有人说话" |
| `base` | 145MB | 7 秒音频 ≈0.5 秒 | **默认，够用** |
| `small` | 484MB | 约 4 倍实时 | 更准，中文推荐 |

只用 `--model base` 就行；要更准再换 `small`。

---

## 5. 说（嘴巴）

```bat
:: 文字（手机弹横幅 + 用手机 TTS 念出来）
dfy\dfy.exe talk --ip auto --send-text "该喝水了" --ttl 15

:: 只说一句、不朗读
dfy\dfy.exe talk --ip auto --send-text "看一眼屏幕" --no-speak --ttl 10

:: 电脑合成语音（Windows SAPI），发给手机播放
dfy\dfy.exe talk --ip auto --tts "你好，我是电脑，现在可以看见你了"

:: 发一段现成的 wav（会转 16k/单声道后实时推过去）
dfy\dfy.exe talk --ip auto --send-wav "C:\路径\提示音.wav"

:: 让手机停止播放/朗读
dfy\dfy.exe talk --ip auto --stop-mouth
```

- 加 `--verify` 会查询手机状态确认收到，**没收到时退出码非 0**。
- 加 `--seconds 2` 控制发完等多久退出（给手机处理时间）。

---

## 5.5 收手机的对话（用户在手机上打字的指令）

手机端「对话」页发出来的文字会以 **`0xB2 | UTF-8 JSON {"id","text","ts"}`** 发到
**查询的源端口**（也就是 `PhoneQuery` 正在等的那个 socket）。所有 PC 工具都已经处理：

- 收到就打印 `手机说：…`（`dfy view` / `dfy talk` 是 `手机说：`，`HearWhisper` 是 `[手机] …`）；
- 自动在下一次查询里带 `"ack":[id]`，手机收到就把那条标成**已读**；
- 想自己处理指令：用 `PhoneQuery.on_chat` 回调，或读 `query.chat_inbox`。

```python
q = ee.PhoneQuery("auto", password="1234")
q.on_chat = lambda m: print("用户指令：", m["text"])   # 你自己决定怎么响应
q.start()
```

### 5.4 语音 + 原文（手机上显示"这段语音说的是什么"）

推语音之前先发一包 **`0xA7 | UTF-8 JSON {"text":"原文","token":...}`**，手机就会把它挂在
紧接着的语音气泡上，显示成 `🔊 语音 · 3.7 秒 · "原文"`。

`dfy talk --tts "…"` 已经自动带上了；`--send-wav 文件.wav` 没有原文（wav 里没有文字）。

## 6. 典型工作流（照抄）

```
1. dfy\dfy.exe view --ip auto --no-gui --seconds 6
2. 检查退出码 == 0，且 shots\latest.jpg 的修改时间在 10 秒内
3. read_image("<PC>\shots\latest.jpg")            # 这一步你就"看见"了
4. HearWhisper.exe --ip auto --model base --seconds 25   # 需要听清对方说什么时
5. 读 <PC>\shots\heard.log 的最后几行               # 这一步你就"听懂"了
6. dfy\dfy.exe talk --ip auto --send-text "我看到你的屏幕了" --ttl 15 --verify
```

---

## 7. 失败判定表（按顺序查，别跳步）

| 现象 | 判定 | 下一步 |
|---|---|---|
| 所有命令退出码 1，stdout 有「没找到手机」 | 手机 App 没在运行（被关掉 / 没点启动 / 被系统清理），或不在同一 WiFi | 先提醒人类「打开 App 点一次『启动』」，再跑 `检查手机连接.ps1` |
| 状态 JSON 正常（cam:true）但 `frames`/`audio_pkts` 不动 | 本机入站防火墙拦了 UDP 8081/8082 | 跑 `放行防火墙.ps1`（管理员），优先用端口规则 |
| 有声音但 0 帧，且手机状态 `cam=false` | 手机相机停了（切后台/锁屏后常见） | App 会在 6 秒后自动重启相机；看状态里的 `cam_restarts` 是否在涨 |
| 换了个目录/复制一份就 0 帧 | 旧规则是按程序路径绑定的 | 同上：加端口规则，或对副本重新放行 |
| exe 起不来，报 `Failed to create parent directory structure` | 受限令牌写不进 PyInstaller 自建的 `_MEI` 目录（DACL 只给属主） | 用完整权限跑，或改用 onedir 版；**改 TEMP 无效** |
| 解压后第一次运行就被杀软删掉 exe | 误报 | 让人类加信任/白名单 |
| 命令卡住或提示防火墙 | 防火墙拦截 UDP | 让人类允许 `dfy\dfy.exe` 的「专用网络」 |
| 退出码 1，且提示 `密码不对` | 手机设了密码 | 加 `--password 密码` |
| `latest.jpg` 存在但很旧 | 手机没在推流 | 重新跑一次；确认手机 App 显示「推流中」 |
| `latest.jpg` < 512 字节 | 坏帧/太小的图 | 一般不会发生（程序会自动补长）；重跑一次 |
| `heard.log` 没新内容 | 没说话/环境太吵/模型没下完 | 让人类对着手机说一句；确认模型下载完成 |
| `HearWhisper.exe` 首次运行很慢 | 在下模型（145MB）；每次启动还要加载模型约 40 秒 | 用 `--resident` 常驻，只付一次 |
| 说完话过一会儿才出文字 | 断句等待 + 转写耗时 | 默认 320ms 断句；要更快用 `--silence-ms 200` |
| 两条命令同时跑，声音/画面缺一半 | 8082 只能一个消费者 | 串行：先 `dfy view` 收完，再 `HearWhisper` |
| 手机端没弹横幅 | 8083 被防火墙挡了 / 端口不一致 | 检查 `--mouth-port`，放行防火墙 |

---

## 8. 不要做的事

- ❌ **不要同时跑两个收音频的程序**（`dfy view` 和 `HearWhisper` 都占 8082，会互相抢包）。
  要"边看边听"，给 view 加 `--no-audio`（只占 8081）：
  ```bat
  :: 终端 A：一直听
  HearWhisper.exe --ip auto --model base --resident
  :: 终端 B：只听画面（不占 8082）
  dfy\dfy.exe view --ip auto --no-gui --no-audio --seconds 6
  ```
- ❌ 不要改手机端的分辨率/帧率去"优化"，除非明确要求——那会打断推流。
- ❌ 不要用 `--ip auto` 之外的方式猜 IP 后写死；DHCP 会变，`auto` 会自己纠正。
- ❌ 不要把 `--out-dir` 指到本文件夹之外（你的读图/读文件权限可能够不着）。
- ❌ 不要把手机和 ESP32 板子同时接进来（同一时刻只认最后一个查询者）。
- ❌ 不要期待"实时视频流"：这是 3 帧/秒的抓帧式画面，适合"看一眼"，不适合看动作。

---

## 9. 附：状态 JSON（调试用）

任何命令的 stdout 里都可能有这样一行：

```json
手机：{"cam": true, "mic": true, "res": "320×240", "fps": 3, "rssi": -55, "locked": false, ...}
```

关键字段：`cam`（摄像头）、`mic`（麦克风）、`res`（分辨率）、`fps`、`rssi`（WiFi 信号）、
`locked`（是否设了密码）、`mouth_texts`（手机收到几条提示）、`mouth_audio_ms`（播放了多久语音）。
