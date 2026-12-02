using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.World;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SulfurVR.VR
{
    // Ladders read the player's facing from the stick's own heading (headset test of 2 December, 21:33, flags 1 and 2:
    // "sometimes I can't climb up").
    //
    // The flat game (Ladder.Update) climbs from two reads: the move stick (OnFoot.Movement) and the camera's flat facing
    // (Player.DirectionLooking, the camera controller). Facing the ladder's axis (within 45 degrees), the stick's up
    // climbs. Side on, the stick's up climbs and so does its side toward the ladder, but when those two disagree the
    // game keeps the up/down one. A flat player faces where the camera looks, so pushing at the ladder always reads up.
    //
    // In VR the camera controller holds only the body's yaw (snap turns; HeadRig), the head turns freely, and the
    // stick is turned from the head into that body frame (Input.VirtualGamepad.Redirect). A player turned for real
    // 90 to 135 degrees away from the body's yaw (turning in the room instead of snap turning) has the ladder side on to
    // the body, and the stick pushed at the ladder arrives mostly sideways and a little backward: the game reads down,
    // and at the ladder's foot down means "get off" (Mover.ManualSensorHitCheck, ExitLadder). The walker then pushes
    // into the ladder, and with the stick more than 0.1 backward the ladder never takes the player again. Flag 2: head
    // 129-131 degrees off the body, stick (0, 1) read as (0.78, -0.63); flag 1: head 84-94 degrees off, the backward
    // part flickering around 0 (up on some frames, off the ladder on others). Past 135 degrees the game read the
    // ladder as behind the player and climbed at its slower down speed.
    //
    // Now the ladder's two reads are swapped (transpiler): the facing is the stick's own heading (the head, or the hand
    // holding the stick with MoveDirection Controller), and the stick is turned back into that heading. The walker and
    // the ladder see the same world direction, read as a flat player would with the camera there. The game's speeds,
    // rules and jump-off are its own. "ladder vr off" gives the flat reading back (A/B).
    //
    // Each use of a ladder logs "[ladder] reached" and "[ladder] left" (what the stick read, and what the body's facing
    // would have read: the trace for the next headset session). Test runs: "ladder test <degrees> [seconds]" walks the
    // fake player into the nearest ladder with the head turned that far from the body's yaw.
    internal sealed class LadderClimb : MonoBehaviour
    {
        /// <summary>Dev command "ladder vr off": the flat game's reads (the body's facing) for a before/after.</summary>
        internal static bool On = true;
        private static bool patched;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly MethodInfo DirectionLooking = AccessTools.Method(typeof(Player), nameof(Player.DirectionLooking), new[] { typeof(bool) });

        public static void Patch(Harmony h)
        {
            MethodInfo target = AccessTools.Method(typeof(Ladder), "Update");
            if (target == null) { Plugin.Log.LogWarning("[ladder] Ladder.Update not found: ladders keep the body's facing."); return; }
            try { h.Patch(target, transpiler: new HarmonyMethod(typeof(LadderClimb), nameof(Transpile))); }
            catch (Exception e) { Plugin.Log.LogWarning("[ladder] not patched, ladders keep the body's facing: " + e.Message); }
        }

        // ---- Transpiler: the stick read and the two facing reads go through ours, with the ladder

        private static bool ReadsStick(CodeInstruction i) =>
            (i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt) && i.operand is MethodInfo m && m.Name == "ReadValue"
            && m.DeclaringType == typeof(InputAction) && m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(Vector2);

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var sticks = code.Where(ReadsStick).ToList();
            var looks = code.Where(i => DirectionLooking != null && i.Calls(DirectionLooking)).ToList();
            MethodInfo stick = AccessTools.Method(typeof(LadderClimb), nameof(Stick)), look = AccessTools.Method(typeof(LadderClimb), nameof(Look));
            // Every swap or none (a half-swapped ladder would mix the two frames).
            if (sticks.Count != 1 || looks.Count != 2 || stick == null || look == null)
            {
                Plugin.Log.LogWarning($"[ladder] Ladder.Update reads the stick {sticks.Count} time(s) and the facing {looks.Count} time(s) " +
                                      "where 1 and 2 were expected: left as in the flat game (the body's facing).");
                return code;
            }
            for (int i = code.Count - 1; i >= 0; i--)
            {
                bool isStick = ReadsStick(code[i]);
                if (!isStick && !code[i].Calls(DirectionLooking)) continue;
                // The ladder goes on the stack after the call's own arguments (ours take it last): the game's call
                // instruction (its labels stay on it) loads the ladder, and our call follows.
                code[i].opcode = OpCodes.Ldarg_0;
                code[i].operand = null;
                code.Insert(i + 1, new CodeInstruction(OpCodes.Call, isStick ? stick : look));
            }
            patched = true;
            Plugin.Log.LogInfo("[ladder] ladders read the facing from the move stick's heading (the head, or the hand holding it), and the stick in it.");
            return code;
        }

        /// <summary>The ladder's facing heading and how far the pad's stick was turned from it, or false: the flat
        /// game's reads (VR reading off, no head pose, a stick fed in a menu).</summary>
        private static bool Reading(out float yaw, out float turned)
        {
            yaw = turned = 0f;
            if (!On || !XRBoot.Active || !Input.VirtualGamepad.MoveFrameOk) return false;
            yaw = Input.VirtualGamepad.MoveYaw;
            turned = Input.VirtualGamepad.MoveTurned;
            return true;
        }

        /// <summary>The ladder's stick read (OnFoot.Movement): turned back from the game's movement reference into the
        /// stick's own heading.</summary>
        public static Vector2 Stick(InputAction action, Ladder ladder)
        {
            Vector2 v = action.ReadValue<Vector2>();
            Vector2 read = v;
            if (Reading(out _, out float turned) && turned != 0f)
            {
                Vector3 s = Quaternion.Euler(0f, -turned, 0f) * new Vector3(v.x, 0f, v.y);
                read = new Vector2(s.x, s.z);
            }
            try { Track(ladder, v, read); }
            catch (Exception e) { if (trackFailures++ < 3) Plugin.Log.LogWarning("[ladder] trace failed: " + e.Message); }
            return read;
        }

        /// <summary>The ladder's facing read (Player.DirectionLooking, flat): the stick's own heading.</summary>
        public static Vector3 Look(Player p, bool flat, Ladder ladder)
        {
            if (!flat || !Reading(out float yaw, out _)) return p.DirectionLooking(flat);
            return Quaternion.Euler(0f, yaw, 0f) * Vector3.forward;
        }

        // ---- The game's vertical rule (Ladder.Update), for the trace: + climbs, - goes down (or gets off at the foot)

        private static float Vertical(Ladder l, Vector3 look, Vector2 v)
        {
            look.y = 0f;
            look.Normalize();
            Vector3 fwd = l.transform.forward;
            fwd.y = 0f;
            fwd.Normalize();
            float along = Vector3.Dot(look, fwd), side = Vector3.Dot(look, l.transform.right);
            float ay = Mathf.Abs(v.y), ax = Mathf.Abs(v.x), up = l.climbSpeedUp, down = l.climbSpeedDown;
            float y = 0f, x = 0f;
            if (Mathf.Abs(along) > 0.7f)
            {
                float s = along < 0f ? -1f : 1f;
                y = v.y > 0f ? ay * up * s : v.y < 0f ? -ay * down * s : 0f;
            }
            if (Mathf.Abs(side) > 0.7f)
            {
                if (v.y > 0f) y = ay * up;
                else if (v.y < 0f) y = -ay * down;
                x = Mathf.Sign(side) > 0f ? (v.x < 0f ? ax * up : v.x > 0f ? -ax * down : 0f)
                                          : (v.x > 0f ? ax * up : v.x < 0f ? -ax * down : 0f);
            }
            if (y != 0f && x != 0f) return Mathf.Sign(y) == Mathf.Sign(x) ? (y + x) * 1.5f : y;
            return y + x;
        }

        private static int Kind(float vertical) => vertical > 0.01f ? 1 : vertical < -0.01f ? -1 : 0;

        // ---- Trace: one ladder use, from the first frame inside its reach to 0.3 s after the last

        private sealed class Use
        {
            public Ladder Ladder;
            public float Start, Last, Y0, YMin, YMax, OnSince = -1f;
            public int Pushed, LetGo, Differ;
            public readonly int[] Read = new int[3], Flat = new int[3]; // down, none, up
            public bool WasOn;
        }

        private static Use use;
        private static int trackFailures;

        private static void Track(Ladder l, Vector2 pad, Vector2 read)
        {
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            if (p == null) return;
            float now = Time.unscaledTime, y = p.transform.position.y;
            if (use != null && use.Ladder != l && now - use.Last <= 0.3f) return; // in two ladders' reach: the first one
            if (use != null && (use.Ladder != l || now - use.Last > 0.3f)) End();
            if (use == null)
            {
                use = new Use { Ladder = l, Start = now, Y0 = y, YMin = y, YMax = y };
                Plugin.Log.LogInfo($"[ladder] reached {Describe(l)} at y {y:0.00}: {Facings(p, l)}; reading from the {(Reading(out _, out _) ? "stick's heading (VR)" : "body's facing (flat)")}.");
            }
            use.Last = now;
            use.YMin = Mathf.Min(use.YMin, y);
            use.YMax = Mathf.Max(use.YMax, y);
            bool on = p.isUsingLadder;
            if (on && use.OnSince < 0f) use.OnSince = now - use.Start;
            if (use.WasOn && !on) use.LetGo++;
            use.WasOn = on;
            if (pad.sqrMagnitude < 0.04f) return;
            use.Pushed++;
            Vector3 looks = Reading(out float yaw, out _) ? Quaternion.Euler(0f, yaw, 0f) * Vector3.forward : p.DirectionLooking(true);
            int now1 = Kind(Vertical(l, looks, read)), flat = Kind(Vertical(l, p.DirectionLooking(true), pad));
            use.Read[now1 + 1]++;
            use.Flat[flat + 1]++;
            if (now1 != flat) use.Differ++;
        }

        private static void End()
        {
            var u = use;
            use = null;
            if (u == null) return;
            string name = u.Ladder != null ? u.Ladder.name : "(gone)";
            Plugin.Log.LogInfo($"[ladder] left {name} after {u.Last - u.Start:0.0} s: rose {u.YMax - u.Y0:0.00} m (lowest {u.YMin - u.Y0:+0.00;-0.00}), " +
                               $"on the ladder {(u.OnSince < 0f ? "never" : $"from {u.OnSince:0.00} s")}, let go within its reach {u.LetGo} time(s); " +
                               $"stick pushed {u.Pushed} frame(s), read up {u.Read[2]}, down {u.Read[0]}, none {u.Read[1]}; " +
                               $"the body's facing would have read up {u.Flat[2]}, down {u.Flat[0]}, none {u.Flat[1]} ({u.Differ} frame(s) differ).");
            last = u;
        }

        private static Use last; // the last use ended (tests)

        private static string Describe(Ladder l)
        {
            Collider c = Trigger(l);
            string size = c != null ? $"{c.bounds.size.x:0.0} x {c.bounds.size.y:0.0} x {c.bounds.size.z:0.0} m" : "no trigger";
            return $"{l.name} (faces {Heading(l.transform.forward):0} deg, up {l.climbSpeedUp:0.#} m/s, down {l.climbSpeedDown:0.#} m/s, reach {size})";
        }

        private static string Facings(Player p, Ladder l)
        {
            float ladder = Heading(l.transform.forward);
            string body = $"body facing {Mathf.DeltaAngle(ladder, Heading(p.cameraControls.forward)):0} deg off the ladder";
            if (!Input.VirtualGamepad.MoveFrameOk) return body + ", no stick heading";
            string by = VRConfig.MoveDirection.Value == MoveDirection.Controller ? "stick's hand" : "head";
            return body + $", the {by} {Mathf.DeltaAngle(ladder, Input.VirtualGamepad.MoveYaw):0} deg off it";
        }

        private static float Heading(Vector3 f) => Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;

        private static Collider Trigger(Ladder l)
        {
            foreach (var c in l.GetComponents<Collider>())
                if (c.isTrigger && c.enabled) return c;
            return null;
        }

        // ---- Component: ends the trace, runs the tests

        private static LadderClimb instance;

        private void Awake()
        {
            instance = this;
            Dev.DevCommands.Register("ladder", Command);
        }

        private void Update()
        {
            if (use != null && Time.unscaledTime - use.Last > 0.3f) End();
        }

        private static int tests;

        private static string Command(string[] a)
        {
            switch (a.Length > 0 ? a[0] : "")
            {
                case "": return Info();
                case "vr":
                    if (a.Length > 1) On = a[1] != "off";
                    return On ? "ladders read the stick's heading (VR)" : "ladders read the body's facing (flat game)";
                case "find": return Find();
                case "level":
                {
                    var gm = StaticInstance<GameManager>.Instance;
                    if (gm?.PlayerScript == null) return "Not in a level";
                    int n = a.Length > 1 ? int.Parse(a[1], Inv) : 1;
                    Dev.TestBench.BackToGame();
                    gm.GoToLevel(WorldEnvironmentIds.Act_01_Caves, n, LoadingMode.Normal);
                    return "going to Act_01_Caves level " + n;
                }
                case "test":
                {
                    float off = a.Length > 1 ? float.Parse(a[1], Inv) : 0f;
                    float secs = a.Length > 2 ? float.Parse(a[2], Inv) : 3f;
                    if (instance == null) throw new Exception("no ladder component");
                    int n = ++tests;
                    instance.StartCoroutine(instance.Test(n, off, secs));
                    return $"test {n}: head {off:0} deg off the body's yaw, stick forward {secs:0.#} s";
                }
                default: throw new Exception("ladder [vr on|off | find | level <n> | test <degrees off the body> [seconds]]");
            }
        }

        private static string Info()
        {
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            string head = $"patched {patched}, reading from the {(On ? "stick's heading (VR)" : "body's facing (flat)")}";
            if (p == null) return head + ", no player";
            Ladder l = Ladders(p.transform.position).FirstOrDefault();
            string near = l == null ? "no ladder in this level"
                : $"nearest {Describe(l)}, {Vector3.Distance(l.transform.position, p.transform.position):0.0} m away; {Facings(p, l)}";
            Transform reference = p.movement != null && p.movement.cameraTransform != null ? p.movement.cameraTransform : null;
            return $"{head}; on a ladder {p.isUsingLadder}; walker moves along {(reference != null ? reference.name : "its own transform")}; " +
                   $"stick turned {Input.VirtualGamepad.MoveTurned:0} deg into it; {near}";
        }

        private static IEnumerable<Ladder> Ladders(Vector3 from) =>
            FindObjectsByType<Ladder>(FindObjectsSortMode.None).Where(l => l != null && l.isActiveAndEnabled)
                .OrderBy(l => (l.transform.position - from).sqrMagnitude);

        private static string Find()
        {
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            if (p == null) return "Not in a level";
            var all = Ladders(p.transform.position).ToList();
            foreach (var l in all.Take(8))
                Plugin.Log.LogInfo($"[ladder] {Dev.DevCommands.PathOf(l.transform)}: {Describe(l)}, {Vector3.Distance(l.transform.position, p.transform.position):0.0} m away, " +
                                   $"{(Spot(l, p, out _, out string why) ? "room to stand at its foot" : why)}.");
            return $"{all.Count} ladder(s) in this level";
        }

        // Where to stand to climb it: on its back side (the game climbs a ladder from where its forward points at it),
        // clear of its reach by the body's radius plus 0.4 m, on ground near its foot (the body's capsule, 0.5 to 2 m
        // above the feet, then meets the reach), with room for the body.
        private static bool Spot(Ladder l, Player p, out Vector3 spot, out string why)
        {
            spot = Vector3.zero;
            why = null;
            Collider c = Trigger(l);
            if (c == null) { why = "no trigger"; return false; }
            var gm = StaticInstance<GameManager>.Instance;
            Bounds b = c.bounds;
            Vector3 f = l.transform.forward;
            f.y = 0f;
            if (f.sqrMagnitude < 1e-4f) { why = "no flat facing"; return false; }
            f.Normalize();
            float r = p.movement != null && p.movement.playerCollider != null ? p.movement.playerCollider.radius : 0.5f;
            float half = Mathf.Abs(f.x) * b.extents.x + Mathf.Abs(f.z) * b.extents.z;
            var centre = new Vector3(b.center.x, 0f, b.center.z);
            foreach (float extra in new[] { 0.4f, 0.7f, 1.0f })
            {
                Vector3 at = centre - f * (half + r + extra);
                if (!Physics.Raycast(new Vector3(at.x, b.min.y + 1.5f, at.z), Vector3.down, out RaycastHit hit, 4f, gm.geometryMask, QueryTriggerInteraction.Ignore)
                    || hit.point.y > b.min.y + 1.2f || hit.point.y < b.min.y - 1f)
                {
                    why = "no ground at its foot";
                    continue;
                }
                Vector3 feet = hit.point;
                if (Physics.CheckCapsule(feet + Vector3.up * (r + 0.1f), feet + Vector3.up * 1.8f, r * 0.9f, gm.geometryMask, QueryTriggerInteraction.Ignore))
                {
                    why = "no room at its foot";
                    continue;
                }
                spot = feet;
                return true;
            }
            return false;
        }

        // The fake player at the foot of the nearest ladder that has room, the body's yaw "off" degrees away from the
        // ladder and the fake head turned back by as much (facing the ladder), the stick pushed forward. Always ends
        // with a "test N result" line (the test runner waits for it).
        private sealed class Run
        {
            public int N;
            public float Off, Secs, OldYaw, Height, Y0, YMax, OnAt = -1f, T0, Since;
            public int LetGo;
            public bool WasOn;
            public Player P;
            public Ladder L;
        }

        private IEnumerator Test(int n, float off, float secs)
        {
            Run r = null;
            try { r = Begin(n, off, secs); }
            catch (Exception e) { Plugin.Log.LogWarning($"[ladder] test {n} result: failed to start ({e.GetType().Name}: {e.Message})."); }
            if (r == null) yield break;
            yield return new WaitForSeconds(0.6f);
            try
            {
                r.Y0 = r.YMax = r.P.transform.position.y;
                r.WasOn = r.P.isUsingLadder;
                Dev.DevCommands.Run("vrmove", "0", "1", secs.ToString(CultureInfo.CurrentCulture));
                r.T0 = Time.time;
                r.Since = Time.unscaledTime;
            }
            catch (Exception e)
            {
                HeadRig.TestYaw = r.OldYaw;
                Plugin.Log.LogWarning($"[ladder] test {n} result: failed to push the stick ({e.GetType().Name}: {e.Message}).");
                yield break;
            }
            while (Time.time - r.T0 < secs + 0.5f)
            {
                yield return null;
                if (r.P == null) break;
                r.YMax = Mathf.Max(r.YMax, r.P.transform.position.y);
                bool on = r.P.isUsingLadder;
                if (on && r.OnAt < 0f) r.OnAt = Time.time - r.T0;
                if (r.WasOn && !on) r.LetGo++;
                r.WasOn = on;
            }
            try { Finish(r); }
            catch (Exception e) { Plugin.Log.LogWarning($"[ladder] test {n} result: failed ({e.GetType().Name}: {e.Message})."); }
            finally { HeadRig.TestYaw = r.OldYaw; }
        }

        private static Run Begin(int n, float off, float secs)
        {
            var gm = StaticInstance<GameManager>.Instance;
            var p = gm != null ? gm.PlayerScript : null;
            if (p == null || gm.PlayerUnit == null) { Plugin.Log.LogInfo($"[ladder] test {n} result: not in a level."); return null; }
            Ladder l = null;
            Vector3 spot = Vector3.zero;
            foreach (var cand in Ladders(p.transform.position))
                if (Spot(cand, p, out spot, out _)) { l = cand; break; }
            if (l == null) { Plugin.Log.LogInfo($"[ladder] test {n} result: no ladder with room at its foot in this level."); return null; }

            Bounds reach = Trigger(l).bounds;
            float ladderYaw = Heading(l.transform.forward);
            var r = new Run { N = n, Off = off, Secs = secs, OldYaw = HeadRig.TestYaw, Height = reach.size.y, P = p, L = l };
            Dev.TestBench.BackToGame();
            gm.PlayerUnit.TeleportTo(spot + Vector3.up * 0.05f);
            p.playerCamController.SetRotationAngles(0f, ladderYaw - off);
            HeadRig.TestYaw = off;
            Vector3 flatSpot = new Vector3(spot.x, 0f, spot.z), flatLadder = new Vector3(l.transform.position.x, 0f, l.transform.position.z);
            Plugin.Log.LogInfo($"[ladder] test {n} plan: {Dev.DevCommands.PathOf(l.transform)}, {Describe(l)}; placed at {spot:F2} " +
                               $"({Vector3.Distance(flatSpot, flatLadder):0.00} m from it, its reach from y {reach.min.y:0.00}); " +
                               $"body yaw {Mathf.DeltaAngle(0f, ladderYaw - off):0} ({-off:0} deg off the ladder), the fake head turned {off:0} deg " +
                               $"from the body (facing the ladder); stick forward {secs:0.#} s from 0.6 s; reading from the " +
                               $"{(On ? "stick's heading (VR)" : "body's facing (flat)")}.");
            return r;
        }

        private static void Finish(Run r)
        {
            float rose = r.YMax - r.Y0, need = Mathf.Min(1f, r.Height * 0.5f);
            var u = use ?? last;
            string reads = u != null && u.Ladder == r.L && u.Last >= r.Since
                ? $"; stick read up {u.Read[2]}, down {u.Read[0]}, none {u.Read[1]} frame(s), the body's facing would have read " +
                  $"up {u.Flat[2]}, down {u.Flat[0]}, none {u.Flat[1]}"
                : "; the ladder never read the stick";
            Plugin.Log.LogInfo($"[ladder] test {r.N} result: {(rose >= need ? "CLIMBED" : "DID NOT CLIMB")}, rose {rose:0.00} m " +
                               $"(needed {need:0.00}; reach {r.Height:0.00} m), on the ladder {(r.OnAt < 0f ? "never" : $"from {r.OnAt:0.00} s")}, " +
                               $"let go {r.LetGo} time(s), still on it {(r.P != null && r.P.isUsingLadder)}, head {r.Off:0} deg off the body, " +
                               $"reading from the {(On ? "stick's heading (VR)" : "body's facing (flat)")}{reads}.");
        }
    }
}
