using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Aim assist in VR: the blessed barrel finds the damned.
    //
    // Flat, with a gamepad only (settings Input_AimAssistFriction, Pull and Magnetism; the presets give magnetism only on
    // the strongest one): AimAssist looks every 3 frames for the enemy nearest the middle of the screen (a 14 degree cone,
    // about 10 degrees to be kept, a clear line from the camera). Friction slows the look stick over it while aiming, pull
    // turns the camera onto it as aiming starts, magnetism bends the shot toward its middle (GetMagnetizedAimPoint). In
    // VR the camera is the head: the pull would turn the view (off), friction has no look stick, and the scan followed
    // the head, not the gun; with the default presets a VR player had no assist at all.
    //
    // The mod's own assist replaces the game's in VR (its setting is not read there and its scan is off, ComfortPatches):
    // - the target is looked for from the barrel, along the line the shots take (VisibleForward: the sight line when
    //   aimed; the left hand's mirrored gun included), with the game's own filters (alive, not protected, not of the
    //   player's side, a collider, within the game's range: the fog's end or 50 m, twice that while aiming) and a clear
    //   line from the barrel to it;
    // - soft: a small cone around the barrel's line (AimAssist 1: 4 degrees from the edge of the target's box, 2: 6),
    //   narrowing past 10 m; the shot is bent part of the way toward the middle of the target (the game's magnetism box,
    //   40% of its bounds), less toward the cone's edge and with distance, never more than 60% of the cone. The gun
    //   itself never moves; the aim dot shows the bent line, so it sticks a little on the target;
    // - stronger while the game aims (the free trigger, or both hands bracing a two-handed gun: TwoHand.Braced), as the
    //   flat pull only acts then: a cone 1.5 times wider and a bend 1.6 times larger.
    // Not for throwables (Throwing has its own lean toward where the hand points) nor melee.
    [DefaultExecutionOrder(10000)]
    internal sealed class BarrelAssist : MonoBehaviour
    {
        private const float MagnetBox = 0.4f, FullUntil = 10f, FarFactor = 0.4f, MaxBendShare = 0.6f;
        private const float AimedCone = 1.5f, AimedBend = 1.6f, MaxBendFraction = 0.85f;
        private const float DistWeight = 0.03f, KeptLead = 0.1f, KeptLeadOnLine = 0.3f; // a tenth of the cone; metres

        private struct Hit
        {
            public Unit Unit;
            public Vector3 Point;   // where the bend goes (the middle of the target, as near the line as the box allows)
            public float Edge;      // degrees from the barrel's line to the target's box
            public float Dist;
            public float Cone;      // the cone at that distance
            public float Bend;      // degrees the shot is bent
        }

        private static int scanFrame = -1;
        private static Unit scanned, kept;
        private static readonly List<(Unit u, float score)> candidates = new List<(Unit, float)>(16);

        // Test runs: logs, and the fake weapon hand aimed beside the nearest enemy.
        private static float shotLogAt;
        private static int shotLogs;
        private static Vector2? aimBeside;

        public static void Patch(Harmony h)
        {
            var g = AccessTools.Method(typeof(AimAssist), "GetMagnetizedAimPoint");
            if (g != null) h.Patch(g, prefix: new HarmonyMethod(typeof(BarrelAssist), nameof(Magnetize)));
            else Plugin.Log.LogWarning("AimAssist.GetMagnetizedAimPoint not found: no aim assist in VR.");
        }

        private void Awake()
        {
            Dev.DevCommands.Register("aimassist", Command);
        }

        /// <summary>The setting, 0 (off) to 2.</summary>
        public static float Level => Mathf.Clamp(VRConfig.AimAssist.Value, 0f, 2f);

        private static bool Aimed()
        {
            if (TwoHand.Braced) return true;
            var em = StaticInstance<GameManager>.Instance?.PlayerScript?.equipmentManager;
            return em != null && (em.IsAimingDownSight || em.AimingInputHeld);
        }

        private static bool Assisted(Weapon w) => w != null && !(w is ThrowableWeapon) && !w.IsMelee && w.BarrelTransform != null;

        /// <summary>Where a shot from origin along fwd goes with the assist (fwd itself without a target).</summary>
        public static Vector3 Bent(Weapon w, Vector3 origin, Vector3 fwd)
        {
            if (!VR.XRBoot.Active || !Assisted(w) || !Find(origin, fwd, out Hit h) || h.Bend < 0.01f) return fwd;
            return Vector3.RotateTowards(fwd, (h.Point - origin).normalized, h.Bend * Mathf.Deg2Rad, 0f);
        }

        // The game bends the player's shot here (Weapon.DispatchProjectile, right before the barrel is turned onto the
        // returned point): in VR, toward the target found from the barrel, or not at all.
        private static bool Magnetize(Vector3 aimAtPosition, ref Vector3 __result)
        {
            if (!VR.XRBoot.Active) return true;
            __result = aimAtPosition;
            if (!(HandRig.Held is Weapon w) || !Assisted(w)) return false;
            Vector3 origin = HandRig.FiringBarrelPosition(w), fwd = HandRig.VisibleForward(w);
            bool found = Find(origin, fwd, out Hit h);
            if (found && h.Bend >= 0.01f)
            {
                Vector3 dir = Vector3.RotateTowards(fwd, (h.Point - origin).normalized, h.Bend * Mathf.Deg2Rad, 0f);
                __result = origin + dir * Mathf.Max(Vector3.Distance(origin, aimAtPosition), 1f);
            }
            if (Dev.TestMode.Active && Time.unscaledTime >= shotLogAt && shotLogs < 400)
            {
                shotLogAt = Time.unscaledTime + 0.2f;
                shotLogs++;
                Plugin.Log.LogInfo("[aimassist] shot: " + Describe(found, h, origin, fwd, false));
            }
            return false;
        }

        // ---- Finding the target

        private static float Cone(bool aimed) => (2f + 2f * Level) * (aimed ? AimedCone : 1f);
        private static float Fraction(bool aimed) => Mathf.Min(0.25f * Level * (aimed ? AimedBend : 1f), MaxBendFraction);
        private static float Range(bool aimed)
        {
            float fog = RenderSettings.fogEndDistance;
            float r = Mathf.Min(50f, fog > 1f ? fog : 50f);
            return aimed ? r * 2f : r;
        }
        private static float Far(float dist, float range) => Mathf.Lerp(1f, FarFactor, Mathf.InverseLerp(FullUntil, Mathf.Max(range, FullUntil + 1f), dist));

        private static bool Find(Vector3 origin, Vector3 fwd, out Hit h)
        {
            h = default;
            if (Level <= 0f) { scanned = null; return false; }
            var gm = StaticInstance<GameManager>.Instance;
            if (gm == null || gm.aliveNpcs == null) return false;
            bool aimed = Aimed();
            float range = Range(aimed);
            if (scanFrame != Time.frameCount)
            {
                // Once a frame (the rig places the gun several times a frame, the dot and the shots both ask).
                scanFrame = Time.frameCount;
                scanned = Scan(gm, origin, fwd, aimed, range);
                if (scanned != null) kept = scanned;
            }
            if (scanned == null || scanned.mainCollider == null) return false;
            if (!Measure(scanned, origin, fwd, aimed, range, out h)) return false;
            float fraction = Fraction(aimed) * (1f - Mathf.SmoothStep(0f, 1f, h.Edge / h.Cone)) * Far(h.Dist, range);
            h.Bend = Mathf.Min(Vector3.Angle(fwd, h.Point - origin) * fraction, h.Cone * MaxBendShare);
            return true;
        }

        // The game's scan, from the barrel: the enemies whose box is within the cone. The barrel's line already going
        // through an enemy (its own collider, not its box: a box's corner is often air): the nearest one first (the shot
        // hits it; bending toward one behind it would pull the shot off it), the one already followed 0.3 m ahead, so
        // two side by side on the line do not swap with the hand's tremor. Otherwise the nearest to the line first, a
        // little for distance (as the game), the one already followed a tenth of the cone ahead. The first with a clear
        // line from the barrel.
        private static Unit Scan(GameManager gm, Vector3 origin, Vector3 fwd, bool aimed, float range)
        {
            candidates.Clear();
            float range2 = range * range;
            var line = new Ray(origin, fwd);
            foreach (var n in gm.aliveNpcs)
            {
                if (n == null || n.IsProtectedNpc || n.IsPlayerFaction || n.mainCollider == null || !n.IsAlive) continue;
                if ((n.transform.position + Vector3.up - origin).sqrMagnitude > range2) continue;
                if (!Measure(n, origin, fwd, aimed, range, out Hit h)) continue;
                float score = n.mainCollider.Raycast(line, out RaycastHit on, range)
                    ? -2f + Mathf.Clamp01(on.distance / range) - (n == kept ? KeptLeadOnLine / range : 0f)
                    : h.Edge / h.Cone + DistWeight * h.Dist / range - (n == kept ? KeptLead : 0f);
                candidates.Add((n, score));
            }
            // The best three in turn, picked by hand (a sort would allocate every frame).
            for (int tries = 0; tries < 3; tries++)
            {
                int best = -1;
                float bestScore = float.MaxValue;
                for (int i = 0; i < candidates.Count; i++)
                    if (candidates[i].score < bestScore) { bestScore = candidates[i].score; best = i; }
                if (best < 0) break;
                Unit u = candidates[best].u;
                candidates[best] = (u, float.MaxValue);
                Measure(u, origin, fwd, aimed, range, out Hit h);
                Vector3 to = h.Point - origin;
                if (!Physics.Raycast(origin, to.normalized, to.magnitude, gm.geometryLayer)) return u;
            }
            return null;
        }

        // Where the target is from the barrel: its box's nearest point to the line (as the game measures), and the point
        // the shot is bent toward (the game's magnetism box, 40% of the bounds, nearest to the line).
        private static bool Measure(Unit n, Vector3 origin, Vector3 fwd, bool aimed, float range, out Hit h)
        {
            h = default;
            Bounds b = n.mainCollider.bounds;
            float depth = Vector3.Dot(b.center - origin, fwd);
            if (depth <= 0f) return false;
            Vector3 onLine = origin + fwd * depth;
            Vector3 edge = b.ClosestPoint(onLine) - origin;
            float dist = edge.magnitude;
            if (dist < 0.05f) return false;
            float cone = Cone(aimed) * Far(dist, range);
            float angle = Vector3.Angle(fwd, edge);
            if (angle > cone) return false;
            h.Unit = n;
            h.Edge = angle;
            h.Dist = dist;
            h.Cone = cone;
            h.Point = new Bounds(b.center, b.size * MagnetBox).ClosestPoint(onLine);
            return true;
        }

        private static string Describe(bool found, Hit h, Vector3 origin, Vector3 fwd, bool probe)
        {
            string level = $"level {Level:0.0#} ({(Aimed() ? "aimed" : "hip")})";
            string none = probe ? "a shot would not be bent" : "shot not bent";
            if (Level <= 0f) return $"{level}: off, {none}.";
            if (!found) return $"{level}: no target within {Cone(Aimed()):0.0} deg of the barrel, {none}.";
            return $"{level}: target {Name(h.Unit)} at {h.Edge:0.0} deg from the barrel ({h.Dist:0.0} m, cone there {h.Cone:0.0} deg, " +
                   $"its middle {Vector3.Angle(fwd, h.Point - origin):0.0} deg off), {(probe ? "a shot would be bent" : "shot bent")} {h.Bend:0.0} deg.";
        }

        private static string Name(Unit u) => u == null ? "?" : u.name.Replace("(Clone)", "").Trim();

        // ---- Test runs

        // The head and the gun where they are this frame. In Update the gun still hangs where the flat game holds it (the
        // camera's own update puts it back every frame) until the rig places it in LateUpdate or before a shot.
        private static void PlaceNow()
        {
            VR.HeadRig.Instance?.RefreshPlayerPose();
            HandRig.Instance?.Place();
        }

        // A fresh look from the barrel as it is now (placed first): false without a gun the assist helps.
        private static bool LookNow(out bool found, out Hit h, out Vector3 origin, out Vector3 fwd)
        {
            found = false; h = default; origin = fwd = Vector3.zero;
            PlaceNow();
            if (!(HandRig.Held is Weapon w) || !Assisted(w)) return false;
            origin = HandRig.FiringBarrelPosition(w);
            fwd = HandRig.VisibleForward(w);
            scanFrame = -1;
            found = Find(origin, fwd, out h);
            return true;
        }

        // The fake weapon hand aimed beside the nearest enemy, every frame (it may move): at its box's middle, turned to
        // the right past its edge by x degrees (as the barrel sees it) and up by y.
        private void Update()
        {
            if (!aimBeside.HasValue) return;
            PlaceNow(); // the barrel where it is drawn, not where the flat game holds it
            var gm = StaticInstance<GameManager>.Instance;
            Unit pu = gm != null ? gm.PlayerUnit : null;
            Unit n = pu != null ? CharmPull.NearestEnemy(pu.transform.position, 40f) : null;
            if (n == null || n.mainCollider == null || !(HandRig.Held is Weapon w) || w.BarrelTransform == null) return;
            Vector3 origin = w.BarrelPosition;
            Bounds b = n.mainCollider.bounds;
            Vector3 to = b.center - origin;
            float d = to.magnitude;
            if (d < 0.3f) return;
            float half = Mathf.Atan2(Mathf.Max(b.extents.x, b.extents.z), d) * Mathf.Rad2Deg;
            Vector3 dir = Quaternion.AngleAxis(half + aimBeside.Value.x, Vector3.up) * (to / d);
            dir = Quaternion.AngleAxis(-aimBeside.Value.y, Vector3.Cross(Vector3.up, dir).normalized) * dir;
            HandRig.FakeAimWorld = dir;
            HandRig.FakeHands = true;
        }

        // aimassist: the state. aimassist probe: logs what a shot would do now. aimassist beside <deg> [up deg] | off: the
        // fake weapon hand aims that far right of the nearest enemy's edge (Update). aimassist hold [m]: the enemies that
        // near (25 m) stop thinking (their AI component off), so they stand still for the test.
        private static string Command(string[] a)
        {
            string arg = a.Length > 0 ? a[0] : "";
            switch (arg)
            {
                case "probe":
                {
                    if (!LookNow(out bool found, out Hit h, out Vector3 origin, out Vector3 fwd)) return "no gun held";
                    string s = "[aimassist] probe: " + Describe(found, h, origin, fwd, true);
                    Plugin.Log.LogInfo(s);
                    return s;
                }
                case "beside":
                    if (a.Length > 1 && a[1] == "off") { aimBeside = null; HandRig.FakeAimWorld = null; return "fake hand aim back"; }
                    aimBeside = new Vector2(a.Length > 1 ? Num(a[1]) : 2f, a.Length > 2 ? Num(a[2]) : 0f);
                    return $"fake weapon hand aims {aimBeside.Value.x:0.#} deg right of the nearest enemy's edge, {aimBeside.Value.y:0.#} up";
                case "hold":
                {
                    var gm = StaticInstance<GameManager>.Instance;
                    Unit pu = gm != null ? gm.PlayerUnit : null;
                    if (pu == null || gm.aliveNpcs == null) return "not in a level";
                    float r = a.Length > 1 ? Num(a[1]) : 25f;
                    var held = new List<string>();
                    foreach (var n in gm.aliveNpcs)
                    {
                        if (n == null || n.IsProtectedNpc || n.IsPlayerFaction || Vector3.Distance(n.transform.position, pu.transform.position) > r) continue;
                        var ai = n.AiAgent;
                        if (ai != null && ai.enabled) { ai.enabled = false; held.Add($"{Name(n)} {Vector3.Distance(n.transform.position, pu.transform.position):0.0} m"); }
                    }
                    return held.Count == 0 ? "no enemy to hold" : "holding still: " + string.Join(", ", held);
                }
                default:
                {
                    // A fresh look, so the target is the one now (none when off).
                    string target = !LookNow(out bool found, out Hit h, out _, out _) ? "none (no gun held)"
                        : Level <= 0f ? "none (off)" : found ? Name(h.Unit) : "none";
                    return $"level {Level:0.0#} (setting AimAssist), {(Aimed() ? "aimed" : "hip")}, cone {Cone(Aimed()):0.0} deg, bend up to {Fraction(Aimed()):0.00} of the way; " +
                           $"target {target}";
                }
            }
        }

        private static float Num(string s) => float.Parse(s, CultureInfo.InvariantCulture);
    }
}
