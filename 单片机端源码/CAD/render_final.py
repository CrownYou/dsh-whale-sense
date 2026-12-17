import os
import traceback
import FreeCAD as App
from FreeCAD import Vector
from PySide import QtCore

OUT = os.path.dirname(os.path.abspath(__file__))
HIDDEN = ["Cover", "PanHorn", "Turntable", "Yoke", "PitchServo", "PitchHorn",
          "PivotPin", "Cradle", "Phone", "Screen", "LensRing", "Lens",
          "CameraBump", "Buzzer"]


def go():
    try:
        import FreeCADGui as Gui
        doc = App.openDocument(os.path.join(OUT, "body_concept.FCStd"))
        view = Gui.ActiveDocument.ActiveView
        view.setAnimationEnabled(False)

        view.viewAxonometric()
        q0 = view.getCameraOrientation()
        q = App.Rotation(Vector(0, 0, 1), 150).multiply(q0)
        view.setCameraOrientation(q)
        view.fitAll()
        view.saveImage(os.path.join(OUT, "raw_iso.png"), 1800, 1350, "White")

        for name in HIDDEN:
            doc.getObject(name).ViewObject.Visibility = False
        view.fitAll()
        view.saveImage(os.path.join(OUT, "raw_internal.png"), 1800, 1350, "White")
        for name in HIDDEN:
            doc.getObject(name).ViewObject.Visibility = True

        view.viewRight()
        view.fitAll()
        view.saveImage(os.path.join(OUT, "raw_side.png"), 1800, 1350, "White")

        view.viewTop()
        view.fitAll()
        view.saveImage(os.path.join(OUT, "raw_top.png"), 1800, 1350, "White")

        view.viewRear()
        view.fitAll()
        view.saveImage(os.path.join(OUT, "raw_front.png"), 1800, 1350, "White")

        open(os.path.join(OUT, "final_done.txt"), "w").write("ok")
    except Exception:
        open(os.path.join(OUT, "final_done.txt"), "w").write(traceback.format_exc())


QtCore.QTimer.singleShot(1500, go)
