"""Generates the SteamVR Input action manifest and default bindings in bindings/.

Run: python tools/make_bindings.py
Actions are named after what they do in SULFUR, so players can rebind them in SteamVR's controller settings.
The mod turns them into a virtual gamepad for the game (src/SulfurVR/Input/VirtualGamepad.cs).
"""
import json
import os

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "bindings")

ACTIONS = [
    # name, type, English, French
    ("move", "vector2", "Move", "Se déplacer"),
    ("turn", "vector2", "Turn (left/right); push up and hold: weapon rosary", "Tourner (gauche/droite) ; pousser vers le haut et garder : chapelet des armes"),
    ("fire", "vector1", "Fire", "Tirer"),
    ("aim", "vector1", "Aim / alternate fire", "Viser / tir secondaire"),
    ("interact", "boolean", "Interact, pick up, reload / confirm in menus", "Interagir, ramasser, recharger / valider dans les menus"),
    ("reload", "boolean", "Reload (also on interact)", "Recharger (aussi sur interagir)"),
    ("jump", "boolean", "Jump / back in menus", "Sauter / retour dans les menus"),
    ("crouch", "boolean", "Crouch / sort the inventory", "S'accroupir / trier l'inventaire"),
    ("inventory", "boolean", "Inventory (open and close)", "Inventaire (ouvrir et fermer)"),
    ("drop", "boolean", "Inventory: throw the item away", "Inventaire : jeter l'objet"),
    ("weaponwheel", "boolean", "Weapon rosary (also: turning stick pushed up)", "Chapelet des armes (aussi : stick de rotation vers le haut)"),
    ("sprint", "boolean", "Sprint", "Courir"),
    ("menu", "boolean", "Pause menu", "Menu pause"),
    ("recenter", "boolean", "Recenter view", "Recentrer la vue"),
    ("gripleft", "boolean", "Grip (left hand): the amulet, or melee with a left weapon hand", "Poignée gauche : l'amulette, ou corps à corps pour une main d'arme gauche"),
    ("gripright", "boolean", "Grip (right hand): melee, the blade in the weapon hand (or the amulet with a left weapon hand)", "Poignée droite : corps à corps, la lame dans la main de l'arme (ou l'amulette pour une main d'arme gauche)"),
    ("clickleft", "boolean", "Menu pointer click (left hand)", "Clic du pointeur (main gauche)"),
    ("clickright", "boolean", "Menu pointer click (right hand)", "Clic du pointeur (main droite)"),
    ("poseleft", "pose", "Left hand", "Main gauche"),
    ("poseright", "pose", "Right hand", "Main droite"),
]
OUTPUTS = [
    ("hapticleft", "vibration", "Left vibration", "Vibration gauche"),
    ("hapticright", "vibration", "Right vibration", "Vibration droite"),
]
# The hands: SteamVR's hand skeleton, plus the PS VR2 Sense touch sensors (thumb on a button or the stick, index on
# L2/R2, middle finger on L1/R1, the grip's squeeze, and the trigger's and grip's proximity sensors).
HAND = [
    ("skeletonleft", "skeleton", "Left hand (fingers)", "Main gauche (doigts)"),
    ("skeletonright", "skeleton", "Right hand (fingers)", "Main droite (doigts)"),
    ("thumbleft", "boolean", "Left thumb on a button", "Pouce gauche sur un bouton"),
    ("thumbright", "boolean", "Right thumb on a button", "Pouce droit sur un bouton"),
    ("indexleft", "boolean", "Left index on its trigger", "Index gauche sur sa gâchette"),
    ("indexright", "boolean", "Right index on its trigger", "Index droit sur sa gâchette"),
    ("middleleft", "boolean", "Left middle finger on the grip", "Majeur gauche sur le grip"),
    ("middleright", "boolean", "Right middle finger on the grip", "Majeur droit sur le grip"),
    ("squeezeleft", "vector1", "Left grip squeeze (fingers)", "Grip gauche serré (doigts)"),
    ("squeezeright", "vector1", "Right grip squeeze (fingers)", "Grip droit serré (doigts)"),
]

L, R = "/user/hand/left", "/user/hand/right"


def manifest():
    actions = []
    for name, typ, _, _ in ACTIONS:
        actions.append({"name": f"/actions/main/in/{name}", "type": typ, "requirement": "suggested"})
    for name, typ, _, _ in HAND:
        a = {"name": f"/actions/main/in/{name}", "type": typ}
        if typ == "skeleton":
            a["skeleton"] = "/skeleton/hand/" + ("left" if name.endswith("left") else "right")
        else:
            a["requirement"] = "optional"
        actions.append(a)
    for name, typ, _, _ in OUTPUTS:
        actions.append({"name": f"/actions/main/out/{name}", "type": typ})
    loc = []
    for tag, idx in (("en_US", 2), ("fr_FR", 3)):
        d = {"language_tag": tag, "/actions/main": "SULFUR"}
        for row in ACTIONS + OUTPUTS + HAND:
            kind = "out" if row in OUTPUTS else "in"
            d[f"/actions/main/{kind}/{row[0]}"] = row[idx]
        loc.append(d)
    return {
        "default_bindings": [
            {"controller_type": "playstation_vr2_sense", "binding_url": "bindings_playstation_vr2_sense.json"},
            {"controller_type": "knuckles", "binding_url": "bindings_knuckles.json"},
            {"controller_type": "oculus_touch", "binding_url": "bindings_oculus_touch.json"},
            {"controller_type": "pico_controller", "binding_url": "bindings_pico_controller.json"},
            {"controller_type": "frame_controller", "binding_url": "bindings_frame_controller.json"},
        ],
        "actions": actions,
        "action_sets": [{"name": "/actions/main", "usage": "single"}],
        "localization": loc,
    }


def src(path, mode, inputs, parameters=None):
    s = {"path": path, "mode": mode,
         "inputs": {k: {"output": f"/actions/main/in/{v}"} for k, v in inputs.items()}}
    if parameters:
        s["parameters"] = parameters
    return s


def binding(ctype, name, sources):
    return {
        "action_manifest_version": 0,
        "alias_info": {},
        "app_key": "application.generated.unity.sulfur.exe",
        "bindings": {"/actions/main": {
            "sources": sources,
            "poses": [
                {"output": "/actions/main/in/poseleft", "path": f"{L}/pose/raw"},
                {"output": "/actions/main/in/poseright", "path": f"{R}/pose/raw"},
            ],
            "haptics": [
                {"output": "/actions/main/out/hapticleft", "path": f"{L}/output/haptic"},
                {"output": "/actions/main/out/hapticright", "path": f"{R}/output/haptic"},
            ],
            "chords": [],
            "skeleton": [
                {"output": "/actions/main/in/skeletonleft", "path": f"{L}/input/skeleton/left"},
                {"output": "/actions/main/in/skeletonright", "path": f"{R}/input/skeleton/right"},
            ],
        }},
        "category": "steamvr_input",
        "controller_type": ctype,
        "description": "SULFUR VR: trigger fires, weapon-hand grip draws the blade, free-hand grip takes the amulet, turning stick up opens the weapon rosary.",
        "name": name,
        "options": {},
        "simulated_actions": [],
    }


LONG = {"long_press_delay": "0.6"}

# The same layout on every controller, by position. Weapon hand: the bottom face button interacts and reloads, the
# top one jumps, the grip draws the blade, the turning stick pushed up opens the weapon rosary. Free hand: the bottom
# face button opens and closes the inventory, the top one throws an item away in the inventory, the grip takes the
# amulet. The small menu button pauses; held, it recenters. Each button reaches the game as the same button of the
# virtual gamepad (Cross as Cross, R1 as R1), and in VR the mod moves the game's actions onto them
# (src/SulfurVR/Input/VRBindings.cs), so the game's prompts show the button in hand. On PS VR2, Create (left) stays
# free: on a PS5 it takes screenshots.
PSVR2 = binding("playstation_vr2_sense", "SULFUR VR - PS VR2 Sense", [
    src(f"{L}/input/left_stick", "joystick", {"position": "move", "click": "sprint", "touch": "thumbleft"}),
    src(f"{R}/input/right_stick", "joystick", {"position": "turn", "click": "crouch", "touch": "thumbright"}),
    src(f"{R}/input/cross", "button", {"click": "interact", "touch": "thumbright"}),
    src(f"{R}/input/circle", "button", {"click": "jump", "touch": "thumbright"}),
    src(f"{L}/input/square", "button", {"click": "inventory", "touch": "thumbleft"}),
    src(f"{L}/input/triangle", "button", {"click": "drop", "touch": "thumbleft"}),
    src(f"{R}/input/r2", "trigger", {"pull": "fire", "click": "clickright", "touch": "indexright"}),
    src(f"{L}/input/l2", "trigger", {"pull": "aim", "click": "clickleft", "touch": "indexleft"}),
    src(f"{L}/input/l1", "trigger", {"click": "gripleft", "pull": "squeezeleft", "touch": "middleleft"}),
    src(f"{R}/input/r1", "trigger", {"click": "gripright", "pull": "squeezeright", "touch": "middleright"}),
    src(f"{R}/input/options", "button", {"single": "menu", "long": "recenter", "touch": "thumbright"}, LONG),
    src(f"{L}/input/create", "button", {"touch": "thumbleft"}),
])

# Index: A is the bottom button, B the top one. No menu button (the system button belongs to SteamVR): pause is the
# left trackpad's click.
KNUCKLES = binding("knuckles", "SULFUR VR - Valve Index", [
    src(f"{L}/input/thumbstick", "joystick", {"position": "move", "click": "sprint"}),
    src(f"{R}/input/thumbstick", "joystick", {"position": "turn", "click": "crouch"}),
    src(f"{R}/input/a", "button", {"click": "interact"}),
    src(f"{R}/input/b", "button", {"click": "jump"}),
    src(f"{L}/input/a", "button", {"click": "inventory"}),
    src(f"{L}/input/b", "button", {"click": "drop"}),
    src(f"{R}/input/trigger", "trigger", {"pull": "fire", "click": "clickright"}),
    src(f"{L}/input/trigger", "trigger", {"pull": "aim", "click": "clickleft"}),
    src(f"{L}/input/grip", "button", {"click": "gripleft"}),
    src(f"{R}/input/grip", "button", {"click": "gripright"}),
    src(f"{L}/input/trackpad", "button", {"single": "menu", "long": "recenter"}, LONG),
])

# Quest (Link, Air Link, Virtual Desktop) and Rift: the left menu button is /input/system on the left hand. The
# game's Xbox prompts fall in place: A and B on the right, X and Y on the left.
TOUCH_SOURCES = [
    src(f"{L}/input/joystick", "joystick", {"position": "move", "click": "sprint"}),
    src(f"{R}/input/joystick", "joystick", {"position": "turn", "click": "crouch"}),
    src(f"{R}/input/a", "button", {"click": "interact"}),
    src(f"{R}/input/b", "button", {"click": "jump"}),
    src(f"{L}/input/x", "button", {"click": "inventory"}),
    src(f"{L}/input/y", "button", {"click": "drop"}),
    src(f"{R}/input/trigger", "trigger", {"pull": "fire", "click": "clickright"}),
    src(f"{L}/input/trigger", "trigger", {"pull": "aim", "click": "clickleft"}),
    src(f"{L}/input/grip", "trigger", {"click": "gripleft"}),
    src(f"{R}/input/grip", "trigger", {"click": "gripright"}),
    src(f"{L}/input/system", "button", {"single": "menu", "long": "recenter"}, LONG),
]
TOUCH = binding("oculus_touch", "SULFUR VR - Touch (Quest, Rift)", TOUCH_SOURCES)
PICO = binding("pico_controller", "SULFUR VR - Pico", TOUCH_SOURCES)

# Steam Frame: A/B/X/Y and Menu on the right, d-pad and View on the left.
FRAME = binding("frame_controller", "SULFUR VR - Steam Frame", [
    src(f"{L}/input/thumbstick", "joystick", {"position": "move", "click": "sprint"}),
    src(f"{R}/input/thumbstick", "joystick", {"position": "turn", "click": "crouch"}),
    src(f"{R}/input/a", "button", {"click": "interact"}),
    src(f"{R}/input/b", "button", {"click": "jump"}),
    src(f"{R}/input/x", "button", {"click": "inventory"}),
    src(f"{R}/input/y", "button", {"click": "drop"}),
    src(f"{R}/input/trigger", "trigger", {"pull": "fire", "click": "clickright"}),
    src(f"{L}/input/trigger", "trigger", {"pull": "aim", "click": "clickleft"}),
    src(f"{L}/input/bumper", "button", {"click": "gripleft"}),
    src(f"{R}/input/bumper", "button", {"click": "gripright"}),
    src(f"{R}/input/menu", "button", {"single": "menu", "long": "recenter"}, LONG),
    src(f"{L}/input/view", "button", {"click": "inventory"}),
])


def main():
    os.makedirs(OUT, exist_ok=True)
    files = {
        "actions.json": manifest(),
        "bindings_playstation_vr2_sense.json": PSVR2,
        "bindings_knuckles.json": KNUCKLES,
        "bindings_oculus_touch.json": TOUCH,
        "bindings_pico_controller.json": PICO,
        "bindings_frame_controller.json": FRAME,
    }
    for name, data in files.items():
        with open(os.path.join(OUT, name), "w", encoding="utf-8", newline="\n") as f:
            json.dump(data, f, indent=2, ensure_ascii=False)
            f.write("\n")
    print("wrote", ", ".join(files))


if __name__ == "__main__":
    main()
