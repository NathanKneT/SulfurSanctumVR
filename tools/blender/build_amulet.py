"""Amulet: round gold medallion with a raised eye emblem, worn on the back of the left hand.

Parts: Body (disc with a rounded outer rim, a ring of small gold studs, an
inner lip, a bail ring on top and two side lug rings for the chain), Emblem
(raised eye, separate so the mod can tint it red at low health or make it glow
gold when charged).
Blender: front -Y, up +Z (bail), origin at the center of the disc.
"""
import math
import os
import sys

from mathutils import Vector

sys.dont_write_bytecode = True  # keep tools/blender free of __pycache__
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import propkit as pk  # noqa: E402

SEG = 32
R_OUT = 22.5          # 45 mm diameter
Y_BACK = 4.0          # 8 mm thick: back +4, rim crest -4
# body section (radius, y) from the back edge to the field
PROFILE = [(20.9, Y_BACK), (R_OUT, 2.8), (R_OUT, -1.8), (22.0, -3.3), (21.0, -4.0), (19.9, -4.0),
           (19.6, -3.3), (16.5, -3.3), (16.0, -3.8), (15.3, -3.8), (14.7, -2.6)]
Y_RIM = -4.0
Y_CHANNEL = -3.3
R_FIELD = PROFILE[-1][0]
Y_FIELD = PROFILE[-1][1]

# studs in the channel between the outer rim and the inner lip
STUDS, STUD_R, STUD_RING = 12, 1.55, 18.05

# eye emblem: outer and inner almond (half width, upper and lower half heights)
EYE_OUT = (12.4, 7.6, 6.8)
EYE_IN = (9.0, 4.3, 4.4)
EYE_ARC = 9
Y_EMB_BASE = Y_FIELD + 0.3    # sunk a little into the field
Y_LID = -4.0
Y_LID_TOP = -4.4
IRIS_R, Y_IRIS = 4.3, -4.9
PUPIL_R, Y_PUPIL = 1.9, -5.25

# bail and lugs: rings of round wire, holes facing the front
BAIL_R, BAIL_WIRE, BAIL_PATH = 3.4, 1.2, 12
LUG_R, LUG_WIRE, LUG_PATH = 2.8, 1.1, 10
RING_SIDES = 6
BAIL_Z = R_OUT + BAIL_R + BAIL_WIRE - 1.6
LUG_X = R_OUT + LUG_R + LUG_WIRE - 1.4


def disc(r, phase=math.pi / SEG):
    return pk.circle(r, SEG, phase)


def almond(a, b_up, b_low, seg=EYE_ARC):
    def arc(b):
        rad = (a * a + b * b) / (2 * b)
        cz = b - rad
        t0 = math.atan2(-cz, a)
        return [(rad * math.cos(t0 + (math.pi - 2 * t0) * i / seg), cz + rad * math.sin(t0 + (math.pi - 2 * t0) * i / seg))
                for i in range(seg + 1)]
    upper = arc(b_up)
    lower = [(x, -z) for (x, z) in reversed(arc(b_low)[1:-1])]
    return upper + lower


def wire_ring(part, cx, cz, r, wire, path, sides=RING_SIDES, tag='gold'):
    """A ring of round wire in the XZ plane (hole along Y)."""
    ids = []
    for i in range(path):
        t = 2 * math.pi * i / path
        radial = Vector((math.cos(t), 0.0, math.sin(t)))
        c = Vector((cx, 0.0, cz)) + radial * r
        ids.append(part.add([c + (radial * math.cos(2 * math.pi * k / sides)
                                  + Vector((0.0, 1.0, 0.0)) * math.sin(2 * math.pi * k / sides)) * wire
                             for k in range(sides)]))
    for i in range(path):
        part.bridge(ids[i], ids[(i + 1) % path], tag)


def stud(part, cx, cz, phase):
    """A small faceted dome sitting in the channel."""
    base = pk.xz(pk.circle(STUD_R, 6, phase, cx, cz), Y_CHANNEL + 0.3)
    top = pk.xz(pk.circle(STUD_R * 0.55, 6, phase, cx, cz), Y_CHANNEL - 1.05)
    part.stack([base, top], ['gold'], cap_first='HIDDEN', cap_last='gold')


def make():
    body = pk.Part('Body')
    body.stack([pk.xz(disc(r), y) for (r, y) in PROFILE], ['gold'] * (len(PROFILE) - 1),
               cap_first='gold', cap_last='=gold_mid')
    for k in range(STUDS):
        a = math.radians(15 + 360.0 * k / STUDS)   # none at the bail or the lugs
        s = pk.Part('Stud')
        stud(s, STUD_RING * math.cos(a), STUD_RING * math.sin(a), a)
        body.merge(s)
    for (cx, cz, r, w, n) in ((0.0, BAIL_Z, BAIL_R, BAIL_WIRE, BAIL_PATH),
                              (-LUG_X, 0.0, LUG_R, LUG_WIRE, LUG_PATH),
                              (LUG_X, 0.0, LUG_R, LUG_WIRE, LUG_PATH)):
        ringp = pk.Part('Ring')
        wire_ring(ringp, cx, cz, r, w, n)
        body.merge(ringp)

    emb = pk.Part('Emblem')
    o, i = almond(*EYE_OUT), almond(*EYE_IN)
    o2 = pk.offset_polygon(o, 0.5)
    emb.stack([pk.xz(o, Y_EMB_BASE), pk.xz(o, Y_LID), pk.xz(o2, Y_LID_TOP), pk.xz(i, Y_LID_TOP),
               pk.xz(i, Y_EMB_BASE), pk.xz(o, Y_EMB_BASE)],
              ['goldpale', 'goldpale', '=gold_pale', 'goldpale', 'HIDDEN'])
    iris = pk.Part('Iris')
    iris.stack([
        pk.xz(pk.circle(IRIS_R, 16, math.pi / 16), Y_EMB_BASE),
        pk.xz(pk.circle(IRIS_R, 16, math.pi / 16), Y_IRIS + 0.45),
        pk.xz(pk.circle(IRIS_R - 0.55, 16, math.pi / 16), Y_IRIS),
    ], ['goldpale', 'goldpale'], cap_first='HIDDEN', cap_last='=gold_pale')
    emb.merge(iris)
    pupil = pk.Part('Pupil')
    pupil.stack([
        pk.xz(pk.circle(PUPIL_R, 12, math.pi / 12), Y_IRIS + 0.2),
        pk.xz(pk.circle(PUPIL_R, 12, math.pi / 12), Y_PUPIL),
    ], ['=teal_deep'], cap_first='HIDDEN', cap_last='=teal_deep')
    emb.merge(pupil)
    return [pk.build_object(body), pk.build_object(emb)]


def build():
    pk.reset_scene()
    pk.write_palette()
    objs = make()
    mm = pk.MM
    pk.finish('amulet', objs, budget=1600, points={
        'Center': (0, 0, 0),
        'EmblemCenter': (0, Y_PUPIL * mm, 0),
        'RimFrontCenter': (0, Y_RIM * mm, 0),
        'Bail': (0, 0, BAIL_Z * mm),
        'ChainLeft': (-LUG_X * mm, 0, 0),
        'ChainRight': (LUG_X * mm, 0, 0),
    }, directions={'Front': (0, -1, 0), 'Up': (0, 0, 1)}, sizes={
        'Diameter': 2 * R_OUT * mm,
        'Thickness': (Y_BACK - Y_RIM) * mm,
        'RimInnerRadius': PROFILE[6][0] * mm,  # inner edge of the outer rim
        'RimOuterRadius': R_OUT * mm,
        'EmblemWidth': 2 * EYE_OUT[0] * mm,
    }, notes='Bail and ChainLeft/ChainRight are the centers of the ring holes (holes face the front). '
             'The charge ring can be drawn just outside the disc (RimOuterRadius) or over the outer rim '
             '(RimInnerRadius..RimOuterRadius in the plane of RimFrontCenter). Emblem includes a dark pupil.')
    pk.render_preview(objs, 'amulet.png', caption='amulet  -  45 mm')


if __name__ == '__main__':
    pk.run_standalone(build)
