"""用真正的电脑端 eyes/eyes_view.py 接收端，验证手机端 App 的 UDP 协议。

手机端（C# UdpCameraServer）和电脑端（Python eyes_view.Receiver）都跑在这台机器上，
只是端口换成 18080/18081，避免撞上板子那套 8080/8081。

三个阶段：
  1. 控制口：发 {"_ask_status":1} → 必须收到含 cam / frames / rssi 的 JSON；
     再发分辨率/帧率/补光指令，回执里要能看到生效结果
  2. 视频：先登记 peer，再用 eyes_view.Receiver 真拼帧 → 帧数、坏帧、尺寸、latest.jpg
  3. 小图补长：<512 字节的 JPEG 补 COM 段后，电脑端必须照样接受

用法：python tools/proto_check.py
"""

import json
import pathlib
import socket
import subprocess
import sys
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent
EYES = ROOT / "eyes"
TMP = ROOT / "tools" / "_tmp"
PROJ = ROOT / "tools" / "ProtoTest"

sys.path.insert(0, str(EYES))
import eyes_view  # noqa: E402

CTRL = 18080
VIDEO = 18081

# 让 eyes_view 的产物落在 tools/_tmp，别动 eyes/shots 里的真图
SHOTS = TMP / "shots"
HISTORY = SHOTS / "history"
eyes_view.SHOTS = str(SHOTS)
eyes_view.HISTORY = str(HISTORY)
eyes_view.LATEST = str(SHOTS / "latest.jpg")
eyes_view.CTRL_PORT = CTRL

failures = []


def check(condition, name):
    if condition:
        print(f"  PASS  {name}")
    else:
        print(f"  FAIL  {name}")
        failures.append(name)


def build():
    print("== 编译 ProtoTest ==")
    result = subprocess.run(
        ["dotnet", "build", str(PROJ / "ProtoTest.csproj"), "-v", "q", "--nologo"],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    if result.returncode != 0:
        print(result.stdout)
        print(result.stderr)
        raise SystemExit("ProtoTest 编译失败")


def probe_once(timeout=0.4):
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        sock.settimeout(timeout)
        sock.sendto(b'{"_ask_status":1}', ("127.0.0.1", CTRL))
        return sock.recvfrom(4096)[0]
    except Exception:
        return None
    finally:
        sock.close()


def start_server(jpeg_path):
    dll = PROJ / "bin" / "Debug" / "net10.0" / "ProtoTest.dll"
    proc = subprocess.Popen(
        ["dotnet", str(dll), str(CTRL), str(VIDEO), str(jpeg_path)],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )
    for _ in range(60):
        if probe_once() is not None:
            return proc
        time.sleep(0.2)
    proc.kill()
    raise SystemExit("手机端服务器没有按时启动")


def phase_status():
    print("== 阶段 1：控制口 / 状态 JSON ==")
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.settimeout(3.0)

    sock.sendto(b'{"_ask_status":1}', ("127.0.0.1", CTRL))
    status = json.loads(sock.recvfrom(4096)[0].decode("utf-8"))
    print("  回执:", json.dumps(status, ensure_ascii=False, sort_keys=True))

    # eyes_view.py 就是靠这两个键判断“这是板子”的
    check("cam" in status, "状态含 cam 键（eyes_view 认板子的条件）")
    check("frames" in status, "状态含 frames 键")
    check(isinstance(status.get("rssi"), int), "状态含 rssi 整数")
    check(status.get("cam") is True, "cam = true（摄像头在跑）")

    # 控制指令：改分辨率 + 帧间隔 + 补光，回执里要能看到生效结果
    sock.sendto(
        json.dumps({"_ask_status": 1, "resolution": "160×120", "sleep_time": 0.2, "light": 20}).encode("utf-8"),
        ("127.0.0.1", CTRL),
    )
    status2 = json.loads(sock.recvfrom(4096)[0].decode("utf-8"))
    print("  控制后状态:", json.dumps(status2, ensure_ascii=False, sort_keys=True))
    check(status2.get("res") == "160×120", "res 已切到 160×120")
    check(abs(float(status2.get("fps", 0)) - 5.0) < 0.01, "fps 由 sleep_time=0.2 推成 5.0")
    check(status2.get("light") == 20, "light = 20")

    # 改回默认，免得影响视频阶段
    sock.sendto(
        json.dumps({"_ask_status": 1, "resolution": "320×240", "sleep_time": 0.3333, "light": 0}).encode("utf-8"),
        ("127.0.0.1", CTRL),
    )
    try:
        sock.recvfrom(4096)
    except Exception:
        pass

    sock.close()


def phase_video(label, jpeg_path, expect_size, want_frames=3):
    print(f"== 阶段：视频拼帧（{label}，{jpeg_path.name} {jpeg_path.stat().st_size}B）==")

    # 先在控制口登记一次 peer：真实客户端（eyes_view）是绑着 8080 来问的，
    # 这里用临时源端口也能收到回执 —— 手机端是“回给谁问的”。
    if probe_once(timeout=2.0) is None:
        check(False, "登记 peer 失败（控制口没回执）")
        return

    eyes_view.ensure_dirs()
    latest = pathlib.Path(eyes_view.LATEST)
    latest.unlink(missing_ok=True)

    rx = eyes_view.Receiver()
    rx.ip = "127.0.0.1"
    rx.video_port = VIDEO
    if not rx.start():
        check(False, "Receiver 启动失败：" + rx.reason)
        return

    started = time.time()
    try:
        while time.time() - started < 20:
            time.sleep(0.2)
            if rx.frames >= want_frames:
                break
        time.sleep(0.6)
    finally:
        rx.stop()

    print(
        f"  收 {rx.frames} 帧 / {rx.pkts} 包 / {rx.bytes} 字节 / 坏 {rx.bad}"
        f" / 尺寸 {rx.last_size} / 原因 {rx.reason}"
    )
    check(rx.frames >= want_frames, f"电脑端至少拼出 {want_frames} 帧")
    check(rx.bad == 0, "没有坏帧（FFD8…FFD9 校验通过）")
    check(rx.last_size == expect_size, f"画面尺寸是 {expect_size}，实际 {rx.last_size}")

    latest = pathlib.Path(eyes_view.LATEST)
    check(latest.exists(), "latest.jpg 已生成")
    if latest.exists():
        from PIL import Image

        check(time.time() - latest.stat().st_mtime < 30, "latest.jpg 是本次写入的（新鲜）")
        with Image.open(latest) as im:
            im.load()
            check(im.size == expect_size, f"latest.jpg 能被 Pillow 解码，尺寸 {im.size}")


def make_frames():
    from PIL import Image, ImageDraw

    TMP.mkdir(parents=True, exist_ok=True)

    big = Image.new("RGB", (320, 240), (18, 26, 38))
    draw = ImageDraw.Draw(big)
    for y in range(240):
        draw.line([(0, y), (319, y)], fill=(18 + y // 8, 26 + y // 6, 38 + y // 4))
    draw.rectangle([20, 90, 140, 150], outline=(34, 197, 94), width=3)
    draw.text((24, 100), "CAMERA SERVER 320x240", fill=(230, 240, 250))
    big_path = TMP / "frame-320x240.jpg"
    big.save(big_path, "JPEG", quality=72)

    tiny = Image.new("L", (8, 8), 0)
    tiny_path = TMP / "tiny-8x8.jpg"
    tiny.save(tiny_path, "JPEG", quality=1, optimize=True)
    return big_path, tiny_path


def main():
    build()
    big, tiny = make_frames()
    print(f"  大图 {big.stat().st_size}B，小图 {tiny.stat().st_size}B（<512 会触发补长）")

    proc = start_server(big)
    try:
        phase_status()
        phase_video("正常帧", big, (320, 240))
    finally:
        proc.kill()
        proc.wait(timeout=5)

    proc = start_server(tiny)
    try:
        phase_video("小图补长", tiny, (8, 8))
    finally:
        proc.kill()
        proc.wait(timeout=5)

    print()
    if failures:
        print(f"结果：{len(failures)} 项失败")
        for item in failures:
            print("  -", item)
        return 1
    print("结果：全部通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())
