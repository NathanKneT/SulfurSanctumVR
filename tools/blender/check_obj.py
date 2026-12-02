"""Sanity check for the exported prop OBJ files (pure Python, no Blender needed).

  python tools/blender/check_obj.py assets/models

Per object: vertex / triangle counts, bounds, average normal; fails if a face
is not a triangle or lacks a UV or normal index, or if a UV is off a swatch center.
"""
import os
import sys


def check(path):
    objects = {}
    cur = None
    nv = nvt = nvn = 0
    verts, uvs, norms = [], [], []
    errors = []
    with open(path, encoding='utf-8') as f:
        for ln, line in enumerate(f, 1):
            parts = line.split()
            if not parts:
                continue
            tag = parts[0]
            if tag == 'o':
                cur = {'verts': 0, 'tris': 0, 'vidx': set(), 'nsum': [0.0, 0.0, 0.0]}
                objects[' '.join(parts[1:])] = cur
            elif tag == 'v':
                verts.append(tuple(float(x) for x in parts[1:4]))
                if cur is not None:
                    cur['verts'] += 1
            elif tag == 'vt':
                uvs.append(tuple(float(x) for x in parts[1:3]))
            elif tag == 'vn':
                norms.append(tuple(float(x) for x in parts[1:4]))
            elif tag == 'f':
                if cur is None:
                    errors.append('%d: face before any object' % ln)
                    continue
                corners = parts[1:]
                if len(corners) != 3:
                    errors.append('%d: face with %d corners' % (ln, len(corners)))
                fn = None
                for c in corners:
                    ids = c.split('/')
                    if len(ids) != 3 or not ids[1] or not ids[2]:
                        errors.append('%d: corner %s lacks uv or normal' % (ln, c))
                        continue
                    vi, ti, ni = (int(x) for x in ids)
                    vi = vi - 1 if vi > 0 else len(verts) + vi
                    ti = ti - 1 if ti > 0 else len(uvs) + ti
                    ni = ni - 1 if ni > 0 else len(norms) + ni
                    cur['vidx'].add(vi)
                    u, v = uvs[ti]
                    if abs((u * 8) % 1 - 0.5) > 1e-3 or abs((v * 8) % 1 - 0.5) > 1e-3:
                        errors.append('%d: uv %s not on a swatch center' % (ln, (u, v)))
                    if fn is None:
                        fn = norms[ni]
                    elif max(abs(a - b) for a, b in zip(fn, norms[ni])) > 1e-4:
                        errors.append('%d: face not flat (normals differ per corner)' % ln)
                cur['tris'] += 1
                if fn:
                    for k in range(3):
                        cur['nsum'][k] += fn[k]
    lo = [min(v[k] for v in verts) for k in range(3)]
    hi = [max(v[k] for v in verts) for k in range(3)]
    out = {}
    for name, o in objects.items():
        vs = [verts[i] for i in o['vidx']]
        n = o['nsum']
        ln = sum(x * x for x in n) ** 0.5 or 1.0
        out[name] = {
            'verts': o['verts'],
            'tris': o['tris'],
            'bounds_min': [round(min(v[k] for v in vs), 6) for k in range(3)] if vs else None,
            'bounds_max': [round(max(v[k] for v in vs), 6) for k in range(3)] if vs else None,
            'mean_normal': [round(x / ln, 3) for x in n],
        }
    return {'objects': out, 'bounds_min': [round(x, 6) for x in lo], 'bounds_max': [round(x, 6) for x in hi],
            'errors': errors}


def print_summary(path, s):
    print('OBJ %s' % os.path.basename(path))
    for name, o in s['objects'].items():
        size = [round((b - a) * 1000, 1) for a, b in zip(o['bounds_min'], o['bounds_max'])]
        print('  %-8s verts %4d  tris %4d  size(mm) %-22s mean normal %s'
              % (name, o['verts'], o['tris'], size, o['mean_normal']))
    size = [round((b - a) * 1000, 1) for a, b in zip(s['bounds_min'], s['bounds_max'])]
    print('  total tris %d, bounds %s .. %s, size(mm) %s'
          % (sum(o['tris'] for o in s['objects'].values()), s['bounds_min'], s['bounds_max'], size))
    if s['errors']:
        print('  %d ERRORS, first: %s' % (len(s['errors']), s['errors'][:5]))
    else:
        print('  every face: triangle, uv on a swatch center, flat normal: OK')


if __name__ == '__main__':
    root = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(__file__), '..', '..', 'assets', 'models')
    bad = 0
    for fn in sorted(os.listdir(root)):
        if fn.endswith('.obj'):
            s = check(os.path.join(root, fn))
            print_summary(os.path.join(root, fn), s)
            bad += len(s['errors'])
    sys.exit(1 if bad else 0)
