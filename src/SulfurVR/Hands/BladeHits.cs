using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Melee hits come from the blade in the VR hand (player report on 0.4.1, Quest 3: "the first swing with the sword
    // is always a hit, but after that I don't always hit the enemy").
    //
    // The flat game (core.cs): holding melee draws the quick-melee weapon and charges it (EquipmentManager
    // ChargeBasicMelee 105327, ChargeBasicMeleeRoutine 105400); letting go strikes (UseBasicMelee 105336: only from a
    // charged blade, Weapon.IsMeleeCharging). The strike plays the weapon's attack animation, whose events open and close the
    // damage window (Weapon.SetDamageColliderState 75175, SetSlashColliderState 75206, TriggerMeleeHit 75215) and at
    // the end hand the gun back (ReportMeleeDone 76794 -> OnMeleeDone 105373). During the window the weapon's
    // MeleeCollider (71808) finds what it hits: trigger contacts of its box, a sweep along the blade (SweepHitAt), or one
    // overlap of its box at the event (HitEnemiesInCollider), which puts the hit where the camera's forward ray meets the
    // enemy's plane and drops it unless that point is within 25 cm of the enemy's shape.
    //
    // In VR the blade, with its DamageCollider, is in the player's hand and the arm's swing animation is left out
    // (HandRig.PlaceBlade; PlaceBoneBlade for the weapons skinned to a bone of their own, all but the wakizashi).
    // But the hit still came from the animation's window, which opens on the animation's clock after
    // the strike was sent, wherever the hand happens to be by then, and the overlap's hit point followed the camera,
    // which in Update is the body's (pitch 0: EZCameraShake resets it, HeadRig poses the head later). And the
    // strike was sent on any fast swing with the blade in hand, but the blade stays in hand through the whole attack
    // animation, when the game takes no new strike: the first swing, from a charged blade, struck; the next ones often
    // buzzed and did nothing.
    //
    // Now, in VR, a real swing of the blade is the damage window:
    // - the blade's line (the game's bladeRoot to bladeTip plus its tipExtension; else the blade's own Root and Tip, else
    //   the line measured for it (BoneBlade: the sai, the nunchaku, the bo, the shovel, whose flat attack is an animated
    //   box and not a sweep), else its mesh) is followed in the body's frame, so walking, snap turns and teleports never
    //   swing it. The tip faster than startSpeed starts a swing; slower than endSpeed for EndAfter (or MaxSwing long)
    //   ends it. A jump of the blade (a recenter, a tracking glitch, a hitch) skips that frame, never ends nor starts a
    //   swing; a bone blade out of the tracked hand starts none, and one under way ends (HandLost). The swings are
    //   followed even when the hits stay the game's ("melee off", the game's code or the MeleeCollider not found), for
    //   the strike;
    // - a swing opens the game's window (SetDamageColliderState: the per-attack hit count, the attack's rumble, spider
    //   webs cut by the DamageCollider) and clears the last swing's hits (Weapon.ClearColliderHits): each swing can hit
    //   each enemy once, as each flat attack does;
    // - during the swing, the path of 8 points or more along the blade since the frame before is swept with the game's radius,
    //   as the game's own sweep does, but the hit point is on the blade (within 25 cm of the enemy's shape, the game's
    //   tolerance), never on the camera's ray. Enemies go through the game's HitUnit (damage, hit stop, sound,
    //   knockback, rumble, hits per attack), other attack receivers (breakable barrels, hanging goblins) through
    //   ProcessReceiverHit, loose props through HitRigidbody. A wall between the eyes and the point still stops it
    //   (IsPointObstructed, as flat);
    // - the game's cooldown between hits (MeleeCollider.hitCooldown, from the last hit, as HitEnemiesInCollider sets it
    //   for the player) delays the window of a swing that starts too soon, capped at MaxCooldown: flat, the player's pace comes
    //   from the attack animation, and a real swing back the other way takes about that long;
    // - the game's own detection is skipped for that blade (it would add hits from the animation's window);
    // - the strike (the game's attack animation, with what it carries, then the gun back and the blade drawn again while
    //   the grip is held) is sent at a swing's start, and only from a charged blade (Input.VirtualGamepad), so there is
    //   no buzz for a swing the game would not take.
    // Flat play is untouched (patched only in VR). A melee weapon held in a weapon slot hits only from real swings too
    // (intended). "melee off" gives the hits back to the game's own detection, for a comparison in a test.
    [DefaultExecutionOrder(10020)] // after HandRig (10010) placed the blade this frame
    internal sealed class BladeHits : MonoBehaviour
    {
        private const int GamePoints = 8, MaxPoints = 12; // along the blade: as the game's sweep, more on a long line (the bo)
        private const float Spacing = 0.5f;            // m between two points at most: twice InShape, no enemy fits between
        private const float EndAfter = 0.06f, MaxSwing = 0.7f, MaxCooldown = 0.35f;
        private const float Smooth = 0.03f;            // s: the tip's speed is smoothed over about this long
        private const float Jump = 0.5f, JumpSpeed = 25f; // m in one frame at a point, or faster than an arm: a recenter or a glitch
        private const float InShape = 0.25f;           // the game's tolerance around an enemy's shape (hitOutsideRadius)
        private const float StrikeFresh = 0.15f;      // s a swing's strike waits for a charged blade
        private const float Gone = 0.25f;              // s without the blade before its swing ends

        public static BladeHits Instance { get; private set; }
        /// <summary>The hits come from the blade's real swing (false: the game's own detection, as before).</summary>
        public static bool Enabled = true;
        private static float startSpeed = 3f, endSpeed = 1.2f; // m/s at the tip ("melee speed")

        // The game's private members (null if a game update renamed one: then the game's own detection stays).
        private static readonly AccessTools.FieldRef<Weapon, MeleeCollider> WeaponCollider = Field<Weapon, MeleeCollider>("meleeCollider");
        private static readonly AccessTools.FieldRef<MeleeCollider, Transform> BladeRootRef = Field<MeleeCollider, Transform>("bladeRoot");
        private static readonly AccessTools.FieldRef<MeleeCollider, Transform> BladeTipRef = Field<MeleeCollider, Transform>("bladeTip");
        private static readonly AccessTools.FieldRef<MeleeCollider, float> TipExtensionRef = Field<MeleeCollider, float>("tipExtension");
        private static readonly AccessTools.FieldRef<MeleeCollider, float> RadiusRef = Field<MeleeCollider, float>("sweepRadius");
        private static readonly AccessTools.FieldRef<MeleeCollider, float> CooldownRef = Field<MeleeCollider, float>("hitCooldown");
        private static readonly AccessTools.FieldRef<MeleeCollider, float> LastAttackRef = Field<MeleeCollider, float>("lastAttackTime");
        private static Func<MeleeCollider, Hitmesh, bool> checkHitmesh;
        private static Func<MeleeCollider, Vector3, bool> obstructed;
        private static Action<MeleeCollider, Hitmesh, Hitmesh.Data, Vector3> hitUnit;
        private static Action<MeleeCollider, Collider, IAttackReceiver> hitReceiver;
        private static Action<MeleeCollider, Rigidbody> hitRigidbody;
        private static Action<MeleeCollider, Weapon> setAttachedTo;
        private static bool ready;

        // The blade followed.
        private Transform blade;
        private Weapon weapon;
        private MeleeCollider mc;
        private Transform lineRoot, lineTip;
        private Vector3 meshRoot, meshTip;   // without them: the line measured for it, else its mesh, local
        private float extension, radius, cooldown;
        private string lineFrom = "";
        private readonly Vector3[] now = new Vector3[MaxPoints], body = new Vector3[MaxPoints], lastBody = new Vector3[MaxPoints];
        private int points = GamePoints;
        private bool have, left;
        private float speed, seen;

        // The swing.
        private bool swinging, open;
        private float swingStart, slowFor, topSpeed;
        private int swingHits;
        private readonly HashSet<Collider> receivers = new HashSet<Collider>();
        private readonly HashSet<Unit> unitsHit = new HashSet<Unit>(); // the game's own lists can be cleared by its animation
        private readonly HashSet<Hitmesh> walled = new HashSet<Hitmesh>();
        private bool usedUp;
        private readonly List<string> swingLog = new List<string>();
        private static float strikeWanted = -1f;
        private static bool strikeTaken;

        // Counters ("melee").
        private static int swings, opened, heldBack, strikesWanted, strikesSent, unitHits, receiverHits, propHits, blocked, skipped, jumps, sweepErrors;
        private static bool holdSwings; // test: the fake hand is being moved into place, no swing
        private static string lastSwing = "none yet";

        private static readonly Collider[] Overlaps = new Collider[32];
        private static int doodadLayer = -1, breakableLayer = -1;

        private static AccessTools.FieldRef<T, F> Field<T, F>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, F>(name); }
            catch { return null; }
        }

        private static D Method<D>(string name) where D : Delegate
        {
            try
            {
                var m = AccessTools.Method(typeof(MeleeCollider), name);
                return m == null ? null : AccessTools.MethodDelegate<D>(m);
            }
            catch { return null; }
        }

        public static void Patch(Harmony h)
        {
            // A game update that renames or overloads one of these must not stop the rest of VR's start: the swings
            // are still followed (the strike), only the hits stay the game's own.
            try { PatchGame(h); }
            catch (Exception e)
            {
                ready = false;
                Plugin.Log.LogWarning($"[melee] the game's melee code could not be patched ({e.GetType().Name}: {e.Message}): melee hits stay the game's own.");
            }
        }

        private static void PatchGame(Harmony h)
        {
            checkHitmesh = Method<Func<MeleeCollider, Hitmesh, bool>>("CheckHitmeshConditions");
            obstructed = Method<Func<MeleeCollider, Vector3, bool>>("IsPointObstructed");
            hitUnit = Method<Action<MeleeCollider, Hitmesh, Hitmesh.Data, Vector3>>("HitUnit");
            hitReceiver = Method<Action<MeleeCollider, Collider, IAttackReceiver>>("ProcessReceiverHit");
            hitRigidbody = Method<Action<MeleeCollider, Rigidbody>>("HitRigidbody");
            try
            {
                var set = AccessTools.PropertySetter(typeof(MeleeCollider), "attachedTo");
                if (set != null) setAttachedTo = AccessTools.MethodDelegate<Action<MeleeCollider, Weapon>>(set);
            }
            catch { setAttachedTo = null; }
            ready = WeaponCollider != null && BladeRootRef != null && BladeTipRef != null && TipExtensionRef != null && RadiusRef != null &&
                    CooldownRef != null && LastAttackRef != null && checkHitmesh != null && obstructed != null && hitUnit != null &&
                    hitReceiver != null && hitRigidbody != null && setAttachedTo != null;
            if (!ready)
            {
                Plugin.Log.LogWarning("[melee] the game's melee code was not found as expected: melee hits stay the game's own (its attack animation's window); swings still strike.");
                return;
            }
            var skip = new HarmonyMethod(typeof(BladeHits), nameof(SkipGameDetection));
            foreach (string name in new[] { "OnTriggerEnter", "OnTriggerStay", "AttackSweep", "HitEnemiesInCollider" })
            {
                var m = AccessTools.Method(typeof(MeleeCollider), name);
                if (m != null) h.Patch(m, prefix: skip);
                else Plugin.Log.LogWarning($"[melee] MeleeCollider.{name} not found: the game's own hits can add to the blade's.");
            }
            var update = AccessTools.Method(typeof(MeleeCollider), "Update");
            if (update != null) h.Patch(update, prefix: new HarmonyMethod(typeof(BladeHits), nameof(SkipGameSweep)));
        }

        /// <summary>The blade in the VR hand is this weapon's: its hits are the mod's (the game's detection skipped).</summary>
        private static bool Owns(MeleeCollider c)
        {
            if (!Enabled || !ready || c == null || !VR.XRBoot.Active) return false;
            Transform b = HandRig.Blade;
            if (b == null || !(HandRig.Held is Weapon w) || MeleeAnim.On(w)) return false; // GameAnimation: the game's hits
            return c == WeaponCollider(w) || c.transform.IsChildOf(b);
        }

        private static bool SkipGameDetection(MeleeCollider __instance)
        {
            if (!Owns(__instance)) return true;
            skipped++;
            return false;
        }

        private static bool SkipGameSweep(MeleeCollider __instance) => !Owns(__instance);

        /// <summary>A swing just started: the game's strike, if its blade is charged (Input.VirtualGamepad sends it).</summary>
        public static bool TakeStrike()
        {
            if (strikeTaken || strikeWanted < 0f || Time.unscaledTime - strikeWanted > StrikeFresh) return false;
            if (!(HandRig.Held is Weapon w) || !w.IsMelee || !HandRig.BladeOut || !w.IsMeleeCharging() || MeleeAnim.On(w)) return false;
            strikeTaken = true;
            strikesSent++;
            return true;
        }

        private static bool Verbose => Dev.TestMode.Active || VRConfig.RecordSessions.Value;

        /// <summary>This blade's hits are the mod's: on, the game's code found, and its MeleeCollider. Without them the
        /// swings are still followed for the strike, and the hits stay the game's own.</summary>
        private bool Hits => Enabled && ready && mc != null;

        private void Awake()
        {
            Instance = this;
            Dev.DevCommands.Register("melee", Command);
        }

        private void LateUpdate()
        {
            Transform b = HandRig.Blade;
            var gm = StaticInstance<GameManager>.Instance;
            bool running = gm != null && gm.gameState == GameState.Running && Time.timeScale > 0f && Time.deltaTime > 0f;
            // After each strike the game hands the gun back for a frame or two, then draws the blade again while the
            // grip is held (OnMeleeDone, ChargeBasicMelee): the same blade back that soon goes on with the same swing.
            if (b == null || !(HandRig.Held is Weapon w) || !w.IsMelee)
            {
                have = false;
                // Switched to GameAnimation: a bone blade is no longer one (BoneBlade), its free swing ends now.
                if (weapon != null && HandRig.Held == weapon && MeleeAnim.On(weapon)) EndSwing("the game's animation now");
                if (blade != null && Time.unscaledTime - seen > Gone) Release();
                return;
            }
            seen = Time.unscaledTime;
            if (!running) { EndSwing("paused"); have = false; speed = 0f; return; } // no swing from the old speed after it
            // The other hand holds it now: its way from one hand to the other is no swing.
            if (left != VRConfig.LeftHanded) { left = VRConfig.LeftHanded; EndSwing("the other hand now"); have = false; speed = 0f; }
            if (b != blade || w != weapon) Bind(b, w);
            // GameAnimation (MeleeAnim): the game's swing, strike and hits; the real swings are not followed (a free swing
            // under way when the setting changed is closed, its window with it).
            if (MeleeAnim.On(w)) { EndSwing("the game's animation now"); have = false; return; }
            if (!HandRig.BladeInHand) { HandLost(); return; }
            Follow();
        }

        // A bone blade not in the tracked hand this frame (HandRig.BladeInHand): where it is says nothing. No swing starts;
        // one under way goes on through a short loss, else ends as if the blade had stopped.
        private void HandLost()
        {
            have = false;
            if (swinging)
            {
                slowFor += Mathf.Max(Time.unscaledDeltaTime, 1e-4f);
                if (slowFor >= EndAfter || Time.unscaledTime - swingStart >= MaxSwing) EndSwing("the hand is not tracked");
            }
            if (!swinging) speed = 0f; // an old speed must not start one when the hand is back
        }

        private void Bind(Transform b, Weapon w)
        {
            Release();
            blade = b;
            weapon = w;
            mc = null;
            if (ready)
            {
                mc = WeaponCollider(w);
                if (mc == null) mc = b.GetComponentInChildren<MeleeCollider>(true);
            }
            if (doodadLayer < 0) { doodadLayer = LayerMask.NameToLayer("StaticDoodad"); breakableLayer = LayerMask.NameToLayer("Breakable"); }
            // Its weapon is found once, from its parents (MeleeCollider.Start): a blade already in the hand has none.
            bool fixedOwner = mc != null && mc.attachedTo != w;
            if (fixedOwner) setAttachedTo(mc, w);

            // The blade's line: the game's own sweep line when it is on the blade, else the blade's Root and Tip, else the
            // one measured for it (below: its reach and radius too, the game's are only unset defaults there), else its
            // mesh along its length (local Y, as HandRig.PlaceBlade holds it). The swing is followed on it even when the
            // hits stay the game's own (the strike).
            lineRoot = mc != null ? BladeRootRef(mc) : null;
            lineTip = mc != null ? BladeTipRef(mc) : null;
            lineFrom = "the game's sweep line";
            if (lineRoot == null || lineTip == null || !lineRoot.IsChildOf(b) || !lineTip.IsChildOf(b))
            {
                lineRoot = b.Find("Root");
                lineTip = b.Find("Tip");
                lineFrom = "the blade's Root and Tip";
            }
            bool measured = false;
            float reach = 0f, wide = 0f;
            if (lineRoot == null || lineTip == null)
            {
                lineRoot = lineTip = null;
                measured = HandRig.BladeLine(b, out meshRoot, out meshTip, out reach, out wide);
                lineFrom = "the mod's table";
            }
            if (lineRoot == null && !measured)
            {
                var mf = b.GetComponent<MeshFilter>();
                Bounds m = mf != null && mf.sharedMesh != null ? mf.sharedMesh.bounds : new Bounds(new Vector3(0f, 0.5f, 0f), Vector3.up);
                meshRoot = new Vector3(m.center.x, m.min.y, m.center.z);
                meshTip = new Vector3(m.center.x, m.max.y, m.center.z);
                lineFrom = "the blade's mesh";
            }
            // Without its MeleeCollider, the game's defaults for the sweep.
            extension = mc != null ? Mathf.Max(0f, TipExtensionRef(mc)) : 0.3f;
            radius = mc != null ? Mathf.Max(0.05f, RadiusRef(mc)) : 0.15f;
            if (measured) { extension = reach; radius = wide; }
            cooldown = mc != null ? Mathf.Max(0f, CooldownRef(mc)) : 0f;
            points = GamePoints;
            Line(now);
            points = Mathf.Clamp(Mathf.CeilToInt(Vector3.Distance(now[0], now[points - 1]) / Spacing) + 1, GamePoints, MaxPoints);
            Line(now);
            if (mc == null)
            {
                Plugin.Log.LogInfo($"[melee] {w.name}: {(ready ? "no MeleeCollider" : "the game's melee code not found")}: its hits stay the game's own; " +
                                   $"the swings of the blade {b.name} (line from {lineFrom}) still strike.");
                return;
            }
            Plugin.Log.LogInfo($"[melee] {w.name}: {(MeleeAnim.On(w) ? "game animation mode (the game's swing and hits); in FreeSwing: " : "")}hits from the blade {b.name} in the hand; line from {lineFrom}, " +
                               $"{Vector3.Distance(now[0], now[points - 1]):0.00} m with the tip's {extension:0.00} m, radius {radius:0.00} m; " +
                               $"the game's cooldown {cooldown:0.00} s (used {Mathf.Min(cooldown, MaxCooldown):0.00}), {w.MeleeHitsPerAttackMax} hit(s) per attack; " +
                               $"its MeleeCollider {mc.name} {(mc.transform.IsChildOf(b) ? "on the blade" : "away from the blade")}" +
                               $"{(fixedOwner ? ", its weapon set (it had none yet)" : "")}.");
        }

        private void Release()
        {
            EndSwing("the blade went away");
            blade = null; weapon = null; mc = null; have = false; speed = 0f; open = false;
        }

        // The points along the blade, root to tip (with the game's reach past the tip), in the world.
        private void Line(Vector3[] into)
        {
            Vector3 a, z;
            if (lineRoot != null) { a = lineRoot.position; z = lineTip.position; }
            else { a = blade.TransformPoint(meshRoot); z = blade.TransformPoint(meshTip); }
            Vector3 d = z - a;
            if (d.sqrMagnitude > 1e-8f) z += d.normalized * extension;
            for (int i = 0; i < points; i++) into[i] = Vector3.Lerp(a, z, i / (float)(points - 1));
        }

        // The body's frame: the anchor (the player's position and yaw) taken out; only the arm moves in it (HandPush).
        private static Vector3 ToBody(Vector3 world) => Quaternion.Inverse(VR.HeadRig.AnchorYaw) * (world - VR.HeadRig.AnchorPosition);
        private static Vector3 FromBody(Vector3 b) => VR.HeadRig.AnchorPosition + VR.HeadRig.AnchorYaw * b;

        private void Follow()
        {
            Line(now);
            for (int i = 0; i < points; i++) body[i] = ToBody(now[i]);
            float dt = Mathf.Max(Time.unscaledDeltaTime, 1e-4f);
            if (have)
            {
                // A jump (a recenter, a tracking glitch, a frame hitch beyond what an arm does): that frame is skipped
                // and the line re-based. A swing goes on (a hitch at the impact must not make a new swing that hits
                // the same enemy again), and none starts from a jump.
                float limit = Mathf.Max(Jump, JumpSpeed * dt);
                bool jump = false;
                for (int i = 0; i < points && !jump; i++) jump = (body[i] - lastBody[i]).sqrMagnitude > limit * limit;
                if (jump) { have = false; jumps++; }
                else speed = Mathf.Lerp(speed, (body[points - 1] - lastBody[points - 1]).magnitude / dt, 1f - Mathf.Exp(-dt / Smooth));
            }
            if (have)
            {
                if (!swinging) { if (speed >= startSpeed && !holdSwings) BeginSwing(); }
                else
                {
                    slowFor = speed < endSpeed ? slowFor + dt : 0f;
                    if (slowFor >= EndAfter) EndSwing(null);
                    else if (Time.unscaledTime - swingStart >= MaxSwing) EndSwing("long swing, cut");
                }
                if (swinging)
                {
                    topSpeed = Mathf.Max(topSpeed, speed);
                    TryOpen();
                    // A failing game call must not leave the line stale (it is re-based below) nor spam each frame.
                    if (open)
                        try { Sweep(); }
                        catch (Exception e) { if (sweepErrors++ < 5) Plugin.Log.LogError($"[melee] sweep failed: {e}"); }
                }
            }
            for (int i = 0; i < points; i++) lastBody[i] = body[i];
            have = true;
        }

        private void BeginSwing()
        {
            swings++;
            swinging = true;
            swingStart = Time.unscaledTime;
            slowFor = 0f; topSpeed = speed; swingHits = 0; usedUp = false;
            receivers.Clear();
            unitsHit.Clear();
            walled.Clear();
            swingLog.Clear();
            strikeWanted = Time.unscaledTime; strikeTaken = false; strikesWanted++;
            open = false;
            if (!Hits) return;
            float wait = LastAttackRef(mc) + Mathf.Min(cooldown, MaxCooldown) - Time.time;
            if (wait > 0f) { heldBack++; swingLog.Add($"held back {wait:0.00} s by the game's cooldown"); }
            TryOpen();
        }

        // The swing's window opens once the game's cooldown since the last hit is over (at once, mostly).
        private void TryOpen()
        {
            if (open || !Hits || Time.time < LastAttackRef(mc) + Mathf.Min(cooldown, MaxCooldown)) return;
            open = true;
            opened++;
            weapon.ClearColliderHits();     // the last swing's hits: each swing hits each enemy once
            weapon.SetDamageColliderState(1); // the game's window: hits per attack counted again
        }

        private void EndSwing(string why)
        {
            if (!swinging) return;
            swinging = false;
            if (open && weapon != null && weapon.damageColliderActive) weapon.SetDamageColliderState(0);
            open = false;
            swingLog.Add(strikeTaken ? "strike sent" : "no strike (the blade was not charged)");
            lastSwing = $"swing {swings}: {Time.unscaledTime - swingStart:0.00} s, tip up to {topSpeed:0.0} m/s, " +
                        $"{(swingHits == 0 ? "no hit" : swingHits + " hit(s)")}{(swingLog.Count > 0 ? "; " + string.Join("; ", swingLog) : "")}" +
                        $"{(why != null ? " (" + why + ")" : "")}";
            if (Verbose) Plugin.Log.LogInfo("[melee] " + lastSwing + ".");
        }

        // The blade's path since the frame before, point by point, the earlier point put back with this frame's anchor.
        private void Sweep()
        {
            var gm = StaticInstance<GameManager>.Instance;
            int mask = gm.damageableLayer.value | (doodadLayer >= 0 ? 1 << doodadLayer : 0) | (breakableLayer >= 0 ? 1 << breakableLayer : 0);
            for (int i = 0; i < points; i++)
            {
                Vector3 before = FromBody(lastBody[i]), at = now[i];
                int n = Physics.OverlapCapsuleNonAlloc(before, at, radius, Overlaps, mask, QueryTriggerInteraction.Collide);
                for (int j = 0; j < n; j++)
                {
                    Collider c = Overlaps[j];
                    if (c == null) continue;
                    // As the game's sweep (SweepHitAt): an attack receiver, an enemy if it has a hitmesh; else a prop.
                    IAttackReceiver receiver = c.GetComponent<IAttackReceiver>();
                    if (receiver != null)
                    {
                        if (FindHitmesh(c, out Hitmesh hm)) { if (!unitsHit.Contains(hm.owner) && checkHitmesh(mc, hm)) HitEnemy(hm, before, at); }
                        else if (receivers.Add(c))
                        {
                            hitReceiver(mc, c, receiver);
                            receiverHits++;
                            swingLog.Add($"hit {c.name} (an attack receiver)");
                        }
                    }
                    else if ((c.gameObject.layer == breakableLayer || c.gameObject.layer == doodadLayer) && c.attachedRigidbody != null)
                    {
                        if (receivers.Add(c)) { hitRigidbody(mc, c.attachedRigidbody); propHits++; }
                    }
                }
            }
        }

        // MeleeCollider.TryGetHitmesh.
        private static bool FindHitmesh(Collider c, out Hitmesh hm)
        {
            hm = null;
            if (c.attachedRigidbody != null && c.attachedRigidbody.TryGetComponent(out hm)) return true;
            if (c.TryGetComponent(out hm)) return true;
            hm = c.GetComponentInParent<Hitmesh>();
            return hm != null;
        }

        // Where on the swept stretch the blade meets the enemy's shape (from now back to the frame before), and the hit.
        private void HitEnemy(Hitmesh hm, Vector3 before, Vector3 at)
        {
            // The attack's hits used up (the game closes its window then): the next enemies wait for the next swing.
            if (weapon.meleeHitsGiven >= weapon.MeleeHitsPerAttackMax)
            {
                if (!usedUp) { usedUp = true; swingLog.Add($"the attack's {weapon.MeleeHitsPerAttackMax} hit(s) used up"); }
                return;
            }
            for (int k = 0; k <= 4; k++)
            {
                Vector3 p = Vector3.Lerp(at, before, k / 4f);
                Hitmesh.Data data = Hitmesh.Data.Default;
                Vector3 point;
                if (hm.hitboxFrameIndex != -1)
                {
                    if (!hm.PointInShape(p, out var shape, out point, InShape)) continue;
                    data = hm.GetHitShape(shape);
                }
                else
                {
                    point = hm.hitmeshCollider != null ? hm.hitmeshCollider.ClosestPoint(p) : p;
                    if ((point - p).magnitude > radius + InShape) continue; // a large trigger the blade only grazed
                }
                if (obstructed(mc, point))
                {
                    if (walled.Add(hm))
                    {
                        blocked++;
                        swingLog.Add($"{(hm.owner != null ? hm.owner.name : hm.name)} behind a wall from the eyes");
                    }
                    return;
                }
                Unit u = hm.owner;
                float health = u != null ? u.GetCurrentHealth() : 0f;
                bool corpse = u != null && u.UnitState != UnitState.Alive;
                hitUnit(mc, hm, data, point);
                if (u != null) unitsHit.Add(u);
                LastAttackRef(mc) = Time.time; // the game's cooldown runs from the hit, as for its overlap hit
                if (!corpse) unitHits++;
                swingHits++;
                string after = u == null ? "?" : corpse ? "a body" : u.UnitState == UnitState.Alive ? u.GetCurrentHealth().ToString("0", CultureInfo.InvariantCulture) : "dead";
                swingLog.Add($"hit {(u != null ? u.name : hm.name)} {data.shapeId.part} {Vector3.Distance(point, now[0]):0.00} m up the blade, health {health:0} -> {after}");
                return;
            }
        }

        // ---- Test command

        private static int tests;
        private static bool testing;

        private static string Command(string[] a)
        {
            string sub = a.Length > 0 ? a[0] : "";
            switch (sub)
            {
                case "mode":
                    if (a.Length > 1)
                    {
                        string m = a[1].ToLowerInvariant();
                        VRConfig.MeleeMode.Value = m.StartsWith("game") || m == "anim" ? MeleeStyle.GameAnimation
                                                 : m.StartsWith("free") ? MeleeStyle.FreeSwing
                                                 : throw new Exception("melee mode [free|game]");
                    }
                    return MeleeAnim.State();
                case "offset":
                    if (a.Length < 4) return MeleeAnim.State();
                    MeleeAnim.Offset = new Vector3(Num(a[1]), Num(a[2]), Num(a[3]));
                    return $"the item {MeleeAnim.Offset.x:0.00} m right, {MeleeAnim.Offset.y:0.00} m up, {MeleeAnim.Offset.z:0.00} m ahead of the eyes in the game animation mode";
                case "place":
                    return PlaceEnemy(out _);
                case "on": Enabled = true; return "hits from the blade's real swing";
                case "off":
                    Enabled = false;
                    Instance?.EndSwing("melee off"); // its window closed: no hit from both
                    return "hits from the game's own detection (its attack animation's window); swings still strike";
                case "speed":
                    if (a.Length > 1) startSpeed = Num(a[1]);
                    if (a.Length > 2) endSpeed = Num(a[2]);
                    endSpeed = Mathf.Min(endSpeed, startSpeed);
                    return $"a swing starts at {startSpeed:0.0} m/s at the tip, ends under {endSpeed:0.0} m/s";
                case "test":
                    if (Instance == null) return "not running";
                    if (testing) return "a test is running";
                    float v = a.Length > 1 ? Num(a[1]) : 4f;
                    int count = a.Length > 2 ? Mathf.Clamp((int)Num(a[2]), 1, 10) : 3;
                    Instance.StartCoroutine(Instance.Test(v, count));
                    return $"test {tests + 1}: {count} swing(s) at {v:0.0} m/s";
                case "":
                    return State();
                default:
                    throw new Exception("melee [mode [free|game]|offset <right> <up> <ahead>|place|on|off|speed <start> [end]|test [hand m/s] [swings]]");
            }
        }

        private static float Num(string s) => float.Parse(s, CultureInfo.InvariantCulture);

        // "melee place" (the game animation's test): the nearest living enemy stood 1 m ahead of the head, facing the
        // player, its AI paused; "melee" then says its health.
        private static Npc placed;
        private static string PlaceEnemy(out Npc enemy)
        {
            enemy = null;
            var gm = StaticInstance<GameManager>.Instance;
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            float best = float.MaxValue;
            if (gm != null && gm.npcs != null)
                foreach (Npc e in gm.npcs)
                {
                    if (e == null || e.hitmeshCollider == null || e.UnitState != UnitState.Alive || e.IsProtectedNpc || e.IsPlayerFaction) continue;
                    float d = (e.transform.position - head).sqrMagnitude;
                    if (d < best) { best = d; enemy = e; }
                }
            if (enemy == null) return "no living enemy in the level (\"bench melee\" first)";
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 spot = head + yaw * new Vector3(0f, 0f, 1f);
            if (Physics.Raycast(spot, Vector3.down, out RaycastHit floor, 3f, gm.geometryLayer.value, QueryTriggerInteraction.Ignore)) spot = floor.point;
            try
            {
                if (enemy.AiAgent != null) enemy.AiAgent.TeleportTo(spot);
                else enemy.TeleportTo(spot);
            }
            catch (Exception) { enemy.TeleportTo(spot); }
            string ai = "AI paused";
            try { enemy.ToggleBehaviourTree(false); enemy.AiAgent?.StopOnCurrentPosition(); }
            catch (Exception e) { ai = $"AI not paused ({e.Message})"; }
            enemy.transform.rotation = Quaternion.LookRotation(-(yaw * Vector3.forward), Vector3.up);
            placed = enemy;
            return $"{enemy.name} 1 m ahead of the head, {ai}, health {enemy.GetCurrentHealth():0}";
        }

        private static float AwayFrom(Npc e, Vector3 spot) =>
            e == null ? float.MaxValue : Vector3.ProjectOnPlane(e.transform.position - spot, Vector3.up).magnitude;

        private static string Placed() =>
            placed == null ? "" : $"; placed enemy {placed.name} {(placed.UnitState == UnitState.Alive ? $"health {placed.GetCurrentHealth():0}" : "dead")}";

        private static string State()
        {
            var i = Instance;
            var sb = new StringBuilder();
            sb.Append(MeleeAnim.State()).Append("; FreeSwing: ");
            sb.Append($"{(Enabled ? "hits from the blade" : "the game's own hits (melee off)")}{(ready ? "" : ", the game's melee code NOT found")}; ");
            sb.Append($"a swing from {startSpeed:0.0} m/s at the tip, ends under {endSpeed:0.0}; ");
            if (i != null && i.blade != null && i.weapon != null)
                sb.Append($"blade {i.blade.name} of {i.weapon.name} ({(i.mc != null ? "hits from it" : "no MeleeCollider: the game's hits")}, line from {i.lineFrom}, radius {i.radius:0.00} m, cooldown {i.cooldown:0.00} s), " +
                          $"tip {i.speed:0.0} m/s{(i.swinging ? ", swinging" : "")}, charged {i.weapon.IsMeleeCharging()}, window {i.weapon.damageColliderActive}; ");
            else sb.Append($"no blade in the hand ({(HandRig.Held != null ? HandRig.Held.name : "nothing")} held); ");
            sb.Append($"swings {swings} (open {opened}, held back {heldBack}), strikes {strikesSent} of {strikesWanted}, hits {unitHits} enemy, " +
                      $"{receiverHits} receiver, {propHits} prop, {blocked} behind a wall; {jumps} jump(s) skipped; the game's own detection skipped {skipped} time(s); last {lastSwing}{Placed()}.");
            return sb.ToString();
        }

        // "melee test <hand m/s> <swings>" (blade drawn first: "vrpress melee <s>"; an enemy in the level: "bench melee"):
        // the nearest living enemy is stood 1 m ahead of the head, its AI paused where the game allows it, and the fake
        // weapon hand swings the blade across it, side to side, the blade's line through its middle. Each swing
        // starts still, from one side (the swing before ends), then goes across at that speed. Logs "[melee] test N"
        // lines; a hit is "[melee] swing K: ... hit <enemy> ...".
        private IEnumerator Test(float handSpeed, int count)
        {
            int n = ++tests;
            testing = true;
            bool handsWere = HandRig.FakeHands;
            Vector3 moveWas = HandRig.FakeWeaponMove;
            Npc enemy = null;
            bool froze = false;
            var gm = StaticInstance<GameManager>.Instance;
            if (!HandRig.BladeOut || blade == null)
            {
                Plugin.Log.LogInfo($"[melee] test {n} result: not run, no blade in the hand ({(HandRig.Held != null ? HandRig.Held.name : "nothing")}): \"vrpress melee <s>\" first.");
                testing = false;
                yield break;
            }
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            float best = float.MaxValue;
            if (gm != null && gm.npcs != null)
                foreach (Npc e in gm.npcs)
                {
                    if (e == null || e.hitmeshCollider == null || e.UnitState != UnitState.Alive || e.IsProtectedNpc || e.IsPlayerFaction) continue;
                    float d = (e.transform.position - head).sqrMagnitude;
                    if (d < best) { best = d; enemy = e; }
                }
            if (enemy == null)
            {
                Plugin.Log.LogInfo($"[melee] test {n} result: not run, no living enemy in the level (\"bench melee\" first).");
                testing = false;
                yield break;
            }

            // The enemy 1 m ahead of the head, on the floor, facing the player.
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 spot = head + yaw * new Vector3(0f, 0f, 1f);
            if (Physics.Raycast(spot, Vector3.down, out RaycastHit floor, 3f, gm.geometryLayer.value, QueryTriggerInteraction.Ignore)) spot = floor.point;
            try
            {
                if (enemy.AiAgent != null) enemy.AiAgent.TeleportTo(spot);
                else enemy.TeleportTo(spot);
            }
            catch (Exception) { enemy.TeleportTo(spot); }
            try
            {
                enemy.ToggleBehaviourTree(false);
                froze = true;
                enemy.AiAgent?.StopOnCurrentPosition();
            }
            catch (Exception e) { Plugin.Log.LogInfo($"[melee] test {n}: AI not paused ({e.Message})."); }
            enemy.transform.rotation = Quaternion.LookRotation(-(yaw * Vector3.forward), Vector3.up);
            HandRig.FakeHands = true;
            for (int f = 0; f < 4; f++) yield return null;
            // The game's agent may take an enemy just spawned back to where it was: put there again until it stays.
            float away = AwayFrom(enemy, spot);
            for (int again = 0; again < 10 && enemy != null && away > 0.5f; again++)
            {
                try { enemy.AiAgent?.TeleportTo(spot); } catch (Exception) { }
                try { enemy.TeleportTo(spot); } catch (Exception) { }
                for (int f = 0; f < 10; f++) yield return null;
                away = AwayFrom(enemy, spot);
            }
            if (away > 0.5f)
            {
                Plugin.Log.LogInfo($"[melee] test {n} result: not run, {(enemy != null ? $"{enemy.name} stays {away:0.0} m away from its place in front of the player" : "the enemy is gone")}.");
                HandRig.FakeHands = handsWere;
                testing = false;
                yield break;
            }

            // The blade through the enemy's middle: the hand moved up or down and in or out, as far as an arm goes, to put
            // there the farthest point of the line it can (0.7 of it at most), else the one that passes the nearest (a long
            // line leans over the enemy: its far part cannot be brought down to it).
            Vector3 aim = Vector3.zero;
            float part = 0f, miss = float.MaxValue;
            if (blade != null && enemy.hitmeshCollider != null)
            {
                Line(now);
                for (int i = 35; i >= 0 && miss > 0.01f; i--)
                {
                    Vector3 d = Quaternion.Inverse(yaw) * (enemy.hitmeshCollider.bounds.center - Vector3.Lerp(now[0], now[points - 1], i * 0.02f));
                    var move = new Vector3(0f, Mathf.Clamp(d.y, -1f, 1f), Mathf.Clamp(d.z, -0.6f, 0.6f));
                    float off = new Vector2(d.y - move.y, d.z - move.z).magnitude; // sideways, the swing goes across
                    if (off < miss) { miss = off; part = i * 0.02f; aim = move; }
                }
            }
            Plugin.Log.LogInfo($"[melee] test {n}: {enemy.name} {Vector3.Distance(head, enemy.hitmeshCollider.bounds.center) * 100f:0} cm from the head, " +
                               $"health {enemy.GetCurrentHealth():0}; {count} swing(s) of the hand at {handSpeed:0.0} m/s (a swing starts at {startSpeed:0.0} m/s at the tip); " +
                               $"the hand moved {aim.y * 100f:0} cm up, {aim.z * 100f:0} cm ahead, to put the point at {part * 100f:0} % of the line " +
                               $"on the enemy's middle{(miss < float.MaxValue ? $" ({miss * 100f:0} cm off)" : " (not measured)")}.");
            const float Half = 0.4f;
            float centre = VRConfig.LeftHanded ? 0.2f : -0.2f; // the fake hand is that far to its side
            // The hand slowly to the first swing's start, with no swing counted on the way; the counts start after.
            yield return MoveHand(moveWas + aim + new Vector3(centre + Half, 0f, 0f), 0.6f);
            float health0 = enemy.GetCurrentHealth();
            int swings0 = swings, hits0 = unitHits, strikes0 = strikesSent, held0 = heldBack, blocked0 = blocked;
            for (int k = 0; k < count; k++)
            {
                // The gun comes back for a frame or two after each strike, then the blade again (the grip is held).
                float waited = 0f;
                while ((!HandRig.BladeOut || blade == null) && waited < 2f) { waited += Time.unscaledDeltaTime; yield return null; }
                float side = k % 2 == 0 ? 1f : -1f;
                Vector3 from = moveWas + aim + new Vector3(centre + side * Half, 0f, 0f), to = from - new Vector3(side * 2f * Half, 0f, 0f);
                HandRig.FakeWeaponMove = from;
                for (float t = 0f; t < 0.35f; t += Time.unscaledDeltaTime) yield return null;
                float dur = 2f * Half / Mathf.Max(0.1f, handSpeed);
                for (float t = 0f; t < dur; t += Time.unscaledDeltaTime)
                {
                    HandRig.FakeWeaponMove = Vector3.Lerp(from, to, t / dur);
                    yield return null;
                }
                HandRig.FakeWeaponMove = to;
                for (float t = 0f; t < 0.3f; t += Time.unscaledDeltaTime) yield return null;
                bool alive = enemy != null && enemy.UnitState == UnitState.Alive;
                Plugin.Log.LogInfo($"[melee] test {n} pass {k + 1}: swings {swings - swings0}, enemy hits {unitHits - hits0}, strikes {strikesSent - strikes0}, " +
                                   $"held back {heldBack - held0}, behind a wall {blocked - blocked0}; {(enemy == null ? "the enemy is gone" : alive ? $"health {enemy.GetCurrentHealth():0}" : "dead")}" +
                                   $"{(waited >= 2f ? "; no blade in the hand for 2 s before it" : "")}.");
                if (!alive) break;
            }
            bool aliveEnd = enemy != null && enemy.UnitState == UnitState.Alive;
            Plugin.Log.LogInfo($"[melee] test {n} result: {swings - swings0} swing(s), {unitHits - hits0} enemy hit(s), {strikesSent - strikes0} strike(s), " +
                               $"{heldBack - held0} held back by the cooldown; {(enemy != null ? enemy.name : "enemy")} health {health0:0} -> " +
                               $"{(enemy == null ? "gone" : aliveEnd ? enemy.GetCurrentHealth().ToString("0", CultureInfo.InvariantCulture) : "dead")}.");
            if (aliveEnd && froze)
                try { enemy.ActivateBehaviour(); } catch (Exception) { }
            yield return MoveHand(moveWas, 0.6f);
            HandRig.FakeHands = handsWere;
            testing = false;
        }

        // Test: the fake weapon hand moved to a place over that long, no swing counted meanwhile (a jump of the fake
        // hand would count as one).
        private static IEnumerator MoveHand(Vector3 to, float seconds)
        {
            holdSwings = true;
            Vector3 from = HandRig.FakeWeaponMove;
            for (float t = 0f; t < seconds; t += Time.unscaledDeltaTime)
            {
                HandRig.FakeWeaponMove = Vector3.Lerp(from, to, t / seconds);
                yield return null;
            }
            HandRig.FakeWeaponMove = to;
            for (float t = 0f; t < 0.2f; t += Time.unscaledDeltaTime) yield return null; // the tip's speed settles
            holdSwings = false;
        }
    }
}
