"""声音链路自测：桌面版 App（假摄像头 + 假麦克风） ↔ eye_and_ear.py

不用手机就能验证「麦克风 → PCM 打包 → UDP 8082 → 电脑解码 → wav」整条链路：

  1. 编译并启动桌面版 App（内置测试画面 + 440Hz 测试音）
  2. 用 eye_and_ear.py --no-gui 收 6 秒
  3. 校验：视频帧数、音频包数、丢包、wav 头（16k/mono/16bit）、时长、RMS 非静音

用法：
  python tools/audio_check.py
  python tools/audio_check.py --seconds 8 --no-build
"""

import argparse
import json
import os
import pathlib
import re
import socket
import subprocess
import sys
import time
import wave

import audioop

ROOT = pathlib.Path(__file__).resolve().parent.parent
EXE = ROOT / "bin" / "Debug" / "net10.0-windows10.0.19041.0" / "win-x64" / "MauiApp1.exe"
OUT_DIR = ROOT / "tools" / "_tmp" / "eyes_out"

# 用独立端口，避免和模拟器联调时的 8080/8083 端口转发撞车
CTRL = 18080
VIDEO = 18081
AUDIO = 18082
MOUTH = 18083
APP_ENV = dict(
    os.environ,
    EYES_CONTROL_PORT=str(CTRL),
    EYES_VIDEO_PORT=str(VIDEO),
    EYES_AUDIO_PORT=str(AUDIO),
    EYES_MOUTH_PORT=str(MOUTH),
)

failures = []


def check(condition, name):
    print(("  PASS  " if condition else "  FAIL  ") + name)
    if not condition:
        failures.append(name)


def kill_app():
    subprocess.run(
        ["taskkill", "/IM", "MauiApp1.exe", "/F"],
        capture_output=True,
        text=True,
    )


def build():
    print("== 编译桌面调试版 ==")
    result = subprocess.run(
        ["dotnet", "build", str(ROOT / "MauiApp1.csproj"), "-f", "net10.0-windows10.0.19041.0", "-v", "q", "--nologo"],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    if result.returncode != 0:
        print(result.stdout[-3000:])
        raise SystemExit("桌面版编译失败")


def probe():
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.settimeout(0.5)
    try:
        sock.sendto(json.dumps({"_ask_status": 1}).encode("utf-8"), ("127.0.0.1", CTRL))
        sock.recvfrom(4096)
        return True
    except Exception:
        return False
    finally:
        sock.close()


def start_app():
    print("== 启动桌面版 App（假摄像头 + 假麦克风）==")
    proc = subprocess.Popen([str(EXE)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=APP_ENV)
    for _ in range(80):
        time.sleep(0.25)
        if probe():
            print("  App 已在 UDP %d 上应答" % CTRL)
            return proc
    proc.kill()
    raise SystemExit("App 没有起来（或 8080 被别的程序占着）")


def run_receiver(seconds):
    print("== eye_and_ear.py 收 %d 秒 ==" % seconds)
    out = subprocess.run(
        [
            sys.executable,
            str(ROOT / "eyes" / "eye_and_ear.py"),
            "--ip",
            "127.0.0.1",
            "--control-port",
            str(CTRL),
            "--port",
            str(VIDEO),
            "--audio-port",
            str(AUDIO),
            "--no-gui",
            "--no-play",
            "--seconds",
            str(seconds),
            "--out-dir",
            str(OUT_DIR),
        ],
        cwd=str(ROOT),
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    print(out.stdout.strip())
    if out.returncode not in (0, 1):
        print(out.stderr[-2000:])
    return out


def wav_stats(path):
    with wave.open(str(path), "rb") as w:
        channels = w.getnchannels()
        width = w.getsampwidth()
        rate = w.getframerate()
        frames = w.getnframes()
        data = w.readframes(frames)
    rms = audioop.rms(data, 2) if data else 0
    return channels, width, rate, frames, frames / float(rate or 1), rms


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--seconds", type=float, default=6.0)
    ap.add_argument("--no-build", action="store_true")
    args = ap.parse_args()

    if not args.no_build:
        build()

    if not EXE.exists():
        raise SystemExit("找不到 %s" % EXE)

    kill_app()
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    for old in (OUT_DIR / "latest.wav", OUT_DIR / "latest.jpg"):
        if old.exists():
            old.unlink()

    app = None
    try:
        app = start_app()
        time.sleep(2.0)
        result = run_receiver(int(args.seconds))
    finally:
        if app is not None:
            app.kill()
            app.wait(timeout=5)
        kill_app()

    text = result.stdout
    video = re.search(r"视频：收 (\d+) 帧", text)
    audio = re.search(r"声音：收 (\d+) 包", text)

    check(video is not None and int(video.group(1)) >= 5, "收到视频帧（%s）" % (video.group(1) if video else "0"))
    check(audio is not None and int(audio.group(1)) >= args.seconds * 20, "收到音频包（%s，约 50 包/秒）" % (audio.group(1) if audio else "0"))
    check("丢 0" in text or "丢" in text, "有丢包统计")
    check('"mic": true' in text, "手机状态里麦克风是开着的")
    check(result.returncode == 0, "eye_and_ear.py 退出码 0")

    latest_wav = OUT_DIR / "latest.wav"
    check(latest_wav.exists(), "wav 已生成")
    if latest_wav.exists():
        channels, width, rate, frames, seconds, rms = wav_stats(latest_wav)
        print("   wav: %d 声道 / %d bit / %d Hz / %.2f 秒 / RMS %d" % (channels, width * 8, rate, seconds, rms))
        check(channels == 1, "单声道")
        check(width == 2, "16 位")
        check(rate == 16000, "16 kHz")
        check(seconds >= args.seconds - 1.5, "wav 时长接近录制的 %d 秒" % int(args.seconds))
        check(rms > 50, "不是静音（RMS %d）" % rms)

    print()
    if failures:
        print("结果：%d 项失败" % len(failures))
        for item in failures:
            print("  -", item)
        return 1
    print("结果：全部通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())
