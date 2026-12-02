"""Rosary bead: round gold-brown bead, 9 mm, hole along X.

Seven 8-sided rings along X, every other one turned half a step, so the
surface breaks into small triangular facets and the silhouette stays round
from every side. The hole has a slightly countersunk rim and runs through.
Origin at the center, hole along X.
"""
import math
import os
import sys

sys.dont_write_bytecode = True  # keep tools/blender free of __pycache__
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import propkit as pk  # noqa: E402

N = 8
R_MID = 4.5     # mm, diameter 9
X_END = 3.7     # length 7.4 mm along X
R_HOLE = 1.35
# (x, radius, turned half a step?) from one hole to the other
PROFILE = [(-X_END, R_HOLE, False), (-3.25, 3.0, True), (-2.0, 4.15, False), (0.0, R_MID, True),
           (2.0, 4.15, False), (3.25, 3.0, True), (X_END, R_HOLE, False)]


def ring(x, r, turned):
    ph = math.pi / N if turned else 0.0
    return [(x, r * math.cos(ph + 2 * math.pi * i / N), r * math.sin(ph + 2 * math.pi * i / N)) for i in range(N)]


def zigzag(part, a, b, tag):
    """Triangles between ring a (not turned) and ring b (turned half a step)."""
    for i in range(N):
        j = (i + 1) % N
        part.face([a[i], a[j], b[i]], tag)
        part.face([a[j], b[j], b[i]], tag)


def make():
    p = pk.Part('Bead')
    rings = [(p.add(ring(x, r, t)), t) for (x, r, t) in PROFILE]
    for (r0, t0), (r1, t1) in zip(rings, rings[1:]):
        if t0:
            zigzag(p, r1, r0, 'bead')
        else:
            zigzag(p, r0, r1, 'bead')
    p.bridge(rings[0][0], rings[-1][0], '=bead_shade')  # the hole
    return [pk.build_object(p)]


def build():
    pk.reset_scene()
    pk.write_palette()
    objs = make()
    mm = pk.MM
    pk.finish('bead', objs, budget=120, points={
        'Center': (0, 0, 0),
        'HoleLeft': (-X_END * mm, 0, 0),
        'HoleRight': (X_END * mm, 0, 0),
    }, directions={'HoleAxis': (1, 0, 0)}, sizes={
        'Diameter': 2 * R_MID * mm,
        'Length': 2 * X_END * mm,
        'HoleDiameter': 2 * R_HOLE * mm,
    }, notes='Hole along X through the origin.')
    pk.render_preview(objs, 'bead.png', caption='bead  -  9 mm', view=(-0.45, -1.0, 0.55))


if __name__ == '__main__':
    pk.run_standalone(build)
