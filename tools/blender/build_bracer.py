"""Bracer: leather band around the left forearm with brass rims and a flat teal screen.

Parts: Band (leather), Rims (brass end rims, screen bezel, rivets), Screen
(flat dark teal facet; the mod puts its UI canvas there).
Blender: forearm axis along Y with the hand toward -Y, origin on the axis at
the middle of the band, screen on top facing +Z.

Section: a faceted shell of even thickness, round around the arm (inner
radius 36 mm) with a raised flat top for the 60 x 36 mm screen.
"""
import math
import os
import sys

from mathutils import Vector

sys.dont_write_bytecode = True  # keep tools/blender free of __pycache__
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import propkit as pk  # noqa: E402

R_IN = 36.0
LEATHER = 4.0                   # shell thickness
HALF_LEN = 35.0                 # 70 mm long
LEATHER_HALF = 28.0             # leather visible between the rims
TOP_Z, TOP_HW = R_IN + LEATHER, 33.5
R_OUT = R_IN + LEATHER
# outer section corners (x, z), right half, counter-clockwise from the bottom
CORNERS_R = [(R_OUT * math.cos(math.radians(a)), R_OUT * math.sin(math.radians(a))) for a in range(-90, 1, 15)] + [
    (39.4, 15.0), (37.0, 30.0), (TOP_HW, TOP_Z)]
EXTRA_ANGLES = (70.0, 90.0, 110.0)
SCREEN_HW, SCREEN_HL = 30.0, 18.0   # 60 x 36 mm (width across the forearm, height along it)
SCREEN_Z = TOP_Z + 1.6
BEZEL_HW, BEZEL_HL = 32.8, 21.0
BEZEL_TOP = TOP_Z + 2.6


def corners():
    left = [(-x, z) for (x, z) in reversed(CORNERS_R[1:])]
    return CORNERS_R + left[:-1] if left[-1] == CORNERS_R[0] else CORNERS_R + left


def section_angles():
    angs = {round(math.degrees(math.atan2(z, x)), 4) for (x, z) in corners()} | set(EXTRA_ANGLES)
    return [math.radians(a) for a in sorted(angs)]


ANGLES = section_angles()


def ray_hit(poly, ang):
    d = Vector((math.cos(ang), math.sin(ang)))
    best = None
    n = len(poly)
    for i in range(n):
        a, b = Vector(poly[i]), Vector(poly[(i + 1) % n])
        e = b - a
        den = d.x * e.y - d.y * e.x
        if abs(den) < 1e-12:
            continue
        t = (a.x * e.y - a.y * e.x) / den
        s = (a.x * d.y - a.y * d.x) / den
        if t > 0 and -1e-6 <= s <= 1 + 1e-6 and (best is None or t < best):
            best = t
    return (d.x * best, d.y * best)


def section(off, y):
    """The outer section grown by `off` mm (negative = inward), sampled at ANGLES, placed at y."""
    poly = corners()
    grown = pk.offset_polygon(poly, -off) if off else poly
    return [(x, y, z) for (x, z) in (ray_hit(grown, a) for a in ANGLES)]


def rect(hx, hy, z):
    return [(hx, -hy, z), (hx, hy, z), (-hx, hy, z), (-hx, -hy, z)]


def rivet(part, center, normal, r0=1.6, r1=0.9, h=1.0, sides=8):
    n = Vector(normal).normalized()
    t = n.orthogonal().normalized()
    b = n.cross(t)
    c = Vector(center)
    ring = [t * math.cos(2 * math.pi * i / sides) + b * math.sin(2 * math.pi * i / sides) for i in range(sides)]
    part.stack([[c - n * 0.3 + v * r0 for v in ring], [c + n * h + v * r1 for v in ring]], ['brass'],
               cap_first='HIDDEN', cap_last='brass')


def make():
    assert pk.polygon_area(corners()) > 0
    L = LEATHER_HALF
    band = pk.Part('Band')
    band.stack([section(-LEATHER, -L), section(-0.5, -L), section(0.0, -L + 4.0), section(0.0, L - 4.0),
                section(-0.5, L), section(-LEATHER, L), section(-LEATHER, -L)],
               ['HIDDEN', 'leather', 'leather', 'leather', 'HIDDEN', '=leather_deep'])

    rims = pk.Part('Rims')
    for s in (-1, 1):
        y0, y1 = s * HALF_LEN, s * (L - 1.0)
        # rounded rim section: small steps from the end face over the crest back to the leather
        prof = [(0.6, y0), (1.4, y0 - s * 0.45), (1.9, y0 - s * 1.4), (1.9, y1 + s * 1.4), (1.4, y1 + s * 0.45),
                (0.6, y1)]
        rims.stack([section(-LEATHER - 0.5, y0)] + [section(o, y) for (o, y) in prof]
                   + [section(-LEATHER - 0.5, y1), section(-LEATHER - 0.5, y0)],
                   ['brass'] * 7 + ['=brass_shade'])
        ring = section(1.9, 0.0)
        for k in range(len(ANGLES) - 1):
            mid = math.degrees((ANGLES[k] + ANGLES[k + 1]) / 2)
            if not (5 < mid < 15 or 165 < mid < 175):
                continue
            p0, p1 = Vector(ring[k]), Vector(ring[k + 1])
            c = (p0 + p1) / 2
            e = p1 - p0
            nrm = Vector((e.z, 0.0, -e.x)).normalized()
            if nrm.dot(Vector((c.x, 0.0, c.z))) < 0:
                nrm = -nrm
            c.y = s * (HALF_LEN + L - 1.0) / 2
            rivet(rims, c, nrm)
    # brass bezel around the screen, sunk 1 mm into the leather top
    rims.stack([rect(BEZEL_HW, BEZEL_HL, TOP_Z - 1.0), rect(BEZEL_HW, BEZEL_HL, BEZEL_TOP - 0.7),
                rect(BEZEL_HW - 0.7, BEZEL_HL - 0.7, BEZEL_TOP), rect(SCREEN_HW, SCREEN_HL, BEZEL_TOP),
                rect(SCREEN_HW, SCREEN_HL, SCREEN_Z - 0.4), rect(BEZEL_HW, BEZEL_HL, TOP_Z - 1.0)],
               ['brass', 'brass', 'brass', 'brass', 'HIDDEN'])
    cx, cy = (BEZEL_HW - 0.7 + SCREEN_HW) / 2, (BEZEL_HL - 0.7 + SCREEN_HL) / 2
    for sx in (-1, 1):
        for sy in (-1, 1):
            rivet(rims, (sx * cx, sy * cy, BEZEL_TOP), (0, 0, 1), r0=1.2, r1=0.7, h=0.8)

    screen = pk.Part('Screen')
    screen.face(screen.add(rect(SCREEN_HW, SCREEN_HL, SCREEN_Z)), '=teal_screen')
    return [pk.build_object(band), pk.build_object(rims), pk.build_object(screen, recalc=False, facing=(0, 0, 1))]


def sleeve_stand_in():
    """Preview only: the priest's yellow sleeve inside the bracer (not exported)."""
    p = pk.Part('SleevePreview')
    n = 16
    loops = [[(R_IN * 0.99 * math.cos(2 * math.pi * i / n), y, R_IN * 0.99 * math.sin(2 * math.pi * i / n))
              for i in range(n)] for y in (-40.0, 52.0)]
    p.stack(loops, ['=sleeve'], cap_first='=sleeve_shade', cap_last='=sleeve_shade')
    return pk.build_object(p)


def build():
    pk.reset_scene()
    pk.write_palette()
    objs = make()
    mm = pk.MM
    pk.finish('bracer', objs, budget=1500, points={
        'Center': (0, 0, 0),
        'ScreenCenter': (0, 0, SCREEN_Z * mm),
        'HandEnd': (0, -HALF_LEN * mm, 0),
        'ElbowEnd': (0, HALF_LEN * mm, 0),
    }, directions={
        'ScreenNormal': (0, 0, 1),
        'ScreenUp': (0, -1, 0),
        'ScreenRight': (-1, 0, 0),
        'ForearmToHand': (0, -1, 0),
    }, sizes={
        'ScreenSize': [2 * SCREEN_HW * mm, 2 * SCREEN_HL * mm],
        'InnerRadius': R_IN * mm,
        'Length': 2 * HALF_LEN * mm,
    }, notes='ScreenSize is [width across the forearm, height along the forearm]. Suggested text '
             'orientation: ScreenUp toward the hand, ScreenRight = ScreenUp x ScreenNormal (right-handed '
             'OBJ space). The shell keeps InnerRadius around the sides and bottom and rises under the screen.')
    pk.render_preview(objs + [sleeve_stand_in()], 'bracer.png', caption='bracer  -  70 mm',
                      view=(-0.8, -0.75, 0.95))


if __name__ == '__main__':
    pk.run_standalone(build)
