"""dfy.exe —— 大肥鱼也要看 · 电脑端合并入口（view / talk）。

一个 onedir 程序，两种模式共用同一套依赖，启动约 0.7 秒、不解包：

    dfy.exe view   → 看画面 + 听声音（等价于原来的 EyeEar）
    dfy.exe talk   → 看 + 听 + 给手机发文字/语音（等价于原来的 EyeEarMouth）

打包：
    python -m PyInstaller --onedir --name dfy --paths eyes ^
        --hidden-import eye_and_ear --hidden-import eye_ear_and_mouth ^
        --hidden-import eyes_view tools\\dfy_app.py
"""

import os
import sys

USAGE = """dfy —— 大肥鱼也要看 · 电脑端合并入口

用法:
  dfy.exe view  [参数]    看画面 + 听声音
  dfy.exe talk  [参数]    看 + 听 + 给手机发文字/语音

常用示例:
  dfy.exe view --ip auto --no-gui --seconds 6
  dfy.exe talk --ip auto --send-text "该喝水了" --ttl 15
  dfy.exe talk --ip auto --send-text "看一眼屏幕" --no-speak --verify
  dfy.exe talk --ip auto --tts "你好，我是电脑"
  dfy.exe talk --ip auto --stop-mouth

完整参数:
  dfy.exe view --help
  dfy.exe talk --help

语音识别（把手机声音转成文字）是单独的程序:
  HearWhisper.exe --ip auto --model base --seconds 25
"""

MODES = ("view", "talk")


def _bootstrap_path():
    """源码运行时让 import eye_and_ear 能找到 eyes/ 目录（打包后不需要）。"""
    here = os.path.dirname(os.path.abspath(__file__))
    for candidate in (os.path.join(here, "eyes"), os.path.join(os.path.dirname(here), "eyes")):
        if os.path.isdir(candidate) and candidate not in sys.path:
            sys.path.insert(0, candidate)


def _default_out_dir():
    """默认产物目录放在 dfy\ 的上一层（也就是 1-PC端\shots），和 AGENT.md 的约定一致。"""
    if not getattr(sys, "frozen", False):
        return None
    exe_dir = os.path.dirname(os.path.abspath(sys.executable))
    return os.path.join(os.path.dirname(exe_dir), "shots")


def main():
    argv = sys.argv[1:]

    if not argv or argv[0] in ("-h", "--help", "help", "/?"):
        print(USAGE)
        return 0

    mode = argv[0]
    if mode not in MODES:
        print("未知模式：%s" % mode)
        print()
        print(USAGE)
        return 2

    _bootstrap_path()

    try:
        from eye_and_ear import setup_console
        setup_console()
    except Exception:
        pass

    rest = argv[1:]
    if mode == "talk" or mode == "view":
        if "--out-dir" not in rest:
            default_dir = _default_out_dir()
            if default_dir:
                rest = rest + ["--out-dir", default_dir]

    sys.argv = ["dfy-%s" % mode] + rest

    if mode == "view":
        from eye_and_ear import main as run_view
        return run_view()

    from eye_ear_and_mouth import main as run_talk
    return run_talk()


if __name__ == "__main__":
    sys.exit(main() or 0)
