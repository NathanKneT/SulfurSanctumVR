using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.World;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Interact (pick up, open, talk) reaches from the hand, not from the flat game's camera (0.4.1 launch feedback).
    //
    // The game chooses what interact takes in InteractionManager.ManualUpdate: every active Interactable within
    // interactionRadius of Player.aim is a candidate when the way to its aim point is within minimumInteractDot (0.6,
    // about 53 degrees) of aim.forward, or when it is within about 0.7 m of aim on the floor plan
    // (closeInteractionThresholdSquared); the best mix of angle (97%) and nearness (3%) wins, its prompt shows (a
    // pickup's name, or the indicator's icons) and a press of interact (QueuePickup) takes it. Player.aim is on the
    // flat camera rig, and in VR that rig only keeps the body's yaw with its pitch at 0 during the game's update
    // (HeadRig): the cone looked level along the body, not where the player looked, never where a hand pointed. An
    // item on the floor near the feet was out of it unless the player stepped back.
    //
    // Now ManualUpdate's two reads of aim, its position and its forward, go through ours (transpiler): the free hand's
    // palm, and where that hand points (the controller's aim, as a gun in that hand would point: "Gun angle"). Point at
    // an item, a door or someone and press interact; anything within about 0.7 m of the hand on the floor plan is in
    // reach whatever the hand points at, so reaching for it works too. Which one is taken, the prompt and the rules
    // stay the game's.
    //
    // The free hand, not whichever hand is nearer: the weapon hand points the gun at enemies and would keep catching
    // the loot it sweeps over, while the free hand is the empty one, the hand that takes things. One hand for each job,
    // nothing to guess. Its controller lost for more than 0.4 s (PS VR2's left one drops out at times; SteamVRInput
    // keeps its last pose): the weapon hand, then the head. Hands > InteractWith gives the weapon hand or the head
    // (where the headset looks) instead.
    //
    // Only a raised hand points: its palm no lower than the waist (0.55 m under the eyes) and pointing no steeper than
    // 65 degrees down (with some slack before it counts as lowered again: 0.65 m, 75 degrees). A hand hanging at the
    // side points down and ahead at the floor (the 43 degree Gun angle), and interact shares Cross with reload: a
    // reload in a fight would have taken the loot, opened the door or started the dialogue under that resting hand.
    // A lowered hand gives the head (where the player looks, as on a flat screen), whose own near rule still takes
    // what lies at the feet.
    //
    // The game turns the chosen prompt toward aim, now the hand: it is turned back toward the eyes right after.
    //
    // In test runs (or after "reach trace on") each press of interact logs "[reach] interact pressed" (what the ray
    // had, from where: hand, or head and why, and whether the game took it) and each change of target or source logs
    // "[reach] target". Dev command "reach" tells what the ray reaches now and what the game's own aim would have;
    // "reach drop" and "reach point" set up a null-headset test.
    internal static class InteractReach
    {
        private static bool patched;
        private static bool rayOn;               // this frame's ManualUpdate reads our ray
        private static Vector3 rayOrigin, rayDir;
        private static string raySource = "game";
        private static string lastSource;
        private static Interactable lastTarget;
        private static int faceFailures;
        /// <summary>Log each press and every change of target (on in test runs; "reach trace on|off").</summary>
        internal static bool Trace = Dev.TestMode.Active;
        private static Pickup dropped;           // the last "reach drop"
        private const float LostAfter = 0.4f;    // seconds on a kept pose before a controller counts as lost
        private static readonly float[] heldSince = { -1f, -1f }; // left, right: since when the pose is a kept one
        private static readonly bool[] raised = { true, true };    // left, right: raised (with the hysteresis)
        // Raised: the palm at most this far under the eyes and pointing no steeper than this below level; lowered
        // past the second pair.
        private const float RaiseDrop = 0.55f, LowerDrop = 0.65f, RaisePitch = 65f, LowerPitch = 75f;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static void Patch(Harmony h)
        {
            Dev.DevCommands.Register("reach", Command);
            MethodInfo target = AccessTools.Method(typeof(InteractionManager), nameof(InteractionManager.ManualUpdate));
            if (target == null) { Plugin.Log.LogWarning("[reach] InteractionManager.ManualUpdate not found: interact keeps the flat camera's aim."); return; }
            try
            {
                h.Patch(target, prefix: new HarmonyMethod(typeof(InteractReach), nameof(Before)),
                        postfix: new HarmonyMethod(typeof(InteractReach), nameof(After)),
                        transpiler: new HarmonyMethod(typeof(InteractReach), nameof(Transpile)));
            }
            catch (Exception e) { Plugin.Log.LogWarning("[reach] not patched, interact keeps the flat camera's aim: " + e.Message); }
        }

        // ---- Transpiler: "PlayerScript.aim.position" and "PlayerScript.aim.forward" read ours

        private static bool ReadsAim(CodeInstruction i) =>
            i.opcode == OpCodes.Ldfld && i.operand is FieldInfo f && f.Name == nameof(Player.aim) && f.DeclaringType == typeof(Player);

        private static bool Getter(CodeInstruction i, string name) =>
            (i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt) && i.operand is MethodInfo m
            && m.DeclaringType == typeof(Transform) && m.Name == name;

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            MethodInfo origin = AccessTools.Method(typeof(InteractReach), nameof(Origin));
            MethodInfo forward = AccessTools.Method(typeof(InteractReach), nameof(Forward));
            var at = new List<int>();
            int positions = 0, forwards = 0;
            for (int i = 0; i + 1 < code.Count; i++)
            {
                if (!ReadsAim(code[i])) continue;
                if (Getter(code[i + 1], "get_position")) { positions++; at.Add(i + 1); }
                else if (Getter(code[i + 1], "get_forward")) { forwards++; at.Add(i + 1); }
            }
            // Both or neither: a cone from the hand pointing along the body (or the reverse) would be worse than either.
            if (positions != 1 || forwards != 1 || origin == null || forward == null)
            {
                Plugin.Log.LogWarning($"[reach] ManualUpdate reads aim's position {positions} time(s) and its forward {forwards} time(s) " +
                                      "where 1 and 1 were expected: interact keeps the flat camera's aim.");
                return code;
            }
            // The game's call becomes ours in place (its labels stay); ours takes the aim transform it would have read.
            foreach (int i in at)
            {
                bool pos = Getter(code[i], "get_position");
                code[i].opcode = OpCodes.Call;
                code[i].operand = pos ? origin : forward;
            }
            patched = true;
            Plugin.Log.LogInfo("[reach] interact reaches from the hand: the game's choice of what to take reads the free hand " +
                               $"(Hands > InteractWith = {VRConfig.InteractWith.Value}).");
            return code;
        }

        /// <summary>Where the game's interact reaches from this frame (ManualUpdate's read of aim.position).</summary>
        public static Vector3 Origin(Transform aim) => rayOn ? rayOrigin : aim.position;

        /// <summary>Which way it reaches (ManualUpdate's read of aim.forward).</summary>
        public static Vector3 Forward(Transform aim) => rayOn ? rayDir : aim.forward;

        // ---- Each frame

        private static void Before(InteractionManager __instance, out bool __state)
        {
            __state = __instance._interactionQueued; // a press of interact is taken this frame
            Kept(true);
            Kept(false);
            rayOn = patched && Pick(out rayOrigin, out rayDir, out raySource);
            if (!rayOn) raySource = "game";
        }

        private static void After(InteractionManager __instance, bool __state)
        {
            if (!rayOn) return;
            Interactable target = __instance._lastSelected;
            try { FaceEyes(target); }
            catch (Exception e) { if (faceFailures++ < 3) Plugin.Log.LogWarning("[reach] prompt not turned to the eyes: " + e.Message); }
            if (__state)
            {
                // Gone from the game's list: taken (a pickup) or used (a single-use door, chest, lever). Still there:
                // the backpack was full, or something that can be used again (someone to talk to).
                string what = (object)target == null ? "nothing in reach"
                    : target == null ? "something, taken (already gone)"
                    : Describe(target) + (__instance._activeInteractables.Contains(target) ? ", still offered" : ", taken or used");
                if (Trace) Plugin.Log.LogInfo($"[reach] interact pressed from the {raySource}: {what}");
            }
            else if (Trace && (target != lastTarget || raySource != lastSource))
                Plugin.Log.LogInfo($"[reach] target from the {raySource}: {(target == null ? "nothing" : Describe(target))}");
            lastTarget = target;
            lastSource = raySource;
        }

        /// <summary>The ray the game's interact uses: the chosen hand while raised (lowered: the head), the other hand
        /// if the chosen one is lost and the other raised, else the head; false when not in VR (the game's own aim).</summary>
        private static bool Pick(out Vector3 o, out Vector3 d, out string source)
        {
            o = d = Vector3.zero;
            source = "game";
            if (!VR.XRBoot.Active || !VR.HeadRig.HasPose) return false;
            bool lh = VRConfig.LeftHanded; // the weapon hand is the left one
            switch (VRConfig.InteractWith.Value)
            {
                case InteractFrom.Head:
                    break;
                case InteractFrom.WeaponHand:
                    source = Choose(lh, WeaponSources, out o, out d);
                    if (source != null) return true;
                    break;
                default:
                    source = Choose(!lh, FreeSources, out o, out d);
                    if (source != null) return true;
                    break;
            }
            o = VR.HeadRig.HeadWorldPosition;
            d = VR.HeadRig.HeadWorldRotation * Vector3.forward;
            source = VRConfig.InteractWith.Value == InteractFrom.Head ? "head" : "head (no raised hand tracked)";
            return true;
        }

        // The source names, built once (the lowered one is the resting state, every frame): the hand, the head while
        // it is lowered, the other hand while it is lost.
        private static readonly string[] FreeSources = { "free hand", "head (free hand lowered)", "weapon hand (free hand not tracked)" };
        private static readonly string[] WeaponSources = { "weapon hand", "head (weapon hand lowered)", "free hand (weapon hand not tracked)" };

        // The chosen hand when tracked and raised; lowered, the head; lost, the other hand when it is raised. Null:
        // neither, the caller's head.
        private static string Choose(bool left, string[] names, out Vector3 o, out Vector3 d)
        {
            if (Hand(left, out o, out d, out bool up))
            {
                if (up) return names[0];
                o = VR.HeadRig.HeadWorldPosition;
                d = VR.HeadRig.HeadWorldRotation * Vector3.forward;
                return names[1];
            }
            if (Hand(!left, out o, out d, out up) && up) return names[2];
            return null;
        }

        // A controller on a kept pose (lost, or a glitch ignored) since when: lost once that lasts LostAfter.
        private static void Kept(bool left)
        {
            int i = left ? 0 : 1;
            bool kept = (left ? SteamVRInput.LeftHand : SteamVRInput.RightHand).Valid && (left ? SteamVRInput.LeftHeld : SteamVRInput.RightHeld);
            if (!kept) heldSince[i] = -1f;
            else if (heldSince[i] < 0f) heldSince[i] = Time.unscaledTime;
        }

        private static bool Lost(bool left)
        {
            var pose = left ? SteamVRInput.LeftHand : SteamVRInput.RightHand;
            if (!pose.Valid) return !HandRig.FakeHands; // never tracked: the null headset's fake hands stand in
            float since = heldSince[left ? 0 : 1];
            return since >= 0f && Time.unscaledTime - since > LostAfter;
        }

        // The palm, and where the hand points: the controller's aim, lowered by "Gun angle" as for a gun (a hand that
        // points like it aims). up: raised enough to point (see the top).
        private static bool Hand(bool left, out Vector3 o, out Vector3 d, out bool up)
        {
            up = false;
            if (!Measure(left, out o, out d, out float drop, out float down)) return false;
            int i = left ? 0 : 1;
            raised[i] = raised[i] ? drop <= LowerDrop && down <= LowerPitch : drop <= RaiseDrop && down <= RaisePitch;
            up = raised[i];
            return true;
        }

        // The hand's ray and how low it is: the palm this far under the eyes (the player's own metres: WorldScale
        // divides tracked distances on their way into the world), pointing this many degrees below level.
        private static bool Measure(bool left, out Vector3 o, out Vector3 d, out float drop, out float down)
        {
            o = d = Vector3.zero;
            drop = down = 0f;
            if (Lost(left) || !HandRig.ControllerPose(left, out Vector3 pos, out Quaternion rot)) return false;
            d = rot * Quaternion.Euler(VRConfig.GripPitch.Value, 0f, 0f) * Vector3.forward;
            o = HandRig.Palm(left, out Vector3 palm) ? palm : pos;
            drop = (VR.HeadRig.HeadWorldPosition.y - o.y) * Mathf.Max(0.1f, VRConfig.WorldScale.Value);
            down = Mathf.Asin(Mathf.Clamp(-d.y, -1f, 1f)) * Mathf.Rad2Deg;
            return true;
        }

        // The game turned the chosen prompt toward Origin (the hand): toward the eyes, as on a flat screen.
        private static void FaceEyes(Interactable target)
        {
            if (target == null) return;
            Vector3 eye = VR.HeadRig.HeadWorldPosition;
            if (target is Pickup p)
            {
                if (p.itemSprite == null) return;
                Vector3 f = p.itemSprite.transform.position - eye;
                if (f.sqrMagnitude < 1e-6f) return;
                if (p.itemText != null) p.itemText.transform.forward = f;
                if (p.PickupGridIcon != null) p.PickupGridIcon.transform.forward = f;
            }
            else if (InteractionManager._indicator != null)
            {
                Transform t = InteractionManager._indicator.transform;
                Vector3 f = t.position - eye;
                if (f.sqrMagnitude > 1e-6f) t.forward = f.normalized;
            }
        }

        private static Vector3 AimPoint(Interactable i) => (i.aimPoint != null ? i.aimPoint : i.transform).position;

        private static string Name(Interactable i)
        {
            // The ItemIds name in test runs (the steps use it); else the asset's own name, without the reflection
            // IdName does the first time.
            if (i is Pickup p && p.ItemSO != null) return "pickup " + (Dev.TestMode.Active ? Dev.WeaponGallery.IdName(p.ItemSO) : p.ItemSO.name);
            return i.GetType().Name + " " + i.name;
        }

        // What it is, how far from the ray's origin and how far off the pointing (degrees).
        private static string Describe(Interactable i)
        {
            try
            {
                Vector3 to = AimPoint(i) - rayOrigin;
                return string.Format(Inv, "{0} {1:0.00} m, {2:0} deg off", Name(i), to.magnitude, Vector3.Angle(rayDir, to));
            }
            catch (Exception) { return "something already gone"; }
        }

        // ---- Dev command

        private static string Command(string[] a)
        {
            string sub = a.Length > 0 ? a[0] : "";
            switch (sub)
            {
                case "": return Status();
                case "trace":
                    Trace = a.Length < 2 || a[1] != "off";
                    return "target changes " + (Trace ? "logged" : "not logged");
                case "drop": return Drop(a);
                case "point": return Point(a);
                default: throw new Exception("reach | reach trace on|off | reach drop <ItemId> <right> <forward> | reach point [other | right up forward]");
            }
        }

        private static float Num(string s) => float.Parse(s, Inv);

        // Where the hand reaches from and to now, what the game offers, and the nearest interactables as the hand and
        // as the game's own aim (the flat camera rig) see them.
        private static string Status()
        {
            var im = StaticInstance<InteractionManager>.Instance;
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            if (im == null || p == null || p.aim == null) throw new Exception("no level (no InteractionManager or player)");
            string mode = $"InteractWith {VRConfig.InteractWith.Value}, {(patched ? "patched" : "NOT patched")}";
            if (!Pick(out Vector3 o, out Vector3 d, out string source)) { o = p.aim.position; d = p.aim.forward; source = "game"; }
            mode += $", left hand {HandState(true)}, right hand {HandState(false)}";
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            float r2 = im.interactionRadius * im.interactionRadius;
            var lines = new List<KeyValuePair<float, string>>();
            foreach (var i in im._activeInteractables)
            {
                if (i == null || !i.gameObject.activeInHierarchy) continue;
                Vector3 at = AimPoint(i);
                if ((at - o).sqrMagnitude > r2 * 2.25f && (at - p.aim.position).sqrMagnitude > r2 * 2.25f) continue;
                float far = (at - head).magnitude;
                lines.Add(new KeyValuePair<float, string>(far, string.Format(Inv, "{0} {1:0.00} m: hand {2}, game's aim {3}", Name(i), far,
                                        Offered(im, i, o, d), Offered(im, i, p.aim.position, p.aim.forward))));
            }
            var nearest = lines.OrderBy(l => l.Key).Take(8).Select(l => l.Value).ToList();
            Interactable t = im._lastSelected;
            return string.Format(Inv,
                "{0}; reaching from the {1} at {2:F2}, pointing {3:F2} ({4:0} deg below level); game's aim {5} at {6:F2} pointing {7:F2}, " +
                "head {8:F2}; radius {9:0.0} m, cone {10:0} deg, close {11:0.00} m; target: {12}; near: {13}",
                mode, source, o, d, -Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg, Dev.DevCommands.PathOf(p.aim), p.aim.position, p.aim.forward,
                head, im.interactionRadius, Mathf.Acos(Mathf.Clamp(im.minimumInteractDot, -1f, 1f)) * Mathf.Rad2Deg,
                Mathf.Sqrt(Mathf.Max(0f, im.closeInteractionThresholdSquared)), t == null ? "nothing" : Name(t),
                nearest.Count == 0 ? "none" : string.Join("; ", nearest));
        }

        // Measured now, against the raise limits (no hysteresis: the kept flag of a hand not in use says nothing).
        private static string HandState(bool left)
        {
            if (!Measure(left, out _, out _, out float drop, out float down)) return "lost";
            return string.Format(Inv, "{0} ({1:0.00} m under the eyes, {2:0} deg down)",
                                 drop <= RaiseDrop && down <= RaisePitch ? "raised" : "lowered", drop, down);
        }

        // The game's own test (ManualUpdate) from that origin and direction: in its cone, close, or out.
        private static string Offered(InteractionManager im, Interactable i, Vector3 o, Vector3 d)
        {
            Vector3 v = AimPoint(i) - o;
            if (v.sqrMagnitude > im.interactionRadius * im.interactionRadius) return "out of reach";
            float dot = Vector3.Dot(v.normalized, d);
            if (dot > im.minimumInteractDot) return string.Format(Inv, "in the cone ({0:0} deg)", Mathf.Acos(Mathf.Clamp(dot, -1f, 1f)) * Mathf.Rad2Deg);
            if (v.x * v.x + v.z * v.z < im.closeInteractionThresholdSquared) return "close by";
            return string.Format(Inv, "outside ({0:0} deg)", Mathf.Acos(Mathf.Clamp(dot, -1f, 1f)) * Mathf.Rad2Deg);
        }

        /// <summary>reach drop &lt;ItemId&gt; &lt;right&gt; &lt;forward&gt;: one of the game's pickups on the floor there (metres from the
        /// player, the head's heading), through the game's own loot drop (SpawnPickup).</summary>
        private static string Drop(string[] a)
        {
            if (a.Length < 4) throw new Exception("reach drop <ItemId> <right> <forward>");
            var f = typeof(ItemIds).GetField(a[1]);
            if (f == null) throw new Exception("unknown item id " + a[1]);
            var def = AssetAccess.GetAsset((ItemId)f.GetValue(null));
            var gm = StaticInstance<GameManager>.Instance;
            var im = StaticInstance<InteractionManager>.Instance;
            if (gm == null || gm.PlayerScript == null || im == null) throw new Exception("no level");
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 feet = gm.PlayerScript.transform.position;
            Vector3 at = feet + yaw * new Vector3(Num(a[2]), 0f, Num(a[3]));
            if (Physics.Raycast(at + Vector3.up * 1.5f, Vector3.down, out RaycastHit floor, 3f, gm.geometryMask, QueryTriggerInteraction.Ignore))
                at = floor.point;
            dropped = im.SpawnPickup(at + Vector3.up * 0.3f, false, def, null);
            if (dropped == null) throw new Exception(a[1] + " refused by the game (not allowed in game)");
            float fromHead = (at - VR.HeadRig.HeadWorldPosition).magnitude;
            return string.Format(Inv, "{0} dropped at {1:F2}, {2:0.00} m from the head ({3}, the game's reach is {4:0.00} m)", a[1], at, fromHead,
                                 fromHead < im.interactionRadius ? "within reach" : "BEYOND REACH: drop it closer", im.interactionRadius);
        }

        private static readonly Vector3 FakeHand = new Vector3(-0.2f, -0.3f, 0.35f); // handfake's own left pose, head's yaw frame

        /// <summary>reach point [other | right up forward]: the fake free hand (left, right-handed) points at the last
        /// dropped pickup, the nearest door, chest or NPC (other), or that point (metres from the head, its heading).</summary>
        private static string Point(string[] a)
        {
            if (VRConfig.LeftHanded) throw new Exception("right-handed only (the fake left hand is the one that can be posed)");
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Vector3 target;
            string what = "the last dropped pickup";
            if (a.Length >= 4) { target = head + yaw * new Vector3(Num(a[1]), Num(a[2]), Num(a[3])); what = "that point"; }
            else if (a.Length >= 2 && a[1] == "other")
            {
                // The nearest interactable that is not a pickup (a door, a chest, someone), for the indicator's prompt,
                // measured from the fake hand as the game does, and no more than 60 degrees down from it (steeper, the
                // hand would count as lowered and the head would take over).
                var im = StaticInstance<InteractionManager>.Instance;
                if (im == null) throw new Exception("no level");
                Vector3 from = head + yaw * FakeHand;
                Interactable best = null, steep = null;
                float bestD = float.MaxValue, steepD = float.MaxValue;
                foreach (var i in im._activeInteractables)
                {
                    if (i == null || i is Pickup || !i.gameObject.activeInHierarchy) continue;
                    Vector3 v = AimPoint(i) - from;
                    float dd = v.magnitude;
                    if (dd < 1e-3f) continue;
                    if (Mathf.Asin(Mathf.Clamp(-v.y / dd, -1f, 1f)) * Mathf.Rad2Deg > 60f) { if (dd < steepD) { steepD = dd; steep = i; } continue; }
                    if (dd < bestD) { bestD = dd; best = i; }
                }
                if (best == null)
                    throw new Exception(steep != null ? string.Format(Inv, "only {0} at {1:0.00} m, over 60 deg below the hand", Name(steep), steepD)
                                                      : "no door, chest or NPC in the level's active list");
                if (bestD > im.interactionRadius)
                    throw new Exception(string.Format(Inv, "nearest other is {0} at {1:0.00} m from the hand, beyond the game's reach ({2:0.00} m)", Name(best), bestD, im.interactionRadius));
                target = AimPoint(best);
                what = Name(best);
            }
            else if (dropped != null && dropped.gameObject.activeInHierarchy) target = AimPoint(dropped);
            else throw new Exception("nothing dropped (reach drop first), or give a point");
            // The fake controller in front of the chest, on the left (as handfake's own pose); turned so that its aim
            // (controller forward lowered by Gun angle) goes at the target.
            Vector3 hand = FakeHand;
            Vector3 local = Quaternion.Inverse(yaw) * (target - (head + yaw * hand));
            if (local.sqrMagnitude < 1e-4f) throw new Exception("the target is at the hand");
            Vector3 e = (Quaternion.LookRotation(local.normalized, Vector3.up) * Quaternion.Euler(-VRConfig.GripPitch.Value, 0f, 0f)).eulerAngles;
            var c = CultureInfo.CurrentCulture; // handfake reads its numbers in the system's culture
            string F(float v) => v.ToString("0.####", c);
            Dev.DevCommands.Run("handfake", "left", F(hand.x), F(hand.y), F(hand.z), F(e.x), F(e.y), F(e.z));
            return string.Format(Inv, "fake free hand points at {0} {1:F2}, {2:0.00} m from it; free hand {3}", what, target, local.magnitude, HandState(true));
        }
    }
}
