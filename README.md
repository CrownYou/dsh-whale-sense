# 大肥鱼也要看 · 手机是眼睛、耳朵和嘴巴

> **给 AI 代理的一句话**：把下面这句发给你的 AI ——
> 「帮我装这个插件：https://github.com/CrownYou/dsh-whale-sense」
>
> 它会 clone 本仓库、把 `dsh-whale-sense` 装进 DSH；第一次用工具时自动下载运行时（约 325MB），
> 之后就能看手机画面、听手机说话、让手机替你开口。

> **移动身体（规划中）**：履带底盘 + 双轴云台的新硬件设计在 [单片机端源码](单片机端源码/README.md)，含 BOM 和 FreeCAD 外形概念图。

## 效果

**看**：AI 直接读手机拍到的 LCD，判断驱动是否正常、点阵对不对，再看小人在四个方向上的移动。

![AI 通过手机看 LCD 并分析](电脑端源码/插件/docs/usage-desktop.png)

**用**：手机端推流中，顶部显示电脑是否在线；电脑发来的话会以横幅弹在画面里，人在外面也能收到。

<img src="电脑端源码/插件/docs/usage-phone.png" width="320" alt="手机端推流中，收到电脑发来的消息">

---
## 快速开始

**1. 装插件（AI 或人，任选其一）**

```powershell
git clone https://github.com/CrownYou/dsh-whale-sense.git C:\dsh-whale-sense
dsh plugin --profile <你的档案名> add link:C:\dsh-whale-sense\电脑端源码\插件
```

也可以在 DSH 里 **Plugins → Add plugin**，选克隆下来的 `电脑端源码\插件` 目录。

**2. 装手机端**

下载 Release 里的 `mobile.zip`，解压后安装 APK；打开 App，给相机/麦克风权限，点「启动」。
手机和电脑连同一个 WiFi。

**3. 让 AI 用**

新开一个会话，对 AI 说「看看我手机那边」。它内部会调：

| 工具 | 作用 |
|---|---|
| `dafeiyu_install` | 第一次用：自动下载并安装运行时（约 325MB，带进度和超时） |
| `dafeiyu_see` | 抓一张手机画面，存成 jpg 并返回路径 |
| `dafeiyu_listen` | 听手机说话并转文字（本地 Whisper，离线） |
| `dafeiyu_say` | 给手机发话（弹横幅 + 朗读，带已读回执） |
| `dafeiyu_status` | 查手机在不在线、分辨率、帧率 |

> 电脑端防火墙要放行 **UDP 8081 / 8082**（运行一次 `放行防火墙.ps1`，会弹 UAC）。

---

把安卓手机变成 **摄像头 + 麦克风 + 喇叭**，通过局域网给电脑（或 AI 代理）当感官：
**看画面、听声音、听懂说话、开口说回去**。

| 方向 | 端口 | 内容 |
|---|---|---|
| 电脑 → 手机 | UDP 8080 | 查询（手机回状态 JSON） |
| 手机 → 电脑 | UDP 8081 | 视频：JPEG 帧（分片） |
| 手机 → 电脑 | UDP 8082 | 声音：16kHz PCM |
| 电脑 → 手机 | UDP 8083 | 嘴巴：文字 / 语音 |

> 这份文档就是全部说明：**是什么 → 四个文件夹 → 第一次怎么用 → 给 AI 用 → 源码怎么跑 → 协议 → 注意事项**。
> 下面所有路径都相对于本文件所在的目录。

---

## 一、四个文件夹

整个交付分成 **四个文件夹**，两两成对：

| 文件夹 | 给谁 | 里面是什么 |
|---|---|---|
| **电脑端可运行文件** | 电脑（Windows 10/11 64 位） | 开箱即用：`dfy\dfy.exe`（看/听/说）+ `HearWhisper.exe`（听懂）+ 内置语音模型 + 说明 + 自检脚本 |
| **电脑端源码** | 想改代码 / 自己打包的人 | Python 源码（`eyes_view.py`、`eye_and_ear.py`、`eye_ear_and_mouth.py`、`hear_whisper.py`）+ `tools\` 打包脚本 |
| **手机端可运行文件** | 安卓手机（7.0+，64 位） | `大肥鱼也要看-v1.0.apk` + 安装说明 |
| **手机端源码** | 想改 App 的人 | C# / .NET MAUI 工程（`MauiApp1.csproj`），`dotnet build` 出 APK |

> **只想当用户用**：电脑端拿「电脑端可运行文件」，手机端拿「手机端可运行文件」，另外两个不用管。

---

## 二、第一次使用（三步）

1. **手机**：装 `手机端可运行文件\大肥鱼也要看-v1.0.apk` → 打开 → 给相机/麦克风权限 → 点「启动」；
2. **电脑**：把 `电脑端可运行文件` 整个文件夹放进 **AI 的工作区**，然后对 AI 说一句
   「读一下 `AGENT.md`，看看手机那边现在是什么画面」；
3. 两边连同一个 WiFi（或手机开热点、电脑连它）。

**电脑端不需要人工运行任何程序**：`AGENT.md` 里的命令由 AI 自己调，
怎么看/听/听懂/说都由 AI 按它执行；人类只需要装 App、点「启动」。

---

## 三、给 AI 代理

读 **`电脑端可运行文件\AGENT.md`**：怎么"看"（一条命令 + 固定路径的 jpg）、怎么"听"、
怎么"听懂"（Whisper 转文字）、怎么"说"（发文字/语音给手机），以及失败判定表。

手机上的「对话」页也可以直接打字：电脑收到会显示「已读」；
电脑通过嘴巴发来的横幅和语音也会出现在那里。

---

## 四、电脑端（源码运行 / 打包）

```powershell
cd 电脑端源码
pip install -r requirements.txt

python eye_and_ear.py --ip auto                       # 看 + 听（界面）
python eye_and_ear.py --ip auto --no-gui --seconds 6  # 无界面收 6 秒，存 shots\latest.jpg
python eye_ear_and_mouth.py --ip auto --send-text "该喝水了"
python hear_whisper.py --ip auto --model base --resident
```

打包成 exe（给没有 Python 的人）：

```powershell
python -m pip install pyinstaller
powershell -ExecutionPolicy Bypass -File 电脑端源码\tools\build_exe.ps1
```

---

## 五、手机端（源码构建）

```powershell
powershell -ExecutionPolicy Bypass -File 手机端源码\build_apk.ps1
# 产物直接落到 手机端可运行文件\大肥鱼也要看-v1.0.apk
```

> Android 的 aapt2 不支持中文路径，脚本会先把源码复制到 `%TEMP%\dfy-mobile-build` 再编，
> 细节见 `手机端源码\构建说明.md`。

---

## 六、协议要点

| 项 | 值 |
|---|---|
| 端口 | 控制 8080、视频 8081、音频 8082、嘴巴 8083（全 UDP） |
| 视频包 | `0xEC | fid | idx | nchunk | ≤1200B`（帧小于 513 字节时用 JPEG COM 段补齐） |
| 音频 | `0xA5 | seq | PCM`（上行） / `0xA6 | seq | PCM`（下行），16kHz 单声道 16bit，20ms 一包 |
| 嘴巴文字 | `0xB1 | UTF-8 JSON {"id","text","speak","ttl","token"}` |
| 语音原文 | `0xA7 | UTF-8 JSON {"text"}`（在语音前发，手机把它挂到语音气泡上） |
| 手机对话 | `0xB2 | UTF-8 JSON {"id","text","ts"}`（发到电脑查询的源端口；电脑用 `"ack":[id]` 回执） |
| 鉴权 | `token = SHA-256(密码)`，不对就回 `{"error":"bad_password"}` 且不推流 |

---

## 七、功能一览

- **看**：720×960 / 可调分辨率，JPEG 分片推流，电脑端重组存图；
- **听**：16kHz 单声道 PCM，VAD 切句，可转写；
- **听懂**：faster-whisper 本地离线转写（base 内置，可换 small）；
- **说**：电脑推文字/语音到手机，手机弹横幅 + 朗读/播放；语音带原文一起显示；
- **对话**：手机能打字给电脑（带「已读」回执），电脑发来的横幅/语音也进对话；
- **兜底**：相机 6 秒没画面自动重启；说话时自动闭麦防回声；手机关了服务，PC 监听 12 秒自动退出；离线时发的消息，电脑一上线自动补发。

---

## 八、体积

| 内容 | 大小 |
|---|---|
| 电脑端可运行文件（含 base 语音模型） | 约 392 MB |
| 电脑端源码 | 约 1 MB |
| 手机端可运行文件（APK） | 约 82 MB |
| 手机端源码 | 约 2 MB |

- 语音模型已内置在 `电脑端可运行文件\models\`，**离线可用**；不需要可以删掉，下次自动下载；
- 想更准可换 `small` 模型（约 484MB，首次自动下载）；
- `电脑端源码` 里不带模型：首次跑语音识别会自动下载到 `电脑端源码\models\`（base 145MB），
  也可以直接把 `电脑端可运行文件\models\` 拷过去，省一次下载。

---

## 九、注意

- 电脑防火墙要放行 **UDP 8081/8082**（AI 会运行 `电脑端可运行文件\放行防火墙.ps1`，会弹一次 UAC）；
- 手机上的 App 要**一直开着**：关掉它电脑就找不到（AI 会先提醒你打开点「启动」）；
- Windows 首次运行会弹 SmartScreen：更多信息 → 仍要运行；
- PyInstaller 打包的程序可能被杀软误报，加信任即可；
- 提示音走**媒体音量**，先把手机音量调大；
- 手机端只编了 `arm64-v8a` / `x86_64`，32 位手机装不上；
- 真机用 Camera1（`android.hardware.Camera`）+ 离屏 SurfaceTexture，不是 CameraX。
