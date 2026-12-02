"""Slot digits 1..5: extruded low-poly gold numerals (one object each).

Each digit is centered on its own bounding box at the origin (they overlap in
the OBJ); place a digit's origin at the slot's DigitAnchor.
Blender: front -Y, up +Z.
"""
import math
import os
import sys

import bmesh
import bpy
from mathutils import Matrix, Vector

sys.dont_write_bytecode = True  # keep tools/blender free of __pycache__
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import propkit as pk  # noqa: E402

# Lining (non old-style) serif figures; Georgia's figures are old-style and
# hang below the baseline, so Cambria Bold is used for even 12 mm digits.
FONT = r'C:\Windows\Fonts\cambriab.ttf'
HEIGHT = 12.0          # mm, tallest digit
HALF_THICK = 0.8       # mm, extrusion each side (1.6 mm thick)
FATTEN = 0.22          # mm, outline offset so hairlines stay >= ~1.5 mm
BUDGET = 300
FINE_RES = 16                                   # curve resolution of the source outline
TOLERANCES = (0.012, 0.018, 0.025, 0.035, 0.05, 0.07, 0.1, 0.14, 0.2)   # mm, outline simplification


def _mesh_of_text(ch, font, size, res, offset, extrude):
    cu = bpy.data.curves.new('tmp_' + ch, 'FONT')
    cu.body = ch
    cu.font = font
    cu.size = size
    cu.resolution_u = res
    cu.offset = offset
    cu.extrude = extrude
    if extrude == 0.0:
        cu.fill_mode = 'FRONT'   # one flat layer: its boundary edges are the outlines
    cu.align_x = 'CENTER'
    ob = bpy.data.objects.new('tmp_' + ch, cu)
    bpy.context.scene.collection.objects.link(ob)
    dg = bpy.context.evaluated_depsgraph_get()
    me = bpy.data.meshes.new_from_object(ob.evaluated_get(dg))
    bpy.data.objects.remove(ob)
    bpy.data.curves.remove(cu)
    return me


def _height(me):
    ys = [v.co.y for v in me.vertices]
    return max(ys) - min(ys)


def _outlines(me):
    """Ordered boundary loops (2D points) of a flat filled text mesh."""
    bm = bmesh.new()
    bm.from_mesh(me)
    bmesh.ops.remove_doubles(bm, verts=bm.verts[:], dist=1e-7)
    nxt = {}
    for e in bm.edges:
        if e.is_boundary:
            a, b = e.verts
            nxt.setdefault(a, []).append(b)
            nxt.setdefault(b, []).append(a)
    loops, seen = [], set()
    for start in nxt:
        if start in seen:
            continue
        loop, prev, cur = [], None, start
        while cur not in seen:
            seen.add(cur)
            loop.append((cur.co.x, cur.co.y))
            cand = [v for v in nxt[cur] if v is not prev and v not in seen]
            if not cand:
                break
            prev, cur = cur, cand[0]
        if len(loop) >= 3:
            loops.append(loop)
    bm.free()
    return loops


def _dp(pts, tol):
    """Douglas-Peucker on an open polyline (keeps both ends)."""
    if len(pts) < 3:
        return pts
    a, b = Vector(pts[0]), Vector(pts[-1])
    ab = b - a
    best, idx = -1.0, 0
    for i in range(1, len(pts) - 1):
        p = Vector(pts[i])
        if ab.length < 1e-12:
            d = (p - a).length
        else:
            d = abs(ab.x * (p - a).y - ab.y * (p - a).x) / ab.length
        if d > best:
            best, idx = d, i
    if best <= tol:
        return [pts[0], pts[-1]]
    return _dp(pts[:idx + 1], tol)[:-1] + _dp(pts[idx:], tol)


def _simplify_loop(loop, tol):
    # split the closed loop at its two farthest-apart points
    p0 = Vector(loop[0])
    far = max(range(len(loop)), key=lambda i: (Vector(loop[i]) - p0).length)
    first = _dp(loop[:far + 1], tol)
    second = _dp(loop[far:] + [loop[0]], tol)
    return first[:-1] + second[:-1]


def _mesh_of_outlines(loops, extrude):
    cu = bpy.data.curves.new('tmp_outline', 'CURVE')
    cu.dimensions = '2D'
    cu.fill_mode = 'BOTH'
    cu.extrude = extrude
    for loop in loops:
        sp = cu.splines.new('POLY')
        sp.points.add(len(loop) - 1)
        for p, (x, y) in zip(sp.points, loop):
            p.co = (x, y, 0.0, 1.0)
        sp.use_cyclic_u = True
    ob = bpy.data.objects.new('tmp_outline', cu)
    bpy.context.scene.collection.objects.link(ob)
    dg = bpy.context.evaluated_depsgraph_get()
    me = bpy.data.meshes.new_from_object(ob.evaluated_get(dg))
    bpy.data.objects.remove(ob)
    bpy.data.curves.remove(cu)
    return me


def _to_part(me, name):
    bm = bmesh.new()
    bm.from_mesh(me)
    bmesh.ops.remove_doubles(bm, verts=bm.verts[:], dist=1e-7)
    # text plane XY (up +Y, front +Z) -> Blender XZ (up +Z, front -Y)
    bm.transform(Matrix.Rotation(math.radians(90), 4, 'X'))
    lo = Vector((min(v.co[k] for v in bm.verts) for k in range(3)))
    hi = Vector((max(v.co[k] for v in bm.verts) for k in range(3)))
    c = (lo + hi) / 2
    part = pk.Part(name)
    index = {}
    pts = []
    for i, v in enumerate(bm.verts):
        index[v] = i
        pts.append((v.co - c) / pk.MM)
    part.add(pts)
    for f in bm.faces:
        part.face([index[v] for v in f.verts], 'gold')
    bm.free()
    return part


def make(font_path=FONT):
    font = bpy.data.fonts.load(font_path, check_existing=True)
    probe = [_mesh_of_text(str(d), font, 1.0, 12, 0.0, 0.0) for d in range(1, 6)]
    size = (HEIGHT - 2 * FATTEN) * pk.MM / max(_height(m) for m in probe)
    for m in probe:
        bpy.data.meshes.remove(m)
    objs = []
    for d in range(1, 6):
        # a finely sampled outline, simplified (Douglas-Peucker) with the smallest
        # tolerance that fits the budget: points go where the curves bend
        flat = _mesh_of_text(str(d), font, size, FINE_RES, FATTEN * pk.MM, 0.0)
        loops = _outlines(flat)
        bpy.data.meshes.remove(flat)
        for tol in TOLERANCES:
            simple = [_simplify_loop(l, tol * pk.MM) for l in loops]
            me = _mesh_of_outlines(simple, HALF_THICK * pk.MM)
            ob = pk.build_object(_to_part(me, 'Digit%d' % d))
            bpy.data.meshes.remove(me)
            if pk.tri_count(ob) <= BUDGET or tol == TOLERANCES[-1]:
                break
            bpy.data.objects.remove(ob)
        print('DIGIT %d: %d outline points, tolerance %.3f mm, %d tris'
              % (d, sum(len(l) for l in simple), tol, pk.tri_count(ob)))
        objs.append(ob)
    return objs


def build():
    pk.reset_scene()
    pk.write_palette()
    objs = make()
    sizes = {}
    for ob in objs:
        lo, hi = pk.world_bounds([ob])
        sizes[ob.name + 'Size'] = [hi.x - lo.x, hi.z - lo.z]
    pk.finish('digits', objs, budget=BUDGET * 5, points={'Center': (0, 0, 0)},
              directions={'Front': (0, -1, 0), 'Up': (0, 0, 1)},
              sizes=sizes, notes='Font %s, about %.0f mm tall, %.1f mm thick, at most %d triangles each. Every '
                                 'digit is centered on its own bounds at the origin (they overlap in the file); '
                                 'sizes are [width, height].'
                                 % (os.path.basename(FONT), HEIGHT, 2 * HALF_THICK, BUDGET))
    # preview: spread them out (after export)
    for i, ob in enumerate(objs):
        ob.location.x = (i - 2) * 0.0115
    pk.render_preview(objs, 'digits.png', caption='digits 1-5  -  12 mm', view=(-0.3, -1.0, 0.25), margin=1.08)


if __name__ == '__main__':
    pk.run_standalone(build)
