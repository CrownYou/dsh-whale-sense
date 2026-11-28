"""「听见」—— 把手机麦克风传过来的声音实时转成文字（Whisper）

手机端不用改：它本来就在往电脑的 UDP 8082 推 16 kHz / 单声道 / 16 位的 PCM。
这个脚本做三件事：

  1. 和 eye_and_ear.py 一样，先查询手机、把声音接下来的；
  2. 用能量 VAD 把「有人在说话」的片段切出来（2 秒以内不动，说完停顿 0.6 秒就切）；
  3. 每段丢给 faster-whisper 转文字，打印并追加到 eyes/shots/heard.log。

用法：
  python hear_whisper.py                       # 自动发现手机，开始听
  python hear_whisper.py --ip 10.232.56.9
  python hear_whisper.py --model small         # tiny / base / small / medium
  python hear_whisper.py --from-wav test.wav   # 转写一个 wav（自测，不用手机）

首次运行会下载模型（约 75MB~460MB），HuggingFace 被墙时可以：
  set HF_ENDPOINT=https://hf-mirror.com

依赖：pip install faster-whisper
"""

import argparse
import os
import re
import sys
import time
import wave
from collections import deque
from queue import Empty, Queue

import numpy as np

import eye_and_ear as ee
import eyes_view

HERE = ee.app_base_dir()
SHOTS = os.path.join(HERE, "shots")
LOG_PATH = os.path.join(SHOTS, "heard.log")
MODEL_DIR = os.path.join(HERE, "models")

SAMPLE_RATE = 16000
FRAME_MS = 20
FRAME_BYTES = SAMPLE_RATE * FRAME_MS // 1000 * 2      # 640
DEFAULT_MODEL = "small"


# ---------------------------------------------------------------- VAD

class EnergyVad:
    """最朴素的能量 VAD：够用、零依赖，切出来的片段交给 Whisper。

    - 噪声底自适应（安静时慢慢更新），阈值 = max(280, 噪声底 * 3)
    - 说话前留 0.25 秒 pre-roll，避免把第一个字切掉
    - 停顿 0.6 秒或说满 12 秒就切一段
    """

    def __init__(self, min_rms=280, start_ratio=3.0, preroll_ms=200,
                 silence_ms=320, max_ms=12000, min_ms=350):
        self.min_rms = min_rms
        self.start_ratio = start_ratio
        self.preroll_frames = max(1, preroll_ms // FRAME_MS)
        self.silence_frames_needed = max(1, silence_ms // FRAME_MS)
        self.max_bytes = max_ms * SAMPLE_RATE * 2 // 1000
        self.min_bytes = min_ms * SAMPLE_RATE * 2 // 1000

        self.noise = 200.0
        self.preroll = deque(maxlen=self.preroll_frames)
        self.buf = bytearray()
        self.silence = 0
        self.speaking = False

    def feed(self, pcm):
        import audioop

        out = []
        for offset in range(0, len(pcm) - FRAME_BYTES + 1, FRAME_BYTES):
            frame = pcm[offset:offset + FRAME_BYTES]
            rms = audioop.rms(frame, 2)

            if not self.speaking:
                # 只在「没人说话」时更新噪声底
                self.noise = 0.98 * self.noise + 0.02 * rms

            threshold = max(self.min_rms, self.noise * self.start_ratio)

            if rms > threshold:
                if not self.speaking:
                    self.speaking = True
                    self.buf = bytearray(b"".join(self.preroll))
                    self.preroll.clear()
                    self.silence = 0
                self.buf.extend(frame)
                self.silence = 0
            elif self.speaking:
                self.buf.extend(frame)
                self.silence += 1
                if self.silence >= self.silence_frames_needed:
                    seg = bytes(self.buf)
                    self.buf = bytearray()
                    self.speaking = False
                    self.silence = 0
                    if len(seg) >= self.min_bytes:
                        out.append(seg)
            else:
                self.preroll.append(frame)

            if self.speaking and len(self.buf) >= self.max_bytes:
                out.append(bytes(self.buf))
                self.buf = bytearray()

        return out

    def flush(self):
        """流结束/长时间没声音时，把还在攒的这段交出去。"""
        if self.speaking and len(self.buf) >= self.min_bytes:
            seg = bytes(self.buf)
            self.buf = bytearray()
            self.speaking = False
            return [seg]

        self.buf = bytearray()
        self.speaking = False
        return []


# ---------------------------------------------------------------- Whisper

def load_model(name, device="cpu", compute_type="int8"):
    try:
        from faster_whisper import WhisperModel
    except Exception:
        print("没装 faster-whisper。先运行：pip install faster-whisper")
        raise

    os.makedirs(MODEL_DIR, exist_ok=True)
    print("加载 Whisper 模型 %s（%s/%s）… 第一次会下载" % (name, device, compute_type))
    started = time.time()
    model = WhisperModel(name, device=device, compute_type=compute_type, download_root=MODEL_DIR)
    print("模型就绪，用时 %.1f 秒" % (time.time() - started))
    return model


#: Whisper 在噪声段上最爱蹦的几句“幻觉”，整句只有这些就丢掉
HALLUCINATIONS = (
    "请不吝点赞", "点赞", "订阅", "转发", "打赏",
    "字幕由", "字幕志愿者", "字幕by", "明镜与点点", "谢谢观看", "谢谢大家观看",
    "amara.org", "Subtitles by", "索兰娅", "字幕",
    # initial_prompt 的回声（静音/噪声段最容易蹦出来）
    "请用简体中文转写", "以下是普通话", "转成简体中文", "普通话的对话",
)

#: 同一小段连续重复（复读机）——只留一份
_REPEAT = re.compile(r"(.{3,40}?)\1{2,}")


def clean_text(text):
    text = (text or "").strip()
    if not text:
        return ""

    # 复读机：把「AAAA…」压成「A」
    for _ in range(3):
        match = _REPEAT.match(text)
        if not match:
            break
        text = match.group(1).strip()

    if len(text) < 2:
        return ""

    # 纯符号/纯数字的碎片不要
    if not re.search(r"[\u4e00-\u9fffA-Za-z]", text):
        return ""

    # 整句就是常见的空耳幻觉
    compact = text.replace("，", "").replace("。", "").replace(" ", "")
    for bad in HALLUCINATIONS:
        if bad in compact and len(compact) < len(bad) + 6:
            return ""

    text = to_simplified(text)
    return text[:200]


def to_simplified(text):
    """Whisper 有时会输出繁体，转一下更好读（没装 zhconv 就原样返回）。"""
    try:
        import zhconv

        return zhconv.convert(text, "zh-cn")
    except Exception:
        return text


def transcribe(model, pcm, language="zh"):
    """PCM(s16le) → 文字。返回 (text, 平均 logprob)。"""
    audio = np.frombuffer(pcm, dtype=np.int16).astype(np.float32) / 32768.0
    if audio.size == 0:
        return "", 0.0

    segments, info = model.transcribe(
        audio,
        language=language,
        beam_size=1,
        # 自己已经用能量 VAD 切过句了，这里不再跑一遍 Silero（省 0.1~0.3 秒）
        vad_filter=False,
        condition_on_previous_text=False,
        # 不需要时间戳，解码更快
        without_timestamps=True,
        # 让它输出简体，顺便给点上下文
        initial_prompt="以下是普通话的对话，请用简体中文转写。",
        repetition_penalty=1.15,
        no_repeat_ngram_size=3,
        compression_ratio_threshold=2.2,
        log_prob_threshold=-1.2,
        no_speech_threshold=0.6,
        temperature=0.0,
    )

    texts = []
    logprobs = []
    for seg in segments:
        piece = (seg.text or "").strip()
        if piece:
            texts.append(piece)
            logprobs.append(getattr(seg, "avg_logprob", 0.0) or 0.0)

    if getattr(info, "duration_after_vad", 0) and info.duration_after_vad < 0.25:
        # Silero VAD 认为这段里没有语音
        return "", 0.0

    text = clean_text("".join(texts))
    avg = float(np.mean(logprobs)) if logprobs else 0.0
    return text, avg


# ---------------------------------------------------------------- 工具

def wav_to_pcm16(path):
    """任意 wav → 16k / 单声道 / 16 位 PCM。"""
    import audioop

    with wave.open(path, "rb") as w:
        channels = w.getnchannels()
        width = w.getsampwidth()
        rate = w.getframerate()
        data = w.readframes(w.getnframes())

    if width != 2:
        data = audioop.lin2lin(data, width, 2)
    if channels == 2:
        data = audioop.tomono(data, 2, 0.5, 0.5)
    if rate != SAMPLE_RATE:
        data, _ = audioop.ratecv(data, 2, 1, rate, SAMPLE_RATE, None)
    if len(data) % 2:
        data = data[:-1]
    return data


def append_log(text, path=LOG_PATH):
    try:
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "a", encoding="utf-8") as f:
            f.write("%s %s\n" % (time.strftime("%Y-%m-%d %H:%M:%S"), text))
    except Exception:
        pass


# ---------------------------------------------------------------- 模式

def run_from_wav(args, model):
    pcm = wav_to_pcm16(args.from_wav)
    seconds = len(pcm) / float(SAMPLE_RATE * 2)
    print("文件 %.1f 秒，开始转写…" % seconds)
    started = time.time()
    text, logprob = transcribe(model, pcm, args.language)
    elapsed = time.time() - started
    print("转写耗时 %.1f 秒（%.2fx 实时）" % (elapsed, elapsed / max(seconds, 0.01)))
    print("平均 logprob %.2f" % logprob)
    print("结果：%s" % (text or "（空）"))
    return 0 if text else 1


def run_live(args, model):
    eyes_view.ensure_dirs()
    os.makedirs(SHOTS, exist_ok=True)

    vad = EnergyVad(silence_ms=getattr(args, "silence_ms", 320),
                    min_ms=getattr(args, "min_speech_ms", 350))
    queue = Queue()
    audio = ee.AudioReceiver(args.audio_port, on_pcm=lambda pcm: [queue.put(s) for s in vad.feed(pcm)])
    query = ee.PhoneQuery(args.ip, args.control_port, args.video_port, args.audio_port, args.password)
    query.on_chat = lambda m: print("[手机] %s" % m.get("text", ""))

    if not audio.start():
        print("音频端口打不开：", audio.reason)
        return 1

    query.start()
    print("正在听手机 %s（音频 UDP %d）… 说话就会出文字，Ctrl+C 停止" % (query.ip, args.audio_port))
    if not args.seconds:
        print("常驻模式：一直听下去（模型只加载这一次）。要退出按 Ctrl+C。")

    started = time.time()
    last_heard = 0.0
    segments_done = 0
    offline_exit = getattr(args, "offline_exit", 12) or 0

    try:
        while True:
            if args.seconds and time.time() - started > args.seconds:
                print("到时间了，退出")
                break

            # 手机关了服务（或者掉线）就自动收摊，不傻等
            if offline_exit:
                ref = query.last_at or started
                quiet = time.time() - ref
                if quiet > offline_exit:
                    if query.last_at:
                        print("\n手机已经 %d 秒没有回应（可能关闭了服务），自动退出。" % quiet)
                    else:
                        print("\n一直连不上手机（%d 秒），先退出了。" % quiet)
                    break

            try:
                pcm = queue.get(timeout=0.2)
            except Empty:
                if time.time() - last_heard > 10:
                    # 每 10 秒提一下还在听，避免看起来像卡死
                    last_heard = time.time()
                    print("… 在听（手机 %s，已收 %d 个音频包）" % (query.ip, audio.packets))
                continue

            import audioop

            level = audioop.rms(pcm, 2)
            if level < getattr(args, "min_rms", 220):
                continue

            t0 = time.time()
            text, logprob = transcribe(model, pcm, args.language)
            cost = time.time() - t0
            seconds = len(pcm) / float(SAMPLE_RATE * 2)
            if not text:
                continue
            if logprob < args.min_logprob:
                print("  （跳过，置信度低 %.2f：%r）" % (logprob, text))
                continue

            stamp = time.strftime("%H:%M:%S")
            print("[%s] 你（%.1f 秒）：%s  （转写 %.2fs）" % (stamp, seconds, text, cost))
            append_log(text, args.log)
            segments_done += 1
    except KeyboardInterrupt:
        print("\n停止")
    finally:
        audio.stop()
        query.stop()
        if offline_exit:
            print("本次共转写 %d 句，用时 %.0f 秒。" % (segments_done, time.time() - started))
    return 0


def main():
    try:
        sys.stdout.reconfigure(line_buffering=True)
    except Exception:
        pass

    ee.setup_console()
    ee.setup_paths_for_frozen()
    ee.ensure_shots_writable()

    ap = argparse.ArgumentParser(description="把手机麦克风的声音实时转成文字（Whisper）")
    ap.add_argument("--ip", default="auto", help="手机 IP，默认自动发现")
    ap.add_argument("--control-port", type=int, default=8080)
    ap.add_argument("--video-port", type=int, default=8081, help="查询里要带上，不然手机会推到这里来")
    ap.add_argument("--audio-port", type=int, default=8082)
    ap.add_argument("--password", default=None, help="手机设置的连接密码")
    ap.add_argument("--model", default=DEFAULT_MODEL, help="tiny / base / small / medium")
    ap.add_argument("--device", default="cpu", help="cpu 或 cuda")
    ap.add_argument("--compute-type", default="int8", help="int8 / float32")
    ap.add_argument("--language", default="zh")
    ap.add_argument("--log", default=os.path.join(ee.SHOTS, "heard.log"))
    ap.add_argument("--from-wav", default=None, help="不连手机，直接转写一个 wav")
    ap.add_argument("--seconds", type=float, default=0, help="跑多少秒后退出（0=一直听）")
    ap.add_argument("--resident", action="store_true",
                    help="常驻模式：一直听不退出（等价于 --seconds 0，给启动脚本用）")
    ap.add_argument("--offline-exit", type=int, default=12,
                    help="手机多少秒不回应就自动退出（默认 12 秒；0=一直等）")
    ap.add_argument("--silence-ms", type=int, default=320,
                    help="说完多久算一句（默认 320ms，越小反应越快、越容易断句）")
    ap.add_argument("--min-speech-ms", type=int, default=350,
                    help="最短语音（默认 350ms，再短的就当噪声丢掉）")
    ap.add_argument("--min-logprob", type=float, default=-1.0)
    args = ap.parse_args()

    if not args.from_wav:
        ee.apply_out_dir(None)

    model = load_model(args.model, args.device, args.compute_type)

    if args.from_wav:
        return run_from_wav(args, model)
    if getattr(args, "resident", False):
        args.seconds = 0

    return run_live(args, model)


if __name__ == "__main__":
    sys.exit(main())
