# 源码说明

这是「大肥鱼也要看」的完整源码，分成两半，两边靠 UDP 通信，缺一不可：

| 文件夹 | 语言 / 平台 | 作用 |
|---|---|---|
| **1-PC端源码** | Python 3.9+（Windows） | 看画面、听声音、听懂（Whisper）、给手机发文字/语音 |
| **2-手机端源码** | C# / .NET MAUI（Android） | 把手机变成摄像头 + 麦克风 + 喇叭，自己是个 UDP 服务器 |

## 它们怎么对上

```
        UDP 8080（查询 / 状态回执）
PC  ─────────────────────────────────▶ 手机
    ◀─────────────────────────────────
        UDP 8081（手机 → PC：JPEG 帧）
        UDP 8082（手机 → PC：PCM 音频）
        UDP 8083（PC → 手机：文字 / 语音）
```

- 端口、魔数、包格式都定义在 `2-手机端源码\Services\CamProtocol.cs`；
- PC 端的对应实现在 `1-PC端源码\eyes_view.py`（基础接收端）和 `eye_and_ear.py`（音频/嘴巴）；
- 改协议时两边必须同步改。

## 快速跑起来

1. 手机装 APK（或用 `2-手机端源码` 自己编译），打开点「启动」；
2. 电脑上：

```bat
pip install -r 1-PC端源码\requirements.txt
python 1-PC端源码\eye_and_ear.py --ip auto
```

3. 想聊天：

```bat
python 1-PC端源码\hear_whisper.py --ip auto --model base --resident
```

两边的详细说明分别见各自文件夹里的 `运行说明.md`。
