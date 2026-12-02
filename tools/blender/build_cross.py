"""Small gold cross (wheel center "cancel", and charm of the bead bracelet).

Slim Latin cross whose arms flare a little at the tips, chamfered front edges,
and a round loop on top (hole along X, like a pendant bail).
Blender: front -Y, up +Z, origin at the center of the whole piece's bounds.
"""
import math
import os
import sys

from mathutils import Vector

sys.dont_write_bytecode = True  # keep tools/blender free of __pycache__
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import propkit as pk  # noqa: E402

A, AF, FL = 2.2, 2.75, 2.4     # half width of the bars, half width at the tips, flare length
B = 6.8                       # half span of the cross bar
Z_BOT, Z_TOP = -10.2, 9.6
ZC = 3.4                      # cross bar center line
Y_BACK, Y_FRONT = 1.5, -1.5   # 3 mm thick
CHAMFER = 0.55
LOOP_R, LOOP_WIRE = 2.4, 0.9  # loop: path radius, wire half thickness (hole 3 mm)
LOOP_PATH, LOOP_SIDES = 10, 6
LOOP_Z = Z_TOP + LOOP_R + LOOP_WIRE - 1.0
SHIFT = -(Z_BOT + LOOP_Z + LOOP_R + LOOP_WIRE) / 2


def outline():
    c0, c1 = ZC - A, ZC + A
    right = [(AF, Z_BOT), (A, Z_BOT + FL), (A, c0), (B - FL, c0), (B, ZC - AF), (B, ZC + AF), (B - FL, c1),
             (A, c1), (A, Z_TOP - FL), (AF, Z_TOP)]
    left = [(-x, z) for (x, z) in reversed(right)]
    return right + left


def sh(pts):
    return [(x, z + SHIFT) for (x, z) in pts]


def make():
    body = pk.Part('Cross')
    o = outline()
    assert pk.polygon_area(o) > 0
    body.stack([
        pk.xz(sh(o), Y_BACK),
        pk.xz(sh(o), Y_FRONT + CHAMFER),
        pk.xz(sh(pk.offset_polygon(o, CHAMFER)), Y_FRONT),
    ], ['gold', 'gold'], cap_first='gold', cap_last='gold')
    # round loop at right angles to the cross: a ring of wire in the YZ plane
    loop = pk.Part('Loop')
    cz = LOOP_Z + SHIFT
    ids = []
    for i in range(LOOP_PATH):
        t = math.pi / 2 + 2 * math.pi * i / LOOP_PATH   # a point at the very top
        c = Vector((0.0, LOOP_R * math.cos(t), cz + LOOP_R * math.sin(t)))
        radial = Vector((0.0, math.cos(t), math.sin(t)))
        side = Vector((1.0, 0.0, 0.0))
        ids.append(loop.add([c + (radial * math.cos(2 * math.pi * k / LOOP_SIDES)
                                  + side * math.sin(2 * math.pi * k / LOOP_SIDES)) * LOOP_WIRE
                             for k in range(LOOP_SIDES)]))
    for i in range(LOOP_PATH):
        loop.bridge(ids[i], ids[(i + 1) % LOOP_PATH], 'gold')
    body.merge(loop)
    return [pk.build_object(body)]


def build():
    pk.reset_scene()
    pk.write_palette()
    objs = make()
    mm = pk.MM
    lo, hi = pk.world_bounds(objs)
    pk.finish('cross', objs, budget=240, points={
        'Center': (0, 0, 0),
        'Crossing': (0, Y_FRONT * mm, (ZC + SHIFT) * mm),
        'Bail': (0, 0, (LOOP_Z + SHIFT) * mm),
    }, directions={'Front': (0, -1, 0), 'Up': (0, 0, 1)}, sizes={
        'Height': hi.z - lo.z,
        'Span': 2 * B * mm,
        'Thickness': (Y_BACK - Y_FRONT) * mm,
    }, notes='One object (cross + loop). Origin at the center of the bounds; Crossing is the '
             'front center of the bar crossing; Bail is the center of the loop hole; the hole runs '
             'along X (hang it from a cord along X).')
    pk.render_preview(objs, 'cross.png', caption='cross  -  %.0f mm' % ((hi.z - lo.z) / mm))


if __name__ == '__main__':
    pk.run_standalone(build)
