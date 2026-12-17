# 大肥鱼也要看 · 移动身体外形概念图（FreeCAD 26.3）
# 运行：freecad.exe this_file.py   （会生成 FCStd 和 4 张 PNG）
import os
import traceback

import FreeCAD as App
import Part
from FreeCAD import Vector
from PySide import QtCore

OUT = os.path.dirname(os.path.abspath(__file__))
LOG = os.path.join(OUT, "build_log.txt")
print_log = []


def log(msg):
    print_log.append(str(msg))
    try:
        with open(LOG, "w", encoding="utf-8") as f:
            f.write("\n".join(print_log))
    except Exception:
        pass


def box(x0, x1, y0, y1, z0, z1):
    return Part.makeBox(x1 - x0, y1 - y0, z1 - z0, Vector(x0, y0, z0))


def cyl_x(x0, x1, y, z, r):
    return Part.makeCylinder(r, x1 - x0, Vector(x0, y, z), Vector(1, 0, 0))


def cyl_y(y0, y1, x, z, r):
    return Part.makeCylinder(r, y1 - y0, Vector(x, y0, z), Vector(0, 1, 0))


def cyl_z(z0, z1, x, y, r):
    return Part.makeCylinder(r, z1 - z0, Vector(x, y, z0), Vector(0, 0, 1))


def fuse(shapes):
    s = shapes[0]
    for t in shapes[1:]:
        s = s.fuse(t)
    try:
        return s.removeSplitter()
    except Exception:
        return s


doc = None
obj = {}


def add(name, shape, rgb, visible=True):
    o = doc.addObject("Part::Feature", name)
    o.Shape = shape
    o.ViewObject.ShapeColor = rgb
    o.ViewObject.LineColor = (0.1, 0.1, 0.1)
    o.ViewObject.DisplayMode = "Shaded"
    o.ViewObject.Visibility = visible
    obj[name] = o
    return o


def build():
    global doc
    doc = App.newDocument("BodyConcept")

    CH = (0.20, 0.22, 0.27)
    CH2 = (0.24, 0.27, 0.32)
    TRACK = (0.055, 0.055, 0.065)
    WHEEL = (0.20, 0.21, 0.23)
    SILVER = (0.66, 0.70, 0.75)
    BAT = (0.10, 0.48, 0.26)
    PCB = (0.06, 0.14, 0.30)
    SERVO = (0.10, 0.22, 0.58)
    CRADLE = (0.23, 0.25, 0.30)
    PHONE = (0.06, 0.08, 0.12)
    SCREEN = (0.10, 0.16, 0.28)
    LENS = (0.01, 0.01, 0.02)
    RED = (0.75, 0.15, 0.12)

    # ---------------- 底盘（托盘 + 上盖） ----------------
    tray = box(-49, 49, -74, 74, 16, 60).cut(box(-46, 46, -71, 71, 20, 61))
    add("Tray", tray, CH)

    cover = box(-49, 49, -74, 74, 60, 62).cut(cyl_z(58, 66, 0, 32, 3.5))
    add("Cover", cover, CH2)

    # ---------------- 履带 ----------------
    for side, cx in (("L", -64), ("R", 64)):
        outer = fuse([
            cyl_x(cx - 15, cx + 15, -56, 26, 26),
            cyl_x(cx - 15, cx + 15, 56, 26, 26),
            box(cx - 15, cx + 15, -56, 56, 0, 52),
        ])
        inner = fuse([
            cyl_x(cx - 20, cx + 20, -56, 26, 21),
            cyl_x(cx - 20, cx + 20, 56, 26, 21),
            box(cx - 20, cx + 20, -56, 56, 5, 47),
        ])
        belt = outer.cut(inner)
        bars = []
        y = -56
        while y <= 56:
            bars.append(box(cx - 16, cx + 16, y - 2.5, y + 2.5, 52, 54))
            bars.append(box(cx - 16, cx + 16, y - 2.5, y + 2.5, -2, 0))
            y += 14
        belt = fuse([belt] + bars)
        add("Track_%s" % side, belt, TRACK)

        wheels = [
            cyl_x(cx - 11, cx + 11, -56, 26, 20),
            cyl_x(cx - 11, cx + 11, 56, 26, 20),
            cyl_x(cx - 9, cx + 9, -20, 14, 9),
            cyl_x(cx - 9, cx + 9, 20, 14, 9),
        ]
        add("Wheels_%s" % side, fuse(wheels), WHEEL)
        hubs = [
            cyl_x(cx - 13, cx + 13, -56, 26, 5),
            cyl_x(cx - 13, cx + 13, 56, 26, 5),
        ]
        add("Hubs_%s" % side, fuse(hubs), SILVER)

    # ---------------- 电池仓（2S 18650） ----------------
    bat1 = fuse([
        cyl_y(-52, 12, -10.2, 30, 9),
        cyl_y(-52, 12, 10.2, 30, 9),
    ])
    add("Battery_2S", bat1, BAT)
    holder = fuse([
        box(-24, 24, -58, 18, 19, 21),
        box(-24, 24, -58, -55, 21, 41),
        box(-24, 24, 15, 18, 21, 41),
        box(-24, -21, -58, 18, 21, 41),
        box(21, 24, -58, 18, 21, 41),
    ])
    add("BatteryHolder", holder, CH2)

    # ---------------- 电子 ----------------
    esp = box(-14, 14, -66, -14, 42, 43.6)
    shield = box(-9, 9, -60, -38, 43.6, 46.6)
    antenna = box(-5, 5, -66, -61, 43.6, 44.2)
    usb = box(-4, 4, -69, -66, 42.2, 45)
    add("ESP32", fuse([esp, usb]), PCB)
    add("ESP32_Shield", shield, SILVER)
    add("ESP32_Antenna", antenna, (0.02, 0.02, 0.02))
    standoffs = []
    for sx in (-11, 11):
        for sy in (-62, -18):
            standoffs.append(cyl_z(39, 42, sx, sy, 2))
    add("Standoffs", fuse(standoffs), SILVER)

    add("MotorDriver", box(26, 44, -30, -14, 21, 24), (0.05, 0.35, 0.20))
    add("Charger", box(26, 44, 4, 22, 21, 26), (0.10, 0.32, 0.12))
    add("BMS", box(26, 44, 26, 44, 21, 26), (0.15, 0.30, 0.45))

    # ---------------- 脖子：云台 + 俯仰 ----------------
    pan_servo = box(-10.25, 10.25, 32 - 20.35, 32 + 20.35, 18, 60.9)
    add("PanServo", pan_servo, SERVO)
    add("PanHorn", cyl_z(62, 64, 0, 32, 10), (0.85, 0.85, 0.85))
    add("Turntable", cyl_z(64, 68, 0, 32, 43), CH2)

    yoke = fuse([
        box(-43, 43, 6, 58, 68, 73),
        box(-46, -41, 16, 48, 73, 196),
        box(41, 46, 16, 48, 73, 196),
    ])
    add("Yoke", yoke, CH2)

    pitch_servo = box(-88, -45, 32 - 20.35, 32 + 20.35, 186 - 10.25, 186 + 10.25)
    add("PitchServo", pitch_servo, SERVO)
    add("PitchHorn", cyl_x(-41, -36, 32, 186, 9), (0.85, 0.85, 0.85))
    add("PivotPin", cyl_x(41, 46, 32, 186, 3), SILVER)

    cradle = fuse([
        box(-40, 40, 29, 33, 64, 224),
        box(-40, 40, 29, 46, 62, 66),
        box(-42, -38, 31, 44, 130, 160),
        box(38, 42, 31, 44, 130, 160),
    ])
    add("Cradle", cradle, CRADLE)

    # ---------------- 手机（三星，竖放，镜头朝 +Y） ----------------
    add("Phone", box(-36, 36, 33, 42, 64, 222), PHONE)
    add("Screen", box(-32, 32, 42, 42.4, 70, 215), SCREEN)
    add("LensRing", cyl_y(42.2, 43.4, 0, 190, 5.5), (0.30, 0.32, 0.36))
    add("Lens", cyl_y(42.4, 43.8, 0, 190, 3.0), LENS)
    add("CameraBump", box(-8, 8, 31, 33, 190, 206), PHONE)

    # ---------------- 传感器 / 接口 ----------------
    add("Cliff_L", box(-31, -23, 76, 84, 10, 20), (0.04, 0.04, 0.05))
    add("Cliff_R", box(23, 31, 76, 84, 10, 20), (0.04, 0.04, 0.05))
    add("ChargePort", box(-7, 7, -80, -74, 28, 35), SILVER)
    add("ChargePortSlot", box(-4, 4, -80.3, -79.5, 30.5, 32.5), (0.03, 0.03, 0.03))
    add("PowerSwitch", box(30, 40, -80, -74, 44, 52), RED)
    add("Buzzer", cyl_z(62, 65, -35, -57, 5), (0.05, 0.05, 0.05))

    View = App.GuiUp
    log("built objects: %d" % len(obj))


def render():
    try:
        import FreeCADGui as Gui

        doc.recompute()
        doc.saveAs(os.path.join(OUT, "body_concept.FCStd"))
        view = Gui.ActiveDocument.ActiveView
        view.setAnimationEnabled(False)

        hidden_internal = ["Cover", "PanHorn", "Turntable", "Yoke", "PitchServo", "PitchHorn",
                           "PivotPin", "Cradle", "Phone", "Screen", "LensRing", "Lens",
                           "CameraBump", "Buzzer"]

        # 1) 外观
        view.viewAxonometric()
        view.fitAll()
        view.saveImage(os.path.join(OUT, "v1_iso.png"), 1600, 1200, "White")

        # 2) 内部（隐藏上盖与脖子）
        for n in hidden_internal:
            obj[n].ViewObject.Visibility = False
        view.fitAll()
        view.saveImage(os.path.join(OUT, "v2_internal.png"), 1600, 1200, "White")
        for n in hidden_internal:
            obj[n].ViewObject.Visibility = True

        # 3) 侧视（从 +X 看）  4) 俯视
        view.viewRight()
        view.fitAll()
        view.saveImage(os.path.join(OUT, "v3_side.png"), 1600, 1200, "White")
        view.viewTop()
        view.fitAll()
        view.saveImage(os.path.join(OUT, "v4_top.png"), 1600, 1200, "White")
        view.viewFront()
        view.fitAll()
        view.saveImage(os.path.join(OUT, "v5_front.png"), 1600, 1200, "White")

        log("rendered")
    except Exception:
        log("render error:\n" + traceback.format_exc())
    open(os.path.join(OUT, "render_done.txt"), "w").write("done")


def start():
    try:
        build()
        render()
    except Exception:
        log("fatal:\n" + traceback.format_exc())
        open(os.path.join(OUT, "render_done.txt"), "w").write("error")


QtCore.QTimer.singleShot(1500, start)
