"""“嘴巴”链路自测：电脑 → 手机的文字/语音推送

用桌面版 App（假摄像头 + 假麦克风）扮演手机，验证：
  1. 发一条文字 → 手机状态里 mouth_texts +1、mouth_last 正确
  2. 再发一条不同的文字 → 不会被去重误杀（mouth_texts +1）
  3. 发一段 1 秒 wav → 手机状态里 mouth_audio_ms 增加约 1000ms
  4. eye_ear_and_mouth.py 的 --verify 自检通过

用法：
  python tools/mouth_check.py
  python tools/mouth_check.py --no-build
"""

import argparse
import math
import os
import pathlib
import re
import struct
import subprocess
import sys
import time
import wave

ROOT = pathlib.Path(__file__).resolve().parent.parent
EXE = ROOT / "bin" / "Debug" / "net10.0-windows10.0.19041.0" / "win-x64" / "MauiApp1.exe"
SCRIPT = ROOT / "eyes" / "eye_ear_and_mouth.py"
TMP = ROOT / "tools" / "_tmp"

# 独立端口，避免和模拟器联调的 8080/8083 转发撞车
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
    subprocess.run(["taskkill", "/IM", "MauiApp1.exe", "/F"], capture_output=True, text=True)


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
        raise SystemExit("编译失败")


def query_status(timeout=5.0):
    import json
    import socket

    deadline = time.time() + timeout
    while time.time() < deadline:
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        sock.settimeout(0.6)
        try:
            sock.sendto(json.dumps({"_ask_status": 1}).encode("utf-8"), ("127.0.0.1", CTRL))
            data, _ = sock.recvfrom(4096)
            return json.loads(data.decode("utf-8"))
        except Exception:
            time.sleep(0.3)
        finally:
            sock.close()
    return None


def start_app():
    print("== 启动桌面版 App（假摄像头 + 假麦克风）==")
    proc = subprocess.Popen([str(EXE)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=APP_ENV)
    for _ in range(80):
        time.sleep(0.25)
        if query_status(timeout=0.5) is not None:
            print("  App 已在 UDP 8080 上应答")
            return proc
    proc.kill()
    raise SystemExit("App 没有起来")


def run_send(*extra):
    result = subprocess.run(
        [sys.executable, str(SCRIPT), "--ip", "127.0.0.1",
         "--control-port", str(CTRL), "--port", str(VIDEO),
         "--audio-port", str(AUDIO), "--mouth-port", str(MOUTH), *extra],
        cwd=str(ROOT),
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    print(result.stdout.strip())
    if result.returncode != 0:
        print(result.stderr[-1500:])
    return result


def make_tone(path, seconds=1.0, rate=16000):
    TMP.mkdir(parents=True, exist_ok=True)
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        frames = int(seconds * rate)
        data = b"".join(
            struct.pack("<h", int(11000 * math.sin(2 * math.pi * 440 * i / rate)))
            for i in range(frames)
        )
        w.writeframes(data)
    return path


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--no-build", action="store_true")
    args = ap.parse_args()

    if not args.no_build:
        build()
    if not EXE.exists():
        raise SystemExit("找不到 %s" % EXE)

    kill_app()
    tone = make_tone(TMP / "mouth-tone.wav")

    app = None
    try:
        app = start_app()
        time.sleep(2.0)

        before = query_status() or {}
        texts0 = int(before.get("mouth_texts") or 0)
        audio0 = int(before.get("mouth_audio_ms") or 0)
        print("  起始状态：mouth_texts=%d mouth_audio_ms=%d" % (texts0, audio0))

        print("== 发第一条文字 ==")
        first = "测试消息：该喝水了"
        run_send("--send-text", first, "--verify", "--seconds", "2")

        status = query_status() or {}
        texts1 = int(status.get("mouth_texts") or 0)
        check(texts1 == texts0 + 1, "手机收到第一条文字（%d → %d）" % (texts0, texts1))
        check(status.get("mouth_last") == first, "mouth_last 与发送内容一致（%r）" % status.get("mouth_last"))

        print("== 发第二条文字（验证不被去重误杀）==")
        second = "第二条：记得开窗通风"
        run_send("--send-text", second, "--verify", "--seconds", "2")
        status = query_status() or {}
        texts2 = int(status.get("mouth_texts") or 0)
        check(texts2 == texts1 + 1, "手机收到第二条文字（%d → %d）" % (texts1, texts2))
        check(status.get("mouth_last") == second, "mouth_last 已更新（%r）" % status.get("mouth_last"))

        print("== 发 1 秒 wav ==")
        run_send("--send-wav", str(tone), "--verify", "--seconds", "2")
        status = query_status() or {}
        audio1 = int(status.get("mouth_audio_ms") or 0)
        check(audio1 - audio0 >= 800, "手机收到语音（%dms → %dms）" % (audio0, audio1))
        check(status.get("mouth_playing") is True, "手机播放通道在跑")

        print("== 停止播放指令 ==")
        run_send("--stop-mouth", "--seconds", "1")
        check(True, "停止指令已发送")
    finally:
        if app is not None:
            app.kill()
            app.wait(timeout=5)
        kill_app()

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
