using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Guns and walls: a shot cannot leave from behind cover the player is not out of.
    //
    // The flat game never has a muzzle far from the eyes: the gun is drawn next to the camera and the shot leaves there
    // (Weapon.UpdateBarrelAndAim, the FOV-adjusted muzzle). Its guard against a muzzle in or behind a wall is the first
    // hit test of each shot, which starts back toward the eyes by half the eye-to-barrel distance along the flight
    // (DispatchProjectile sets barrelLengthOffset; ProjectileSystem and RailgunSystem use it on the first step): a gun
    // pushed into a wall hits the wall's face in front of the player. Thrown items check the line themselves: a sphere
    // cast from the eyes to the hand, the item starts where it stops (ThrowableWeapon.Throw). Weapon.SpawnOnStartShoot
    // does the same for snowman heads only; its other start-of-shot effects spawn at the barrel as it is (and drop from
    // there to the floor below). Melee hits are dropped when a wall is between the hit and the eyes
    // (MeleeCollider.IsPointObstructed, still the game's own in VR). In VR the gun is in the real hand, up to 70 cm
    // away: around a corner, over full cover, through a thin wall; the half step back along the flight no longer goes
    // toward the eyes.
    //
    // Same rule for guns in VR: the line from the body's eyes (the point enemies see and shoot at) to the real head,
    // the muzzle and the shot's spawn point must be free of whatever stops a bullet (the layers the shot is tested
    // against, with back faces as the game tests them). If it is not, the shot starts just in front of the first thing
    // on that line and goes into it there: the game's own impact (hole, sparks, sound, an explosive's blast), a
    // breakable takes the hit. A creature on that line from the head on, before the wall (an enemy pinned against it, a
    // rat under a muzzle pushed into the floor, or one the head is in), takes the shot instead, as the game's own first
    // test from near the eyes would have found it. Every projectile of the shot (pellets, beam ticks, rays, rockets) keeps its own spread around the new aim.
    // What stops the line is what stops the game's bullets (ProjectileSystem.ProcessHit): any collider on those layers
    // but the player and its gun, water and pass-through grass (registered with those materials). A creature is what
    // the projectile system tracks as a unit (an enemy's hitmesh collider): alone on the line it does not count (a
    // muzzle pressed into an enemy still hits it, as in flat). An enemy's shield is not a creature to the game: it
    // stops the line. Triggers: the game's bullets stop on any trigger on their layers; the line stops only on those
    // that react to a shot (IAttackReceiver: hanging goblins, the Terrorbaum sky trigger, the Novanian guard ball...),
    // not on volumes that do nothing when shot, which would block every shot at their edge.
    // The gun stays drawn in the hand. When the line is free, the half step back is only cut where it would reach
    // through a wall behind the gun. The weapon AoE enchantment (units seen from the barrel) and the start-of-shot
    // effects come from the same point; the aim dot sits where the shot would hit.
    [DefaultExecutionOrder(10020)]
    internal sealed class GunWall : MonoBehaviour
    {
        public static GunWall Instance { get; private set; }
        private static bool on = true;   // dev switch ("gunwall off"): the shots as before, to compare
        private static Weapon firing;    // the player's gun, during its DispatchProjectile

        private const float Margin = 0.03f; // in front of the surface, plus a sphere bullet's radius
        private const float Back = 0.05f;   // and back along the line, toward the eyes

        private static readonly RaycastHit[] Hits = new RaycastHit[32];
        private static int checkedShots, blockedShots, cutSteps, shotLogs, impactLogs;
        private static Collider lastCollider; // the last block (for the status line, no string per pellet)
        private static int lastSegment;
        private static float lastDistance;
        private static bool lastCreature;
        private static float watchUntil = -1f;
        private static Vector3 lastPoint;
        private static bool lastBlocked, maskLogged;
        private static int shotFrame = -1;    // the pellets of one shot come in the same frame: one log line
        private static Weapon shotWeapon;

        private static bool Verbose => Dev.TestMode.Active || VRConfig.RecordSessions.Value;

        private void Awake()
        {
            Instance = this;
            Dev.DevCommands.Register("gunwall", Command);
        }

        // ---- Patches

        public static void Patch(Harmony h)
        {
            PatchOne(h, AccessTools.Method(typeof(Weapon), "DispatchProjectile"), nameof(Begin), null, nameof(End),
                "guns shoot from behind walls");
            PatchOne(h, AccessTools.Method(typeof(ProjectileSystem), nameof(ProjectileSystem.StartProjectile)), nameof(BeforeProjectile), null, null,
                "bullets leave from behind walls");
            PatchOne(h, AccessTools.Method(typeof(RailgunSystem), nameof(RailgunSystem.FireRailgun)), nameof(BeforeRay), null, null,
                "rays and light beams leave from behind walls");
            PatchOne(h, AccessTools.Method(typeof(Weapon), "DoDamageAroundYou"), nameof(AoeFrom), null, nameof(BarrelBack),
                "the AoE enchantment reaches enemies seen from a gun behind a wall");
            PatchOne(h, AccessTools.Method(typeof(Weapon), "SpawnOnStartShoot"), nameof(SpawnFrom), null, nameof(BarrelBack),
                "start-of-shot effects spawn behind walls");
            // Test runs only: where the shots land.
            PatchOne(h, AccessTools.Method(typeof(ProjectileUtilities), nameof(ProjectileUtilities.TryPlayProjectileImpactMaterialEffect)), nameof(Impact), null, null,
                "impacts are not logged");
        }

        // One failed patch must not stop the mod from starting.
        private static void PatchOne(Harmony h, MethodInfo m, string prefix, string postfix, string finalizer, string otherwise)
        {
            if (m == null) { Plugin.Log.LogWarning($"[gunwall] patch target missing: {otherwise}."); return; }
            try
            {
                h.Patch(m, prefix: prefix == null ? null : new HarmonyMethod(typeof(GunWall), prefix),
                           postfix: postfix == null ? null : new HarmonyMethod(typeof(GunWall), postfix),
                           finalizer: finalizer == null ? null : new HarmonyMethod(typeof(GunWall), finalizer));
            }
            catch (Exception e) { Plugin.Log.LogWarning($"[gunwall] patch on {m.DeclaringType?.Name}.{m.Name} failed ({e.Message}): {otherwise}."); }
        }

        private static bool Applies(Weapon w) =>
            on && VR.XRBoot.Active && w != null && !(w is ThrowableWeapon) && w.owner != null && w.owner.isPlayer
            && w.owner.PlayerScript != null && w.BarrelTransform != null;

        private static void Begin(Weapon __instance)
        {
            firing = Applies(__instance) ? __instance : null;
            // Test runs with the check off ("gunwall off"): say so, and watch where the shot lands, to compare.
            if (firing == null && !on && Dev.TestMode.Active && VR.XRBoot.Active && __instance != null && !(__instance is ThrowableWeapon)
                && __instance.owner != null && __instance.owner.isPlayer && __instance.BarrelTransform != null)
            {
                lastBlocked = false;
                watchUntil = Time.time + 1.5f;
                if (shotLogs++ < 60) Plugin.Log.LogInfo($"[gunwall] {__instance.name}: check OFF, the shot leaves the barrel as is{WallSide(__instance.BarrelPosition, "; muzzle")}.");
            }
        }

        private static Exception End(Exception __exception)
        {
            firing = null;
            return __exception;
        }

        private static void BeforeProjectile(ref ProjectileRay projState)
        {
            if (firing == null) return;
            var ps = StaticInstance<ProjectileSystem>.Instance;
            if (ps != null) Adjust(ref projState, ps.collisionLayers.value, "projectile");
        }

        private static void BeforeRay(RailgunSystem __instance, ref ProjectileRay projState)
        {
            if (firing == null || __instance == null) return;
            Adjust(ref projState, __instance.collisionLayers.value, "ray");
        }

        private static void Adjust(ref ProjectileRay projState, int mask, string kind)
        {
            Weapon w = firing;
            Player p = w.owner.PlayerScript;
            // Only the player's own shot (the gun's projectile carries the player's hitbox as its owner).
            if (p.hitboxCollider == null || projState.ownerInstID != p.hitboxCollider.GetInstanceID()) return;
            try
            {
                LogMask(mask, kind);
                checkedShots++;
                bool verbose = Verbose;
                bool firstOfShot = Time.frameCount != shotFrame || w != shotWeapon;
                shotFrame = Time.frameCount;
                shotWeapon = w;
                Vector3 spawn = projState.position;
                Vector3 vel = projState.velocity;
                float radius = projState.SphereBullet ? projState.radius + projState.extraHitRadius : 0f;
                if (FindBlock(w, spawn, mask, out RaycastHit hit, out Vector3 dir, out int segment, out bool creature))
                {
                    blockedShots++;
                    Vector3 start = SafePoint(hit, dir, radius);
                    Vector3 aim = (hit.point - start).normalized;
                    // The shot's centre (the barrel, turned to its aim point by the game) goes to the wall; each pellet
                    // keeps its spread around it.
                    Quaternion turn = Quaternion.FromToRotation(w.BarrelTransform.forward, aim);
                    projState.velocity = turn * vel;
                    // Every point the shot and its trail are drawn from (the game fills them all with the spawn point; the
                    // renderer draws the trail from them): none left behind the wall.
                    for (int i = 0; i < projState.positions.Length; i++) projState.positions[i] = start;
                    projState.lastPosition = start;
                    projState.previousLastTrailPosition = start;
                    projState.barrelPosition = start;      // the tracer starts there, not at the gun across the wall
                    projState.shotOrLastBounceFrom = start;
                    // The first test starts there. The gap from the eyes to it was searched above, creatures included:
                    // whatever is in it took the shot.
                    projState.barrelLengthOffset = 0f;
                    lastBlocked = true;
                    lastPoint = hit.point;
                    lastCollider = hit.collider; lastSegment = segment; lastDistance = hit.distance; lastCreature = creature;
                    if (verbose && firstOfShot) LogBlocked(w, kind, projState, hit, segment, creature, start, Vector3.Angle(vel, projState.velocity), mask);
                }
                else
                {
                    lastBlocked = false;
                    // The game's half step back along the flight: cut where it would reach through a wall behind the gun.
                    float back = projState.barrelLengthOffset > 0f ? projState.barrelLengthOffset * 0.5f : 0f;
                    float keep = back;
                    Collider cutBy = null;
                    if (back > 0.01f && vel.sqrMagnitude > 1e-8f && Cast(spawn, spawn - vel.normalized * back, mask, p, false, out RaycastHit behind, out _))
                    {
                        keep = Mathf.Max(0f, behind.distance - radius - 0.02f);
                        projState.barrelLengthOffset = keep * 2f;
                        cutSteps++;
                        cutBy = behind.collider;
                    }
                    if (verbose && firstOfShot && Dev.TestMode.Active && shotLogs < 60)
                    {
                        shotLogs++;
                        Vector3 body = BodyEye(w), head = Head(w);
                        string reach = cutBy != null ? $"{back * 100f:0} cm cut to {keep * 100f:0} by {Name(cutBy)}" : $"{back * 100f:0} cm";
                        Plugin.Log.LogInfo($"[gunwall] {w.name} {kind}: clear from the eyes to the muzzle (body eye to head {Vector3.Distance(body, head) * 100f:0} cm, " +
                                           $"head to muzzle {Vector3.Distance(head, w.BarrelPosition) * 100f:0} cm, muzzle to spawn {Vector3.Distance(w.BarrelPosition, spawn) * 100f:0} cm); " +
                                           $"first test reaches back {reach}; {projState.pelletCount} pellet(s){WallSide(spawn, "; spawn")}.");
                    }
                }
                if (verbose) watchUntil = Time.time + 1.5f;
            }
            catch (Exception e)
            {
                if (shotLogs++ < 5) Plugin.Log.LogWarning("[gunwall] check failed, the shot leaves as is: " + e);
            }
        }

        // The weapon AoE enchantment damages units seen from the barrel, and some start-of-shot effects spawn at the
        // barrel (dropped from there to the floor below): both from the same point as the shot. The barrel is moved for
        // the call and put back after it.
        private static Transform movedBarrel;
        private static Vector3 movedFrom;
        private static int barrelDepth;

        private static void AoeFrom(Weapon __instance) => MoveBarrel(__instance, "AoE enchantment");
        private static void SpawnFrom(Weapon __instance) => MoveBarrel(__instance, "start-of-shot effect");

        private static void MoveBarrel(Weapon w, string what)
        {
            if (barrelDepth++ > 0) return; // one inside the other: the outer call moved it already
            try
            {
                if (!Applies(w) || w.barrelTransform == null) return;
                int mask = ProjectileMask();
                if (mask == 0) return;
                if (HandRig.Held == w) PlaceNow(); // a shot with no bullets left the gun where the flat game holds it
                Transform b = w.barrelTransform;
                if (!FindBlock(w, b.position, mask, out RaycastHit hit, out Vector3 dir, out _, out _)) return;
                movedBarrel = b;
                movedFrom = b.localPosition;
                b.position = SafePoint(hit, dir, 0f);
                if (Verbose) Plugin.Log.LogInfo($"[gunwall] {w.name}: {what} from in front of {Name(hit.collider)}, not from the gun behind it.");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"[gunwall] {what}: check failed, it comes from the barrel as is: {e.Message}"); }
        }

        private static Exception BarrelBack(Exception __exception)
        {
            if (barrelDepth > 0) barrelDepth--;
            if (barrelDepth == 0 && movedBarrel != null)
            {
                movedBarrel.localPosition = movedFrom;
                movedBarrel = null;
            }
            return __exception;
        }

        // ---- The line

        /// <summary>For the aim dot: the point the shot from this spawn would hit instead, if anything is on the
        /// line from the eyes to the gun (behindEyes: on the line from the body's eyes to the real head).</summary>
        internal static bool Blocked(Weapon w, Vector3 spawn, out Vector3 point, out bool behindEyes)
        {
            point = default;
            behindEyes = false;
            if (!Applies(w)) return false;
            int mask = Mask(w);
            if (mask == 0 || !FindBlock(w, spawn, mask, out RaycastHit hit, out _, out int segment, out _)) return false;
            point = hit.point;
            behindEyes = segment == 0;
            return true;
        }

        /// <summary>Anything that stops a bullet (not a creature) between the head and this point: the gun's front pushed
        /// into a wall (the two-hand glint is drawn over everything and would show through it).</summary>
        internal static bool Hides(Weapon w, Vector3 point)
        {
            if (!Applies(w)) return false;
            int mask = Mask(w);
            return mask != 0 && Cast(Head(w), point, mask, w.owner.PlayerScript, false, out _, out _);
        }

        /// <summary>Where the game will spawn this gun's next shot (Weapon.DispatchProjectile: the aim position, 10 cm
        /// out along the barrel, plus the player's velocity times the equipment's compensation).</summary>
        internal static Vector3 SpawnGuess(Weapon w)
        {
            Vector3 s = HandRig.FiringBarrelPosition(w) + HandRig.VisibleForward(w) * 0.1f;
            Rigidbody rb = w.owner != null ? w.owner.Rigidbody : null;
            if (rb != null && w.equipmentManager != null) s += rb.linearVelocity * w.equipmentManager.compensationModifier;
            return s;
        }

        // The layers the shot is tested against: the rail system's for shots that move as light, else the projectile system's.
        private static int Mask(Weapon w)
        {
            if (w.ItemStats != null && w.ItemStats.GetAttribute(ItemAttributes.ProjectileMoveAsLight) > 0f)
            {
                var rs = StaticInstance<RailgunSystem>.Instance;
                if (rs != null) return rs.collisionLayers.value;
            }
            return ProjectileMask();
        }

        private static int ProjectileMask()
        {
            var ps = StaticInstance<ProjectileSystem>.Instance;
            return ps != null ? ps.collisionLayers.value : 0;
        }

        private static Vector3 Head(Weapon w) => VR.HeadRig.HasPose ? VR.HeadRig.HeadWorldPosition : BodyEye(w);

        // The body's eye: the flat game's camera point, where enemies see the player from (what Unit.EyesPosition gives
        // for the player today; read directly, so a later change of EyesPosition toward the real head keeps this apart).
        private static Vector3 BodyEye(Weapon w)
        {
            Player p = w.owner.PlayerScript;
            return p != null && p.cameraControls != null ? p.cameraControls.position : w.owner.EyesPosition;
        }

        // During the game's Update the gun can still be where the flat game holds it: the head and the hand first
        // (as HandRig does before the game aims).
        private static void PlaceNow()
        {
            VR.HeadRig.Instance?.RefreshPlayerPose();
            HandRig.Instance?.Place();
        }

        /// <summary>The first thing that stops a bullet on the line body eyes, real head, muzzle, spawn point
        /// (segment 0, 1, 2), or the first creature before it from the head on, the one the head is in first
        /// (creature: true), which then takes the shot.</summary>
        private static bool FindBlock(Weapon w, Vector3 spawn, int mask, out RaycastHit hit, out Vector3 dir, out int segment, out bool creature)
        {
            Player p = w.owner.PlayerScript;
            Vector3 body = BodyEye(w), head = Head(w), muzzle = HandRig.FiringBarrelPosition(w);
            creature = false;
            hit = default;
            dir = default;
            segment = -1;
            for (int s = 0; s < 3 && segment < 0; s++)
                if (Cast(Point(s, body, head, muzzle, spawn), Point(s + 1, body, head, muzzle, spawn), mask, p, false, out hit, out dir)) segment = s;
            if (segment < 0) return false;
            // A wall between the body's eyes and the head (the head leaned through it): the shot goes into it, whatever
            // is beyond.
            if (segment == 0) return true;
            // A creature in the gap before the wall (an enemy against it, a rat under a muzzle pushed into the floor): the
            // game's own first test, from near the eyes, would have hit it. From the head on only: the line from the
            // body's eyes to the head runs beside the player (roomscale), an enemy there may be beside or behind.
            // First the one the head is in (the line from the head starts inside it and does not see it).
            if (HeadInCreature(p, head, HandRig.VisibleForward(w), mask, out RaycastHit inside))
            {
                hit = inside; dir = HandRig.VisibleForward(w); segment = HeadInside; creature = true;
                return true;
            }
            for (int s = 1; s <= segment; s++)
            {
                Vector3 from = Point(s, body, head, muzzle, spawn);
                Vector3 to = s < segment ? Point(s + 1, body, head, muzzle, spawn) : from + dir * Mathf.Max(0f, hit.distance - 0.001f);
                if (Cast(from, to, mask, p, true, out RaycastHit first, out Vector3 firstDir))
                {
                    hit = first; dir = firstDir; segment = s; creature = Creature(first.collider);
                    break;
                }
            }
            return true;
        }

        private const int HeadInside = 3; // the "segment" of a creature the head is in

        private static readonly Collider[] Overlaps = new Collider[16];

        /// <summary>The head inside a creature (it hugs the player, the head leaned into it): where the shot enters it
        /// along the aim, from its side behind the head, if nothing that stops a bullet lies between the head and there
        /// (a box collider is not seen by a ray from inside it, in the game's tests either).</summary>
        private static bool HeadInCreature(Player p, Vector3 head, Vector3 aim, int mask, out RaycastHit entry)
        {
            entry = default;
            int n = Physics.OverlapSphereNonAlloc(head, 0.02f, Overlaps, mask, QueryTriggerInteraction.Collide);
            for (int i = 0; i < n; i++)
            {
                Collider c = Overlaps[i];
                if (c == null || !Creature(c) || !Stops(c, p, true)) continue;
                // Not an ally (charmed or on the player's side) or a corpse the head leans into: those keep the wall.
                Npc npc = c.GetComponentInParent<Npc>();
                if (npc != null && (npc.IsPlayerFaction || npc.UnitState != UnitState.Alive)) continue;
                float back = c.bounds.extents.magnitude * 2f + 0.1f;
                if (!c.Raycast(new Ray(head - aim * back, aim), out RaycastHit e, back)) continue;
                // The shot starts a little behind that point (SafePoint): none of it behind a wall.
                if (Cast(head, e.point - aim * (Back + Margin + 0.05f), mask, p, false, out _, out _)) continue;
                entry = e;
                return true;
            }
            return false;
        }

        private static Vector3 Point(int i, Vector3 body, Vector3 head, Vector3 muzzle, Vector3 spawn) =>
            i == 0 ? body : i == 1 ? head : i == 2 ? muzzle : spawn;

        private static string SegmentName(int segment) =>
            segment == 0 ? "body-eye-to-head" : segment == 1 ? "head-to-muzzle" : segment == 2 ? "muzzle-to-spawn" : "head-inside-it";

        /// <summary>The nearest thing that stops a bullet between two points, tested as the game tests its bullets
        /// (back faces and triggers too). Creatures count only when asked.</summary>
        private static bool Cast(Vector3 from, Vector3 to, int mask, Player p, bool creatures, out RaycastHit best, out Vector3 dir)
        {
            best = default;
            dir = to - from;
            float len = dir.magnitude;
            if (len < 0.001f) return false;
            dir /= len;
            bool backfaces = Physics.queriesHitBackfaces;
            int n;
            Physics.queriesHitBackfaces = true;
            try { n = Physics.RaycastNonAlloc(from, dir, Hits, len, mask, QueryTriggerInteraction.Collide); }
            finally { Physics.queriesHitBackfaces = backfaces; }
            bool found = false;
            for (int i = 0; i < n; i++)
            {
                RaycastHit h = Hits[i];
                if (h.distance <= 0f || (found && h.distance >= best.distance)) continue;
                if (!Stops(h.collider, p, creatures)) continue;
                best = h;
                found = true;
            }
            return found;
        }

        // What a bullet from the eyes would stop on (ProjectileSystem.ProcessHit), but never the player or its gun, nor
        // a creature unless asked, nor a trigger that does nothing when shot.
        private static bool Stops(Collider c, Player p, bool creatures)
        {
            if (c == null || c == p.hitboxCollider) return false;
            Transform t = c.transform;
            if (t.IsChildOf(p.transform) || (p.weaponsRoot != null && t.IsChildOf(p.weaponsRoot))) return false;
            Unit u = p.playerUnit;
            if (u != null && (t.IsChildOf(u.transform) || (c.attachedRigidbody != null && c.attachedRigidbody == u.Rigidbody))) return false;
            if (PassThrough(c)) return false;
            if (Creature(c)) return creatures;
            if (c.isTrigger) return Receiver(c);
            return true;
        }

        // Bullets go on through water and grass made to be shot through (ProjectileSystem.ProcessHit), as registered
        // in the game's collider-to-material map; a collider it does not know is solid to them, whatever its material.
        private static bool PassThrough(Collider c)
        {
            var aal = StaticInstance<AsyncAssetLoading>.Instance;
            var lod = StaticInstance<DistanceLODManager>.Instance;
            if (aal == null || lod == null || !lod.collisionLookup.IsCreated) return false;
            return lod.collisionLookup.TryGetValue(c.GetInstanceID(), out int index)
                   && (index == aal.waterPhysicMaterialIndex || index == aal.grassPassThroughPhysicMaterialIndex);
        }

        // A creature to the game's bullets: a collider the projectile system tracks as a unit (an enemy's hitmesh
        // collider, ProjectileSystem.SetupNpcList). Anything else an enemy carries (a shield) stops them like a wall.
        private static bool Creature(Collider c)
        {
            var ps = StaticInstance<ProjectileSystem>.Instance;
            try
            {
                if (ps != null && ps.instIDToUnitData.IsCreated) return ps.instIDToUnitData.ContainsKey(c.GetInstanceID());
            }
            catch (InvalidOperationException) { }
            Npc npc = c.GetComponentInParent<Npc>();
            return npc != null && npc.hitmeshCollider == c;
        }

        // A trigger that reacts to a shot (hanging goblin, Terrorbaum sky trigger, Novanian guard ball...): the game's
        // bullets stop on it and set it off.
        private static bool Receiver(Collider c) => c.GetComponent<IAttackReceiver>() is IAttackReceiver r && !(r is Hitmesh);

        // Just in front of the surface (a sphere bullet clear of it), a little back toward the eyes.
        private static Vector3 SafePoint(RaycastHit hit, Vector3 dir, float radius)
        {
            Vector3 n = hit.normal;
            if (n.sqrMagnitude < 0.5f) n = -dir;
            else if (Vector3.Dot(n, dir) > 0f) n = -n; // a back face: its normal points away from the eyes
            return hit.point + n * (radius + Margin) - dir * Back;
        }

        private static string Name(Collider c) => c == null ? "nothing" : $"{c.name} [{LayerMask.LayerToName(c.gameObject.layer)}]";

        // ---- Logs (test runs and recorded headset sessions)

        private static float nextBlockLog;

        // One line per shot (its first pellet), the pellet count at the end.
        private static void LogBlocked(Weapon w, string kind, ProjectileRay projState, RaycastHit hit, int segment, bool creature, Vector3 start, float turned, int mask)
        {
            if (!Dev.TestMode.Active && Time.unscaledTime < nextBlockLog) return; // headset sessions: two a second at most
            if (Dev.TestMode.Active && shotLogs >= 60) return;
            shotLogs++;
            nextBlockLog = Time.unscaledTime + 0.5f;
            Player p = w.owner.PlayerScript;
            string ahead = "nothing within 1 m";
            Vector3 v = projState.velocity;
            if (v.sqrMagnitude > 1e-8f && Cast(start, start + v.normalized, mask, p, true, out RaycastHit first, out _))
                ahead = $"{Name(first.collider)} at {first.distance * 100f:0} cm, {Vector3.Distance(first.point, hit.point) * 100f:0} cm from the block point";
            Vector3 head = Head(w);
            Plugin.Log.LogInfo($"[gunwall] {w.name} {kind}: BLOCKED by {Name(hit.collider)}{(creature ? " (a creature in front of the wall: it takes the shot)" : "")} on the {SegmentName(segment)} line, {hit.distance * 100f:0} cm along it " +
                               $"({Vector3.Distance(head, hit.point) * 100f:0} cm from the head; muzzle {Vector3.Distance(head, w.BarrelPosition) * 100f:0} cm from the head" +
                               $"{WallSide(w.BarrelPosition, ", muzzle")}); the shot starts {Vector3.Distance(start, hit.point) * 100f:0} cm in front of it, turned {turned:0} deg; " +
                               $"first contact ahead: {ahead}; {projState.pelletCount} pellet(s) in the shot, this line for the first.");
        }

        private static void LogMask(int mask, string kind)
        {
            if (maskLogged || !Verbose) return;
            maskLogged = true;
            var names = new System.Collections.Generic.List<string>();
            for (int i = 0; i < 32; i++) if ((mask & (1 << i)) != 0) names.Add(LayerMask.LayerToName(i) is string s && s.Length > 0 ? s : i.ToString());
            Plugin.Log.LogInfo($"[gunwall] guns checked from the eyes to the muzzle against the {kind} layers: {string.Join(", ", names)}.");
        }

        // Test runs: where the game's impact effects play, while a checked shot may still be flying.
        private static void Impact(Vector3 position)
        {
            if (!Dev.TestMode.Active || Time.time > watchUntil || impactLogs >= 60) return;
            impactLogs++;
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Plugin.Log.LogInfo($"[gunwall] impact {Vector3.Distance(head, position) * 100f:0} cm from the head" +
                               (lastBlocked ? $", {Vector3.Distance(lastPoint, position) * 100f:0} cm from the last block point" : ", last shot clear") +
                               $"{WallSide(position, ",")}.");
        }

        // ---- Test commands (null headset: the fake weapon hand is put behind a wall)

        private static bool hasWall;
        private static Vector3 wallAt, wallNormal;
        private static string wallName;

        // Signed distance to the wall placed with "gunwall place": in front (the player's side) or behind its face.
        private static string WallSide(Vector3 point, string what)
        {
            if (!hasWall) return "";
            float s = Vector3.Dot(point - wallAt, wallNormal) * 100f;
            return s >= 0f ? $"{what} {s:0} cm in front of the test wall" : $"{what} {-s:0} cm behind the test wall's face";
        }

        private static string Command(string[] a)
        {
            string what = a.Length > 0 ? a[0] : "";
            switch (what)
            {
                case "on": on = true; return "guns checked from the eyes to the muzzle";
                case "off": on = false; return "guns NOT checked (shots leave the barrel wherever it is)";
                case "place":
                {
                    if (Instance == null) return "no GunWall";
                    string how = a.Length > 1 ? a[1] : "";
                    if (how != "" && how != "side" && how != "far") throw new Exception("gunwall place [side|far]");
                    Instance.StartCoroutine(Instance.Place(how == "side", how == "far"));
                    return "looking for a wall";
                }
                case "pose": return Pose(a.Length > 1 ? a[1] : "ahead");
                case "pin": return Pin();
                case "": return Status();
                default: throw new Exception("gunwall [on|off|place [side|far]|pose ahead|face|hip|low|into|through|off|pin]");
            }
        }

        private static string Status()
        {
            string live = "no gun";
            PlaceNow();
            if (HandRig.Held is Weapon w && w.BarrelTransform != null)
                live = Blocked(w, SpawnGuess(w), out Vector3 pt, out bool behindEyes)
                    ? $"blocked now at {Vector3.Distance(Head(w), pt) * 100f:0} cm from the head{(behindEyes ? " (between the body's eyes and the head)" : "")}{WallSide(pt, ",")}"
                    : "clear now";
            string last = lastCollider != null || lastSegment > 0 || lastDistance > 0f
                ? $"{Name(lastCollider)}{(lastCreature ? " (creature)" : "")} on the {SegmentName(lastSegment)} line, {lastDistance * 100f:0} cm along it"
                : "none";
            return $"{(on ? "on" : "OFF")}; shots checked {checkedShots}, blocked {blockedShots} (last: {last}), steps back cut {cutSteps}; {live}" +
                   (hasWall ? $"; test wall {wallName}" : "");
        }

        // Stands the player facing the nearest wall (eyes 90 cm from it: the gun held ahead stops short of it; "far":
        // 160 cm, room for an enemy in between) or with it on the right (45 cm), where the floor is free; remembers its
        // face for the poses and the logs.
        private IEnumerator Place(bool side, bool far)
        {
            var gm = StaticInstance<GameManager>.Instance;
            Player p = gm != null ? gm.PlayerScript : null;
            if (p == null || gm.PlayerUnit == null) { Plugin.Log.LogInfo("[gunwall] place: not in a level."); yield break; }
            int geo = gm.geometryLayer.value;
            PlaceNow();
            Vector3 unit = gm.PlayerUnit.transform.position;
            // The floor under the player now: how high the unit's own point and the eyes are above it.
            float floorNow = Physics.Raycast(unit + Vector3.up * 0.5f, Vector3.down, out RaycastHit under, 4f, geo, QueryTriggerInteraction.Ignore) ? under.point.y : unit.y;
            Vector3 eye = VR.HeadRig.HasPose ? VR.HeadRig.HeadWorldPosition : p.cameraControls.position;
            float eyeUp = Mathf.Clamp(eye.y - floorNow, 1.2f, 2.2f);
            float unitUp = unit.y - floorNow;
            float stand = side ? 0.45f : far ? 1.6f : 0.9f;
            bool found = false;
            float best = float.MaxValue;
            Vector3 bestFeet = default, bestN = default, bestPoint = default;
            Collider bestC = null;
            for (int i = 0; i < 36; i++)
            {
                Vector3 d = Quaternion.Euler(0f, i * 10f, 0f) * Vector3.forward;
                if (!Physics.Raycast(eye, d, out RaycastHit hit, 10f, geo, QueryTriggerInteraction.Ignore) || hit.distance < 0.3f) continue;
                if (Mathf.Abs(hit.normal.y) > 0.2f) continue;
                Vector3 n = new Vector3(hit.normal.x, 0f, hit.normal.z).normalized;
                Vector3 spot = hit.point + n * stand;
                if (!Physics.Raycast(spot, Vector3.down, out RaycastHit floor, eyeUp + 1f, geo, QueryTriggerInteraction.Ignore)) continue;
                if (Mathf.Abs(floor.point.y + eyeUp - spot.y) > 0.6f) continue; // a floor about where the eyes need it
                Vector3 f = floor.point;
                if (Physics.CheckCapsule(f + Vector3.up * 0.45f, f + Vector3.up * (eyeUp - 0.05f), 0.25f, geo, QueryTriggerInteraction.Ignore)) continue;
                // The same flat face, with nothing in front of it, at hand height, at the hip and where the low pose
                // shoots (25 cm above the floor: above a baseboard), so the poses meet the same wall.
                bool flat = true;
                foreach (float up in new[] { eyeUp - 0.35f, eyeUp - 0.8f, 0.25f })
                {
                    Vector3 from = new Vector3(spot.x, f.y + up, spot.z);
                    if (!Physics.Raycast(from, -n, out RaycastHit low, stand + 0.3f, geo, QueryTriggerInteraction.Ignore)
                        || Mathf.Abs(Vector3.Dot(low.point - hit.point, n)) > 0.05f || Vector3.Dot(low.normal, n) < 0.95f) { flat = false; break; }
                }
                if (!flat) continue;
                float score = hit.distance;
                if (score >= best) continue;
                best = score; found = true;
                bestFeet = f; bestN = n; bestPoint = hit.point; bestC = hit.collider;
            }
            if (!found) { hasWall = false; Plugin.Log.LogInfo("[gunwall] place: no flat wall with free floor in front of it within 10 m."); yield break; }

            Vector3 facing = side ? Quaternion.Euler(0f, -90f, 0f) * -bestN : -bestN; // side: the wall on the right
            float yaw = Quaternion.LookRotation(facing).eulerAngles.y;
            hasWall = true; wallAt = bestPoint; wallNormal = bestN; wallName = Name(bestC);
            Dev.TestBench.BackToGame();
            VR.HeadRig.TestYaw = 0f; VR.HeadRig.TestPitch = 0f;
            gm.PlayerUnit.TeleportTo(bestFeet + Vector3.up * (unitUp + 0.02f));
            p.playerCamController.SetRotationAngles(0f, yaw);
            for (int i = 0; i < 4; i++) yield return null;
            // The head is not quite over the unit's point: once more, by what is off.
            PlaceNow();
            float off = Vector3.Dot(VR.HeadRig.HeadWorldPosition - wallAt, wallNormal) - stand;
            if (Mathf.Abs(off) > 0.02f)
            {
                gm.PlayerUnit.TeleportTo(gm.PlayerUnit.transform.position - wallNormal * off);
                for (int i = 0; i < 4; i++) yield return null;
            }
            PlaceNow();
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Plugin.Log.LogInfo($"[gunwall] placed {(side ? "with the wall on the right" : far ? "facing the wall, far" : "facing the wall")}: {wallName}, its face " +
                               $"{Vector3.Dot(head - wallAt, wallNormal) * 100f:0} cm from the head, normal {wallNormal:F2}; player at {gm.PlayerUnit.transform.position:F2}, yaw {yaw:0}.");
        }

        // The fake weapon hand (HandRig.FakeWeaponMove, head's yaw frame), aiming ahead: near the face, at the hip,
        // low near the floor (all clear), or the muzzle 8 cm into the test wall or 45 cm behind its face (blocked).
        private static string Pose(string name)
        {
            EndPin(false); // a pinned enemy is let go, this pose takes over
            PlaceNow();
            if (!(HandRig.Held is Weapon w) || w.BarrelTransform == null) return "no gun in the hand";
            HandRig.FakeHands = true;
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 was = HandRig.FakeWeaponMove;
            Vector3 muzzle0 = w.BarrelPosition - yaw * was; // where the muzzle is with no move (the move only shifts the hand)
            Vector3 move;
            switch (name)
            {
                case "ahead": case "off": move = Vector3.zero; break;
                case "face": move = new Vector3(-0.15f, 0.22f, -0.2f); break;
                case "hip": move = new Vector3(0.05f, -0.55f, -0.2f); break;
                case "low":
                {
                    var gm = StaticInstance<GameManager>.Instance;
                    if (gm == null || !Physics.Raycast(muzzle0 + Vector3.up * 0.2f, Vector3.down, out RaycastHit floor, 3f, gm.geometryLayer.value, QueryTriggerInteraction.Ignore))
                        return "no floor under the gun";
                    move = new Vector3(0f, floor.point.y + 0.25f - muzzle0.y, -0.1f);
                    break;
                }
                case "into": case "through":
                {
                    if (!hasWall) return "no test wall: gunwall place first";
                    float target = name == "into" ? -0.08f : -0.45f;
                    // Along the hand's local axis that goes most into the wall (ahead facing it, right beside it).
                    Vector3[] axes = { Vector3.forward, Vector3.right };
                    Vector3 axis = axes[0];
                    float k = -Vector3.Dot(yaw * axes[0], wallNormal);
                    if (-Vector3.Dot(yaw * axes[1], wallNormal) > k) { axis = axes[1]; k = -Vector3.Dot(yaw * axes[1], wallNormal); }
                    if (k < 0.5f) return "the test wall is not ahead or on the right";
                    float s0 = Vector3.Dot(muzzle0 - wallAt, wallNormal);
                    move = axis * ((s0 - target) / k);
                    break;
                }
                default: throw new Exception("pose ahead|face|hip|low|into|through|off");
            }
            HandRig.FakeWeaponMove = move;
            if (Instance != null) Instance.StartCoroutine(Instance.LogPose(name));
            return $"weapon hand moved by {move:F2}";
        }

        private IEnumerator LogPose(string name)
        {
            for (int i = 0; i < 3; i++) yield return null;
            PlaceNow();
            if (!(HandRig.Held is Weapon w) || w.BarrelTransform == null) yield break;
            Vector3 head = Head(w), muzzle = w.BarrelPosition;
            int mask = Mask(w);
            string line = mask == 0 ? "not checked (no projectile system)"
                : FindBlock(w, SpawnGuess(w), mask, out RaycastHit hit, out _, out int seg, out bool creature)
                    ? $"BLOCKED by {Name(hit.collider)}{(creature ? " (a creature in front of the wall: it takes the shot)" : "")} on the {SegmentName(seg)} line, " +
                      $"{Vector3.Distance(head, hit.point) * 100f:0} cm from the head"
                    : "clear";
            Plugin.Log.LogInfo($"[gunwall] pose {name}: muzzle {Vector3.Distance(head, muzzle) * 100f:0} cm from the head, " +
                               $"{(muzzle.y - head.y) * 100f:0} cm above it{WallSide(muzzle, ",")}; the line from the eyes is {line}.");
        }

        // ---- Creature test ("gunwall pin", after "gunwall place far" and "bench melee"): the nearest living enemy is
        // stood between the head and the test wall, and for 6 s the fake gun is pushed through it, its muzzle 30 cm past
        // the first wall or floor behind it on the line from the head. The shot must hit the enemy, not the wall.
        private static Npc pinned;
        private static float pinUntil, pinHealth;
        private static bool pinActive, pinFroze, pinHandsWere;

        private static string Pin()
        {
            if (!hasWall) return "no test wall: gunwall place far first";
            var gm = StaticInstance<GameManager>.Instance;
            if (gm == null || gm.npcs == null || !(HandRig.Held is Weapon)) return "not in a level with a gun";
            EndPin(false);
            PlaceNow();
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Npc best = null;
            float bd = float.MaxValue;
            foreach (Npc n in gm.npcs)
            {
                // Enemies only, as the game's aim assist picks them (no protected NPC, none on the player's side).
                if (n == null || n.hitmeshCollider == null || n.UnitState != UnitState.Alive || n.IsProtectedNpc || n.IsPlayerFaction) continue;
                float d = (n.transform.position - head).sqrMagnitude;
                if (d < bd) { bd = d; best = n; }
            }
            if (best == null) return "no living enemy in the level (bench melee first)";
            float gap = Vector3.Dot(head - wallAt, wallNormal);
            Vector3 at = head - wallNormal * (gap * 0.55f);
            if (Physics.Raycast(at, Vector3.down, out RaycastHit floor, 3f, gm.geometryLayer.value, QueryTriggerInteraction.Ignore)) at = floor.point;
            try
            {
                if (best.AiAgent != null) best.AiAgent.TeleportTo(at);
                else best.TeleportTo(at);
            }
            catch (Exception) { best.TeleportTo(at); }
            // Its AI paused for the test, where the game allows it (Npc.ToggleBehaviourTree: units that can be
            // deactivated); otherwise it keeps moving and the gun follows it.
            pinFroze = false;
            try
            {
                best.ToggleBehaviourTree(false);
                pinFroze = true; // set before anything else can throw, so the pin's end always wakes it
                best.AiAgent?.StopOnCurrentPosition();
            }
            catch (Exception e) { Plugin.Log.LogInfo($"[gunwall] pin: AI not paused ({e.Message})."); }
            pinned = best;
            pinActive = true;
            pinUntil = Time.time + 6f;
            pinHealth = best.GetCurrentHealth();
            pinHandsWere = HandRig.FakeHands;
            HandRig.FakeHands = true;
            if (Instance != null) Instance.StartCoroutine(Instance.LogPin());
            return $"{best.name} put {gap * 55f:0} cm in front of the head; the gun goes through it for 6 s";
        }

        private void Update()
        {
            if (!pinActive) return;
            if (pinned == null || Time.time > pinUntil || pinned.UnitState != UnitState.Alive || pinned.hitmeshCollider == null) EndPin(true);
            else PinPose();
        }

        // The end of a pin: did the shots reach it? Its AI back on; the fake hands and the gun back as they were
        // (restorePose: not when a new pose takes over).
        private static void EndPin(bool restorePose)
        {
            if (!pinActive) return;
            pinActive = false;
            Npc n = pinned;
            pinned = null;
            if (n == null) Plugin.Log.LogInfo("[gunwall] pin over: the enemy is gone.");
            else
            {
                bool alive = n.UnitState == UnitState.Alive;
                Plugin.Log.LogInfo($"[gunwall] pin over: {n.name} health {pinHealth:0} -> {(alive ? n.GetCurrentHealth().ToString("0") : "dead")}.");
                if (alive && pinFroze)
                    try { n.ActivateBehaviour(); } catch (Exception) { }
            }
            if (restorePose)
            {
                HandRig.FakeWeaponMove = Vector3.zero;
                HandRig.FakeHands = pinHandsWere;
            }
        }
        // The muzzle on the line from the head through the enemy's middle, 30 cm past the first wall or floor behind it.
        private static void PinPose()
        {
            PlaceNow();
            if (!(HandRig.Held is Weapon w) || w.BarrelTransform == null) return;
            Vector3 head = Head(w);
            Vector3 mid = pinned.hitmeshCollider.bounds.center;
            Vector3 u = mid - head;
            if (u.sqrMagnitude < 0.01f) return;
            u.Normalize();
            if (!Cast(mid, mid + u * 5f, Mask(w), w.owner.PlayerScript, false, out RaycastHit beyond, out _)) return;
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 muzzle0 = w.BarrelPosition - yaw * HandRig.FakeWeaponMove;
            HandRig.FakeWeaponMove = Quaternion.Inverse(yaw) * (beyond.point + u * 0.3f - muzzle0);
        }

        private IEnumerator LogPin()
        {
            for (int i = 0; i < 4; i++) yield return null;
            if (pinned == null) { Plugin.Log.LogInfo("[gunwall] pin: the enemy is gone."); yield break; }
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Plugin.Log.LogInfo($"[gunwall] pin: {pinned.name} ({Name(pinned.hitmeshCollider)}), its middle {Vector3.Distance(head, pinned.hitmeshCollider.bounds.center) * 100f:0} cm from the head" +
                               $"{WallSide(pinned.hitmeshCollider.bounds.center, ",")}.");
            yield return LogPose("pin");
        }
    }
}
