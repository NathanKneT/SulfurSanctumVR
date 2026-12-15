using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // "Controls": both controllers, every button and what it does in plain words, a page of the VR menu (the button at
    // the top left of VR Options). It opens by itself once, over the main menu, at the first VR start (ControlHints).
    //
    // One column per real controller, a row per button, in the same order on both (trigger, grip, lower and upper face
    // buttons, stick, stick click, menu button). Each row: the button's icon from the game's own icon font (PlayStation
    // with a PS VR2, Xbox with the others, as the game's prompts in VR), what it does, a line of detail, and the
    // button's place by name ("grip", "lower button") for the other controllers. Everything follows the settings:
    // the weapon hand (sticks, triggers and grips swap, the face buttons do not), the two-handed hold, the move
    // direction, the inventory's hand grab, the physical crouch. Words and drawn boxes only, in the menu's colours.
    internal sealed partial class VRMenu
    {
        private const string ControlsPageName = "Controls";

        private enum Place { Trigger, Grip, Lower, Upper, Stick, Click, Menu }

        private sealed class Control
        {
            public readonly bool Left;
            public readonly Place Place;
            public readonly string Pad, Ps, Xbox; // the virtual pad's control, and its name when the game has no icon
            public Control(bool left, Place place, string pad, string ps, string xbox)
            { Left = left; Place = place; Pad = pad; Ps = ps; Xbox = xbox; }
        }

        // Each real button presses the same button of the virtual pad (Input/VirtualGamepad, tools/make_bindings.py).
        private static readonly Control[] PadControls =
        {
            new Control(true, Place.Trigger, "<Gamepad>/leftTrigger", "L2", "LT"),
            new Control(true, Place.Grip, "<Gamepad>/leftShoulder", "L1", "LB"),
            new Control(true, Place.Lower, "<Gamepad>/buttonWest", "Square", "X"),
            new Control(true, Place.Upper, "<Gamepad>/buttonNorth", "Triangle", "Y"),
            new Control(true, Place.Stick, "<Gamepad>/leftStick", "L stick", "LS"),
            new Control(true, Place.Click, "<Gamepad>/leftStickPress", "L3", "LS"),
            new Control(false, Place.Trigger, "<Gamepad>/rightTrigger", "R2", "RT"),
            new Control(false, Place.Grip, "<Gamepad>/rightShoulder", "R1", "RB"),
            new Control(false, Place.Lower, "<Gamepad>/buttonSouth", "Cross", "A"),
            new Control(false, Place.Upper, "<Gamepad>/buttonEast", "Circle", "B"),
            new Control(false, Place.Stick, "<Gamepad>/rightStick", "R stick", "RS"),
            new Control(false, Place.Click, "<Gamepad>/rightStickPress", "R3", "RS"),
            new Control(false, Place.Menu, "<Gamepad>/start", "Options", "Menu"),
        };

        private GameObject controlsPage;
        private Button controlsButton, controlsBack;
        /// <summary>Test hook ("controls icons ps|xbox|auto"): the page's icons from that set, whatever the headset.</summary>
        internal static bool? ControlsIconsOverride;
        private static bool ControlsPlayStation => ControlsIconsOverride ?? Input.ButtonIcons.PlayStation;

        private void BuildControls(RectTransform rt, RectTransform frame)
        {
            var page = Box(rt, ControlsPageName, Vector2.zero, new Vector2(1760f, 940f), Back);
            Text(page, "Title", new Vector2(0f, 405f), new Vector2(1400f, 80f), "CONTROLS", 58f, Gold, TextAlignmentOptions.Center);
            Text(page, "Hint", new Vector2(0f, 352f), new Vector2(1600f, 40f),
                "The same buttons in the same places on every controller. In menus, point with either hand and pull the trigger.",
                24f, Dim, TextAlignmentOptions.Center);

            const float lx = -440f, rx = 440f, head = 290f, top = 222f, step = 76f;
            var leftHead = Text(page, "HeadLeft", new Vector2(lx, head), new Vector2(800f, 50f), "", 30f, Title, TextAlignmentOptions.Left);
            var rightHead = Text(page, "HeadRight", new Vector2(rx, head), new Vector2(800f, 50f), "", 30f, Title, TextAlignmentOptions.Left);
            refreshers.Add(() =>
            {
                leftHead.text = Head("LEFT HAND", VRConfig.LeftHanded);
                rightHead.text = Head("RIGHT HAND", !VRConfig.LeftHanded);
            });
            int li = 0, ri = 0;
            foreach (var c in PadControls)
            {
                int i = c.Left ? li++ : ri++;
                ControlRow(page, c.Left ? lx : rx, top - step * i, c);
            }

            // Where the other controllers differ (tools/make_bindings.py); a PS VR2 needs no note.
            var note = Text(page, "Note", new Vector2(0f, -290f), new Vector2(1600f, 34f), "", 22f, Dim, TextAlignmentOptions.Center);
            refreshers.Add(() => note.text = ControlsPlayStation ? "" :
                "Quest, Rift, Pico: the menu button is on the left controller. Index: click the left trackpad. Steam Frame: X and Y are on the right.");

            Row(page, -440f, -345f, "Button hints", () => VRConfig.ControlHints.Value ? "On" : "Off",
                d => { VRConfig.ControlHints.Value = !VRConfig.ControlHints.Value; });
            // Time while the rosary is open (Hands/RosarySlow.cs): right is slower.
            Row(page, 440f, -345f, "Rosary slows time", () => VRConfig.RosarySlowMotion.Value >= 0.999f ? "Off" : $"{VRConfig.RosarySlowMotion.Value * 100f:0}% speed",
                d => { VRConfig.RosarySlowMotion.Value = Cycle(VRConfig.RosarySlowMotion.Value, new[] { 1f, 0.5f, 0.35f, 0.2f, 0.1f, 0.05f }, d); });
            controlsBack = MakeButton(page, "Back", new Vector2(0f, -420f), new Vector2(320f, 66f), "Back", 34f, () =>
            {
                ShowPage(null);
                if (EventSystem.current != null && controlsButton != null) EventSystem.current.SetSelectedGameObject(controlsButton.gameObject);
            });
            page.gameObject.SetActive(false);
            pages.Add(page.gameObject);
            controlsPage = page.gameObject;

            // On the main page, top left: the first thing read.
            controlsButton = MakeButton(frame, "ControlsPage", new Vector2(-680f, 405f), new Vector2(300f, 60f), "Controls", 28f, ShowControls);
        }

        private static string Head(string hand, bool weapon) =>
            $"{hand}   <size=24><color=#{ColorUtility.ToHtmlStringRGB(Dim)}>{(weapon ? "the weapon hand" : "the free hand")}</color></size>";

        // A button: its icon (or its name in a small frame), what it does, a line of detail, its place by name.
        private void ControlRow(RectTransform page, float x, float y, Control c)
        {
            var key = Box(page, "Key " + c.Ps, new Vector2(x - 365f, y), new Vector2(84f, 60f), new Color(Gold.r, Gold.g, Gold.b, 0.25f));
            var keyImg = key.GetComponent<Image>();
            keyImg.raycastTarget = false;
            if (buttonSprite != null) { keyImg.sprite = buttonSprite; keyImg.type = buttonType; keyImg.pixelsPerUnitMultiplier = buttonPpu; }
            var icon = Text(key, "Icon", Vector2.zero, new Vector2(84f, 76f), "", 60f, Gold, TextAlignmentOptions.Center);
            TMP_FontAsset textFont = icon.font;
            Material textMat = icon.fontSharedMaterial;

            var action = Text(page, "Action " + c.Ps, new Vector2(x - 70f, y + 15f), new Vector2(480f, 42f), "", 32f, Ink, TextAlignmentOptions.Left);
            var where = Text(page, "Where " + c.Ps, new Vector2(x + 290f, y + 15f), new Vector2(220f, 36f), Where(c.Place), 22f, Dim, TextAlignmentOptions.Right);
            var detail = Text(page, "Detail " + c.Ps, new Vector2(x + 45f, y - 21f), new Vector2(710f, 34f), "", 24f, Dim, TextAlignmentOptions.Left);
            foreach (var t in new[] { action, where, detail }) { t.enableAutoSizing = true; t.fontSizeMax = t.fontSize; t.fontSizeMin = t.fontSize * 0.7f; }

            refreshers.Add(() =>
            {
                var (what, more) = Role(c);
                action.text = what;
                detail.text = more;
                bool ps = ControlsPlayStation;
                string glyph = Input.ButtonIcons.Glyph(c.Pad, ps, out TMP_FontAsset iconFont);
                if (glyph != null && iconFont != null)
                {
                    // The game's icon, alone: no frame of ours around the button's own shape.
                    if (icon.font != iconFont) icon.font = iconFont;
                    icon.fontSize = 60f;
                    icon.text = glyph;
                    keyImg.enabled = false;
                }
                else
                {
                    // No icon: the button's name in a small frame.
                    if (icon.font != textFont) { icon.font = textFont; if (textMat != null) icon.fontSharedMaterial = textMat; }
                    string name = ps ? c.Ps : c.Xbox;
                    icon.fontSize = name.Length > 3 ? 18f : 26f;
                    icon.text = name;
                    keyImg.enabled = true;
                }
            });
        }

        private static string Where(Place p)
        {
            switch (p)
            {
                case Place.Trigger: return "trigger";
                case Place.Grip: return "grip";
                case Place.Lower: return "lower button";
                case Place.Upper: return "upper button";
                case Place.Stick: return "stick";
                case Place.Click: return "stick click";
                default: return "menu button";
            }
        }

        // What a button does, from the settings. Sticks, triggers and grips belong to the weapon hand or the free hand;
        // the face buttons, the stick clicks and the menu button stay where they are (Input/VirtualGamepad).
        private static (string what, string more) Role(Control c)
        {
            bool weapon = c.Left == VRConfig.LeftHanded;
            switch (c.Place)
            {
                case Place.Trigger:
                    return weapon ? ("Fire", "Throwables: hold, swing and let go.") : ("Aim", "Tighter shots, slower steps.");
                case Place.Grip:
                    return weapon ? ("Blade", VRConfig.MeleeMode.Value == MeleeStyle.GameAnimation ? "Hold to draw it, let go to strike." : "Hold to draw it, swing to strike.")
                                  : ("Amulet: out and back", VRConfig.TwoHandedHold.Value ? "On a gun's front: hold it with both hands." : "");
                case Place.Stick:
                    if (weapon) return ("Turn", VRConfig.QuickSwap.Value ? "Hold up: choose a weapon. Down: the last one."
                                                                         : "Hold up: choose a weapon. Flick up: the last one.");
                    return ("Move", VRConfig.MoveDirection.Value == MoveDirection.Head ? "Toward where you look." : "Toward where this hand points.");
                case Place.Lower:
                    if (c.Left) return ("Inventory", VRConfig.InventoryHandGrab.Value ? "Inside: reach in, squeeze the grip on an item." : "Inside: point and pull the trigger.");
                    // What interact takes is what the chosen hand points at (Hands.InteractReach).
                    // Cross stays on the right controller: left-handed, that is the free hand.
                    if (VRConfig.InteractWith.Value == InteractFrom.Head) return ("Interact, pick up, reload", "Look at it. Menus: confirm.");
                    return ("Interact, pick up, reload", (VRConfig.InteractWith.Value == InteractFrom.WeaponHand) == weapon
                        ? "Point this hand at it. Menus: confirm." : "Point the other hand at it. Menus: confirm.");
                case Place.Upper:
                    return c.Left ? ("Discard", "In the inventory: throw the item away.") : ("Jump", "Menus: back.");
                case Place.Click:
                    return c.Left ? ("Sprint", "") : ("Crouch", VRConfig.PhysicalCrouch.Value ? "Or crouch for real." : "");
                default:
                    return ("Pause", "Hold: recenter the view.");
            }
        }

        private void ShowControls()
        {
            if (controlsPage == null) return;
            Refresh();
            ShowPage(controlsPage);
            if (EventSystem.current != null && controlsBack != null) EventSystem.current.SetSelectedGameObject(controlsBack.gameObject);
        }

        /// <summary>Opens the VR menu on its Controls page (gameMenu: the game's menu hidden meanwhile, as for VR
        /// Options). Back goes to the VR Options page, then to the game's menu.</summary>
        public void OpenControls(GameObject gameMenu, bool pause)
        {
            InjectButtons(); // the game's font and button frame, if the menu was never opened
            OpenMenu(gameMenu, pause);
            ShowControls();
        }

        /// <summary>The main menu's own buttons are on screen: opens the Controls page over it. False when they are not.</summary>
        public bool OpenControlsAtMainMenu()
        {
            var options = GameObject.Find("UI/Canvas/MainMenu/ButtonsContainer/Options");
            if (options == null || !options.activeInHierarchy || options.transform.parent == null || options.transform.parent.parent == null) return false;
            OpenControls(options.transform.parent.parent.gameObject, false);
            return true;
        }

        /// <summary>The main menu's buttons are on screen (where the first-start page may open).</summary>
        public static bool MainMenuShown
        {
            get
            {
                var options = GameObject.Find("UI/Canvas/MainMenu/ButtonsContainer/Options");
                return options != null && options.activeInHierarchy;
            }
        }

        /// <summary>Test hook: the page's texts and icons again (after "controls icons").</summary>
        internal void RefreshControls() => Refresh();

        /// <summary>Test hook: what Circle / B does in the menu (a second page back to the first, else close).</summary>
        internal string ControlsBack()
        {
            if (!Open) return "the VR menu is not open";
            if (shownPage != null) { ShowPage(null); return "back to the VR Options page"; }
            Close();
            return "closed";
        }

        /// <summary>Test hook: the page as it reads now, row by row (icon or name, what it does, detail).</summary>
        internal string ControlsReport()
        {
            var sb = new System.Text.StringBuilder();
            bool ps = ControlsPlayStation;
            sb.Append($"page {(Open && shownPage == controlsPage && controlsPage != null ? "open" : "closed")}, {(ps ? "PlayStation" : "Xbox")} icons" +
                      $"{(ControlsIconsOverride.HasValue ? " (forced)" : "")}, {(VRConfig.LeftHanded ? "left" : "right")} weapon hand; ");
            foreach (var c in PadControls)
            {
                var (what, more) = Role(c);
                string glyph = Input.ButtonIcons.Glyph(c.Pad, ps, out TMP_FontAsset font);
                string icon = glyph != null && font != null ? $"icon U+{(int)glyph[0]:X4} from {font.name}" : $"no icon, name \"{(ps ? c.Ps : c.Xbox)}\"";
                sb.Append($"{(c.Left ? "L" : "R")} {Where(c.Place)} ({icon}): {what}{(more != "" ? " / " + more : "")}; ");
            }
            return sb.ToString();
        }
    }
}
