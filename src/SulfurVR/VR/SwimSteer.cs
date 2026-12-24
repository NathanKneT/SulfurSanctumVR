using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Movement;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.World;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SulfurVR.VR
{
    // Swimming follows the move stick's own heading (issue #6: under water the stick went another way than on foot, and
    // many spots could not be got out of).
    //
    // The flat game (SwimMovement, read in build 27601606) pushes the body from the stick along the camera itself:
    // forward (with its pitch: looking down dives) and right. The push out of the water (ExitWaterPush, jump held with
    // the camera 0.25 m above the surface) mixes two frames: Player.DirectionLooking for the stick's up (the camera
    // controller) and the camera's right for its side. Flat, those two always look the same way.
    //
    // In VR the camera controller holds only the body's yaw, and the camera still has the head's pose in FixedUpdate (the
    // game puts it back on the body later, in Update; see HeadRig). The stick reaches the game already turned from the
    // head, or the hand, into the body's frame (Input.VirtualGamepad.Redirect), which is right for the walker. In the
    // water it was then turned a second time by the camera: with the head 90 degrees off the body, forward swam backward
    // to the body, and the push out of the water did too.
    //
    // Now both methods read the stick turned back into its own heading, and push along that heading: the head, or the
    // hand holding the stick with MoveDirection Controller. Up and down stay the head's pitch in both cases (as flat; a
    // controller at rest does not point level). Right is level: a tilted head does not sink the side stroke. Speeds, the
    // surface, the jump and the game's 0.25 m rule are its own. Ladders keep their own reading (LadderClimb): the game's
    // swim does nothing on a ladder, and what Redirect feeds and keeps does not change.
    //
    // "swim vr off" gives the old reading back (A/B). Test runs: "swim test" and "swim exit", in a pool made on the spot.
    internal sealed class SwimSteer : MonoBehaviour
    {
        /// <summary>Dev command "swim vr off": the game's reads as they were, for a before/after.</summary>
        internal static bool On = true;
        private static int patched;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly MethodInfo DirectionLooking = AccessTools.Method(typeof(Player), nameof(Player.DirectionLooking), new[] { typeof(bool) });
        private static readonly MethodInfo CameraForward = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.forward));
        private static readonly MethodInfo CameraRight = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.right));

        public static void Patch(Harmony h)
        {
            PatchOne(h, "FixedUpdate", nameof(TranspileSwim));
            PatchOne(h, "ExitWaterPush", nameof(TranspileExit));
            if (patched == 2) Plugin.Log.LogInfo("[swim] swimming follows the move stick's heading (the head, or the hand holding it).");
        }

        private static void PatchOne(Harmony h, string method, string transpiler)
        {
            MethodInfo target = AccessTools.Method(typeof(SwimMovement), method);
            if (target == null) { Plugin.Log.LogWarning($"[swim] SwimMovement.{method} not found: left as it is."); return; }
            try { h.Patch(target, transpiler: new HarmonyMethod(typeof(SwimSteer), transpiler)); }
            catch (Exception e) { Plugin.Log.LogWarning($"[swim] SwimMovement.{method} not patched: {e.Message}"); }
        }

        // ---- Transpilers: the reads go through ours, which take the same arguments as the game's calls

        private static bool ReadsStick(CodeInstruction i) =>
            (i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt) && i.operand is MethodInfo m && m.Name == "ReadValue"
            && m.DeclaringType == typeof(InputAction) && m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(Vector2);

        private static IEnumerable<CodeInstruction> TranspileSwim(IEnumerable<CodeInstruction> code) =>
            Swap("FixedUpdate", code, looks: 0, forwards: 1, rights: 1);

        private static IEnumerable<CodeInstruction> TranspileExit(IEnumerable<CodeInstruction> code) =>
            Swap("ExitWaterPush", code, looks: 1, forwards: 0, rights: 1);

        private static IEnumerable<CodeInstruction> Swap(string method, IEnumerable<CodeInstruction> instructions, int looks, int forwards, int rights)
        {
            var code = instructions.ToList();
            var stick = code.Where(ReadsStick).ToList();
            var look = code.Where(i => i.Calls(DirectionLooking)).ToList();
            var forward = code.Where(i => i.Calls(CameraForward)).ToList();
            var right = code.Where(i => i.Calls(CameraRight)).ToList();
            // Every swap or none (half of them would mix two frames again).
            if (stick.Count != 1 || look.Count != looks || forward.Count != forwards || right.Count != rights)
            {
                Plugin.Log.LogWarning($"[swim] SwimMovement.{method} reads the stick {stick.Count}, the facing {look.Count}, the camera's forward {forward.Count} " +
                                      $"and right {right.Count} time(s) where 1, {looks}, {forwards} and {rights} were expected: left as it is.");
                return code;
            }
            void To(List<CodeInstruction> calls, string ours)
            {
                foreach (var c in calls) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(SwimSteer), ours); }
            }
            To(stick, nameof(Stick));
            To(look, nameof(Look));
            To(forward, nameof(Forward));
            To(right, nameof(Right));
            patched++;
            return code;
        }

        private static bool Active => On && XRBoot.Active && Input.VirtualGamepad.MoveFrameOk;
        private static Quaternion Heading => Quaternion.Euler(0f, Input.VirtualGamepad.MoveYaw, 0f);

        /// <summary>OnFoot.Movement, turned back from the walker's frame into the stick's own heading.</summary>
        public static Vector2 Stick(InputAction action)
        {
            Vector2 v = action.ReadValue<Vector2>();
            if (!Active || Input.VirtualGamepad.MoveTurned == 0f) return v;
            Vector3 s = Quaternion.Euler(0f, -Input.VirtualGamepad.MoveTurned, 0f) * new Vector3(v.x, 0f, v.y);
            return new Vector2(s.x, s.z);
        }

        /// <summary>The push out of the water's facing (Player.DirectionLooking, flat): the stick's heading.</summary>
        public static Vector3 Look(Player p, bool flat) => Active && flat ? Heading * Vector3.forward : p.DirectionLooking(flat);

        /// <summary>The camera's forward: the stick's heading, with the head's pitch.</summary>
        public static Vector3 Forward(Transform camera)
        {
            Vector3 f = camera.forward;
            if (!Active) return f;
            Vector3 flat = Heading * Vector3.forward * Mathf.Sqrt(Mathf.Max(0f, 1f - f.y * f.y));
            return new Vector3(flat.x, f.y, flat.z);
        }

        /// <summary>The camera's right: the stick's heading, level.</summary>
        public static Vector3 Right(Transform camera) => Active ? Heading * Vector3.right : camera.right;

        // ---- Dev commands (tests/runs without a headset)

        private static SwimSteer instance;
        private int tests;
        private bool running;

        private void Awake()
        {
            instance = this;
            Dev.DevCommands.Register("swim", Command);
        }

        private static float Num(string[] a, int i, float or) => a.Length > i ? float.Parse(a[i], Inv) : or;

        private static string Command(string[] a)
        {
            switch (a.Length > 0 ? a[0] : "")
            {
                case "": return Info();
                case "vr":
                    if (a.Length > 1) On = a[1] != "off";
                    return On ? "swimming follows the stick's heading" : "swimming as before the fix";
                case "test":
                case "exit":
                {
                    if (instance.running) throw new Exception("a swim test is running");
                    bool exit = a[0] == "exit", hand = a.Length > 1 && a[1] == "hand";
                    if (!hand && (a.Length < 2 || a[1] != "head")) break;
                    var r = new Run { N = ++instance.tests, Exit = exit, Hand = hand, HeadOff = Num(a, 2, 0f), HandOff = hand ? Num(a, 3, 0f) : 0f };
                    float extra = Num(a, hand ? 4 : 3, 0f); // the head's pitch, or its height for "exit"
                    if (exit) r.Height = extra; else r.Pitch = extra;
                    instance.StartCoroutine(instance.Test(r));
                    return $"test {r.N}: {r.Setup}";
                }
            }
            throw new Exception("swim [vr on|off | test head <degrees off the body> [pitch] | test hand <head degrees> <hand degrees> [pitch] | " +
                                "exit head <degrees> [head height] | exit hand <head degrees> <hand degrees> [head height]]");
        }

        private static string Info()
        {
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            string s = $"{patched} of 2 methods patched, {(On ? "following the stick's heading" : "as before the fix")}";
            if (p == null) return s + ", no player";
            int waters = FindObjectsByType<Water>(FindObjectsSortMode.None).Length;
            return $"{s}; swimming {p.swimScript.enabled}, on a ladder {p.isUsingLadder}; {waters} water(s) in this level; " +
                   $"stick's heading {Input.VirtualGamepad.MoveYaw:0}, turned {Input.VirtualGamepad.MoveTurned:0} deg for the walker";
        }

        private sealed class Run
        {
            public int N;
            public bool Exit, Hand;
            public float HeadOff, HandOff, Pitch, Height;
            // What the player had before.
            public float OldYaw, OldPitch;
            public Vector3 OldPos, Start;
            public MoveDirection OldDirection;
            public Player P;
            public GameObject Pool;
            public Water W;
            public float Off => Hand ? HandOff : HeadOff; // the heading asked for, from the body's yaw
            public string Setup => $"{(Exit ? "out of the water" : "under water")}, head {HeadOff:0} deg off the body" +
                                   (Hand ? $", hand {HandOff:0} deg off it (MoveDirection Controller)" : " (MoveDirection Head)") +
                                   (Exit ? $", eyes {Height:+0.00;-0.00;0.00} m from their usual height" : $", pitch {Pitch:0}");
        }

        private const float Depth = 3f;

        // A pool around the player (a box of the game's own Water, not drawn), the body in the middle of it, the head and
        // the stick's hand turned, the stick pushed forward ("exit": with jump held). Then everything is put back, and one
        // "test N result" line is always written (the runner waits for it).
        private IEnumerator Test(Run r)
        {
            running = true;
            string result = null;
            try { Begin(r); }
            catch (Exception e) { result = $"failed to start ({e.GetType().Name}: {e.Message})"; }
            if (result == null)
            {
                yield return new WaitForSeconds(0.6f); // the game stops the body 0.1 s after it gets in
                Rigidbody body = r.P != null ? r.P.GetComponent<Rigidbody>() : null;
                if (body == null) result = "failed: no body";
                else if (!r.P.swimScript.enabled) result = "failed: the player does not swim in the pool";
                else
                {
                    float want = r.P.cameraControls.eulerAngles.y + r.Off, t0 = Time.time, secs = r.Exit ? 4f : 1.5f;
                    Vector3 from = r.P.transform.position, moved = Vector3.zero, v = Vector3.zero;
                    bool left = false;
                    float top = from.y;
                    Input.VirtualGamepad.HoldMove(Vector2.up, r.Exit ? "jump" : null, secs);
                    while (r.P != null && Time.time - t0 < secs)
                    {
                        yield return new WaitForFixedUpdate();
                        if (r.P == null) break;
                        moved = r.P.transform.position - from;
                        v = body.linearVelocity;
                        top = Mathf.Max(top, r.P.transform.position.y);
                        if (r.Exit && !r.P.swimScript.enabled) { left = true; break; }
                        if (!r.Exit && moved.magnitude > 1f) break; // before a wall can turn it
                    }
                    Input.VirtualGamepad.HoldMove(Vector2.zero, null, 0f);
                    // Out of the water, the way it is thrown; in it, the way it went.
                    Vector3 way = r.Exit ? v : moved;
                    float level = new Vector2(way.x, way.z).magnitude, off = Mathf.DeltaAngle(want, Mathf.Atan2(way.x, way.z) * Mathf.Rad2Deg);
                    bool ok = level > 0.2f && Mathf.Abs(off) < 15f && (!r.Exit || left);
                    result = $"{(ok ? "OK" : "WRONG")}, {(level > 0.2f ? $"{off:+0;-0;0} deg from the stick's heading" : "no way forward")}; " +
                             (r.Exit ? $"{(left ? "left the water" : "STILL IN THE WATER")} after {Time.time - t0:0.00} s at {v.magnitude:0.0} m/s ({v.y:+0.0;-0.0} up), "
                                     : $"moved {level:0.00} m level and {way.y:+0.00;-0.00;0.00} m up in {Time.time - t0:0.00} s, ") +
                             $"feet {r.Start.y + Depth - top:0.00} m under the surface at the highest";
                }
            }
            try { End(r); }
            catch (Exception e) { result += $"; not put back ({e.GetType().Name}: {e.Message})"; }
            running = false;
            Plugin.Log.LogInfo($"[swim] test {r.N} result: {result}. {r.Setup}, {(On ? "following the stick's heading" : "as before the fix")}.");
        }

        private static void Begin(Run r)
        {
            r.OldYaw = HeadRig.TestYaw; r.OldPitch = HeadRig.TestPitch; r.OldPos = HeadRig.TestPos;
            r.OldDirection = VRConfig.MoveDirection.Value;
            var gm = StaticInstance<GameManager>.Instance;
            if (gm?.PlayerScript == null || gm.PlayerUnit == null) throw new Exception("not in a level");
            Dev.TestBench.BackToGame();
            r.Start = gm.PlayerScript.transform.position;
            float ceiling = Physics.Raycast(r.Start + Vector3.up * 0.2f, Vector3.up, out RaycastHit hit, 30f, gm.geometryMask) ? hit.distance + 0.2f : 30f;

            r.Pool = new GameObject("SulfurVR test pool");
            r.Pool.SetActive(false);
            r.Pool.layer = LayerMask.NameToLayer("Water");
            r.Pool.transform.position = r.Start + Vector3.up * (Depth * 0.5f);
            var box = r.Pool.AddComponent<BoxCollider>();
            box.isTrigger = true;
            box.size = new Vector3(40f, Depth, 40f);
            r.W = r.Pool.AddComponent<Water>();
            r.P = gm.PlayerScript;

            HeadRig.TestYaw = r.HeadOff;
            HeadRig.TestPitch = r.Pitch;
            HeadRig.TestPos = new Vector3(0f, r.Height, 0f);
            VRConfig.MoveDirection.Value = r.Hand ? MoveDirection.Controller : MoveDirection.Head;
            Input.VirtualGamepad.TestHandOff = r.Hand ? r.HandOff : (float?)null;
            gm.PlayerUnit.TeleportTo(r.Start + Vector3.up * (r.Exit ? 0.3f : 0.8f));
            r.Pool.SetActive(true);
            Plugin.Log.LogInfo($"[swim] test {r.N} plan: {r.Setup}; pool {Depth:0.0} m deep at {r.Start:F1}, ceiling {ceiling:0.0} m above the floor, " +
                               $"water and player layers meet: {!Physics.GetIgnoreLayerCollision(r.Pool.layer, r.P.gameObject.layer)}.");
        }

        private static void End(Run r)
        {
            HeadRig.TestYaw = r.OldYaw; HeadRig.TestPitch = r.OldPitch; HeadRig.TestPos = r.OldPos;
            VRConfig.MoveDirection.Value = r.OldDirection;
            Input.VirtualGamepad.TestHandOff = null;
            Input.VirtualGamepad.HoldMove(Vector2.zero, null, 0f);
            if (r.Pool == null) return;
            // Out of the game's lists by hand: a destroyed trigger sends no exit.
            var gm = StaticInstance<GameManager>.Instance;
            if (r.P != null && r.W != null)
            {
                r.P.swimScript.BodyRemoveWater(r.W);
                r.P.swimScript.CameraRemoveWater(r.W);
                if (gm != null && gm.PlayerUnit != null) { gm.PlayerUnit.SetInWater(r.W, false); gm.PlayerUnit.TeleportTo(r.Start + Vector3.up * 0.05f); }
            }
            Destroy(r.Pool);
        }
    }
}
