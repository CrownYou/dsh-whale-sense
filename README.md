# 大肥鱼也要看 · 手机是眼睛、耳朵和嘴巴

把安卓手机变成 **摄像头 + 麦克风 + 喇叭**，通过局域网给电脑（或 AI 代理）当感官：
**看画面、听声音、听懂说话、开口说回去**。

```
        UDP 8080（查询 / 状态回执）
电脑  ─────────────────────────────────▶ 手机
    ◀─────────────────────────────────
        UDP 8081（手机 → 电脑：JPEG 帧）
        UDP 8082（手机 → 电脑：PCM 音频）
        UDP 8083（电脑 → 手机：文字 / 语音）
```

## 四个文件夹

| 文件夹 | 说明 |
|---|---|
| `电脑端可运行文件\` | 开箱即用：`dfy\dfy.exe`（view / talk）+ `HearWhisper.exe`（听懂）+ 内置模型 + 说明 + 自检脚本 |
| `电脑端源码\` | Python 源码：`eyes_view.py`、`eye_and_ear.py`、`eye_ear_and_mouth.py`、`hear_whisper.py` + `tools\` 打包脚本 |
| `手机端可运行文件\` | `大肥鱼也要看-v1.0.apk` + 安装说明 |
| `手机端源码\` | .NET MAUI 工程（Android / Windows 桌面调试），`dotnet build` 出 APK |

详细的交付说明看 `先看这里.md` / `先看这里.pdf`；
AI 代理直接读 `电脑端可运行文件\AGENT.md`。

## 电脑端（源码运行）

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
pwsh 电脑端源码\tools\build_exe.ps1
```

## 手机端（源码构建）

```powershell
powershell -ExecutionPolicy Bypass -File 手机端源码\build_apk.ps1
# 产物直接落到 手机端可运行文件\大肥鱼也要看-v1.0.apk
```

> Android 的 aapt2 不支持中文路径，脚本会先把源码复制到 `%TEMP%\dfy-mobile-build` 再编，
> 细节见 `手机端源码\构建说明.md`。

## 协议要点

| 项 | 值 |
|---|---|
| 端口 | 控制 8080、视频 8081、音频 8082、嘴巴 8083（全 UDP） |
| 视频包 | `0xEC | fid | idx | nchunk | ≤1200B`（帧小于 513 字节时用 JPEG COM 段补齐） |
| 音频 | `0xA5 | seq | PCM`（上行） / `0xA6 | seq | PCM`（下行），16kHz 单声道 16bit，20ms 一包 |
| 嘴巴文字 | `0xB1 | UTF-8 JSON {"id","text","speak","ttl","token"}` |
| 语音原文 | `0xA7 | UTF-8 JSON {"text"}`（在语音前发，手机把它挂到语音气泡上） |
| 手机对话 | `0xB2 | UTF-8 JSON {"id","text","ts"}`（发到电脑查询的源端口；电脑用 `"ack":[id]` 回执） |
| 鉴权 | `token = SHA-256(密码)`，不对就回 `{"error":"bad_password"}` 且不推流 |

## 功能一览

- **看**：720×960 / 可调分辨率，JPEG 分片推流，电脑端重组存图；
- **听**：16kHz 单声道 PCM，VAD 切句，可转写；
- **听懂**：faster-whisper 本地离线转写（base 内置，可换 small）；
- **说**：电脑推文字/语音到手机，手机弹横幅 + 朗读/播放；语音带原文一起显示；
- **对话**：手机能打字给电脑（带「已读」回执），电脑发来的横幅/语音也进对话；
- **兜底**：相机 6 秒没画面自动重启；说话时自动闭麦防回声；手机关了服务，PC 监听 12 秒自动退出；离线时发的消息，电脑一上线自动补发。

## 说明

- 手机端只编了 `arm64-v8a` / `x86_64`，32 位手机装不上；
- 真机用 Camera1（`android.hardware.Camera`）+ 离屏 SurfaceTexture，不是 CameraX；
- `电脑端源码` 里不带模型：首次跑语音识别会自动下载到 `电脑端源码\models\`（base 145MB），也可以直接把 `电脑端可运行文件\models\` 拷过去，省一次下载。
