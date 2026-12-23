using System.Collections.Generic;
using System.Globalization;
using System.Text;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Weapons;
using PerfectRandom.Sulfur.Gameplay;
using SulfurVR.Hands;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // The HUD on the body ("Health and ammo: on the wrist and gun"), second layout (2 December, after a headset test:
    // "the weapon squares on the wrist can't be read, and the rosary already shows the weapons we pick"):
    // - the bracer's plate is the quick status, three lines read at a glance: the game's own health bar on top, wide;
    //   the amulet's charge under it; the coins at the bottom (they pop when some come in). While an effect is on the
    //   player (fire, poison...), its picture takes the charge's line (StatusRow);
    // - the game's ammo counter of each weapon (the revolver's cylinder, a drum...) moves onto the weapon card beside the
    //   weapon hand, its reserve redrawn there at a readable size (WeaponCard);
    // - the held weapon's rank is on the rosary, over the medallion of the weapon in hand (Rosary, RankTag);
    // - the game's loot lines move to a place of their own, up and right of where the eyes look (LootFeed);
    // - the game's weapon and gadget squares are put away (the rosary is where weapons are seen and chosen);
    // - the screen-centre crosshair goes (the gun aims, not the head).
    // Nothing is shown twice. The game keeps driving its own elements (fills, ammo, lines, ranks); they are only moved,
    // and moved back for the floating panel setting. The rest of the HUD (prompts, the coin pop-up, the boss bar,
    // alerts) stays on the panel.
    [DefaultExecutionOrder(10040)]
    internal sealed class BodyHud : MonoBehaviour
    {
        private sealed class Moved
        {
            public RectTransform Rect, Parent;
            public int Sibling;
            public Vector2 AnchorMin, AnchorMax, Pivot, SizeDelta;
            public Vector3 Position, Scale;
            public Quaternion Rotation;
            public int Layer;
        }

        // A part of the game's HUD made invisible where it was moved (the counter's own small reserve, redrawn larger on
        // the card): a canvas group at alpha 0, the game still drives it.
        private sealed class Muted
        {
            public CanvasGroup Group;
            public bool Added;
            public float Alpha;
        }

        public static BodyHud Instance { get; private set; }

        /// <summary>The game's HUD font (for the mod's own labels).</summary>
        public static TMP_FontAsset GameFont { get; private set; }

        /// <summary>The game's HUD (in either setting), or null.</summary>
        public static PlayerHUD Hud => Instance != null ? Instance.hud : null;

        private static readonly Color Gold = new Color(0.98f, 0.66f, 0.25f, 1f);

        private readonly Dictionary<RectTransform, Moved> moved = new Dictionary<RectTransform, Moved>();
        private readonly Dictionary<RectTransform, string> fitKey = new Dictionary<RectTransform, string>();
        private readonly List<Muted> muted = new List<Muted>();
        private readonly HashSet<Transform> mutedSet = new HashSet<Transform>();
        private PlayerHUD hud;
        private RectTransform healthSlot, coinRow, putAway;
        private TMP_Text charge, coins;
        private Image coinIcon;
        private int coinCount = int.MinValue, shownCharge = -1, shownMax = -1;
        private float coinPop;
        private StatusRow effects;
        private bool effectsFailed;
        private WeaponCard card;
        private LootFeed feed;
        private RectTransform pendingFit;
        private float nextScan, nextFind;
        private Holdable reportFor;
        private float reportAt = -1f;
        private DepthBacking plateDepth;

        internal WeaponCard Card => card;
        internal LootFeed Feed => feed;
        internal DepthBacking PlateDepth => plateDepth;

        private void Awake()
        {
            Instance = this;
            // ammohud: the weapon card (where, what it shows, whether the gun or a hand hides it from the eye), the
            // bracer's plate and the loot lines. ammohud xp <n|next>: experience to the held weapon (next: just enough
            // for its next rank, with the game's rank-up). ammohud money <n>: coins in (or out of, negative) the
            // backpack. ammohud loot <ItemId> [n]: the game's loot line for that item, as if picked up (n times).
            Dev.DevCommands.Register("ammohud", Command);
            // huddepth: what hides what between the hands and the body HUD (HudDepth).
            Dev.DevCommands.Register("huddepth", HudDepth.Command);
            // status [on [name ...] | off]: the effects on the player and what the plate shows of them (StatusRow).
            Dev.DevCommands.Register("status", a => effects != null ? effects.Command(a) : "no plate yet (the HUD is on the floating panel or not found)");
        }

        private void LateUpdate()
        {
            if (hud == null || !hud.isActiveAndEnabled)
            {
                hud = PlayerHUD.instances.Count > 0 ? PlayerHUD.instances.Peek() : null;
                if (hud == null && Time.unscaledTime >= nextFind) { nextFind = Time.unscaledTime + 1f; hud = FindFirstObjectByType<PlayerHUD>(); }
            }
            bool vr = VR.XRBoot.Active;
            if (hud != null && hud.moneyAmount != null && hud.moneyAmount.font != null) GameFont = hud.moneyAmount.font;
            if (hud != null && vr && hud.crosshair != null) hud.crosshair.localScale = Vector3.zero;

            bool wrist = vr && hud != null && VRConfig.Hud.Value == HudMode.Wrist && WristGear.Plate != null;
            if (!wrist)
            {
                ShowPlate(false);
                RestoreAll();
                if (card != null) { card.Hide(vr ? "the HUD is on the floating panel" : "not in VR"); card.Release(); }
                return;
            }

            if (healthSlot == null) BuildPlate();
            ShowPlate(true);
            if (card == null) card = new WeaponCard(VRUI.PanelLayer);
            if (feed == null) feed = new LootFeed(VRUI.PanelLayer);
            if (Time.unscaledTime >= nextScan)
            {
                nextScan = Time.unscaledTime + 0.5f;
                DropOrphans();
                if (hud.newHealthBarPrimary != null) Move(hud.newHealthBarPrimary.transform.parent as RectTransform, healthSlot);
                if (hud.weaponSlot0 != null) PutAway(hud.weaponSlot0.transform.parent as RectTransform);
                if (hud.pickupNotificationRoot != null) MoveLoot(hud.pickupNotificationRoot);
                foreach (var counter in hud.GetComponentsInChildren<AmmoCounter>(true))
                    MoveCounter((RectTransform)counter.transform);
                for (int i = 0; i < card.Ammo.childCount; i++) Refit((RectTransform)card.Ammo.GetChild(i));
            }
            // A weapon's counter made just now (the first time that weapon is out): on the card at once, not after the
            // next scan.
            AmmoCounter shown = hud._lastActiveAmmoCounter;
            if (shown != null && shown.transform.parent != card.Ammo) MoveCounter((RectTransform)shown.transform);
            // The HUD's own hiding (cutscenes, dialogues) applies to the plate, the card and the loot lines too.
            float alpha = hud.canvasGroup != null ? hud.canvasGroup.alpha : 1f;
            if (WristGear.PlateGroup != null) WristGear.PlateGroup.alpha = alpha;
            UpdateCharge();
            UpdateEffects();
            UpdateCoins();
            RectTransform lines = hud.pickupNotificationRoot;
            feed.Tick(lines != null && lines.parent == feed.Root ? lines : null, alpha, LootHidden(alpha));

            string why = CardHidden(alpha);
            if (why != null) { card.Hide(why); return; }
            var em = StaticInstance<GameManager>.Instance.EquipmentManager;
            bool quickMelee = em != null && (em.meleePressed || em.isInMeleeCharge || em.weaponCurrentSlot == InventorySlot.BasicMelee);
            if (card.Refresh(hud, alpha, quickMelee))
            {
                // A counter moved while the card's ammo area was off was fitted before it was drawn: again, now it is.
                if (pendingFit != null) { Refit(pendingFit); pendingFit = null; }
                card.Place();
            }
            if (!quickMelee) LogOnce();
        }

        /// <summary>Called right before rendering, after the hand rig placed the hands.</summary>
        public void PlaceCard() => card?.Place();

        private static string CardHidden(float alpha)
        {
            var gm = StaticInstance<GameManager>.Instance;
            if (gm == null || gm.PlayerScript == null) return "no player";
            if (VR.Cinema.Active) return "a cinematic plays";
            if (VRUI.MenuOpen) return "a menu, the inventory or a dialogue is open";
            if (Rosary.Out) return Rosary.Open ? "the rosary is open" : "the rosary is rolling back";
            if (HandRig.AmuletOut) return "the amulet speaks";
            if (alpha < 0.02f) return "the game hides its HUD";
            return null;
        }

        // The loot lines keep showing with the amulet out (it floats low in front, they are up and right). They wait
        // while the rosary is out (open, or rolling back onto the wrist): it fills that part of the view with its
        // medallions and plaque, which would cut the lines behind them; they come back once it is put away if their 4 s
        // are not over.
        private static string LootHidden(float alpha)
        {
            var gm = StaticInstance<GameManager>.Instance;
            if (gm == null || gm.PlayerScript == null) return "no player";
            if (VR.Cinema.Active) return "a cinematic plays";
            if (VRUI.MenuOpen) return "a menu, the inventory or a dialogue is open";
            if (Rosary.Out) return Rosary.Open ? "the rosary is open" : "the rosary is rolling back";
            if (VR.CleanFrame.HidingPlayHud) return "clean frame";
            if (alpha < 0.02f) return "the game hides its HUD";
            return null;
        }

        // Once per weapon taken in hand (a second later, once the card has settled): the whole report in the log, in
        // test runs and recorded sessions (not for a quick melee and back: the same weapon).
        private void LogOnce()
        {
            if (!Dev.TestMode.Active && !VRConfig.RecordSessions.Value) return;
            Holdable held = HandRig.Held;
            if (held != reportFor) { reportFor = held; reportAt = Time.unscaledTime + 1f; }
            if (reportAt > 0f && Time.unscaledTime >= reportAt) { reportAt = -1f; Plugin.Log.LogInfo("[ammohud] " + Report()); }
        }

        private string Report()
        {
            if (card == null) return "nothing on the body (the HUD is on the floating panel or not found yet)";
            if (moved.Count == 0) return "nothing on the body: the game's HUD is whole on the floating panel; " + card.Report();
            return card.Report() + " | " + PlateReport() + " | " + (feed != null ? feed.Report() : "no loot lines yet");
        }

        private string Command(string[] a)
        {
            if (a.Length >= 2 && a[0] == "xp")
            {
                Holdable held = HandRig.Held;
                var item = held != null ? held.inventoryItem : null;
                if (item == null) return "nothing held";
                int before = item.GetRankLevel();
                if (before >= 5 && a[1] == "next") return $"{held.name}: already rank 5";
                // next: just enough for the next rank (the game's steps: 50 experience, then x 2.5 each rank).
                float xp = a[1] == "next" ? 50f * Mathf.Pow(2.5f, before) - item.GetExperience() + 0.01f : float.Parse(a[1], CultureInfo.InvariantCulture);
                item.AddExperience(xp);
                return $"{held.name}: rank {before} -> {item.GetRankLevel()}, {item.GetRankLevelProgressNormalized():0.00} toward the next";
            }
            // look on|off: the weapon card's spot judged as if the eyes looked straight at it (fake hands follow the
            // head's heading, so a fake head cannot).
            if (a.Length >= 2 && a[0] == "look")
            {
                WeaponCard.TestLook = a[1] == "on";
                return "weapon card judged " + (WeaponCard.TestLook ? "with the eyes on it" : "with the head's own gaze");
            }
            if (a.Length >= 2 && a[0] == "money")
            {
                var unit = StaticInstance<GameManager>.Instance?.PlayerUnit;
                if (unit == null) return "no player";
                int before = unit.Stats.GetWorldResource(WorldResources.Resource_SulfCoin);
                unit.Stats.ModifyWorldResource(WorldResources.Resource_SulfCoin, int.Parse(a[1], CultureInfo.InvariantCulture), "ammohud");
                string flat = hud != null && hud.moneyAmount != null ? hud.moneyAmount.text : "?";
                return $"coins {before} -> {unit.Stats.GetWorldResource(WorldResources.Resource_SulfCoin)} (the game's own HUD text says {flat})";
            }
            if (a.Length >= 2 && a[0] == "loot")
            {
                var player = StaticInstance<GameManager>.Instance?.PlayerScript;
                if (player == null) return "no player";
                var f = typeof(ItemIds).GetField(a[1]);
                if (f == null) return "unknown item id " + a[1];
                var def = AssetAccess.GetAsset((ItemId)f.GetValue(null));
                if (def == null) return "no item definition for " + a[1];
                int n = a.Length >= 3 ? int.Parse(a[2], CultureInfo.InvariantCulture) : 1;
                for (int i = 0; i < n; i++) player.recentlyAddedPickups.Enqueue(new PerfectRandom.Sulfur.Core.Units.Player.PickupNote(def, 0, false));
                return $"loot line for {a[1]} queued {n}x (the game shows it next frame, for {(hud != null ? hud.notificationDuration : 4f):0.0} s)";
            }
            return Report();
        }

        // ---- The bracer's plate: health, the amulet's charge, the coins

        private void BuildPlate()
        {
            var plate = WristGear.Plate;
            TMP_FontAsset font = hud.moneyAmount != null ? hud.moneyAmount.font : null;
            // The plate is 600 x 420 units (about 9 x 6.3 cm): the health bar across it (8.5 cm), then two lines of
            // about 1 degree capitals at forearm reach.
            healthSlot = Slot(plate, "Health", new Vector2(0f, 118f), new Vector2(570f, 110f));
            charge = Label(plate, "Charge", new Vector2(0f, 8f), new Vector2(570f, 100f), font, 68f, TextAlignmentOptions.Center);
            effects = new StatusRow(Slot(plate, "Effects", new Vector2(0f, 8f), new Vector2(570f, 100f)), font);
            coinRow = Slot(plate, "Coins", new Vector2(0f, -118f), new Vector2(570f, 100f));
            coinIcon = Slot(coinRow, "Coin", Vector2.zero, new Vector2(86f, 86f)).gameObject.AddComponent<Image>();
            coinIcon.preserveAspect = true;
            coinIcon.raycastTarget = false;
            coinIcon.enabled = false;
            coins = Label(coinRow, "Count", Vector2.zero, new Vector2(400f, 100f), font, 80f, TextAlignmentOptions.MidlineLeft);
            coins.rectTransform.pivot = new Vector2(0f, 0.5f);
            // The game's weapon and gadget squares go here, invisible (its animators keep running on them).
            putAway = Slot(plate, "Put away", Vector2.zero, new Vector2(10f, 10f));
            putAway.localScale = Vector3.zero;
            var cg = putAway.gameObject.AddComponent<CanvasGroup>();
            cg.alpha = 0f; cg.interactable = false; cg.blocksRaycasts = false;
            // Depth written just behind the plate (HudDepth): the floating panel or a held card farther than it does not
            // paint over it. A hand or the gun in front hides it, as it always did (the plate is depth-tested).
            if (plateDepth == null) plateDepth = DepthBacking.Add(plate, plate, 10, HudDepth.PlateBack);
            coinCount = int.MinValue;
            shownCharge = shownMax = -1;
        }

        // The plate carries the HUD on the wrist setting only: off for the floating panel (the game's HUD is whole
        // there, the plate would be an empty frame), and while no HUD is found (loading).
        private static void ShowPlate(bool on)
        {
            var plate = WristGear.Plate;
            if (plate == null || plate.gameObject.activeSelf == on) return;
            plate.gameObject.SetActive(on);
        }

        internal static RectTransform Slot(RectTransform parent, string name, Vector2 pos, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = parent.gameObject.layer };
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return rt;
        }

        internal static TMP_Text Label(RectTransform parent, string name, Vector2 pos, Vector2 size, TMP_FontAsset font, float fontSize, TextAlignmentOptions align)
        {
            var rt = Slot(parent, name, pos, size);
            var t = rt.gameObject.AddComponent<TextMeshProUGUI>();
            if (font != null) t.font = font;
            t.fontSize = fontSize;
            t.color = Gold;
            t.alignment = align;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Overflow;
            t.raycastTarget = false;
            return t;
        }

        private void UpdateCharge()
        {
            var unit = StaticInstance<GameManager>.Instance?.PlayerUnit;
            if (unit == null || charge == null) return;
            int c = unit.Stats.GetWorldResourceStash(WorldResources.Resource_AmuletCharge);
            var res = WorldResources.Resource_AmuletCharge.GetAsset();
            int max = res != null && res.maxAmountStored > 0 ? res.maxAmountStored : 5;
            if (c == shownCharge && max == shownMax) return;
            shownCharge = c; shownMax = max;
            charge.text = c >= max ? "Return ready" : $"Amulet {c}/{max}";
            charge.color = c >= max ? new Color(1f, 0.85f, 0.45f, 1f) : new Color(0.73f, 0.69f, 0.64f, 1f);
        }

        // The effects on the player, in the place of the charge while one is on. A game update that renames what they are
        // read from only loses them: the charge stays.
        private void UpdateEffects()
        {
            if (effects == null || charge == null) return;
            bool on = false;
            if (!effectsFailed)
                try { on = effects.Tick(StaticInstance<GameManager>.Instance?.PlayerUnit); }
                catch (System.Exception e)
                {
                    effectsFailed = true;
                    effects.Hide();
                    Plugin.Log.LogWarning($"[status] the player's effects can't be read, none on the plate ({e.GetType().Name}: {e.Message}).");
                }
            if (charge.enabled == on) charge.enabled = !on;
        }

        // The coins in the backpack (live, as the game counts them), with the game's coin; a gain pops the line.
        private void UpdateCoins()
        {
            var unit = StaticInstance<GameManager>.Instance?.PlayerUnit;
            if (unit == null || coins == null) return;
            if (!coinIcon.enabled) FindCoin();
            int c = unit.Stats.GetWorldResource(WorldResources.Resource_SulfCoin);
            if (c != coinCount)
            {
                if (coinCount != int.MinValue && c > coinCount) coinPop = 1f;
                coinCount = c;
                coins.text = c.ToString(CultureInfo.InvariantCulture);
                LayoutCoins();
            }
            if (hud.moneyAmount != null) { Color col = hud.moneyAmount.color; col.a = 1f; coins.color = col; }
            if (coinPop > 0f) coinPop = Mathf.MoveTowards(coinPop, 0f, Time.unscaledDeltaTime / 0.6f);
            coinRow.localScale = Vector3.one * (1f + 0.22f * coinPop * coinPop);
        }

        private void FindCoin()
        {
            if (hud.moneyPopup == null) return;
            Image found = null;
            foreach (var img in hud.moneyPopup.GetComponentsInChildren<Image>(true))
            {
                if (img.sprite == null) continue;
                if (img.name == "Coin") { found = img; break; }
                Rect r = img.rectTransform.rect;
                if (found == null && r.width > 1f && r.width <= r.height * 1.5f) found = img; // square-ish: the coin, not a backing
            }
            if (found == null) return;
            coinIcon.sprite = found.sprite;
            Color col = found.color; col.a = 1f;
            coinIcon.color = col;
            coinIcon.enabled = true;
            LayoutCoins();
        }

        // The coin and the number, centred together on the plate.
        private void LayoutCoins()
        {
            float tw = 60f;
            try { tw = coins.GetPreferredValues(coins.text).x; } catch { tw = 48f * Mathf.Max(1, coins.text.Length); }
            float icon = coinIcon.enabled ? 86f + 18f : 0f;
            float total = icon + tw;
            coinIcon.rectTransform.anchoredPosition = new Vector2(-total * 0.5f + 43f, 0f);
            coins.rectTransform.sizeDelta = new Vector2(Mathf.Max(tw, 10f), 100f);
            coins.rectTransform.anchoredPosition = new Vector2(-total * 0.5f + icon, 0f);
        }

        private string PlateReport()
        {
            var sb = new StringBuilder("plate: ");
            Vector3 eye = VR.HeadRig.HeadWorldPosition;
            var plate = WristGear.Plate;
            if (plate == null) return "plate: none";
            float fill = hud != null && hud.newHealthBarPrimary != null ? hud.newHealthBarPrimary.fillAmount : -1f;
            Vector3[] c = new Vector3[4];
            if (healthSlot != null && healthSlot.childCount > 0)
            {
                ((RectTransform)healthSlot.GetChild(0)).GetWorldCorners(c);
                Vector3 mid = (c[0] + c[2]) * 0.5f;
                sb.Append($"health {fill:0.00} full, bar {Vector3.Distance(c[0], c[3]) * 100f:0.0} x {Vector3.Distance(c[0], c[1]) * 100f:0.0} cm ({Vector3.Angle(c[0] - eye, c[3] - eye):0.0} deg wide from the eye, {Vector3.Distance(eye, mid):0.00} m)");
            }
            else sb.Append("health bar not moved yet");
            sb.Append($"; charge \"{(charge != null ? charge.text : "")}\" capitals {WeaponCard.DigitDegrees(charge, eye):0.00} deg{(effects != null && effects.Shown ? " (an effect on the player in its place)" : "")}");
            sb.Append($"; coins \"{(coins != null ? coins.text : "")}\" {(coinIcon != null && coinIcon.enabled ? "with the game's coin" : "no coin picture found")}, digits {WeaponCard.DigitDegrees(coins, eye):0.00} deg");
            int away = putAway != null ? putAway.childCount : 0;
            float facing = Vector3.Angle(eye - plate.position, -plate.forward);
            sb.Append($"; weapon and gadget squares {(away > 0 ? "put away" : "NOT put away")}; plate {(WristGear.Visible ? $"facing the eyes within {facing:0} deg" : "not shown")}, alpha {(WristGear.PlateGroup != null ? WristGear.PlateGroup.alpha : 1f):0.00}");
            return sb.ToString();
        }

        // ---- Moving the game's elements

        private void Remember(RectTransform el)
        {
            if (moved.ContainsKey(el)) return;
            moved[el] = new Moved
            {
                Rect = el, Parent = (RectTransform)el.parent, Sibling = el.GetSiblingIndex(),
                AnchorMin = el.anchorMin, AnchorMax = el.anchorMax, Pivot = el.pivot, SizeDelta = el.sizeDelta,
                Position = el.localPosition, Scale = el.localScale, Rotation = el.localRotation, Layer = el.gameObject.layer
            };
        }

        private void Attach(RectTransform el, RectTransform parent)
        {
            el.SetParent(parent, false);
            el.anchorMin = el.anchorMax = new Vector2(0.5f, 0.5f);
            el.localRotation = Quaternion.identity;
            el.localScale = Vector3.one;
            el.localPosition = Vector3.zero;
            SetLayer(el, parent.gameObject.layer);
        }

        private void Move(RectTransform el, RectTransform slot)
        {
            if (el == null || slot == null) return;
            if (moved.ContainsKey(el) && el.parent == slot) return;
            Remember(el);
            Attach(el, slot);
            // Fit what it draws inside the slot.
            Bounds b = GraphicBounds(el, false, out _);
            float s = Mathf.Min(slot.rect.width / Mathf.Max(b.size.x, 1f), slot.rect.height / Mathf.Max(b.size.y, 1f));
            el.localScale = new Vector3(s, s, 1f);
            el.localPosition = -new Vector3(b.center.x, b.center.y, 0f) * s;
            Plugin.Log.LogInfo($"HUD on the body: {el.name} on {slot.name} (drawn size {b.size.x:0}x{b.size.y:0}, scale {s:0.000}).");
        }

        private void PutAway(RectTransform el)
        {
            if (el == null || putAway == null) return;
            if (moved.ContainsKey(el) && el.parent == putAway) return;
            Remember(el);
            Attach(el, putAway);
            Plugin.Log.LogInfo($"HUD on the body: {el.name} put away (the rosary shows the weapons and gadgets).");
        }

        // The loot lines go to their own place (LootFeed), at the game's size (the feed scales them); their holder keeps
        // the size it had, so the game's layout lays them out as before.
        private void MoveLoot(RectTransform el)
        {
            if (el == null || feed == null) return;
            if (moved.ContainsKey(el) && el.parent == feed.Root) return;
            Vector2 size = el.rect.size;
            Remember(el);
            Attach(el, feed.Root);
            el.sizeDelta = size;
            Plugin.Log.LogInfo($"HUD on the body: {el.name} ({el.childCount} lines made, {size.x:0}x{size.y:0}) to the loot feed.");
        }

        // A weapon's counter goes onto the card, depth-tested like the rest of the card (its own materials, the card's
        // canvas sets their depth test); its own small reserve (number and ammo icon) is made invisible, the card draws
        // it larger.
        private void MoveCounter(RectTransform el)
        {
            if (el == null || card == null) return;
            if (moved.ContainsKey(el) && el.parent == card.Ammo) return;
            Remember(el);
            Attach(el, card.Ammo);
            var ac = el.GetComponent<AmmoCounter>();
            if (ac != null) { Mute(ac.storageText, el); Mute(ac.ammoTypeIcon, el); }
            fitKey.Remove(el);
            Refit(el);
            if (!el.gameObject.activeInHierarchy) pendingFit = el;
        }

        private void Mute(Component c, Transform owner)
        {
            if (c == null || c.transform == owner || mutedSet.Contains(c.transform)) return;
            var cg = c.GetComponent<CanvasGroup>();
            var m = new Muted { Group = cg, Added = cg == null, Alpha = cg != null ? cg.alpha : 1f };
            if (m.Added)
            {
                m.Group = c.gameObject.AddComponent<CanvasGroup>();
                m.Group.interactable = false; m.Group.blocksRaycasts = false;
            }
            m.Group.alpha = 0f;
            muted.Add(m);
            mutedSet.Add(c.transform);
        }

        private bool IsMuted(Transform t, Transform top)
        {
            for (; t != null; t = t.parent)
            {
                if (mutedSet.Contains(t)) return true;
                if (t == top) break;
            }
            return false;
        }

        // Fit what the counter draws (its bullets and frame; the muted reserve left out) into the card's counter area;
        // again when one of its texts gains or loses a character, and once it is drawn if it was not yet.
        private void Refit(RectTransform el)
        {
            bool active = el.gameObject.activeInHierarchy;
            if (!active && card.Fitted.ContainsKey(el)) return;
            var sb = new StringBuilder();
            foreach (var t in el.GetComponentsInChildren<TMP_Text>(true))
                if (!IsMuted(t.transform, el)) sb.Append(t.text != null ? t.text.Length : 0).Append('|');
            if (!active) sb.Append('~');
            string key = sb.ToString();
            if (fitKey.TryGetValue(el, out var k) && k == key) return;
            fitKey[el] = key;
            Bounds b = GraphicBounds(el, true, out bool textMissing);
            Vector2 area = WeaponCard.CounterArea;
            float s = Mathf.Min(area.x / Mathf.Max(b.size.x, 1f), area.y / Mathf.Max(b.size.y, 1f));
            el.localScale = new Vector3(s, s, 1f);
            el.localPosition = -new Vector3(b.center.x, b.center.y, 0f) * s;
            card.Fitted[el] = new Vector2(b.size.x * s, b.size.y * s);
            Plugin.Log.LogInfo($"[ammohud] {el.name} on the weapon card: drawn size {b.size.x:0}x{b.size.y:0}{(textMissing ? " (its digits not drawn yet)" : "")}, scale {s:0.00}.");
        }

        private Bounds GraphicBounds(RectTransform el, bool textBounds, out bool textMissing)
        {
            textMissing = false;
            var corners = new Vector3[4];
            bool any = false;
            var b = new Bounds();
            void Add(Vector3 world)
            {
                Vector3 l = el.InverseTransformPoint(world);
                if (!any) { b = new Bounds(l, Vector3.zero); any = true; } else b.Encapsulate(l);
            }
            foreach (var g in el.GetComponentsInChildren<Graphic>(true))
            {
                if (g is TMP_SubMeshUI || IsMuted(g.transform, el)) continue;
                if (textBounds && g is TMP_Text t)
                {
                    if (string.IsNullOrEmpty(t.text)) continue;
                    if (!t.gameObject.activeInHierarchy) { textMissing = true; continue; }
                    t.ForceMeshUpdate();
                    Bounds tb = t.textBounds;
                    if (tb.size.x < 0.5f) { textMissing = true; continue; }
                    var tr = t.rectTransform;
                    Add(tr.TransformPoint(new Vector3(tb.min.x, tb.min.y, 0f)));
                    Add(tr.TransformPoint(new Vector3(tb.min.x, tb.max.y, 0f)));
                    Add(tr.TransformPoint(new Vector3(tb.max.x, tb.min.y, 0f)));
                    Add(tr.TransformPoint(new Vector3(tb.max.x, tb.max.y, 0f)));
                    continue;
                }
                Rect r = g.rectTransform.rect;
                if (r.width < 1f || r.height < 1f) continue;
                g.rectTransform.GetWorldCorners(corners);
                foreach (var c in corners) Add(c);
            }
            if (!any) b = new Bounds(Vector3.zero, new Vector3(el.rect.width, el.rect.height, 0f));
            return b;
        }

        private static void SetLayer(Transform t, int layer)
        {
            t.gameObject.layer = layer;
            foreach (Transform c in t) SetLayer(c, layer);
        }

        // A level change destroys the HUD: what was moved out of it would stay on the body. Drop it.
        private void DropOrphans()
        {
            List<RectTransform> gone = null;
            foreach (var kv in moved)
                if (kv.Value.Parent == null)
                {
                    if (kv.Key != null) Destroy(kv.Key.gameObject);
                    (gone ?? (gone = new List<RectTransform>())).Add(kv.Key);
                }
            if (gone == null) return;
            foreach (var k in gone)
            {
                moved.Remove(k);
                fitKey.Remove(k);
                card?.Fitted.Remove(k);
            }
            muted.RemoveAll(m => m.Group == null);
            mutedSet.RemoveWhere(t => t == null);
        }

        private void RestoreAll()
        {
            if (moved.Count == 0) return;
            feed?.Release();
            foreach (var m in muted)
            {
                if (m.Group == null) continue;
                if (m.Added) Destroy(m.Group);
                else m.Group.alpha = m.Alpha;
            }
            muted.Clear();
            mutedSet.Clear();
            foreach (var m in moved.Values)
            {
                if (m.Rect == null) continue;
                if (m.Parent == null) { Destroy(m.Rect.gameObject); continue; }
                m.Rect.SetParent(m.Parent, false);
                m.Rect.SetSiblingIndex(m.Sibling);
                m.Rect.anchorMin = m.AnchorMin; m.Rect.anchorMax = m.AnchorMax; m.Rect.pivot = m.Pivot; m.Rect.sizeDelta = m.SizeDelta;
                m.Rect.localPosition = m.Position; m.Rect.localScale = m.Scale; m.Rect.localRotation = m.Rotation;
                SetLayer(m.Rect, m.Layer);
            }
            moved.Clear();
            fitKey.Clear();
            card?.Fitted.Clear();
            Plugin.Log.LogInfo("HUD back on the panel.");
        }
    }
}
