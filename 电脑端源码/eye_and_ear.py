"""「眼睛 + 耳朵」—— 手机摄像头画面 + 麦克风声音（纯接收端）

一句话：拿手机的相机和麦克风，电脑上边看边听。

    python eye_and_ear.py

`eyes_view.py` 一行都不用改：本文件 import 它的 Receiver 来收画面，
只是把「谁去问手机要数据」换成了自己（这样能顺便把音频端口告诉手机）。

新增的东西：
  * 自己发心跳查询（带 video_port / audio_port），不占用 UDP 8080，
    所以 eye_and_ear.py 可以和别的程序同机共存；
  * 绑 UDP 8082 收手机推来的 PCM：16 kHz / 单声道 / 16 位小端，
    一包 20 ms（640 字节），头两字节是 0xA5 | 序号；
  * 边收边放（pygame，没装就只显示电平并存 wav）；
  * 落盘：shots/latest.jpg（画面）、shots/latest.wav（最近一段声音）。

用法：
  python eye_and_ear.py                     # GUI：画面 + 电平 + 声音
  python eye_and_ear.py --ip 192.168.1.42   # 指定手机 IP（不填就自动发现）
  python eye_and_ear.py --no-play           # 只收不放（看看链路通不通）
  python eye_and_ear.py --seconds 10 --no-gui   # 录 10 秒存盘后退出（脚本/自测用）

注意：电脑端同一时刻只能有一个接收端。和 eyes_view.py / DashCam.py 同时开时，
两个都会抢 8081，画面会是空的 —— 看画面用哪个就只开哪个。
"""

import argparse
import hashlib
import json
import math
import os
import socket
import sys
import tempfile
import threading
import time
import wave

import eyes_view
from PIL import Image, ImageTk
import tkinter as tk
from tkinter import messagebox

HERE = os.path.dirname(os.path.abspath(__file__))


def setup_console():
    """控制台/管道统一用 UTF-8，避免中文标点或 emoji 触发 GBK 编码崩溃。"""
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass


def app_base_dir():
    """程序所在目录：打包成 exe 后是 exe 旁边，而不是 PyInstaller 的临时解压目录。"""
    if getattr(sys, "frozen", False):
        return os.path.dirname(os.path.abspath(sys.executable))
    return HERE


def setup_paths_for_frozen():
    """把产物目录指到 exe 旁边（否则 latest.jpg / wav 会写进临时目录，退出就没了）。"""
    global SHOTS, WAV_PATH

    if not getattr(sys, "frozen", False):
        return

    base = app_base_dir()
    SHOTS = os.path.join(base, "shots")
    eyes_view.SHOTS = SHOTS
    eyes_view.HISTORY = os.path.join(eyes_view.SHOTS, "history")
    eyes_view.LATEST = os.path.join(eyes_view.SHOTS, "latest.jpg")
    WAV_PATH = os.path.join(eyes_view.SHOTS, "latest.wav")
SHOTS = eyes_view.SHOTS
WAV_PATH = os.path.join(SHOTS, "latest.wav")

# ---- 音频协议（必须和手机端 CamProtocol 对上）----
AUDIO_MAGIC = 0xA5
SAMPLE_RATE = 16000
CHANNELS = 1
SAMPLE_WIDTH = 2
FRAME_MS = 20
FRAME_BYTES = SAMPLE_RATE * FRAME_MS // 1000 * SAMPLE_WIDTH * CHANNELS  # 640
PLAY_CHUNK = FRAME_BYTES * 4        # 80 ms 一批交给播放器，减少拼接缝
WAV_KEEP_SECONDS = 120              # latest.wav 里保留最近多少秒


def level_of(pcm):
    """16 位 PCM 的响度 → 0~1（-60 dBFS 以下算静音）。"""
    try:
        import audioop

        rms = audioop.rms(pcm, 2)
    except Exception:
        return 0.0
    if rms <= 0:
        return 0.0
    dbfs = 20.0 * math.log10(rms / 32768.0)
    return max(0.0, min(1.0, (dbfs + 60.0) / 60.0))


# ---------------------------------------------------------------- 心跳/查询

def password_token(password):
    """手机端要的是「密码的 SHA-256」，线上不传明文。"""
    text = (password or "").strip()
    return hashlib.sha256(text.encode("utf-8")).hexdigest() if text else None


class PhoneQuery:
    """每秒问一次手机「你在哪、状态如何」，顺便告诉它音频端口。"""

    def __init__(self, ip="auto", control_port=None, video_port=8081, audio_port=8082, password=None):
        self.ip = (ip or "auto").strip()
        self.password = (password or "").strip()
        self.auth_error = ""
        self.control_port = control_port or eyes_view.CTRL_PORT
        self.video_port = video_port
        self.audio_port = audio_port
        self.status = {}
        self.last_at = 0.0
        # 手机发来的对话（0xB2）：进来就回执，电脑这边可以用 on_chat 实时处理
        self.chat_inbox = []
        self.chat_count = 0
        self.on_chat = None
        self._ack_ids = []
        self._seen_chat_ids = set()
        self.running = False
        self.sock = None
        self._thread = None
        self._lock = threading.Lock()

    def start(self):
        if self.running:
            return
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
        except Exception:
            pass
        self.sock.settimeout(0.5)
        self.running = True
        self._thread = threading.Thread(target=self._loop, daemon=True)
        self._thread.start()

    def stop(self):
        self.running = False
        if self.sock is not None:
            try:
                self.sock.close()
            except Exception:
                pass
            self.sock = None

    def payload(self, **extra):
        msg = {"_ask_status": 1, "video_port": self.video_port, "audio_port": self.audio_port}
        if self._ack_ids:
            msg["ack"] = list(self._ack_ids)
        token = password_token(self.password)
        if token:
            msg["token"] = token
        msg.update(extra)
        return json.dumps(msg, ensure_ascii=False).encode("utf-8")

    def command(self, **kw):
        """给手机发一条控制指令（mic=0/1、resolution、light…）。"""
        sock = self.sock
        target = self.ip
        if sock is None or not target or target == "auto":
            return False
        try:
            sock.sendto(self.payload(**kw), (target, self.control_port))
            return True
        except Exception:
            return False

    def _targets(self):
        out = []
        if self.ip and self.ip != "auto":
            out.append(self.ip)
        base = eyes_view.local_ip()
        if base:
            out.append(base.rsplit(".", 1)[0] + ".255")
        out.append("255.255.255.255")
        return out

    def _loop(self):
        sock = self.sock
        while self.running and sock is not None:
            for target in self._targets():
                try:
                    sock.sendto(self.payload(), (target, self.control_port))
                except Exception:
                    pass

            deadline = time.time() + 1.0
            while self.running and time.time() < deadline:
                try:
                    data, addr = sock.recvfrom(4096)
                except socket.timeout:
                    break
                except Exception:
                    break
                # 手机发来的对话包：0xB2 | UTF-8 JSON
                if data and data[0] == 0xB2:
                    try:
                        chat = json.loads(data[1:].decode("utf-8"))
                    except Exception:
                        continue
                    if isinstance(chat, dict) and chat.get("id") is not None:
                        if chat["id"] in self._seen_chat_ids:
                            # 手机重发的同一条消息：只回执，不重复记录
                            self._ack_ids.append(chat["id"])
                            continue
                        self._seen_chat_ids.add(chat["id"])
                        chat["_from"] = addr[0]
                        self.chat_inbox.append(chat)
                        self.chat_count += 1
                        self._ack_ids.append(chat["id"])
                        if len(self._ack_ids) > 50:
                            self._ack_ids = self._ack_ids[-50:]
                        if self.on_chat is not None:
                            try:
                                self.on_chat(chat)
                            except Exception:
                                pass
                    continue

                try:
                    j = json.loads(data.decode("utf-8"))
                except Exception:
                    continue
                if not isinstance(j, dict):
                    continue
                if j.get("error"):
                    self.auth_error = str(j.get("error"))
                    continue
                if "cam" not in j and "frames" not in j:
                    continue
                self.auth_error = ""
                j["_at"] = time.time()
                with self._lock:
                    self.status = j
                    self.last_at = j["_at"]
                    # 自动发现：谁回包就用谁的 IP（DHCP 换地址也不用管）
                    if self.ip in ("", "auto", None) and addr[0]:
                        self.ip = addr[0]
            time.sleep(0.2)

    def snapshot(self):
        with self._lock:
            return dict(self.status), self.last_at

    @property
    def online(self):
        return (time.time() - self.last_at) < 8 if self.last_at else False


# ---------------------------------------------------------------- 收声音

class AudioReceiver:
    """绑 UDP 收 PCM，统计丢包和电平，交给 on_pcm 回调。"""

    def __init__(self, port, on_pcm=None):
        self.port = port
        self.on_pcm = on_pcm
        self.sock = None
        self.running = False
        self.reason = "还没开始"
        self.packets = 0
        self.bytes = 0
        self.lost = 0
        self.level = 0.0
        self.last_at = 0.0
        self.last_seq = None
        self._thread = None
        self._lock = threading.Lock()

    def start(self):
        if self.running:
            return True
        try:
            sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            try:
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1 << 20)
            except Exception:
                pass
            sock.bind(("0.0.0.0", self.port))
            sock.settimeout(1.0)
        except Exception as e:
            self.reason = "UDP %d 绑定失败：%r" % (self.port, e)
            return False

        self.sock = sock
        self.running = True
        self.reason = "ok"
        self._thread = threading.Thread(target=self._loop, daemon=True)
        self._thread.start()
        return True

    def stop(self):
        self.running = False
        if self.sock is not None:
            try:
                self.sock.close()
            except Exception:
                pass
            self.sock = None

    def _loop(self):
        sock = self.sock
        while self.running and sock is not None:
            try:
                data, _ = sock.recvfrom(2048)
            except socket.timeout:
                continue
            except Exception:
                break
            if len(data) < 3 or data[0] != AUDIO_MAGIC:
                continue

            seq = data[1]
            pcm = data[2:]
            if len(pcm) % 2:
                pcm = pcm[:-1]
            if not pcm:
                continue

            with self._lock:
                if self.last_seq is not None:
                    gap = (seq - self.last_seq - 1) & 0xFF
                    if 0 < gap < 25:
                        self.lost += gap
                self.last_seq = seq
                self.packets += 1
                self.bytes += len(pcm)
                self.last_at = time.time()
                self.reason = "ok"
                self.level = self.level * 0.6 + level_of(pcm) * 0.4

            if self.on_pcm is not None:
                try:
                    self.on_pcm(pcm)
                except Exception:
                    pass

    def take_level(self):
        with self._lock:
            self.level *= 0.92
            return self.level


# ---------------------------------------------------------------- 放声音

class Playback:
    """边收边放。优先 pygame（这台机器自带的），没有就退化成“只存不放”。"""

    def __init__(self, enabled=True, rate=SAMPLE_RATE, channels=CHANNELS):
        self.rate = rate
        self.channels = channels
        self.backend = "none"
        self.error = ""
        self.muted = False
        self.running = False
        self._buf = bytearray()
        self._lock = threading.Lock()
        self._thread = None
        self._channel = None
        self._sound_cls = None

        if not enabled:
            self.backend = "off"
            return

        try:
            import pygame

            pygame.mixer.pre_init(self.rate, -16, self.channels, 512)
            pygame.mixer.init()
            self._channel = pygame.mixer.Channel(0)
            self._sound_cls = pygame.mixer.Sound
            self.backend = "pygame"
        except Exception as e:
            self.error = repr(e)
            self.backend = "none"
            return

        self.start()

    def start(self):
        """（重新）起播放线程；断开再连时用。"""
        if self.backend in ("off", "none") or self.running:
            return
        self.running = True
        self._thread = threading.Thread(target=self._loop, daemon=True)
        self._thread.start()

    def feed(self, pcm):
        if not self.running:
            return
        with self._lock:
            self._buf.extend(pcm)
            max_len = PLAY_CHUNK * 50        # 最多缓冲 1 秒，防止越积越晚
            if len(self._buf) > max_len:
                del self._buf[: len(self._buf) - max_len]

    def stop(self):
        self.running = False
        self._thread = None

    def _loop(self):
        while self.running:
            with self._lock:
                if len(self._buf) >= PLAY_CHUNK:
                    chunk = bytes(self._buf[:PLAY_CHUNK])
                    del self._buf[:PLAY_CHUNK]
                else:
                    chunk = b""
            if not chunk:
                time.sleep(0.01)
                continue
            if self.muted or self._channel is None:
                continue
            try:
                # pygame 只能排队一段，等前一段开始播了再排下一段
                deadline = time.time() + 0.5
                while self._channel.get_queue() is not None and time.time() < deadline:
                    time.sleep(0.005)
                self._channel.queue(self._sound_cls(buffer=chunk))
            except Exception:
                time.sleep(0.02)


# ---------------------------------------------------------------- 存声音

class WavSink:
    """把最近一段声音存成标准 wav（每 3 秒重写一次，进程被关也不会坏）。"""

    def __init__(self, path, rate=SAMPLE_RATE, channels=CHANNELS, keep_seconds=WAV_KEEP_SECONDS):
        self.path = path
        self.rate = rate
        self.channels = channels
        self.keep = rate * channels * SAMPLE_WIDTH * keep_seconds
        self.frames = bytearray()
        self.total = 0
        self._last_write = 0.0
        self._lock = threading.Lock()

    def feed(self, pcm):
        with self._lock:
            self.frames.extend(pcm)
            self.total += len(pcm)
            if len(self.frames) > self.keep:
                del self.frames[: len(self.frames) - self.keep]
            now = time.time()
            if now - self._last_write >= 3.0:
                self._last_write = now
                self._write()

    def _write(self):
        try:
            os.makedirs(os.path.dirname(self.path), exist_ok=True)
            with wave.open(self.path, "wb") as w:
                w.setnchannels(self.channels)
                w.setsampwidth(SAMPLE_WIDTH)
                w.setframerate(self.rate)
                w.writeframes(bytes(self.frames))
        except Exception:
            pass

    def close(self):
        with self._lock:
            self._write()


# ---------------------------------------------------------------- 视频（复用 eyes_view）

class VideoReceiver(eyes_view.Receiver):
    """eyes_view 的接收器，但不让它自己发心跳。

    心跳由 PhoneQuery 发（要带 audio_port），所以把父类的 _status_loop 变成空操作；
    拼帧、校验、存 shots/latest.jpg 全部沿用 eyes_view 的实现。
    """

    def _status_loop(self):
        return


# ---------------------------------------------------------------- GUI

def enable_dpi_awareness():
    """高 DPI 屏（常见 125%/150%/175%）上让 Tk 窗口内容铺满，否则右下会留白。

    返回缩放倍数；拿不到就按 1.0 处理。
    """
    try:
        from ctypes import windll

        try:
            windll.shcore.SetProcessDpiAwareness(1)      # Win 8.1+
        except Exception:
            windll.user32.SetProcessDPIAware()
        dpi = windll.user32.GetDpiForSystem()
        return max(1.0, dpi / 96.0)
    except Exception:
        return 1.0


def gui(args):
    eyes_view.ensure_dirs()
    ui_scale = enable_dpi_awareness()

    rx = VideoReceiver()
    rx.ip = args.ip
    rx.video_port = args.port

    sink = WavSink(WAV_PATH) if not args.no_wav else None
    player = Playback(enabled=not args.no_play)

    def on_pcm(pcm):
        player.feed(pcm)
        if sink is not None:
            sink.feed(pcm)

    audio = AudioReceiver(args.audio_port, on_pcm=on_pcm)

    query = PhoneQuery(args.ip, args.control_port, args.port, args.audio_port, args.password)

    window = tk.Tk()
    window.title("大肥鱼也要看 · 手机眼睛 + 耳朵")
    try:
        window.tk.call("tk", "scaling", ui_scale * 96.0 / 72.0)
    except Exception:
        pass
    window.geometry("%dx%d" % (int(1000 * ui_scale), int(760 * ui_scale)))
    window.configure(bg="#0b0f14")
    font = ("Noto Sans Mono", 10)
    small = ("Noto Sans Mono", 9)

    bar = tk.Frame(window, bg="#0b0f14")
    bar.pack(fill=tk.X, padx=8, pady=6)
    tk.Label(bar, text="手机IP：", fg="#7c8a9a", bg="#0b0f14", font=font).pack(side=tk.LEFT)
    ip_var = tk.StringVar(value=args.ip)
    tk.Entry(bar, textvariable=ip_var, width=16, font=font).pack(side=tk.LEFT)
    tk.Label(bar, text="视频口：", fg="#7c8a9a", bg="#0b0f14", font=font).pack(side=tk.LEFT)
    port_var = tk.StringVar(value=str(args.port))
    tk.Entry(bar, textvariable=port_var, width=6, font=font).pack(side=tk.LEFT)
    tk.Label(bar, text="音频口：", fg="#7c8a9a", bg="#0b0f14", font=font).pack(side=tk.LEFT)
    aport_var = tk.StringVar(value=str(args.audio_port))
    tk.Entry(bar, textvariable=aport_var, width=6, font=font).pack(side=tk.LEFT)

    conn_btn = tk.Button(bar, text="连接", font=font, width=6)
    conn_btn.pack(side=tk.LEFT, padx=6)

    mute_btn = tk.Button(bar, text="电脑静音", font=font, width=8)
    mute_btn.pack(side=tk.LEFT)
    phone_mic_btn = tk.Button(bar, text="手机静音", font=font, width=8)
    phone_mic_btn.pack(side=tk.LEFT, padx=6)

    canvas = tk.Canvas(window, bg="black", highlightthickness=0)
    canvas.pack(fill=tk.BOTH, expand=True, padx=8)

    bottom = tk.Frame(window, bg="#0b0f14")
    bottom.pack(fill=tk.X, padx=8, pady=8)

    meter = tk.Canvas(bottom, height=10, bg="#111820", highlightthickness=0)
    meter.pack(fill=tk.X)
    meter_rect = meter.create_rectangle(0, 0, 0, 10, fill="#22c55e", width=0)

    status1 = tk.Label(bottom, text="未连接", fg="#c7d2de", bg="#0b0f14", font=font, anchor="w")
    status1.pack(fill=tk.X, pady=(6, 0))
    status2 = tk.Label(bottom, text="", fg="#8fa0b3", bg="#0b0f14", font=small, anchor="w")
    status2.pack(fill=tk.X)
    status3 = tk.Label(bottom, text="", fg="#5f6e80", bg="#0b0f14", font=small, anchor="w")
    status3.pack(fill=tk.X)

    state = {"on": False, "t0": 0.0}

    photo = [None, -1]

    def set_meter(level):
        width = max(meter.winfo_width(), 1)
        meter.coords(meter_rect, 0, 0, int(width * max(0.0, min(1.0, level))), 10)
        color = "#ef4444" if level > 0.85 else "#fbbf24" if level > 0.6 else "#22c55e"
        meter.itemconfigure(meter_rect, fill=color)

    def toggle():
        if state["on"]:
            rx.stop()
            query.stop()
            audio.stop()
            player.stop()
            state["on"] = False
            conn_btn.config(text="连接")
            status1.config(text="已断开")
            return

        rx.ip = ip_var.get().strip() or "auto"
        try:
            rx.video_port = int(port_var.get() or 8081)
        except Exception:
            rx.video_port = 8081
        try:
            aport = int(aport_var.get() or 8082)
        except Exception:
            aport = 8082

        query.ip = rx.ip
        query.video_port = rx.video_port
        query.audio_port = aport
        query.control_port = args.control_port
        query.start()

        if not rx.start():
            messagebox.showerror("打不开视频端口", rx.reason)
            query.stop()
            return

        if not audio.start():
            status3.config(text=audio.reason)

        player.start()

        state["on"] = True
        state["t0"] = time.time()
        conn_btn.config(text="断开")
        status1.config(text="已连接 %s，等手机推流…" % rx.ip)

    conn_btn.config(command=toggle)

    def toggle_mute():
        player.muted = not player.muted
        mute_btn.config(text="取消静音" if player.muted else "电脑静音")

    mute_btn.config(command=toggle_mute)

    phone_mic = {"on": True}

    def toggle_phone_mic():
        phone_mic["on"] = not phone_mic["on"]
        ok = query.command(mic=1 if phone_mic["on"] else 0)
        phone_mic_btn.config(text="手机静音" if phone_mic["on"] else "手机开麦")
        status3.config(text=("已发送：手机%s麦克风" % ("开启" if phone_mic["on"] else "关闭")) if ok else "没连上手机，指令没发出去")

    phone_mic_btn.config(command=toggle_phone_mic)

    def pump():
        # 画面
        img, ts, n = rx.take()
        if img is not None and n != photo[1]:
            try:
                cw = max(canvas.winfo_width(), 100)
                ch = max(canvas.winfo_height(), 100)
                iw, ih = img.size
                scale = min(cw / iw, ch / ih)
                show = img.resize((max(1, int(iw * scale)), max(1, int(ih * scale))))
                tkimg = ImageTk.PhotoImage(show)
                canvas.delete("all")
                canvas.create_image(cw // 2, ch // 2, anchor="center", image=tkimg)
                photo[0] = tkimg
                photo[1] = n
            except Exception:
                pass

        # 声音电平
        level = audio.take_level()
        set_meter(level if not player.muted else 0)

        st, st_at = query.snapshot()
        age = time.time() - rx.latest_ts if rx.latest_ts else 999
        w, h = rx.last_size
        el = max(time.time() - state["t0"], 0.001) if state["on"] else 1
        fps = rx.frames / el if state["on"] else 0

        head = "画面正常" if age < 2 else ("%.0f 秒无画面" % age if age < 6 else "无画面")
        audio_age = time.time() - audio.last_at if audio.last_at else 999
        if audio.packets == 0:
            audio_head = "声音：还没有音频包"
        elif audio_age < 1.5:
            audio_head = "声音正常（%.0f 包/秒）" % (audio.packets / max(time.time() - state["t0"], 0.5))
        else:
            audio_head = "声音：%.0f 秒没收到" % audio_age

        status1.config(
            text="%s · 画面%dx%d · 收%d帧 %dKB 坏%d · %.1f帧/秒   |   %s · 收%d包 %dKB 丢%d"
            % (head, w, h, rx.frames, rx.bytes // 1024, rx.bad, fps,
               audio_head, audio.packets, audio.bytes // 1024, audio.lost)
        )

        if st and time.time() - st_at < 8:
            status2.config(
                text="手机 %s · 摄像头%s · 麦克风%s · SD%s · %sdBm · 播放器 %s"
                % (
                    query.ip or "?",
                    "好" if st.get("cam") else "异常",
                    "开" if st.get("mic") else "关",
                    "好" if st.get("sd") else "异常",
                    st.get("rssi", "?"),
                    player.backend,
                )
            )
        else:
            if query.auth_error:
                status2.config(text="手机拒绝了连接：密码不对（用 --password 填手机上的密码）")
            else:
                status2.config(text="自动找手机…（%s）" % (audio.reason if audio.packets == 0 else "等状态回执"))

        if player.backend == "none" and not args.no_play:
            status3.config(text="没有可用的播放器（%s）；装了 pygame 就能出声，声音仍会存进 %s" % (player.error[:60], WAV_PATH))
        window.title("大肥鱼也要看 | %s | %d帧 %d包" % (query.ip or "?", rx.frames, audio.packets))
        window.after(80, pump)

    pump()
    toggle()

    try:
        window.mainloop()
    finally:
        rx.stop()
        query.stop()
        if audio is not None:
            audio.stop()
        player.stop()
        if sink is not None:
            sink.close()
    return 0


# ---------------------------------------------------------------- 无界面模式

def headless(args):
    """--no-gui：跑 N 秒，验证链路是否通，顺便存 jpg/wav。"""
    eyes_view.ensure_dirs()

    rx = VideoReceiver()
    rx.ip = args.ip
    rx.video_port = args.port

    sink = WavSink(WAV_PATH) if (not args.no_wav and not args.no_audio) else None
    player = Playback(enabled=False)

    # --no-audio：不占 8082，可以和一个正在跑的 HearWhisper 共存
    audio = None if args.no_audio else AudioReceiver(args.audio_port)
    if audio is not None and sink is not None:
        audio.on_pcm = sink.feed

    query = PhoneQuery(args.ip, args.control_port, args.port, args.audio_port, args.password)
    query.on_chat = lambda m: print("手机说：%s" % m.get("text", ""))

    if not rx.start():
        print("视频端口打不开：", rx.reason)
        return 1
    if audio is not None and not audio.start():
        print("音频端口打不开：", audio.reason)
        rx.stop()
        return 1

    query.start()
    if args.no_audio:
        print("开始接收 %d 秒：视频 UDP %d（--no-audio：不接声音，8082 留给别人）…" % (args.seconds, args.port))
    else:
        print("开始接收 %d 秒：视频 UDP %d，音频 UDP %d …" % (args.seconds, args.port, args.audio_port))
    t0 = time.time()
    try:
        while time.time() - t0 < args.seconds:
            time.sleep(0.2)
    finally:
        rx.stop()
        query.stop()
        if audio is not None:
            audio.stop()
        player.stop()
        if sink is not None:
            sink.close()

    st, st_at = query.snapshot()
    print("视频：收 %d 帧 / %d 包 / 坏 %d / 尺寸 %s" % (rx.frames, rx.pkts, rx.bad, rx.last_size))
    if audio is not None:
        print("声音：收 %d 包 / %d 字节 / 丢 %d / 电平 %.2f" % (audio.packets, audio.bytes, audio.lost, audio.level))
    else:
        print("声音：--no-audio（没接）")
    if st:
        print("手机：%s" % json.dumps(st, ensure_ascii=False, sort_keys=True))
    elif query.auth_error:
        print("手机：拒绝了连接（密码不对）")
    else:
        print("手机：没收到状态回执")
    if sink is not None and os.path.exists(WAV_PATH):
        size = os.path.getsize(WAV_PATH)
        print("已保存：%s（%d 字节）" % (WAV_PATH, size))
    if os.path.exists(eyes_view.LATEST):
        print("已保存：%s" % eyes_view.LATEST)

    ok = rx.frames > 0 and (args.no_audio or audio.packets > 0)
    print("结果：", "OK" if ok else "失败（没收到画面%s）" % ("" if args.no_audio else "或声音"))
    return 0 if ok else 1


def _dir_writable(path):
    """真的能建目录并写文件才算可写（沙箱里 os.access 不可靠）。"""
    try:
        os.makedirs(path, exist_ok=True)
        probe = os.path.join(path, ".dfy-write-test")
        with open(probe, "w", encoding="utf-8") as f:
            f.write("ok")
        os.remove(probe)
        return True
    except OSError:
        return False


def ensure_shots_writable():
    """产物目录不可写时（受限沙箱 / 只读目录），自动回退到临时目录。

    否则 eyes_view.ensure_dirs() 会直接抛 PermissionError，看起来像程序坏了。
    """
    global SHOTS, WAV_PATH

    if _dir_writable(SHOTS):
        return True

    fallback = os.path.join(tempfile.gettempdir(), "大肥鱼也要看", "shots")
    if not _dir_writable(fallback):
        return False

    print("提示：%s 写不进去（权限不足），产物改存到 %s" % (SHOTS, fallback))
    print("      想指定别处，用 --out-dir 给一个可写目录。")

    SHOTS = fallback
    WAV_PATH = os.path.join(SHOTS, "latest.wav")
    eyes_view.SHOTS = SHOTS
    eyes_view.HISTORY = os.path.join(SHOTS, "history")
    eyes_view.LATEST = os.path.join(SHOTS, "latest.jpg")
    return True


def apply_out_dir(path):
    """把产物目录改到别处（自测时用，别弄脏 eyes/shots）。"""
    global SHOTS, WAV_PATH

    if not path:
        return

    SHOTS = os.path.abspath(path)
    WAV_PATH = os.path.join(SHOTS, "latest.wav")
    eyes_view.SHOTS = SHOTS
    eyes_view.HISTORY = os.path.join(SHOTS, "history")
    eyes_view.LATEST = os.path.join(SHOTS, "latest.jpg")


def main():
    ap = argparse.ArgumentParser(description="手机相机 + 麦克风接收端（画面 + 声音）")
    ap.add_argument("--ip", default="auto", help="手机 IP，默认 auto（自动发现）")
    ap.add_argument("--control-port", type=int, default=8080, help="手机控制端口（默认 8080）")
    ap.add_argument("--port", type=int, default=8081, help="视频端口（默认 8081）")
    ap.add_argument("--audio-port", type=int, default=8082, help="音频端口（默认 8082）")
    ap.add_argument("--password", default=None, help="手机设置的连接密码（没设就不用填）")
    ap.add_argument("--no-play", action="store_true", help="不放声音")
    ap.add_argument("--no-audio", action="store_true",
                    help="完全不接声音（不占 8082，可和 HearWhisper 同时跑，只看画面）")
    ap.add_argument("--no-wav", action="store_true", help="不存 wav")
    ap.add_argument("--no-gui", action="store_true", help="不开窗口")
    ap.add_argument("--out-dir", default=None, help="产物目录，默认 eyes/shots")
    ap.add_argument("--seconds", type=float, default=10.0, help="--no-gui 时收多少秒")
    args = ap.parse_args()

    setup_paths_for_frozen()
    apply_out_dir(args.out_dir)
    ensure_shots_writable()
    eyes_view.ensure_dirs()

    if args.no_audio and not args.no_gui:
        print("注意：--no-audio 只在无界面模式生效，已自动切换为 --no-gui。")
        args.no_gui = True
    if args.no_gui:
        return headless(args)
    return gui(args)


if __name__ == "__main__":
    sys.exit(main())
