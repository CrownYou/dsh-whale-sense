"""「眼睛」—— ESP32-CAM 实时看图器（纯接收端）

人类使用说明见同目录 README.md；AI 代理的操作契约见同目录 AGENT.md。

板子上的 main.py 一行都不用改：它本来就在把 JPEG 分片推到 UDP 8081 端口，
只是需要一个"听众"告诉它往哪里发。本程序就是那个听众：

  * 定时向板子的 8080 端口发一条 {"_ask_status":1}
    —— 板子靠这条包学会"手机/电脑的 IP"，才开始往这边推图（和 DashCam 同一个机制）
  * 在 UDP 8081 上收分片（EC | fid | idx | nchunk），拼帧、校验、解码
  * 显示在窗口里，同时落盘：
        shots/latest.jpg           最新一张（读图工具读这个就能看到画面）
        shots/history/<时间>.jpg   存档

用法：
  python eyes_view.py                     # GUI
  python eyes_view.py --grab              # 只抓一张存成 latest.jpg 后退出
  python eyes_view.py --scan              # 扫描局域网，找开着 8081 的板子

注意：本程序和 DashCam.py 抢同一个 UDP 8081 端口，两个不能同时开。
"""

import argparse
import io
import json
import os
import socket
import struct
import sys
import threading
import time
import tkinter as tk
from tkinter import messagebox, ttk

from PIL import Image, ImageTk

HERE = os.path.dirname(os.path.abspath(__file__))
SHOTS = os.path.join(HERE, "shots")
HISTORY = os.path.join(SHOTS, "history")
LATEST = os.path.join(SHOTS, "latest.jpg")
CONFIG_PATH = os.path.join(HERE, "config.json")   # 记住旋转角等偏好

DEFAULT_IP = "192.168.1.23"
CTRL_PORT = 8080
VIDEO_PORT = 8081
MAGIC = 0xEC

# 历史图保留策略：达到任意一条就开始删最旧的（0 = 不限制）
HISTORY_KEEP = 200            # 最多保留多少张
HISTORY_MAX_MB = 200          # 或者总共别超过多少 MB


def ensure_dirs():
    os.makedirs(SHOTS, exist_ok=True)
    os.makedirs(HISTORY, exist_ok=True)


def prune_history(verbose=False):
    """只保留最近的若干张历史图，超出 HISTORY_KEEP 或 HISTORY_MAX_MB 就删最旧的。

    文件名是 YYYYmmdd-HHMMSS，按名字排序就是按时间排序，不用 stat。
    latest.jpg 永远不会被删。
    """
    try:
        names = sorted(n for n in os.listdir(HISTORY) if n.lower().endswith(".jpg"))
    except Exception:
        return 0
    if not names:
        return 0

    removed = 0
    # 1) 按张数
    if HISTORY_KEEP and len(names) > HISTORY_KEEP:
        for n in names[:len(names) - HISTORY_KEEP]:
            try:
                os.remove(os.path.join(HISTORY, n))
                removed += 1
            except Exception:
                pass
        names = names[len(names) - HISTORY_KEEP:]

    # 2) 按总大小
    if HISTORY_MAX_MB:
        limit = HISTORY_MAX_MB * 1024 * 1024
        sizes = []
        total = 0
        for n in names:
            p = os.path.join(HISTORY, n)
            try:
                s = os.path.getsize(p)
            except Exception:
                s = 0
            sizes.append((p, s))
            total += s
        i = 0
        while total > limit and i < len(sizes):
            p, s = sizes[i]
            try:
                os.remove(p)
                total -= s
                removed += 1
            except Exception:
                pass
            i += 1

    if verbose and removed:
        print("清理历史图 %d 张（保留最多 %d 张 / %d MB）" % (
            removed, HISTORY_KEEP, HISTORY_MAX_MB))
    return removed


def local_ip():
    try:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            s.connect(("8.8.8.8", 80))
            return s.getsockname()[0]
        finally:
            s.close()
    except Exception:
        return None


def discover(timeout=3.0):
    """广播一条状态查询，板子会从自己的 IP 回包。

    UDP 模式下板子不开 TCP 服务，所以不能靠扫端口找它；但它的控制口是
    UDP 8080 且绑在 0.0.0.0，广播能收到，回包就暴露了 IP。
    而且这条广播还顺便让板子记住了"往哪个 IP 推图"。
    """
    base = local_ip()
    if not base:
        print("拿不到本机 IP，先确认电脑连着 WiFi")
        return []
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
    try:
        s.bind(("0.0.0.0", CTRL_PORT))
    except Exception as e:
        print("UDP %d 被占用（DashCam 开着？）：%r" % (CTRL_PORT, e))
        return []
    s.settimeout(0.5)
    prefix = base.rsplit(".", 1)[0]
    targets = ["%s.255" % prefix, "255.255.255.255"]
    msg = b'{"_ask_status":1}'
    found = []
    t0 = time.time()
    while time.time() - t0 < timeout:
        for t in targets:
            try:
                s.sendto(msg, (t, CTRL_PORT))
            except Exception:
                pass
        try:
            data, addr = s.recvfrom(4096)
        except Exception:
            continue
        ip = addr[0]
        if ip in found:
            continue
        try:
            import json
            j = json.loads(data.decode("utf-8"))
        except Exception:
            continue
        if "cam" in j or "frames" in j:
            found.append(ip)
            print("  发现板子: %s  (摄像头%s SD%s 已拍%s帧)" % (
                ip, "好" if j.get("cam") else "异常",
                "好" if j.get("sd") else "异常", j.get("frames", "?")))
    s.close()
    if not found:
        print("  没找到。确认板子在跑 main.py、电脑和板子是同一个 WiFi。")
    return found


def scan(port=VIDEO_PORT):
    return discover()


#: 板子认的分辨率（和 main.py 的 FS_MAP 一一对应）
RESOLUTIONS = ["96×96", "160×120", "176×144", "240×160", "240×240",
               "320×240", "352×288", "480×320", "640×480", "800×600"]


def send_control(ip, payload, timeout=2.5, want_reply=True):
    """给板子发一条控制指令，返回 (板子状态 dict 或 None, 实际回包的 IP)。

    这是「设置分辨率 / 帧率 / 补光」的唯一通道，GUI 和命令行都走这里。
    板子收到后会把它记成 peer 并回一条状态 JSON。
    """
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        s.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
    except Exception:
        pass
    bind_ok = True
    try:
        s.bind(("0.0.0.0", CTRL_PORT))
    except Exception:
        bind_ok = False   # 端口被别的 eyes_view / DashCam 占着，发得出去但收不到回执
    msg = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    try:
        s.sendto(msg, (ip, CTRL_PORT))
        if not want_reply:
            return None, ip
        if not bind_ok:
            print("提示：UDP %d 被占用（有别的 eyes_view / DashCam 在跑？），收不到回执" % CTRL_PORT)
            return None, ip
        s.settimeout(timeout)
        t0 = time.time()
        while time.time() - t0 < timeout:
            try:
                data, addr = s.recvfrom(4096)
            except Exception:
                break
            try:
                j = json.loads(data.decode("utf-8"))
            except Exception:
                continue
            if "cam" in j or "frames" in j:
                return j, addr[0]
    except Exception:
        pass
    finally:
        s.close()
    return None, ip


class Receiver:
    """收分片、拼帧、解码。全部在后台线程里做，别拖累 Tk。"""

    def __init__(self):
        self.sock = None
        self.running = False
        self.ip = DEFAULT_IP
        self.video_port = VIDEO_PORT
        self.latest = None          # PIL Image
        self.latest_ts = 0.0
        self.frames = 0
        self.bad = 0
        self.pkts = 0
        self.bytes = 0
        self.reason = "还没开始"
        self.status = {}
        self.rotate_deg = 0         # 画面旋转，0/90/180/270（镜头装歪了就调这个）
        self.last_size = (0, 0)     # 板子实际发来的画面尺寸（改动分辨率后用它确认）
        self.auto_ip = True         # 自动跟随板子 IP 变化
        self._lock = threading.Lock()
        self._keep = 0.0
        self._pruned = 0.0

    # ---------- 心跳 + 自动发现 IP ----------
    def _subnet_bcast(self):
        # 用「本机」IP 推广播地址：板子的 IP 可能已经不对了，不能用它算子网
        ip = local_ip()
        if not ip:
            return "255.255.255.255"
        try:
            return ip.rsplit(".", 1)[0] + ".255"
        except Exception:
            return "255.255.255.255"

    def _status_loop(self):
        """每轮：向「当前 IP + 广播」各发一条状态查询，然后收回复。

        板子的 IP 被 DHCP 换掉时，定向查询会石沉大海，但广播能到，
        回复里的来源地址就是它的新 IP —— 直接改 self.ip 跟上去，
        所以不需要手动查 IP。
        """
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            s.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
        except Exception:
            pass
        try:
            s.bind(("0.0.0.0", CTRL_PORT))
        except Exception as e:
            self.reason = "控制端口 %d 被占用（DashCam 开着？）%r" % (CTRL_PORT, e)
            return
        s.settimeout(1.0)
        msg = b'{"_ask_status":1}'
        while self.running:
            targets = []
            if self.ip and self.ip != "auto":
                targets.append(self.ip)
            targets.append(self._subnet_bcast())
            targets.append("255.255.255.255")
            for dst in targets:
                try:
                    s.sendto(msg, (dst, CTRL_PORT))
                except Exception:
                    pass
            try:
                data, addr = s.recvfrom(4096)
            except Exception:
                continue
            try:
                j = json.loads(data.decode("utf-8"))
            except Exception:
                continue
            if "cam" not in j and "frames" not in j:
                continue
            j["_at"] = time.time()
            self.status = j
            new_ip = addr[0]
            if self.auto_ip and new_ip != self.ip:
                old = self.ip
                self.ip = new_ip
                self.reason = "板子 IP: %s → %s（自动）" % (old or "?", new_ip)
        try:
            s.close()
        except Exception:
            pass

    # ---------- 收图 ----------
    def start(self):
        if self.running:
            return True
        try:
            self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4 << 20)
            self.sock.bind(("0.0.0.0", self.video_port))
        except Exception as e:
            self.reason = "UDP %d 绑定失败（是不是 DashCam 还开着？）%r" % (self.video_port, e)
            return False
        self.running = True
        threading.Thread(target=self._recv_loop, daemon=True).start()
        threading.Thread(target=self._status_loop, daemon=True).start()
        return True

    def stop(self):
        self.running = False
        prune_history(verbose=False)      # 退出时再清一次
        if self.sock is not None:
            try:
                self.sock.close()
            except Exception:
                pass
            self.sock = None

    def _recv_loop(self):
        bufs = {}
        sock = self.sock
        while self.running:
            try:
                data, _ = sock.recvfrom(2048)
            except Exception:
                time.sleep(0.02)
                continue
            if len(data) < 5 or data[0] != MAGIC:
                continue
            self.pkts += 1
            fid, idx, nchunk = data[1], data[2], data[3]
            if nchunk == 0 or idx >= nchunk:
                continue
            slot = bufs.get(fid)
            if slot is None or slot[0] != nchunk or time.time() - slot[2] > 2.0:
                slot = [nchunk, {}, time.time()]
                bufs[fid] = slot
            slot[1][idx] = data[4:]
            if len(slot[1]) == nchunk:
                del bufs[fid]
                frame = b"".join(slot[1][i] for i in range(nchunk))
                if len(frame) > 512 and frame[:2] == b"\xff\xd8" and frame[-2:] == b"\xff\xd9":
                    self._store(frame)
                else:
                    self.bad += 1
                    self.reason = "拼帧损坏"
            elif len(bufs) > 32:
                now = time.time()
                for k in [k for k, v in bufs.items() if now - v[2] > 2.0]:
                    bufs.pop(k, None)

    def _store(self, frame):
        try:
            im = Image.open(io.BytesIO(frame))
            im.load()
            im = im.copy()
        except Exception as e:
            self.bad += 1
            self.reason = "解码失败 %r" % (e,)
            return
        self.last_size = im.size      # 板子实际发来的尺寸（旋转前），改分辨率后靠它确认
        if self.rotate_deg:
            try:
                im = im.rotate(self.rotate_deg, expand=True)
            except Exception:
                pass
        with self._lock:
            self.latest = im
            self.latest_ts = time.time()
        self.frames += 1
        self.bytes += len(frame)
        self.reason = "ok"
        self.save(im)

    def save(self, im):
        """latest.jpg 每帧覆盖（存旋转后的）；history 最多 1 秒一张，并自动清理旧图。"""
        try:
            ensure_dirs()
            im.save(LATEST, "JPEG", quality=90)
            now = time.time()
            if now - self._keep >= 1.0:
                self._keep = now
                im.save(os.path.join(HISTORY, time.strftime("%Y%m%d-%H%M%S") + ".jpg"),
                        "JPEG", quality=90)
                # 每 30 秒清理一次，别每帧都去列目录
                if now - self._pruned >= 30.0:
                    self._pruned = now
                    prune_history(verbose=False)
        except Exception:
            pass

    def take(self):
        with self._lock:
            return self.latest, self.latest_ts, self.frames


# ---------------------------------------------------------------- CLI

def cli_grab(ip, video_port, timeout, rotate=0):
    ensure_dirs()
    r = Receiver()
    r.ip = ip
    r.rotate_deg = rotate
    r.video_port = video_port
    if not r.start():
        print("启动失败:", r.reason)
        return 1
    print("已开始监听 UDP %d，向 %s:%d 请求推流…" % (video_port, ip, CTRL_PORT))
    t0 = time.time()
    got = 0
    while time.time() - t0 < timeout:
        time.sleep(0.2)
        _, ts, n = r.take()
        if n > 0 and n != got:
            got = n
            if got >= 2:        # 拿到两帧，说明链路稳了
                break
    r.stop()
    if got == 0:
        print("超时没收到画面。检查：板子在跑 main.py、IP 对不对、DashCam 是不是还开着占端口。")
        return 1
    print("OK 收到 %d 帧，共 %d 包 / %d 字节（坏 %d）" % (got, r.pkts, r.bytes, r.bad))
    print("已保存:", LATEST)
    return 0


# ---------------------------------------------------------------- GUI

def gui(ip, video_port, rotate=0):
    ensure_dirs()
    rx = Receiver()
    rx.ip = ip
    rx.video_port = video_port
    rx.rotate_deg = rotate

    window = tk.Tk()
    window.title("ESP32-CAM 眼睛")
    window.geometry("960x720")
    font = ("Noto Sans Mono", 10)

    bar = tk.Frame(window)
    bar.pack(fill=tk.X, padx=6, pady=4)
    tk.Label(bar, text="板子IP：", font=font).pack(side=tk.LEFT)
    ip_var = tk.StringVar(value=ip)
    tk.Entry(bar, textvariable=ip_var, width=16, font=font).pack(side=tk.LEFT)
    tk.Label(bar, text="端口：", font=font).pack(side=tk.LEFT)
    port_var = tk.StringVar(value=str(video_port))
    tk.Entry(bar, textvariable=port_var, width=6, font=font).pack(side=tk.LEFT)
    conn_btn = tk.Button(bar, text="连接", font=font)
    conn_btn.pack(side=tk.LEFT, padx=6)
    tk.Button(bar, text="发现", font=font, command=lambda: do_scan()).pack(side=tk.LEFT)

    # 画质是可选的：默认「不改」，就完全不动板子的摄像头设置
    tk.Label(bar, text="  分辨率：", font=font).pack(side=tk.LEFT)
    reso_var = tk.StringVar(value="不改")
    ttk.Combobox(bar, textvariable=reso_var, width=9, state="readonly", font=font,
                 values=["不改"] + RESOLUTIONS
                 ).pack(side=tk.LEFT)
    tk.Button(bar, text="应用", font=font, command=lambda: apply_quality()).pack(side=tk.LEFT, padx=4)

    tk.Label(bar, text="帧率：", font=font).pack(side=tk.LEFT)
    fps_var = tk.StringVar(value="")
    tk.Entry(bar, textvariable=fps_var, width=5, font=font).pack(side=tk.LEFT)
    tk.Button(bar, text="应用", font=font, command=lambda: apply_fps()).pack(side=tk.LEFT, padx=4)

    canvas = tk.Canvas(window, bg="black", highlightthickness=0)
    canvas.pack(fill=tk.BOTH, expand=True, padx=6)

    bottom = tk.Frame(window)
    bottom.pack(fill=tk.X, padx=6, pady=6)
    status = tk.Label(bottom, text="未连接", anchor="w", font=font)
    status.pack(side=tk.LEFT)

    photo = [None, -1]
    state = {"on": False, "t0": 0.0}

    def set_status(t):
        status.config(text=t)

    def toggle():
        if state["on"]:
            rx.stop()
            state["on"] = False
            conn_btn.config(text="连接")
            set_status("已断开")
            return
        rx.ip = ip_var.get().strip()
        rx.video_port = int(port_var.get() or VIDEO_PORT)
        if not rx.start():
            messagebox.showerror("打不开端口", rx.reason)
            return
        state["on"] = True
        state["t0"] = time.time()
        conn_btn.config(text="断开")
        set_status("已连接 %s:%d，等画面…" % (rx.ip, rx.video_port))

    conn_btn.config(command=toggle)

    def do_scan():
        set_status("广播寻找板子…")
        window.update()

        def run():
            found = discover()
            if found:
                ip_var.set(found[0])
                window.after(0, lambda: set_status("找到 %s，点连接" % found[0]))
            else:
                window.after(0, lambda: set_status("没找到板子"))
        threading.Thread(target=run, daemon=True).start()

    def apply_quality():
        r = reso_var.get()
        if r == "不改":
            set_status("画质未改动（跟随板子当前设置）")
            return
        if r not in RESOLUTIONS:
            set_status("分辨率 %r 板子不认，可用：%s" % (r, "、".join(RESOLUTIONS)))
            return
        ip = rx.ip if rx.ip and rx.ip != "auto" else ip_var.get().strip()
        # 只发不等回执：8080 端口这时被接收线程占着，回执由它统一收
        send_control(ip, {"_ask_status": 1, "resolution": r}, want_reply=False)
        set_status("已发送 分辨率=%s，等下一帧确认（看下面「画面 WxH」有没有变）" % r)

    def apply_fps():
        try:
            fps = float(fps_var.get())
        except Exception:
            set_status("帧率要填数字")
            return
        if not (0.1 <= fps <= 30):
            set_status("帧率范围 0.1 ~ 30")
            return
        ip = rx.ip if rx.ip and rx.ip != "auto" else ip_var.get().strip()
        send_control(ip, {"_ask_status": 1, "sleep_time": round(1.0 / fps, 4)},
                     want_reply=False)
        set_status("已发送 帧率=%.1f（板子按 sleep_time=%.3fs 采集）" % (fps, 1.0 / fps))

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
        age = time.time() - rx.latest_ts if rx.latest_ts else 999
        # 自动发现的 IP 变了就回填到输入框，用户不用自己查
        if rx.ip and rx.ip != "auto" and rx.ip != ip_var.get().strip():
            ip_var.set(rx.ip)
        el = max(time.time() - state["t0"], 0.001) if state["on"] else 1
        fps = rx.frames / el if state["on"] else 0
        head = "画面正常" if age < 2 else ("%.0f秒无画面" % age if age < 6 else "无画面")
        w, h = rx.last_size
        line1 = "%s · 画面%dx%d · 收%d帧 %dKB 坏%d · %.1f帧/秒" % (
            head, w, h, rx.frames, rx.bytes // 1024, rx.bad, fps)
        st = rx.status
        if st and time.time() - st.get("_at", 0) < 8:
            line2 = "板子 %s · SD%s · %sdBm" % (
                rx.ip, "好" if st.get("sd") else "异常", st.get("rssi", "?"))
        else:
            line2 = "自动找板子…（%s）" % rx.reason
        status.config(text=line1 + "\n" + line2)
        window.title("ESP32-CAM 眼睛 | %s | %d帧 %dKB" % (
            rx.ip or "?", rx.frames, rx.bytes // 1024))
        window.after(80, pump)

    def cycle_rotate():
        rx.rotate_deg = (rx.rotate_deg + 90) % 360
        rot_label.config(text="旋转：%d°" % rx.rotate_deg)
        save_cfg(rotate=rx.rotate_deg)      # 记住，下次打开不用再转
        set_status("画面旋转 %d°（下一帧生效，存的图也是转正的）" % rx.rotate_deg)

    tk.Button(bottom, text="打开存图目录", font=font,
              command=lambda: os.startfile(SHOTS) if sys.platform == "win32" else None
              ).pack(side=tk.RIGHT, padx=4)
    tk.Button(bottom, text="旋转90°", font=font, command=cycle_rotate).pack(side=tk.RIGHT, padx=4)
    rot_label = tk.Label(bottom, text="旋转：%d°" % rx.rotate_deg, font=font)
    rot_label.pack(side=tk.RIGHT, padx=4)

    pump()
    toggle()          # 打开就自动连
    window.mainloop()
    rx.stop()
    return 0


def load_cfg():
    try:
        with open(CONFIG_PATH, encoding="utf-8") as f:
            return json.load(f)
    except Exception:
        return {}


def save_cfg(**kw):
    cfg = load_cfg()
    cfg.update(kw)
    try:
        with open(CONFIG_PATH, "w", encoding="utf-8") as f:
            json.dump(cfg, f, ensure_ascii=False, indent=2)
    except Exception:
        pass


def main():
    global HISTORY_KEEP, HISTORY_MAX_MB
    ap = argparse.ArgumentParser(description="ESP32-CAM 实时看图（纯接收端，不改板子程序）")
    ap.add_argument("--ip", default=DEFAULT_IP)
    ap.add_argument("--port", type=int, default=VIDEO_PORT)
    ap.add_argument("--grab", action="store_true", help="只抓一张就退出")
    ap.add_argument("--rotate", type=int, default=None, choices=[0, 90, 180, 270],
                    help="画面旋转角度。不填就沿用上次保存的角度（默认 0）")
    ap.add_argument("--timeout", type=float, default=12.0)
    ap.add_argument("--scan", action="store_true", help="扫描局域网找板子")
    ap.add_argument("--keep", type=int, default=HISTORY_KEEP, metavar="N",
                    help="历史图最多保留多少张（默认 %d，0=不限）" % HISTORY_KEEP)
    ap.add_argument("--keep-mb", type=int, default=HISTORY_MAX_MB, metavar="MB",
                    help="历史图总大小上限 MB（默认 %d，0=不限）" % HISTORY_MAX_MB)
    ap.add_argument("--prune", action="store_true", help="只清理历史图然后退出")
    # ---- 给脚本 / AI 用的控制接口 ----
    ap.add_argument("--status", action="store_true", help="只查板子状态，打印一行 JSON")
    ap.add_argument("--set-res", default=None, metavar="320×240",
                    help="设置分辨率（会改变板子的摄像头设置，影响所有客户端）")
    ap.add_argument("--set-fps", type=float, default=None, metavar="3",
                    help="设置采集帧率 0.1~30")
    ap.add_argument("--set-light", type=int, default=None, metavar="0-255",
                    help="补光灯亮度")
    a = ap.parse_args()
    ensure_dirs()
    HISTORY_KEEP = max(0, a.keep)
    HISTORY_MAX_MB = max(0, a.keep_mb)

    # 启动先清一次：上次没跑完就退出的话，脏数据还留在磁盘上
    prune_history(verbose=False)
    if a.prune:
        n = len([x for x in os.listdir(HISTORY) if x.lower().endswith(".jpg")])
        print("历史图剩余 %d 张（上限 %d 张 / %d MB）" % (n, HISTORY_KEEP, HISTORY_MAX_MB))
        return 0

    # 旋转角是「安装位置」决定的，不是常数：第一次用对了就存下来，以后不用再传
    cfg = load_cfg()
    if a.rotate is None:
        try:
            rotate = int(cfg.get("rotate", 0)) % 360
        except Exception:
            rotate = 0
    else:
        rotate = a.rotate
        save_cfg(rotate=rotate)

    # --ip auto：广播找板子，不用记 IP（板子重启后 DHCP 会给新 IP）
    if a.ip.strip().lower() == "auto":
        found = discover()
        if not found:
            return 1
        a.ip = found[0]
        print("使用板子:", a.ip)
    if a.scan:
        scan(a.port)
        return 0

    # ---- 控制指令：改分辨率 / 帧率 / 补光，或只查状态 ----
    ctrl = {}
    if a.set_res:
        if a.set_res not in RESOLUTIONS:
            print("分辨率必须是：%s" % "、".join(RESOLUTIONS))
            return 2
        ctrl["resolution"] = a.set_res
    if a.set_fps is not None:
        if not (0.1 <= a.set_fps <= 30):
            print("帧率范围 0.1 ~ 30")
            return 2
        ctrl["sleep_time"] = round(1.0 / a.set_fps, 4)
    if a.set_light is not None:
        ctrl["light"] = max(0, min(255, a.set_light))
    if a.status or ctrl:
        payload = {"_ask_status": 1}
        payload.update(ctrl)
        j, real_ip = send_control(a.ip, payload)
        if not j:
            print("没收到板子回执（发给 %s）。确认板子跑着 main.py、同一 WiFi。" % a.ip)
            return 1
        if ctrl:
            j["_applied"] = ctrl
        j["_ip"] = real_ip
        print(json.dumps(j, ensure_ascii=False, sort_keys=True))
        return 0

    if a.grab:
        return cli_grab(a.ip, a.port, a.timeout, rotate)
    return gui(a.ip, a.port, rotate)


if __name__ == "__main__":
    sys.exit(main())
