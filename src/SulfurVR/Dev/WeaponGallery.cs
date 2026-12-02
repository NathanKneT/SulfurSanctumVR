using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.Dev
{
    // Weapon gallery (test mode only, flat and VR): each weapon of the game goes straight into its paperdoll slot (the
    // one there before is removed, the backpack is never used), with full durability, its ammo and a full magazine,
    // then its phases play at the same spot and view and the game saves its own window at fixed moments of each:
    //   draw     the first draw (with its cocking), then the idle stance
    //   fire     the first shot, mid-burst for automatics, the recoil settling (throwables: charge and throw; melee:
    //            the strike after the charge held through the draw)
    //   reload   from an empty magazine
    //   ads      flat only: sights raised, one shot fired through them
    //   inspect  the game's inspect animation
    //   side     VR only: the fake hand turns the weapon to show its side
    // Shots are <id>-<shot>-flat.png (flat) or <id>-<shot>-window.png (VR: the game window's eye view). In VR some
    // shots are also asked of the test runner as headset grabs through BepInEx\config\SulfurVR.capreq ("capture
    // <id>-<shot>"); "done <id>" ends each weapon there, in both modes, so the runner's "serve" step moves on.
    // Each shot logs where the game's off-hand glove is against the weapon ("[gallery] hold"), and each phase sums
    // it over all its frames ("[gallery] phase"): the flat game's one- or two-handed hold, read by the contact sheets.
    //   gallery list [tsv path]     every player weapon of the item database ([gallery] weapon lines, optional TSV)
    //   gallery out <dir>           where the shots go (absolute; needed before begin, run and load)
    //   gallery begin [x y z yaw [pitch]]   invulnerable, no idle inspect, at this spot (or the given one) facing
    //                               its most open direction
    //   gallery run <id> [phases]   load the weapon and play its phases (all by default); gallery load <id> only loads.
    //                               A run that cannot start still writes "done <id> failed" for the runner.
    //   gallery stop | hold
    //   gallery end                 invulnerability and the spot off; the loadout stays as the gallery left it (the
    //                               runner restores the test saves after the run)
    // "[gallery] awaiting start" and "[gallery] level ready" in the log let steps wait for the load.
    internal sealed class WeaponGallery : MonoBehaviour
    {
        private const string Usage = "gallery list [tsv] | out <dir> | begin [x y z yaw [pitch]] | end | load <id> | run <id> [phases] | stop | hold";
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static string CapReqPath => Path.Combine(Paths.ConfigPath, "SulfurVR.capreq");

        // Asked of the headset too (VR): a few per phase, far enough apart for the runner's grab to keep up.
        private static readonly HashSet<string> HeadsetShots = new HashSet<string> { "draw-b", "idle", "fire-a", "fire-c", "fire-d", "reload-b", "inspect-b", "side" };

        private enum Kind { Gun, Throwable, Melee }

        private string outDir; // set by "gallery out" (never a default inside the game's folder)
        private bool active, spotSet, meleeHold, gunSide, loaded;
        private Vector3 spotPos;
        private float spotYaw, spotPitch;
        private Coroutine running;
        private string runningId;
        private int runSerial, finishedSerial; // a sequence that ends inside StartCoroutine is never stored as running
        private int shotsTaken;
        private InventorySlot currentSlot = InventorySlot.None;
        private readonly List<string> capQueue = new List<string>();
        private float menuSince = -1f, nextMenuCheck, readySince = -1f;
        private bool menuLogged, awaitingLogged, levelArmed;
        private static Dictionary<ushort, string> idNames;

        private void Awake()
        {
            DevCommands.Register("gallery", Command);
            // Run-Gallery.ps1 looks for this text in the installed DLL: a build with these step and runner rules.
            Plugin.Log.LogInfo("[gallery] commands ready (v2)");
        }

        private string Command(string[] a)
        {
            if (a.Length == 0) throw new Exception(Usage);
            string rest = string.Join(" ", a.Skip(1));
            switch (a[0])
            {
                case "list": return List(rest.Length > 0 ? rest : null);
                case "out":
                    if (rest.Length == 0) throw new Exception("gallery out <dir>");
                    if (!Path.IsPathRooted(rest)) throw new Exception("gallery out needs an absolute folder: " + rest);
                    Directory.CreateDirectory(rest);
                    outDir = rest;
                    return "shots go to " + outDir;
                case "begin": return Begin(a.Skip(1).ToArray());
                case "end": return End();
                case "load":
                case "run":
                {
                    if (a.Length < 2) throw new Exception(Usage);
                    string tag = a[1];
                    try
                    {
                        if (outDir == null) throw new Exception("no output folder: gallery out <dir> first");
                        var w = Find(tag);
                        bool loadOnly = a[0] == "load";
                        string[] phases = loadOnly ? new string[0] : a.Skip(2).ToArray();
                        Launch(w, phases, loadOnly, tag);
                        return loadOnly ? "loading " + IdName(w) : $"running {IdName(w)} ({string.Join(",", phases.Length > 0 ? phases : DefaultPhases(w))})";
                    }
                    catch (Exception e)
                    {
                        // The runner's "serve <tag>" waits for this line: without it the weapon costs its whole timeout.
                        Request($"done {tag} failed");
                        Plugin.Log.LogWarning($"[gallery] done {tag} shots=0 failed: {e.Message}");
                        throw;
                    }
                }
                case "stop": Abort(); return "stopped";
                case "hold": return HoldText(Measure());
                default: throw new Exception(Usage);
            }
        }

        // ---- The weapon list

        private static ItemDatabase Db()
        {
            var loading = StaticInstance<AsyncAssetLoading>.Instance;
            var db = loading != null ? loading.itemDatabase : null;
            if (db == null) throw new Exception("no item database yet");
            return db;
        }

        /// <summary>The player's weapons as the game's own tools and inventory see them (usable by the player, not
        /// deprecated, in the build, not marked unused), by item id; the others go to <paramref name="skipped"/> with the reason.</summary>
        internal static List<WeaponSO> Weapons(List<string> skipped)
        {
            var list = new List<WeaponSO>();
            foreach (var def in Db().GetRawList())
            {
                if (!(def is WeaponSO w)) continue;
                string why = !w.usableByPlayer ? "not usable by the player" : w.deprecated ? "deprecated" :
                             !w.AllowedInGame ? "not in the build" : w.prefab == null ? "no prefab" :
                             IsUnused(w) ? "unused" : null;
                if (why != null) { skipped?.Add($"{IdName(w)} \"{w.displayName}\" ({why})"); continue; }
                list.Add(w);
            }
            return list.OrderBy(w => w.id.value).ToList();
        }

        private static bool IsUnused(WeaponSO w)
        {
            bool Marked(string s) => !string.IsNullOrEmpty(s) &&
                (s.IndexOf("NOT_USED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 s.IndexOf("NotUse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 s.StartsWith("ZZ_OLD_", StringComparison.OrdinalIgnoreCase));
            return Marked(IdName(w)) || Marked(w.name) || Marked(w.displayName) || (w.prefab != null && Marked(w.prefab.name));
        }

        private static WeaponSO Find(string s)
        {
            foreach (var def in Db().GetRawList())
            {
                if (!(def is WeaponSO w)) continue;
                string n = IdName(w);
                if (string.Equals(n, s, StringComparison.OrdinalIgnoreCase) || string.Equals(n, "Weapon_" + s, StringComparison.OrdinalIgnoreCase) ||
                    w.id.value.ToString(Inv) == s) return w;
            }
            throw new Exception("no weapon " + s);
        }

        /// <summary>The item's field name in ItemIds (Weapon_Socom9): what step files use.</summary>
        internal static string IdName(ItemDefinition d)
        {
            if (idNames == null)
            {
                idNames = new Dictionary<ushort, string>();
                foreach (var f in typeof(ItemIds).GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    if (f.FieldType != typeof(ItemId)) continue;
                    var id = (ItemId)f.GetValue(null);
                    if (!idNames.ContainsKey(id.value)) idNames[id.value] = f.Name;
                }
            }
            return idNames.TryGetValue(d.id.value, out var name) ? name : d.name;
        }

        private static List<KeyValuePair<string, string>> Fields(WeaponSO w)
        {
            bool auto = w.baseAttributes != null && w.baseAttributes.Any(c => c.attribute == ItemAttributes.FullAuto && c.value > 0f);
            string local;
            try { local = w.LocalizedDisplayName ?? ""; } catch { local = ""; }
            KeyValuePair<string, string> F(string k, string v) => new KeyValuePair<string, string>(k, v ?? "");
            return new List<KeyValuePair<string, string>>
            {
                F("id", IdName(w)), F("value", w.id.value.ToString(Inv)), F("name", w.displayName), F("local", local),
                F("type", w.weaponType.ToString()), F("slot", w.slotType.ToString()), F("caliber", w.caliber.ToString()),
                F("ammo", w.usesResource.ToString()), F("mag", w.iAmmoMax.ToString(Inv)), F("rpm", w.rpm.ToString(Inv)),
                F("auto", B(auto)), F("ads", B(w.adsEnabled)), F("reloadbtn", B(w.reloadWithButton)), F("shells", B(w.keepLoadingIfRoom)),
                F("trigger", B(w.firesByTrigger)), F("startsempty", B(w.startsEmpty)), F("class", w.weightClass.ToString()),
                F("prefab", w.prefab != null ? w.prefab.name : "-"),
            };
        }

        private static readonly HashSet<string> Quoted = new HashSet<string> { "name", "local", "prefab" };

        private static string Info(WeaponSO w) =>
            string.Join(" ", Fields(w).Select(f => f.Key + "=" + (Quoted.Contains(f.Key) ? "\"" + f.Value.Replace("\"", "'") + "\"" : f.Value)));

        private static string List(string tsv)
        {
            var skipped = new List<string>();
            var all = Weapons(skipped);
            var sb = new StringBuilder();
            int n = 0;
            foreach (var w in all)
            {
                var fields = Fields(w);
                if (n == 0) sb.Append("n\t").Append(string.Join("\t", fields.Select(f => f.Key))).Append('\n');
                n++;
                Plugin.Log.LogInfo($"[gallery] weapon n={n} {Info(w)}");
                sb.Append(n.ToString(Inv)).Append('\t').Append(string.Join("\t", fields.Select(f => f.Value.Replace('\t', ' ')))).Append('\n');
            }
            foreach (var s in skipped) Plugin.Log.LogInfo("[gallery] skipped " + s);
            if (tsv != null)
            {
                string dir = Path.GetDirectoryName(tsv);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(tsv, sb.ToString(), new UTF8Encoding(false));
            }
            return $"{all.Count} player weapons, {skipped.Count} skipped{(tsv != null ? ", written to " + tsv : "")}";
        }

        // ---- The spot

        private string Begin(string[] a)
        {
            var gm = Gm();
            var p = gm != null ? gm.PlayerScript : null;
            if (p == null || gm.PlayerUnit == null) throw new Exception("not in a level");
            if (outDir == null) throw new Exception("no output folder: gallery out <dir> first");
            Directory.CreateDirectory(outDir);
            active = true;
            gm.PlayerUnit.SetInvulnerable(true);
            float open = -1f;
            if (a.Length >= 4)
            {
                spotPos = new Vector3(Num(a[0]), Num(a[1]), Num(a[2]));
                spotYaw = Num(a[3]);
                spotPitch = a.Length > 4 ? Num(a[4]) : 0f;
                gm.PlayerUnit.TeleportTo(spotPos);
            }
            else
            {
                spotPos = gm.PlayerUnit.transform.position;
                spotYaw = OpenYaw(gm, spotPos, out open);
                spotPitch = 0f;
            }
            spotSet = true;
            p.playerCamController.SetRotationAngles(spotPitch, spotYaw);
            Plugin.Log.LogInfo(I($"[gallery] begin mode={Mode} xr={VR.XRBoot.Active} xrsettings={UnityEngine.XR.XRSettings.enabled} xrdevice=\"{UnityEngine.XR.XRSettings.loadedDeviceName}\" handrig={Hands.HandRig.Instance != null} screen={Screen.width}x{Screen.height} out=\"{outDir}\""));
            Plugin.Log.LogInfo(I($"[gallery] spot pos={V(spotPos)} yaw={spotYaw:0} pitch={spotPitch:0} open_m={open:0.0}"));
            return I($"gallery on ({Mode}) at {V(spotPos)}, yaw {spotYaw:0}");
        }

        /// <summary>The heading with the most room in front (the shortest of three rays 15 degrees apart, at eye
        /// height against the level's geometry): nothing close behind the weapon.</summary>
        private static float OpenYaw(GameManager gm, Vector3 feet, out float open)
        {
            Vector3 eye = feet + Vector3.up * 1.4f;
            var d = new float[24];
            for (int i = 0; i < 24; i++)
            {
                Vector3 dir = Quaternion.Euler(0f, i * 15f, 0f) * Vector3.forward;
                d[i] = Physics.Raycast(eye, dir, out RaycastHit hit, 40f, gm.geometryMask, QueryTriggerInteraction.Ignore) ? hit.distance : 40f;
            }
            int best = 0;
            open = -1f;
            for (int i = 0; i < 24; i++)
            {
                float m = Mathf.Min(d[i], Mathf.Min(d[(i + 23) % 24], d[(i + 1) % 24]));
                if (m > open) { open = m; best = i; }
            }
            return best * 15f;
        }

        private string End()
        {
            Abort();
            active = false;
            spotSet = false;
            var gm = Gm();
            if (gm != null && gm.PlayerUnit != null) gm.PlayerUnit.SetInvulnerable(false);
            Flush();
            return "gallery off";
        }

        // ---- Sequencing

        /// <summary>Starts a weapon's sequence; <paramref name="tag"/> is the id as asked, which its "done" line
        /// carries back to the runner.</summary>
        private void Launch(WeaponSO w, string[] phases, bool loadOnly, string tag)
        {
            Abort();
            int serial = ++runSerial;
            runningId = tag;
            var co = StartCoroutine(Guard(Sequence(w, phases, loadOnly), tag, serial));
            // A sequence that failed before its first frame has already finished inside StartCoroutine: storing it
            // would make the next run or end report it a second time, as aborted.
            if (finishedSerial != serial) running = co;
        }

        private void Abort()
        {
            if (running == null) return;
            StopCoroutine(running);
            running = null;
            finishedSerial = runSerial;
            Finish(runningId, "aborted");
        }

        /// <summary>Runs the nested steps itself, so a phase that throws is logged and skipped, everything is let go
        /// before the next one, and the weapon always ends with "done".</summary>
        private IEnumerator Guard(IEnumerator root, string id, int serial)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(root);
            int errors = 0;
            while (stack.Count > 0)
            {
                var top = stack.Peek();
                bool moved;
                object cur = null;
                try
                {
                    moved = top.MoveNext();
                    if (moved) cur = top.Current;
                }
                catch (Exception e)
                {
                    errors++;
                    Plugin.Log.LogWarning($"[gallery] error id={id}: {e.GetType().Name}: {e.Message}");
                    stack.Pop();
                    Release();
                    continue;
                }
                if (!moved) { stack.Pop(); continue; }
                if (cur is IEnumerator nested) { stack.Push(nested); continue; }
                yield return cur;
            }
            if (serial == runSerial) running = null;
            finishedSerial = serial;
            Finish(id, errors == 0 ? "ok" : "errors=" + errors);
        }

        private void Finish(string id, string how)
        {
            Release();
            Request("done " + id);
            Plugin.Log.LogInfo($"[gallery] done {id} shots={shotsTaken} {how}");
        }

        /// <summary>Lets go of everything a phase may hold: trigger, melee charge, sights, the fake hand's turn.</summary>
        private void Release()
        {
            var em = Em();
            try { if (em != null) em.ReleaseTrigger(); } catch { }
            if (meleeHold) { meleeHold = false; if (em != null) em.meleeInputCooldown = 0f; }
            if (Vr)
            {
                try { SulfurVR.Input.VirtualGamepad.HoldFire(0f); } catch { }
                if (gunSide) { gunSide = false; Cmd("handfake on"); }
            }
            try { if (em != null && em.IsAimingDownSight) em.UnsightWeapon(false); } catch { }
        }

        private static Kind KindOf(WeaponSO w) => w.slotType == SlotType.BasicMelee ? Kind.Melee : w.IsThrowable ? Kind.Throwable : Kind.Gun;

        private static string[] DefaultPhases(WeaponSO w)
        {
            var l = new List<string> { "draw" };
            switch (KindOf(w))
            {
                case Kind.Melee:
                    if (Vr) l.Add("side");
                    l.Add("fire");
                    break;
                case Kind.Throwable:
                    l.Add("inspect");
                    if (Vr) l.Add("side");
                    l.Add("fire");
                    break;
                default:
                    l.Add("fire");
                    if (!w.IsMelee && w.reloadWithButton && w.iAmmoMax > 0) l.Add("reload");
                    if (!Vr && !w.IsMelee && w.adsEnabled) l.Add("ads");
                    l.Add("inspect");
                    if (Vr) l.Add("side");
                    break;
            }
            return l.ToArray();
        }

        private IEnumerator Sequence(WeaponSO w, string[] phases, bool loadOnly)
        {
            string id = IdName(w);
            shotsTaken = 0;
            loaded = false;
            Plugin.Log.LogInfo($"[gallery] info {Info(w)}");
            yield return Load(w);
            if (!loaded || loadOnly) yield break;
            string[] plan = phases.Length > 0 ? phases : DefaultPhases(w);
            Plugin.Log.LogInfo($"[gallery] start id={id} mode={Mode} kind={KindOf(w)} phases={string.Join(",", plan)}");
            foreach (string ph in plan)
            {
                yield return Wait(0.3f);
                switch (ph)
                {
                    case "draw": yield return Draw(w); break;
                    case "fire": yield return Fire(w); break;
                    case "reload": yield return Reload(w); break;
                    case "ads": yield return Ads(w); break;
                    case "inspect": yield return Inspect(w); break;
                    case "side": yield return Side(w); break;
                    default: Plugin.Log.LogWarning($"[gallery] unknown phase {ph}"); break;
                }
            }
        }

        private IEnumerator Load(WeaponSO def)
        {
            var gm = Gm();
            var p = gm.PlayerScript;
            var em = gm.EquipmentManager;
            var ui = StaticInstance<UIManager>.Instance;
            var pd = ui.Paperdoll;
            var slotUi = pd.GetSlotOfType(def.slotType);
            if (slotUi == null) throw new Exception("no paperdoll slot for " + def.slotType);
            InventorySlot slot = slotUi.exactSlot;
            Release();
            if (spotSet)
            {
                gm.PlayerUnit.TeleportTo(spotPos);
                p.playerCamController.SetRotationAngles(spotPitch, spotYaw);
            }
            if (em.weaponCurrentSlot != InventorySlot.None) em.ChangeWeapon(InventorySlot.None, true);
            yield return Wait(0.25f);

            var old = slotUi.itemInSlot;
            if (old != null)
            {
                // Its instance goes too: the game only takes it out of the hands when it is the one held.
                em.RemoveUsableFromHands(old);
                old.GetRemovedByExternalFactor("weapon gallery");
                yield return null;
                yield return null;
            }
            ui.InventoryUI.SpawnItemInSlot(def, slot, null);
            var item = pd.GetSlot(slot).itemInSlot;
            if (item == null || item.itemDefinition != def) throw new Exception($"{IdName(def)} did not land in {slot}");
            // Equipped with empty hands, the game draws it at once: put away again, so the draw phase shows the
            // first draw with its cocking.
            if (em.weaponCurrentSlot == slot) em.ChangeWeapon(InventorySlot.None, true);
            var go = em.GetInstancedInventoryItem(item);
            var h = go != null ? go.GetComponent<Holdable>() : null;
            var weapon = h as Weapon;
            if (weapon != null) weapon.firstTimeEquip = true;
            FullDurability(item);
            var res = item.UsesResource;
            if (res != 0) gm.PlayerUnit.Stats.ModifyWorldResource(res, 9999);
            Fill(weapon);
            currentSlot = slot;
            loaded = true;
            Plugin.Log.LogInfo($"[gallery] loaded id={IdName(def)} slot={slot} holdable={(h != null ? h.name.Replace(' ', '_') : "-")} resource={res} " +
                               $"stored={(weapon != null ? weapon.GetStoredAmmo() : 0)} mag={(weapon != null ? weapon.iAmmoCurrent + "/" + weapon.iAmmoMax : "-")} " +
                               $"durability={item.DurabilityCurrent}/{item.DurabilityMax}");
            yield return Wait(0.3f);
        }

        // New items roll 20-100% durability, and wear shows on the model: all at (nearly) full. Set directly, never
        // through ModifyDurability (an achievement listens there).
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
            catch (Exception e) { Plugin.Log.LogWarning("[gallery] durability not set: " + e.Message); }
        }

        /// <summary>A full magazine (throwables: a stack of at least three, so one thrown leaves one in hand).</summary>
        private static void Fill(Weapon w)
        {
            if (w == null || w.IsMelee) return;
            if (w is ThrowableWeapon) { if (w.iAmmoCurrent < 3) { w.iAmmoCurrent = 3; Refresh(w); } return; }
            if (w.iAmmoMax <= 0 || w.iAmmoCurrent >= w.iAmmoMax) return;
            w.iAmmoCurrent = w.iAmmoMax;
            Refresh(w);
        }

        /// <summary>Refills while the trigger is held, before the game's own reload on an empty pull can start.</summary>
        private static void TopUp(Weapon w)
        {
            if (w == null || w is ThrowableWeapon || w.IsMelee || w.isReloading || w.iAmmoMax <= 0) return;
            if (w.iAmmoCurrent <= (w.iAmmoMax > 2 ? 1 : 0)) { w.iAmmoCurrent = w.iAmmoMax; Refresh(w); }
        }

        private static void Refresh(Weapon w)
        {
            try { w.UpdateAmmo(); } catch (Exception e) { Plugin.Log.LogWarning("[gallery] ammo display: " + e.Message); }
        }

        private static Weapon CurrentWeapon()
        {
            var em = Em();
            var w = em != null ? em.CurrentHoldable as Weapon : null;
            return w != null && w.gameObject.activeInHierarchy ? w : null;
        }

        // ---- Phases

        private IEnumerator Draw(WeaponSO def)
        {
            var em = Em();
            var tl = new Timeline(this, IdName(def), "draw", 3.0f)
                .Shot(0.12f, "draw-a").Shot(0.35f, "draw-b").Shot(0.7f, "draw-c").Shot(2.6f, "idle");
            if (KindOf(def) == Kind.Melee)
                tl.At(0f, () => { em.ChargeBasicMelee(); HoldMelee(true); }); // the blade comes out charged and stays so
            else
                tl.At(0f, () => em.ChangeWeapon(currentSlot, true));
            if (Vr) tl.At(2.8f, () => HandInfo(def, "draw"));
            yield return tl.Run();
        }

        private IEnumerator Fire(WeaponSO def)
        {
            var em = Em();
            string id = IdName(def);
            var tl = new Timeline(this, id, "fire", 2.8f)
                .Shot(0.06f, "fire-a").Shot(0.25f, "fire-b").Shot(0.7f, "fire-c").Shot(1.45f, "fire-d").Shot(2.4f, "fire-e");
            switch (KindOf(def))
            {
                case Kind.Melee:
                    if (!meleeHold)
                    {
                        em.ChargeBasicMelee();
                        HoldMelee(true);
                        yield return Wait(0.8f);
                    }
                    tl.At(0f, () => HoldMelee(false)); // let go: the game strikes
                    break;
                case Kind.Throwable:
                    if (Vr) tl.At(0f, () => Cmd("throw sim 0 0.8 4 0 1.0")); // trigger held 1 s, a swing, let go
                    else tl.At(0f, () => em.PullTrigger()).At(1.1f, () => em.ReleaseTrigger());
                    break;
                default:
                    Fill(CurrentWeapon());
                    if (Vr) tl.At(0f, () => SulfurVR.Input.VirtualGamepad.HoldFire(1.2f));
                    else tl.At(0f, () => em.PullTrigger()).At(1.2f, () => em.ReleaseTrigger());
                    tl.EachFrame = t => TopUp(CurrentWeapon());
                    break;
            }
            if (Vr) tl.At(2.6f, () => HandInfo(def, "fire"));
            yield return tl.Run();
        }

        private IEnumerator Reload(WeaponSO def)
        {
            var em = Em();
            string id = IdName(def);
            var w = CurrentWeapon();
            if (w == null) { Plugin.Log.LogWarning($"[gallery] reload skipped id={id}: no weapon in hand"); yield break; }
            yield return WhileReloading(w, 5f);
            w.iAmmoCurrent = 0;
            Refresh(w);
            yield return null;
            yield return null;
            float started = -1f, took = -1f;
            var tl = new Timeline(this, id, "reload", 3.2f)
                .At(0f, () => { em.Reload(); started = Time.unscaledTime; })
                .Shot(0.3f, "reload-a").Shot(0.9f, "reload-b").Shot(1.6f, "reload-c").Shot(2.6f, "reload-d");
            tl.EachFrame = t => { if (started >= 0f && took < 0f && t > 0.1f && !w.isReloading) took = Time.unscaledTime - started; };
            yield return tl.Run();
            float until = Time.unscaledTime + 8f;
            while (w != null && w.isReloading && Time.unscaledTime < until) yield return null;
            if (took < 0f && started >= 0f) took = Time.unscaledTime - started;
            Plugin.Log.LogInfo(I($"[gallery] reload id={id} took_s={took:0.00} mag={(w != null ? w.iAmmoCurrent : -1)}/{(w != null ? w.iAmmoMax : -1)}"));
        }

        private IEnumerator Ads(WeaponSO def)
        {
            var em = Em();
            string id = IdName(def);
            var w = CurrentWeapon();
            if (w == null || !w.AimingPossible) { Plugin.Log.LogInfo($"[gallery] ads skipped id={id}: {(w == null ? "no weapon in hand" : "no aiming")}"); yield break; }
            yield return WhileReloading(w, 8f);
            Fill(w);
            var tl = new Timeline(this, id, "ads", 2.0f)
                .At(0f, () => em.SightWeapon()).Shot(0.12f, "ads-in").Shot(0.6f, "ads")
                .At(0.8f, () => em.PullTrigger()).Shot(0.86f, "ads-fire").At(0.9f, () => em.ReleaseTrigger())
                .At(1.6f, () => em.UnsightWeapon(true));
            tl.EachFrame = t => TopUp(w);
            yield return tl.Run();
        }

        private IEnumerator Inspect(WeaponSO def)
        {
            var em = Em();
            var w = CurrentWeapon();
            if (w != null) yield return WhileReloading(w, 8f);
            var tl = new Timeline(this, IdName(def), "inspect", 3.0f)
                .At(0f, () => em.InspectWeapon()).Shot(0.6f, "inspect-a").Shot(1.4f, "inspect-b").Shot(2.4f, "inspect-c");
            yield return tl.Run();
        }

        private IEnumerator Side(WeaponSO def)
        {
            if (!Vr) yield break;
            var tl = new Timeline(this, IdName(def), "side", 1.4f)
                .At(0f, () => { gunSide = true; Cmd("handfake gunside"); }).Shot(0.8f, "side")
                .At(1.2f, () => { gunSide = false; Cmd("handfake on"); });
            yield return tl.Run();
        }

        private static IEnumerator WhileReloading(Weapon w, float max)
        {
            float until = Time.unscaledTime + max;
            while (w != null && w.isReloading && Time.unscaledTime < until) yield return null;
        }

        private static IEnumerator Wait(float s)
        {
            float until = Time.unscaledTime + s;
            while (Time.unscaledTime < until) yield return null;
        }

        // The game strikes when the melee button is let go: while held here its melee input is paused (the cooldown
        // it uses after aiming), so a charge started directly stays charged until let go.
        private void HoldMelee(bool on)
        {
            meleeHold = on;
            var em = Em();
            if (em != null) em.meleeInputCooldown = on ? Time.time + 0.5f : 0f;
        }

        private void HandInfo(WeaponSO def, string phase) => Plugin.Log.LogInfo($"[gallery] handinfo id={IdName(def)} phase={phase}: {Cmd("handinfo")}");

        private static string Cmd(string line)
        {
            try { return DevCommands.RunLine(line); }
            catch (Exception e) { Plugin.Log.LogWarning($"[gallery] {line} failed: {e.Message}"); return "failed: " + e.Message; }
        }

        /// <summary>Actions and shots at fixed times from the phase's start (unscaled), the off hand sampled every frame.</summary>
        private sealed class Timeline
        {
            private readonly WeaponGallery g;
            private readonly string id, phase;
            private readonly float length;
            private sealed class Ev { public float T; public Action A; public bool Shot; }
            private readonly List<Ev> events = new List<Ev>();
            public Action<float> EachFrame;

            public Timeline(WeaponGallery g, string id, string phase, float length) { this.g = g; this.id = id; this.phase = phase; this.length = length; }

            public Timeline At(float t, Action a) { events.Add(new Ev { T = t, A = a }); return this; }

            public Timeline Shot(float t, string name) { events.Add(new Ev { T = t, A = () => g.TakeShot(id, phase, name), Shot = true }); return this; }

            public IEnumerator Run()
            {
                var ev = events.OrderBy(e => e.T).ToList(); // stable: same-time events keep their order
                int next = 0, sampleErrors = 0;
                float t0 = Time.unscaledTime;
                g.shotStart = t0;
                g.BeginSampling(id, phase);
                while (true)
                {
                    float t = Time.unscaledTime - t0;
                    bool shotThisFrame = false;
                    while (next < ev.Count && ev[next].T <= t)
                    {
                        // The game saves one window per frame: a second shot due now (a slow frame) waits for the next.
                        if (ev[next].Shot && shotThisFrame) break;
                        var e = ev[next++];
                        if (e.Shot) shotThisFrame = true;
                        try { e.A(); }
                        catch (Exception x) { Plugin.Log.LogWarning(I($"[gallery] error id={id} phase={phase} t={e.T:0.00}: {x.GetType().Name}: {x.Message}")); }
                    }
                    try { EachFrame?.Invoke(t); } catch (Exception x) { Plugin.Log.LogWarning($"[gallery] error id={id} phase={phase}: {x.Message}"); }
                    // The off-hand sample must never end the phase (a part destroyed mid-animation, for one).
                    try { g.Sample(); }
                    catch (Exception x)
                    {
                        if (sampleErrors++ == 0) Plugin.Log.LogWarning($"[gallery] error id={id} phase={phase} sample: {x.GetType().Name}: {x.Message}");
                    }
                    if (t >= length && next >= ev.Count) break;
                    yield return null;
                }
                g.EndSampling(sampleErrors);
            }
        }

        private float shotStart; // the running phase's start

        /// <summary>The game saves its window at the end of this frame; in VR some shots are also asked of the
        /// runner as headset grabs (taken a moment later, as soon as it reads the request).</summary>
        private void TakeShot(string id, string phase, string shot)
        {
            float t = Time.unscaledTime - shotStart;
            ScreenCapture.CaptureScreenshot(Path.Combine(outDir, $"{id}-{shot}-{(Vr ? "window" : "flat")}.png"));
            shotsTaken++;
            if (Vr && HeadsetShots.Contains(shot)) Request($"capture {id}-{shot}");
            Plugin.Log.LogInfo(I($"[gallery] hold id={id} phase={phase} shot={shot} t={t:0.00} {HoldText(Measure())}"));
        }

        // ---- The off hand against the weapon

        private struct Hold
        {
            public bool Ok, OffVisible, OnScreen;
            public string Grip, HandSet, State, Clip;
            public float PalmCm, WristCm;
            public Vector3 RelCm;
        }

        private sealed class Part
        {
            public Renderer R;
            public bool HasBox;
            public Bounds Box;
            public Transform[] Bones; // a skinned part: its own bones (not the arms'), with their parents for segments
            public Transform[] Parents;
        }

        private Holdable rigFor;
        private SulfurVR.Hands.Glove gloveL, gloveR, grip, off;
        private readonly List<Part> parts = new List<Part>();

        /// <summary>The held item's gloves, which one holds it (as the hand rig judges it: a gun's trigger hand, else
        /// the one whose wrist carries most of its meshes) and its parts: every mesh but the arms, gloves, helpers and
        /// what the off hand carries (a magazine on its way).</summary>
        private void Rig(Holdable h)
        {
            if (rigFor == h) return;
            rigFor = h;
            parts.Clear();
            SkinnedMeshRenderer hl = null, hr = null;
            foreach (var s in h.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (s.name == "Hand.L") hl = s;
                else if (s.name == "Hand.R") hr = s;
            gloveL = SulfurVR.Hands.Glove.Find(h.transform, true, hl);
            gloveR = SulfurVR.Hands.Glove.Find(h.transform, false, hr);
            bool hasL = gloveL.Complete, hasR = gloveR.Complete;
            if (!hasL && !hasR) { grip = off = null; return; }
            bool gripLeft = SulfurVR.Hands.HandRig.GripsLeft(h, gloveL, gloveR, SulfurVR.Hands.HandRig.IsGun(h), out _, out _, out _);
            grip = gripLeft ? gloveL : gloveR;
            off = gripLeft ? (hasR ? gloveR : null) : (hasL ? gloveL : null);
            foreach (var r in h.GetComponentsInChildren<Renderer>(true))
            {
                if (!IsPart(r)) continue;
                if (off != null && r.transform.IsChildOf(off.Wrist)) continue;
                var part = new Part { R = r };
                if (r is SkinnedMeshRenderer s)
                {
                    var bones = (s.bones ?? new Transform[0]).Where(b => b != null && !b.name.EndsWith(".L") && !b.name.EndsWith(".R") &&
                                                                     (off == null || !b.IsChildOf(off.Wrist))).ToArray();
                    var set = new HashSet<Transform>(bones);
                    part.Bones = bones;
                    part.Parents = bones.Select(b => b.parent != null && set.Contains(b.parent) ? b.parent : null).ToArray();
                    if (bones.Length == 0 && s.sharedMesh != null) { part.HasBox = true; part.Box = s.sharedMesh.bounds; }
                }
                else
                {
                    var mf = r.GetComponent<MeshFilter>();
                    if (mf == null || mf.sharedMesh == null) continue;
                    part.HasBox = true;
                    part.Box = mf.sharedMesh.bounds;
                }
                parts.Add(part);
            }
        }

        private static bool IsPart(Renderer r) =>
            (r is MeshRenderer || r is SkinnedMeshRenderer) && !r.name.StartsWith("Hand") && !r.name.StartsWith("Arm") && !r.name.StartsWith("Capsule");

        private float PartDistance(Vector3 p)
        {
            float best = float.MaxValue;
            foreach (var part in parts)
            {
                var r = part.R;
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (part.HasBox)
                {
                    // Point to the mesh's own box, in the renderer's frame (scale and rotation included).
                    Vector3 local = r.transform.InverseTransformPoint(p);
                    Vector3 c = part.Box.ClosestPoint(local);
                    best = Mathf.Min(best, Vector3.Distance(r.transform.TransformPoint(c), p));
                }
                if (part.Bones != null)
                    for (int i = 0; i < part.Bones.Length; i++)
                    {
                        var bone = part.Bones[i];
                        if (bone == null) continue; // destroyed since the rig was read (Unity's null)
                        Vector3 b = bone.position;
                        var parent = part.Parents[i];
                        best = Mathf.Min(best, parent != null ? SegmentDistance(p, parent.position, b) : Vector3.Distance(p, b));
                    }
            }
            return best;
        }

        private static float SegmentDistance(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float len2 = ab.sqrMagnitude;
            float u = len2 > 1e-10f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / len2) : 0f;
            return Vector3.Distance(p, a + ab * u);
        }

        private Camera ViewCamera()
        {
            var gm = Gm();
            var p = gm != null ? gm.PlayerScript : null;
            if (p == null) return null;
            var em = Em();
            // Flat: the viewmodel has its own camera (its own field of view).
            if (!Vr && em != null && em.weaponCamera != null && em.weaponCamera.isActiveAndEnabled) return em.weaponCamera;
            return p.playerCamera;
        }

        private Hold Measure()
        {
            var m = new Hold { Grip = "-", HandSet = "-", State = "nohold", Clip = "-" };
            var em = Em();
            Holdable h = em != null ? em.CurrentHoldable : null;
            if (h == null || !h.gameObject.activeInHierarchy) return m;
            m.Clip = Clip(h);
            Rig(h);
            bool hasL = gloveL.Complete, hasR = gloveR.Complete;
            m.HandSet = hasL && hasR ? "L+R" : hasL ? "L" : hasR ? "R" : "-";
            if (grip == null || grip.Wrist == null || grip.Middle1 == null) { m.State = "nogloves"; return m; }
            m.Ok = true;
            m.Grip = grip == gloveL ? "L" : "R";
            if (off == null || off.Wrist == null || off.Middle1 == null) { m.State = "nooff"; return m; }
            float L = Vector3.Distance(grip.Wrist.position, grip.Middle1.position);
            float cm = 9.8f / Mathf.Max(L, 1e-5f); // a hand is about 9.8 cm from the wrist to the middle knuckle
            Vector3 palm = (off.Wrist.position + off.Middle1.position) * 0.5f;
            float dPalm = PartDistance(palm);
            if (dPalm == float.MaxValue) { m.State = "noparts"; return m; } // no mesh of the weapon drawn right now
            m.PalmCm = dPalm * cm;
            m.WristCm = PartDistance(off.Wrist.position) * cm;
            m.OffVisible = off.Renderer != null && off.Renderer.enabled && off.Renderer.gameObject.activeInHierarchy && !SulfurVR.Hands.HandRig.Hidden.Contains(off.Renderer);
            var cam = ViewCamera();
            if (cam != null)
            {
                Vector3 v = cam.WorldToViewportPoint(palm);
                m.OnScreen = v.z > 0f && v.x >= 0f && v.x <= 1f && v.y >= 0f && v.y <= 1f;
                Vector3 gp = (grip.Wrist.position + grip.Middle1.position) * 0.5f;
                m.RelCm = (cam.transform.InverseTransformPoint(palm) - cam.transform.InverseTransformPoint(gp)) * cm;
            }
            m.State = m.PalmCm <= 3.5f ? "on" : m.PalmCm <= 12f ? "near" : "off";
            return m;
        }

        private static string Clip(Holdable h)
        {
            try
            {
                var an = h.Animator;
                if (an == null || !an.isActiveAndEnabled || an.runtimeAnimatorController == null) return "-";
                var infos = an.GetCurrentAnimatorClipInfo(0);
                var st = an.GetCurrentAnimatorStateInfo(0);
                string name = infos.Length > 0 && infos[0].clip != null ? infos[0].clip.name.Replace(' ', '_') : "?";
                return name + "@" + st.normalizedTime.ToString("0.00", Inv);
            }
            catch { return "-"; }
        }

        private static string HoldText(Hold m)
        {
            if (!m.Ok) return $"grip=- hands={m.HandSet} state={m.State} clip={m.Clip}";
            if (m.State == "nooff" || m.State == "noparts") return $"grip={m.Grip} hands={m.HandSet} state={m.State} clip={m.Clip}";
            return I($"grip={m.Grip} hands={m.HandSet} palm_cm={m.PalmCm:0.0} wrist_cm={m.WristCm:0.0} state={m.State} offvisible={B(m.OffVisible)} onscreen={B(m.OnScreen)} rel_cm=({m.RelCm.x:0},{m.RelCm.y:0},{m.RelCm.z:0}) clip={m.Clip}");
        }

        // Per phase, over every frame.
        private string sId, sPhase, sGrip = "-", sHands = "-";
        private int sFrames, sOk, sOn, sNear, sVis, sScreen, sNoOff;
        private float sClosest;
        private readonly List<string> sClips = new List<string>();

        private void BeginSampling(string id, string phase)
        {
            sId = id; sPhase = phase; sGrip = "-"; sHands = "-";
            sFrames = sOk = sOn = sNear = sVis = sScreen = sNoOff = 0;
            sClosest = float.MaxValue;
            sClips.Clear();
        }

        private void Sample()
        {
            var m = Measure();
            sFrames++;
            if (m.Clip != "-")
            {
                string c = m.Clip.Split('@')[0];
                if (!sClips.Contains(c) && sClips.Count < 8) sClips.Add(c);
            }
            if (!m.Ok) return;
            sGrip = m.Grip;
            sHands = m.HandSet;
            if (m.State == "nooff") { sNoOff++; return; }
            if (m.State == "noparts") return;
            sOk++;
            if (m.State == "on") sOn++;
            else if (m.State == "near") sNear++;
            if (m.OffVisible) sVis++;
            if (m.OnScreen) sScreen++;
            sClosest = Mathf.Min(sClosest, m.PalmCm);
        }

        private void EndSampling(int sampleErrors)
        {
            int on = Pct(sOn, sOk);
            string mode = sOk == 0 ? (sNoOff > 0 ? "no-off-glove" : "none") :
                          on >= 60 ? "two-hand" : on >= 15 ? "partial" : sClosest <= 12f ? "one-hand-near" : "one-hand";
            Plugin.Log.LogInfo(I($"[gallery] phase id={sId} phase={sPhase} done frames={sFrames} offhand_on={on}% near={Pct(sNear, sOk)}% closest_cm={(sOk > 0 ? sClosest : -1f):0.0} grip={sGrip} hands={sHands} offvisible={Pct(sVis, sOk)}% onscreen={Pct(sScreen, sOk)}% mode={mode} clips={(sClips.Count > 0 ? string.Join(",", sClips) : "-")} sample_errors={sampleErrors}"));
        }

        private static int Pct(int n, int of) => of > 0 ? Mathf.RoundToInt(100f * n / of) : 0;

        // ---- Requests to the test runner (headset grabs, end of a weapon)

        private void Request(string line)
        {
            capQueue.Add(line);
            Flush();
        }

        private void Flush()
        {
            if (capQueue.Count == 0) return;
            try
            {
                using (var fs = new FileStream(CapReqPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                    foreach (var l in capQueue) sw.Write(l + "\n");
                capQueue.Clear();
            }
            catch (IOException) { } // the runner has it open this instant: next frame
        }

        private void Update()
        {
            Flush();
            if (!menuLogged && Time.unscaledTime >= nextMenuCheck)
            {
                // Flat runs have no "VR Options" line to wait for: the main menu, up for a few seconds.
                nextMenuCheck = Time.unscaledTime + 0.5f;
                if (FindFirstObjectByType<MenuManager>() == null) menuSince = -1f;
                else if (menuSince < 0f) menuSince = Time.unscaledTime;
                else if (Time.unscaledTime - menuSince >= 5f) { menuLogged = true; Plugin.Log.LogInfo("[gallery] main menu ready"); }
            }
            if (!active) WatchLoading();
            if (!active) return;
            var em = Em();
            if (em == null) return;
            em.ResetIdleTimer(); // no idle inspect in the middle of a phase
            if (meleeHold) em.meleeInputCooldown = Time.time + 0.5f;
        }

        /// <summary>Steps wait for these instead of fixed times (a slow load made "gallery begin" find no level):
        /// "awaiting start" when the loading screen waits for its press to continue, then "level ready" once the
        /// player has been in the level for 2 s (armed only after "awaiting start", so a player in an earlier scene
        /// never answers it).</summary>
        private void WatchLoading()
        {
            var gm = Gm();
            if (gm == null) return;
            if (gm.awaitingStartLevel)
            {
                if (!awaitingLogged) { awaitingLogged = true; levelArmed = true; readySince = -1f; Plugin.Log.LogInfo("[gallery] awaiting start"); }
                return;
            }
            awaitingLogged = false;
            if (!levelArmed) return;
            bool inLevel = gm.PlayerScript != null && gm.PlayerUnit != null &&
                           (gm.gameState == GameState.Running || gm.gameState == GameState.Cinematic);
            if (!inLevel) { readySince = -1f; return; }
            if (readySince < 0f) readySince = Time.unscaledTime;
            else if (Time.unscaledTime - readySince >= 2f)
            {
                levelArmed = false;
                Plugin.Log.LogInfo($"[gallery] level ready (state {gm.gameState})");
            }
        }

        // ---- Helpers

        private static bool Vr => VR.XRBoot.Active;
        private static string Mode => Vr ? "vr" : "flat";
        private static GameManager Gm() => StaticInstance<GameManager>.Instance;
        private static EquipmentManager Em() { var gm = Gm(); return gm != null ? gm.EquipmentManager : null; }
        private static float Num(string s) => float.Parse(s, Inv);
        private static string B(bool b) => b ? "1" : "0";
        private static string V(Vector3 v) => string.Format(Inv, "({0:0.00},{1:0.00},{2:0.00})", v.x, v.y, v.z);
        private static string I(FormattableString s) => s.ToString(Inv);
    }
}
