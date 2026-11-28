"""「眼睛 + 耳朵 + 嘴巴」—— 电脑看手机画面、听手机声音，还能反过来给手机发提示

在 `eye_and_ear.py` 的基础上多了一条**下行**通道：电脑可以往手机推文字或声音，
手机上会弹出横幅、念出文字、把声音放出来。原有的 `eyes_view.py` / `eye_and_ear.py` 都没动。

    python eye_ear_and_mouth.py                       # GUI：画面 + 声音 + 发消息
    python eye_ear_and_mouth.py --send-text "该喝水了"   # 只发一条文字（默认连发 3 次防丢包）
    python eye_ear_and_mouth.py --tts "该休息一下了"     # 电脑合成语音再发给手机播放
    python eye_ear_and_mouth.py --send-wav hello.wav    # 把现成的 wav 推给手机
    python eye_ear_and_mouth.py --stop-mouth            # 让手机停止播放/朗读

嘴巴协议（电脑 → 手机，UDP 8083）：
    文字：0xB1 | UTF-8 JSON  {"id":1,"text":"...","speak":1,"ttl":8}
    语音：0xA6 | 序号 | PCM   16 kHz / 单声道 / 16 位小端，一包 20 ms

依赖：接收端同 eye_and_ear.py（pygame 可选）；电脑合成语音用 Windows 自带 SAPI，
      没有就自动退回“让手机自己念”。
"""

import argparse
import json
import os
import socket
import subprocess
import sys
import tempfile
import threading
import time
import wave

import eye_and_ear as ee
import eyes_view

import tkinter as tk
from tkinter import filedialog, messagebox

from PIL import ImageTk

# ---- 嘴巴协议（必须和手机端 CamProtocol 对上）----
MOUTH_PORT = 8083
MOUTH_MAGIC = 0xB1
SPEECH_MAGIC = 0xA6
SPEECH_TEXT_MAGIC = 0xA7   # 语音原文（先发它，再发 0xA6 语音包）
SAMPLE_RATE = 16000
FRAME_BYTES = 640            # 20 ms
TEXT_REPEAT = 3              # 一条文字发几遍（手机按 id 去重）


# ---------------------------------------------------------------- 发消息

class MouthSender:
    """往手机 8083 推文字 / PCM。"""

    def __init__(self, port=MOUTH_PORT, password=None):
        self.port = port
        self.token = ee.password_token(password)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.seq = 0
        # 用时间戳当起点：每次运行 id 都不一样，手机端才能按 id 去重又不误杀
        self.msg_id = int(time.time() * 1000) % 2_000_000_000
        self.texts_sent = 0
        self.audio_bytes = 0
        self.last_error = ""
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._speech_thread = None

    def close(self):
        self._stop.set()
        thread = self._speech_thread
        if thread is not None and thread.is_alive():
            thread.join(timeout=1.0)
        try:
            self.sock.close()
        except Exception:
            pass

    # ---- 文字 ----
    def send_text(self, ip, text, speak=True, ttl=8.0, repeat=TEXT_REPEAT):
        text = (text or "").strip()
        if not text or not ip or ip == "auto":
            return False

        with self._lock:
            self.msg_id = (self.msg_id + 1) % 2_000_000_000
            payload = {
                "id": self.msg_id,
                "text": text,
                "speak": 1 if speak else 0,
                "ttl": float(ttl),
            }
            if self.token:
                payload["token"] = self.token
            packet = bytes([MOUTH_MAGIC]) + json.dumps(payload, ensure_ascii=False).encode("utf-8")

            ok = False
            for _ in range(max(1, repeat)):
                try:
                    self.sock.sendto(packet, (ip, self.port))
                    ok = True
                except Exception as e:
                    self.last_error = repr(e)
                time.sleep(0.03)

            if ok:
                self.texts_sent += 1
            return ok

    def send_voice_text(self, ip, text, repeat=2):
        """告诉手机「接下来这段语音说的是什么」，手机上会显示在语音气泡里。"""
        text = (text or "").strip()
        if not text or not ip or ip == "auto":
            return False

        payload = {"text": text[:200]}
        if self.token:
            payload["token"] = self.token
        packet = bytes([SPEECH_TEXT_MAGIC]) + json.dumps(payload, ensure_ascii=False).encode("utf-8")

        ok = False
        for _ in range(max(1, repeat)):
            try:
                self.sock.sendto(packet, (ip, self.port))
                ok = True
            except Exception as e:
                self.last_error = repr(e)
            time.sleep(0.02)
        return ok

    def stop_speech(self, ip, repeat=TEXT_REPEAT):
        if not ip or ip == "auto":
            return False
        stop_payload = {"stop": 1}
        if self.token:
            stop_payload["token"] = self.token
        packet = bytes([MOUTH_MAGIC]) + json.dumps(stop_payload, ensure_ascii=False).encode("utf-8")
        ok = False
        for _ in range(max(1, repeat)):
            try:
                self.sock.sendto(packet, (ip, self.port))
                ok = True
            except Exception as e:
                self.last_error = repr(e)
            time.sleep(0.03)
        return ok

    # ---- 声音 ----
    def send_pcm(self, ip, pcm, pace=True):
        """按 20 ms 一包推；pace=True 时按真实时间发（手机端直接播就是实时的）。"""
        if not ip or ip == "auto":
            return False
        self._stop.clear()
        total = len(pcm)
        for offset in range(0, total, FRAME_BYTES):
            if self._stop.is_set():
                break
            chunk = pcm[offset:offset + FRAME_BYTES]
            with self._lock:
                self.seq = (self.seq + 1) & 0xFF
                packet = bytes([SPEECH_MAGIC, self.seq]) + chunk
                try:
                    self.sock.sendto(packet, (ip, self.port))
                    self.audio_bytes += len(chunk)
                except Exception as e:
                    self.last_error = repr(e)
                    return False
            if pace:
                time.sleep(FRAME_BYTES / float(SAMPLE_RATE * 2))
        return True

    def send_wav(self, ip, path, wait=True, max_seconds=180.0):
        """把 wav 转成 16k/单声道/16bit，然后实时推给手机。"""
        pcm = load_wav_pcm(path, max_seconds=max_seconds)
        if not pcm:
            return False

        def run():
            self.send_pcm(ip, pcm)

        if not wait:
            self._speech_thread = threading.Thread(target=run, daemon=True)
            self._speech_thread.start()
            return True

        run()
        return True


def load_wav_pcm(path, max_seconds=180.0):
    """读任意 wav → 16 kHz / 单声道 / 16 位小端 PCM。"""
    import audioop

    with wave.open(path, "rb") as w:
        channels = w.getnchannels()
        width = w.getsampwidth()
        rate = w.getframerate()
        frames = w.readframes(w.getnframes())

    if channels not in (1, 2):
        raise ValueError("只支持 1 或 2 声道的 wav，当前 %d 声道" % channels)
    if width not in (1, 2, 3, 4):
        raise ValueError("不认识的采样位宽：%d 字节" % width)

    if width != 2:
        frames = audioop.lin2lin(frames, width, 2)
        width = 2
    if channels == 2:
        frames = audioop.tomono(frames, 2, 0.5, 0.5)
        channels = 1
    if rate != SAMPLE_RATE:
        frames, _ = audioop.ratecv(frames, 2, 1, rate, SAMPLE_RATE, None)

    if max_seconds:
        limit = int(max_seconds * SAMPLE_RATE) * 2
        if len(frames) > limit:
            frames = frames[:limit]

    # 补偶数长度，避免最后一包被截半个采样
    if len(frames) % 2:
        frames = frames[:-1]
    return frames


def sapi_tts_wav(text, out_path):
    """用 Windows 自带 SAPI 把文字合成成 wav（没有就抛异常，调用方退回手机朗读）。"""
    if not text.strip():
        raise ValueError("文字为空")

    workdir = tempfile.mkdtemp(prefix="eyes_tts_")
    txt_path = os.path.join(workdir, "text.txt")
    ps1_path = os.path.join(workdir, "tts.ps1")

    with open(txt_path, "w", encoding="utf-8") as f:
        f.write(text)

    script = """
Add-Type -AssemblyName System.Speech
$text = Get-Content -Raw -Encoding UTF8 '%s'
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
$synth.Rate = 0
$synth.Volume = 100
$synth.SetOutputToWaveFile('%s')
$synth.Speak($text)
$synth.Dispose()
""" % (txt_path, out_path)

    # PowerShell 5.1 按 BOM 判断编码，中文才不乱
    with open(ps1_path, "w", encoding="utf-8-sig") as f:
        f.write(script)

    ps_exe = os.path.join(os.environ.get("SystemRoot", r"C:\Windows"),
                          "System32", "WindowsPowerShell", "v1.0", "powershell.exe")
    if not os.path.exists(ps_exe):
        ps_exe = "powershell"

    result = subprocess.run(
        [ps_exe, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ps1_path],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=60,
    )
    if result.returncode != 0 or not os.path.exists(out_path) or os.path.getsize(out_path) < 1000:
        raise RuntimeError("SAPI 合成失败：%s" % (result.stderr.strip() or "没有生成 wav"))


# ---------------------------------------------------------------- 发送模式（无界面）

def resolve_ip(query, timeout=10.0):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if query.ip and query.ip != "auto" and query.online:
            return query.ip
        time.sleep(0.2)
    return None


def send_only(args):
    query = ee.PhoneQuery(args.ip, args.control_port, args.port, args.audio_port, args.password)
    query.on_chat = lambda m: print("手机说：%s" % m.get("text", ""))
    query.start()
    mouth = MouthSender(args.mouth_port, args.password)

    try:
        ip = resolve_ip(query)
        if not ip:
            print("没找到手机（先用手机 App 点「启动」，或 --ip 指定地址）")
            return 1
        print("手机：%s  嘴巴端口：%d" % (ip, args.mouth_port))

        if args.stop_mouth:
            ok = mouth.stop_speech(ip)
            print("停止播放指令：", "已发送" if ok else "发送失败")

        if args.send_text:
            ok = mouth.send_text(ip, args.send_text, speak=not args.no_speak, ttl=args.ttl)
            print("文字：%s（%s）" % (args.send_text, "已发送" if ok else "发送失败"))

        if args.tts:
            wav = os.path.join(tempfile.mkdtemp(prefix="eyes_tts_"), "speech.wav")
            try:
                sapi_tts_wav(args.tts, wav)
                print("电脑合成语音：%s（%.1f KB）" % (wav, os.path.getsize(wav) / 1024.0))
                mouth.send_voice_text(ip, args.tts)
                mouth.send_wav(ip, wav, wait=True)
            except Exception as e:
                print("合成失败，改成让手机朗读：%s" % e)
                mouth.send_text(ip, args.tts, speak=True, ttl=args.ttl)

        if args.send_wav:
            try:
                mouth.send_wav(ip, args.send_wav, wait=True)
                print("语音文件已发送：%s" % args.send_wav)
            except Exception as e:
                print("发送 wav 失败：%s" % e)
                return 1

        time.sleep(max(0.5, args.seconds))

        if args.verify:
            status, at = query.snapshot()
            if not status:
                print("校验失败：没收到手机状态")
                return 1
            print(
                "手机回执：mouth_texts=%s mouth_audio_ms=%s mouth_last=%r mouth_port=%s"
                % (
                    status.get("mouth_texts"),
                    status.get("mouth_audio_ms"),
                    status.get("mouth_last"),
                    status.get("mouth_port"),
                )
            )
            if args.send_text and int(status.get("mouth_texts") or 0) < 1:
                print("校验失败：手机没收到文字")
                return 1
            if args.tts or args.send_wav:
                if int(status.get("mouth_audio_ms") or 0) < 300:
                    print("校验失败：手机没收到语音")
                    return 1
            print("校验通过")
        return 0
    finally:
        mouth.close()
        query.stop()


# ---------------------------------------------------------------- GUI

def gui(args):
    eyes_view.ensure_dirs()
    ui_scale = ee.enable_dpi_awareness()

    rx = ee.VideoReceiver()
    rx.ip = args.ip
    rx.video_port = args.port

    sink = ee.WavSink(ee.WAV_PATH) if not args.no_wav else None
    player = ee.Playback(enabled=not args.no_play)

    def on_pcm(pcm):
        player.feed(pcm)
        if sink is not None:
            sink.feed(pcm)

    audio = ee.AudioReceiver(args.audio_port, on_pcm=on_pcm)
    query = ee.PhoneQuery(args.ip, args.control_port, args.port, args.audio_port, args.password)
    query.on_chat = lambda m: print("手机说：%s" % m.get("text", ""))
    mouth = MouthSender(args.mouth_port, args.password)

    window = tk.Tk()
    window.title("大肥鱼也要看 · 手机眼睛 + 耳朵 + 嘴巴")
    try:
        window.tk.call("tk", "scaling", ui_scale * 96.0 / 72.0)
    except Exception:
        pass
    window.geometry("%dx%d" % (int(1020 * ui_scale), int(860 * ui_scale)))
    window.configure(bg="#0b0f14")
    font = ("Noto Sans Mono", 10)
    small = ("Noto Sans Mono", 9)

    bar = tk.Frame(window, bg="#0b0f14")
    bar.pack(fill=tk.X, padx=8, pady=6)
    tk.Label(bar, text="手机IP：", fg="#7c8a9a", bg="#0b0f14", font=font).pack(side=tk.LEFT)
    ip_var = tk.StringVar(value=args.ip)
    tk.Entry(bar, textvariable=ip_var, width=15, font=font).pack(side=tk.LEFT)
    tk.Label(bar, text="视频口：", fg="#7c8a9a", bg="#0b0f14", font=font).pack(side=tk.LEFT)
    port_var = tk.StringVar(value=str(args.port))
    tk.Entry(bar, textvariable=port_var, width=6, font=font).pack(side=tk.LEFT)
    tk.Label(bar, text="音频口：", fg="#7c8a9a", bg="#0b0f14", font=font).pack(side=tk.LEFT)
    aport_var = tk.StringVar(value=str(args.audio_port))
    tk.Entry(bar, textvariable=aport_var, width=6, font=font).pack(side=tk.LEFT)
    tk.Label(bar, text="嘴巴口：", fg="#7c8a9a", bg="#0b0f14", font=font).pack(side=tk.LEFT)
    mport_var = tk.StringVar(value=str(args.mouth_port))
    tk.Entry(bar, textvariable=mport_var, width=6, font=font).pack(side=tk.LEFT)

    conn_btn = tk.Button(bar, text="连接", font=font, width=6)
    conn_btn.pack(side=tk.LEFT, padx=6)
    mute_btn = tk.Button(bar, text="电脑静音", font=font, width=8)
    mute_btn.pack(side=tk.LEFT)
    phone_mic_btn = tk.Button(bar, text="手机静音", font=font, width=8)
    phone_mic_btn.pack(side=tk.LEFT, padx=6)

    canvas = tk.Canvas(window, bg="black", highlightthickness=0)
    canvas.pack(fill=tk.BOTH, expand=True, padx=8)

    # ---- 嘴巴面板 ----
    mouth_bar = tk.Frame(window, bg="#111820")
    mouth_bar.pack(fill=tk.X, padx=8, pady=(6, 0))
    tk.Label(mouth_bar, text="给手机发提示：", fg="#9fb0c0", bg="#111820", font=font).pack(side=tk.LEFT)
    text_var = tk.StringVar()
    text_entry = tk.Entry(mouth_bar, textvariable=text_var, font=font)
    text_entry.pack(side=tk.LEFT, fill=tk.X, expand=True, padx=6)
    speak_var = tk.BooleanVar(value=True)
    tk.Checkbutton(mouth_bar, text="手机朗读", variable=speak_var, fg="#c7d2de", bg="#111820",
                   selectcolor="#1b2430", activebackground="#111820", font=small).pack(side=tk.LEFT)
    send_btn = tk.Button(mouth_bar, text="发送文字", font=font, width=9)
    send_btn.pack(side=tk.LEFT, padx=4)
    tts_btn = tk.Button(mouth_bar, text="合成语音发送", font=font, width=11)
    tts_btn.pack(side=tk.LEFT)
    wav_btn = tk.Button(mouth_bar, text="发送 WAV…", font=font, width=10)
    wav_btn.pack(side=tk.LEFT, padx=4)
    stop_btn = tk.Button(mouth_bar, text="停止播放", font=font, width=8)
    stop_btn.pack(side=tk.LEFT)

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
    action = {"until": 0.0}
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
        try:
            mouth.port = int(mport_var.get() or 8083)
        except Exception:
            mouth.port = 8083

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

    def phone_ip():
        return query.ip if query.ip and query.ip != "auto" else (rx.ip if rx.ip != "auto" else "")

    def set_action(text):
        """底部第三行临时显示“我刚做了什么”，4 秒内不被状态刷新覆盖。"""
        status3.config(text=text)
        action["until"] = time.time() + 4.0

    def do_send_text(event=None):
        text = text_var.get().strip()
        if not text:
            return
        ip = phone_ip()
        if not ip:
            set_action("还没连上手机，发不出去")
            return
        ok = mouth.send_text(ip, text, speak=speak_var.get(), ttl=args.ttl)
        set_action(("已发给手机：%s" % text) if ok else ("发送失败：%s" % mouth.last_error))
        text_var.set("")

    def do_send_tts():
        text = text_var.get().strip()
        if not text:
            return
        ip = phone_ip()
        if not ip:
            set_action("还没连上手机，发不出去")
            return
        set_action("正在合成语音…")
        window.update_idletasks()
        wav = os.path.join(tempfile.mkdtemp(prefix="eyes_tts_"), "speech.wav")
        try:
            sapi_tts_wav(text, wav)
            mouth.send_voice_text(ip, text)
            mouth.send_wav(ip, wav, wait=False)
            set_action("已开始发送合成语音：%s" % text)
            text_var.set("")
        except Exception as e:
            ok = mouth.send_text(ip, text, speak=True, ttl=args.ttl)
            set_action("电脑合成不可用（%s），已改成手机朗读：%s" % (e, "成功" if ok else "失败"))

    def do_send_wav():
        path = filedialog.askopenfilename(title="选一个 wav 发给手机", filetypes=[("WAV", "*.wav")])
        if not path:
            return
        ip = phone_ip()
        if not ip:
            set_action("还没连上手机，发不出去")
            return
        try:
            mouth.send_wav(ip, path, wait=False)
            set_action("已开始发送：%s" % os.path.basename(path))
        except Exception as e:
            set_action("发送失败：%s" % e)

    def do_stop_mouth():
        ip = phone_ip()
        if not ip:
            return
        mouth.stop_speech(ip)
        set_action("已让手机停止播放")

    send_btn.config(command=do_send_text)
    tts_btn.config(command=do_send_tts)
    wav_btn.config(command=do_send_wav)
    stop_btn.config(command=do_stop_mouth)
    text_entry.bind("<Return>", do_send_text)

    def pump():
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
                text="手机 %s · 摄像头%s · 麦克风%s · SD%s · %sdBm · 播放器 %s   |   已发 %d 条文字 / %.1f 秒语音"
                % (
                    query.ip or "?",
                    "好" if st.get("cam") else "异常",
                    "开" if st.get("mic") else "关",
                    "好" if st.get("sd") else "异常",
                    st.get("rssi", "?"),
                    player.backend,
                    mouth.texts_sent,
                    mouth.audio_bytes / float(SAMPLE_RATE * 2),
                )
            )
            if time.time() > action["until"]:
                status3.config(
                    text="手机回执：收到 %s 条提示 / %.1f 秒语音 · 嘴巴端口 %s · 最后一条：%s"
                    % (
                        st.get("mouth_texts", "?"),
                        int(st.get("mouth_audio_ms") or 0) / 1000.0,
                        st.get("mouth_port", "?"),
                        (st.get("mouth_last") or "—"),
                    )
                )
        else:
            status2.config(text="自动找手机…（%s）" % (audio.reason if audio.packets == 0 else "等状态回执"))
            if time.time() > action["until"]:
                status3.config(text="")

        window.title("大肥鱼也要看 | %s | %d帧 %d包" % (query.ip or "?", rx.frames, audio.packets))
        window.after(80, pump)

    pump()
    toggle()

    try:
        window.mainloop()
    finally:
        rx.stop()
        query.stop()
        audio.stop()
        player.stop()
        mouth.close()
        if sink is not None:
            sink.close()
    return 0


def main():
    ap = argparse.ArgumentParser(description="手机相机 + 麦克风 + 给手机发提示（文字/语音）")
    ap.add_argument("--ip", default="auto", help="手机 IP，默认 auto")
    ap.add_argument("--control-port", type=int, default=8080)
    ap.add_argument("--port", type=int, default=8081, help="视频端口")
    ap.add_argument("--audio-port", type=int, default=8082, help="音频端口")
    ap.add_argument("--mouth-port", type=int, default=MOUTH_PORT, help="嘴巴端口（手机收提示用）")
    ap.add_argument("--password", default=None, help="手机设置的连接密码（没设就不用填）")
    ap.add_argument("--no-play", action="store_true", help="不放手机传来的声音")
    ap.add_argument("--no-wav", action="store_true", help="不存 wav")
    ap.add_argument("--no-gui", action="store_true", help="不开窗口")
    ap.add_argument("--send-text", default=None, metavar="TEXT", help="给手机发一条文字后退出")
    ap.add_argument("--tts", default=None, metavar="TEXT", help="用电脑 SAPI 合成语音发给手机")
    ap.add_argument("--send-wav", default=None, metavar="FILE", help="把 wav 发给手机")
    ap.add_argument("--stop-mouth", action="store_true", help="让手机停止播放/朗读")
    ap.add_argument("--no-speak", action="store_true", help="发文字但不要让手机念")
    ap.add_argument("--ttl", type=float, default=8.0, help="手机横幅显示多少秒")
    ap.add_argument("--seconds", type=float, default=2.0, help="发送后等多久再退出（给手机处理时间）")
    ap.add_argument("--verify", action="store_true", help="发送后查手机状态确认收到")
    ap.add_argument("--out-dir", default=None, help="产物目录，默认 eyes/shots")
    args = ap.parse_args()

    ee.setup_paths_for_frozen()
    ee.apply_out_dir(args.out_dir)
    ee.ensure_shots_writable()
    eyes_view.ensure_dirs()

    send_mode = any([args.send_text, args.tts, args.send_wav, args.stop_mouth])
    if args.no_gui or send_mode:
        return send_only(args)
    return gui(args)


if __name__ == "__main__":
    sys.exit(main())
