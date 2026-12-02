using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Weapons;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Throwables by hand. The flat game throws a grenade, a knife, dynamite... from the camera, along the view, always
    // at the same force, when its throw animation reaches its release frame. In VR the item sits in the weapon hand
    // (HandRig.PlaceInPalm) and the arm throws it:
    //
    // - Fire (R2) closes the hand on it: the game's own charge (its animation, the pin, the sound). Holding the
    //   trigger, the player winds up; letting go throws the item at once, from the palm. While the hand is closed, the
    //   grip (R1) does not draw the blade (players squeeze to hold a grenade).
    // - Direction: the hand's velocity at release. Strength: the hand's speed, as a share of the game's own throw
    //   speed: (hand speed / full)^1.3, capped at 1. Bodies (grenades, dynamite, Molotov, mine): full at
    //   ThrowFullSpeed (5 m/s), so a gentle 2 m/s toss is 30% as fast and lands a few steps away. Projectiles (knives,
    //   snowball...) are made by the game to fly straight and fast (knives 200 m/s) and are thrown with a flick of
    //   the wrist: full at 70% of ThrowFullSpeed, and never under 40% of the game's speed, so a flicked knife still
    //   flies true instead of arcing to the floor with full damage.
    // - The game's jump bonus (x1.75) grows with the strength of the throw (squared): a hard jump throw gets it all,
    //   a gentle toss in the air almost none. The body's horizontal speed is added (running while throwing carries the
    //   item along), without making an item that breaks on hard impacts land faster than it can take.
    // - A small aim assist (ThrowAimAssist) bends the throw toward where the hand points, only when it nearly does
    //   already; it never changes the strength.
    // - Release velocity: the controller's own velocity from SteamVR (its sensors; the palm's is derived with the
    //   angular velocity), else a least-squares slope of the palm's positions over 60 ms windows. Its direction comes
    //   from the motion at the release, or, with the hand slowing or stopped then, from the forward motion just before
    //   (none: the item is kept); its speed is the fastest moment of the last 120 ms within 60 degrees of that
    //   (players let go of the trigger after the peak of their swing). Backswings, rebounds and a raise then a stop
    //   never send the item backward; a deliberate throw over the shoulder still does (rules at Estimate).
    //   Measured in the body's frame and in real metres: walking, turning and the world scale are not mistaken for
    //   arm motion.
    // - Spin: the hand's angular velocity at that moment. A grenade keeps it (or the game's own tumble when the hand
    //   barely turned); a knife (a projectile without physics, drawn along its flight) turns end over end in the air
    //   and still sticks point first.
    // - A hand let go nearly still (under 1 m/s), or opened again at once without a real throw, wastes nothing: the
    //   item stays in the hand and the game's animation goes back to rest. Dropping a live grenade at the player's
    //   feet would punish a hesitation; a real drop is a gentle toss, which works. The same when the game takes the
    //   weapon away mid-charge (a cinematic, a lock, being charmed).
    // - The rest is the game's: ammo and stacks, the charge, damage, sounds, effects, sticking to walls, the wall
    //   check between the eyes and the spawn point. The game's Throw runs; only its spawn point, its velocity and the
    //   spin are changed. After a throw the hand stays empty until the game's throw animation is back at rest, which
    //   keeps the game's pace between two throws.
    internal sealed class Throwing : MonoBehaviour
    {
        public static Throwing Instance { get; private set; }

        private const float MinThrowSpeed = 1.0f;          // m/s at the hand: below, letting go is not a throw
        private const float MinClosed = 0.12f;             // s the hand held the item before letting go...
        private const float QuickThrowSpeed = 2.5f;        // ...unless the hand was already throwing (R2 pressed mid-swing)
        private const float Exponent = 1.3f;               // strength curve: a bit gentler than linear at low speed
        private const float ProjectileFullShare = 0.7f, ProjectileFloor = 0.4f;
        private const float Window = 0.06f, MaxWindow = 0.12f;   // regression windows on positions
        private const float LookBack = 0.12f, Recent = 0.05f, MaxTurn = 60f, DriverSpan = 0.02f;
        private const float KnifeSpinMin = 4f, KnifeSpinMax = 30f;  // rad/s
        private const float BodySpinMin = 3f, BodySpinMax = 20f;    // rad/s
        private const float AssistFrom = 10f, AssistTo = 35f;       // degrees between the throw and the pointing hand
        private const float BreakImpactSq = 140f, DropHeight = 1.5f; // under the 12.2 m/s (150) where a body breaks

        private enum Kind { Unknown, Body, Projectile }
        private enum HandState { Open, Closed, Empty }

        private ThrowableWeapon bound;
        private Kind kind;
        private HandState state;
        private bool wasTrigger, pending, hidden, broken, blockLogged;
        private float boundAt, pressAt, closedAt, emptySince;
        private int restHash;
        private static float lastThrowAt = -10f;
        private static string lastThrowItem;
        private readonly List<Renderer> itemMeshes = new List<Renderer>();
        private string lastSummary = "none yet";

        /// <summary>The weapon hand is closed on a throwable (VirtualGamepad: the grip must not draw the blade).</summary>
        public static bool HandClosed => Instance != null && (object)Instance.bound != null && Instance.state == HandState.Closed;

        /// <summary>The held throwable is in the open hand with its animation at rest (not drawn, charged or thrown): the
        /// hand rig judges its meshes only then. Never before the resting state is known again (a new stack comes in the
        /// middle of the throw animation, and the hand opens after a fixed pause), nor with the game's own throw (broken,
        /// or an item of unknown kind).</summary>
        public static bool HandAtRest
        {
            get
            {
                if (Instance == null || !(HandRig.Held is ThrowableWeapon t) || Instance.broken || Instance.kind == Kind.Unknown) return false;
                return (object)Instance.bound == t && Instance.state == HandState.Open && Instance.restHash != 0 && Instance.AtRest(t.Animator, Time.unscaledTime);
            }
        }

        /// <summary>The held item is a throwable thrown by hand here (known before its first Update binds it).</summary>
        public static bool HoldsThrowable
        {
            get
            {
                if (Instance == null || Instance.broken || !(HandRig.Held is ThrowableWeapon t) || t.owner == null || !t.owner.isPlayer) return false;
                return (object)Instance.bound != t || Instance.kind != Kind.Unknown;
            }
        }

        // Phase changes and the game's trigger, in the log for test runs and recorded headset sessions.
        private static bool Verbose => Dev.TestMode.Active || VRConfig.RecordSessions.Value;

        private void SetState(HandState to, string why)
        {
            if (Verbose && to != state) Plugin.Log.LogInfo($"[throw] hand {state} -> {to}: {why}.");
            state = to;
        }

        // ---- Patches

        public static void Patch(Harmony h)
        {
            PatchOne(h, AccessTools.Method(typeof(ThrowableWeapon), "Update"), nameof(DriveFromGame), null,
                "throwables keep the game's throw (from the head)");
            PatchOne(h, AccessTools.Method(typeof(Weapon), nameof(Weapon.HandleShootingUpdate)), nameof(NoGunShot), null,
                "a throwable could be fired like a gun");
            PatchOne(h, AccessTools.Method(typeof(ProjectileSystem), nameof(ProjectileSystem.StartProjectile)), nameof(StartVelocity), nameof(StartCaught),
                "thrown knives may leave along the head");
            PatchOne(h, AccessTools.Method(typeof(ProjectileSystem), "Update"), null, nameof(SpinKnives), "knives fly without spin");
            PatchOne(h, AccessTools.Method(typeof(ProjectileSystem), "DeactivateProjectile"), nameof(KnifeStops), null, "spun knives may stick sideways");
            PatchOne(h, AccessTools.Method(typeof(Unit), nameof(Unit.Spawn)), null, nameof(BodySpawned), "thrown grenades are found another way");
        }

        // One failed patch must not stop the mod from starting.
        private static void PatchOne(Harmony h, MethodInfo m, string prefix, string postfix, string otherwise)
        {
            if (m == null) { Plugin.Log.LogWarning($"[throw] patch target missing: {otherwise}."); return; }
            try
            {
                h.Patch(m, prefix: prefix == null ? null : new HarmonyMethod(typeof(Throwing), prefix),
                           postfix: postfix == null ? null : new HarmonyMethod(typeof(Throwing), postfix));
            }
            catch (Exception e) { Plugin.Log.LogWarning($"[throw] patch on {m.DeclaringType?.Name}.{m.Name} failed ({e.Message}): {otherwise}."); }
        }

        // The game's own per-frame throwable logic (charge on press, throw on release) is replaced for the player's
        // throwables in VR; the trigger state it reads (bIsTriggerActive) still comes from the game, with its locks.
        private static bool DriveFromGame(ThrowableWeapon __instance)
        {
            if (Instance == null || !VR.XRBoot.Active) return true;
            try { return !Instance.Drive(__instance); }
            catch (Exception e)
            {
                // Not the game's Update this frame either: with the trigger flag as it is, it would charge again and
                // its animation would throw a second item from the head. From the next frame on, the game's own.
                Instance.Fail(e);
                __instance.WasTriggerActive = __instance.bIsTriggerActive;
                return false;
            }
        }

        // Throwables inherit the guns' shooting update (Weapon.LateUpdate). The game keeps it idle through
        // bWasTriggerActive, set in the ThrowableWeapon.Update replaced here (Drive sets it too); should the press land
        // between the two in a frame, a throwable handled here still never takes the gun path (it would spend an item
        // and start the fire-rate cooldown, as in the first null-headset run).
        private static bool NoGunShot(Weapon __instance)
        {
            if (!(__instance is ThrowableWeapon t) || Instance == null || Instance.broken || !VR.XRBoot.Active) return true;
            if ((object)Instance.bound != t || Instance.kind == Kind.Unknown) return true;
            if (t.bIsTriggerActive && !t.bWasTriggerActive && Verbose)
                Plugin.Log.LogInfo("[throw] the gun shot path would have fired the throwable (press after its Update): blocked.");
            t.bWasTriggerActive = t.bIsTriggerActive;
            return false;
        }

        // During a VR throw of a projectile: the velocity the game would give it is replaced, and the projectile and
        // its visual (the knife) are noted for the spin.
        private static bool throwing, overrideProjectile;
        private static Vector3 projectileVelocity, projectileFrom;
        private static bool projectileStarted;
        private static ProjectileSystem.ID projectileId;
        private static Transform projectileVisual;
        private static Breakable spawned;

        private static void StartVelocity(ref ProjectileRay projState)
        {
            if (!throwing || !overrideProjectile) return;
            projState.velocity = projectileVelocity;
            projectileFrom = projState.barrelPosition; // the spawn point after the game's wall check
            // The game's first hit test reaches back half the eye-to-barrel distance, along the flight: in the flat
            // game that is the line the wall check cleared, in VR it would be behind the swinging hand.
            projState.barrelLengthOffset = 0f;
        }

        private static void StartCaught(ProjectileSystem __instance, ProjectileSystem.ID __result)
        {
            if (!throwing || !overrideProjectile) return;
            projectileStarted = true;
            projectileId = __result;
            var visuals = __instance._customVisuals;
            var map = __instance._customVisualMappings;
            projectileVisual = visuals.Count > 0 && map[map.Count - 1] == __result.index ? visuals[visuals.Count - 1] : null;
        }

        private static void BodySpawned(Unit __instance)
        {
            if (throwing && __instance is Breakable b) spawned = b;
        }

        // ---- Knives in flight: the game draws them along their velocity; ours also turn end over end.

        private struct Spinner
        {
            public Transform Visual;
            public short Index;
            public Vector3 Axis;       // in the knife's flight frame (forward along the velocity)
            public float Rate, Start;  // degrees per second; game time
            public Quaternion LastBase;
            public bool Applied;
        }
        private static readonly List<Spinner> spinners = new List<Spinner>();

        private static void SpinKnives(ProjectileSystem __instance)
        {
            if (spinners.Count == 0 || !__instance._projectiles.IsCreated) return;
            var visuals = __instance._customVisuals;
            var map = __instance._customVisualMappings;
            for (int i = spinners.Count - 1; i >= 0; i--)
            {
                var s = spinners[i];
                int j = s.Visual != null ? visuals.IndexOf(s.Visual) : -1;
                if (j < 0 || map[j] != s.Index) { spinners.RemoveAt(i); continue; }
                var ray = __instance._projectiles[s.Index];
                Vector3 v = ray.velocity;
                if (ray.dyingStartTime > 0f || v.sqrMagnitude <= 1e-8f)
                {
                    // It hit something (the game keeps it 0.15 s, still with its velocity) or stopped: point first,
                    // along its last flight.
                    if (s.Applied) s.Visual.localRotation = s.LastBase;
                    continue;
                }
                Quaternion along = s.Visual.localRotation; // just set by the game: along the velocity
                s.Visual.localRotation = along * Quaternion.AngleAxis(s.Rate * (Time.time - s.Start), s.Axis);
                s.LastBase = along;
                s.Applied = true;
                spinners[i] = s;
            }
        }

        private static void KnifeStops(ProjectileSystem.ID id)
        {
            for (int i = spinners.Count - 1; i >= 0; i--)
            {
                if (spinners[i].Index != id.index) continue;
                var s = spinners[i];
                if (s.Visual != null && s.Applied) s.Visual.localRotation = s.LastBase; // a stuck knife: point in the wall
                spinners.RemoveAt(i);
            }
        }

        // ---- Setup

        private void Awake()
        {
            Instance = this;
            // A level change clears the game's projectiles without their usual end: the knives tracked here go too.
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, mode) => spinners.Clear();
            Dev.DevCommands.Register("throw", a =>
            {
                if (a.Length == 0 || a[0] == "info") return Info();
                if (a[0] == "list") return ListThrowables();
                if (a[0] == "sim" && a.Length >= 4)
                {
                    var v = new Vector3(Num(a[1]), Num(a[2]), Num(a[3]));
                    float flick = a.Length > 4 ? Num(a[4]) : 0f, hold = a.Length > 5 ? Num(a[5]) : 0.5f, back = a.Length > 6 ? Num(a[6]) : 0f;
                    float stop = a.Length > 7 ? Num(a[7]) : 0f, rebound = a.Length > 8 ? Num(a[8]) : 0f;
                    float forward = a.Length > 9 ? Num(a[9]) : SimMove;
                    StartSimulation(v, flick, hold, back, stop, rebound, forward);
                    return $"simulated throw: trigger held {hold:0.00} s{(back > 0f ? $", a backswing at {back:0.0} m/s for {SimBack:0.00} s" : "")}, " +
                           $"then the weapon hand moves at {v} m/s (head's yaw frame) for {simMove:0.00} s, turning {flick:0} degrees/s" +
                           $"{(stop > 0f ? $", stops{(rebound > 0f ? $" (a rebound at {rebound:0.0} m/s for {Mathf.Min(SimRebound, stop):0.00} s)" : "")} and stays still {stop:0.00} s" : "")}, " +
                           "and lets go";
                }
                throw new Exception("throw [info] | throw list | throw sim <vx> <vy> <vz> [flick degrees/s] [hold s] [backswing m/s] [stop s] [rebound m/s] [swing s]");
            });
        }

        private static float Num(string s) => float.Parse(s, System.Globalization.CultureInfo.InvariantCulture);

        private void Update()
        {
            if ((object)bound == null) return;
            var em = StaticInstance<GameManager>.Instance?.PlayerScript?.equipmentManager;
            Holdable current = em != null ? em.CurrentHoldable : null;
            if (bound == null || !bound.isActiveAndEnabled || current != bound) Unbind();
        }

        private void Bind(ThrowableWeapon w)
        {
            Unbind();
            bound = w;
            boundAt = Time.unscaledTime;
            state = HandState.Open;
            pending = false;
            restHash = 0;
            wasTrigger = w.bIsTriggerActive; // a trigger already held when the item came does not close the hand
            kind = w.BarrelTransform == null ? Kind.Unknown
                 : w.prefabToThrow != null ? Kind.Body
                 : Kind.Projectile; // with or without its own visual (the burner phone, the money stack)

            // The item's own renderers (meshes, a fuse, sparks; not its gloves, arms and helper capsules, which the
            // hand rig handles): hidden while the hand is empty after a throw.
            itemMeshes.Clear();
            foreach (var r in w.GetComponentsInChildren<Renderer>(true))
                if (r.name != "Hand.L" && r.name != "Hand.R" && !r.name.StartsWith("Arm.") && !r.name.StartsWith("Capsule") && !HandRig.Hidden.Contains(r))
                    itemMeshes.Add(r);

            // A new stack of the same item, brought in by the game during a throw: empty until the animation rests.
            if (Time.unscaledTime - lastThrowAt < 1.5f && Name(w) == lastThrowItem)
            {
                state = HandState.Empty;
                emptySince = lastThrowAt;
                Hide(true);
            }
            Plugin.Log.LogInfo($"[throw] in hand: {Name(w)}, {KindText()}, {w.iAmmoCurrent} in this stack, {itemMeshes.Count} renderer(s)" +
                               $"{(state == HandState.Empty ? ", the next stack, empty hand until the throw animation ends" : "")}; {GameThrowText(w)}.");
        }

        private void Unbind()
        {
            Hide(false);
            itemMeshes.Clear();
            bound = null;
            state = HandState.Open;
            pending = false;
        }

        private void Hide(bool on)
        {
            if (hidden == on) return;
            hidden = on;
            foreach (var r in itemMeshes)
            {
                if (!on) { HandRig.Hidden.Remove(r); continue; } // shown again before rendering (ComfortPatches)
                if (r == null) continue;
                HandRig.Hidden.Add(r);
                r.enabled = false;
            }
        }

        private void Fail(Exception e)
        {
            broken = true;
            throwing = false;
            overrideProjectile = false;
            Hide(false);
            if ((object)bound != null && bound != null)
            {
                // The game's own Update takes over: nothing half-done may throw again or stay charged.
                bound.ignoreThrowing = true;
                bound.isCharged = false;
                if (bound.Animator != null) bound.Animator.SetBool("Charge", false);
            }
            Plugin.Log.LogError("[throw] throwing by hand is off until the game restarts (the game's own throw is back): " + e);
        }

        // ---- Per frame, from the held throwable's Update

        /// <summary>Runs the VR throw for the player's throwable; false lets the game's own Update run.</summary>
        private bool Drive(ThrowableWeapon w)
        {
            if (broken || w.owner == null || !w.owner.isPlayer) return false;
            if (w != bound) Bind(w);
            if (kind == Kind.Unknown) return false; // a kind of throw this does not know: the game's own

            float now = Time.unscaledTime;
            var gm = StaticInstance<GameManager>.Instance;
            bool running = gm != null && gm.gameState == GameState.Running;
            string locked = Locked(gm, w);
            bool trigger = w.bIsTriggerActive; // the game's Fire, with its own locks (menus, cinematics, weapon lock)
            Animator anim = w.Animator;
            LearnRest(anim, now);
            if (trigger != wasTrigger && Verbose)
                Plugin.Log.LogInfo($"[throw] game trigger {(trigger ? "down" : "up")}: hand {state}, weapon cooldown {w.bIsOnCooldown}, " +
                                   $"item at rest {AtRest(anim, now)}, game running {running}, locked {locked ?? "no"}" +
                                   (state == HandState.Closed ? $", closed for {now - closedAt:0.00} s" : "") + ".");

            if (state != HandState.Closed)
            {
                if (trigger && !wasTrigger) { pending = true; pressAt = now; blockLogged = false; }
                if (!trigger) pending = false;
            }
            switch (state)
            {
                case HandState.Empty:
                    if (ReadyAgain(anim, now))
                    {
                        SetState(HandState.Open, $"the next one is in the hand, {now - emptySince:0.00} s after the throw");
                        Hide(false);
                    }
                    break;
                case HandState.Open:
                    if (!pending) break;
                    // As the game's own Update: the charge starts on the press (its animation follows the draw if the
                    // item is still being drawn). The pace between throws is kept by the empty hand above.
                    if (running && locked == null && !w.bIsOnCooldown) Close(w, now, AtRest(anim, now) ? "at rest" : "still moving");
                    else if (!blockLogged && Verbose)
                    {
                        blockLogged = true;
                        Plugin.Log.LogInfo($"[throw] the press waits: game running {running}, locked {locked ?? "no"}, weapon cooldown {w.bIsOnCooldown}.");
                    }
                    break;
                case HandState.Closed:
                    // The game taking the weapon away (it releases the trigger itself) is not the player's throw.
                    if (!running) Cancel(w, "the game stopped");
                    else if (locked != null) Cancel(w, locked);
                    else if (!trigger) Release(w, now);
                    break;
            }
            wasTrigger = trigger;
            // What the game's own Update does for its throwables: without it, the weapon's LateUpdate
            // (HandleShootingUpdate, inherited from guns) takes the press for a gun shot.
            w.bWasTriggerActive = trigger;
            return true;
        }

        // The game's reasons to take the weapon away: a weapon lock, the controller locked (cinematics, dialogues),
        // shooting prevented (charmed, the car).
        private static string Locked(GameManager gm, ThrowableWeapon w)
        {
            if (gm == null) return null;
            if (gm.HasLock(GameManager.PlayerLocks.Weapon)) return "the game locked the weapon";
            if (gm.PlayerControllerLocked) return "the game locked the player";
            var em = w.owner != null && w.owner.PlayerScript != null ? w.owner.PlayerScript.equipmentManager : null;
            if (em != null && em.shootingPrevented) return "the game prevents shooting";
            return null;
        }

        // The animator's resting state (its looping idle), learnt while the hand is open, so the empty hand knows
        // when the game's throw animation is over.
        private void LearnRest(Animator anim, float now)
        {
            if (anim == null || !anim.isActiveAndEnabled || state == HandState.Closed) return;
            if (state == HandState.Empty && now - emptySince < 0.25f) return; // still leaving the charge pose
            if (anim.IsInTransition(0)) return;
            var st = anim.GetCurrentAnimatorStateInfo(0);
            if (st.loop) restHash = st.fullPathHash;
        }

        private bool AtRest(Animator anim, float now)
        {
            if (anim == null || !anim.isActiveAndEnabled) return now - boundAt >= 0.3f;
            if (anim.IsInTransition(0)) return false;
            if (restHash == 0) return now - boundAt >= 0.6f;
            return anim.GetCurrentAnimatorStateInfo(0).fullPathHash == restHash;
        }

        private bool ReadyAgain(Animator anim, float now)
        {
            float t = now - emptySince;
            if (restHash == 0) return t >= 0.7f; // no resting state known: a fixed pause instead
            return (t >= 0.25f && AtRest(anim, now)) || t >= 1.8f;
        }

        private void Close(ThrowableWeapon w, float now, string how)
        {
            w.ChargeThrow(); // the game's charge: its animation (pin, cock sound) and IsCharged
            SetState(HandState.Closed, $"the hand closes on {Name(w)} ({how}, {now - pressAt:0.00} s after the press)");
            closedAt = now;
            pending = false;
            SteamVRInput.Haptic(VRConfig.LeftHanded, 0.025f, 0.3f, 140f);
        }

        private void Cancel(ThrowableWeapon w, string why)
        {
            w.isCharged = false;
            var anim = w.Animator;
            if (anim != null)
            {
                anim.SetBool("Charge", false);
                if (restHash != 0) anim.Play(restHash, 0, 0f); // straight back to rest, without the throw motion
            }
            w.ignoreThrowing = true; // should the animation still reach its release frame, nothing leaves
            SetState(HandState.Open, "kept: " + why);
            pending = false;
            SteamVRInput.Haptic(VRConfig.LeftHanded, 0.02f, 0.15f, 60f);
            lastSummary = $"{Name(w)} kept in the hand: {why}";
            Plugin.Log.LogInfo("[throw] " + lastSummary + ".");
        }

        private void Release(ThrowableWeapon w, float now)
        {
            bool measured = Estimate(out var est);
            if (!measured) { Cancel(w, "no hand motion measured"); return; }
            float held = now - closedAt;
            // A quick close and open is a tap, not a throw; but R2 pressed during the swing still throws.
            if (held < MinClosed && est.Speed < QuickThrowSpeed)
            {
                Cancel(w, $"let go {held:0.00} s after closing the hand ({est.Speed:0.00} m/s)");
                return;
            }
            if (est.Speed < MinThrowSpeed) { Cancel(w, $"hand nearly still ({est.Speed:0.00} m/s){(est.Note != null ? "; " + est.Note : "")}"); return; }
            Throw(w, est, now);
        }

        // ---- The throw

        /// <summary>The share of the game's throw speed for this hand speed (m/s).</summary>
        private float Strength(float handSpeed)
        {
            float full = Mathf.Clamp(VRConfig.ThrowFullSpeed.Value, 2.5f, 9f);
            if (kind != Kind.Projectile) return Mathf.Clamp01(Mathf.Pow(handSpeed / full, Exponent));
            float share = Mathf.Clamp01(Mathf.Pow(handSpeed / (full * ProjectileFullShare), Exponent));
            return Mathf.Max(ProjectileFloor, share);
        }

        private static Vector3 BodyVelocity(Player p)
        {
            try
            {
                Vector3 v = p != null && p.movement != null ? p.movement.GetVelocity() : Vector3.zero;
                return new Vector3(v.x, 0f, v.z);
            }
            catch { return Vector3.zero; }
        }

        private void Throw(ThrowableWeapon w, ReleaseEstimate est, float now)
        {
            bool lh = VRConfig.LeftHanded;
            var gm = StaticInstance<GameManager>.Instance;
            Player p = w.owner.PlayerScript;
            // The head and the item where they are this frame (the game's own update comes before the hand rig's).
            VR.HeadRig.Instance?.RefreshPlayerPose();
            HandRig.Instance?.Place();

            Transform barrel = w.BarrelTransform;
            Vector3 spawn = HandRig.WeaponPalm(out Vector3 palm, out _, out _, out _) ? palm : barrel.position;
            Quaternion toWorld = VR.HeadRig.AnchorYaw;
            Vector3 dir = (toWorld * est.V).normalized;
            float assistDeg = 0f;
            if (HandRig.ControllerPose(lh, out _, out Quaternion cRot))
            {
                Vector3 point = cRot * Quaternion.Euler(VRConfig.GripPitch.Value, 0f, 0f) * Vector3.forward;
                float off = Vector3.Angle(dir, point);
                float k = Mathf.Clamp01(VRConfig.ThrowAimAssist.Value) * (1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(AssistFrom, AssistTo, off)));
                if (k > 0f)
                {
                    Vector3 bent = Vector3.Slerp(dir, point, k).normalized;
                    assistDeg = Vector3.Angle(dir, bent);
                    dir = bent;
                }
            }
            float fraction = Strength(est.Speed);
            Vector3 body = BodyVelocity(p);
            Vector3 spin = toWorld * est.W;
            int stackBefore = w.iAmmoCurrent;

            w.InitiateThrow(); // the game's release: the force of the moment (x1.75 while jumping), the charge let go
            float force = w.throwForceAtInitiate;
            float baseForce = w.throwForce > 1e-4f ? w.throwForce : force;
            // The game's jump bonus, given in proportion to how hard the throw is (all of it for a full throw).
            float jump = Mathf.Max(1f, force / Mathf.Max(1e-4f, baseForce));
            float bonus = 1f + (jump - 1f) * fraction * fraction;
            float lift = Mathf.Sqrt(1f + w.throwDirectionMod * w.throwDirectionMod); // the game aims a little up
            float savedTorque = w.throwTorque;
            Vector3 barrelLocal = barrel.localPosition;
            float gameSpeed = 0f;
            Vector3 velocity = Vector3.zero;
            bool handSpin = false;

            overrideProjectile = kind == Kind.Projectile;
            if (kind == Kind.Projectile)
            {
                gameSpeed = baseForce * lift / Mathf.Max(1e-4f, w.throwMass);
                velocity = dir * (fraction * gameSpeed * bonus) + body;
                projectileVelocity = velocity;
                w.throwForceAtInitiate = velocity.magnitude * w.throwMass; // the right speed even without the start patch
            }
            else
            {
                handSpin = spin.magnitude >= BodySpinMin;
                if (handSpin) w.throwTorque = 0f; // the hand's spin instead of the game's tumble
                w.throwForceAtInitiate = 0f;      // no push from the game: the velocity is set on the thrown body below
            }

            spawn = OnOurSide(p, spawn);
            Transform effects = gm != null ? gm.effectRoot : null;
            int before = effects != null ? effects.childCount : 0;
            throwing = true;
            spawned = null;
            projectileStarted = false;
            projectileVisual = null;
            projectileFrom = spawn;
            try
            {
                barrel.position = spawn; // the game spawns at its barrel (pulled back toward the eyes if a wall is in between)
                w.Throw();
            }
            finally
            {
                throwing = false;
                overrideProjectile = false;
                if (barrel != null) barrel.localPosition = barrelLocal;
                w.throwTorque = savedTorque;
                w.throwForceAtInitiate = force;
                w.ignoreThrowing = true; // the animation's own release frame comes later: it must not throw a second one
            }

            // The item has left: from here on nothing may hand the frame back to the game's own throw.
            lastThrowAt = now;
            lastThrowItem = Name(w);
            state = HandState.Empty;
            emptySince = now;
            pending = false;
            try
            {
                Vector3 from = projectileFrom;
                string spinText = "none";
                if (kind == Kind.Body)
                {
                    if (spawned == null) spawned = FindSpawned(effects, before);
                    Rigidbody rb = spawned != null ? spawned.Rigidbody : null;
                    if (rb != null)
                    {
                        gameSpeed = baseForce * lift / Mathf.Max(1e-4f, rb.mass);
                        velocity = dir * (fraction * gameSpeed * bonus) + body;
                        // A body that breaks on hard impacts (Breakable.OnCollisionEnter: over 12.2 m/s) must not land
                        // harder than that from the running speed alone (gravity adds 2gh when it falls from the
                        // hand), unless the game's own throw is already faster.
                        if (spawned.TakeDamageOnCollision && !spawned.isInvulnerable)
                        {
                            float g = Mathf.Abs(Physics.gravity.y);
                            float safe = Mathf.Sqrt(Mathf.Max(25f, BreakImpactSq - 2f * g * DropHeight));
                            velocity = Vector3.ClampMagnitude(velocity, Mathf.Max(gameSpeed * bonus, safe));
                        }
                        rb.linearVelocity = velocity;
                        if (handSpin) rb.angularVelocity = Vector3.ClampMagnitude(spin, BodySpinMax);
                        spinText = handSpin ? $"{Mathf.Min(spin.magnitude, BodySpinMax):0.0} rad/s about {spin.normalized:F2} (hand)" : "the game's tumble";
                        from = spawned.transform.position;
                        IgnorePlayer(spawned, p);
                    }
                    else Plugin.Log.LogWarning("[throw] the thrown body was not found: it drops from the hand without speed.");
                }
                else if (projectileStarted && projectileVisual != null && spin.magnitude >= KnifeSpinMin)
                {
                    float rate = Mathf.Min(spin.magnitude, KnifeSpinMax);
                    Vector3 v0 = velocity.normalized;
                    Quaternion along = Quaternion.LookRotation(v0, Mathf.Abs(Vector3.Dot(v0, Vector3.up)) < 0.999f ? Vector3.up : Vector3.forward);
                    spinners.Add(new Spinner
                    {
                        Visual = projectileVisual, Index = projectileId.index, Axis = Quaternion.Inverse(along) * spin.normalized,
                        Rate = rate * Mathf.Rad2Deg, Start = Time.time
                    });
                    spinText = $"{rate:0.0} rad/s about {spin.normalized:F2} (end over end in flight)";
                }
                int stackAfter = w.iAmmoCurrent;

                BindReplacement(w);
                if (Verbose) Plugin.Log.LogInfo($"[throw] hand Closed -> Empty: let go {now - closedAt:0.00} s after closing.");
                Hide(true);
                SteamVRInput.Haptic(lh, 0.03f + 0.09f * fraction, 0.25f + 0.7f * fraction, 80f + 100f * fraction);

                lastSummary = $"{Name(w)}: hand {est.Speed:0.00} m/s ({est.Source}, {est.Samples} samples, {est.PeakAge * 1000f:0} ms before release" +
                              $"{(est.Turned > 0 ? $", {est.Turned} faster moment(s) going another way ignored" : "")}" +
                              $"{(est.Note != null ? "; " + est.Note : "")}) -> {fraction * 100f:0}% of the game's " +
                              $"{gameSpeed:0.0} m/s{(bonus > 1.01f ? $" x{bonus:0.00} jump" : "")}, body +{body.magnitude:0.00} m/s, assist {assistDeg:0.0} degrees; " +
                              $"from {from:F2}, velocity {velocity:F2}, speed {velocity.magnitude:0.0} m/s, spin {spinText}; stack {stackBefore} -> {stackAfter}";
                Plugin.Log.LogInfo("[throw] " + lastSummary + ".");
            }
            catch (Exception e) { Plugin.Log.LogWarning("[throw] after the throw: " + e); }
        }

        // The last of a stack thrown, the game brings the next stack of the same item in at once: bound (and hidden)
        // now, not at its first Update, which comes a frame later.
        private void BindReplacement(ThrowableWeapon thrown)
        {
            var em = StaticInstance<GameManager>.Instance?.PlayerScript?.equipmentManager;
            if (em != null && em.CurrentHoldable is ThrowableWeapon next && next != thrown && Name(next) == Name(thrown)) Bind(next);
        }

        private static Breakable FindSpawned(Transform root, int before)
        {
            if (root == null) return null;
            for (int i = root.childCount - 1; i >= before && i >= 0; i--)
            {
                var b = root.GetChild(i).GetComponent<Breakable>();
                if (b != null) return b;
            }
            return null;
        }

        // The hand can reach through a thin wall or a door: the throw then starts on the player's side of it, as far
        // back as the game's own check would put it (its 0.3 m sphere from the eye, which misses a wall that sphere
        // already touches). Seen from the body's own eye, inside its capsule and never in a wall.
        private const float WallBack = 0.3f;
        private static readonly RaycastHit[] wallHits = new RaycastHit[16];

        private static Vector3 OnOurSide(Player p, Vector3 spawn)
        {
            var ps = StaticInstance<ProjectileSystem>.Instance;
            if (p == null || p.cameraControls == null || ps == null) return spawn;
            Vector3 from = p.cameraControls.position;
            Vector3 d = spawn - from;
            float len = d.magnitude;
            if (len < 1e-3f) return spawn;
            d /= len;
            int n = Physics.RaycastNonAlloc(from, d, wallHits, len, ps.collisionLayers, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            string what = null;
            for (int i = 0; i < n; i++)
            {
                var c = wallHits[i].collider;
                if (c == null || wallHits[i].distance >= best || c.transform.IsChildOf(p.transform)
                    || (p.weaponsRoot != null && c.transform.IsChildOf(p.weaponsRoot))) continue;
                best = wallHits[i].distance;
                what = c.name;
            }
            if (what == null) return spawn;
            Vector3 back = from + d * Mathf.Max(0f, best - WallBack);
            Plugin.Log.LogInfo($"[throw] the hand is through {what}: the throw starts {Vector3.Distance(back, spawn) * 100f:0} cm back, on the player's side.");
            return back;
        }

        // The palm can be inside the body's capsule (an underhand toss by the hip): the thrown body ignores the player
        // for a moment instead of being shoved out sideways.
        private void IgnorePlayer(Breakable thrown, Player p)
        {
            if (p == null) return;
            var mineCols = thrown.GetComponentsInChildren<Collider>();
            var own = new List<Collider>();
            foreach (var c in p.GetComponentsInChildren<Collider>()) if (!c.isTrigger) own.Add(c);
            if (p.weaponsRoot != null && !p.weaponsRoot.IsChildOf(p.transform))
                foreach (var c in p.weaponsRoot.GetComponentsInChildren<Collider>()) if (!c.isTrigger) own.Add(c);
            if (mineCols.Length == 0 || own.Count == 0) return;
            foreach (var a in mineCols) foreach (var b in own) Physics.IgnoreCollision(a, b, true);
            StartCoroutine(RestoreCollisions(mineCols, own, 0.3f));
        }

        private static IEnumerator RestoreCollisions(Collider[] a, List<Collider> b, float after)
        {
            yield return new WaitForSeconds(after);
            foreach (var x in a) foreach (var y in b) if (x != null && y != null) Physics.IgnoreCollision(x, y, false);
        }

        // ---- The weapon hand's motion, sampled once a frame before the game's code runs (VirtualGamepad.Feed)

        private struct HandSample
        {
            public float T;
            public Vector3 P;      // the palm, body frame, real metres
            public Quaternion R;   // the controller, body frame
            public bool HasV;      // the controller's own velocities (SteamVR), for the palm, body frame
            public Vector3 V, W;
        }
        private const int Cap = 64;
        private readonly HandSample[] ring = new HandSample[Cap];
        private int count, newest = -1, sampledFrame = -1;

        private HandSample At(int age) => ring[(newest - age + Cap) % Cap]; // age 0: this frame

        public static void Sample() => Instance?.TakeSample();

        private void TakeSample()
        {
            if (sampledFrame == Time.frameCount) return;
            sampledFrame = Time.frameCount;
            StepSimulation();
            bool lh = VRConfig.LeftHanded;
            if (!VR.HeadRig.HasPose || !HandRig.WeaponPalm(out Vector3 palm, out _, out _, out _)
                || !HandRig.ControllerPose(lh, out Vector3 cPos, out Quaternion rot))
            {
                count = 0;
                return;
            }
            // The body's frame (it moves and turns with the player), in real metres: only the arm's own motion is left.
            float scale = Mathf.Max(0.1f, VRConfig.WorldScale.Value);
            Quaternion toBody = Quaternion.Inverse(VR.HeadRig.AnchorYaw);
            Vector3 anchor = VR.HeadRig.AnchorPosition;
            var s = new HandSample { T = Time.unscaledTime, P = toBody * (palm - anchor) * scale, R = toBody * rot };
            var h = lh ? SteamVRInput.LeftHand : SteamVRInput.RightHand;
            if (h.Valid && h.HasVelocity)
            {
                // SteamVR's own estimate (the controller's sensors), turned into the body's frame; the palm moves with
                // the controller plus the turn around it.
                VR.HeadRig.TrackingToWorld(Vector3.zero, Quaternion.identity, out _, out Quaternion trackingToWorld);
                Quaternion tb = toBody * trackingToWorld;
                Vector3 c = toBody * (cPos - anchor) * scale;
                s.W = tb * h.AngularVelocity;
                s.V = tb * h.Velocity + Vector3.Cross(s.W, s.P - c);
                s.HasV = true;
            }
            if (count > 0)
            {
                HandSample last = At(0);
                float dt = s.T - last.T;
                if (dt <= 1e-5f) return;
                if ((s.P - last.P).magnitude / dt > 30f) count = 0; // a jump (recentre, tracking lost and found): start again
            }
            newest = (newest + 1) % Cap;
            ring[newest] = s;
            if (count < Cap) count++;
        }

        private struct ReleaseEstimate
        {
            public Vector3 V, W;   // body frame: m/s, rad/s
            public float Speed, PeakAge;
            public int Samples, Turned;
            public string Source, Note;
        }

        private struct Moment { public Vector3 V, W; public float Age; public int Samples; public bool Driver; }
        private readonly Moment[] moments = new Moment[Cap];

        // The hand's velocity at one moment: SteamVR's own (averaged over 20 ms around it), or a least-squares slope of
        // the palm's positions over the 60 ms before it (at least 3 samples, up to 120 ms when frames are slow), with
        // the turn across that window as the spin.
        private bool MomentAt(int e, out Moment m)
        {
            m = default;
            HandSample end = At(e);
            if (end.HasV)
            {
                Vector3 v = Vector3.zero, w = Vector3.zero;
                int k = 0;
                for (int i = Mathf.Max(0, e - 4); i < count && i <= e + 4; i++)
                {
                    HandSample s = At(i);
                    if (!s.HasV || Mathf.Abs(s.T - end.T) > DriverSpan) continue;
                    v += s.V; w += s.W; k++;
                }
                m = new Moment { V = v / k, W = w / k, Samples = k, Driver = true };
                return true;
            }
            int last = e;
            while (last + 1 < count)
            {
                float span = end.T - At(last + 1).T;
                if (span > MaxWindow || (span > Window && last - e + 1 >= 3)) break;
                last++;
            }
            int n = last - e + 1;
            if (n < 2) return false;
            float tm = 0f; Vector3 pm = Vector3.zero;
            for (int i = e; i <= last; i++) { tm += At(i).T; pm += At(i).P; }
            tm /= n; pm /= n;
            float den = 0f; Vector3 num = Vector3.zero;
            for (int i = e; i <= last; i++) { float dt = At(i).T - tm; den += dt * dt; num += dt * (At(i).P - pm); }
            if (den < 1e-9f) return false;
            HandSample first = At(last);
            float span2 = end.T - first.T;
            (end.R * Quaternion.Inverse(first.R)).ToAngleAxis(out float angle, out Vector3 axis);
            if (angle > 180f) angle -= 360f;
            bool finite = !float.IsNaN(axis.x) && !float.IsInfinity(axis.x) && axis.sqrMagnitude > 1e-6f;
            Vector3 spin = span2 > 1e-4f && finite && Mathf.Abs(angle) > 0.01f ? axis.normalized * (angle * Mathf.Deg2Rad / span2) : Vector3.zero;
            m = new Moment { V = num / den, W = spin, Samples = n };
            return true;
        }

        // The release velocity, by four rules. Words: forward = a moment whose horizontal part along the head's flat
        // forward is at least 30% of its speed (a mostly vertical raise is not forward; an overhand throw angled down
        // and a lob are); backward = more than about 107 degrees from that forward, on the ground plane; latest = the
        // motion at the release itself (SteamVR's velocity now, or the last 60 ms of palm positions); recent = the
        // moments of the last 50 ms; window = the last 120 ms.
        // 1. Latest at 1 m/s or more: the throw goes along latest. Follow-through or rebound: if latest is not forward
        //    (the arm dropping or crossing the body after the throw, or bouncing back) and a forward moment of the
        //    window is faster than latest / 0.7, along that forward moment (a late release must not throw into the
        //    floor; a deliberate sideways, downward or backward throw is the fastest motion itself, so it stays).
        // 2. Latest under 1 m/s (the hand slowing or stopped at the release): along the fastest forward recent moment
        //    of 1 m/s or more (a gentle toss let go as the hand slows); else along the fastest forward moment of the
        //    window of 2.5 m/s or more (a punch, a stop, a late release); else no throw: the item is kept (the top of a
        //    wind-up, a raise then a stop, a slow move).
        // 3. The thrown velocity is the fastest moment of the window within 60 degrees of that direction (players let
        //    go after the peak); with a forward direction, never a backward moment.
        // 4. So a throw goes backward (over the shoulder) only by rule 1: the hand still moving backward at the release
        //    and no stronger forward motion just before.
        private bool Estimate(out ReleaseEstimate r)
        {
            r = default;
            if (count < 2) return false;
            float now = At(0).T;
            int n = 0;
            for (int e = 0; e < count; e++)
            {
                float age = now - At(e).T;
                if (age > LookBack + 1e-4f) break;
                if (!MomentAt(e, out var m)) continue;
                m.Age = age;
                moments[n++] = m;
            }
            if (n == 0) return false;

            Moment latest = moments[0];
            float latestSpeed = latest.V.magnitude;
            int forwardRecent = -1, forwardWindow = -1;
            for (int i = 0; i < n; i++)
            {
                if (!Forward(moments[i].V)) continue;
                float sq = moments[i].V.sqrMagnitude;
                if (forwardWindow < 0 || sq > moments[forwardWindow].V.sqrMagnitude) forwardWindow = i;
                if (moments[i].Age <= Recent + 1e-4f && (forwardRecent < 0 || sq > moments[forwardRecent].V.sqrMagnitude)) forwardRecent = i;
            }
            float SpeedOf(int i) => i >= 0 ? moments[i].V.magnitude : 0f;

            Moment reference;
            string note;
            bool keep = false;
            if (latestSpeed >= MinThrowSpeed)
            {
                reference = latest;
                note = "rule 1: along the motion at the release";
                if (!Forward(latest.V) && SpeedOf(forwardWindow) > latestSpeed / 0.7f)
                {
                    reference = moments[forwardWindow];
                    note = $"rule 1, follow-through: the motion at the release went {(Backward(latest.V) ? "backward" : "down or across")} " +
                           $"({latestSpeed:0.0} m/s), the throw ahead {reference.Age * 1000f:0} ms before counts";
                }
            }
            else if (SpeedOf(forwardRecent) >= MinThrowSpeed)
            {
                reference = moments[forwardRecent];
                note = $"rule 2: slowing at the release ({latestSpeed:0.0} m/s), along the forward motion {reference.Age * 1000f:0} ms before";
            }
            else if (SpeedOf(forwardWindow) >= QuickThrowSpeed)
            {
                reference = moments[forwardWindow];
                note = $"rule 2: stopped at the release ({latestSpeed:0.0} m/s), the throw {reference.Age * 1000f:0} ms before counts";
            }
            else
            {
                reference = latest;
                keep = true;
                note = $"rule 2: still at the release ({latestSpeed:0.0} m/s) with no forward throw before it";
            }

            Moment best = reference;
            int turned = 0;
            if (!keep)
            {
                bool forwardRef = Forward(reference.V);
                for (int i = 0; i < n; i++)
                {
                    if (moments[i].V.sqrMagnitude <= best.V.sqrMagnitude) continue;
                    if (Vector3.Angle(moments[i].V, reference.V) <= MaxTurn && !(forwardRef && Backward(moments[i].V))) best = moments[i];
                    else turned++;
                }
            }
            r.V = best.V;
            r.W = best.W;
            // A kept item reads as a still hand (the caller keeps it under 1 m/s).
            r.Speed = keep ? Mathf.Min(latestSpeed, MinThrowSpeed * 0.99f) : best.V.magnitude;
            r.PeakAge = best.Age;
            r.Samples = best.Samples;
            r.Turned = turned;
            r.Source = best.Driver ? "controller's own velocity" : "palm positions";
            r.Note = note;
            return true;
        }

        private static Vector3 LookFlat()
        {
            Vector3 look = VR.HeadRig.HeadRotation * Vector3.forward; // the head in the body's frame
            Vector3 flat = new Vector3(look.x, 0f, look.z);
            return flat.sqrMagnitude < 1e-4f ? Vector3.forward : flat.normalized;
        }

        // Ahead of the player: the horizontal part along where the head looks is at least 30% of the speed.
        private static bool Forward(Vector3 v)
        {
            float s = v.magnitude;
            return s > 1e-4f && Vector3.Dot(new Vector3(v.x, 0f, v.z), LookFlat()) >= 0.3f * s;
        }

        // Going back over the shoulder, as seen from where the head looks, on the ground plane.
        private static bool Backward(Vector3 v)
        {
            Vector3 flat = new Vector3(v.x, 0f, v.z);
            if (flat.sqrMagnitude < 0.09f * v.sqrMagnitude) return false; // mostly up or down
            return Vector3.Dot(flat.normalized, LookFlat()) < -0.3f;
        }

        // ---- Test hooks: a simulated throw with the fake hands of the null headset

        private const float SimMove = 0.12f, SimBack = 0.08f, SimRebound = 0.04f;
        private bool simOn, simFakeBefore;
        private float simStart, simHold, simFlick, simBack, simStop, simRebound, simMove;
        private Vector3 simV, simDir;

        private void StartSimulation(Vector3 v, float flick, float hold, float back, float stop, float rebound, float forward)
        {
            if (!simOn) simFakeBefore = HandRig.FakeHands;
            simOn = true;
            simStart = Time.unscaledTime;
            simV = v; simFlick = flick; simBack = Mathf.Max(0f, back);
            simStop = Mathf.Max(0f, stop); simRebound = Mathf.Max(0f, rebound);
            simHold = Mathf.Max(SimBack + 0.15f, hold);
            // No forward swing at all for a zero velocity (a backswing, then the stop): the backswing then goes back
            // along the head's forward.
            simMove = v.sqrMagnitude > 0.0025f ? Mathf.Clamp(forward, 0.02f, 0.5f) : 0f;
            simDir = v.sqrMagnitude > 0.0025f ? v.normalized : Vector3.forward;
            HandRig.FakeHands = true;
            VirtualGamepad.HoldFire(simHold + simMove + simStop); // let go when the motion (and the stop) ends
        }

        // Held at the wind-up point (or, with a backswing, ahead of it, then pulled back into it at that speed just
        // before the throw), then a straight swing at the given speed through the usual hand position, the wrist
        // turning forward, and the trigger let go at the end of the swing, or after a stop (with a rebound backward
        // at its start).
        private void StepSimulation()
        {
            if (!simOn) return;
            float t = Time.unscaledTime - simStart;
            float scale = Mathf.Max(0.1f, VRConfig.WorldScale.Value);
            float u = Mathf.Clamp(t - simHold, 0f, simMove);
            Vector3 windUp = simV * (-simMove * 0.5f);
            Vector3 offset = windUp + simV * u;
            if (simBack > 0f && t < simHold)
                offset = windUp + simDir * (simBack * Mathf.Clamp(simHold - t, 0f, SimBack));
            if (simRebound > 0f)
                offset -= simDir * (simRebound * Mathf.Clamp(t - simHold - simMove, 0f, Mathf.Min(SimRebound, simStop)));
            HandRig.FakeWeaponMove = offset / scale; // real metres to world units
            HandRig.FakeWeaponFlick = simFlick * u;
            if (t >= simHold + simMove + simStop + 0.8f)
            {
                simOn = false;
                HandRig.FakeWeaponMove = Vector3.zero;
                HandRig.FakeWeaponFlick = 0f;
                HandRig.FakeHands = simFakeBefore;
            }
        }

        // ---- Reports

        private static string Name(ThrowableWeapon w)
        {
            try { return w.weaponDefinition != null ? w.weaponDefinition.name : w.name; } catch { return w.name; }
        }

        private string KindText()
        {
            switch (kind)
            {
                case Kind.Body: return "a physics body (grenade-like)";
                case Kind.Projectile: return "a projectile (knife-like)";
                default: return "unknown kind: the game's own throw";
            }
        }

        private static string GameThrowText(ThrowableWeapon w)
        {
            float lift = Mathf.Sqrt(1f + w.throwDirectionMod * w.throwDirectionMod);
            if (w.prefabToThrow != null)
            {
                var rb = w.prefabToThrow.GetComponent<Rigidbody>();
                if (rb == null) rb = w.prefabToThrow.GetComponentInChildren<Rigidbody>(true);
                float mass = rb != null ? rb.mass : 1f;
                return $"throws {w.prefabToThrow.name} (body {mass:0.##} kg) with force {w.throwForce:0.##}, torque {w.throwTorque:0.##}: " +
                       $"the game's full throw {w.throwForce * lift / Mathf.Max(1e-4f, mass):0.0} m/s";
            }
            return $"projectile {(w.customVisuals != null ? w.customVisuals.name : "without visual")}, force {w.throwForce:0.##}, mass {w.throwMass:0.##}, " +
                   $"drag {w.throwDrag:0.##}, sticks {w.throwStickToGeometry}: the game's full throw {w.throwForce * lift / Mathf.Max(1e-4f, w.throwMass):0.0} m/s";
        }

        private string Info()
        {
            string held = (object)bound != null && bound != null ? $"{Name(bound)}, {KindText()}, {bound.iAmmoCurrent} in this stack, hand {state}" : "no throwable in hand";
            int driver = 0;
            for (int i = 0; i < count; i++) if (At(i).HasV) driver++;
            return $"{held}; rest state {(restHash != 0 ? "known" : "not learnt yet")}, {count} hand samples ({driver} with the controller's own velocity), " +
                   $"full throw at {VRConfig.ThrowFullSpeed.Value:0.0} m/s, aim assist {VRConfig.ThrowAimAssist.Value:0.00}; last: {lastSummary}";
        }

        // Every item the game calls a throwable, or whose held prefab throws, with the game's numbers.
        private static string ListThrowables()
        {
            var sb = new StringBuilder();
            int n = 0;
            sb.AppendLine($"physics gravity {Physics.gravity.y:0.0} m/s2, projectile gravity {ProjectileRay.GRAVITY.y:0.0} m/s2, jump bonus x1.75");
            foreach (var f in typeof(ItemIds).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (f.FieldType != typeof(ItemId)) continue;
                ItemDefinition def;
                try { def = ((ItemId)f.GetValue(null)).GetAsset(); } catch { continue; }
                if (def == null) continue;
                var ws = def as WeaponSO;
                ThrowableWeapon tw = null;
                try { tw = def.prefab != null ? def.prefab.GetComponentInChildren<ThrowableWeapon>(true) : null; } catch { }
                if (tw == null && (ws == null || !ws.IsThrowable)) continue;
                n++;
                sb.Append(f.Name).Append(" \"").Append(def.displayName).Append("\" type ").Append(ws != null ? ws.weaponType.ToString() : "-");
                if (def.deprecated) sb.Append(" (deprecated)");
                if (tw == null) { sb.AppendLine(": no ThrowableWeapon on its prefab"); continue; }
                sb.Append(": ").Append(GameThrowText(tw)).AppendLine();
            }
            Plugin.Log.LogInfo($"[throw list] {n} throwable item(s)\n{sb}");
            return $"{n} throwable item(s), listed in the log";
        }
    }
}
