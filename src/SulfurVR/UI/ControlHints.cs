using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Weapons;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // Teaching the VR controls, beyond the Controls page (VRMenu.Controls.cs):
    // - the first VR start opens the Controls page over the main menu, once (setting ControlsShown); never in test
    //   runs unless asked ("controls first");
    // - a short button hint the first time something can be done in VR that the game's own tutorial cannot teach:
    //   a throw, a two-handed hold, the amulet on the free grip, the weapon rosary, the blade's swing. Each once
    //   (HintsShown), in the game's own hint box ("Press [] to open your inventory"): a copy of one of its hints, at the
    //   same place, in its font and colours, with the game's own button icons; never over one of the game's hints, a
    //   menu or a cutscene. Setting ControlHints (Controls page, "Button hints") turns them off;
    // - the game's own tutorial hints show the VR buttons already (Input/VRBindings moves its actions onto them, and
    //   Input/ButtonIcons keeps the controllers' icons): only weapon switching has no button in VR (the d-pad, the last
    //   weapon button), so a hint line about it says how the rosary does it instead.
    internal sealed class ControlHints : MonoBehaviour
    {
        public static ControlHints Instance { get; private set; }

        private const float Duration = 8f;   // a hint stays up this long at most (less once it is done)
        private const float SeenAfter = 2f;  // cut short (a menu, a pause) after this long, it counts as seen
        private const float Settle = 3f;     // play must have run this long (a level start, the end of a menu)
        private const float Gap = 6f;        // between two hints

        private sealed class Hint
        {
            public readonly string Id;
            public readonly Func<bool> Ready, Done;
            public readonly Func<string> Line;
            public Hint(string id, Func<bool> ready, Func<bool> done, Func<string> line) { Id = id; Ready = ready; Done = done; Line = line; }
        }

        // In the order they matter when several are possible at once.
        private static readonly Hint[] All =
        {
            new Hint("throw", () => Hands.Throwing.HoldsThrowable, () => !Hands.Throwing.HoldsThrowable,
                () => $"Hold {Key(WeaponTrigger, "the trigger")}, swing and let go to throw"),
            new Hint("twohand",
                () => VRConfig.TwoHandedHold.Value && Hands.HandRig.HoldsGun && !Hands.HandRig.IsDual && Hands.HandRig.Held is Weapon w && !w.IsMelee
                      && !(w is ThrowableWeapon) && !Hands.HandRig.OneHandedGun(w) && !Hands.TwoHand.Holding,
                () => Hands.TwoHand.Holding,
                () => $"Press {Key(FreeGrip, "the free grip")} on the gun's front to hold it with both hands"),
            new Hint("amulet",
                () => Hands.HandRig.AmuletOwned && !Hands.HandRig.AmuletRaised && !Hands.HandRig.AmuletOut && !Hands.HandRig.HeldInFreeHand,
                () => Hands.HandRig.AmuletRaised || Hands.HandRig.AmuletOut,
                () => $"Press {Key(FreeGrip, "the free grip")} to take out the amulet"),
            new Hint("rosary", () => RosaryItems() >= 2 && Hands.HandRig.Held is Weapon && !Hands.Rosary.Out, () => Hands.Rosary.Open,
                () => $"Hold {Key(TurnStick, "the turning stick")} up to choose a weapon"),
            new Hint("blade", () => Hands.HandRig.HoldsGun && !Hands.HandRig.BladeOut, () => Hands.HandRig.BladeOut,
                () => $"Hold {Key(WeaponGrip, "the grip")} and {(VRConfig.MeleeMode.Value == MeleeStyle.GameAnimation ? "let go" : "swing")} to strike"),
        };

        // The physical buttons (sticks, triggers and grips follow the weapon hand).
        private static string WeaponTrigger => VRConfig.LeftHanded ? "<Gamepad>/leftTrigger" : "<Gamepad>/rightTrigger";
        private static string WeaponGrip => VRConfig.LeftHanded ? "<Gamepad>/leftShoulder" : "<Gamepad>/rightShoulder";
        private static string FreeGrip => VRConfig.LeftHanded ? "<Gamepad>/rightShoulder" : "<Gamepad>/leftShoulder";
        private static string TurnStick => VRConfig.LeftHanded ? "<Gamepad>/leftStick" : "<Gamepad>/rightStick";

        /// <summary>The button's icon, as the game's hints write it (its text font finds the icon in the prompts'
        /// fallback font), or words when the game has none.</summary>
        private static string Key(string pad, string words) => Input.ButtonIcons.Glyph(pad, Input.ButtonIcons.PlayStation, out _) ?? words;

        private static readonly InventorySlot[] RosarySlots =
            { InventorySlot.Weapon0, InventorySlot.Weapon1, InventorySlot.Gadget0, InventorySlot.Gadget1, InventorySlot.Gadget2 };

        private static int RosaryItems()
        {
            var em = StaticInstance<GameManager>.Instance?.PlayerScript?.equipmentManager;
            if (em == null) return 0;
            int n = 0;
            foreach (var s in RosarySlots) if (em.GetItemAtSlot(s) != null) n++;
            return n;
        }

        private float next;
        private bool firstArmed = !Dev.TestMode.Active;
        private float menuSince = -1f, playSince = -1f, shownAt, nextAllowed;
        private Hint showing;
        private bool forced;
        private GameObject box, boxPanel;
        private TextMeshProUGUI boxText;
        private Vector2 baseText, margin;
        private float nextBoxTry;
        private int failures;

        private void Awake()
        {
            Instance = this;
            Dev.DevCommands.Register("controls", Command);
            if (Dev.TestMode.Active)
                Plugin.Log.LogInfo("[controls] test run: the first-start Controls page opens only with \"controls first\".");
        }

        public static void Patch(Harmony h)
        {
            var m = AccessTools.Method(typeof(UiHint), "UpdateText");
            if (m != null) h.Patch(m, postfix: new HarmonyMethod(typeof(ControlHints), nameof(VRHintText)));
            else Plugin.Log.LogWarning("UiHint.UpdateText not found: the game's weapon-switching hints keep their d-pad icon in VR.");
        }

        private void Update()
        {
            if (Time.unscaledTime < next) return;
            next = Time.unscaledTime + 0.25f;
            try { FirstStart(); } catch (Exception e) { Failed("first start", e); }
            try { Tick(); } catch (Exception e) { Failed("hints", e); }
        }

        private void Failed(string what, Exception e)
        {
            if (failures++ < 5) Plugin.Log.LogError($"[controls] {what} failed: {e}");
        }

        // ---- The first VR start: the Controls page over the main menu

        private void FirstStart()
        {
            if (!firstArmed) return;
            if (VRConfig.ControlsShown.Value) { firstArmed = false; return; }
            var menu = VRMenu.Instance;
            if (menu == null || VRMenu.Open || VRUI.UiCamera == null || !VRMenu.MainMenuShown) { menuSince = -1f; return; }
            // The main menu's buttons on screen for 2 s: its fade-in is over, nothing of the game's start is left.
            float now = Time.unscaledTime;
            if (menuSince < 0f) { menuSince = now; return; }
            if (now - menuSince < 2f) return;
            if (!menu.OpenControlsAtMainMenu()) { menuSince = -1f; return; }
            VRConfig.ControlsShown.Value = true;
            firstArmed = false;
            Plugin.Log.LogInfo("[controls] first VR start: the Controls page opened over the main menu (once; VR Options > Controls shows it again).");
        }

        // ---- Button hints

        private void Tick()
        {
            float now = Time.unscaledTime;
            if (showing != null && (box == null || boxPanel == null)) { showing = null; forced = false; } // the game's UI went (a scene change)
            var gm = StaticInstance<GameManager>.Instance;
            bool play = gm != null && gm.PlayerScript != null && gm.gameState == GameState.Running && !VRUI.MenuOpen && !VR.Cinema.Active && !VR.CleanFrame.HidingPlayHud;
            if (!play)
            {
                playSince = -1f;
                if (showing != null) End(now - shownAt >= SeenAfter, "the game left play");
                return;
            }
            if (playSince < 0f) playSince = now;
            if (showing != null)
            {
                if (!VRConfig.ControlHints.Value) { End(false, "hints turned off"); return; }
                bool done = !forced && Check(showing.Done);
                if (done || now - shownAt >= Duration) End(true, done ? "done" : "its time is up");
                return;
            }
            if (!VRConfig.ControlHints.Value || now - playSince < Settle || now < nextAllowed || GameHintShown()) return;
            foreach (var h in All)
                if (!Seen(h.Id) && Check(h.Ready)) { Show(h, false); break; }
        }

        private bool Check(Func<bool> f)
        {
            try { return f(); }
            catch (Exception e) { Failed("a hint's check", e); return false; }
        }

        private static bool Seen(string id) => SeenList().Contains(id);

        private static List<string> SeenList() =>
            (VRConfig.HintsShown.Value ?? "").Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

        private static void MarkSeen(string id)
        {
            var list = SeenList();
            if (list.Contains(id)) return;
            list.Add(id);
            VRConfig.HintsShown.Value = string.Join(",", list);
        }

        private bool Show(Hint h, bool force)
        {
            if (!EnsureBox()) return false;
            string line = h.Line();
            Fit(line);
            boxPanel.SetActive(true);
            showing = h; forced = force; shownAt = Time.unscaledTime;
            var pr = (RectTransform)boxPanel.transform;
            Plugin.Log.LogInfo($"[hints] {h.Id}{(force ? " (forced)" : "")}: \"{Readable(line)}\", box {pr.rect.width:0}x{pr.rect.height:0}" +
                               $"{(boxText.textWrappingMode == TextWrappingModes.NoWrap ? ", one line" : ", wrapped")}.");
            return true;
        }

        private void End(bool seen, string why)
        {
            if (showing == null) return;
            if (boxPanel != null) boxPanel.SetActive(false);
            if (seen && !forced) MarkSeen(showing.Id);
            Plugin.Log.LogInfo($"[hints] {showing.Id} over ({why}){(seen && !forced ? ": not shown again" : forced ? "" : ": it comes back later")}.");
            showing = null; forced = false;
            nextAllowed = Time.unscaledTime + Gap;
        }

        /// <summary>One of the game's own hints is up.</summary>
        private static bool GameHintShown()
        {
            var ui = StaticInstance<UIManager>.Instance;
            if (ui == null || ui.uiHints == null) return false;
            foreach (var h in ui.uiHints)
                if (h != null && h.panelObject != null && h.panelObject.activeInHierarchy) return true;
            return false;
        }

        // Our hint box: a copy of one of the game's hints (its inventory hint if there), without its scripts, next to it.
        private bool EnsureBox()
        {
            if (box != null && boxPanel != null && boxText != null) return true;
            if (Time.unscaledTime < nextBoxTry) return false;
            nextBoxTry = Time.unscaledTime + 2f;
            var ui = StaticInstance<UIManager>.Instance;
            if (ui == null || ui.uiHints == null) return false;
            UiHint template = null;
            foreach (var h in ui.uiHints)
            {
                if (h == null || h.panelObject == null || h.GetComponentInChildren<TextMeshProUGUI>(true) == null) continue;
                if (template == null || h.name == "InventoryHint") template = h;
            }
            if (template == null || template.transform.parent == null) return false;
            string panelPath = PathFrom(template.transform, template.panelObject.transform);
            if (panelPath == null) return false;

            // Copied under a switched-off holder, so none of its scripts wakes up before it is cleaned.
            var holder = new GameObject("SulfurVR hint (being made)");
            holder.SetActive(false);
            try
            {
                var copy = Instantiate(template.gameObject, holder.transform, false);
                foreach (var b in copy.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (b == null || b is Graphic || b is TMP_SubMeshUI) continue;
                    var type = b.GetType();
                    if ((type.Namespace != null && type.Namespace.StartsWith("PerfectRandom")) || type.Name.IndexOf("Locali", StringComparison.OrdinalIgnoreCase) >= 0)
                        DestroyImmediate(b);
                }
                copy.name = "SulfurVR Hint";
                var panel = panelPath.Length == 0 ? copy.transform : copy.transform.Find(panelPath);
                var text = panel != null ? panel.GetComponentInChildren<TextMeshProUGUI>(true) : null;
                if (text == null) { Destroy(copy); return false; }
                copy.transform.SetParent(template.transform.parent, false);
                copy.transform.SetSiblingIndex(template.transform.GetSiblingIndex() + 1);
                box = copy; boxPanel = panel.gameObject; boxText = text;
                boxPanel.SetActive(false);
                box.SetActive(true);
                var pr = (RectTransform)boxPanel.transform;
                baseText = boxText.rectTransform.rect.size;
                margin = pr.rect.size - baseText;
                Plugin.Log.LogInfo($"[hints] hint box: a copy of the game's {template.name} ({pr.rect.width:0}x{pr.rect.height:0}, text {baseText.x:0}x{baseText.y:0}, " +
                                   $"font {(boxText.font != null ? boxText.font.name : "none")}) at {Dev.DevCommands.PathOf(box.transform)}.");
                return true;
            }
            finally { Destroy(holder); }
        }

        // Path of a child under a root ("" for the root itself), for Transform.Find.
        private static string PathFrom(Transform root, Transform t)
        {
            var parts = new List<string>();
            for (; t != null && t != root; t = t.parent) parts.Insert(0, t.name);
            return t == root ? string.Join("/", parts) : null;
        }

        // The game's hint size (26) on one line, wider if needed (up to 640), on two lines beyond.
        private void Fit(string line)
        {
            const float MaxW = 640f;
            boxText.fontSize = 26f;
            boxText.textWrappingMode = TextWrappingModes.NoWrap;
            boxText.text = line;
            float one = boxText.GetPreferredValues(line).x + 6f;
            float w = Mathf.Clamp(one, baseText.x, MaxW), h = baseText.y;
            if (one > MaxW)
            {
                boxText.textWrappingMode = TextWrappingModes.Normal;
                h = Mathf.Max(baseText.y, boxText.GetPreferredValues(line, w, 0f).y + 4f);
            }
            var tr = boxText.rectTransform;
            if (tr.anchorMin == tr.anchorMax)
            {
                tr.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, w);
                tr.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, h);
            }
            var pr = (RectTransform)boxPanel.transform;
            if (pr != box.transform || pr.anchorMin == pr.anchorMax)
            {
                pr.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, w + margin.x);
                pr.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, h + margin.y);
            }
        }

        // ---- The game's own hints: weapon switching has no button in VR

        // Weapon switching on the flat game's buttons (d-pad, scroll, number keys) and its last-weapon button.
        private static readonly string[] SwitchActions =
        {
            "OnFoot/NextSlot", "OnFoot/PreviousSlot", "OnFoot/SelectSlotScroll",
            "OnFoot/Slot1", "OnFoot/Slot2", "OnFoot/Slot3", "OnFoot/Slot4", "OnFoot/Slot5"
        };

        // After the game wrote a hint's lines (each "...INPUT_X..." with a style tag for its action's button): a line
        // about weapon switching says how the rosary does it, once.
        private static void VRHintText(UiHint __instance)
        {
            try
            {
                var t = __instance != null ? __instance.textInstance : null;
                if (t == null || string.IsNullOrEmpty(t.text) || t.text.IndexOf("<style=", StringComparison.OrdinalIgnoreCase) < 0) return;
                string before = t.text;
                var sb = new StringBuilder();
                var added = new HashSet<string>();
                bool changed = false;
                foreach (string line in before.Split('\n'))
                {
                    string vr = VRLine(line);
                    if (vr != null) { changed = true; if (!added.Add(vr)) continue; }
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(vr ?? line);
                }
                if (!changed) return;
                t.text = sb.ToString();
                Plugin.Log.LogInfo($"[hints] the game's hint {__instance.name}: weapon switching shown as the rosary (\"{Readable(before)}\" became \"{Readable(t.text)}\").");
            }
            catch (Exception e) { Plugin.Log.LogWarning("[hints] a game hint was left as it was: " + e.Message); }
        }

        private static string VRLine(string line)
        {
            if (HasAction(line, "OnFoot/LastUsedSlot"))
                return VRConfig.QuickSwap.Value ? $"Push {Key(TurnStick, "the turning stick")} down for your last weapon"
                                                : $"Flick {Key(TurnStick, "the turning stick")} up for your last weapon";
            foreach (var a in SwitchActions)
                if (HasAction(line, a)) return $"Hold {Key(TurnStick, "the turning stick")} up to choose a weapon";
            return null;
        }

        private static bool HasAction(string line, string action) =>
            line.IndexOf("<style=font/" + action + ">", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>A hint's text for the log: icons as U+XXXX, lines joined.</summary>
        private static string Readable(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c == '\n') sb.Append(" / ");
                else if (c >= '' && c <= '') sb.Append($"[U+{(int)c:X4}]");
                else sb.Append(c);
            }
            return sb.ToString();
        }

        // ---- Test command

        // controls [open]: the Controls page (over the main menu if it is up). controls first: the first-start opening
        // armed again (also in test runs). controls back: Circle / B in the menu. controls reset: the page and every
        // hint as never seen. controls icons ps|xbox|auto: the page's icon set. controls hint <id>: that hint now, 8 s
        // (not marked as seen). controls hints: the game's own hints (name, up or not, text) and ours. controls state.
        private string Command(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "open";
            var menu = VRMenu.Instance;
            switch (sub)
            {
                case "open":
                    if (menu == null) throw new Exception("no VR menu");
                    if (!menu.OpenControlsAtMainMenu()) menu.OpenControls(null, false);
                    return menu.ControlsReport();
                case "first":
                    VRConfig.ControlsShown.Value = false;
                    firstArmed = true; menuSince = -1f;
                    return "first-start opening armed: the page opens 2 s after the main menu's buttons show";
                case "back":
                    if (menu == null) throw new Exception("no VR menu");
                    return menu.ControlsBack();
                case "reset":
                    VRConfig.ControlsShown.Value = false;
                    VRConfig.HintsShown.Value = "";
                    return "the Controls page and every hint as never seen (the page opens at the next start, outside test runs)";
                case "icons":
                    string set = a.Length > 1 ? a[1].ToLowerInvariant() : "auto";
                    VRMenu.ControlsIconsOverride = set == "ps" ? true : set == "xbox" ? (bool?)false : null;
                    menu?.RefreshControls();
                    return menu != null ? menu.ControlsReport() : "icons " + set;
                case "hint":
                    if (a.Length < 2) throw new Exception("controls hint <" + string.Join("|", All.Select(x => x.Id)) + ">");
                    var hint = All.FirstOrDefault(x => x.Id == a[1].ToLowerInvariant());
                    if (hint == null) throw new Exception("no hint " + a[1]);
                    if (!VRConfig.ControlHints.Value) throw new Exception("button hints are off (vrset ControlHints true)");
                    if (showing != null) End(false, "replaced");
                    nextBoxTry = 0f;
                    if (!Show(hint, true)) throw new Exception("no hint box (none of the game's hints found)");
                    return State();
                case "hints":
                    return GameHints() + " " + State();
                case "state":
                    return State() + (menu != null ? " " + menu.ControlsReport() : "");
                default:
                    throw new Exception("controls [open|first|back|reset|icons ps|xbox|auto|hint <id>|hints|state]");
            }
        }

        private string State()
        {
            string ready = string.Join(", ", All.Select(h => $"{h.Id} {(Seen(h.Id) ? "seen" : Check(h.Ready) ? "ready" : "not yet")}"));
            return $"[controls] aim helper {VRConfig.AimHelp.Value}; first-start page {(VRConfig.ControlsShown.Value ? "shown" : "not shown")}{(firstArmed ? " (armed)" : "")}; " +
                   $"hints {(VRConfig.ControlHints.Value ? "on" : "off")}, seen \"{VRConfig.HintsShown.Value}\"; " +
                   $"showing {(showing != null ? showing.Id + (forced ? " (forced)" : "") + $" for {Time.unscaledTime - shownAt:0.0} s: \"{Readable(boxText.text)}\"" : "nothing")}; " +
                   $"box {(box != null ? Dev.DevCommands.PathOf(box.transform) : "not made")}; a game hint up: {GameHintShown()}; {ready}.";
        }

        // Every hint of the game: is it up, its lines as a VR player reads them (its own UpdateText run again, with the
        // VR rewrite above; the VR buttons' icons as U+XXXX), the actions it shows.
        private static string GameHints()
        {
            var ui = StaticInstance<UIManager>.Instance;
            if (ui == null || ui.uiHints == null) return "no game hints (no UIManager)";
            var update = AccessTools.Method(typeof(UiHint), "UpdateText");
            var sb = new StringBuilder($"{ui.uiHints.Count} game hints: ");
            foreach (var h in ui.uiHints)
            {
                if (h == null) continue;
                if (h.textInstance != null && update != null)
                {
                    try { update.Invoke(h, null); }
                    catch (Exception e) { sb.Append($"({h.name}: its text not rebuilt, {e.InnerException?.Message ?? e.Message}) "); }
                }
                bool up = h.panelObject != null && h.panelObject.activeInHierarchy;
                string actions = h.terms == null ? "" : string.Join(",", h.terms.Where(x => x != null).Select(x => x.inputActionName));
                string text = h.textInstance != null ? Readable(h.textInstance.text ?? "") : "(no text yet)";
                sb.Append($"{h.name} [{(up ? "UP" : "hidden")}; {actions}] \"{text}\"; ");
            }
            return sb.ToString();
        }
    }
}
