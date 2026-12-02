"""Preview only (nothing exported): the rosary wheel assembled from the exported parts.

Five slots in an arc from 9 to 3 o'clock around the cross, digits on the tags
(placed at DigitAnchor), bead strands from the cross, and a short chain of
links at the alternating 90 degrees with the documented pitch.
"""
import math
import os
import sys

from mathutils import Euler, Matrix, Vector

sys.dont_write_bytecode = True  # keep tools/blender free of __pycache__
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import propkit as pk  # noqa: E402
import build_bead  # noqa: E402
import build_cross  # noqa: E402
import build_digits  # noqa: E402
import build_link  # noqa: E402
import build_slot  # noqa: E402

RADIUS = 110.0   # mm, illustrative (the mod opens it at about 15 cm)
MM = pk.MM


def place(src, loc_mm, rot=(0.0, 0.0, 0.0)):
    ob = src.copy()
    bpy_collection().objects.link(ob)
    ob.matrix_world = Matrix.Translation(Vector(loc_mm) * MM) @ Euler(rot).to_matrix().to_4x4()
    return ob


def bpy_collection():
    import bpy
    return bpy.context.scene.collection


def build():
    import bpy
    pk.reset_scene()
    pk.write_palette()
    slot = build_slot.make()
    digits = build_digits.make()
    bead = build_bead.make()[0]
    cross = build_cross.make()[0]
    link = build_link.make()[0]
    protos = slot + digits + [bead, cross, link]
    shown = []
    anchor = Vector((0.0, build_slot.TAG_INSET - build_slot.DIGIT_HALF_THICK, build_slot.TAG_CZ))
    for i, deg in enumerate((180, 135, 90, 45, 0)):
        a = math.radians(deg)
        c = Vector((RADIUS * math.cos(a), 0.0, RADIUS * math.sin(a)))
        for part in slot:
            shown.append(place(part, c))
        shown.append(place(digits[i], c + anchor))
        # bead strand from the cross to the slot
        d = Vector((math.cos(a), 0.0, math.sin(a)))
        r = 17.0
        while r < RADIUS - 36.0:
            shown.append(place(bead, d * r + Vector((0, 1.5, 0)), (0.0, -a, 0.0)))
            r += 9.5
    shown.append(place(cross, (0.0, -1.0, 0.0)))
    # a short chain under the wheel: links alternate 90 degrees about their long axis
    pitch = 2 * (build_link.HALF_LEN - build_link.WIRE)
    for k in range(9):
        shown.append(place(link, (-4 * pitch + k * pitch, 0.0, -38.0), ((math.pi / 2) * (k % 2), 0.0, 0.0)))
    for p in protos:
        bpy.data.objects.remove(p)
    pk.render_preview(shown, 'rosary.png', caption='rosary wheel (assembly preview)', view=(-0.3, -1.0, 0.25),
                      margin=1.02, lens=85.0)


if __name__ == '__main__':
    pk.run_standalone(build)
