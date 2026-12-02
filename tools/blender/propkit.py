"""Shared helpers for the SULFUR VR prop scripts (Blender 5.3, headless).

Everything is built procedurally in meters. Blender conventions:
front faces -Y, up is +Z. The OBJ exporter writes (x, y, z) -> (x, z, -y),
so in the OBJ files front faces +Z and up is +Y.

Run a model script with:
  blender --background --factory-startup --python tools/blender/build_slot.py
or rebuild everything with build_all.py.
"""
import json
import math
import os
import sys

import bmesh
import bpy
from mathutils import Vector

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)
import check_obj  # noqa: E402  (pure Python, shared with the command line)

REPO = os.path.abspath(os.path.join(HERE, '..', '..'))
MODELS_DIR = os.path.join(REPO, 'assets', 'models')
PREVIEW_DIR = os.path.join(REPO, 'docs', 'captures', 'modeles')
MM = 0.001

# ---------------------------------------------------------------- palette
# 8 x 8 grid of 8 px swatches. Row 0 is the TOP row of the PNG.
# Colors sampled from the game captures (gold #E5A13D, glove #594036,
# sleeve #F4ED89, ground teal #43616C, ammo-belt beads #AA734B / #835938,
# warmed up a little toward gold for the rosary beads).
PALETTE_ROWS = [
    [('gold_hi', '#FFC75A'), ('gold', '#E5A13D'), ('gold_mid', '#C98A33'),
     ('gold_shade', '#A06C27'), ('gold_deep', '#6F4A1C'), ('gold_pale', '#FFE7A3'),
     ('gold_glow', '#FFF6D8'), ('amber', '#F5AC3E')],
    [('brass_hi', '#D9A653'), ('brass', '#B5843D'), ('brass_shade', '#8A6230'),
     ('brass_deep', '#5E421F'), ('bead_hi', '#D09A58'), ('bead', '#B47D48'),
     ('bead_shade', '#8A5E35'), ('bead_deep', '#5C3E24')],
    [('leather_hi', '#755642'), ('leather', '#594036'), ('leather_shade', '#402C23'),
     ('leather_deep', '#2C1E18'), ('sleeve', '#F4ED89'), ('sleeve_shade', '#C9BE62'),
     ('glove', '#5E4236'), ('wood', '#3D2A22')],
    [('teal_hi', '#3F7470'), ('teal_mid', '#2C5654'), ('teal_screen', '#1F3D3E'),
     ('teal_deep', '#142A2B'), ('teal_blue', '#43616C'), ('teal_blue_dark', '#2F4850'),
     ('teal_bg', '#17302F'), ('teal_line', '#5E9A92')],
    [('iron_hi', '#5C5F62'), ('iron', '#424446'), ('iron_dark', '#2A2B2E'),
     ('black', '#121212'), ('red_hi', '#D9493C'), ('red', '#B0352C'),
     ('red_dark', '#6E211C'), ('white', '#FFFFFF')],
    # in-between tones: the game lights the props too, so baked steps stay small
    [('gold_soft', '#D4953A'), ('gold_lift', '#F1AF4A'), ('gold_pale_shade', '#EED08C'),
     ('brass_soft', '#A27739'), ('leather_soft', '#4D372E'), ('bead_soft', '#A06F42'),
     ('bead_lift', '#C38D50'), ('leather_lift', '#664A3C')],
]
SPARE = '#7F7F7F'
GRID = 8
CELL = 8

PALETTE = {}
for _r, _row in enumerate(PALETTE_ROWS):
    for _c, (_n, _h) in enumerate(_row):
        PALETTE[_n] = (_c, _r, _h)


def swatch_uv(name):
    c, r, _ = PALETTE[name]
    return ((c + 0.5) / GRID, 1.0 - (r + 0.5) / GRID)


def hex_rgb(h):
    h = h.lstrip('#')
    return tuple(int(h[i:i + 2], 16) / 255.0 for i in (0, 2, 4))


# Tone sets: a face tagged with a tone set gets one of these 5 swatches
# from its normal, darkest first (baked flat "lighting", like flat low-poly art).
# The steps are kept small because the game's own lighting is applied on top.
TONES = {
    'gold': ['gold_mid', 'gold_soft', 'gold', 'gold', 'gold_lift'],
    'goldpale': ['gold_pale_shade', 'gold_pale_shade', 'gold_pale', 'gold_pale', 'gold_pale'],
    'brass': ['brass_shade', 'brass_soft', 'brass', 'brass', 'brass_hi'],
    'leather': ['leather_shade', 'leather_soft', 'leather', 'leather', 'leather_lift'],
    'bead': ['bead_shade', 'bead_soft', 'bead', 'bead', 'bead_lift'],
    'iron': ['iron_dark', 'iron_dark', 'iron', 'iron', 'iron_hi'],
    'teal': ['teal_deep', 'teal_deep', 'teal_screen', 'teal_screen', 'teal_mid'],
}
# Key light used for the baked tones: from the upper left, slightly in front.
KEY = Vector((-0.30, -0.45, 0.84)).normalized()
TONE_STEPS = (-0.5, -0.05, 0.30, 0.72)


def tone_of(tone_set, normal):
    d = normal.dot(KEY)
    i = 0
    for t in TONE_STEPS:
        if d > t:
            i += 1
    return TONES[tone_set][i]


def write_palette():
    os.makedirs(MODELS_DIR, exist_ok=True)
    size = GRID * CELL
    px = [0.0] * (size * size * 4)
    for r in range(GRID):
        for c in range(GRID):
            h = PALETTE_ROWS[r][c][1] if r < len(PALETTE_ROWS) and c < len(PALETTE_ROWS[r]) else SPARE
            rgb = hex_rgb(h)
            for y in range(CELL):
                # Blender image rows start at the bottom.
                row = size - 1 - (r * CELL + y)
                for x in range(CELL):
                    i = (row * size + c * CELL + x) * 4
                    px[i:i + 4] = [rgb[0], rgb[1], rgb[2], 1.0]
    name = 'palette_out'
    if name in bpy.data.images:
        bpy.data.images.remove(bpy.data.images[name])
    img = bpy.data.images.new(name, size, size, alpha=False, float_buffer=False)
    img.colorspace_settings.name = 'sRGB'
    img.pixels.foreach_set(px)
    path = os.path.join(MODELS_DIR, 'palette.png')
    img.filepath_raw = path
    img.file_format = 'PNG'
    img.save()
    bpy.data.images.remove(img)
    meta = {
        'image': 'palette.png',
        'size': size,
        'grid': GRID,
        'cell_px': CELL,
        'cell': '[column, row], row 0 is the TOP row of the PNG',
        'uv': 'u = (column + 0.5) / 8, v = 1 - (row + 0.5) / 8 (OBJ/Unity v=0 at the bottom)',
        'spare_cells': SPARE,
        'swatches': {n: {'cell': [c, r], 'hex': h, 'uv': [round(swatch_uv(n)[0], 4), round(swatch_uv(n)[1], 4)]}
                     for n, (c, r, h) in PALETTE.items()},
    }
    with open(os.path.join(MODELS_DIR, 'palette.json'), 'w', encoding='utf-8', newline='\n') as f:
        json.dump(meta, f, indent=1)
        f.write('\n')
    return path


# ---------------------------------------------------------------- scene
def reset_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


# ---------------------------------------------------------------- 2D shapes
def rounded_rect(w, h, r, seg=3):
    """Rounded rectangle in the (x, z) plane, counter-clockwise seen from -Y."""
    r = min(r, w / 2 - 1e-6, h / 2 - 1e-6)
    cx, cz = w / 2 - r, h / 2 - r
    pts = []
    for k, (sx, sz, a0) in enumerate(((1, -1, -90), (1, 1, 0), (-1, 1, 90), (-1, -1, 180))):
        for i in range(seg + 1):
            a = math.radians(a0 + 90.0 * i / seg)
            pts.append((sx * cx + r * math.cos(a), sz * cz + r * math.sin(a)))
    return pts


def circle(r, n, phase=0.0, cx=0.0, cz=0.0):
    return [(cx + r * math.cos(phase + 2 * math.pi * i / n), cz + r * math.sin(phase + 2 * math.pi * i / n))
            for i in range(n)]


def offset_polygon(pts, d):
    """Miter offset of a closed CCW polygon; d > 0 moves inward."""
    n = len(pts)
    out = []
    for i in range(n):
        p0, p1, p2 = Vector(pts[i - 1]), Vector(pts[i]), Vector(pts[(i + 1) % n])
        e1 = (p1 - p0).normalized()
        e2 = (p2 - p1).normalized()
        n1 = Vector((-e1.y, e1.x))  # left normal = inward for CCW
        n2 = Vector((-e2.y, e2.x))
        m = (n1 + n2) / (1.0 + n1.dot(n2))
        q = p1 + m * d
        out.append((q.x, q.y))
    return out


def polygon_area(pts):
    a = 0.0
    for i in range(len(pts)):
        x0, y0 = pts[i - 1]
        x1, y1 = pts[i]
        a += x0 * y1 - x1 * y0
    return a / 2


def xz(pts, y):
    """Place 2D (x, z) points at depth y (Blender), returned in meters if given in mm."""
    return [(x, y, z) for (x, z) in pts]


def scaled(pts3, s=MM):
    return [(x * s, y * s, z * s) for (x, y, z) in pts3]


# ---------------------------------------------------------------- mesh building
class Part:
    """Collects polygons in millimeters with a color tag per face.

    Tags: a tone set name from TONES (swatch picked from the face normal),
    '=swatch' for a fixed swatch, or 'HIDDEN' for faces only used to close
    the solid (deleted after the normals are made consistent).
    """

    def __init__(self, name):
        self.name = name
        self.verts = []
        self.faces = []
        self.tags = []

    def add(self, pts):
        start = len(self.verts)
        self.verts.extend(Vector(p) for p in pts)
        return list(range(start, start + len(pts)))

    def face(self, idx, tag):
        self.faces.append(list(idx))
        self.tags.append(tag)

    def bridge(self, a, b, tag, closed=True):
        n = len(a)
        assert n == len(b), (self.name, n, len(b))
        for i in range(n if closed else n - 1):
            j = (i + 1) % n
            self.face([a[i], a[j], b[j], b[i]], tag)

    def stack(self, loops, tags, cap_first=None, cap_last=None, closed=True):
        """loops: list of 3D point loops (same length). tags: one per band."""
        ids = [self.add(l) for l in loops]
        for k in range(len(ids) - 1):
            self.bridge(ids[k], ids[k + 1], tags[k], closed)
        if cap_first:
            self.face(ids[0], cap_first)
        if cap_last:
            self.face(ids[-1], cap_last)
        return ids

    def ring(self, outer_a, outer_b, inner_b, inner_a, tags):
        """Closed ring solid from 4 loops: outer back/front, inner front/back."""
        return self.stack([outer_a, outer_b, inner_b, inner_a, outer_a], tags)

    def merge(self, other):
        off = len(self.verts)
        self.verts.extend(other.verts)
        for f, t in zip(other.faces, other.tags):
            self.faces.append([i + off for i in f])
            self.tags.append(t)


def build_object(part, recalc=True, facing=None, scale=MM, collection=None):
    """Turn a Part (mm) into a flat-shaded, triangulated, UV-mapped mesh object (m).

    recalc: make normals consistent and outward (closed solids).
    facing: for open pieces, flip every face so its normal points along this vector.
    """
    bm = bmesh.new()
    # weld coincident points (loops reused by ring(), shared seams)
    keys, remap, uniq = {}, [], []
    for v in part.verts:
        k = (round(v.x, 4), round(v.y, 4), round(v.z, 4))
        if k not in keys:
            keys[k] = len(uniq)
            uniq.append(v)
        remap.append(keys[k])
    bverts = [bm.verts.new(v * scale) for v in uniq]
    tag_names = []
    tag_layer = bm.faces.layers.int.new('tag')
    for f, t in zip(part.faces, part.tags):
        vs = []
        for i in f:
            v = bverts[remap[i]]
            if not vs or vs[-1] is not v:
                vs.append(v)
        if len(vs) > 1 and vs[0] is vs[-1]:
            vs.pop()
        if len(vs) < 3 or len(set(vs)) != len(vs):
            continue
        try:
            bf = bm.faces.new(vs)
        except ValueError:
            continue  # duplicate face
        if t not in tag_names:
            tag_names.append(t)
        bf[tag_layer] = tag_names.index(t)
    bm.normal_update()
    if recalc:
        bmesh.ops.recalc_face_normals(bm, faces=bm.faces[:])
    if facing is not None:
        fv = Vector(facing)
        for f in bm.faces:
            if f.normal.dot(fv) < 0:
                f.normal_flip()
    bm.normal_update()
    hidden = [f for f in bm.faces if tag_names[f[tag_layer]] == 'HIDDEN']
    if hidden:
        bmesh.ops.delete(bm, geom=hidden, context='FACES')
    # pick swatches per original polygon, then triangulate (layer is copied)
    sw_names = []
    sw_layer = bm.faces.layers.int.new('swatch')
    for f in bm.faces:
        t = tag_names[f[tag_layer]]
        if t.startswith('='):
            s = t[1:]
        else:
            s = tone_of(t, f.normal)
        if s not in sw_names:
            sw_names.append(s)
        f[sw_layer] = sw_names.index(s)
    bmesh.ops.triangulate(bm, faces=bm.faces[:], quad_method='BEAUTY', ngon_method='BEAUTY')
    uv = bm.loops.layers.uv.new('UVMap')
    for f in bm.faces:
        u = swatch_uv(sw_names[f[sw_layer]])
        f.smooth = False
        for l in f.loops:
            l[uv].uv = u
    me = bpy.data.meshes.new(part.name)
    bm.to_mesh(me)
    bm.free()
    for p in me.polygons:
        p.use_smooth = False
    ob = bpy.data.objects.new(part.name, me)
    (collection or bpy.context.scene.collection).objects.link(ob)
    return ob


def tri_count(ob):
    return sum(len(p.vertices) - 2 for p in ob.data.polygons)


def world_bounds(objs):
    lo = Vector((1e9, 1e9, 1e9))
    hi = Vector((-1e9, -1e9, -1e9))
    for ob in objs:
        for v in ob.data.vertices:
            w = ob.matrix_world @ v.co
            lo = Vector(map(min, lo, w))
            hi = Vector(map(max, hi, w))
    return lo, hi


# ---------------------------------------------------------------- export
def to_obj_space(v):
    """Blender (x, y, z) -> OBJ (x, z, -y) for forward=-Z, up=Y."""
    return [round(v[0], 6), round(v[2], 6), round(-v[1], 6) + 0.0]


def to_obj_dir(v):
    return [round(v[0], 6) + 0.0, round(v[2], 6) + 0.0, round(-v[1], 6) + 0.0]


def export_obj(objs, filename):
    os.makedirs(MODELS_DIR, exist_ok=True)
    path = os.path.join(MODELS_DIR, filename)
    bpy.ops.object.select_all(action='DESELECT')
    for ob in objs:
        ob.select_set(True)
    bpy.context.view_layer.objects.active = objs[0]
    bpy.ops.wm.obj_export(
        filepath=path,
        export_selected_objects=True,
        forward_axis='NEGATIVE_Z',
        up_axis='Y',
        export_triangulated_mesh=True,
        export_normals=True,
        export_uv=True,
        export_materials=False,
        apply_modifiers=True,
        export_object_groups=False,
    )
    bpy.ops.object.select_all(action='DESELECT')
    return path


def update_models_json(model, entry):
    path = os.path.join(MODELS_DIR, 'models.json')
    data = {}
    if os.path.exists(path):
        with open(path, encoding='utf-8') as f:
            data = json.load(f)
    data.setdefault('units', 'meters')
    data['coordinates'] = ('All points are in the EXPORTED OBJ space: +Y up, the shown side faces +Z, '
                           '+X unchanged (Blender (x, y, z) -> OBJ (x, z, -y)). A loader that mirrors X '
                           'for Unity must mirror these points and directions the same way.')
    data['palette'] = 'palette.png'
    data.setdefault('models', {})
    data['models'][model] = entry
    data['models'] = dict(sorted(data['models'].items()))
    with open(path, 'w', encoding='utf-8', newline='\n') as f:
        json.dump(data, f, indent=1)
        f.write('\n')


def finish(model, objs, points=None, directions=None, sizes=None, notes=None, budget=None):
    """Export, check the OBJ, write the models.json entry. Points are Blender meters."""
    filename = model + '.obj'
    path = export_obj(objs, filename)
    summary = check_obj.check(path)
    check_obj.print_summary(path, summary)
    lo, hi = world_bounds(objs)
    olo, ohi = to_obj_space(lo), to_obj_space(hi)
    exp_min = [min(a, b) for a, b in zip(olo, ohi)]
    exp_max = [max(a, b) for a, b in zip(olo, ohi)]
    for a, b in zip(exp_min + exp_max, summary['bounds_min'] + summary['bounds_max']):
        assert abs(a - b) < 1e-5, ('axis mapping mismatch', exp_min, exp_max, summary)
    total = sum(p['tris'] for p in summary['objects'].values())
    if budget is not None and total > budget:
        print('WARNING %s: %d triangles > budget %d' % (model, total, budget))
    entry = {
        'file': filename,
        'parts': {n: {'tris': p['tris'], 'verts': p['verts']} for n, p in summary['objects'].items()},
        'tris': total,
        'budget': budget,
        'bounds_min': summary['bounds_min'],
        'bounds_max': summary['bounds_max'],
        'size': [round(b - a, 5) for a, b in zip(summary['bounds_min'], summary['bounds_max'])],
        'points': {k: to_obj_space(v) for k, v in (points or {}).items()},
        'directions': {k: to_obj_dir(v) for k, v in (directions or {}).items()},
        'sizes': {k: ([round(x, 6) for x in v] if isinstance(v, (list, tuple)) else round(v, 6))
                  for k, v in (sizes or {}).items()},
    }
    if notes:
        entry['notes'] = notes
    update_models_json(model, entry)
    return summary


# ---------------------------------------------------------------- preview
def _palette_image():
    path = os.path.join(MODELS_DIR, 'palette.png')
    for img in bpy.data.images:
        if img.filepath == path:
            return img
    img = bpy.data.images.load(path)
    img.colorspace_settings.name = 'sRGB'
    return img


def preview_material():
    name = 'PaletteFlat'
    if name in bpy.data.materials:
        return bpy.data.materials[name]
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    nt = mat.node_tree
    for n in list(nt.nodes):
        nt.nodes.remove(n)
    out = nt.nodes.new('ShaderNodeOutputMaterial')
    bsdf = nt.nodes.new('ShaderNodeBsdfPrincipled')
    tex = nt.nodes.new('ShaderNodeTexImage')
    tex.image = _palette_image()
    tex.interpolation = 'Closest'
    bsdf.inputs['Roughness'].default_value = 0.55
    if 'Specular IOR Level' in bsdf.inputs:
        bsdf.inputs['Specular IOR Level'].default_value = 0.25
    nt.links.new(tex.outputs['Color'], bsdf.inputs['Base Color'])
    nt.links.new(bsdf.outputs['BSDF'], out.inputs['Surface'])
    return mat


def emission_material(name, hexcol, strength=1.0):
    if name in bpy.data.materials:
        return bpy.data.materials[name]
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    for n in list(nt.nodes):
        nt.nodes.remove(n)
    out = nt.nodes.new('ShaderNodeOutputMaterial')
    em = nt.nodes.new('ShaderNodeEmission')
    em.inputs['Color'].default_value = (*srgb_to_linear(hex_rgb(hexcol)), 1.0)
    em.inputs['Strength'].default_value = strength
    nt.links.new(em.outputs['Emission'], out.inputs['Surface'])
    return mat


def srgb_to_linear(c):
    return tuple(x / 12.92 if x <= 0.04045 else ((x + 0.055) / 1.055) ** 2.4 for x in c)


def setup_render(scene, res=1024):
    scene.render.engine = 'BLENDER_EEVEE'
    scene.render.resolution_x = res
    scene.render.resolution_y = res
    scene.render.resolution_percentage = 100
    scene.render.film_transparent = False
    scene.render.image_settings.file_format = 'PNG'
    scene.render.image_settings.color_mode = 'RGB'
    for attr in dir(scene.render):  # no date/time metadata: reruns give the same files
        if attr.startswith('use_stamp'):
            try:
                setattr(scene.render, attr, False)
            except (AttributeError, TypeError):
                pass
    scene.view_settings.view_transform = 'Standard'
    scene.view_settings.look = 'None'
    scene.eevee.taa_render_samples = 24
    # world: dark teal backdrop for camera rays, softer neutral ambient for lighting
    world = bpy.data.worlds.new('PreviewWorld')
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    for n in list(nt.nodes):
        nt.nodes.remove(n)
    out = nt.nodes.new('ShaderNodeOutputWorld')
    bg_cam = nt.nodes.new('ShaderNodeBackground')
    bg_cam.inputs['Color'].default_value = (*srgb_to_linear(hex_rgb('#17302F')), 1.0)
    bg_cam.inputs['Strength'].default_value = 1.0
    bg_amb = nt.nodes.new('ShaderNodeBackground')
    bg_amb.inputs['Color'].default_value = (*srgb_to_linear(hex_rgb('#8FA6A3')), 1.0)
    bg_amb.inputs['Strength'].default_value = 0.55
    lp = nt.nodes.new('ShaderNodeLightPath')
    mix = nt.nodes.new('ShaderNodeMixShader')
    nt.links.new(lp.outputs['Is Camera Ray'], mix.inputs['Fac'])
    nt.links.new(bg_amb.outputs['Background'], mix.inputs[1])
    nt.links.new(bg_cam.outputs['Background'], mix.inputs[2])
    nt.links.new(mix.outputs['Shader'], out.inputs['Surface'])


def add_sun(scene, name, direction, energy, color='#FFFFFF', angle=12.0):
    ld = bpy.data.lights.new(name, 'SUN')
    ld.energy = energy
    ld.color = srgb_to_linear(hex_rgb(color))
    ld.angle = math.radians(angle)
    ob = bpy.data.objects.new(name, ld)
    scene.collection.objects.link(ob)
    d = Vector(direction).normalized()  # direction the light travels
    ob.rotation_euler = d.to_track_quat('-Z', 'Y').to_euler()
    return ob


def render_preview(objs, out_name, view=(-0.55, -1.0, 0.45), caption=None, res=1024, margin=1.12,
                   lens=70.0, lights=None):
    scene = bpy.context.scene
    os.makedirs(PREVIEW_DIR, exist_ok=True)
    setup_render(scene, res)
    mat = preview_material()
    for ob in objs:
        ob.data.materials.clear()
        ob.data.materials.append(mat)
    bpy.context.view_layer.update()
    lo, hi = world_bounds(objs)
    center = (lo + hi) / 2
    radius = (hi - lo).length / 2
    cam_d = bpy.data.cameras.new('PreviewCam')
    cam_d.lens = lens
    cam_d.sensor_width = 36
    cam_d.clip_start = radius * 0.05
    cam_d.clip_end = radius * 100
    cam = bpy.data.objects.new('PreviewCam', cam_d)
    scene.collection.objects.link(cam)
    scene.camera = cam
    half_fov = math.atan(18.0 / lens)
    dist = radius / math.sin(half_fov) * margin
    vdir = Vector(view).normalized()
    cam.location = center + vdir * dist
    cam.rotation_euler = (-vdir).to_track_quat('-Z', 'Y').to_euler()
    for name, direction, energy, color in (lights or (
            ('Key', (0.45, 0.55, -0.75), 3.2, '#FFF1DC'),
            ('Fill', (-0.8, 0.3, -0.2), 0.9, '#BFD8FF'),
            ('Rim', (0.1, -0.9, -0.3), 1.4, '#FFE2B0'))):
        add_sun(scene, name, direction, energy, color)
    if caption:
        cu = bpy.data.curves.new('Caption', 'FONT')
        cu.body = caption
        cu.font = bpy.data.fonts.load(r'C:\Windows\Fonts\georgia.ttf', check_existing=True)
        zt = dist * 0.4
        half = zt * math.tan(half_fov)
        cu.size = half * 0.075
        cu.align_x = 'LEFT'
        tob = bpy.data.objects.new('Caption', cu)
        scene.collection.objects.link(tob)
        tob.parent = cam
        tob.location = (-half * 0.92, -half * 0.94, -zt)
        cu.materials.append(emission_material('CaptionMat', '#C9A25A', 1.0))
    scene.render.filepath = os.path.join(PREVIEW_DIR, out_name)
    bpy.ops.render.render(write_still=True)
    print('PREVIEW', scene.render.filepath)
    return scene.render.filepath


def load_pixels(path):
    import numpy as np
    img = bpy.data.images.load(path, check_existing=False)
    w, h = img.size
    px = np.array(img.pixels[:], dtype=np.float32).reshape(h, w, 4)
    bpy.data.images.remove(img)
    return px


def save_pixels(px, path):
    h, w = px.shape[:2]
    img = bpy.data.images.new('sheet_out', w, h, alpha=False, float_buffer=False)
    img.colorspace_settings.name = 'sRGB'
    img.pixels.foreach_set(px.reshape(-1))
    img.filepath_raw = path
    img.file_format = 'PNG'
    img.save()
    bpy.data.images.remove(img)


def run_standalone(build):
    """Entry point for `blender --background --factory-startup --python build_x.py`."""
    try:
        build()
    except Exception:
        import traceback
        traceback.print_exc()
        sys.stdout.flush()
        os._exit(1)
