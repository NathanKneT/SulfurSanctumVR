"""Chain link: one oval link, 10.4 mm long along X, lying in the XZ plane.

The mod instances links along a curve, turning every other one 90 degrees
about X. Pitch (center to center when pulled taut) = inner length = 6.8 mm,
kept the same as the first version.
Oval (ellipse) centerline of 12 points, 1.8 mm wire with a diamond section.
"""
import math
import os
import sys

from mathutils import Vector

sys.dont_write_bytecode = True  # keep tools/blender free of __pycache__
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import propkit as pk  # noqa: E402

WIRE = 0.9         # half thickness of the wire
PITCH = 6.8        # inner length
HALF_LEN = PITCH / 2 + WIRE   # centerline half length (X)
HALF_W = 2.2       # centerline half width (Z)
PATH = 12


def make():
    center = [(HALF_LEN * math.cos(2 * math.pi * i / PATH), HALF_W * math.sin(2 * math.pi * i / PATH))
              for i in range(PATH)]
    loops = []
    for i in range(PATH):
        t = 2 * math.pi * i / PATH
        # outward normal of the ellipse at this point, in the XZ plane
        out = Vector((math.cos(t) / HALF_LEN, math.sin(t) / HALF_W)).normalized()
        x, z = center[i]
        o = out * WIRE
        loops.append([(x + o.x, 0.0, z + o.y), (x, -WIRE, z), (x - o.x, 0.0, z - o.y), (x, WIRE, z)])
    p = pk.Part('Link')
    ids = [p.add(l) for l in loops]
    for i in range(PATH):
        p.bridge(ids[i], ids[(i + 1) % PATH], 'gold')
    return [pk.build_object(p)]


def build():
    pk.reset_scene()
    pk.write_palette()
    objs = make()
    mm = pk.MM
    lo, hi = pk.world_bounds(objs)
    pk.finish('link', objs, budget=96, points={'Center': (0, 0, 0)},
              directions={'LongAxis': (1, 0, 0), 'PlaneNormal': (0, -1, 0)},
              sizes={'Length': hi.x - lo.x, 'Width': hi.z - lo.z,
                     'Wire': 2 * WIRE * mm, 'Pitch': PITCH * mm},
              notes='Link lies in the plane facing the viewer (Blender XZ / OBJ XY). '
                    'Pitch = inner length = spacing of interlocked links pulled taut.')
    pk.render_preview(objs, 'link.png', caption='link  -  10 mm', view=(-0.5, -1.0, 0.6))


if __name__ == '__main__':
    pk.run_standalone(build)
