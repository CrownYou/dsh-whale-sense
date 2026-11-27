"""把交付包里给人看的 Markdown 转成排版过的 PDF（A4）。

思路：Markdown → HTML（带一套打印用 CSS）→ Edge 无头模式打印成 PDF。
不需要 LaTeX / Word / pandoc。

用法：
    python tools/make_pdf.py
    python tools/make_pdf.py --only 1-PC端
"""

import argparse
import datetime
import html
import os
import re
import shutil
import subprocess
import tempfile

import markdown

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DELIVER = os.path.join(ROOT, "dist", "交付")

EDGE_CANDIDATES = [
    r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
]

# (markdown 路径, 输出 pdf 路径, 页眉标题, 页眉副标题)
DOCS = [
    (
        os.path.join(DELIVER, "先看这里.md"),
        os.path.join(DELIVER, "先看这里.pdf"),
        "交付包说明",
        "两个文件夹的关系、第一步做什么、体积与注意事项",
    ),
    (
        os.path.join(DELIVER, "1-PC端", "使用说明.md"),
        os.path.join(DELIVER, "1-PC端", "使用说明.pdf"),
        "大肥鱼也要看 · 电脑端（放进 AI 工作区）",
        "看画面 / 听声音 / 听懂 / 说话 —— 由 AI 调用，人类不用运行程序",
    ),
    (
        os.path.join(DELIVER, "2-手机端", "使用说明.md"),
        os.path.join(DELIVER, "2-手机端", "使用说明.pdf"),
        "大肥鱼也要看 · 手机端使用说明",
        "安装、权限、设置与常见问题",
    ),
]

CSS = """
@page {
  size: A4;
  margin: 16mm 15mm 15mm 15mm;
}

* { box-sizing: border-box; }

body {
  margin: 0;
  font-family: "Microsoft YaHei", "Segoe UI", "PingFang SC", sans-serif;
  font-size: 10.5pt;
  line-height: 1.7;
  color: #1F2937;
  -webkit-print-color-adjust: exact;
  print-color-adjust: exact;
}

.banner {
  background: linear-gradient(120deg, #0B2545 0%, #123B63 55%, #1B4F8A 100%);
  color: #F3F7FA;
  border-radius: 10px;
  padding: 16px 20px 14px;
  margin-bottom: 18px;
}

.banner .kicker {
  font-size: 8.5pt;
  letter-spacing: 0.14em;
  color: #9CC8FF;
  margin-bottom: 6px;
}

.banner h1 {
  margin: 0 0 6px;
  font-size: 21pt;
  font-weight: 700;
  line-height: 1.25;
}

.banner .sub {
  font-size: 9.5pt;
  color: #C9DDF5;
}

.banner .meta {
  margin-top: 10px;
  font-size: 8pt;
  color: #8FB6E0;
}

h2 {
  font-size: 14.5pt;
  color: #123B63;
  margin: 20px 0 8px;
  padding-bottom: 4px;
  border-bottom: 2px solid #DCE8F7;
  page-break-after: avoid;
}

h3 {
  font-size: 11.8pt;
  color: #1B3FA8;
  margin: 14px 0 6px;
  page-break-after: avoid;
}

p { margin: 6px 0; }

ul, ol { margin: 6px 0 6px 20px; padding: 0; }
li { margin: 2px 0; }

strong { color: #0F2044; }

table {
  border-collapse: collapse;
  width: 100%;
  margin: 8px 0 12px;
  font-size: 9.3pt;
  page-break-inside: avoid;
}

th, td {
  border: 1px solid #D8E2EE;
  padding: 5px 7px;
  vertical-align: top;
  text-align: left;
}

th { background: #EDF3FB; color: #123B63; font-weight: 700; }
tr:nth-child(even) td { background: #FAFCFE; }

pre {
  background: #F5F8FC;
  border: 1px solid #E1E9F3;
  border-left: 3px solid #2E7BFF;
  border-radius: 6px;
  padding: 8px 12px;
  font-size: 8.8pt;
  line-height: 1.55;
  white-space: pre-wrap;
  word-break: break-all;
  page-break-inside: avoid;
}

code {
  font-family: Consolas, "Cascadia Mono", monospace;
  background: #EEF3FA;
  border-radius: 3px;
  padding: 0 3px;
  font-size: 9pt;
}

pre code { background: transparent; padding: 0; font-size: inherit; }

blockquote {
  margin: 10px 0;
  padding: 8px 14px;
  background: #F2F8FF;
  border-left: 4px solid #2E7BFF;
  border-radius: 4px;
  color: #33475F;
  page-break-inside: avoid;
}

blockquote p { margin: 3px 0; }

hr {
  border: none;
  border-top: 1px solid #E3EAF3;
  margin: 16px 0;
}

a { color: #1B5FCC; text-decoration: none; }

h2, h3, table, pre, blockquote { orphans: 3; widows: 3; }
"""

HTML_TEMPLATE = """<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<title>{title}</title>
<style>{css}</style>
</head>
<body>
  <div class="banner">
    <div class="kicker">大肥鱼也要看 · 手机「眼睛 / 耳朵 / 嘴巴」</div>
    <h1>{title}</h1>
    <div class="sub">{subtitle}</div>
    <div class="meta">文档版本 v1.0 · 生成于 {date}</div>
  </div>
  {body}
</body>
</html>
"""


def find_edge():
    for path in EDGE_CANDIDATES:
        if os.path.exists(path):
            return path
    raise SystemExit("找不到 Microsoft Edge，无法打印 PDF")


def strip_first_h1(text):
    """把 Markdown 开头的一级标题去掉（页眉里已经有大标题了）。"""
    lines = text.splitlines()
    for index, line in enumerate(lines):
        if line.strip().startswith("# "):
            return "\n".join(lines[:index] + lines[index + 1:]).lstrip(), line[2:].strip()
        if line.strip():
            break
    return text, ""


def convert(md_path, pdf_path, title, subtitle, edge):
    with open(md_path, encoding="utf-8") as f:
        raw = f.read()

    body_md, md_title = strip_first_h1(raw)
    if md_title and not title:
        title = md_title

    body = markdown.markdown(
        body_md,
        extensions=["tables", "fenced_code", "sane_lists", "attr_list"],
        output_format="html5",
    )

    page = HTML_TEMPLATE.format(
        title=html.escape(title),
        subtitle=html.escape(subtitle),
        css=CSS,
        body=body,
        date=datetime.date.today().strftime("%Y-%m-%d"),
    )

    workdir = tempfile.mkdtemp(prefix="dfy_pdf_")
    html_path = os.path.join(workdir, "doc.html")
    with open(html_path, "w", encoding="utf-8") as f:
        f.write(page)

    os.makedirs(os.path.dirname(pdf_path), exist_ok=True)
    if os.path.exists(pdf_path):
        os.remove(pdf_path)

    url = "file:///" + html_path.replace("\\", "/")
    args = [
        edge,
        "--headless",
        "--disable-gpu",
        "--no-pdf-header-footer",
        "--print-to-pdf-no-header",
        "--print-to-pdf=" + pdf_path,
        "--virtual-time-budget=3000",
        url,
    ]

    result = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")
    shutil.rmtree(workdir, ignore_errors=True)

    if not os.path.exists(pdf_path):
        raise SystemExit("PDF 生成失败：%s\n%s" % (md_path, (result.stderr or "")[-800:]))

    return pdf_path


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--only", default=None, help="只转某个文件夹（1-PC端 / 2-手机端 / 先看这里）")
    args = ap.parse_args()

    edge = find_edge()
    made = []
    for md_path, pdf_path, title, subtitle in DOCS:
        if args.only and args.only not in md_path:
            continue
        if not os.path.exists(md_path):
            print("跳过（不存在）：", md_path)
            continue
        out = convert(md_path, pdf_path, title, subtitle, edge)
        size = os.path.getsize(out) / 1024
        print("OK  %-52s %6.1f KB" % (os.path.relpath(out, ROOT), size))
        made.append(out)

    print("完成，共 %d 份。" % len(made))


if __name__ == "__main__":
    main()
