using System.Collections;
using System.Collections.Generic;
using System.Text;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.Hands
{
    // A gun's parts during its reload, and the test command that checks them.
    //
    // Some guns carry a second magazine, clip or round for their reload animation, parked away from the gun where the
    // flat game's camera does not look (the Rokua's and the Flock's Magazine2, the Longboy's clip, the Dakota's shell,
    // Hell n Back's two "Fake" magazines). Parked, such a spare can sit right by the eyes in VR; but the animation then
    // brings it to the gun, and there it is the magazine the player sees going in. So during a reload a spare is hidden
    // while it is parked, and shown from the moment a glove of the item (drawn or not) has it.
    // A name says nothing: the "FakeMagazine" of the Palehorse and of the Pierre-Fusil and the "FakeClip" of the
    // Drifter 9 are their only magazines, in the gun all along. What tells a spare is that nothing joins it to the gun
    // at rest: the parts at the holding wrist, what touches those, and so on, are the gun. One of those is hidden only
    // while the reload has taken it out of the gun and left it by the eyes (the old magazine), no glove on it.
    internal sealed partial class HandRig
    {
        private sealed class Spare
        {
            public Renderer R;
            public bool Own;             // joined to the gun at rest: no spare
            public Transform At;         // what moves it, and its middle there
            public Vector3 Mid;
            public Vector3[] Rest;       // its middle at rest, in each of gunFrames
            public float Half;
            public bool Fake, Stray;     // named as the game's spare magazines; hidden at rest too (Judge)
            public bool Parked, Off;     // Off: hidden by the rig now
            // A skinned part of the gun: its weights cannot be read, and in the gun the nearest bone may be another
            // part's. Followed by its drawn bounds (Live: the last frame they could not be trusted) until it is hidden,
            // out of the gun, where the nearest bone is its own (Sure).
            public SkinnedMeshRenderer S;
            public Transform[] Bones;
            public bool Sure, Turned;    // Turned: updated off screen by the rig, put back as the reload ends
            public int Live;
            public int Away;             // the frame a part of the gun was first left by the eyes (0: it is not)
        }
        private readonly List<Spare> spares = new List<Spare>();
        // The item, its gloves' wrists, what carries its barrels. A part still in the gun keeps its place in one of them
        // at least, however the animation tilts, breaks open or lets go of the gun.
        private readonly List<Transform> gunFrames = new List<Transform>();
        private bool heldGun, sparesMarked, reloadOn, resumed; // resumed: drawn in the middle of a reload
        private int boundFrame;
        private float reloadedAt = -1f; // when the game was last reloading, this time held
        // Metres for a human-size hand, except from the eyes: a part this near them is hidden while parked or left there.
        // Back within ParkedAt of where it was parked, or OutOfPlay from both gloves, a spare is parked again; brought
        // once and let go, it is hidden only nearer the eyes (LooseEyes). A part has left the gun LeftBy from its place.
        private const float SpareEyes = 0.5f, ShowEyes = 0.55f, LooseEyes = 0.25f, ParkedAt = 0.1f, OutOfPlay = 0.6f, LeftBy = 0.12f, ReloadTail = 2f;
        private const int SettleFrames = 3; // frames drawn before a mesh's bounds are trusted

        // To the end of the animation: the game counts the rounds in (isReloading over) before it ends. Its animation type
        // is put back by the next clip's event only, which a cancelled reload may miss: a tail, not for long.
        private bool Reloading(Holdable held)
        {
            if (!(held is Weapon w)) return false;
            if (w.isReloading) { reloadedAt = Time.time; return true; }
            if (reloadedAt >= 0f && w.CurrentAnimationType == WeaponState.Reload && Time.time - reloadedAt < ReloadTail) return true;
            reloadedAt = -1f;
            return false;
        }

        private static Transform NearestBone(Transform[] bones, Vector3 p, Transform none)
        {
            float best = float.MaxValue;
            if (bones != null)
                foreach (var t in bones)
                {
                    if (t == null || IsHandBone(t)) continue;
                    float d = (t.position - p).sqrMagnitude;
                    if (d < best) { best = d; none = t; }
                }
            return none;
        }

        // What moves a watched mesh, from where it is now (w.B): itself, or for a skinned one the nearest bone. Followed
        // so, it is found even while it is not drawn (its bounds are not kept then).
        private static void Anchor(Watch w)
        {
            w.Half = w.B.extents.magnitude;
            w.At = w.Mesh != null ? w.R.transform : NearestBone(w.Bones, w.B.center, w.R.transform);
            w.Mid = w.Mesh != null ? w.Mesh.bounds.center : w.At.InverseTransformPoint(w.B.center);
        }

        // Where a part is now; false when nothing says it.
        private static bool Follow(Spare s, out Vector3 mid)
        {
            mid = default;
            if (s.R == null || s.At == null) return false;
            if (s.S == null || s.Sure) { mid = s.At.TransformPoint(s.Mid); return true; }
            if (!s.S.enabled || !s.S.gameObject.activeInHierarchy) { s.Live = Time.frameCount; return false; }
            if (!s.S.updateWhenOffscreen) { s.S.updateWhenOffscreen = s.Turned = true; s.Live = Time.frameCount; return false; }
            if (Time.frameCount - s.Live < SettleFrames) return false;
            Bounds b = s.S.bounds;
            mid = b.center;
            return b.extents.sqrMagnitude <= 1f;
        }

        private float FromGloves(Vector3 p)
        {
            float d = float.MaxValue;
            if (itemLeft != null && itemLeft.Complete) d = Vector3.Distance(p, itemLeft.Wrist.position);
            if (itemRight != null && itemRight.Complete) d = Mathf.Min(d, Vector3.Distance(p, itemRight.Wrist.position));
            return d;
        }

        private bool LeftGun(Spare s, Vector3 mid, float by)
        {
            for (int i = 0; i < gunFrames.Count; i++)
                if (gunFrames[i] != null && Vector3.Distance(mid, gunFrames[i].TransformPoint(s.Rest[i])) <= by) return false;
            return true;
        }

        private static Bounds BoxIn(Matrix4x4 m, Bounds l)
        {
            Vector3 e = l.extents;
            return new Bounds(m.MultiplyPoint3x4(l.center), 2f * new Vector3(
                Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z,
                Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z,
                Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z));
        }

        // A watched mesh's box in the item's frame, so that the way the gun points does not swell it. A skinned one: its
        // own box, if that is the one its drawn bounds come from, else those bounds as they are (rough: true).
        private static Bounds ItemBox(Watch w, Transform item, out bool rough)
        {
            rough = false;
            if (w.Mesh != null) return BoxIn(item.worldToLocalMatrix * w.R.transform.localToWorldMatrix, w.Mesh.bounds);
            if (w.R is SkinnedMeshRenderer s)
            {
                Transform root = s.rootBone != null ? s.rootBone : s.transform;
                Bounds world = BoxIn(root.localToWorldMatrix, s.localBounds);
                if ((world.center - w.B.center).magnitude < 0.03f && (world.extents - w.B.extents).magnitude < 0.03f)
                    return BoxIn(item.worldToLocalMatrix * root.localToWorldMatrix, s.localBounds);
            }
            rough = true;
            return new Bounds(item.InverseTransformPoint(w.B.center), w.B.size / Mathf.Max(1e-5f, Mathf.Abs(item.lossyScale.x)));
        }

        // The gun's parts and its spares, told apart at rest: once all its meshes are judged (their bounds still follow
        // them then), or as a reload starts before that. Drawn in the middle of a reload, its parts are not at rest: only
        // the spares then, until the next reload.
        private void MarkSpares(Holdable held)
        {
            spares.Clear();
            gunFrames.Clear();
            sparesMarked = true;
            Transform hand = HoldingWrist(), item = held.transform;
            if (hand == null) return;
            gunFrames.Add(item);
            if (itemLeft.Complete) gunFrames.Add(itemLeft.Wrist);
            if (itemRight.Complete) gunFrames.Add(itemRight.Wrist);
            if (held is StarAndWitness sw)
            {
                if (sw.barrelLeft != null) gunFrames.Add(sw.barrelLeft.parent);
                if (sw.barrelRight != null) gunFrames.Add(sw.barrelRight.parent);
            }
            else if (held is Weapon wp && wp.BarrelTransform != null) gunFrames.Add(wp.BarrelTransform.parent);

            float k = TargetLength / HumanHand, unit = k / Mathf.Max(1e-5f, Mathf.Abs(item.lossyScale.x)), near = float.MaxValue; // unit: a metre in the item's frame
            Vector3 first = item.InverseTransformPoint(hand.position);
            Vector3 second = !dualPistols ? first : item.InverseTransformPoint((hand == itemLeft.Wrist ? itemRight : itemLeft).Wrist.position);
            float FromHold(Bounds b) => Mathf.Sqrt(Mathf.Min(b.SqrDistance(first), b.SqrDistance(second)));
            int roughs = 0;
            foreach (var w in watched)
            {
                w.Ok = w.InHand = false;
                if (w.R == null || strays.Contains(w.R)) continue;
                if (w.Mesh != null) w.Ok = Posed(w, out w.B);
                else if (w.R.enabled && w.R.gameObject.activeInHierarchy && !Hidden.Contains(w.R) && Time.frameCount - w.Since >= SettleFrames)
                {
                    w.B = w.R.bounds;
                    w.Ok = w.B.extents.sqrMagnitude <= 1f;
                }
                if (!w.Ok) continue;
                w.Box = ItemBox(w, item, out bool rough);
                if (rough) roughs++;
                near = Mathf.Min(near, FromHold(w.Box));
            }
            float seed = Mathf.Max(PalmReach * unit, near + Touching * unit);
            foreach (var w in watched) if (w.Ok && FromHold(w.Box) <= seed) w.InHand = true;
            for (bool grew = true; grew;)
            {
                grew = false;
                foreach (var a in watched)
                {
                    if (!a.Ok || a.InHand) continue;
                    Bounds wide = a.Box;
                    wide.Expand(2f * Touching * unit);
                    foreach (var b in watched)
                        if (b.InHand && wide.Intersects(b.Box)) { a.InHand = grew = true; break; }
                }
            }
            StringBuilder sb = null;
            int apart = 0;
            foreach (var w in watched)
            {
                bool stray = w.R != null && strays.Contains(w.R), own = !stray && w.InHand;
                if (stray ? w.At == null : !w.Ok || own && resumed || MowlockHands.IsHandle(w.R)) continue; // the Mowlock's handle: in the free hand
                if (!stray) Anchor(w);
                Vector3 mid = w.At.TransformPoint(w.Mid);
                var rest = new Vector3[gunFrames.Count];
                for (int i = 0; i < rest.Length; i++) if (gunFrames[i] != null) rest[i] = gunFrames[i].InverseTransformPoint(mid);
                var skin = own ? w.R as SkinnedMeshRenderer : null;
                spares.Add(new Spare
                {
                    R = w.R, Own = own, At = w.At, Mid = w.Mid, Rest = rest, Half = Mathf.Min(w.Half, 0.1f * k), S = skin, Bones = skin != null ? w.Bones : null,
                    Fake = w.R.name.IndexOf("Fake", System.StringComparison.OrdinalIgnoreCase) >= 0, Stray = stray, Parked = !own, Off = stray
                });
                if (own) continue;
                apart++;
                sb = sb == null ? new StringBuilder() : sb.Append(", ");
                sb.Append($"{w.R.name} (by {w.At.name}) {Vector3.Distance(mid, hand.position):0.00} m from the hand, {Vector3.Distance(mid, VR.HeadRig.HeadWorldPosition):0.00} m from the eyes");
            }
            if (sb != null) Plugin.Log.LogInfo($"[hands] {held.name}: {apart} spare part(s) apart from the gun{(roughs > 0 ? $" ({roughs} box(es) rough)" : "")}: {sb}.");
        }

        // After FindStrays, which hides the strays each time.
        private void TendSpares(Holdable held)
        {
            if (!heldGun || !Reloading(held))
            {
                if (!reloadOn) return;
                reloadOn = resumed = false;
                foreach (var s in spares)
                {
                    s.Parked = !s.Own;
                    Settle(s);
                    if (s.Stray) { s.Off = true; continue; } // hidden at rest: FindStrays has it already
                    if (!s.Off) continue;
                    s.Off = false;
                    if (s.R != null) { Hidden.Remove(s.R); s.R.enabled = true; }
                }
                if (watched.Count > 0) sparesMarked = false; // not all judged yet: told apart again, at rest
                return;
            }
            reloadOn = true;
            if (!sparesMarked)
            {
                if (Time.frameCount - boundFrame < SettleFrames) { resumed = true; return; }
                MarkSpares(held);
            }
            float k = TargetLength / HumanHand;
            Vector3 eyes = VR.HeadRig.HeadWorldPosition;
            foreach (var s in spares)
            {
                if (!Follow(s, out Vector3 mid)) continue;
                float fromGlove = FromGloves(mid) - s.Half, fromEyes = Vector3.Distance(mid, eyes);
                bool inGlove = fromGlove <= StrayReach * k, hide;
                if (s.Own)
                {
                    // A few frames in a row, never on one frame's bounds; shown again a little farther (no blinking at the limit).
                    if (inGlove || fromEyes >= (s.Off ? ShowEyes : SpareEyes) || !LeftGun(s, mid, LeftBy * k)) s.Away = 0;
                    else if (s.Away == 0) s.Away = Time.frameCount; // placed more than once a frame
                    hide = s.Away != 0 && Time.frameCount - s.Away >= SettleFrames;
                }
                else if (dualPistols && s.Fake) hide = true; // moved with the wrong pistol (CollectLeftBones), it would float beside it
                else
                {
                    if (inGlove) s.Parked = false;
                    else if (fromGlove > OutOfPlay * k || Vector3.Distance(mid, held.transform.TransformPoint(s.Rest[0])) < ParkedAt * k) s.Parked = true;
                    // Parked and hidden once, it stays so until a glove has it (no blinking at the limit).
                    hide = s.Parked ? s.Off || s.Stray || s.Fake || fromEyes < SpareEyes : fromEyes < (inGlove ? NearEyes : LooseEyes);
                }
                if (hide)
                {
                    if (s.S != null && !s.Sure)
                    {
                        s.At = NearestBone(s.Bones, mid, s.At);
                        s.Mid = s.At.InverseTransformPoint(mid);
                        s.Sure = true;
                    }
                    s.Off = true;
                    Hidden.Add(s.R);
                }
                else if (Hidden.Remove(s.R) && s.Off) { s.Off = false; s.R.enabled = true; }
            }
        }

        private static void Settle(Spare s)
        {
            if (s.Turned && s.S != null) s.S.updateWhenOffscreen = false;
            s.Turned = false;
            s.Away = 0;
            if (s.Own) s.Sure = false; // the bone found out of the gun may be another's: the next reload starts from its bounds
        }

        private void ForgetSpares()
        {
            foreach (var s in spares)
            {
                Settle(s);
                if (s.Off && s.R != null) Hidden.Remove(s.R);
            }
            spares.Clear();
            gunFrames.Clear();
            heldGun = sparesMarked = reloadOn = resumed = false;
            reloadedAt = -1f;
            boundFrame = Time.frameCount;
        }

        // For the spectator's camera: a "Fake" magazine is left out only while it is a spare that is parked.
        private bool FakeInPlay(Renderer r)
        {
            if (!heldGun || !sparesMarked) return false;
            foreach (var s in spares) if (s.R == r) return !s.Parked;
            return true;
        }

        // ---- The test: reload [rounds left]
        //
        // Empties the held gun (a gun loaded round by round: two short of full, or to the rounds given), reloads it as
        // the game does and looks at each of its parts at the end of each frame, until the animation ends: hidden by the
        // rig, or by the game (inactive, its renderer off, scaled to nothing), when, and how near a glove or the eyes.
        // One result line per reload. CHECK, to look at in the captures, when:
        // - the rig hid a part of a gun without spares, hid something a glove had, or did not show a part again;
        // - a spare the game draws was never shown (not Hell n Back's "Fake" ones, hidden on purpose: TendSpares);
        // - something was drawn with its middle within SeenEyes of the eyes;
        // - no round went in, or the reload did not end.

        private const float SeenEyes = 0.25f, ReloadLimit = 15f;
        private sealed class ReloadPart
        {
            public Renderer R;
            public Spare S; // how the rig follows it (null: it does not)
            public readonly StringBuilder Mod = new StringBuilder(), Game = new StringBuilder(), Eyes = new StringBuilder();
            public float ModSince = -1f, GameSince = -1f, EyesSince = -1f, ModNear = float.MaxValue, EyesNear = float.MaxValue;
            public bool Held, Before, Shown, Drawn; // Held: hidden by the rig while a glove had it; Before: drawn at rest; Drawn: by the game
        }
        private Coroutine reloadCheck;

        private string ReloadCommand(string[] a)
        {
            if (!Dev.TestMode.Active && !Dev.Armory.Available) return "reload: development builds only";
            if (!heldGun || !(cached is Weapon w)) throw new System.Exception("no gun in the hand");
            if (!w.reloadWithButton || w.iAmmoMax <= 0) throw new System.Exception(w.name + " has no reload");
            int left = a.Length > 0 ? int.Parse(a[0]) : w.weaponDefinition != null && w.weaponDefinition.keepLoadingIfRoom ? w.iAmmoMax - 2 : 0;
            left = Mathf.Clamp(left, 0, w.iAmmoMax - 1);
            if (reloadCheck != null) StopCoroutine(reloadCheck);
            reloadCheck = StartCoroutine(ReloadCheck(w, left));
            return $"{w.name} reloads from {left} of {w.iAmmoMax}";
        }

        private bool RigHides(Renderer r) => Hidden.Contains(r) || r.forceRenderingOff;

        private IEnumerator ReloadCheck(Weapon w, int left)
        {
            string gun = $"{GunKey(w)} {w.name}";
            float until = Time.unscaledTime + 8f;
            while (w != null && cached == w && Reloading(w) && Time.unscaledTime < until) yield return null;
            if (w == null || cached != w) { Plugin.Log.LogWarning($"[reload] {gun}: NOT DONE, put away."); yield break; }
            w.iAmmoCurrent = left;
            w.UpdateAmmo();
            w.UpdateMagazine(); // the rounds seen in the magazine, as after a shot
            yield return null;
            var end = new WaitForEndOfFrame();
            yield return end;

            var parts = new List<ReloadPart>();
            foreach (var r in w.GetComponentsInChildren<Renderer>(true))
                if ((r is MeshRenderer || r is SkinnedMeshRenderer) && !IsRigBodyName(r.name))
                    parts.Add(new ReloadPart { R = r, Before = r.enabled && r.gameObject.activeInHierarchy && !RigHides(r) });

            w.Reload();
            until = Time.unscaledTime + 2f;
            while (w != null && !w.isReloading && Time.unscaledTime < until) yield return null;
            if (w == null || !w.isReloading)
            {
                Plugin.Log.LogWarning($"[reload] {gun}: NOT DONE, the game did not start it ({(w != null ? $"{w.iAmmoCurrent}/{w.iAmmoMax} loaded, {w.GetStoredAmmo()} in store" : "gone")}).");
                yield break;
            }
            float start = Time.unscaledTime, t = 0f, reach = StrayReach * TargetLength / HumanHand;
            while (w != null && cached == w && Reloading(w) && t < ReloadLimit)
            {
                yield return end;
                t = Time.unscaledTime - start;
                if (w == null || cached != w || !reloadOn && t > 0.1f) break; // over for the rig this frame
                Vector3 eyes = VR.HeadRig.HeadWorldPosition;
                foreach (var p in parts)
                {
                    Renderer r = p.R;
                    if (r == null) continue;
                    if (p.S == null && sparesMarked) p.S = spares.Find(s => s.R == r);
                    bool active = r.gameObject.activeInHierarchy, mod = active && RigHides(r);
                    Transform by = p.S != null && p.S.At != null ? p.S.At : r.transform;
                    bool game = !active || !mod && !r.enabled || by.lossyScale.sqrMagnitude < 1e-8f, near = false;
                    if (!game && p.S != null && Follow(p.S, out Vector3 mid))
                    {
                        float fromGlove = FromGloves(mid) - p.S.Half, fromEyes = Vector3.Distance(mid, eyes);
                        if (mod)
                        {
                            p.ModNear = Mathf.Min(p.ModNear, fromGlove);
                            if (fromGlove <= reach && fromEyes >= NearEyes) p.Held = true;
                        }
                        else if (fromEyes < SeenEyes) { near = true; p.EyesNear = Mathf.Min(p.EyesNear, fromEyes); }
                    }
                    if (!game) { p.Drawn = true; if (!mod) p.Shown = true; }
                    Span(p.Mod, ref p.ModSince, mod, t);
                    Span(p.Game, ref p.GameSince, game, t);
                    Span(p.Eyes, ref p.EyesSince, near, t);
                }
            }
            float took = t;
            if (w == null || cached != w) { Plugin.Log.LogWarning($"[reload] {gun}: NOT DONE, put away after {took:0.00} s."); yield break; }
            bool stuck = Reloading(w), withSpares = spares.Exists(s => !s.Own);
            int now = w.iAmmoCurrent;
            until = Time.unscaledTime + 0.3f;
            while (Time.unscaledTime < until) yield return null;
            yield return end;

            StringBuilder bad = new StringBuilder(), rig = new StringBuilder(), off = new StringBuilder();
            void Bad(string what) { if (bad.Length > 0) bad.Append(", "); bad.Append(what); }
            if (stuck) Bad($"not over after {ReloadLimit:0} s");
            if (now <= left) Bad("no round went in");
            int byGame = 0, lost = 0;
            foreach (var p in parts)
            {
                if (p.R == null) continue;
                Span(p.Mod, ref p.ModSince, false, took);
                Span(p.Game, ref p.GameSince, false, took);
                Span(p.Eyes, ref p.EyesSince, false, took);
                string name = p.R.name;
                bool spare = p.S != null && !p.S.Own, dualFake = spare && dualPistols && p.S.Fake;
                if (p.S == null && p.Drawn) lost++;
                if (p.Mod.Length > 0)
                {
                    if (rig.Length > 0) rig.Append("; ");
                    rig.Append($"{name} {p.Mod}s, {(p.ModNear < float.MaxValue ? $"{p.ModNear:0.00} m from a glove at the nearest" : "not followed")}, " +
                               $"{(dualFake ? "a dual pistol's spare, hidden on purpose" : spare ? "a spare" : "a part of the gun")}{(p.Shown ? "" : ", never shown")}");
                }
                if (p.Before && !stuck && RigHides(p.R)) Bad($"{name} not shown again");
                if (p.Mod.Length > 0 && !dualFake)
                {
                    if (!spare && !withSpares) Bad($"{name} hidden, a part of the gun");
                    if (p.Held) Bad($"{name} hidden in a glove");
                    if (spare && p.Drawn && !p.Shown) Bad($"{name} never shown");
                }
                if (p.Eyes.Length > 0) Bad($"{name} {p.EyesNear:0.00} m from the eyes {p.Eyes}s");
                if (p.Game.Length == 0) continue;
                byGame++;
                if (byGame > 12) continue;
                if (off.Length > 0) off.Append("; ");
                off.Append($"{name} {p.Game}s");
            }
            Plugin.Log.LogInfo($"[reload] {gun}: {took:0.00} s, {parts.Count} part(s){(lost > 0 ? $" ({lost} drawn but not followed)" : "")}, {left} to {now} of {w.iAmmoMax}: " +
                               $"{(bad.Length > 0 ? "CHECK " + bad : "RELOAD OK")}. Hidden by the rig: {(rig.Length > 0 ? rig.ToString() : "none")}. " +
                               $"By the game: {(byGame > 0 ? off.ToString() : "none")}{(byGame > 12 ? $"; and {byGame - 12} more" : "")}.");
            reloadCheck = null;
        }

        // One more look at a state: its spells written as "from-to " in seconds.
        private static void Span(StringBuilder sb, ref float since, bool on, float t)
        {
            if (on && since < 0f) since = t;
            else if (!on && since >= 0f) { sb.Append($"{since:0.00}-{t:0.00} "); since = -1f; }
        }
    }
}
