using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Weapons;
using SulfurVR.Input;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Cue = SulfurVR.Hands.RosaryFeedback.Cue;

namespace SulfurVR.Hands
{
    // The weapon rosary (design notes "Lore": a priest's rosary; mock-up board 3), Half-Life: Alyx style, on the weapon
    // hand (fifth headset test: weapons are changed with the weapon hand, with a movement, seeing what is taken):
    // - put away, it is a bracelet of beads with a small cross on the weapon wrist (RosaryBracelet);
    // - push the turning stick up and hold it: the beads unroll from the wrist into five gold medallions in an arc
    //   above the hand, from 9 to 3 o'clock, about 18 cm around where the hand was: 1-2 the weapons, 3-5 the gadgets
    //   (grenades, knives, items), as the game's slots, each showing its item and turned toward the eyes; a cross in
    //   the middle cancels. The medallion of the item in hand wears a halo; an empty one is tarnished, smaller and set
    //   back, so the eye skips it;
    // - move the hand toward one: it grows and leans toward the hand, a plaque above it gives the item's name and
    //   ammo, and the controller ticks (firmer for a weapon) with a hover sound rising in pitch from 1 to 5;
    // - let go of the stick: the item is in the hand at once; its medallion flies into the palm and flashes gold, with
    //   a clack in the controller and a click (the game then plays the weapon's own draw sound), and the rest rolls
    //   back onto the wrist (the amulet's landing on the other hand is the model);
    // - let go over an empty medallion: it shakes "no" with a double buzz; over the cross or below the arc: cancel;
    // - a quick push without moving the hand takes the previous weapon back (the game's "last used").
    // Opening never delays a switch: the item is taken the moment the stick is let go, the animations only follow.
    // Turning is held while the stick is up. Sounds and vibrations: RosaryFeedback.
    [DefaultExecutionOrder(10020)]
    internal sealed class Rosary : MonoBehaviour
    {
        public static Rosary Instance { get; private set; }
        /// <summary>The rosary is open (the turning stick belongs to it).</summary>
        public static bool Open => Instance != null && Instance.open;
        /// <summary>The rosary is out: open, or rolling back onto the wrist (and the taken medallion flying into the palm,
        /// its flash).</summary>
        public static bool Out => Instance != null && (Instance.open || Instance.closing);

        private static readonly InventorySlot[] Slots =
            { InventorySlot.Weapon0, InventorySlot.Weapon1, InventorySlot.Gadget0, InventorySlot.Gadget1, InventorySlot.Gadget2 };
        private static readonly float[] Angles = { -90f, -45f, 0f, 45f, 90f }; // from 12 o'clock, clockwise

        private const float Radius = 1.85f;       // in hand lengths (about 18 cm)
        private const float Size = 1.3f;          // medallions 7 cm wide (fifth headset test: a little too small at 5.5 cm)
        private const float QuickFlick = 0.35f;   // seconds: a push shorter than this, hand still, = last weapon
        // Forgiving selection, in hand lengths from the cross and degrees around it: a dead zone round the cross (in at
        // 5.5 cm, out at 3.8 cm), a medallion caught within 38 degrees of its direction and kept up to 50, and a
        // neighbour must be 10 degrees nearer to take over, so the choice never flickers on a border.
        private const float EnterR = 0.55f, LeaveR = 0.38f, EnterAngle = 38f, LeaveAngle = 50f, Sticky = 10f;
        private const float FlyTime = 0.13f, FlashTime = 0.45f, ShakeTime = 0.28f;
        private static float animSpeed = 1f;       // test hook (rosary slow <x>)

        private bool open, armed = true, closing;
        private bool home = true;                  // everything back on the wrist (the bracelet shows)
        private float openedAt, len = 0.098f;
        private int hover = -2;                    // -1 the cross (cancel), -2 nothing yet
        private float maxReach;
        private Vector3 localCenter;               // the rosary's centre in the VR play space (it moves and turns with the hands)
        private Quaternion localRot;
        private int current = -1;                  // the medallion of the item in hand when it opened (its halo)
        private int taken = -1, denied = -1;       // what the release did (the flight to the palm, the "no" shake)
        private float takenT, flash, shakeT, holdUntil;
        private Vector3 takenFrom;
        private float takenScale;
        private float crossP, crossV;

        private Transform root, cross, glow, halo, flashQuad;
        private readonly Medallion[] medallions = new Medallion[5];
        private readonly LineRenderer[] strands = new LineRenderer[5];
        private Material gold, teal, tealLit, tealDark, tarnished, glowMat, haloMat, flashMat, metal;
        private bool built;
        private float nextBuild;
        private float tagTop = 0.46f;              // the medallion's top (its digit tag), in medallion units
        private int meshLayer = -1;
        private readonly List<GameObject> meshParts = new List<GameObject>();
        private RosaryBracelet bracelet;

        // The plaque over the hovered medallion: the item's name, its ammo or count.
        private RectTransform plaque, plaqueBorder, plaqueBack;
        private CanvasGroup plaqueGroup;
        private TextMeshProUGUI plaqueName, plaqueDetail;
        private int plaqueFor = -3;
        private float plaquePop;
        private const float NameSize = 118f, DetailSize = 90f, NameLine = 140f, DetailLine = 105f;

        // A weapon's rank (flat: "Rank N" and its bar over the selected weapon's slot only): over the weapon medallion
        // pointed at, else over the medallion of the weapon in hand; one at a time.
        private UI.RankTag rankTag;
        private int rankFor = -1;
        private float rankLift, rankX, rankPop;

        private sealed class Medallion
        {
            public Transform T;
            public Image Icon, Backing;
            public TMP_Text Digit;     // drawn digit (no Blender digits)
            public Renderer DigitMesh; // Blender digit
            public Renderer Face;
            public readonly List<Renderer> Metal = new List<Renderer>(); // the frame and its tag
            public InventoryItem Item;
            public string Name, Detail;
            public bool Warn;          // the detail in red: broken, or an empty magazine
            public float P, PV;        // unrolled: 0 on the wrist, 1 on the arc (springs a little past)
            public float Grow, GrowV;  // hovered
        }

        private const float M = 1f / 0.098f;                                   // metres to hand lengths
        private static readonly Quaternion Flip = Quaternion.Euler(0f, 180f, 0f); // a model's front (+Z) toward the viewer (-Z)
        private Material palette, dim;
        private readonly Transform[][] beads = new Transform[5][];
        private float beadStep;

        private void Awake()
        {
            Instance = this;
            var go = new GameObject("SulfurVR Rosary");
            DontDestroyOnLoad(go);
            root = go.transform;
            go.SetActive(false);
            // rosary: its state; rosary deny <n>: a release over medallion n as if empty; rosary slow <x>: the
            // animations at x speed (captures of a flight or a flash, which last less than the commands' polling);
            // rosary slow [pause|resume|game <x>]: the slow motion of time while it is open (RosarySlow).
            Dev.DevCommands.Register("rosary", a =>
            {
                if (a.Length >= 2 && a[0] == "deny") return TestDeny(int.Parse(a[1]) - 1);
                if (a.Length >= 1 && a[0] == "slow" && (a.Length == 1 || char.IsLetter(a[1][0]))) return RosarySlow.Command(a);
                if (a.Length >= 2 && a[0] == "slow") { animSpeed = Mathf.Clamp(float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture), 0.02f, 1f); return "animations at " + animSpeed + "x"; }
                return Info();
            });
            Dev.DevCommands.Register("rosarybracelet", a => { RosaryBracelet.Enabled = a.Length == 0 || a[0] != "off"; return "bracelet " + RosaryBracelet.Enabled; });
            Dev.DevCommands.Register("rosarycue", a =>
            {
                var cue = (Cue)System.Enum.Parse(typeof(Cue), a[0], true);
                Vector3 at = HandRig.WeaponPalm(out Vector3 palm, out _, out _, out _) ? palm : VR.HeadRig.HeadWorldPosition;
                RosaryFeedback.Play(cue, at, a.Length > 1 ? int.Parse(a[1]) - 1 : -1);
                return "cue " + cue;
            });
        }

        // ---- The inventory: the game numbers its three gadget slots 3, 4, 5 but not its two weapon slots; in VR they
        // get their 1 and 2, so the five medallions of the rosary are the five numbered slots of the character
        // (fifth headset test: how do I put things in the rosary?).
        private float nextLabel;
        private void Update()
        {
            RosarySlow.Tick(); // first, and before the VR check: VR turned off (or a failing tick below) still gives time back
            try { RosaryFeedback.Tick(); } catch (System.Exception e) { Plugin.Log.LogWarning("Rosary feedback: " + e.Message); }
            if (!VR.XRBoot.Active) return;
            // Built as soon as the hands are, so the bracelet is on the wrist before the rosary is ever opened.
            if (!built && Time.unscaledTime >= nextBuild) TryBuild();
            if (Time.unscaledTime < nextLabel) return;
            nextLabel = Time.unscaledTime + 1f;
            try { LabelWeaponSlots(); } catch (System.Exception e) { nextLabel = Time.unscaledTime + 30f; Plugin.Log.LogWarning("Weapon slot numbers: " + e.Message); }
        }

        private static void LabelWeaponSlots()
        {
            var doll = StaticInstance<UIManager>.Instance?.Paperdoll;
            if (doll == null || !doll.isActiveAndEnabled) return;
            var gadget = doll.GetSlot(InventorySlot.Gadget0);
            TMP_Text model = null;
            if (gadget != null)
                foreach (var t in gadget.GetComponentsInChildren<TMP_Text>(true))
                    if (t.text != null && t.text.Trim() == "3") { model = t; break; }
            for (int i = 0; i < 2; i++)
            {
                var slot = doll.GetSlot(i == 0 ? InventorySlot.Weapon0 : InventorySlot.Weapon1);
                if (slot == null || slot.transform.Find("SulfurVR Slot Number") != null) continue;
                TMP_Text label;
                if (model != null)
                {
                    label = Object.Instantiate(model, slot.transform, false);
                    var src = (RectTransform)model.transform; var dst = (RectTransform)label.transform;
                    dst.anchorMin = src.anchorMin; dst.anchorMax = src.anchorMax; dst.pivot = src.pivot;
                    dst.anchoredPosition = src.anchoredPosition; dst.sizeDelta = src.sizeDelta;
                }
                else
                {
                    var go = new GameObject("label", typeof(RectTransform)) { layer = slot.gameObject.layer };
                    var rt = (RectTransform)go.transform;
                    rt.SetParent(slot.transform, false);
                    rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 0f);
                    rt.anchoredPosition = new Vector2(-6f, 4f);
                    rt.sizeDelta = new Vector2(40f, 30f);
                    label = go.AddComponent<TextMeshProUGUI>();
                    if (UI.BodyHud.GameFont != null) label.font = UI.BodyHud.GameFont;
                    label.fontSize = 18f;
                    label.alignment = TextAlignmentOptions.BottomRight;
                    label.color = new Color(0.8f, 0.62f, 0.32f, 1f);
                }
                label.name = "SulfurVR Slot Number";
                label.text = (i + 1).ToString();
                label.raycastTarget = false;
                label.transform.SetAsLastSibling();
                Plugin.Log.LogInfo($"Inventory: weapon slot {i + 1} numbered{(model != null ? " like the gadget slots" : "")}.");
            }
        }

        // ---- Input, from the virtual gamepad's feed (once per frame, before the game reads its actions)

        /// <summary>The weapon hand's stick this frame; true while the rosary holds it (no turning then).</summary>
        public bool Tick(Vector2 stick, bool simUp)
        {
            bool can = CanOpen();
            bool up = can && ((stick.y > 0.65f && Mathf.Abs(stick.x) < 0.6f) || SteamVRInput.Wheel.Down || simUp);
            if (!open)
            {
                if (up && armed) Begin();
                if (stick.y < 0.3f && !SteamVRInput.Wheel.Down && !simUp) armed = true;
                return stick.y > 0.5f; // a push on its way up does not turn
            }
            if (!can) { Trace("closed: no longer possible"); Close(false); return false; }
            if (stick.y < 0.4f && !SteamVRInput.Wheel.Down && !simUp) { if (Dev.TestMode.Active) Trace($"released (stick {stick.y:F2})"); Release(); return false; }
            return true;
        }

        private static bool CanOpen()
        {
            var gm = StaticInstance<GameManager>.Instance;
            var p = gm != null ? gm.PlayerScript : null;
            return VR.XRBoot.Active && p != null && p.equipmentManager != null && gm.PlayerUnit != null
                   && gm.PlayerUnit.UnitState != UnitState.Dead && gm.gameState == GameState.Running
                   && !VR.Cinema.Active && !UI.VRMenu.Open;
        }

        private void Begin()
        {
            armed = false;
            if (!HandRig.WeaponPalm(out Vector3 palm, out _, out _, out len)) return;
            if (!built) TryBuild();
            if (!built) return;
            var em = StaticInstance<GameManager>.Instance.PlayerScript.equipmentManager;
            TMP_FontAsset font = UI.BodyHud.GameFont;
            current = -1;
            for (int i = 0; i < Slots.Length; i++)
            {
                InventoryItem item = null;
                try { item = em.GetItemAtSlot(Slots[i]); } catch { }
                var m = medallions[i];
                m.Item = item;
                Describe(em, item, out m.Name, out m.Detail, out m.Warn);
                bool empty = item == null, inHand = !empty && em.CurrentInventorySlot == Slots[i];
                if (inHand) current = i;
                Sprite art = !empty && item.itemDefinition != null ? item.itemDefinition.artwork : null;
                m.Icon.sprite = art;
                m.Icon.enabled = art != null;
                m.Backing.enabled = !empty; // an empty medallion shows its dark face: nothing in it
                if (m.Digit != null)
                {
                    m.Digit.color = !empty ? new Color(1f, 0.82f, 0.45f, 1f) : new Color(0.55f, 0.5f, 0.42f, 0.8f);
                    if (font != null && m.Digit.font != font) m.Digit.font = font;
                }
                if (m.DigitMesh != null) m.DigitMesh.sharedMaterial = !empty ? palette : dim;
                foreach (var r in m.Metal) r.sharedMaterial = empty ? tarnished : metal;
                if (m.Face != null) m.Face.sharedMaterial = inHand ? tealLit : empty ? tealDark : teal;
                if (!closing) { m.P = m.PV = 0f; }   // opened again while rolling back: they turn round from where they are
                m.Grow = m.GrowV = 0f;
            }
            if (!closing) crossP = crossV = 0f;
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Vector3 fwd = palm - head;
            if (fwd.sqrMagnitude < 1e-4f) fwd = VR.HeadRig.HeadWorldRotation * Vector3.forward;
            Quaternion rot = Quaternion.LookRotation(fwd.normalized, Vector3.up);
            // Kept in the frame the hands are tracked in (the play space in the world): the body's own transform
            // can turn apart from the view, which threw the hand off the medallions (null-headset test).
            Quaternion inv = Quaternion.Inverse(VR.HeadRig.AnchorYaw);
            localCenter = inv * (palm - VR.HeadRig.AnchorPosition);
            localRot = inv * rot;
            open = true; closing = false; home = false;
            taken = denied = -1; flash = 0f; holdUntil = 0f;
            openedAt = Time.unscaledTime;
            hover = -2; maxReach = 0f; plaqueFor = -3;
            root.gameObject.SetActive(true);
            RosaryFeedback.Play(Cue.Open, palm);
            if (Dev.TestMode.Active) Trace($"opened at {palm:F2}, hand length {len:F3}, in hand {(current >= 0 ? (current + 1).ToString() : "-")}");
        }

        // Always closes, even if the game throws while switching (else the release would run again every frame).
        private void Release()
        {
            try { Choose(); }
            catch (System.Exception e) { Plugin.Log.LogWarning("Rosary: the release failed: " + e); }
            finally { Close(true); }
        }

        private void Choose()
        {
            var em = StaticInstance<GameManager>.Instance?.PlayerScript?.equipmentManager;
            bool quick = Time.unscaledTime - openedAt < QuickFlick && maxReach < 0.45f;
            Vector3 at = HandRig.WeaponPalm(out Vector3 palm, out _, out _, out _) ? palm : root.position;
            if (em != null && hover >= 0)
            {
                var m = medallions[hover];
                InventorySlot slot = Slots[hover];
                if (m.Item == null)
                {
                    Deny(hover, at);
                    Plugin.Log.LogInfo($"Rosary: slot {hover + 1} ({slot}) is empty.");
                }
                else
                {
                    // Not "navigated directly to": with a mouse and keyboard last used, the game would then eat a
                    // consumable at once instead of selecting it.
                    if (em.CurrentInventorySlot != slot) em.ChangeWeapon(slot, false, false);
                    if (em.CurrentInventorySlot == slot)
                    {
                        Take(hover, at, false);
                        // A consumable is selected, not drawn (the last holdable stays put away): it has no draw sound.
                        if (em.SelectedConsumable != null || !(em.CurrentHoldable is Weapon)) RosaryFeedback.ItemSound(m.Item);
                        Plugin.Log.LogInfo($"Rosary: slot {hover + 1} ({slot}) taken, {m.Item.itemDefinition?.displayName}.");
                    }
                    else
                    {
                        // The game refused (switching is locked for a moment, or the item cannot be held).
                        Deny(hover, at);
                        Plugin.Log.LogInfo($"Rosary: slot {hover + 1} ({slot}) refused by the game (in hand: {em.CurrentInventorySlot}).");
                    }
                }
            }
            else if (em != null && quick && hover < 0)
            {
                InventorySlot before = em.CurrentInventorySlot;
                em.SelectLastUsedWeapon();
                int now = System.Array.IndexOf(Slots, em.CurrentInventorySlot);
                if (em.CurrentInventorySlot != before && now >= 0) Take(now, at, true);
                else if (em.CurrentInventorySlot != before) RosaryFeedback.Play(Cue.Quick, at);
                else RosaryFeedback.Play(Cue.Denied, at); // nothing to go back to, or the game refused: "no", as on a medallion
                Plugin.Log.LogInfo($"Rosary: quick push, last used weapon ({before} -> {em.CurrentInventorySlot}).");
            }
            else
            {
                RosaryFeedback.Play(Cue.Cancel, at);
                Trace("cancelled");
            }
        }

        // The medallion taken flies from where it is into the palm, where it flashes.
        private void Take(int i, Vector3 at, bool quick)
        {
            var m = medallions[i];
            taken = i; takenT = 0f;
            takenFrom = m.T.localPosition;
            // A quick push leaves no time to unroll: the medallion still gets a size, so the flight shows.
            takenScale = Mathf.Max(m.T.localScale.x, 0.6f * Size);
            RosaryFeedback.Play(quick ? Cue.Quick : Cue.Take, at, i);
        }

        // Nothing to take there: the medallion shakes "no" before the rosary rolls back.
        private void Deny(int i, Vector3 at)
        {
            denied = i; shakeT = 0f;
            holdUntil = Time.unscaledTime + ShakeTime / animSpeed;
            RosaryFeedback.Play(Cue.Denied, at, i);
        }

        private void Close(bool animate)
        {
            open = false;
            closing = animate;
            if (!animate) { root.gameObject.SetActive(false); home = true; bracelet?.RollIn(); }
        }

        // Test hook (rosary deny <n>): a release over medallion n as if it were empty.
        private string TestDeny(int i)
        {
            if (!open) throw new System.Exception("the rosary is not open");
            Vector3 at = HandRig.WeaponPalm(out Vector3 palm, out _, out _, out _) ? palm : root.position;
            Deny(Mathf.Clamp(i, 0, 4), at);
            Close(true);
            return "denied on medallion " + (Mathf.Clamp(i, 0, 4) + 1);
        }

        // ---- What a medallion holds: the item's name in the game's language, its magazine or its count.

        // A game update that renames a member DescribeItem reads makes the whole method fail to load, before its own try:
        // caught here, so the wheel still opens (game 1.1 changed instancedItems and the wheel never opened).
        private static bool describeFailed;
        private static void Describe(EquipmentManager em, InventoryItem item, out string name, out string detail, out bool warn)
        {
            try { DescribeItem(em, item, out name, out detail, out warn); }
            catch (System.Exception e)
            {
                if (!describeFailed) { describeFailed = true; Plugin.Log.LogError("[rosary] cannot read the slots: " + e); }
                name = item == null ? "Empty" : item.itemDefinition != null ? item.itemDefinition.displayName : "?"; detail = null; warn = false;
            }
        }

        private static void DescribeItem(EquipmentManager em, InventoryItem item, out string name, out string detail, out bool warn)
        {
            name = null; detail = null; warn = false;
            if (item == null) { name = GameText("ItemDescriptions/Label_EmptySlot", "Empty"); return; }
            try
            {
                var def = item.itemDefinition;
                name = def != null ? def.LocalizedDisplayName : item.name;
                Weapon w = null;
                if (em.instancedItems.TryGetValue(item, out var held) && held != null) w = held as Weapon;  // game 1.1: Holdable, was GameObject
                if (item.IsBroken) { detail = GameText("ItemDescriptions/ItemDurability_Broken", "Broken"); warn = true; }
                else if (w != null && !w.IsMelee && w.iAmmoMax > 1) { detail = $"{w.iAmmoCurrent} / {w.iAmmoMax}"; warn = w.iAmmoCurrent <= 0; }
                else if (item.quantity > 1) detail = "x" + item.quantity;
            }
            catch (System.Exception e) { Trace("describe: " + e.Message); }
            if (string.IsNullOrEmpty(name)) name = "?";
        }

        // A term of the game's own translations (its item tooltips say "Empty slot" and "Broken"), in the player's
        // language; through reflection, so the mod needs no reference to the localisation package.
        private static System.Reflection.MethodInfo translate;
        private static bool translateTried;
        private static string GameText(string term, string fallback)
        {
            try
            {
                if (!translateTried)
                {
                    translateTried = true;
                    var type = System.Type.GetType("I2.Loc.LocalizationManager, I2AsmDef");
                    if (type != null)
                        foreach (var m in type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                        {
                            var ps = m.GetParameters();
                            if (m.Name == "GetTranslation" && ps.Length >= 1 && ps[0].ParameterType == typeof(string)) { translate = m; break; }
                        }
                    if (translate == null) Plugin.Log.LogWarning("Rosary: the game's translations were not found; English labels.");
                }
                if (translate == null) return fallback;
                var pars = translate.GetParameters();
                var args = new object[pars.Length];
                args[0] = term;
                for (int i = 1; i < pars.Length; i++) args[i] = pars[i].HasDefaultValue ? pars[i].DefaultValue : null;
                string s = translate.Invoke(null, args) as string;
                return string.IsNullOrEmpty(s) || s == term ? fallback : s;
            }
            catch { return fallback; }
        }

        // ---- The hand on the arc: which medallion (forgiving, see the constants)

        private int Pick(Vector2 flat)
        {
            float r = flat.magnitude;
            bool held = hover >= 0;
            if (r < (held ? LeaveR : EnterR)) return hover == -2 ? -2 : -1;
            float ang = Mathf.Atan2(flat.x, flat.y) * Mathf.Rad2Deg; // 0 at 12 o'clock, + clockwise
            int best = -1;
            float dBest = 999f;
            for (int i = 0; i < Angles.Length; i++)
            {
                float d = Mathf.Abs(Mathf.DeltaAngle(ang, Angles[i]));
                if (d < dBest) { dBest = d; best = i; }
            }
            if (held)
            {
                float dHeld = Mathf.Abs(Mathf.DeltaAngle(ang, Angles[hover]));
                if (dHeld <= LeaveAngle && dHeld < dBest + Sticky) return hover;
            }
            if (dBest <= EnterAngle) return best;
            return hover == -2 ? -2 : -1; // below the arc: nothing (cancel)
        }

        private void Hover(int now, Vector3 at)
        {
            if (now == hover) return;
            int was = hover;
            hover = now;
            if (now >= 0)
            {
                var m = medallions[now];
                RosaryFeedback.Play(m.Item == null ? Cue.HoverEmpty : now < 2 ? Cue.HoverWeapon : Cue.HoverGadget, at, now);
            }
            else if (was >= 0) RosaryFeedback.Play(Cue.HoverCross, at);
        }

        // ---- Placement, after the hand rig

        private void LateUpdate()
        {
            // The stick is only read in gameplay (not in menus, the inventory, dialogues, loading or SteamVR's
            // dashboard): leaving it must put the rosary away here, or it would keep hovering over the menus and take
            // a slot of a changed inventory on the way back.
            if (open && !CanOpen()) { Trace("closed: no longer possible"); Close(false); }
            // A long frame (a shader compiled on the first draw of the weapon taken) must not throw the springs.
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f) * animSpeed;
            bool rosaryOut = open || closing;
            if (built)
            {
                SyncLayer();
                bracelet?.Place(home && BraceletWanted(), meshLayer, dt);
            }
            if (!rosaryOut) return;
            if (!built) { open = closing = false; root.gameObject.SetActive(false); return; }

            Vector3 center = VR.HeadRig.AnchorPosition + VR.HeadRig.AnchorYaw * localCenter;
            Quaternion rot = VR.HeadRig.AnchorYaw * localRot;
            root.SetPositionAndRotation(center, rot);
            root.localScale = Vector3.one * len;
            Quaternion inv = Quaternion.Inverse(rot);
            Vector3 Local(Vector3 w) => inv * (w - center) / len;

            // The hand in the rosary's frame (hand lengths): the palm, the wrist the beads come from, the eyes.
            bool hand = HandRig.WeaponPalm(out Vector3 palm, out Vector3 f, out Vector3 n, out _);
            Vector3 palmL = hand ? Local(palm) : Vector3.zero;
            Vector3 wristL = hand ? Local(palm - f * (0.55f * len) + n * (0.15f * len)) : Vector3.zero;
            Vector3 eyeL = Local(VR.HeadRig.HeadWorldPosition);

            if (open && hand)
            {
                var flat = new Vector2(palmL.x, palmL.y);
                maxReach = Mathf.Max(maxReach, flat.magnitude);
                if (Dev.TestMode.Active && Time.unscaledTime >= nextTrace) { nextTrace = Time.unscaledTime + 0.5f; Trace($"hand at {flat.x:F2},{flat.y:F2} hand lengths, hover {hover}"); }
                Hover(Pick(flat), palm);
            }

            // What the release started.
            if (taken >= 0 && takenT < 1f)
            {
                takenT = Mathf.MoveTowards(takenT, 1f, dt / FlyTime);
                if (takenT >= 1f) flash = 1f; // arrived in the palm
            }
            else if (flash > 0f) flash = Mathf.MoveTowards(flash, 0f, dt / FlashTime);
            if (denied >= 0) shakeT = Mathf.MoveTowards(shakeT, 1f, dt / ShakeTime);
            bool unrolled = open || Time.unscaledTime < holdUntil;
            float since = (Time.unscaledTime - openedAt) * animSpeed;

            // The cross first, then the medallions from the middle outward, each on a spring: a little past the arc
            // and back when unrolling, straight back to the wrist when rolling in.
            Spring(ref crossP, ref crossV, unrolled ? 1f : 0f, unrolled ? 22f : 30f, unrolled ? 0.62f : 1f, dt);
            Vector3 crossPos = Vector3.LerpUnclamped(wristL, Vector3.zero, crossP);
            cross.localPosition = crossPos;
            cross.localRotation = Face(crossPos, eyeL);
            cross.localScale = Vector3.one * (Size * Mathf.Max(0f, crossP) * (open && hover == -1 ? 1.25f : 1f));

            bool any = crossP > 0.001f;
            for (int i = 0; i < medallions.Length; i++)
            {
                var m = medallions[i];
                bool empty = m.Item == null;
                float delay = Mathf.Abs(i - 2) * 0.025f;
                Spring(ref m.P, ref m.PV, unrolled && since >= delay ? 1f : 0f, unrolled ? 22f : 30f, unrolled ? 0.62f : 1f, dt);
                Spring(ref m.Grow, ref m.GrowV, open && hover == i ? 1f : 0f, 34f, 0.45f, dt);

                float a = Angles[i] * Mathf.Deg2Rad;
                Vector3 arc = new Vector3(Mathf.Sin(a), Mathf.Cos(a), 0f) * Radius;
                if (empty) arc += Vector3.forward * 0.12f;  // set back: the eye skips it
                // Magnetism: the hovered medallion leans a little toward the hand.
                if (open && hover == i && hand) arc += Vector3.ClampMagnitude(new Vector3(palmL.x - arc.x, palmL.y - arc.y, 0f) * 0.15f, 0.3f);
                Vector3 pos = Vector3.LerpUnclamped(wristL, arc, m.P) + Vector3.back * (0.12f * m.Grow);
                float scale = Size * Mathf.Max(0f, m.P) * (empty ? 0.82f : 1f) * (1f + (empty ? 0.1f : 0.28f) * m.Grow)
                              * (open && hover >= 0 && hover != i ? 0.92f : 1f);
                if (i == taken)
                {
                    float t = takenT * takenT; // speeding up into the hand
                    pos = Vector3.Lerp(takenFrom, palmL, t);
                    scale = takenT >= 1f ? 0f : takenScale * (1f - 0.6f * t);
                }
                if (i == denied && shakeT < 1f) pos += Vector3.right * (Mathf.Sin(shakeT * Mathf.PI * 6f) * (1f - shakeT) * 0.14f);
                bool on = scale > 0.002f;
                if (m.T.gameObject.activeSelf != on) m.T.gameObject.SetActive(on);
                m.T.localPosition = pos;
                m.T.localRotation = Face(pos, eyeL);
                m.T.localScale = Vector3.one * Mathf.Max(scale, 0.001f);
                any |= on || m.P > 0.001f;

                // The strand of beads from the cross to the medallion's foot (it follows the one taken into the palm).
                Vector3 to = on ? pos + m.T.localRotation * Vector3.down * (0.32f * scale) : crossPos;
                if (beads[i] != null) Thread(beads[i], crossPos, to);
                else
                {
                    var lr = strands[i];
                    lr.SetPosition(0, root.TransformPoint(crossPos));
                    lr.SetPosition(1, root.TransformPoint(to));
                    lr.startWidth = lr.endWidth = 0.022f * len;
                    lr.enabled = (to - crossPos).sqrMagnitude > 0.01f;
                }
            }

            PlaceGlow();
            PlaceHalo();
            PlaceFlash(palmL, eyeL);
            PlacePlaque(eyeL, dt);
            PlaceRank(eyeL, dt);

            // Back on the wrist: the bracelet comes back bead by bead (the flash may still be fading in the palm).
            if (!open && !unrolled && !any && !home)
            {
                home = true;
                bracelet?.RollIn();
                Trace("rolled back onto the wrist");
            }
            if (home && flash <= 0f && (taken < 0 || takenT >= 1f))
            {
                closing = false;
                root.gameObject.SetActive(false);
            }
        }

        // The hovered medallion glows (warm when it holds something, grey when empty); the one taken glows bright
        // on its way to the palm.
        private void PlaceGlow()
        {
            int g = taken >= 0 && takenT < 1f ? taken : open ? hover : -1;
            bool on = g >= 0 && medallions[g].T.gameObject.activeSelf;
            if (glow.gameObject.activeSelf != on) glow.gameObject.SetActive(on);
            if (!on) return;
            var m = medallions[g];
            glow.localPosition = m.T.localPosition + m.T.localRotation * Vector3.forward * 0.05f;
            glow.localRotation = m.T.localRotation;
            glow.localScale = Vector3.one * ((g == taken ? 1.5f : 1.25f) * m.T.localScale.x);
            glowMat.color = g == taken ? new Color(1f, 0.85f, 0.45f, 0.85f)
                          : m.Item != null ? new Color(1f, 0.8f, 0.4f, 0.55f) : new Color(0.6f, 0.6f, 0.6f, 0.2f);
        }

        // A halo behind the medallion of the item in hand, breathing slowly like the charged amulet.
        private void PlaceHalo()
        {
            bool on = current >= 0 && current != taken && medallions[current].T.gameObject.activeSelf && medallions[current].P > 0.2f;
            if (halo.gameObject.activeSelf != on) halo.gameObject.SetActive(on);
            if (!on) return;
            var m = medallions[current];
            halo.localPosition = m.T.localPosition + m.T.localRotation * Vector3.forward * 0.04f;
            halo.localRotation = m.T.localRotation;
            halo.localScale = Vector3.one * m.T.localScale.x;
            float breathe = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 2.2f);
            haloMat.color = new Color(1f, 0.78f, 0.35f, 0.55f + 0.2f * breathe);
        }

        // The gold flash in the palm when the medallion lands (as the amulet's on the other hand), following the hand.
        private void PlaceFlash(Vector3 palmL, Vector3 eyeL)
        {
            bool on = flash > 0f;
            if (flashQuad.gameObject.activeSelf != on) flashQuad.gameObject.SetActive(on);
            if (!on) return;
            Vector3 toEye = (eyeL - palmL).normalized;
            Vector3 pos = palmL + toEye * 0.25f;
            flashQuad.localPosition = pos;
            flashQuad.localRotation = Face(pos, eyeL);
            flashQuad.localScale = Vector3.one * (1.1f + 1.3f * (1f - flash));
            flashMat.color = new Color(1f, 0.82f, 0.4f, 0.8f * flash);
        }

        // Above the hovered medallion, its top edge clear of the neighbours: the end ones lean outward.
        private void PlacePlaque(Vector3 eyeL, float dt)
        {
            int pf = open ? hover : -1;
            bool on = pf >= 0 && medallions[pf].T.gameObject.activeSelf;
            if (plaque.gameObject.activeSelf != on) plaque.gameObject.SetActive(on);
            if (pf != plaqueFor)
            {
                plaqueFor = pf;
                if (pf >= 0)
                {
                    FillPlaque(medallions[pf]); // once active: the text measures itself
                    plaque.pivot = new Vector2(0.5f - 0.45f * Mathf.Sin(Angles[pf] * Mathf.Deg2Rad), 0f);
                    plaquePop = 0f;
                    plaqueGroup.alpha = 0f;
                }
            }
            if (!on) return;
            var m = medallions[pf];
            if (plaquePop < 1f)
            {
                plaquePop = Mathf.MoveTowards(plaquePop, 1f, dt / 0.08f);
                plaqueGroup.alpha = plaquePop;
            }
            Vector3 up = m.T.localRotation * Vector3.up;
            Vector3 pos = m.T.localPosition + up * (tagTop * m.T.localScale.y + 0.05f) + Vector3.back * 0.1f;
            plaque.localPosition = pos;
            plaque.localRotation = Face(pos, eyeL);
            plaque.localScale = Vector3.one * (0.001f * (0.85f + 0.15f * plaquePop));
        }

        // The rank tag, while the rosary is open on the wrist HUD setting (on the floating panel the game's own weapon
        // slots show the ranks: nothing twice): over the weapon medallion pointed at (its plaque under it), else over the
        // medallion of the weapon in hand (dimmed while a gadget or an empty medallion is pointed at). Only a weapon slot
        // the game gives a rank to, once its medallion has unrolled. It pops in on the medallion it moves to.
        private void PlaceRank(Vector3 eyeL, float dt)
        {
            if (rankTag == null) return;
            var hud = UI.BodyHud.Hud;
            int t = -1;
            if (open && hud != null && VRConfig.Hud.Value == HudMode.Wrist)
            {
                if (RankOn(hover, hud)) t = hover;
                else if (RankOn(current, hud)) t = current;
            }
            bool on = t >= 0;
            if (rankTag.Root.gameObject.activeSelf != on) rankTag.Root.gameObject.SetActive(on);
            if (t != rankFor)
            {
                rankFor = t;
                rankLift = -1f;
                rankPop = 0f;
                if (on) Trace($"rank \"{rankTag.Text}\" ({rankTag.Fill:0.00} toward the next) over medallion {t + 1}{(t == hover ? " (pointed at)" : " (in hand)")}");
            }
            if (!on) return;
            var m = medallions[t];
            float lift = tagTop * m.T.localScale.y + 0.05f, x = 0f;
            if (plaqueFor == t && plaque.gameObject.activeSelf)
            {
                // Above its plaque, in line with it (the plaque leans outward at the ends of the arc).
                lift += plaque.sizeDelta.y * plaque.localScale.y + 0.03f;
                x = (0.5f - plaque.pivot.x) * plaque.sizeDelta.x * plaque.localScale.x;
            }
            if (rankLift < 0f) { rankLift = lift; rankX = x; }
            else
            {
                float k = 1f - Mathf.Exp(-dt / 0.05f);
                rankLift = Mathf.Lerp(rankLift, lift, k);
                rankX = Mathf.Lerp(rankX, x, k);
            }
            rankPop = Mathf.MoveTowards(rankPop, 1f, dt / 0.08f);
            Vector3 up = m.T.localRotation * Vector3.up, right = m.T.localRotation * Vector3.right;
            Vector3 pos = m.T.localPosition + up * (rankLift + UI.RankTag.H * 0.0005f) + right * rankX + Vector3.back * 0.1f;
            rankTag.Root.localPosition = pos;
            rankTag.Root.localRotation = Face(pos, eyeL);
            rankTag.Root.localScale = Vector3.one * (0.001f * (0.85f + 0.15f * rankPop));
            rankTag.Alpha = rankPop * Mathf.InverseLerp(0.5f, 0.9f, m.P) * (hover >= 0 && hover != t ? 0.55f : 1f);
        }

        // Medallion i shows a rank: a weapon slot holding a weapon the game ranks, unrolled, not the one taken.
        private bool RankOn(int i, PerfectRandom.Sulfur.Gameplay.PlayerHUD hud)
        {
            if (i != 0 && i != 1 || i == taken) return false;
            var m = medallions[i];
            return m.Item != null && m.T.gameObject.activeSelf && m.P > 0.5f && rankTag.Refresh(i == 0 ? hud.weaponSlot0 : hud.weaponSlot1);
        }

        private void FillPlaque(Medallion m)
        {
            TMP_FontAsset font = UI.BodyHud.GameFont;
            if (font != null && plaqueName.font != font) { plaqueName.font = font; plaqueDetail.font = font; }
            bool empty = m.Item == null;
            plaqueName.text = m.Name ?? "";
            plaqueName.color = empty ? new Color(0.62f, 0.6f, 0.56f, 1f) : new Color(1f, 0.82f, 0.45f, 1f);
            bool detail = !string.IsNullOrEmpty(m.Detail);
            plaqueDetail.gameObject.SetActive(detail);
            plaqueDetail.text = m.Detail ?? "";
            plaqueDetail.color = m.Warn ? new Color(0.95f, 0.42f, 0.32f, 1f) : new Color(0.93f, 0.89f, 0.8f, 1f);
            float w = 300f;
            try
            {
                w = Mathf.Max(w, plaqueName.GetPreferredValues(plaqueName.text).x);
                if (detail) w = Mathf.Max(w, plaqueDetail.GetPreferredValues(plaqueDetail.text).x);
            }
            catch { w = 900f; }
            w = Mathf.Min(w + 110f, 2400f);
            float h = 50f + NameLine + (detail ? DetailLine : 0f);
            plaque.sizeDelta = new Vector2(w, h);
            plaqueBorder.sizeDelta = new Vector2(w, h);
            plaqueBack.sizeDelta = new Vector2(w - 16f, h - 16f);
            float top = h * 0.5f - 25f;
            plaqueName.rectTransform.anchoredPosition = new Vector2(0f, top - NameLine * 0.5f);
            plaqueName.rectTransform.sizeDelta = new Vector2(w, NameLine);
            plaqueDetail.rectTransform.anchoredPosition = new Vector2(0f, top - NameLine - DetailLine * 0.5f + 8f);
            plaqueDetail.rectTransform.sizeDelta = new Vector2(w, DetailLine);
            if (Dev.TestMode.Active) Trace($"plaque \"{plaqueName.text}\"{(detail ? $" \"{plaqueDetail.text}\"" : "")}, {w / 1000f * len * 100f:0.0} cm wide");
        }

        // Turned toward the eyes, upright (a model's front, -Z, toward them).
        private static Quaternion Face(Vector3 pos, Vector3 eye)
        {
            Vector3 look = pos - eye;
            return look.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(look, Vector3.up) : Quaternion.identity;
        }

        // A damped spring, in steps of 8 ms at most (stable for these stiffnesses; dt is clamped to 50 ms by the
        // caller); when rolling in, it stops on the wrist.
        private static void Spring(ref float p, ref float v, float target, float omega, float zeta, float dt)
        {
            int steps = Mathf.Max(1, Mathf.CeilToInt(dt / 0.008f));
            float h = dt / steps;
            for (int k = 0; k < steps; k++)
            {
                v += (omega * omega * (target - p) - 2f * zeta * omega * v) * h;
                p += v * h;
            }
            if (float.IsNaN(p) || float.IsInfinity(p) || float.IsNaN(v)) { p = target; v = 0f; }
            if (target <= 0f && p <= 0.02f) { p = 0f; v = 0f; } // too small to see: home
        }

        private static bool BraceletWanted()
        {
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            return VR.XRBoot.Active && VR.HeadRig.HasPose && !VR.Cinema.Active && p != null && p.playerCamera != null && p.playerCamera.isActiveAndEnabled;
        }

        // The rosary's meshes on the hands' layer (it changes when an item is held), so they are lit and drawn as the hands.
        private void SyncLayer()
        {
            var g = HandRig.FreeGlove?.Renderer;
            if (g == null) return;
            int l = g.gameObject.layer;
            if (l == meshLayer) return;
            meshLayer = l;
            foreach (var go in meshParts) if (go != null) go.layer = l;
        }

        // ---- Building (in hand lengths: the root is scaled by the hand's length)

        // Never throws: it also runs from the input feed (the first opening), which must keep going.
        private void TryBuild()
        {
            nextBuild = Time.unscaledTime + 1f;
            try { Build(); }
            catch (System.Exception e)
            {
                nextBuild = Time.unscaledTime + 30f;
                for (int i = root.childCount - 1; i >= 0; i--) Destroy(root.GetChild(i).gameObject); // no half-built copies
                meshParts.Clear();
                Plugin.Log.LogWarning("Rosary could not be built: " + e);
            }
        }

        private void Build()
        {
            var glove = HandRig.FreeGlove?.Renderer;
            if (glove == null || glove.sharedMaterial == null) return;
            int layer = glove.gameObject.layer, uiLayer = UI.VRUI.PanelLayer;
            meshLayer = layer;
            gold = WristGear.Tinted(glove.sharedMaterial, new Color(0.86f, 0.64f, 0.28f));
            teal = WristGear.Tinted(glove.sharedMaterial, new Color(0.08f, 0.2f, 0.21f));
            tealLit = WristGear.Tinted(glove.sharedMaterial, new Color(0.16f, 0.36f, 0.36f));
            tealDark = WristGear.Tinted(glove.sharedMaterial, new Color(0.04f, 0.09f, 0.1f));
            tarnished = WristGear.Tinted(glove.sharedMaterial, new Color(0.36f, 0.31f, 0.24f));
            glowMat = WristGear.Overlay("SulfurVR Rosary Glow");
            glowMat.mainTexture = WristGear.RadialTexture();
            haloMat = WristGear.Overlay("SulfurVR Rosary Halo");
            flashMat = WristGear.Overlay("SulfurVR Rosary Flash");
            flashMat.mainTexture = glowMat.mainTexture;
            TMP_FontAsset font = UI.BodyHud.GameFont;
            // The Blender models (Hands/Models.cs), when installed; else the mod's own shapes.
            var slotModel = Models.Load("slot");
            var digitModel = Models.Load("digits");
            var crossModel = Models.Load("cross");
            var beadModel = Models.Load("bead");
            Texture2D pal = Models.Palette();
            if (pal != null)
            {
                palette = WristGear.Textured(glove.sharedMaterial, pal, "palette");
                dim = WristGear.Tinted(glove.sharedMaterial, new Color(0.42f, 0.36f, 0.27f));
            }
            bool modelSlot = palette != null && slotModel != null && slotModel.ContainsKey("Frame");
            metal = modelSlot ? palette : gold;
            if (modelSlot && Models.Point("slot", "TagTop", out Vector3 tt)) tagTop = tt.y * M;

            Mesh frame = FlatMesh.Frame(FlatMesh.RoundedRect(0.3f, 0.3f, 0.08f, 3), FlatMesh.RoundedRect(0.235f, 0.235f, 0.05f, 3), 0.06f);
            Mesh face = FlatMesh.Plate(FlatMesh.RoundedRect(0.24f, 0.24f, 0.05f, 3), 0.02f);
            Mesh tag = FlatMesh.Frame(FlatMesh.RoundedRect(0.1f, 0.085f, 0.03f, 2), FlatMesh.RoundedRect(0.07f, 0.055f, 0.02f, 2), 0.04f);
            Mesh tagFace = FlatMesh.Plate(FlatMesh.RoundedRect(0.075f, 0.06f, 0.02f, 2), 0.015f);

            for (int i = 0; i < 5; i++)
            {
                var t = new GameObject("Medallion " + (i + 1)) { layer = layer }.transform;
                t.SetParent(root, false);
                var med = new Medallion { T = t };
                Vector3 iconAt = new Vector3(0f, 0f, -0.035f), digitAt = new Vector3(0f, 0.372f, -0.035f);
                float iconSize = 400f;
                if (modelSlot)
                {
                    var holder = Holder(t, layer);
                    med.Metal.Add(Part("Frame", slotModel["Frame"], palette, layer, holder, Vector3.zero).GetComponent<Renderer>());
                    if (slotModel.TryGetValue("Tag", out Mesh tg)) med.Metal.Add(Part("Tag", tg, palette, layer, holder, Vector3.zero).GetComponent<Renderer>());
                    if (slotModel.TryGetValue("Face", out Mesh fc)) med.Face = Part("Face", fc, teal, layer, holder, Vector3.zero).GetComponent<Renderer>();
                    if (Models.Point("slot", "IconCenter", out Vector3 ic)) iconAt = Flip * (ic * M) + new Vector3(0f, 0f, -0.004f);
                    iconSize = 0.034f * M * 1000f;
                    if (Models.Point("slot", "DigitAnchor", out Vector3 da))
                    {
                        digitAt = Flip * (da * M) + new Vector3(0f, 0f, -0.004f);
                        if (digitModel != null && digitModel.TryGetValue("Digit" + (i + 1), out Mesh dm))
                            med.DigitMesh = Part("Digit", dm, palette, layer, holder, da).GetComponent<Renderer>();
                    }
                }
                else
                {
                    med.Metal.Add(Part("Frame", frame, gold, layer, t, Vector3.zero).GetComponent<Renderer>());
                    med.Face = Part("Face", face, teal, layer, t, new Vector3(0f, 0f, 0.012f)).GetComponent<Renderer>();
                    med.Metal.Add(Part("Tag", tag, gold, layer, t, new Vector3(0f, 0.37f, 0f)).GetComponent<Renderer>());
                    Part("TagFace", tagFace, teal, layer, t, new Vector3(0f, 0.37f, 0.006f));
                }

                var cgo = new GameObject("Canvas", typeof(RectTransform)) { layer = uiLayer };
                var crt = (RectTransform)cgo.transform;
                crt.SetParent(t, false);
                crt.localPosition = iconAt;
                crt.localScale = Vector3.one * 0.001f; // 1000 units = one hand length
                crt.sizeDelta = new Vector2(600f, 900f);
                var canvas = cgo.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                canvas.sortingOrder = 12;
                // A lit backing behind the icon: the face is shaded by the scene, too dark at night to read an icon on.
                med.Backing = UiChild<Image>(crt, "Backing", Vector2.zero, new Vector2(iconSize * 1.08f, iconSize * 1.08f));
                med.Backing.color = new Color(0.13f, 0.3f, 0.31f, 1f);
                med.Backing.raycastTarget = false;
                med.Icon = UiChild<Image>(crt, "Icon", Vector2.zero, new Vector2(iconSize, iconSize));
                med.Icon.preserveAspect = true;
                med.Icon.raycastTarget = false;
                if (med.DigitMesh == null)
                {
                    var digit = UiChild<TextMeshProUGUI>(crt, "Digit", new Vector2(0f, (digitAt.y - iconAt.y) * 1000f), new Vector2(160f, 140f));
                    if (font != null) digit.font = font;
                    digit.text = (i + 1).ToString();
                    digit.fontSize = 110f;
                    digit.alignment = TextAlignmentOptions.Center;
                    digit.textWrappingMode = TextWrappingModes.NoWrap;
                    digit.raycastTarget = false;
                    med.Digit = digit;
                }
                medallions[i] = med;

                // The strands of beads from the cross to each medallion (Blender bead), else a gold cord.
                if (palette != null && beadModel != null && beadModel.Count > 0)
                {
                    Mesh bm = null;
                    foreach (var mm in beadModel.Values) { bm = mm; break; }
                    beadStep = 0.0125f * M;
                    beads[i] = new Transform[14];
                    for (int k = 0; k < beads[i].Length; k++)
                    {
                        var bt = Part("Bead", bm, palette, layer, root, Vector3.zero);
                        bt.localScale = Vector3.one * M;
                        beads[i][k] = bt;
                    }
                    continue;
                }

                var lgo = new GameObject("Strand " + (i + 1)) { layer = layer };
                lgo.transform.SetParent(root, false);
                meshParts.Add(lgo);
                var lr = lgo.AddComponent<LineRenderer>();
                lr.sharedMaterial = gold;
                lr.useWorldSpace = true;
                lr.positionCount = 2;
                lr.numCapVertices = 2;
                lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                strands[i] = lr;
            }

            cross = new GameObject("Cross") { layer = layer }.transform;
            cross.SetParent(root, false);
            if (palette != null && crossModel != null && crossModel.Count > 0)
            {
                var holder = Holder(cross, layer);
                foreach (var kv in crossModel) Part(kv.Key, kv.Value, palette, layer, holder, Vector3.zero);
            }
            else
            {
                Part("Upright", FlatMesh.Plate(FlatMesh.RoundedRect(0.035f, 0.14f, 0.012f, 1), 0.05f), gold, layer, cross, new Vector3(0f, -0.02f, 0f));
                Part("Arm", FlatMesh.Plate(FlatMesh.RoundedRect(0.1f, 0.035f, 0.012f, 1), 0.05f), gold, layer, cross, new Vector3(0f, 0.04f, 0f));
            }

            glow = Overlay("Glow", FlatMesh.Quad(), glowMat, uiLayer, 11);
            // Hugging the medallion (its edge is at 0.28, its corners at 0.4): it shows round the edges, brightest at the corners.
            halo = Overlay("Halo", FlatMesh.SoftRing(0.32f, 0.42f, 0.54f, 48), haloMat, uiLayer, 10);
            flashQuad = Overlay("Flash", FlatMesh.Quad(), flashMat, uiLayer, 13);
            BuildPlaque(uiLayer, font);

            // The bracelet, from the same bead and cross (in metres), else small drawn ones.
            Mesh braceletBead = null;
            if (palette != null && beadModel != null) foreach (var mm in beadModel.Values) { braceletBead = mm; break; }
            var braceletCross = new List<KeyValuePair<string, Mesh>>();
            if (palette != null && crossModel != null) braceletCross.AddRange(crossModel);
            Material beadMat = palette;
            if (braceletBead == null || braceletCross.Count == 0)
            {
                beadMat = gold;
                braceletBead = FlatMesh.Turned(FlatMesh.Plate(FlatMesh.RoundedRect(0.0042f, 0.0042f, 0.0042f, 2), 0.0065f), Quaternion.Euler(0f, 90f, 0f));
                braceletCross.Clear();
                braceletCross.Add(new KeyValuePair<string, Mesh>("Upright", FlatMesh.Plate(FlatMesh.RoundedRect(0.0022f, 0.0125f, 0.0008f, 1), 0.004f)));
                braceletCross.Add(new KeyValuePair<string, Mesh>("Arm", FlatMesh.Turned(FlatMesh.Plate(FlatMesh.RoundedRect(0.008f, 0.0022f, 0.0008f, 1), 0.004f), Quaternion.identity, new Vector3(0f, 0.004f, 0f))));
            }
            bracelet = new RosaryBracelet(braceletBead, beadMat, braceletCross, beadMat, Flip);

            built = true;
            Plugin.Log.LogInfo($"Rosary built (weapon wheel on the weapon hand, bracelet on the wrist), {(modelSlot ? "Blender medallions" : "drawn medallions")}" +
                               $"{(beads[0] != null ? ", bead strands" : "")}{(medallions[0].DigitMesh != null ? ", 3D digits" : "")}.");
        }

        private Transform Overlay(string name, Mesh mesh, Material mat, int layer, int order)
        {
            var t = new GameObject(name) { layer = layer }.transform;
            t.SetParent(root, false);
            t.gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = t.gameObject.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.sortingOrder = order;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            t.gameObject.SetActive(false);
            return t;
        }

        // The plaque: a dark teal card with a gold edge (the bracer's screen, the game's own frames), the name in the
        // game's serif gold, the ammo or count under it.
        private void BuildPlaque(int uiLayer, TMP_FontAsset font)
        {
            var go = new GameObject("Plaque", typeof(RectTransform)) { layer = uiLayer };
            plaque = (RectTransform)go.transform;
            plaque.SetParent(root, false);
            plaque.sizeDelta = new Vector2(900f, 300f);
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 14;
            plaqueGroup = go.AddComponent<CanvasGroup>();
            plaqueGroup.interactable = false;
            plaqueGroup.blocksRaycasts = false;
            var border = UiChild<Image>(plaque, "Border", Vector2.zero, new Vector2(900f, 300f));
            border.color = new Color(0.98f, 0.66f, 0.25f, 1f);
            border.raycastTarget = false;
            plaqueBorder = border.rectTransform;
            var back = UiChild<Image>(plaque, "Back", Vector2.zero, new Vector2(884f, 284f));
            back.color = new Color(0.07f, 0.17f, 0.18f, 0.96f);
            back.raycastTarget = false;
            plaqueBack = back.rectTransform;
            plaqueName = PlaqueText("Name", NameSize, font);
            plaqueDetail = PlaqueText("Detail", DetailSize, font);
            // Depth written just behind it (UI.HudDepth): what is drawn after it and farther does not paint over it.
            UI.DepthBacking.Add(plaque, plaqueBorder, 14, UI.HudDepth.PlateBack);
            go.SetActive(false);
            rankTag = new UI.RankTag(root, uiLayer, 13); // under the plaque (14) where they meet
        }

        private TextMeshProUGUI PlaqueText(string name, float size, TMP_FontAsset font)
        {
            var t = UiChild<TextMeshProUGUI>(plaque, name, Vector2.zero, new Vector2(900f, size * 1.2f));
            if (font != null) t.font = font;
            t.fontSize = size;
            t.alignment = TextAlignmentOptions.Center;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Overflow;
            t.raycastTarget = false;
            return t;
        }

        /// <summary>A holder for a Blender model's parts: metres to hand lengths, its front toward the viewer.</summary>
        private static Transform Holder(Transform parent, int layer)
        {
            var h = new GameObject("Model") { layer = layer }.transform;
            h.SetParent(parent, false);
            h.localRotation = Flip;
            h.localScale = Vector3.one * M;
            return h;
        }

        // Beads along a strand, a bead every 1.25 cm, the hole along the strand; the ones past its end hidden.
        private void Thread(Transform[] row, Vector3 from, Vector3 to)
        {
            Vector3 d = to - from;
            float length = d.magnitude;
            Quaternion along = length > 1e-5f ? Quaternion.FromToRotation(Vector3.right, d / length) : Quaternion.identity;
            int n = Mathf.Min(row.Length, Mathf.FloorToInt(length / beadStep) + 1);
            for (int k = 0; k < row.Length; k++)
            {
                bool on = k < n && length > beadStep;
                if (row[k].gameObject.activeSelf != on) row[k].gameObject.SetActive(on);
                if (!on) continue;
                row[k].localPosition = from + d * ((k + 0.5f) / n);
                row[k].localRotation = along;
            }
        }

        private Transform Part(string name, Mesh mesh, Material mat, int layer, Transform parent, Vector3 pos)
        {
            var go = new GameObject(name) { layer = layer };
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            meshParts.Add(go);
            return go.transform;
        }

        private static T UiChild<T>(RectTransform parent, string name, Vector2 pos, Vector2 size) where T : Component
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = parent.gameObject.layer };
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return go.AddComponent<T>();
        }

        private float nextTrace;
        private static void Trace(string msg) { if (Dev.TestMode.Active) Plugin.Log.LogInfo("[rosary] " + msg); }

        private string Info()
        {
            var sb = new System.Text.StringBuilder();
            string hovered = hover >= 0 ? "medallion " + (hover + 1) : hover == -1 ? "the cross" : "nothing yet";
            sb.Append($"open {open}, closing {closing}, active {root.gameObject.activeSelf}, at {root.position:F2}, hover {hover} ({hovered}), reach {maxReach:F2}, built {built}");
            sb.Append($", in hand {(current >= 0 ? (current + 1).ToString() : "-")}, taken {(taken >= 0 ? (taken + 1).ToString() : "-")}, denied {(denied >= 0 ? (denied + 1).ToString() : "-")}");
            if (bracelet != null) sb.Append($", bracelet {(bracelet.Shown ? "on the wrist" : "hidden")}");
            if (built)
            {
                var r = medallions[0].T.GetComponentInChildren<Renderer>(true);
                var cam = VR.HeadRig.RenderCamera;
                sb.Append($", medallion 1 at {medallions[0].T.position:F2} scale {medallions[0].T.lossyScale.x:F3} unrolled {medallions[0].P:F2}");
                if (r != null) sb.Append($", {r.name} layer {r.gameObject.layer} visible {r.isVisible} bounds {r.bounds.size:F3} mat {r.sharedMaterial?.shader?.name}");
                if (cam != null && r != null) sb.Append($", camera sees layer {((cam.cullingMask >> r.gameObject.layer) & 1) == 1}, head {cam.transform.position:F2}");
                if (plaque != null && plaque.gameObject.activeSelf) sb.Append($", plaque \"{plaqueName.text}\" \"{(plaqueDetail.gameObject.activeSelf ? plaqueDetail.text : "")}\" width {plaque.sizeDelta.x:0}");
                if (rankTag != null && rankTag.Root.gameObject.activeSelf && rankFor >= 0)
                    sb.Append($", rank \"{rankTag.Text}\" ({rankTag.Fill:0.00} toward the next, {(rankTag.BarShown ? "its bar shown" : "NO BAR")}) over medallion {rankFor + 1} ({(rankFor == hover ? "pointed at" : "in hand")}){(plaqueFor == rankFor ? " above its plaque" : "")}, " +
                              $"{UI.RankTag.W / 1000f * len * 100f:0.0} x {UI.RankTag.H / 1000f * len * 100f:0.0} cm, words {rankTag.CapDegrees(VR.HeadRig.HeadWorldPosition):0.00} deg tall, alpha {rankTag.Alpha:0.00}");
                else if (rankTag != null) sb.Append(", no rank shown");
            }
            var em = StaticInstance<GameManager>.Instance?.PlayerScript?.equipmentManager;
            if (em != null)
            {
                sb.Append($", current {em.CurrentInventorySlot}");
                foreach (var s in Slots)
                {
                    InventoryItem it = null;
                    try { it = em.GetItemAtSlot(s); } catch { }
                    Describe(em, it, out string name, out string detail, out _);
                    sb.Append($"; {s}: {(it != null ? name + (detail != null ? " (" + detail + ")" : "") : "-")}");
                }
            }
            return sb.ToString();
        }
    }

    /// <summary>Small flat-shaded meshes (every face its own normal), closed so they show from any side.</summary>
    internal static class FlatMesh
    {
        /// <summary>A rounded rectangle's outline, counter-clockwise, in the XY plane.</summary>
        public static List<Vector2> RoundedRect(float hx, float hy, float r, int seg)
        {
            var pts = new List<Vector2>();
            var corners = new[] { new Vector2(hx - r, hy - r), new Vector2(-hx + r, hy - r), new Vector2(-hx + r, -hy + r), new Vector2(hx - r, -hy + r) };
            for (int c = 0; c < 4; c++)
                for (int i = 0; i <= seg; i++)
                {
                    float a = (c * 90f + i * 90f / seg) * Mathf.Deg2Rad;
                    pts.Add(corners[c] + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r);
                }
            return pts;
        }

        /// <summary>A flat plate of that outline, thick along Z (front at -Z, toward the viewer).</summary>
        public static Mesh Plate(List<Vector2> o, float thick)
        {
            var b = new Builder();
            float zf = -thick * 0.5f, zb = thick * 0.5f;
            var c = Vector2.zero;
            foreach (var p in o) c += p;
            c /= o.Count;
            for (int i = 0; i < o.Count; i++)
            {
                int j = (i + 1) % o.Count;
                b.Tri(V(c, zf), V(o[j], zf), V(o[i], zf));      // front
                b.Tri(V(c, zb), V(o[i], zb), V(o[j], zb));      // back
                b.Quad(V(o[i], zf), V(o[j], zf), V(o[j], zb), V(o[i], zb)); // side
            }
            return b.Mesh("SulfurVR Plate");
        }

        /// <summary>A flat ring between two outlines (same number of points), thick along Z.</summary>
        public static Mesh Frame(List<Vector2> outer, List<Vector2> inner, float thick)
        {
            var b = new Builder();
            float zf = -thick * 0.5f, zb = thick * 0.5f;
            int n = outer.Count;
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                b.Quad(V(outer[i], zf), V(inner[i], zf), V(inner[j], zf), V(outer[j], zf)); // front
                b.Quad(V(outer[j], zb), V(inner[j], zb), V(inner[i], zb), V(outer[i], zb)); // back
                b.Quad(V(outer[i], zf), V(outer[j], zf), V(outer[j], zb), V(outer[i], zb)); // outer wall
                b.Quad(V(inner[j], zf), V(inner[i], zf), V(inner[i], zb), V(inner[j], zb)); // inner wall
            }
            return b.Mesh("SulfurVR Frame");
        }

        /// <summary>A copy of a mesh turned (and moved) in its own frame.</summary>
        public static Mesh Turned(Mesh src, Quaternion q, Vector3 offset = default)
        {
            var v = src.vertices; var n = src.normals;
            for (int i = 0; i < v.Length; i++) { v[i] = q * v[i] + offset; if (i < n.Length) n[i] = q * n[i]; }
            var m = new Mesh { name = src.name + " turned" };
            m.SetVertices(v); m.SetNormals(n); m.SetTriangles(src.triangles, 0);
            m.SetUVs(0, new Vector2[v.Length]);
            m.RecalculateBounds();
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        public static Mesh Quad()
        {
            var m = new Mesh
            {
                name = "SulfurVR Quad",
                vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(0.5f, -0.5f, 0f) },
                uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) },
                colors = new[] { Color.white, Color.white, Color.white, Color.white },
                triangles = new[] { 0, 1, 2, 0, 2, 3 }
            };
            m.RecalculateBounds();
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        /// <summary>A soft ring in the XY plane: clear at the inner and outer radii, full at the middle one (a halo).</summary>
        public static Mesh SoftRing(float inner, float mid, float outer, int seg)
        {
            var v = new Vector3[seg * 3];
            var c = new Color[seg * 3];
            var uv = new Vector2[seg * 3];
            for (int i = 0; i < seg; i++)
            {
                float a = i * Mathf.PI * 2f / seg;
                var d = new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f);
                v[i] = d * inner; v[i + seg] = d * mid; v[i + 2 * seg] = d * outer;
                c[i] = new Color(1f, 1f, 1f, 0f); c[i + seg] = Color.white; c[i + 2 * seg] = new Color(1f, 1f, 1f, 0f);
                uv[i] = uv[i + seg] = uv[i + 2 * seg] = new Vector2(0.5f, 0.5f); // the overlay's texture is plain white
            }
            var tris = new List<int>();
            for (int i = 0; i < seg; i++)
            {
                int j = (i + 1) % seg;
                for (int r = 0; r < 2; r++)
                {
                    int a0 = i + r * seg, a1 = j + r * seg, b0 = i + (r + 1) * seg, b1 = j + (r + 1) * seg;
                    tris.AddRange(new[] { a0, b0, a1, a1, b0, b1 }); // the overlay shader draws both sides
                }
            }
            var m = new Mesh { name = "SulfurVR Soft Ring", vertices = v, colors = c, uv = uv };
            m.SetTriangles(tris, 0);
            m.RecalculateBounds();
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        private static Vector3 V(Vector2 p, float z) => new Vector3(p.x, p.y, z);

        private sealed class Builder
        {
            private readonly List<Vector3> v = new List<Vector3>();
            private readonly List<Vector3> n = new List<Vector3>();
            private readonly List<int> t = new List<int>();

            // Clockwise as seen from the side the face shows to (Unity's front faces).
            public void Tri(Vector3 a, Vector3 b, Vector3 c)
            {
                Vector3 nn = Vector3.Cross(b - a, c - a);
                if (nn.sqrMagnitude < 1e-12f) return;
                nn.Normalize();
                int i = v.Count;
                v.Add(a); v.Add(b); v.Add(c);
                n.Add(nn); n.Add(nn); n.Add(nn);
                t.Add(i); t.Add(i + 1); t.Add(i + 2);
            }

            public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d) { Tri(a, b, c); Tri(a, c, d); }

            public Mesh Mesh(string name)
            {
                var m = new Mesh { name = name };
                m.SetVertices(v); m.SetNormals(n); m.SetTriangles(t, 0);
                m.SetUVs(0, new Vector2[v.Count]);
                m.RecalculateBounds();
                m.hideFlags = HideFlags.DontUnloadUnusedAsset;
                return m;
            }
        }
    }
}
