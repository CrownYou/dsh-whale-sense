import os
from PIL import Image, ImageDraw, ImageFont

CAD = os.path.dirname(os.path.abspath(__file__))
FONT = r"C:\Windows\Fonts\msyh.ttc"
FONT_B = r"C:\Windows\Fonts\msyhbd.ttc"


def font(size, bold=False):
    return ImageFont.truetype(FONT_B if bold else FONT, size)


def clean_and_crop(path):
    im = Image.open(path).convert("RGB")
    w, h = im.size
    d = ImageDraw.Draw(im)
    d.rectangle([int(w * 0.72), 0, w, int(h * 0.24)], fill=(255, 255, 255))
    px = im.load()
    minx, miny, maxx, maxy = w, h, 0, 0
    for y in range(0, h, 2):
        for x in range(0, w, 2):
            r, g, b = px[x, y]
            if r < 246 or g < 246 or b < 246:
                if x < minx:
                    minx = x
                if x > maxx:
                    maxx = x
                if y < miny:
                    miny = y
                if y > maxy:
                    maxy = y
    m = 24
    box = (max(0, minx - m), max(0, miny - m), min(w, maxx + m), min(h, maxy + m))
    return im.crop(box)


def fit(im, maxw, maxh):
    w, h = im.size
    s = min(maxw / w, maxh / h)
    return im.resize((max(1, int(w * s)), max(1, int(h * s))), Image.LANCZOS)


def main():
    views = [
        ("raw_iso.png", "01_iso.png", "① 装配外观（屏幕侧 3/4）"),
        ("raw_internal.png", "02_internal.png", "② 内部布局（去掉上盖与云台）"),
        ("raw_side.png", "03_side.png", "③ 侧视"),
        ("raw_top.png", "04_top.png", "④ 俯视"),
        ("raw_front.png", "05_front.png", "⑤ 正视（屏幕侧）"),
    ]
    os.makedirs(os.path.join(CAD, "renders"), exist_ok=True)
    imgs = {}
    for src, dst, cap in views:
        im = clean_and_crop(os.path.join(CAD, src))
        im.save(os.path.join(CAD, "renders", dst))
        imgs[dst] = im

    W, H = 2400, 1720
    sheet = Image.new("RGB", (W, H), (255, 255, 255))
    d = ImageDraw.Draw(sheet)

    d.text((70, 40), "大肥鱼也要看 · 移动身体概念图 v0.2", font=font(54, True), fill=(20, 30, 45))
    d.text((70, 115), "ESP32 独立 WiFi 节点 · 履带底盘 + 双轴云台（水平 ±90°，俯仰 −35°~+45°）· 2S 18650 供电 · 3D 打印件",
           font=font(26), fill=(90, 100, 115))

    cells = [
        ("01_iso.png", "① 装配外观（屏幕侧 3/4）", 70, 190, 1170, 640),
        ("02_internal.png", "② 内部布局（去掉上盖与云台）", 1240, 190, 1100, 640),
        ("03_side.png", "③ 侧视", 70, 880, 900, 640),
        ("04_top.png", "④ 俯视", 1000, 880, 700, 640),
        ("05_front.png", "⑤ 正视（屏幕侧）", 1740, 880, 600, 640),
    ]
    for name, cap, x, y, w, h in cells:
        im = fit(imgs[name], w, h - 46)
        sheet.paste(im, (x + (w - im.width) // 2, y))
        d.text((x, y + h - 40), cap, font=font(28, True), fill=(30, 40, 55))

    dims = [
        "外形（俯仰舵机与履带外缘齐平）：约 176 × 164 × 225 mm（宽 × 长 × 高）",
        "履带：164 × 30 × 52 mm，轮距 146 mm；底盘托盘：152 × 112 × 46 mm；云台盘 Ø86 mm",
        "俯仰轴高 143 mm（手机重心高度），俯仰角 −35°~+45°，水平 ±90°；手机位 74 × 158 × 9 mm（竖放）",
        "电池：2×18650（2S 7.4V）置于最低层；水平舵机在底盘前部、轴朝上顶云台盘；俯仰舵机外缘与履带外缘同一平面",
    ]
    y = 1570
    for line in dims:
        d.text((70, y), line, font=font(27), fill=(60, 70, 85))
        y += 36

    out = os.path.join(CAD, "示意图.png")
    sheet.save(out, optimize=True)
    print("saved", out, sheet.size)


if __name__ == "__main__":
    main()
