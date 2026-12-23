using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Which of the item's gloves goes into the player's weapon hand, and the test command that checks it.
    //
    // Every item comes with the flat game's two gloves, posed by its animation. The glove that holds it is put on the
    // player's wrist (PlaceItem); the other one is hidden, and holds the gun's front for the free hand (TwoHand).
    // - A gun: the right glove. The priest is right-handed: in the flat game his right glove holds every gun's grip,
    //   its index on the trigger; the left glove holds the front of a long gun, or hangs off screen. The meshes on the
    //   wrists said nothing for a gun (headset test, 2026-12-02: the Type 80 Typhoon carries one mesh on the left
    //   wrist and none on the right, so its front went into the weapon hand, the pistol grip and the magazine behind it).
    // - Anything else (a melee weapon, a throwable, a gadget such as the amulet, a bow if the game ever has one): the
    //   glove whose wrist carries most of its meshes (the katana and the proximity mine are held in the left hand, the
    //   throwing knives in the right).
    // - One glove whole only: that one.
    internal sealed partial class HandRig
    {
        /// <summary>A gun by its definition: a weapon type that shoots from the hand (not melee, thrown, a bow or none).</summary>
        internal static bool IsGunType(WeaponSO d) =>
            d != null && !d.IsMelee && !d.IsThrowable && d.slotType != SlotType.BasicMelee &&
            d.weaponType != WeaponTypes.None && d.weaponType != WeaponTypes.Bow && d.weaponType != WeaponTypes.End;

        /// <summary>A held gun: a weapon with a gun's definition, never the amulet (a weapon too, with no gun type).</summary>
        internal static bool IsGun(Holdable h)
        {
            if (!(h is Weapon w) || h is ThrowableWeapon) return false;
            if (h.name.IndexOf("HoldableAmulet", System.StringComparison.OrdinalIgnoreCase) >= 0) return false;
            try { return !w.IsThrowable && IsGunType(w.weaponDefinition); }
            catch { return false; } // a definition that is not a weapon's
        }

        /// <summary>The item is held by its left glove (see above). onL/onR: its meshes carried by each glove's wrist;
        /// meshesLeft: those alone would pick the left glove (both gloves whole), as the rig did before for guns too.</summary>
        internal static bool GripsLeft(Holdable held, Glove left, Glove right, bool gun, out int onL, out int onR, out bool meshesLeft)
        {
            bool hasL = left != null && left.Complete, hasR = right != null && right.Complete;
            onL = onR = 0;
            foreach (var r in held.GetComponentsInChildren<Renderer>(true))
            {
                if (r.name.StartsWith("Hand") || r.name.StartsWith("Arm") || !(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                Transform anchor = r is SkinnedMeshRenderer s && s.rootBone != null ? s.rootBone : r.transform;
                if (hasL && anchor.IsChildOf(left.Wrist)) onL++;
                else if (hasR && anchor.IsChildOf(right.Wrist)) onR++;
            }
            meshesLeft = hasL && hasR && onL > onR;
            if (!hasL) return false;
            if (!hasR) return true;
            return !gun && onL > onR;
        }

        // ---- holdcheck (test command)
        //
        //   holdcheck            the held item now: which glove holds it and why; from the player's palm (the
        //                        controller's grip point), how far the game's right and left gloves' palms are, and the
        //                        gun's trigger (and where its point comes from); which glove's index is on the trigger;
        //                        where the palm is along the gun; the front where the free hand takes it (TwoHand). A
        //                        gun's line ends "HOLD OK", "HOLD CHECK (why)" or "HOLD UNVERIFIED (why)": no trigger
        //                        found, or several apart (two pistols).
        //   holdcheck all [tsv]  every player weapon of the item database, from its prefab (nothing spawned): its
        //                        gloves, its meshes on each wrist, the glove the old rule (meshes) and the rule now
        //                        pick ("CHANGED" when they differ), its trigger and, in the prefab's saved pose, each
        //                        glove's index from it. Optional TSV.
        //   holdcheck cycle [s]  test runs: every gun in turn in its weapon slot, drawn, checked s seconds later (2.5
        //                        by default), with its two-hand classification ("[twohand] classify"), then a summary
        //                        line for each. Removes what was in the slots (the runner restores the test save).
        //                        holdcheck stop ends it.

        private enum HoldVerdict { NotGun, Ok, Check, Unverified }

        private Coroutine holdCycle;

        private string HoldCheckCommand(string[] a)
        {
            string what = a.Length > 0 ? a[0] : "";
            switch (what)
            {
                case "all": return HoldAll(a.Length > 1 ? string.Join(" ", a.Skip(1)) : null);
                case "cycle":
                    if (!Dev.TestMode.Active) return "holdcheck cycle: test runs only (it replaces the weapons in the slots)";
                    if (holdCycle != null) StopCoroutine(holdCycle);
                    float dwell = a.Length > 1 ? float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture) : 2.5f;
                    var guns = Dev.WeaponGallery.Weapons(null).Where(IsGunType).ToList();
                    holdCycle = StartCoroutine(HoldCycle(guns, dwell));
                    return $"checking {guns.Count} guns, {dwell:0.0} s each";
                case "stop":
                    if (holdCycle != null) StopCoroutine(holdCycle);
                    holdCycle = null;
                    return "hold check cycle stopped";
                default:
                    string s = HoldReport(out _);
                    Plugin.Log.LogInfo(s);
                    return s;
            }
        }

        /// <summary>A glove's palm where it is drawn (as Palm puts the player's), the end of its index and its length.</summary>
        private static bool GlovePalm(Glove g, out Vector3 palm, out Vector3 index, out float len)
        {
            palm = index = Vector3.zero;
            len = 0f;
            if (g == null || !g.Complete) return false;
            bool visualLeft = g.ModelLeft != (g.Wrist.localToWorldMatrix.determinant < 0f); // a glove under a mirror
            if (!g.Frame(visualLeft, out Vector3 f, out _, out Vector3 n, out len)) return false;
            palm = g.Wrist.position + f * (0.5f * len) - n * (0.15f * len);
            var chain = g.Fingers[1];
            index = chain.Length > 0 ? chain[chain.Length - 1].position : g.Index1.position;
            return true;
        }

        // ---- Skinned meshes by the bones that move them
        //
        // The game's skinned meshes list the whole first-person rig as their bones (gloves and arms included), and
        // their bounds are often a fixed box around it: neither says where the mesh is. Its vertices do: each bone's
        // box of the vertices it moves most, in that bone's space (as the weapon card reads them).

        private sealed class SkinBoxes { public Bounds[] Boxes; public int[] Count; }
        private static readonly Dictionary<Mesh, SkinBoxes> skinBoxes = new Dictionary<Mesh, SkinBoxes>();

        private static SkinBoxes BoxesOf(Mesh mesh)
        {
            if (mesh == null || !mesh.isReadable) return null;
            if (skinBoxes.TryGetValue(mesh, out var set)) return set;
            set = null;
            try
            {
                Matrix4x4[] bind = mesh.bindposes;
                Vector3[] v = mesh.vertices;
                BoneWeight[] bw = mesh.boneWeights;
                if (bind != null && bind.Length > 0 && bw != null && bw.Length == v.Length)
                {
                    set = new SkinBoxes { Boxes = new Bounds[bind.Length], Count = new int[bind.Length] };
                    for (int i = 0; i < v.Length; i++)
                    {
                        int b = bw[i].boneIndex0;
                        if (b < 0 || b >= bind.Length) continue;
                        Vector3 p = bind[b].MultiplyPoint3x4(v[i]);
                        if (set.Count[b]++ == 0) set.Boxes[b] = new Bounds(p, Vector3.zero);
                        else set.Boxes[b].Encapsulate(p);
                    }
                }
            }
            catch { set = null; }
            skinBoxes[mesh] = set;
            return set;
        }

        private static bool IsHandBone(Transform t) => t.name.EndsWith(".L") || t.name.EndsWith(".R");

        /// <summary>The middle of what a skinned mesh's main bone moves (glove and arm bones left out), where it is now.</summary>
        private static bool DominantBoneTransform(SkinnedMeshRenderer s, out Transform bone, out Vector3 point)
        {
            bone = null;
            point = Vector3.zero;
            var set = BoxesOf(s.sharedMesh);
            var bones = s.bones;
            if (set == null || bones == null) return false;
            int best = -1;
            for (int b = 0; b < set.Count.Length && b < bones.Length; b++)
                if (set.Count[b] > 0 && bones[b] != null && !IsHandBone(bones[b]) && (best < 0 || set.Count[b] > set.Count[best])) best = b;
            if (best < 0) return false;
            bone = bones[best];
            point = bone.TransformPoint(set.Boxes[best].center);
            return true;
        }

        /// <summary>A skinned mesh's main bone and the box of the vertices it moves, in that bone's space (MowlockHands:
        /// where the Mowlock's handle and cylinder are drawn).</summary>
        internal static bool SkinBoneBox(SkinnedMeshRenderer s, out Transform bone, out Bounds box)
        {
            bone = null;
            box = default;
            var set = s != null ? BoxesOf(s.sharedMesh) : null;
            var bones = s != null ? s.bones : null;
            if (set == null || bones == null) return false;
            int best = -1;
            for (int b = 0; b < set.Count.Length && b < bones.Length; b++)
                if (set.Count[b] > 0 && bones[b] != null && !IsHandBone(bones[b]) && (best < 0 || set.Count[b] > set.Count[best])) best = b;
            if (best < 0) return false;
            bone = bones[best];
            box = set.Boxes[best];
            return true;
        }

        private static bool DominantBone(SkinnedMeshRenderer s, out Vector3 point, out string bone)
        {
            if (DominantBoneTransform(s, out Transform t, out point)) { bone = t.name; return true; }
            bone = null;
            return false;
        }

        // ---- The trigger

        private sealed class TriggerSpot { public Vector3 P; public string Name, Source; public bool Exact; }

        private static bool IsTriggerName(string n) =>
            n.IndexOf("trigger", System.StringComparison.OrdinalIgnoreCase) >= 0 && n.IndexOf("guard", System.StringComparison.OrdinalIgnoreCase) < 0;

        /// <summary>
        /// The gun's trigger, as exactly as its rig tells: a bone named so (a transform with no renderer, as a skinned
        /// mesh's own object sits at the rig's origin, and no collider, as a trigger volume is no trigger); else a mesh named so, a skinned one by the bone that moves most
        /// of it (else its drawn bounds when live, or its own bounds on its root bone, if they are trigger-sized), a
        /// plain one by its mesh's middle. Names with "guard" are left out. The exact name "Trigger" first; others more
        /// than half a hand (handLen) from it are another trigger: several (two pistols). desc says which and how.
        /// </summary>
        private static bool FindTrigger(Holdable h, float handLen, bool live, out Vector3 point, out string desc, out bool several, List<Vector3> allPoints = null)
        {
            point = Vector3.zero;
            desc = "no trigger found";
            several = false;
            var spots = new List<TriggerSpot>();
            bool Exact(string n) => string.Equals(n, "Trigger", System.StringComparison.OrdinalIgnoreCase);
            foreach (var t in h.GetComponentsInChildren<Transform>(true))
                if (IsTriggerName(t.name) && t.GetComponent<Renderer>() == null && t.GetComponent<Collider>() == null) // not a trigger volume
                    spots.Add(new TriggerSpot { P = t.position, Name = t.name, Source = "bone", Exact = Exact(t.name) });
            if (spots.Count == 0)
                foreach (var r in h.GetComponentsInChildren<Renderer>(true))
                {
                    if (!IsTriggerName(r.name)) continue;
                    if (r is SkinnedMeshRenderer s)
                    {
                        if (DominantBone(s, out Vector3 p, out string bone))
                            spots.Add(new TriggerSpot { P = p, Name = r.name, Source = $"skinned mesh, by its bone {bone}", Exact = Exact(r.name) });
                        else if (live && r.enabled && r.gameObject.activeInHierarchy && s.bounds.extents.magnitude < 0.5f * handLen)
                            spots.Add(new TriggerSpot { P = s.bounds.center, Name = r.name, Source = "skinned mesh, its drawn bounds", Exact = Exact(r.name) });
                        else if (s.rootBone != null && s.rootBone.TransformVector(s.localBounds.extents).magnitude < 0.5f * handLen)
                            spots.Add(new TriggerSpot { P = s.rootBone.TransformPoint(s.localBounds.center), Name = r.name, Source = "skinned mesh, its own bounds", Exact = Exact(r.name) });
                    }
                    else if (r is MeshRenderer)
                    {
                        var mf = r.GetComponent<MeshFilter>();
                        if (mf != null && mf.sharedMesh != null)
                            spots.Add(new TriggerSpot { P = r.transform.TransformPoint(mf.sharedMesh.bounds.center), Name = r.name, Source = "mesh", Exact = Exact(r.name) });
                    }
                }
            if (spots.Count == 0) return false;
            if (allPoints != null) foreach (var sp in spots) allPoints.Add(sp.P);
            var best = spots.FirstOrDefault(x => x.Exact) ?? spots[0];
            var apart = spots.Where(x => Vector3.Distance(x.P, best.P) > 0.5f * handLen).Select(x => x.Name).Distinct().ToList();
            several = apart.Count > 0;
            point = best.P;
            desc = $"\"{best.Name}\" ({best.Source}{(spots.Count > 1 ? $", {spots.Count} found" : "")})" +
                   (several ? $", and {string.Join(", ", apart)} more than half a hand from it: several triggers" : "");
            return true;
        }

        /// <summary>The names of the item's meshes each glove's wrist carries (what the old rule counted).</summary>
        private static string WristMeshes(Holdable h, Glove g)
        {
            if (g == null || !g.Complete) return "-";
            var names = new List<string>();
            foreach (var r in h.GetComponentsInChildren<Renderer>(true))
            {
                if (r.name.StartsWith("Hand") || r.name.StartsWith("Arm") || !(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                Transform anchor = r is SkinnedMeshRenderer s && s.rootBone != null ? s.rootBone : r.transform;
                if (anchor.IsChildOf(g.Wrist)) names.Add(r.name);
            }
            return names.Count == 0 ? "none" : string.Join("+", names);
        }

        /// <summary>The gun's drawn meshes along its forward from a point: how far behind it the rear is, how far ahead the
        /// front (metres; false when nothing is drawn). A skinned mesh by its bones' boxes (glove and arm bones left out),
        /// else by its drawn bounds when they are not the rig's box.</summary>
        private static bool Extent(Holdable h, Vector3 from, Vector3 fwd, out float rear, out float front)
        {
            float lo = 0f, hi = 0f;
            bool any = false;
            void Add(Vector3 p)
            {
                float d = Vector3.Dot(p - from, fwd);
                if (!any) { lo = hi = d; any = true; }
                else { lo = Mathf.Min(lo, d); hi = Mathf.Max(hi, d); }
            }
            void Box(Transform t, Bounds bb)
            {
                for (int i = 0; i < 8; i++)
                    Add(t.TransformPoint(bb.center + Vector3.Scale(bb.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1))));
            }
            foreach (var r in h.GetComponentsInChildren<Renderer>(false))
            {
                if (!r.enabled || r.forceRenderingOff || Hidden.Contains(r) || r.name.StartsWith("Hand") || r.name.StartsWith("Arm") || r.name.StartsWith("Capsule")) continue;
                if (r is SkinnedMeshRenderer s)
                {
                    var set = BoxesOf(s.sharedMesh);
                    var bones = s.bones;
                    if (set != null && bones != null)
                    {
                        for (int b = 0; b < set.Count.Length && b < bones.Length; b++)
                            if (set.Count[b] > 0 && bones[b] != null && !IsHandBone(bones[b])) Box(bones[b], set.Boxes[b]);
                    }
                    else if (s.bounds.extents.magnitude < 0.5f)
                    {
                        Bounds w = s.bounds;
                        for (int i = 0; i < 8; i++)
                            Add(w.center + Vector3.Scale(w.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1)));
                    }
                    continue;
                }
                if (!(r is MeshRenderer)) continue;
                var mesh = r.GetComponent<MeshFilter>()?.sharedMesh;
                if (mesh != null) Box(r.transform, mesh.bounds);
            }
            rear = -lo;
            front = hi;
            return any;
        }

        /// <summary>The held item's hold, measured now (one "[hold]" line), and for a gun its verdict.</summary>
        private string HoldReport(out HoldVerdict verdict)
        {
            verdict = HoldVerdict.NotGun;
            if (cached == null) return "[hold] nothing held";
            bool gun = IsGun(cached), lh = VRConfig.LeftHanded;
            GripsLeft(cached, itemLeft, itemRight, gun, out int onL, out int onR, out bool meshesLeft);
            Glove grip = freeHandItem || gripLeft ? itemLeft : itemRight;
            string kind = amuletItem ? "amulet" : blade != null ? "melee" : cached is ThrowableWeapon ? "throwable" : dualPistols ? "dual pistols" : gun ? "gun" : "item";
            var sb = new StringBuilder($"[hold] {cached.name} ({kind}, {(lh ? "left" : "right")}-handed, hand size {TargetLength * 100f:0.0} cm): ");
            sb.Append(dualPistols ? "held by both gloves (left pistol in left hand, right pistol in right hand)"
                : boneBlade != null ? $"its {boneBlade.Bone} in the own weapon hand" : freeHandItem ? "held by the free hand" : gripLeft ? "held by the game's left glove (mirrored into the weapon hand)" : "held by the game's right glove");
            if (dualPistols && (itemLeft?.Renderer == null || itemRight?.Renderer == null)) sb.Append(" (missing glove mesh)");
            else if (!dualPistols && grip?.Renderer == null) sb.Append(" (no mesh for it: no glove drawn)");
            sb.Append($"; meshes on the wrists: left {onL} ({WristMeshes(cached, itemLeft)}), right {onR} ({WristMeshes(cached, itemRight)})");
            if (gun && !dualPistols && meshesLeft) sb.Append(", the old rule (meshes) would have taken the left glove");

            float s = TargetLength / HumanHand;
            bool hasPalm = Palm(dualPistols ? false : lh, out Vector3 palm);
            Vector3 leftPlayerPalm = Vector3.zero;
            bool hasLeftPalm = dualPistols && Palm(true, out leftPlayerPalm);
            bool hasR = GlovePalm(itemRight, out Vector3 rPalm, out Vector3 rIndex, out _);
            bool hasL = GlovePalm(itemLeft, out Vector3 lPalm, out Vector3 lIndex, out _);
            string Cm(Vector3 a, Vector3 b) => $"{Vector3.Distance(a, b) * 100f:0.0}";
            if (dualPistols)
            {
                if (hasPalm) sb.Append($"; right glove's palm {(hasR ? Cm(palm, rPalm) + " cm" : "-")} from player's right palm");
                if (hasLeftPalm) sb.Append($", left glove's palm {(hasL ? Cm(leftPlayerPalm, lPalm) + " cm" : "-")} from player's left palm");
                if (!hasPalm && !hasLeftPalm) sb.Append("; no player palms (no controller pose)");
            }
            else if (hasPalm)
                sb.Append($"; from the player's palm (the controller's grip point): the game's right glove's palm {(hasR ? Cm(palm, rPalm) + " cm" : "-")}, " +
                          $"left glove's palm {(hasL ? Cm(palm, lPalm) + " cm" : "-")}");
            else sb.Append("; no player palm (no controller pose)");

            var trigPoints = dualPistols ? new List<Vector3>() : null;
            bool trigFound = FindTrigger(cached, TargetLength, true, out Vector3 trig, out string trigDesc, out bool several, trigPoints);
            float dr = float.PositiveInfinity, dl = float.PositiveInfinity;
            if (trigFound)
            {
                if (dualPistols)
                {
                    foreach (var tp in trigPoints)
                    {
                        if (hasR) dr = Mathf.Min(dr, Vector3.Distance(rIndex, tp));
                        if (hasL) dl = Mathf.Min(dl, Vector3.Distance(lIndex, tp));
                    }
                    sb.Append($"; trigger {trigDesc}: right index {(hasR ? $"{dr * 100f:0.0} cm" : "-")}, left index {(hasL ? $"{dl * 100f:0.0} cm" : "-")} from nearest trigger");
                }
                else
                {
                    if (hasR) dr = Vector3.Distance(rIndex, trig);
                    if (hasL) dl = Vector3.Distance(lIndex, trig);
                    sb.Append($"; trigger {trigDesc}: the right index {(hasR ? $"{dr * 100f:0.0} cm" : "-")}, the left index {(hasL ? $"{dl * 100f:0.0} cm" : "-")} from it" +
                              $"{(hasPalm ? $", the player's palm {Cm(palm, trig)} cm" : "")} ({(dr <= dl ? "right" : "left")} index nearer)");
                }
            }
            else sb.Append("; no trigger found");

            if (hasPalm && cached is Weapon w)
            {
                Vector3 fwd = VisibleForward(w);
                if (Extent(cached, palm, fwd, out float rear, out float front) && rear + front > 1e-3f)
                    sb.Append($"; along the gun: the palm {rear * 100f:0} cm from its rear, {front * 100f:0} cm from its front ({100f * rear / (rear + front):0} % from the rear)");
                if (w.BarrelTransform != null) sb.Append($", muzzle {Vector3.Dot(w.BarrelPosition - palm, fwd) * 100f:0} cm ahead");
                if (gun && !dualPistols && SupportPoint(out Vector3 sp, out bool gameGlove))
                {
                    Vector3 rel = sp - palm;
                    sb.Append($"; the free hand's front: {(gameGlove ? "the game's off-hand glove" : "the own glove, just ahead (the game's off-hand glove is not on the front)")}, " +
                              $"{Vector3.Dot(rel, fwd) * 100f:0} cm ahead of the palm, {Vector3.ProjectOnPlane(rel, fwd).magnitude * 100f:0} cm off the gun's line");
                }
            }
            float gripPalm = !dualPistols && hasPalm && GlovePalm(grip, out Vector3 gPalm, out _, out _) ? Vector3.Distance(palm, gPalm) : -1f;
            if (gripPalm >= 0f) sb.Append($"; the holding glove's palm {gripPalm * 100f:0.0} cm from the player's");
            if (!gun) { sb.Append('.'); return sb.ToString(); }

            // A gun: held by the right glove (or both gloves for dual pistols), drawn, index on trigger(s).
            string why = null;
            if (dualPistols)
            {
                if (itemRight.Renderer == null || itemLeft.Renderer == null) { verdict = HoldVerdict.Check; why = "missing Hand.L or Hand.R mesh"; }
                else if (!trigFound) { verdict = HoldVerdict.Unverified; why = "no trigger found"; }
                else if (dr > 0.1f * s || dl > 0.1f * s) { verdict = HoldVerdict.Check; why = $"index far from trigger (right {dr * 100f:0} cm, left {dl * 100f:0} cm)"; }
                else verdict = HoldVerdict.Ok;
            }
            else if (freeHandItem || gripLeft) { verdict = HoldVerdict.Check; why = "held by the left glove"; }
            else if (itemRight.Renderer == null) { verdict = HoldVerdict.Check; why = "no Hand.R mesh: no weapon hand drawn"; }
            else if (!trigFound) { verdict = HoldVerdict.Unverified; why = "no trigger found"; }
            else if (several) { verdict = HoldVerdict.Unverified; why = "several triggers"; }
            else if (dl < dr) { verdict = HoldVerdict.Check; why = "the left index is nearer the trigger"; }
            else if (dr > 0.1f * s) { verdict = HoldVerdict.Check; why = $"the right index is {dr * 100f:0} cm from the trigger"; }
            else verdict = HoldVerdict.Ok;
            sb.Append(verdict == HoldVerdict.Ok ? ". HOLD OK" : verdict == HoldVerdict.Unverified ? $". HOLD UNVERIFIED ({why})" : $". HOLD CHECK ({why})");
            if (gripPalm > 0.06f * s) sb.Append(" (note: the holding glove's palm is far from the player's)");
            return sb.ToString();
        }

        // Every player weapon, from its prefab: no instance, nothing spawned (the transforms of a prefab are readable).
        private static string HoldAll(string tsv)
        {
            var skipped = new List<string>();
            var defs = Dev.WeaponGallery.Weapons(skipped);
            var rows = new List<string> { "id\tname\tkind\tgloves\twrist_l\twrist_r\told\tnow\tchanged\ttrigger\tr_index_cm\tl_index_cm" };
            int n = 0, changed = 0, guns = 0;
            var changedIds = new List<string>();
            var noRight = new List<string>();
            var leftTrigger = new List<string>();
            var noTrigger = new List<string>();
            foreach (var d in defs)
            {
                var prefab = WeaponPrefab.Load(d);
                var h = prefab != null ? prefab.GetComponentInChildren<Holdable>(true) : null;
                string id = Dev.WeaponGallery.IdName(d);
                if (h == null) { Plugin.Log.LogInfo($"[holdcheck] {id}: no holdable in its prefab"); continue; }
                n++;
                bool gun = IsGunType(d);
                string kind = gun ? d.weaponType.ToString() : d.IsThrowable ? "Throwable" : d.IsMelee || d.slotType == SlotType.BasicMelee ? "Melee" : $"{d.weaponType} (not a gun)";
                if (gun) guns++;
                SkinnedMeshRenderer hl = null, hr = null;
                foreach (var r in h.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    if (r.name == "Hand.L") hl = r;
                    else if (r.name == "Hand.R") hr = r;
                var gl = Glove.Find(h.transform, true, hl);
                var gr = Glove.Find(h.transform, false, hr);
                bool left = GripsLeft(h, gl, gr, gun, out int onL, out int onR, out bool meshesLeft);
                string gloves = (gl.Complete ? "L" : "") + (gr.Complete ? "R" : "") + (hl == null && gl.Complete ? "(no Hand.L mesh)" : "") + (hr == null && gr.Complete ? "(no Hand.R mesh)" : "");
                string Pick(bool l) => !gl.Complete && !gr.Complete ? "none" : !gr.Complete ? "L(free hand)" : l ? "L" : "R";
                string old = Pick(meshesLeft), now = Pick(left);
                bool diff = old != now;
                if (diff) { changed++; changedIds.Add(id); }
                if (gun && !gr.Complete) noRight.Add(id);
                else if (gun && hr == null) noRight.Add(id + " (no Hand.R mesh: no weapon hand drawn)");

                // In the prefab's saved pose (maybe not the idle one): each glove's index from the trigger, in cm of a
                // human hand (the prefab's own glove length taken as 9.8 cm).
                string trigDesc = "none", rIdx = "-", lIdx = "-";
                Glove refGlove = gr.Complete ? gr : gl;
                float unit = refGlove.Complete ? Vector3.Distance(refGlove.Middle1.position, refGlove.Wrist.position) : 0f;
                if (unit > 1e-6f && FindTrigger(h, unit, false, out Vector3 trig, out string td, out bool several))
                {
                    trigDesc = td;
                    float k = HumanHand * 100f / unit;
                    float rv = GlovePalm(gr, out _, out Vector3 ri, out _) ? Vector3.Distance(ri, trig) * k : -1f;
                    float lv = GlovePalm(gl, out _, out Vector3 li, out _) ? Vector3.Distance(li, trig) * k : -1f;
                    if (rv >= 0f) rIdx = $"{rv:0.0}";
                    if (lv >= 0f) lIdx = $"{lv:0.0}";
                    if (gun && !several && rv >= 0f && lv >= 0f && lv < rv) leftTrigger.Add(id);
                }
                else if (gun) noTrigger.Add(id);
                Plugin.Log.LogInfo($"[holdcheck] {id} \"{d.displayName}\" {kind}: gloves {gloves}, wrist meshes left {onL} ({WristMeshes(h, gl)}) right {onR} ({WristMeshes(h, gr)}); " +
                                   $"old rule {old}, now {now}{(diff ? " CHANGED" : "")}; trigger {trigDesc}, saved pose: right index {rIdx} cm, left index {lIdx} cm from it");
                rows.Add(string.Join("\t", id, d.displayName, kind, gloves, $"{onL} {WristMeshes(h, gl)}", $"{onR} {WristMeshes(h, gr)}", old, now, diff ? "1" : "0", trigDesc, rIdx, lIdx));
            }
            string List(List<string> l) => l.Count > 0 ? string.Join(", ", l) : "none";
            string summary = $"[holdcheck] {n} weapons ({guns} guns), {skipped.Count} skipped; changed by the gun rule: {changed} ({List(changedIds)}); " +
                             $"guns without a whole, drawn right glove: {List(noRight)}; guns with no trigger found: {List(noTrigger)}; " +
                             $"guns whose left index is nearer the trigger in the saved pose: {List(leftTrigger)}";
            Plugin.Log.LogInfo(summary);
            if (!string.IsNullOrEmpty(tsv))
            {
                File.WriteAllLines(tsv, rows);
                summary += $"; written to {tsv}";
            }
            return summary;
        }

        // Each gun in its weapon slot, drawn, then its hold measured (HoldReport) once the draw has settled. A gun that
        // cannot be equipped or measured is counted to check, and the cycle goes on: it always ends with its line.
        // The wiki's pistols (13) and revolvers (6), as tools/test/gallery/weapons.tsv names them: the two-hand veto
        // (OneHandedGun, from the game's own weapon type and weight class) must catch each, and only these.
        private static readonly HashSet<string> WikiHandguns = new HashSet<string>
        {
            "Weapon_Dirk", "Weapon_Socom9", "Weapon_StarAndWitness", "Weapon_Gravekeeper", "Weapon_Beck", "Weapon_Salamander",
            "Weapon_Bronco", "Weapon_FlickerZip", "Weapon_Unknown", "Weapon_HellnBack", "Weapon_Cavalier", "Weapon_TerrierURB",
            "Weapon_KleinBauer",
            "Weapon_Snut38", "Weapon_PalehorseTopclipper", "Weapon_Balthazar", "Weapon_WyattPulsar", "Weapon_Blackwater", "Weapon_DeathsToll",
        };

        private IEnumerator HoldCycle(List<WeaponSO> guns, float dwell)
        {
            var check = new List<string>();
            var unverified = new List<string>();
            var braced = new List<string>();
            var nearMiss = new List<string>();
            var vetoed = new List<string>();
            var vetoNotWiki = new List<string>();
            var wikiMissed = new List<string>();
            var wikiSeen = new HashSet<string>();
            int okCount = 0, done = 0, oneHanded = 0;
            foreach (var def in guns)
            {
                string id;
                try { id = Dev.WeaponGallery.IdName(def); } catch { id = def != null ? def.name : "?"; }
                // The veto, from the definition (whether or not the gun can be drawn below).
                bool veto = OneHandedGun(def), wiki = WikiHandguns.Contains(id);
                if (wiki) wikiSeen.Add(id);
                if (veto) { vetoed.Add($"{id} ({GunTypeText(def)})"); if (!wiki) vetoNotWiki.Add($"{id} ({GunTypeText(def)})"); }
                else if (wiki)
                {
                    wikiMissed.Add($"{id} ({GunTypeText(def)})");
                    Plugin.Log.LogWarning($"[twohand] classify {id}: the wiki calls it a pistol or a revolver, but the veto does not catch it ({GunTypeText(def)}).");
                }
                string err = PutAway();
                InventorySlot slot = InventorySlot.None;
                if (err == null)
                {
                    yield return Pause(0.25f);
                    err = RemoveOld(def, out slot);
                }
                if (err == null)
                {
                    yield return null; // the old item's instance goes (as the gallery waits)
                    yield return null;
                    err = Spawn(def, slot);
                }
                if (err == null)
                {
                    yield return null;
                    err = Draw(slot);
                }
                if (err != null) { Plugin.Log.LogWarning($"[hold] cycle {id}: {err}"); check.Add(id + " (not equipped)"); continue; }
                yield return Pause(dwell);
                HoldVerdict v = CycleCheck(def, id, dwell);
                done++;
                if (v == HoldVerdict.Ok) okCount++;
                else if (v == HoldVerdict.Unverified) unverified.Add(id);
                else check.Add(id);
                // Both hands (TwoHand): does the game hold it with two hands, as the classification saw it while drawn.
                try
                {
                    string c = FrontReport(out int kind);
                    Plugin.Log.LogInfo($"[twohand] classify {id}: {c}");
                    if (kind == 1) braced.Add(id);
                    else if (kind == 2) nearMiss.Add(id);
                    else if (kind == 0) oneHanded++;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"[twohand] classify {id}: failed: {e.Message}"); }
            }
            Plugin.Log.LogInfo($"[hold] cycle done: {done} guns checked, {okCount} HOLD OK, {unverified.Count} unverified ({(unverified.Count > 0 ? string.Join(", ", unverified) : "none")}); " +
                               $"to check: {(check.Count > 0 ? string.Join(", ", check) : "none")}");
            foreach (var w in WikiHandguns) if (!wikiSeen.Contains(w)) wikiMissed.Add(w + " (not among the player's guns)");
            string None(List<string> l) => l.Count > 0 ? string.Join(", ", l) : "none";
            Plugin.Log.LogInfo($"[twohand] classify done: {braced.Count} braced with both hands ({None(braced)}), {oneHanded} one-handed; " +
                               $"{vetoed.Count} kept one-handed by the veto ({None(vetoed)}); wiki handguns the veto misses: {None(wikiMissed)}; " +
                               $"vetoed but not a wiki handgun: {None(vetoNotWiki)}; off-hand glove ahead but past the limits, to check: {None(nearMiss)}.");
            holdCycle = null;
        }

        private HoldVerdict CycleCheck(WeaponSO def, string id, float dwell)
        {
            try
            {
                if (!(cached is Weapon w) || w.weaponDefinition == null || w.weaponDefinition.id.value != def.id.value)
                {
                    Plugin.Log.LogInfo($"[hold] cycle {id}: not in hand after {dwell:0.0} s");
                    return HoldVerdict.Check;
                }
                string line = HoldReport(out HoldVerdict v);
                Plugin.Log.LogInfo($"[hold] cycle {id} {line.Substring(7)}");
                return v == HoldVerdict.NotGun ? HoldVerdict.Check : v;
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[hold] cycle {id}: check failed: {e.Message}");
                return HoldVerdict.Check;
            }
        }

        private static IEnumerator Pause(float s)
        {
            float until = Time.unscaledTime + s;
            while (Time.unscaledTime < until) yield return null;
        }

        private static string PutAway()
        {
            try
            {
                var em = StaticInstance<GameManager>.Instance?.EquipmentManager;
                if (em == null) return "no player";
                if (em.weaponCurrentSlot != InventorySlot.None) em.ChangeWeapon(InventorySlot.None, true);
                return null;
            }
            catch (System.Exception e) { return e.Message; }
        }

        // As the weapon gallery loads a weapon: straight into its paperdoll slot, what was there removed first (the
        // backpack is never used).
        private static string RemoveOld(WeaponSO def, out InventorySlot slot)
        {
            slot = InventorySlot.None;
            try
            {
                var em = StaticInstance<GameManager>.Instance.EquipmentManager;
                var slotUi = StaticInstance<UIManager>.Instance.Paperdoll.GetSlotOfType(def.slotType);
                if (slotUi == null) return "no paperdoll slot for " + def.slotType;
                slot = slotUi.exactSlot;
                var old = slotUi.itemInSlot;
                if (old != null)
                {
                    em.RemoveUsableFromHands(old); // the game only takes it out of the hands when it is the one held
                    old.GetRemovedByExternalFactor("SulfurVR hold check");
                }
                return null;
            }
            catch (System.Exception e) { return e.Message; }
        }

        private static string Spawn(WeaponSO def, InventorySlot slot)
        {
            try
            {
                var ui = StaticInstance<UIManager>.Instance;
                ui.InventoryUI.SpawnItemInSlot(def, slot, null);
                var item = ui.Paperdoll.GetSlot(slot).itemInSlot;
                return item == null || item.itemDefinition != def ? $"did not land in {slot}" : null;
            }
            catch (System.Exception e) { return e.Message; }
        }

        private static string Draw(InventorySlot slot)
        {
            try
            {
                var em = StaticInstance<GameManager>.Instance.EquipmentManager;
                if (em.weaponCurrentSlot != slot) em.ChangeWeapon(slot, true);
                return null;
            }
            catch (System.Exception e) { return e.Message; }
        }
    }
}
