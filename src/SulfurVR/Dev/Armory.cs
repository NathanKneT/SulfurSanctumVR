using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.Dev
{
    // The armory (development builds only: SulfurVR.DevSafety.dll loaded, which is never shipped). Every player weapon
    // of the game (as the weapon gallery lists them) is laid out around the player as the game's own pickups
    // (InteractionManager.SpawnPickup, the loot drop's code), on rings 2.4 m apart, 1.3 m between neighbours, from
    // straight ahead and clockwise, grouped by kind (pistols, revolvers, SMGs, shotguns, rifles, assault rifles, LMGs,
    // snipers, bows, melee, throwables). Only spots on the player's floor, in view and with room around are used.
    // Taking one with the game's own pickup (interact) puts it straight into its paperdoll slot, drawn, loaded, at full
    // durability, instead of into the backpack: the held weapon's slot if it is of the same kind, else a free one, else
    // the first; what was there goes back to the rack (the armory's own) or is dropped by the game as from the
    // inventory (anything else). The rack's pickup comes back a moment later, so every weapon stays on offer. A blade
    // is not drawn: it goes on the grip, like any blade.
    // While the armory is on: the player cannot be hurt (the game's invulnerability: enemies leave the player alone,
    // so they make targets) and the ammo of every type is kept topped up. A new level leaves the rack behind (the
    // armory stays on); laying out again puts it around the player there.
    // Reached in the headset from VR Options > Armory (Dev builds only), and as the dev command "armory".
    internal sealed class Armory : MonoBehaviour
    {
        private const string SafetyGuid = "NathanKneT.SulfurVR.DevSafety";
        private const float FirstRing = 2.4f, RingStep = 2.4f, Spacing = 1.3f, MaxRadius = 12f;
        private const string Usage = "armory [status] | on | off | list | next | prev | give <id|n> | take <id|n> | face <id|n> | dummy | ammo";
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static Armory instance;
        private static bool patched;

        private sealed class Spot
        {
            public WeaponSO Def;
            public int N;           // 1-based, the rack's order
            public Vector3 Home;    // the floor under it
            public Pickup Pickup;   // the game's pickup there now (null while it comes back)
        }

        private bool on;
        private readonly List<Spot> rack = new List<Spot>();
        private readonly Dictionary<Pickup, Spot> byPickup = new Dictionary<Pickup, Spot>();
        private readonly HashSet<InventoryItem> ours = new HashSet<InventoryItem>(); // items the armory put in a slot
        private readonly Queue<KeyValuePair<WeaponSO, string>> pending = new Queue<KeyValuePair<WeaponSO, string>>();
        private readonly Dictionary<WorldResources, int> filledTo = new Dictionary<WorldResources, int>();
        private Coroutine worker, laying;
        private Vector3 center;
        private float nextTick;
        private bool wasLoading;
        private int cursor = -1; // the last weapon handed by next / prev / give / the rack

        /// <summary>True when the dev safety plugin is loaded: a development install, never a player's.</summary>
        internal static bool Available => BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(SafetyGuid);

        public static void Register() => DevCommands.Register("armory", Command);

        private static Armory Get()
        {
            if (!Available) throw new Exception("development builds only (SulfurVR.DevSafety.dll is not loaded)");
            if (instance == null) instance = Plugin.Host.AddComponent<Armory>();
            if (!patched)
            {
                patched = true;
                var h = new Harmony(Plugin.Guid + ".armory");
                h.Patch(AccessTools.Method(typeof(InteractionManager), nameof(InteractionManager.ExecutePickup)),
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(Armory), nameof(ExecutePickupPrefix))));
                Plugin.Log.LogInfo("[armory] the game's pickup now hands the armory's weapons straight to the hand");
            }
            return instance;
        }

        // ---- The VR menu's page (labels and what each does; the page closes the menu itself for those that need the
        // game running)

        internal const string MenuHint = "Development builds only. Every weapon of the game, laid out around you on the floor: take one as usual " +
                                         "and it goes straight to your hand, loaded. Nothing can hurt you while the armory is out.";

        internal static readonly (string label, Func<string> run)[] MenuActions =
        {
            ("Lay out every weapon", () => FromMenu(() => Get().On())),
            ("Put them away", () => Get().Off()),
            ("Refill ammo", () => Get().Ammo(true)),
            ("Previous weapon", () => FromMenu(() => Get().Step(-1))),
            ("Next weapon", () => FromMenu(() => Get().Step(1))),
            ("Target dummy", () => Get().Dummy()),
            ("Gun with a scope", () => FromMenu(() => DevCommands.RunLine("scope gun scope"))),
            ("Gun with a holo sight", () => FromMenu(() => DevCommands.RunLine("scope gun holo"))),
        };

        internal static string Status() => instance == null || !instance.on ? "The armory is put away." : instance.StatusText();

        /// <summary>Checks there is a level, then gives the game back (menu closed, pause lifted) before acting.</summary>
        private static string FromMenu(Func<string> run)
        {
            var gm = Gm();
            if (gm == null || gm.PlayerScript == null || gm.PlayerUnit == null) return "Not in a level";
            TestBench.BackToGame();
            return run();
        }

        // ---- Command

        private static string Command(string[] a)
        {
            string what = a.Length > 0 ? a[0] : "status";
            string arg = a.Length > 1 ? a[1] : null;
            switch (what)
            {
                case "status": return Status() + " " + Near();
                case "on": return Get().On();
                case "off": return Get().Off();
                case "list": return List();
                case "next": return Get().Step(1);
                case "prev": return Get().Step(-1);
                case "give": return Get().Give(Need(arg));
                case "take": return Get().TakeCommand(Need(arg));
                case "face": return Get().Face(Need(arg));
                case "dummy": return Get().Dummy();
                case "ammo": return Get().Ammo(true);
                default: throw new Exception(Usage);
            }
        }

        private static string Need(string arg) => arg ?? throw new Exception(Usage);

        // ---- The weapons, in rack order

        private static int KindRank(WeaponSO w)
        {
            switch (w.weaponType)
            {
                case WeaponTypes.Pistol: return 0;
                case WeaponTypes.Revolver: return 1;
                case WeaponTypes.SMG: return 2;
                case WeaponTypes.Shotgun: return 3;
                case WeaponTypes.Rifle: return 4;
                case WeaponTypes.AssaultRifle: return 5;
                case WeaponTypes.LMG: return 6;
                case WeaponTypes.Sniper: return 7;
                case WeaponTypes.Bow: return 8;
                case WeaponTypes.Melee: return 10;
                case WeaponTypes.Throwable: return 11;
                default: return 9;
            }
        }

        private static List<WeaponSO> Weapons(List<string> skipped = null) =>
            WeaponGallery.Weapons(skipped).OrderBy(KindRank).ThenBy(w => w.displayName, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.id.value).ToList();

        private static string Id(ItemDefinition d) => WeaponGallery.IdName(d);

        private static WeaponSO Find(List<WeaponSO> all, string s, out int n)
        {
            if (int.TryParse(s, NumberStyles.Integer, Inv, out n) && n >= 1 && n <= all.Count) return all[n - 1];
            for (int i = 0; i < all.Count; i++)
            {
                string id = Id(all[i]);
                if (string.Equals(id, s, StringComparison.OrdinalIgnoreCase) || string.Equals(id, "Weapon_" + s, StringComparison.OrdinalIgnoreCase))
                {
                    n = i + 1;
                    return all[i];
                }
            }
            throw new Exception("no weapon " + s);
        }

        private static string List()
        {
            var skipped = new List<string>();
            var all = Weapons(skipped);
            for (int i = 0; i < all.Count; i++)
            {
                var w = all[i];
                Plugin.Log.LogInfo($"[armory] weapon n={i + 1} id={Id(w)} name=\"{w.displayName}\" type={w.weaponType} slot={w.slotType} ammo={w.usesResource} mag={w.iAmmoMax}");
            }
            foreach (var s in skipped) Plugin.Log.LogInfo("[armory] skipped " + s);
            return $"{all.Count} weapons, {skipped.Count} skipped";
        }

        // ---- On / off

        private string On()
        {
            var gm = Gm();
            if (gm == null || gm.PlayerScript == null || gm.PlayerUnit == null) return "Not in a level";
            var all = Weapons();
            if (all.Count == 0) return "No weapons in the item database";
            if (on) ClearRack("laid out again");
            on = true;
            gm.PlayerUnit.SetInvulnerable(true);
            string ammo = Ammo(false);
            Plugin.Log.LogInfo($"[armory] on: invulnerable, ammo {ammo}");
            if (laying != null) StopCoroutine(laying);
            laying = StartCoroutine(LayOut(all));
            return $"Laying out {all.Count} weapons around you";
        }

        private string Off()
        {
            if (!on && rack.Count == 0) return "The armory is already put away";
            int removed = ClearRack("put away");
            on = false;
            if (laying != null) { StopCoroutine(laying); laying = null; }
            var gm = Gm();
            if (gm != null && gm.PlayerUnit != null) gm.PlayerUnit.SetInvulnerable(false);
            Plugin.Log.LogInfo($"[armory] off: {removed} pickup(s) taken away, invulnerability off (the weapons in hand stay)");
            return $"Put away ({removed} weapons). You can be hurt again.";
        }

        /// <summary>Takes the rack's pickups out of the level, as the game does when one is picked up.</summary>
        private int ClearRack(string why)
        {
            int n = 0;
            var im = StaticInstance<InteractionManager>.Instance;
            foreach (var s in rack)
            {
                var p = s.Pickup;
                s.Pickup = null;
                // Still ours (a pickup the room hides while the player is elsewhere is inactive, but ours all the same).
                if (p == null || im == null || !byPickup.ContainsKey(p) || p.ItemSO != s.Def) continue;
                Forget(im, p);
                im.RemovePickup(p);
                n++;
            }
            rack.Clear();
            byPickup.Clear();
            Plugin.Log.LogInfo($"[armory] rack cleared ({why}): {n} pickup(s) removed");
            return n;
        }

        /// <summary>What the game's own pickup does with a pickup it took, besides RemovePickup.</summary>
        private static void Forget(InteractionManager im, Pickup p)
        {
            im._activeInteractables.Remove(p);
            im._allInteractables.Remove(p);
            im._movingPickups.Remove(p);
            im._interactionListDirty = true;
        }

        private IEnumerator LayOut(List<WeaponSO> all)
        {
            yield return Wait(0.3f); // the menu closed and the game running again
            var gm = Gm();
            var im = StaticInstance<InteractionManager>.Instance;
            if (gm == null || gm.PlayerUnit == null || im == null) { Plugin.Log.LogWarning("[armory] lay out: no level any more"); laying = null; yield break; }
            center = gm.PlayerUnit.transform.position;
            float yaw = gm.PlayerScript.cameraControls.eulerAngles.y + VR.HeadRig.HeadRotation.eulerAngles.y;
            var spots = Spots(gm, center, yaw, all.Count, out int rings);
            var missing = new List<string>();
            for (int i = 0; i < all.Count; i++)
            {
                var s = new Spot { Def = all[i], N = i + 1 };
                if (i >= spots.Count) { missing.Add(Id(all[i])); continue; }
                s.Home = spots[i];
                rack.Add(s);
            }
            int spawned = 0, failed = 0;
            for (int i = 0; i < rack.Count; i++)
            {
                if (Place(im, rack[i])) spawned++;
                else failed++;
                if (i % 4 == 3) yield return null; // a few a frame
            }
            foreach (var s in rack)
                Plugin.Log.LogInfo($"[armory] rack n={s.N} id={Id(s.Def)} type={s.Def.weaponType} at {V(s.Home)} {Dist(s.Home):0.0} m {Bearing(s.Home, yaw):0} deg{(s.Pickup == null ? " NOT SPAWNED" : "")}");
            Plugin.Log.LogInfo($"[armory] laid out {spawned} of {all.Count} weapons around {V(center)} facing {Mathf.Repeat(yaw, 360f):0} deg on {rings} ring(s)" +
                               $"{(failed > 0 ? $", {failed} refused by the game" : "")}{(missing.Count > 0 ? $", no room for {missing.Count}: {string.Join(" ", missing)} (next / prev hand them over)" : "")}");
            laying = null;
        }

        private float Dist(Vector3 p) { Vector3 d = p - center; d.y = 0f; return d.magnitude; }

        private float Bearing(Vector3 p, float yaw)
        {
            Vector3 d = p - center;
            return Mathf.DeltaAngle(yaw, Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg);
        }

        /// <summary>Spots on rings around the feet, from straight ahead and clockwise; a ring's spots must be on the
        /// player's floor (within 60 cm of the feet), in view of the chest and with room around them. Rings 2.4 m apart
        /// keep the next ring's pickups out of reach while taking one (the game picks the one most straight ahead, at
        /// eye height, within its reach); half-way rings fill in only if the full ones run out of room.</summary>
        private static List<Vector3> Spots(GameManager gm, Vector3 feet, float yaw, int need, out int rings)
        {
            var spots = new List<Vector3>();
            int mask = gm.geometryMask;
            Vector3 chest = feet + Vector3.up * 1.2f;
            var radii = new List<float>();
            for (float r = FirstRing; r <= MaxRadius + 0.01f; r += RingStep) radii.Add(r);
            for (float r = FirstRing + RingStep * 0.5f; r <= MaxRadius + 0.01f; r += RingStep) radii.Add(r);
            rings = 0;
            foreach (float r in radii)
            {
                if (spots.Count >= need) break;
                int n = Mathf.Max(6, Mathf.FloorToInt(2f * Mathf.PI * r / Spacing));
                float step = 360f / n;
                int before = spots.Count;
                for (int i = 0; i < n && spots.Count < need; i++)
                {
                    Vector3 dir = Quaternion.Euler(0f, yaw + i * step, 0f) * Vector3.forward;
                    Vector3 flat = feet + dir * r;
                    if (!Physics.Raycast(flat + Vector3.up * 1.0f, Vector3.down, out RaycastHit floor, 2.0f, mask, QueryTriggerInteraction.Ignore)) continue;
                    if (Mathf.Abs(floor.point.y - feet.y) > 0.6f) continue;
                    if (Physics.Linecast(chest, floor.point + Vector3.up * 0.6f, mask, QueryTriggerInteraction.Ignore)) continue;
                    if (Physics.CheckSphere(floor.point + Vector3.up * 0.55f, 0.3f, mask, QueryTriggerInteraction.Ignore)) continue;
                    bool crowded = false;
                    foreach (var s in spots) if ((s - floor.point).sqrMagnitude < Spacing * Spacing * 0.64f) { crowded = true; break; }
                    if (crowded) continue;
                    spots.Add(floor.point);
                }
                if (spots.Count > before) rings++;
            }
            return spots;
        }

        /// <summary>The weapon's pickup at its spot, by the game's own drop code.</summary>
        private bool Place(InteractionManager im, Spot s, float delay = 0f)
        {
            Pickup p;
            try { p = im.SpawnPickup(s.Home + Vector3.up * 0.4f, false, s.Def, null, null, null, delay); }
            catch (Exception e) { Plugin.Log.LogWarning($"[armory] {Id(s.Def)} not laid out: {e.GetType().Name}: {e.Message}"); return false; }
            if (p == null) { Plugin.Log.LogWarning($"[armory] {Id(s.Def)} refused by the game (not allowed in game)"); return false; }
            s.Pickup = p;
            byPickup[p] = s;
            return true;
        }

        private IEnumerator Respawn(Spot s)
        {
            yield return Wait(0.8f);
            var im = StaticInstance<InteractionManager>.Instance;
            if (!on || im == null || !rack.Contains(s) || s.Pickup != null) yield break;
            if (Place(im, s, 0.5f)) Plugin.Log.LogInfo($"[armory] back on the rack: {Id(s.Def)}");
        }

        // ---- The game's pickup

        // InteractionManager.ExecutePickup (the game's interact on a pickup, its automatic pickup too): one of the
        // rack's goes to the hand instead of the backpack. Anything else, or any failure here: the game's own code.
        private static bool ExecutePickupPrefix(Pickup pickup, ref bool __result)
        {
            try
            {
                var a = instance;
                if (a == null || !a.on || pickup == null || !a.byPickup.TryGetValue(pickup, out var s) || pickup.ItemSO != s.Def) return true;
                __result = a.Take(pickup, s);
                return false;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"[armory] pickup left to the game: {e.GetType().Name}: {e.Message}");
                return true;
            }
        }

        private bool Take(Pickup p, Spot s)
        {
            float from = Dist(p.transform.position);
            byPickup.Remove(p);
            s.Pickup = null;
            StaticInstance<InteractionManager>.Instance.RemovePickup(p); // as the game's pickup does; its caller forgets it
            Plugin.Log.LogInfo($"[armory] taken from the rack: {Id(s.Def)} (n={s.N}) at {from:0.0} m from the centre");
            cursor = s.N - 1;
            Hand(s.Def, "rack");
            StartCoroutine(Respawn(s));
            return true;
        }

        // ---- Into the hand

        private void Hand(WeaponSO def, string why)
        {
            pending.Enqueue(new KeyValuePair<WeaponSO, string>(def, why));
            if (worker == null) worker = StartCoroutine(Work());
        }

        /// <summary>One weapon at a time, each step guarded: a failure is logged and the next one still runs.</summary>
        private IEnumerator Work()
        {
            while (pending.Count > 0)
            {
                var job = pending.Dequeue();
                var e = Equip(job.Key, job.Value);
                while (true)
                {
                    object cur;
                    try
                    {
                        if (!e.MoveNext()) break;
                        cur = e.Current;
                    }
                    catch (Exception x)
                    {
                        Plugin.Log.LogWarning($"[armory] {Id(job.Key)} not handed over: {x.GetType().Name}: {x.Message}");
                        break;
                    }
                    yield return cur;
                }
            }
            worker = null;
        }

        private IEnumerator Equip(WeaponSO def, string why)
        {
            var gm = Gm();
            if (gm == null || gm.PlayerScript == null || gm.PlayerUnit == null) throw new Exception("not in a level");
            var em = gm.EquipmentManager;
            var ui = StaticInstance<UIManager>.Instance;
            var pd = ui.Paperdoll;
            var held = em.weaponCurrentSlot;
            InventorySlot slot = InventorySlot.None;
            var heldUi = held != InventorySlot.None ? pd.GetSlot(held) : null;
            if (heldUi != null && heldUi.slotType == def.slotType) slot = held;
            if (slot == InventorySlot.None) slot = em.GetFreeSlotOfType(def.slotType);
            if (slot == InventorySlot.None) { var first = pd.GetSlotOfType(def.slotType); if (first != null) slot = first.exactSlot; }
            var slotUi = slot != InventorySlot.None ? pd.GetSlot(slot) : null;
            if (slotUi == null) throw new Exception("no paperdoll slot for " + def.slotType);
            bool blade = def.slotType == SlotType.BasicMelee;

            if (held == slot)
            {
                em.ChangeWeapon(InventorySlot.None, true);
                yield return Wait(0.25f);
            }
            var old = slotUi.itemInSlot;
            string replaced = "-";
            if (old != null)
            {
                replaced = Id(old.itemDefinition);
                em.RemoveUsableFromHands(old); // its instance goes too: the game only takes the held one out of the hands
                if (ours.Remove(old))
                {
                    old.GetRemovedByExternalFactor("armory");
                    replaced += " (back on the rack)";
                }
                else
                {
                    old.DropFromPlayer(); // the game's own drop, as from the inventory: on the floor where the player looks
                    if (slotUi.itemInSlot == old) throw new Exception($"{replaced} cannot leave {slot} (locked slot)");
                    replaced += " (dropped on the floor)";
                }
                yield return null;
                yield return null;
            }
            ui.InventoryUI.SpawnItemInSlot(def, slot, null);
            var item = pd.GetSlot(slot).itemInSlot;
            if (item == null || item.itemDefinition != def) throw new Exception($"{Id(def)} did not land in {slot}");
            ours.RemoveWhere(x => x == null);
            ours.Add(item);
            FullDurability(item);
            var go = em.GetInstancedInventoryItem(item);
            var h = go != null ? go.GetComponent<Holdable>() : null;
            var weapon = h as Weapon;
            Fill(weapon);
            var res = item.UsesResource;
            if (res != WorldResources.None) TopUp(gm, res, true);
            // A blade waits on the grip like any blade; anything else is drawn (with empty hands the game already has).
            if (!blade && em.weaponCurrentSlot != slot) em.ChangeWeapon(slot, true);
            if (blade && em.weaponCurrentSlot == InventorySlot.None && held != InventorySlot.None && held != slot && em.GetItemAtSlot(held) != null)
                em.ChangeWeapon(held, true);
            try { ui.PlayerBackpackGrid.PlayPickupNote(def); } catch { } // the game's pickup sound and loot line
            Plugin.Log.LogInfo($"[armory] in hand ({why}): {Id(def)} \"{def.displayName}\" slot={slot} replaced={replaced} " +
                               $"holdable={(h != null ? h.name.Replace(' ', '_') : "-")} drawn={(em.weaponCurrentSlot == slot ? 1 : 0)} resource={res} " +
                               $"stored={(weapon != null ? weapon.GetStoredAmmo() : 0)} mag={(weapon != null ? weapon.iAmmoCurrent + "/" + weapon.iAmmoMax : "-")} " +
                               $"durability={item.DurabilityCurrent}/{item.DurabilityMax}");
        }

        // New items roll 20-100% durability, and wear shows on the model: all at (nearly) full. Set directly, never
        // through ModifyDurability (an achievement listens there). As the weapon gallery does.
        private static void FullDurability(InventoryItem item)
        {
            try
            {
                if (!item.HasDurability) return;
                float old = item.stats.GetAttribute(ItemAttributes.Durability);
                float full = Mathf.Max(1, item.DurabilityMax - 1);
                if (old >= full) return;
                item.stats.SetAttributeBaseValue(ItemAttributes.Durability, full);
                item.OnDurabilityChange(full, old);
            }
            catch (Exception e) { Plugin.Log.LogWarning("[armory] durability not set: " + e.Message); }
        }

        /// <summary>A full magazine (throwables: a stack of three or more).</summary>
        private static void Fill(Weapon w)
        {
            if (w == null || w.IsMelee) return;
            int want = w is ThrowableWeapon ? Mathf.Max(3, Mathf.Min(w.iAmmoMax, 10)) : w.iAmmoMax;
            if (want <= 0 || w.iAmmoCurrent >= want) return;
            w.iAmmoCurrent = want;
            try { w.UpdateAmmo(); } catch (Exception e) { Plugin.Log.LogWarning("[armory] ammo display: " + e.Message); }
        }

        // ---- Next / previous / give

        private string Step(int d)
        {
            var all = Weapons();
            if (all.Count == 0) return "No weapons in the item database";
            // From the last one the armory handed over (a blade goes on the grip and leaves the gun in hand), else
            // from the one in hand.
            int now = cursor >= 0 && cursor < all.Count ? cursor : HeldIndex(all);
            int i = now < 0 ? (d > 0 ? 0 : all.Count - 1) : ((now + d) % all.Count + all.Count) % all.Count;
            cursor = i;
            Hand(all[i], d > 0 ? "next" : "prev");
            return $"{all[i].displayName} ({i + 1} of {all.Count})";
        }

        private string Give(string s)
        {
            var all = Weapons();
            var w = Find(all, s, out int n);
            cursor = n - 1;
            Hand(w, "give");
            return $"{Id(w)} ({n} of {all.Count}) on its way to the hand";
        }

        private static int HeldIndex(List<WeaponSO> all)
        {
            var em = Gm()?.EquipmentManager;
            var h = em != null ? em.CurrentHoldable : null;
            if (h == null) return -1;
            var item = em.GetItemAtSlot(em.weaponCurrentSlot);
            if (item == null) return -1;
            for (int i = 0; i < all.Count; i++) if (all[i] == item.itemDefinition) return i;
            return -1;
        }

        // ---- Test hooks: the rack's pickups through the game's code

        private Spot RackSpot(string s)
        {
            var all = Weapons();
            var def = Find(all, s, out _);
            var spot = rack.FirstOrDefault(x => x.Def == def);
            if (spot == null) throw new Exception($"{Id(def)} is not on the rack (armory on first, or no room for it)");
            if (spot.Pickup == null) throw new Exception($"{Id(def)} is not back on the rack yet");
            return spot;
        }

        /// <summary>The rack's pickup run through the game's own ExecutePickup (patched as for a real press), then
        /// forgotten as its caller does.</summary>
        private string TakeCommand(string s)
        {
            var spot = RackSpot(s);
            var im = StaticInstance<InteractionManager>.Instance;
            var p = spot.Pickup;
            bool taken = im.ExecutePickup(p);
            if (taken) Forget(im, p);
            return taken ? $"{Id(spot.Def)} taken through the game's pickup" : $"the game kept {Id(spot.Def)} on the floor";
        }

        /// <summary>Stands the player 1.4 m from that pickup on the centre's side, facing it (away from the centre), for
        /// a real press of interact: which pickup the game chooses is the game's.</summary>
        private string Face(string s)
        {
            var spot = RackSpot(s);
            var gm = Gm();
            Vector3 at = spot.Pickup.transform.position;
            Vector3 d = at - center;
            d.y = 0f;
            if (d.sqrMagnitude < 0.01f) d = Vector3.forward;
            d.Normalize();
            Vector3 stand = at - d * 1.4f;
            stand.y = center.y;
            if (Physics.Raycast(stand + Vector3.up * 1.0f, Vector3.down, out RaycastHit floor, 2.0f, gm.geometryMask, QueryTriggerInteraction.Ignore)) stand.y = floor.point.y;
            float yaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
            gm.PlayerUnit.TeleportTo(stand);
            gm.PlayerScript.playerCamController.SetRotationAngles(0f, yaw);
            return $"facing {Id(spot.Def)} (n={spot.N}) from 1.4 m, yaw {Mathf.Repeat(yaw, 360f):0}";
        }

        // ---- Targets and ammo

        private string Dummy()
        {
            // The hub's straw target first (it shows the damage dealt), else an enemy: with the player invulnerable,
            // enemies leave it alone and make targets too.
            string r = TestBench.Spawn("TargetDummy");
            if (!r.EndsWith("in front of you")) r = TestBench.Spawn("GoblinSpearman") + " (no target dummy: " + r + ")";
            Plugin.Log.LogInfo("[armory] target: " + r);
            return r;
        }

        private static Dictionary<ushort, string> unitNames;

        /// <summary>The player's health and invulnerability, then the living units within 20 m (UnitIds name,
        /// distance, health): the targets.</summary>
        private static string Near()
        {
            var gm = Gm();
            if (gm == null || gm.PlayerUnit == null || gm.aliveNpcs == null) return "Units: no level.";
            var pu = gm.PlayerUnit;
            string player = string.Format(Inv, "Player {0:0} hp, invulnerable {1}.", pu.Stats != null ? pu.Stats.GetStatus(EntityAttributes.Status_CurrentHealth) : -1f, pu.isInvulnerable ? "yes" : "no");
            if (unitNames == null)
            {
                unitNames = new Dictionary<ushort, string>();
                foreach (var f in typeof(UnitIds).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                    if (f.GetValue(null) is UnitId id && !unitNames.ContainsKey(id.value)) unitNames[id.value] = f.Name;
            }
            Vector3 me = gm.PlayerUnit.transform.position;
            var list = new List<KeyValuePair<float, string>>();
            foreach (var n in gm.aliveNpcs)
            {
                if (n == null || !n.gameObject.activeInHierarchy) continue;
                float d = Vector3.Distance(n.transform.position, me);
                if (d > 20f) continue;
                string name = n.unitSO != null && unitNames.TryGetValue(n.unitSO.id.value, out string s) ? s : n.name.Replace("(Clone)", "").Trim();
                float hp = n.Stats != null ? n.Stats.GetStatus(EntityAttributes.Status_CurrentHealth) : -1f;
                list.Add(new KeyValuePair<float, string>(d, string.Format(Inv, "{0} {1:0.0} m {2:0} hp", name, d, hp)));
            }
            return player + (list.Count == 0 ? " Units within 20 m: none." : " Units within 20 m: " + string.Join(", ", list.OrderBy(x => x.Key).Take(10).Select(x => x.Value)) + ".");
        }

        /// <summary>Every ammo type (and any other resource a weapon uses) filled as far as the game allows.</summary>
        private string Ammo(bool log)
        {
            var gm = Gm();
            if (gm == null || gm.PlayerUnit == null) return "Not in a level";
            var parts = new List<string>();
            foreach (var res in AmmoTypes())
            {
                string name = res.ToString().Replace("Resource_Ammo_", "").Replace("Resource_", "");
                try { parts.Add($"{name}={TopUp(gm, res, true)}"); }
                catch (Exception e) { parts.Add($"{name}=failed"); Plugin.Log.LogWarning($"[armory] {res} not filled: {e.GetType().Name}: {e.Message}"); }
            }
            string text = string.Join(" ", parts);
            if (log) Plugin.Log.LogInfo("[armory] ammo refilled: " + text);
            return log ? "Ammo full: " + text : text;
        }

        private List<WorldResources> ammoTypes;

        /// <summary>The ammo types, and any other resource a weapon uses (read once the item database is there).</summary>
        private List<WorldResources> AmmoTypes()
        {
            if (ammoTypes != null) return ammoTypes;
            var set = new HashSet<WorldResources>();
            foreach (WorldResources r in Enum.GetValues(typeof(WorldResources)))
                if (r.ToString().StartsWith("Resource_Ammo_")) set.Add(r);
            try
            {
                foreach (var w in WeaponGallery.Weapons(null)) if (w.usesResource != WorldResources.None) set.Add(w.usesResource);
                ammoTypes = set.OrderBy(r => (int)r).ToList();
                return ammoTypes;
            }
            catch { return set.OrderBy(r => (int)r).ToList(); } // no item database yet: the ammo types alone, read again later
        }

        /// <summary>Fills one resource (force) or tops it up once it is under half of what the last fill reached;
        /// returns what the player has now.</summary>
        private int TopUp(GameManager gm, WorldResources res, bool force)
        {
            var stats = gm.PlayerUnit.Stats;
            int now = stats.GetWorldResource(res);
            filledTo.TryGetValue(res, out int full);
            if (!force && now * 2 >= full) return now;
            stats.ModifyWorldResource(res, 9999);
            now = stats.GetWorldResource(res);
            filledTo[res] = now;
            return now;
        }

        // ---- Each frame

        private void Update()
        {
            if (!on) return;
            var gm = Gm();
            if (gm == null) return;
            bool loading = gm.gameState == GameState.Loading;
            if (loading && !wasLoading && rack.Count > 0)
            {
                // The level's pickups go with it: nothing to take away, only to forget.
                rack.Clear();
                byPickup.Clear();
                if (laying != null) { StopCoroutine(laying); laying = null; }
                Plugin.Log.LogInfo("[armory] new level: the rack stays behind (still on: invulnerable, ammo topped up; lay out again to have it here)");
            }
            wasLoading = loading;
            if (loading || gm.PlayerUnit == null) return;
            if (!gm.PlayerUnit.isInvulnerable) gm.PlayerUnit.SetInvulnerable(true);
            if (Time.unscaledTime < nextTick) return;
            nextTick = Time.unscaledTime + 1f;
            try { foreach (var res in AmmoTypes()) TopUp(gm, res, false); }
            catch (Exception e) { Plugin.Log.LogWarning("[armory] ammo top-up: " + e.Message); nextTick = Time.unscaledTime + 30f; }
        }

        private string StatusText()
        {
            int there = rack.Count(s => s.Pickup != null);
            var em = Gm()?.EquipmentManager;
            var item = em != null && em.weaponCurrentSlot != InventorySlot.None ? em.GetItemAtSlot(em.weaponCurrentSlot) : null;
            string hand = item != null ? item.itemDefinition.displayName : "nothing";
            return rack.Count > 0
                ? $"Out: {there} of {rack.Count} weapons on the floor around you. In hand: {hand}. You cannot be hurt."
                : $"Out, nothing laid out in this level. In hand: {hand}. You cannot be hurt.";
        }

        // ---- Helpers

        private static IEnumerator Wait(float s)
        {
            float until = Time.unscaledTime + s;
            while (Time.unscaledTime < until) yield return null;
        }

        private static GameManager Gm() => StaticInstance<GameManager>.Instance;
        private static string V(Vector3 v) => string.Format(Inv, "({0:0.00},{1:0.00},{2:0.00})", v.x, v.y, v.z);
    }
}
