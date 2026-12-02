"""Rebuild every SULFUR VR prop, its preview, models.json and the contact sheet.

  blender --background --factory-startup --python tools/blender/build_all.py
  blender --background --factory-startup --python tools/blender/build_all.py -- slot amulet

Outputs: assets/models/*.obj, palette.png, palette.json, models.json,
docs/captures/modeles/*.png (one per model + planche.png).
"""
import importlib
import os
import sys

sys.dont_write_bytecode = True  # keep tools/blender free of __pycache__
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import propkit as pk  # noqa: E402

MODELS = ['slot', 'digits', 'bead', 'cross', 'amulet', 'link', 'bracer']
EXTRA = ['rosary']  # assembly previews (not exported)


def contact_sheet(names, out='planche.png', cols=4, tile=512):
    import numpy as np
    paths = [os.path.join(pk.PREVIEW_DIR, n + '.png') for n in names]
    paths = [p for p in paths if os.path.exists(p)]
    rows = (len(paths) + cols - 1) // cols
    bg = pk.hex_rgb('#17302F')
    sheet = np.zeros((rows * tile, cols * tile, 4), dtype=np.float32)
    sheet[..., :3] = bg
    sheet[..., 3] = 1.0
    for i, p in enumerate(paths):
        px = pk.load_pixels(p)
        h, w = px.shape[:2]
        f = h // tile
        small = px[:tile * f, :tile * f].reshape(tile, f, tile, f, 4).mean(axis=(1, 3))
        r, c = divmod(i, cols)
        # Blender rows start at the bottom: row 0 of the sheet goes on top
        y0 = (rows - 1 - r) * tile
        sheet[y0:y0 + tile, c * tile:(c + 1) * tile] = small
    path = os.path.join(pk.PREVIEW_DIR, out)
    pk.save_pixels(sheet, path)
    print('SHEET', path)


def main():
    argv = sys.argv[sys.argv.index('--') + 1:] if '--' in sys.argv else []
    todo = argv or MODELS + EXTRA
    for name in todo:
        mod = importlib.import_module('build_' + name)
        print('=== build', name)
        mod.build()
    contact_sheet(MODELS + EXTRA)
    if not argv:
        import check_obj
        bad = 0
        for fn in sorted(os.listdir(pk.MODELS_DIR)):
            if fn.endswith('.obj'):
                bad += len(check_obj.check(os.path.join(pk.MODELS_DIR, fn))['errors'])
        print('ALL DONE, OBJ errors: %d' % bad)


if __name__ == '__main__':
    pk.run_standalone(main)
