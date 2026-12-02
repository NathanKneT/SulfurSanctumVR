"""Rosary slot: rounded-square gold medallion of the weapon wheel.

Parts: Frame (gold rim), Face (recessed dark teal, the mod draws the icon in
front of it), Tag (plaque on top where the slot digit sits).
Blender: front -Y, up +Z, origin at the center of the square.
The rim has a rounded "cushion" section (several small bevels), the plaque a
rounded border around a dark inset.
"""
import os
import sys

sys.dont_write_bytecode = True  # keep tools/blender free of __pycache__
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import propkit as pk  # noqa: E402

W = 55.0          # outer width (mm)
R = 13.0          # outer corner radius
SEG = 5           # segments per corner
Y_BACK = 2.9      # back face; the rim crest is at -3.1 (6 mm thick)
Y_FACE = -1.7     # recessed face
FACE_W = 40.0
FACE_R = R - (W - FACE_W) / 2   # 5.5
# rim section: (inset from the outer edge, y), from the back edge to the face edge
FRAME_PROFILE = [(0.9, Y_BACK), (0.0, 2.1), (0.0, -1.3), (0.6, -2.55), (1.8, -3.1), (4.3, -3.0),
                 (5.7, -2.35), ((W - FACE_W) / 2, Y_FACE)]

TAG_W, TAG_H, TAG_R = 22.0, 18.5, 4.5   # plaque over the top of the frame
TAG_CZ = 33.0
TAG_PROFILE = [(0.0, 1.0), (0.0, -3.2), (0.45, -3.75), (1.2, -3.95), (1.9, -3.75), (2.35, -3.35)]
TAG_INSET = TAG_PROFILE[-1][1]   # dark inset where the digit sits
DIGIT_HALF_THICK = 0.8


def frame_loop(inset):
    return pk.rounded_rect(W - 2 * inset, W - 2 * inset, R - inset, SEG)


def tag_loop(inset):
    base = pk.rounded_rect(TAG_W, TAG_H, TAG_R, seg=2)
    return [(x, z + TAG_CZ) for (x, z) in pk.offset_polygon(base, inset)]


def make():
    frame = pk.Part('Frame')
    frame.stack([pk.xz(frame_loop(i), y) for (i, y) in FRAME_PROFILE], ['gold'] * (len(FRAME_PROFILE) - 1),
                cap_first='gold', cap_last='HIDDEN')

    face = pk.Part('Face')
    face.face(face.add(pk.xz(frame_loop(FRAME_PROFILE[-1][0]), Y_FACE)), '=teal_screen')

    tag = pk.Part('Tag')
    tag.stack([pk.xz(tag_loop(i), y) for (i, y) in TAG_PROFILE], ['gold'] * (len(TAG_PROFILE) - 1),
              cap_first='gold', cap_last='=teal_screen')

    return [pk.build_object(frame), pk.build_object(face, recalc=False, facing=(0, -1, 0)),
            pk.build_object(tag)]


def build():
    pk.reset_scene()
    pk.write_palette()
    objs = make()
    mm = pk.MM
    pk.finish('slot', objs, budget=600, points={
        'Center': (0, 0, 0),
        'FaceCenter': (0, Y_FACE * mm, 0),
        'IconCenter': (0, (Y_FACE - 0.3) * mm, 0),
        'DigitAnchor': (0, (TAG_INSET - DIGIT_HALF_THICK) * mm, TAG_CZ * mm),
        'TagTop': (0, 0, (TAG_CZ + TAG_H / 2) * mm),
    }, directions={
        'Front': (0, -1, 0),
        'Up': (0, 0, 1),
    }, sizes={
        'IconSize': 0.034,
        'FaceSize': FACE_W * mm,
        'Width': W * mm,
        'Thickness': (Y_BACK - min(y for _, y in FRAME_PROFILE)) * mm,
    }, notes='Origin at the center of the square body (the tag sticks out above). '
             'IconCenter is 0.3 mm in front of the Face. A digit from digits.obj placed with its '
             'origin at DigitAnchor sits on the tag inset.')
    pk.render_preview(objs, 'slot.png', caption='slot  -  55 mm')


if __name__ == '__main__':
    pk.run_standalone(build)
