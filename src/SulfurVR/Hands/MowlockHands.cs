using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Weapons;
using Sonity;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Hands
{
    // The Ripox Mowlock by hand (VR only): a revolver made by a lawnmower company, whose motor spins its 20-round
    // cylinder all the time, and fires a round only when a loaded chamber lines up with the barrel.
    //
    // The game (core.cs, class Mowlock):
    // - OnSelected sets cylinderSpinning; each LateUpdate AdvanceCylinderSpin ramps cylinderSpinRate toward
    //   degreesPerChamber / (cooldown x the hold and magazine RPM multipliers) in cylinderSpinUpTime (0.75 s): one
    //   chamber per shot interval, so an RPM oil changes the spin and the fire rate together.
    // - Shoot fires only if AlignedChamberIndex (within firingAngleBuffer, 4 degrees, of a chamber) is loaded; else the
    //   shot waits up to queuedShotTimeout (0.5 s) for the next loaded one. A fired chamber stays empty until a reload.
    //   Weapon.Shoot starts cooldownRoutine: no shot for cooldown x the multipliers (bIsOnCooldown).
    // - Its spin loop sound (soundEventCylinderSpinLoop) follows the cylinder's step: it fades when the cylinder slows.
    // - The model is skinned: every part (PullCord_Handle, Cylinder, Motor...) is a SkinnedMeshRenderer on the gun's
    //   root, moved by the bones of MowlockRig: the handle by PullCordBone, the drum by Cylinder2ndBone
    //   (cylinderTransform), the rounds in it are magBulletGameObjects. Moving a part's own transform shows nothing,
    //   and its transform or mesh bounds say nothing of where it is drawn: its vertices in its bone's space do
    //   (HandRig.SkinBoneBox). The first headset test moved the handle's renderer (nothing seen) and measured the drum
    //   from the renderer's frame (23 cm, misplaced: the touch never fired).
    // - Only the first draw of a Mowlock (NeedsCocking) plays MowlockRig_Equip1st, where the character pulls the cord:
    //   PullCordBone goes out with the game's cord line (BezierArm "Cord" under it), and its two PlayMiscClip events
    //   are the cord's sounds. Later draws play the short Equip.
    //
    // In VR:
    // 1. Drawn, the motor waits for the cord: the cylinder stands still and the trigger only clicks. The free hand takes
    //    the handle (its grip, near it) and yanks it away: 18 cm from where it was taken (a real 22 cm yank clears it),
    //    12 of them in the last 0.3 s. The handle's bone follows the palm, with the game's own cord line behind it (the
    //    mod's thin line if the game's does not fit). The motor starts with the game's cord sounds (held back at the
    //    draw, played at the pull) and its spin-up, the handle snaps back. A slower pull only sputters (the cylinder
    //    lurches, the first cord sound); the second sputter starts it. Never a wait in a fight: a second trigger press,
    //    or 4 s, starts it anyway (as the flat game does). Lore: the gun is a lawnmower; on a flat screen the character
    //    pulls the cord himself.
    // 2. The cylinder in the free hand, like a revolver's drum: the free trigger pressed with the palm on it grabs it.
    //    Held still, it stops on a chamber (a soft detent), so a loaded one can be lined up and fired; turned, it follows
    //    the hand either way; let go, it keeps its spin and eases back to the motor's speed (no snap). Spun faster than
    //    the motor, it fires faster in proportion, up to twice the normal rate: the cooldown is cut short meanwhile, and
    //    a loaded chamber that passed the barrel between two frames still counts as lined up. A click in the free hand
    //    per chamber while held. The free trigger is the game's aim (ADS) elsewhere: on the cylinder it is the hand's.
    // 3. The rev, once the motor runs: the free hand can still take the handle (its grip, nearer the handle than the
    //    two-hand grip spot, so the two-hand hold keeps the gun's front) and yank it, the same quick pull as the start.
    //    Like opening a mower's throttle: the cylinder whirls up to 4x the motor's speed (0.12 s time constant), holds
    //    1 s, then eases back to the motor over 2 s. Another quick yank tops it up by 1x, to 5x at most, and never past
    //    800 deg/s (705 for the motor's 141; an RPM oil raises the motor: under 9 degrees a frame at 90 Hz, half a
    //    chamber's 18, so the 20 chambers never seem to turn backward). The grip must be pressed at the handle (0.2 s
    //    at most before taking it), not carried there from a press beside the gun. The handle stays in the hand (back within 8 cm of where it was taken rearms the next yank) and reels
    //    back once let go. A slow pull does nothing. Faster fire as in 2, its cap raised from 2x to 3x while revved
    //    (back to 2x while the gun is held with both hands: braced aim and 3x together would be too much):
    //    the 20-round cylinder is the budget (a rev only spends it sooner, the reload is the game's), a rev is short and
    //    costs the free hand (no two-hand hold meanwhile), and each shot keeps its own recoil; 3x is a burst that feels
    //    like the motor's roar without turning the gun into a hose. Feedback: the game's cord sounds at each yank, its
    //    spin loop (at full, it follows the step), a hard kick in both hands (0.1 s, nothing over it), then a buzz in the
    //    gun hand that follows the spin (none while paused or in a menu). Grabbing the cylinder ends the rev (the hand takes over, as it does from the motor), as do a reload,
    //    putting the gun away, a stalled motor, death, a level change, or the gun out of the hand for 0.3 s.
    // Flat play is untouched; enemies' Mowlocks too. Setting: MowlockRipCord (off: the motor starts by itself and there
    // is no cord to rev it; the cylinder can still be spun).
    [DefaultExecutionOrder(10020)] // after HandRig (10010): the gun is in the hand when the handle and the cylinder are placed
    internal sealed class MowlockHands : MonoBehaviour
    {
        private enum Motor { Running, Waiting }

        // The cord (metres, as drawn: the gun and the hands are human size).
        private const float GrabRadius = 0.14f;   // the free palm this near the handle, its grip pressed: taken
        private const float EatRadius = 0.2f;     // this near, while the motor waits, the free grip is the cord's
        private const float GripFresh = 1.5f;     // the grip pressed at most this long before the hand gets there
        private const float PullLength = 0.18f;   // the pull that counts, from where the handle was taken
        private const float QuickGain = 0.12f, QuickWindow = 0.3f; // of which this much within the last 0.3 s: quick
        private const float Rearm = 0.08f;        // back within this of where it was taken: the next pull counts again
        private const float MaxCord = 0.6f;       // the handle slips out of the hand past this
        private const float RetractTime = 0.15f, StaleRelease = 0.4f, SnapTime = 0.08f;
        private const float DrawHold = 1.75f;     // the first draw's clip (1.68 s) pulls the handle itself: held at rest through it
        private const float SputterKick = 0.6f, CoastTime = 0.6f; // a sputter's lurch (times the motor's speed), its coast
        // The cylinder in the hand (metres; rates in degrees a second).
        private const float TouchMargin = 0.04f, AlongMargin = 0.04f, LeaveMargin = 0.1f;
        private const float TrigOn = 0.5f, TrigOff = 0.3f, TrigFresh = 0.4f; // the free trigger, pressed this recently
        private const float GrabRate = 30f;        // how fast the held cylinder takes the hand's speed (1/s)
        private const float MaxFlick = 4f;         // spun by hand up to 4 times the motor's speed, either way
        private const float DetentBelow = 0.35f, DetentRate = 14f; // slower than this (times the motor's): settles on a chamber
        private const float CoastTau = 0.5f, CoastDone = 0.03f, WaitTau = 0.5f;
        private const float MaxBoost = 2f, FlickWindow = 0.12f;
        // The rev (times the motor's speed; game seconds): the first quick yank's throttle, each further yank's top-up,
        // the cap, the hold at full throttle after the last yank, the ease back to the motor, the cylinder's whirl-up.
        private const float RevKick = 4f, RevStep = 1f, RevCap = 5f, RevHold = 1f, RevEase = 2f, RevRiseTau = 0.12f;
        private const float RevFireCap = 3f;   // the fire factor's cap while revved (MaxBoost otherwise): see the header
        private const float RevLostGrace = 0.3f; // the gun out of the hand this long (unscaled) ends the rev
        // Never faster than this (deg/s), whatever an RPM oil makes of the motor's speed: under 9 degrees a frame at
        // 90 Hz, half a chamber's 18, so the 20 chambers never seem to turn backward.
        private const float RevMaxRate = 800f;
        private const float RevGripFresh = 0.2f; // the motor running: the grip pressed at most this long before the handle is taken
        private const float RevKickTime = 0.1f;  // the yank's kick (unscaled): no buzz or cord pulse over it meanwhile
        /// <summary>The motor starts by itself after this long waiting (game time, not counting a held handle); 0 never.</summary>
        internal static float AutoStart = 4f;

        private static Mowlock bound;
        private static bool boundEver;
        private static Motor state = Motor.Running;
        private static float selectedAt, waitClock, startedAt = -9f;
        private static int presses, sputters;
        private static bool waitedThisDraw;

        // The handle: its renderer, the bone that draws it, where the mesh's middle is in that bone's space, the bone's
        // rest pose under its parent (the gun's body), found once per gun instance (the game reuses it).
        private static Renderer handleRenderer, cylRenderer;
        private static Transform handleBone;
        private static Vector3 handleCenter, restLocalPos;
        private static Quaternion restLocalRot = Quaternion.identity;
        private static bool handleDirty, idleLearned;
        private static int wroteFrame = -9;
        private static float gamePull;                       // how far the game's draw animation moved the handle (m)
        private static bool gamePullLogged;
        private static string bindText = "";

        // The cylinder, in its own (spinning) frame: the spin axis goes through its origin.
        private static Vector3 axisN = Vector3.forward, perpN = Vector3.up;
        private static float centerAlong, halfLocal = 0.03f, radiusLocal = 0.03f;

        // The game's cord sounds (its draw animation's events: sound events named for the cord, and PlayMiscClip ids).
        private struct CordSound { public SoundEvent Se; public int Misc; public float T, V; }
        private static readonly List<CordSound> cordSounds = new List<CordSound>();
        private static int replayNext = -1, replayEnd;
        private static float replayAt;
        private static bool replaying;
        private static float cordPlayedAt = -9f; // game time the cord sounds were last played by the mod

        // The cord in the hand.
        private static bool grabbed, armed, retracting, wasDown, nearHandle;
        private static float gripDownAt = -9f, staleSince = -1f, retractAt, maxPull, grabAt;
        private static Vector3 grabLocal, snapLocal, retractFrom; // the handle's frame (its bone's parent)
        private const int Samples = 48;
        private static readonly float[] sampleT = new float[Samples], sampleD = new float[Samples];
        private static int sampleHead, sampleCount;
        private static int tickFrame = -1;
        private static bool lastUi = true;

        // The cord line: the game's own (BezierArm under the handle's bone), else a thin one drawn by the mod.
        private static BezierArm cordArm;
        private static bool cordChecked, cordGameOk, cordShown, cordWasActive;
        private static LineRenderer cord;
        private static Material cordMat;

        // The cylinder in the hand.
        private static bool trigLatched = true, trigDown, eatAim, cylHeld, coasting, havePrev;
        private static float trigDownAt = -9f, handRate, holdSince, coastSince, rateAtHold, rateMin, rateMax, releaseRate;
        private static int clicksPending, clicks;
        private static Vector3 prevLocal;
        private const int FlickSamples = 16;
        private static readonly float[] flickT = new float[FlickSamples], flickW = new float[FlickSamples];
        private static int flickHead, flickCount;
        // Faster fire while it spins faster than the motor: this frame's factor, the cylinder's sweep this frame.
        private static float boostNow = 1f, lastShotAt = -9f, minGap;
        private static int sweepFrame = -9, sweptFrame = -9, boostedShots, sweptShots, cutShots;
        private static float sweepFrom, sweepStep;
        private static bool cdBefore;
        // The rev: on, its throttle at the last yank, when (game time) it was last yanked and first, yanks, its peak.
        private static bool revving, grabRev;
        private static float revPeak = 1f, revAt, revSince, revPeakRate, revLostSince = -1f, revKickAt = -9f;
        private static int revYanks;

        // Test hooks (null headset).
        internal static bool FakeActive => fakeMode != Fake.None;
        private enum Fake { None, Pull, Touch, Push }
        private static Fake fakeMode;
        private static bool fakeGrip, fakeTrig;
        private static float fakeT0, fakeCm, fakeSecs, fakeHold, fakeRate;
        private static Vector3 fakeDirLocal;
        private const float FakePress = 0.2f;

        /// <summary>The free grip belongs to the Mowlock: the hand holds the cord or the cylinder, or is near the handle
        /// while the motor waits.</summary>
        public static bool EatsGrip => grabbed || nearHandle || cylHeld;

        /// <summary>The free trigger is the cylinder's (the game's aim must not see it).</summary>
        public static bool EatsAim => cylHeld || eatAim;

        /// <summary>The free hand holds the cord handle or the cylinder (no two-hand glint meanwhile).</summary>
        public static bool Grabbed => grabbed || cylHeld;

        /// <summary>The Mowlock's cord handle (pulled away from the gun: never a stray mesh for the hand rig).</summary>
        public static bool IsHandle(Renderer r) => r != null && (object)r == handleRenderer;

        private void Awake()
        {
            Dev.DevCommands.Register("mowlock", Command);
        }

        public static void Patch(Harmony h)
        {
            var t = typeof(Mowlock);
            var sel = AccessTools.Method(t, nameof(Mowlock.OnSelected));
            var unsel = AccessTools.Method(t, nameof(Mowlock.OnUnselected));
            var spin = AccessTools.Method(t, "AdvanceCylinderSpin");
            var shoot = AccessTools.Method(t, nameof(Mowlock.Shoot), System.Type.EmptyTypes);
            if (sel == null || unsel == null || spin == null || shoot == null)
            {
                Plugin.Log.LogWarning("Mowlock: the game's cylinder code was not found (an update?): the Mowlock stays as on a flat screen.");
                return;
            }
            h.Patch(sel, postfix: new HarmonyMethod(typeof(MowlockHands), nameof(AfterSelected)));
            h.Patch(unsel, postfix: new HarmonyMethod(typeof(MowlockHands), nameof(AfterUnselected)));
            h.Patch(spin, prefix: new HarmonyMethod(typeof(MowlockHands), nameof(Spin)));
            h.Patch(shoot, prefix: new HarmonyMethod(typeof(MowlockHands), nameof(BeforeShoot)),
                    postfix: new HarmonyMethod(typeof(MowlockHands), nameof(AfterShoot)));
            var aligned = AccessTools.Method(t, "AlignedChamberIndex");
            var update = AccessTools.Method(t, nameof(Mowlock.HandleShootingUpdate));
            if (aligned != null) h.Patch(aligned, postfix: new HarmonyMethod(typeof(MowlockHands), nameof(AfterAligned)));
            if (update != null) h.Patch(update, prefix: new HarmonyMethod(typeof(MowlockHands), nameof(BeforeShootingUpdate)));
            if (aligned == null || update == null) Plugin.Log.LogWarning("[mowlock] the game's chamber or cooldown code was not found: a hand-spun cylinder fires at the normal rate.");
            var s1 = AccessTools.Method(typeof(Weapon), nameof(Weapon.PlaySoundEvent2DIfPlayer));
            var s2 = AccessTools.Method(typeof(Weapon), nameof(Weapon.PlaySoundEvent2DIfPlayerVolume));
            var s3 = AccessTools.Method(typeof(Weapon), nameof(Weapon.PlayMiscClip));
            if (s1 != null) h.Patch(s1, prefix: new HarmonyMethod(typeof(MowlockHands), nameof(MuteDrawCord)));
            if (s2 != null) h.Patch(s2, prefix: new HarmonyMethod(typeof(MowlockHands), nameof(MuteDrawCord)));
            if (s3 != null) h.Patch(s3, prefix: new HarmonyMethod(typeof(MowlockHands), nameof(MuteDrawMisc)));
        }

        // ---- The game's hooks

        private static void AfterSelected(Mowlock __instance)
        {
            if (!VR.XRBoot.Active || __instance == null || __instance.owner == null || !__instance.owner.isPlayer) return;
            EndRev("the gun was drawn again");
            if ((object)__instance != bound || !boundEver) Bind(__instance);
            DropHand(quiet: true);
            selectedAt = Time.time;
            gamePull = 0f;
            gamePullLogged = false;
            waitedThisDraw = false;
            lastShotAt = -9f;
            boostNow = 1f;
            if (VRConfig.MowlockRipCord.Value && !__instance.isBeamgun && handleBone != null) Wait("drawn");
            else
            {
                state = Motor.Running;
                startedAt = -9f;
            }
        }

        private static void AfterUnselected(Mowlock __instance)
        {
            if ((object)__instance != bound) return;
            EndRev("the gun was put away");
            DropHand(quiet: true);
            RestoreHandle();
            state = Motor.Running;
            replayNext = -1;
            boostNow = 1f;
        }

        // The cylinder's spin, while the motor waits (it coasts to a stop), the free hand holds it, or it coasts back to
        // the motor's speed after the hand let go. Otherwise, and during a reload (the game settles it on a chamber),
        // the game's own code runs.
        private static bool Spin(Mowlock __instance)
        {
            var m = __instance;
            if ((object)m != bound) return true;
            boostNow = 1f;
            if (!VR.XRBoot.Active || !m.cylinderSpinning) return true;
            if (m.isReloading || m.CurrentAnimationType == WeaponState.Reload)
            {
                if (coasting) EndCoast("a reload");
                EndRev("a reload");
                return true;
            }
            if (state == Motor.Running && !cylHeld && !coasting && !revving) return true;

            float dt = Time.deltaTime;
            float target = Target(m);
            m.cylinderSpinTargetRate = target; // the spin sound's loudness is measured against it
            float rate = m.cylinderSpinRate;
            float step, throttle = 1f;
            if (cylHeld)
            {
                // In the hand: it follows the hand's own turn about its axis, the motor slipping under the grip.
                rate += (handRate - rate) * (1f - Mathf.Exp(-GrabRate * dt));
                rate = Mathf.Clamp(rate, -MaxFlick * target, MaxFlick * target);
                step = rate * dt;
                // Nearly still in the hand: it settles on the nearest chamber, as on a real cylinder's detent, so the
                // chamber the hand stops on lines up with the barrel (the game fires within 4 degrees of it).
                if (Mathf.Abs(rate) < DetentBelow * target)
                {
                    float dpc = m.degreesPerChamber;
                    float off = Mathf.Repeat(m.cylinderSpinAngle + 0.5f * dpc, dpc) - 0.5f * dpc;
                    step -= off * Mathf.Min(1f, DetentRate * dt);
                }
            }
            else if (state == Motor.Waiting)
            {
                // No motor: a flywheel's friction, to a stop.
                rate = Mathf.MoveTowards(rate * Mathf.Exp(-dt / WaitTau), 0f, target / CoastTime * 0.5f * dt);
                step = rate * dt;
            }
            else if (revving)
            {
                // Revved by the cord: the cylinder whirls up to the throttle (the motor overpowers a backward coast),
                // holds, follows it back down to the motor's speed.
                throttle = Throttle();
                float goal = Mathf.Max(target, Mathf.Min(target * throttle, RevMaxRate)); // never under the motor's own speed
                rate = goal + (rate - goal) * Mathf.Exp(-dt / RevRiseTau);
                if (throttle <= 1f && Mathf.Abs(rate - target) < CoastDone * target) rate = target;
                step = rate * dt;
                if (Mathf.Abs(rate) > revPeakRate) revPeakRate = Mathf.Abs(rate);
            }
            else
            {
                // Let go: it keeps its spin and eases back to the motor's speed (either way, through a stop if spun back).
                rate = target + (rate - target) * Mathf.Exp(-dt / CoastTau);
                if (Mathf.Abs(rate - target) < CoastDone * target) rate = target;
                step = rate * dt;
            }

            float before = m.cylinderSpinAngle;
            m.cylinderSpinRate = rate;
            m.cylinderSpinDebt = 0f; // the game's own after-shot correction: the hand or the coast decides here
            // The game reads the step for its spin sound's loudness (silent unless positive) and its casing ejects (a
            // countdown in degrees): spun backward, both still go forward.
            m.cylinderSpinStep = Mathf.Abs(step);
            m.cylinderSpinAngle = Mathf.Repeat(before + step, 360f);
            m.topChamberIndex = (m.topChamberStartIndex + Mathf.FloorToInt(m.cylinderSpinAngle / m.degreesPerChamber)) % m.chamberLoaded.Length;
            sweepFrame = Time.frameCount;
            sweepFrom = before;
            sweepStep = step;
            if (state == Motor.Running && Mathf.Abs(rate) > target) boostNow = Mathf.Min(revving && !TwoHand.Holding ? RevFireCap : MaxBoost, Mathf.Abs(rate) / target);
            if (cylHeld && Notch(m, before) != Notch(m, m.cylinderSpinAngle)) clicksPending++;
            if (coasting && rate == target) EndCoast("back at the motor's speed");
            if (revving && throttle <= 1f && rate == target) EndRev("back at the motor's speed");
            return false;
        }

        // The rev's throttle now (times the motor's speed): held after the last yank, then eased back to 1.
        private static float Throttle()
        {
            float t = Time.time - revAt;
            if (t <= RevHold) return revPeak;
            float u = (t - RevHold) / RevEase;
            return u >= 1f ? 1f : Mathf.Lerp(revPeak, 1f, Mathf.SmoothStep(0f, 1f, u));
        }

        // The chamber nearest the barrel, modulo the chambers: the angle's 360-to-0 wrap is not a click.
        private static int Notch(Mowlock m, float angle)
        {
            int n = m.chamberLoaded.Length;
            return (Mathf.FloorToInt((angle + 0.5f * m.degreesPerChamber) / m.degreesPerChamber) % n + n) % n;
        }

        // The motor's speed: one chamber per shot interval (the gun's cooldown with its RPM multipliers: oils included).
        private static float Target(Mowlock m) =>
            m.degreesPerChamber / Mathf.Max(1e-3f, m.cooldown * m.holdRpmCdMultiplier * m.ammoInMagCdMultiplier);

        private static float Cooldown(Mowlock m) => m.cooldown * m.holdRpmCdMultiplier * m.ammoInMagCdMultiplier;

        // Spun fast by hand, a chamber can cross the barrel's 8-degree window between two frames: a loaded one the
        // cylinder swept past this frame counts as lined up (the nearest to where it is now).
        private static void AfterAligned(Mowlock __instance, ref int __result)
        {
            var m = __instance;
            if ((object)m != bound || sweepFrame != Time.frameCount || Mathf.Abs(sweepStep) <= m.firingAngleBuffer) return;
            if (__result >= 0 && m.chamberLoaded[__result]) return;
            float dpc = m.degreesPerChamber;
            int n = m.chamberLoaded.Length;
            float a1 = sweepFrom + sweepStep;
            float lo = Mathf.Min(sweepFrom, a1), hi = Mathf.Max(sweepFrom, a1);
            int best = -1;
            float bestD = float.MaxValue;
            for (int k = Mathf.CeilToInt(lo / dpc); k <= Mathf.FloorToInt(hi / dpc); k++)
            {
                int i = ((m.topChamberStartIndex + k) % n + n) % n;
                float d = Mathf.Abs(a1 - k * dpc);
                if (m.chamberLoaded[i] && d < bestD) { best = i; bestD = d; }
            }
            if (best < 0) return;
            __result = best;
            sweptFrame = Time.frameCount;
        }

        // Spun faster than the motor: the game's one-shot-per-cooldown is cut to the cooldown over the spin's lead
        // (at most twice the normal fire rate), so the faster cylinder fires faster.
        private static void BeforeShootingUpdate(Mowlock __instance)
        {
            var m = __instance;
            if ((object)m != bound || boostNow <= 1.001f || !m.bIsOnCooldown || !VR.XRBoot.Active) return;
            if (Time.time - lastShotAt < Cooldown(m) / boostNow) return;
            if (m.rpmCooldownRoutine != null) m.StopCoroutine(m.rpmCooldownRoutine);
            m.rpmCooldownRoutine = null;
            m.bIsOnCooldown = false;
            cutShots++;
        }

        // The trigger with the motor off: a dry click (the game's own) and a nudge in the free hand toward the cord; a
        // second press starts the motor (the flat game's own pull: never a wait in a fight).
        private static bool BeforeShoot(Mowlock __instance)
        {
            if ((object)__instance != bound) return true;
            cdBefore = __instance.bIsOnCooldown;
            if (state != Motor.Waiting || !VR.XRBoot.Active) return true;
            if (__instance.isBeamgun) { Start("the gun fires a beam (no cylinder to wait for)", false); return true; }
            // The game's queued shot calls Shoot without the trigger: never a press. The same press, held: counted once.
            if (!__instance.bIsTriggerActive || __instance.bWasTriggerActive) { __instance.waitingForLoadedChamber = false; return false; }
            presses++;
            bool lh = VRConfig.LeftHanded;
            if (presses >= 2)
            {
                Start("by a second trigger press", false);
                return false;
            }
            __instance.SoundClickPlay();
            SteamVRInput.Haptic(lh, 0.02f, 0.3f, 200f);
            SteamVRInput.Haptic(!lh, 0.05f, 0.45f, 90f);
            Plugin.Log.LogInfo("[mowlock] trigger pressed with the motor off: a dry click, no shot (pull the cord; the next press starts it).");
            return false;
        }

        // A shot fired (its cooldown started): counted for the hand-spun cylinder's report.
        private static void AfterShoot(Mowlock __instance)
        {
            var m = __instance;
            if ((object)m != bound || cdBefore || !m.bIsOnCooldown) return;
            float now = Time.time;
            if (boostNow > 1.001f)
            {
                boostedShots++;
                if (lastShotAt > 0f) minGap = Mathf.Min(minGap, now - lastShotAt);
            }
            if (sweptFrame == Time.frameCount) sweptShots++;
            lastShotAt = now;
        }

        // The game's own cord sounds at the draw: not while the motor waits for the hand (they play at the pull).
        private static bool MuteDrawCord(Weapon __instance, SoundEvent soundEvent)
        {
            if (soundEvent == null || !HoldBack(__instance)) return true;
            foreach (var c in cordSounds)
                if (c.Se == soundEvent)
                {
                    if (Dev.TestMode.Active) Plugin.Log.LogInfo($"[mowlock] the draw's cord sound {soundEvent.name} held back until the hand pulls the cord.");
                    return false;
                }
            return true;
        }

        private static bool MuteDrawMisc(Weapon __instance, int clipID)
        {
            if (!HoldBack(__instance)) return true;
            foreach (var c in cordSounds)
                if (c.Se == null && c.Misc == clipID)
                {
                    if (Dev.TestMode.Active) Plugin.Log.LogInfo($"[mowlock] the draw's cord sound (misc clip {clipID}) held back until the hand pulls the cord.");
                    return false;
                }
            return true;
        }

        private static bool HoldBack(Weapon w)
        {
            // Also after an early start within the draw (a second trigger press): the cord was heard then, not twice.
            if (replaying || (object)w != bound || Time.time - selectedAt > 2.5f || bound.isReloading || bound.CurrentAnimationType == WeaponState.Reload) return false;
            return state == Motor.Waiting || cordPlayedAt >= selectedAt;
        }

        // ---- The motor

        private static void Wait(string why)
        {
            EndRev("the motor stalled");
            state = Motor.Waiting;
            waitedThisDraw = true;
            coasting = false;
            bound.waitingForLoadedChamber = false; // a shot the game had queued must not count as a trigger press
            waitClock = 0f;
            presses = 0;
            sputters = 0;
            replayNext = -1;
            Plugin.Log.LogInfo($"[mowlock] {bound.name} {why}: the motor waits for the cord (the free hand's grip on the handle, " +
                               $"then a yank of {PullLength * 100f:0} cm from there); a second trigger press{(AutoStart > 0f ? $" or {AutoStart:0.#} s" : "")} starts it anyway.");
        }

        private static void Start(string how, bool byHand)
        {
            if (state == Motor.Running || bound == null) return;
            state = Motor.Running;
            startedAt = Time.unscaledTime;
            PlayCord(false);
            if (byHand) SteamVRInput.Haptic(!VRConfig.LeftHanded, 0.09f, 0.9f, 55f);
            Plugin.Log.LogInfo($"[mowlock] motor started {how}: the cylinder spins up to {Target(bound):0} deg/s " +
                               $"({cordSounds.Count} cord sound(s) of the game's draw played; {presses} dry press(es), {sputters} sputter(s) before).");
        }

        // A weak pull: the motor coughs (the cylinder lurches and coasts, the first cord sound). The second one catches.
        private static void Sputter(string how)
        {
            sputters++;
            if (sputters >= 2) { Start(how + ", the second weak pull: it caught", true); return; }
            bound.cylinderSpinRate += SputterKick * Target(bound);
            PlayCord(true);
            SteamVRInput.Haptic(!VRConfig.LeftHanded, 0.06f, 0.5f, 45f);
            SteamVRInput.Haptic(VRConfig.LeftHanded, 0.1f, 0.35f, 50f);
            Plugin.Log.LogInfo($"[mowlock] the motor sputtered ({how}): pull faster ({QuickGain * 100f:0} cm within {QuickWindow:0.0} s), or once more.");
        }

        // Why the motor cannot be revved now (null: it can).
        private static string RevBlocked()
        {
            if (bound == null) return "no Mowlock bound";
            if (!VRConfig.MowlockRipCord.Value) return "the setting MowlockRipCord is off";
            if (state != Motor.Running) return "the motor is not running (a quick pull starts it)";
            if (bound.isBeamgun) return "the gun fires a beam (no cylinder)";
            if (!bound.cylinderSpinning) return "the cylinder is not spinning";
            if (bound.isReloading || bound.CurrentAnimationType == WeaponState.Reload) return "a reload";
            if (cylHeld) return "the free hand holds the cylinder";
            return null;
        }

        // A quick yank with the motor running: the throttle opens (or is topped up), the cord sounds play.
        private static bool Rev(string how, bool byHand)
        {
            string no = RevBlocked();
            if (no != null)
            {
                Plugin.Log.LogInfo($"[mowlock] no rev ({how}): {no}.");
                return false;
            }
            float target = Mathf.Max(1f, Target(bound));
            float was = revving ? Throttle() : 1f;
            if (!revving)
            {
                if (coasting) EndCoast("revved up by the cord");
                revving = true;
                revSince = Time.time;
                revYanks = 0;
                revPeakRate = Mathf.Abs(bound.cylinderSpinRate);
                revLostSince = -1f;
                boostedShots = sweptShots = cutShots = 0;
                minGap = 9f;
            }
            revPeak = Mathf.Min(RevCap, Mathf.Max(RevKick, was + RevStep));
            revAt = Time.time;
            revYanks++;
            PlayCord(false);
            bool lh = VRConfig.LeftHanded;
            // A hard kick: the cord in the free hand, the motor roaring in the gun hand.
            SteamVRInput.Haptic(!lh, byHand ? 0.1f : 0.06f, 1f, 50f);
            SteamVRInput.Haptic(lh, 0.08f, 0.85f, 65f);
            revKickAt = Time.unscaledTime;
            Plugin.Log.LogInfo($"[mowlock] revved {how}: throttle {was:0.00}x -> {revPeak:0.00}x the motor's {target:0} deg/s (cylinder at {bound.cylinderSpinRate:0} now; " +
                               $"held {RevHold:0.#} s, eased back over {RevEase:0.#} s; fire up to {RevFireCap:0.#}x meanwhile), yank {revYanks} of this rev.");
            return true;
        }

        private static void EndRev(string why)
        {
            if (!revving) return;
            revving = false;
            revLostSince = -1f;
            float target = bound != null ? Mathf.Max(1f, Target(bound)) : 1f;
            Plugin.Log.LogInfo($"[mowlock] rev over ({why}) {Time.time - revSince:0.0} s after its first yank: {revYanks} quick yank(s), " +
                               $"peak {revPeakRate:0} deg/s ({revPeakRate / target:0.00}x the motor's {target:0}), {boostedShots} shot(s) faster than the motor.");
            ReportShots("revved");
        }

        private static void PlayCord(bool firstOnly)
        {
            if (cordSounds.Count == 0) return;
            cordPlayedAt = Time.time;
            replayNext = 0;
            replayEnd = firstOnly ? 1 : cordSounds.Count;
            replayAt = Time.unscaledTime;
            ReplayStep();
        }

        // The cord sounds keep their spacing from the game's animation, from the first one.
        private static void ReplayStep()
        {
            if (replayNext < 0) return;
            if (bound == null) { replayNext = -1; return; }
            float t0 = cordSounds[0].T;
            while (replayNext < replayEnd && Time.unscaledTime - replayAt >= cordSounds[replayNext].T - t0)
            {
                var c = cordSounds[replayNext++];
                replaying = true;
                try
                {
                    if (c.Se == null) bound.PlayMiscClip(c.Misc);
                    else if (c.V >= 0f) bound.PlaySoundEvent2DIfPlayerVolume(c.Se, c.V);
                    else bound.PlaySoundEvent2DIfPlayer(c.Se);
                }
                finally { replaying = false; }
            }
            if (replayNext >= replayEnd) replayNext = -1;
        }

        // ---- The free hand (each frame from the virtual gamepad, before the two-hand hold and the game's input)

        public static void Tick(bool ui)
        {
            if (tickFrame == Time.frameCount) return;
            tickFrame = Time.frameCount;
            lastUi = ui;
            bool lh = VRConfig.LeftHanded;
            float now = Time.unscaledTime;
            var grip = lh ? SteamVRInput.GripRight : SteamVRInput.GripLeft;
            bool down = grip.Down || fakeGrip || TwoHand.FakeGripHeld;
            if (down && !wasDown) gripDownAt = now;
            wasDown = down;
            // A trigger still held from a menu's laser click counts only once let go (as the virtual gamepad's latch).
            float rawTrig = lh ? SteamVRInput.Fire : SteamVRInput.Aim;
            if (ui) trigLatched = true;
            if (trigLatched && rawTrig < 0.1f) trigLatched = false;
            float trig = fakeTrig ? 1f : trigLatched ? 0f : rawTrig;
            bool tdown = trigDown ? trig > TrigOff : trig >= TrigOn;
            if (tdown && !trigDown) trigDownAt = now;
            trigDown = tdown;
            if (!trigDown) eatAim = false;
            nearHandle = false;
            if (!Live())
            {
                if (grabbed) Release("the gun went", true);
                if (cylHeld) LetGoCylinder("the gun went");
                return;
            }
            if (ui || TwoHand.Holding)
            {
                string why = ui ? "a menu" : "the gun held with both hands";
                if (grabbed) Release(why, true);
                if (cylHeld) LetGoCylinder(why);
                return;
            }
            bool fresh = FreeFresh(lh);
            if (fresh) staleSince = -1f; else if (staleSince < 0f) staleSince = now;
            // Letting go comes first: a free controller that drops out (the PS VR2's left one does) must never leave the
            // cord or the cylinder held, which would keep the free grip from the two-hand hold and the amulet.
            bool stale = staleSince >= 0f && now - staleSince > StaleRelease;
            bool placed = HandRig.Palm(!lh, out Vector3 palm);
            CordTick(down, fresh, stale, placed, palm, now);
            CylinderTick(fresh, stale, placed, palm, now);
        }

        private static void CordTick(bool down, bool fresh, bool stale, bool placed, Vector3 palm, float now)
        {
            if (handleBone == null) { if (grabbed) Release("the handle is gone", true); return; }
            if (grabbed)
            {
                if (!down) { Release("let go", false); return; }
                if (!grabRev && state != Motor.Waiting) { Release("the motor started meanwhile", true); return; }
                if (grabRev && RevBlocked() != null) { Release(RevBlocked(), true); return; }
                if (stale) { Release("the free hand's tracking was lost", false); return; }
                if (!placed) { Release("the free hand is not placed", true); return; }
            }
            if (!placed) return;
            if (!grabbed)
            {
                if (!fresh || cylHeld) return;
                float d0 = Vector3.Distance(palm, HandleRestWorld());
                if (state == Motor.Waiting)
                {
                    nearHandle = d0 < EatRadius;
                    if (down && d0 < GrabRadius && now - gripDownAt < GripFresh) Grab(palm, d0);
                }
                // The motor running: the grip pressed at the handle takes it to rev the motor (a fresh press, not one
                // carried there: a press beside the gun on its way to the front is the two-hand hold's), only nearer the
                // handle than the two-hand grip spot (that one stays the two-hand hold's), and nothing is eaten by being
                // near it.
                else if (down && d0 < GrabRadius && now - gripDownAt < RevGripFresh && !TwoHand.Pending && RevBlocked() == null
                         && (!HandRig.SupportPoint(out Vector3 front, out _) || d0 < Vector3.Distance(palm, front)))
                    Grab(palm, d0);
                return;
            }

            // The pull: from where the hand took the handle, in the gun's frame (the gun moves with the other hand).
            float d = Vector3.Distance(palm, HandleFrame.TransformPoint(grabLocal));
            if (d > MaxCord) { Release($"slipped out of the hand at the cord's end ({MaxCord * 100f:0} cm)", false); return; }
            maxPull = Mathf.Max(maxPull, d);
            // The cord's pull in the free hand, rising as it comes out.
            float u = Mathf.Clamp01(d / PullLength);
            if (Time.unscaledTime - revKickAt > RevKickTime) SteamVRInput.Haptic(!VRConfig.LeftHanded, 0.02f, 0.1f + 0.55f * u, 70f + 150f * u, false);
            sampleT[sampleHead] = now; sampleD[sampleHead] = d;
            sampleHead = (sampleHead + 1) % Samples;
            if (sampleCount < Samples) sampleCount++;
            if (d < Rearm) armed = true;
            if (!armed || d < PullLength) return;
            armed = false;
            float gain = d - MinSince(now - QuickWindow);
            string how = $"pulled {d * 100f:0} cm, {gain * 100f:0} of them in the last {QuickWindow:0.0} s, {now - grabAt:0.00} s after taking the handle";
            if (grabRev)
            {
                // The motor running: a quick yank revs it (the handle stays in the hand, back near the gun rearms it);
                // a slow pull does nothing.
                if (gain >= QuickGain) Rev("by hand: " + how, true);
                else
                {
                    SteamVRInput.Haptic(!VRConfig.LeftHanded, 0.03f, 0.25f, 70f);
                    Plugin.Log.LogInfo($"[mowlock] a slow pull with the motor running ({how}): no rev (pull faster: {QuickGain * 100f:0} cm within {QuickWindow:0.0} s).");
                }
                return;
            }
            if (gain >= QuickGain)
            {
                Start("by hand: " + how, true);
                Release("the motor caught: the handle snaps back", true);
            }
            else Sputter("a slow pull: " + how);
        }

        private static float MinSince(float t)
        {
            float min = float.MaxValue;
            for (int i = 0; i < sampleCount; i++)
            {
                int j = (sampleHead - 1 - i + Samples) % Samples;
                if (sampleT[j] < t) break;
                if (sampleD[j] < min) min = sampleD[j];
            }
            return min == float.MaxValue ? 0f : min;
        }

        private static void Grab(Vector3 palm, float d)
        {
            grabbed = true;
            grabRev = state == Motor.Running;
            armed = true;
            retracting = false;
            maxPull = 0f;
            grabAt = Time.unscaledTime;
            sampleCount = 0;
            Transform f = HandleFrame;
            grabLocal = f.InverseTransformPoint(palm);
            snapLocal = f.InverseTransformVector(HandleCenterWorld() - palm); // the handle slides into the palm from there
            if (cordArm != null) cordWasActive = cordArm.gameObject.activeSelf;
            SteamVRInput.Haptic(!VRConfig.LeftHanded, 0.04f, 0.6f, 120f);
            string front = HandRig.SupportPoint(out Vector3 sp, out _) ? $", {Vector3.Distance(palm, sp) * 100f:0} cm from the two-hand grip spot" : "";
            Plugin.Log.LogInfo($"[mowlock] the free hand took the cord handle ({d * 100f:0} cm from it{front}){(grabRev ? ": the motor runs, a quick yank revs it" : "")}.");
        }

        private static void Release(string why, bool quiet)
        {
            if (!grabbed) return;
            grabbed = false;
            if (handleBone != null && bound != null)
            {
                retracting = true;
                retractAt = Time.unscaledTime;
                retractFrom = handleBone.localPosition;
            }
            if (!quiet) SteamVRInput.Haptic(!VRConfig.LeftHanded, 0.03f, 0.3f, 80f);
            Plugin.Log.LogInfo($"[mowlock] cord handle let go ({why}; pulled {maxPull * 100f:0} cm at most from where it was taken): it reels back onto the gun.");
        }

        // The free trigger pressed with the palm on the cylinder: the hand holds it until the trigger is let go.
        private static void CylinderTick(bool fresh, bool stale, bool placed, Vector3 palm, float now)
        {
            if (cylHeld)
            {
                if (!trigDown) { LetGoCylinder("let go"); return; }
                if (stale) { LetGoCylinder("the free hand's tracking was lost"); return; }
                if (bound.isReloading || bound.CurrentAnimationType == WeaponState.Reload) { LetGoCylinder("a reload"); return; }
                if (!placed || !CylinderZone(palm, out float rad, out float along, out float radius, out float half)) { LetGoCylinder("the free hand is not placed"); return; }
                if (rad > radius + LeaveMargin || Mathf.Abs(along) > half + LeaveMargin) LetGoCylinder("the hand slipped off it");
                return;
            }
            if (!trigDown || !placed || !fresh || grabbed || now - trigDownAt > TrigFresh || bound.isReloading) return;
            if (!CylinderZone(palm, out float r0, out float a0, out float rr, out float hh)) return;
            if (Mathf.Abs(a0) <= hh + AlongMargin && r0 <= rr + TouchMargin) TakeCylinder(r0, rr);
        }

        private static bool CylinderZone(Vector3 palm, out float rad, out float along, out float radius, out float half)
        {
            rad = along = 0f;
            if (!CylinderWorld(out Vector3 c, out Vector3 axis, out radius, out half, out _)) return false;
            Vector3 r = palm - c;
            along = Vector3.Dot(r, axis);
            rad = (r - axis * along).magnitude;
            return true;
        }

        private static void TakeCylinder(float rad, float radius)
        {
            cylHeld = true;
            eatAim = true;
            havePrev = false;
            handRate = 0f; // a hand landing on it holds it still until its motion is known
            flickCount = 0;
            if (coasting) EndCoast("taken again");
            EndRev("the hand grabbed the cylinder"); // the hand takes over, as it does from the motor
            holdSince = Time.unscaledTime;
            rateAtHold = rateMin = rateMax = bound.cylinderSpinRate;
            clicks = clicksPending = 0;
            boostedShots = sweptShots = cutShots = 0;
            minGap = 9f;
            SteamVRInput.Haptic(!VRConfig.LeftHanded, 0.03f, 0.5f, 150f);
            float target = Mathf.Max(1f, Target(bound));
            Plugin.Log.LogInfo($"[mowlock] the free hand grabbed the cylinder (trigger, palm {rad * 100f:0.0} cm from its axis, radius {radius * 100f:0.0} cm): " +
                               $"it spun at {bound.cylinderSpinRate:0} deg/s, {bound.cylinderSpinRate / target * 100f:0}% of the motor's {target:0}, motor {(state == Motor.Running ? "running" : "off")}.");
        }

        // Let go: it keeps the hand's spin (the fastest of the last 0.12 s, as a flick ends slowing down) and coasts.
        private static void LetGoCylinder(string why)
        {
            if (!cylHeld) return;
            cylHeld = false;
            havePrev = false;
            clicksPending = 0;
            if (bound == null) return;
            float target = Mathf.Max(1f, Target(bound));
            float rate = bound.cylinderSpinRate, peak = FlickPeak(Time.unscaledTime);
            if (Mathf.Abs(peak) > Mathf.Abs(rate) && peak * rate >= 0f) rate = Mathf.Clamp(peak, -MaxFlick * target, MaxFlick * target);
            bound.cylinderSpinRate = rate;
            releaseRate = rate;
            coasting = state == Motor.Running && bound.cylinderSpinning && !bound.isReloading;
            coastSince = Time.unscaledTime;
            Plugin.Log.LogInfo($"[mowlock] let go of the cylinder ({why}) after {Time.unscaledTime - holdSince:0.0} s: from {rateAtHold:0} deg/s, between {rateMin:0} and {rateMax:0}, " +
                               $"{clicks} chamber click(s); released at {rate:0} deg/s ({rate / target:0.00}x the motor's {target:0}): " +
                               $"{(coasting ? "it coasts back to the motor's speed" : state == Motor.Waiting ? "the motor is off: it coasts to a stop" : "left to the game")}; " +
                               $"{boostedShots} shot(s) faster than the motor so far; {ChamberText(bound)}.");
            if (!coasting) ReportShots("held");
        }

        private static void EndCoast(string why)
        {
            if (!coasting) return;
            coasting = false;
            Plugin.Log.LogInfo($"[mowlock] the cylinder is {why} {Time.unscaledTime - coastSince:0.0} s after the hand let it go at {releaseRate:0} deg/s.");
            ReportShots("spun");
        }

        private static void ReportShots(string how)
        {
            if (boostedShots == 0 && sweptShots == 0) return;
            float cd = bound != null ? Cooldown(bound) : 0f;
            Plugin.Log.LogInfo($"[mowlock] while {how} faster than the motor: {boostedShots} shot(s) ({cutShots} cooldown(s) cut short, shortest gap " +
                               $"{(minGap < 9f ? $"{minGap:0.000} s" : "-")} against the motor's {cd:0.000} s), {sweptShots} from a chamber swept past the barrel between two frames.");
            boostedShots = sweptShots = cutShots = 0;
            minGap = 9f;
        }

        private static void PushFlick(float t, float w)
        {
            flickT[flickHead] = t; flickW[flickHead] = w;
            flickHead = (flickHead + 1) % FlickSamples;
            if (flickCount < FlickSamples) flickCount++;
        }

        private static float FlickPeak(float now)
        {
            float best = 0f;
            for (int i = 0; i < flickCount; i++)
            {
                int j = (flickHead - 1 - i + FlickSamples) % FlickSamples;
                if (now - flickT[j] > FlickWindow) break;
                if (Mathf.Abs(flickW[j]) > Mathf.Abs(best)) best = flickW[j];
            }
            return best;
        }

        // The hand leaves everything at once (put away, another gun): no reel, no log.
        private static void DropHand(bool quiet)
        {
            grabbed = false;
            retracting = false;
            nearHandle = false;
            cylHeld = false;
            eatAim = false;
            coasting = false;
            havePrev = false;
            HideCord();
        }

        private static bool Live() => bound != null && VR.XRBoot.Active && (object)HandRig.Held == bound && HandRig.HoldsGun;

        private static bool UiNow() => lastUi || Time.frameCount - tickFrame > 1 || SteamVRInput.DashboardOpen;

        private static bool FreeFresh(bool lh)
        {
            var pose = lh ? SteamVRInput.RightHand : SteamVRInput.LeftHand;
            if (pose.Valid) return !(lh ? SteamVRInput.RightHeld : SteamVRInput.LeftHeld);
            return HandRig.FakeHands;
        }

        // The handle's frame: its bone's parent (the gun's body bone), which the handle rests on.
        private static Transform HandleFrame => handleBone != null && handleBone.parent != null ? handleBone.parent : bound.transform;

        private static Vector3 HandleCenterWorld() => handleBone.TransformPoint(handleCenter);

        private static Vector3 HandleRestWorld()
        {
            Matrix4x4 m = HandleFrame.localToWorldMatrix * Matrix4x4.TRS(restLocalPos, restLocalRot, handleBone.localScale);
            return m.MultiplyPoint3x4(handleCenter);
        }

        // ---- Each frame, once the gun is in the hand

        private void LateUpdate()
        {
            if (bound == null)
            {
                if (boundEver) Unbind("the gun is gone (a level change, death)");
                return;
            }
            if (!VR.XRBoot.Active) return;
            FakeStep();
            ReplayStep();
            bool live = Live();
            if (state == Motor.Waiting && live)
            {
                if (bound.isBeamgun) Start("the gun fires a beam (no cylinder to wait for)", false);
                else if (!VRConfig.MowlockRipCord.Value) Start("the setting MowlockRipCord was turned off", false);
                else if (!grabbed && !UiNow())
                {
                    waitClock += Time.deltaTime;
                    if (AutoStart > 0f && waitClock >= AutoStart) Start($"by itself after {AutoStart:0.#} s (the cord was not pulled)", false);
                }
            }
            PlaceHandle(live);
            HoldMotion(live);
            if (revving)
            {
                // The gun gone from the hand a moment (put in a pocket, a cutscene), or the player dead: the rev ends.
                var owner = bound.owner;
                if (owner != null && owner.UnitState == PerfectRandom.Sulfur.Core.Units.UnitState.Dead) EndRev("death");
                else if (live) revLostSince = -1f;
                else if (revLostSince < 0f) revLostSince = Time.unscaledTime;
                else if (Time.unscaledTime - revLostSince > RevLostGrace) EndRev("the gun left the hand");
            }
            if (revving && live)
            {
                // Revved: a buzz in the weapon hand that follows the spin, from a hum to a roar at the cap. Not while
                // paused (the rev waits, frozen, with the game) or in a menu, nor over the yank's own kick.
                if (!UiNow() && Time.deltaTime > 0f && Time.unscaledTime - revKickAt > RevKickTime)
                {
                    float x = Mathf.Clamp01((Mathf.Abs(bound.cylinderSpinRate) / Mathf.Max(1f, Target(bound)) - 1f) / (RevCap - 1f));
                    SteamVRInput.Haptic(VRConfig.LeftHanded, 0.025f, 0.12f + 0.6f * x, 60f + 190f * x, false);
                }
            }
            // The motor catching: a rumble in the weapon hand that follows the cylinder's spin-up.
            else if (state == Motor.Running && live && Time.unscaledTime - startedAt < 0.9f)
            {
                float f = Mathf.Clamp01(bound.cylinderSpinRate / Mathf.Max(1f, Target(bound)));
                SteamVRInput.Haptic(VRConfig.LeftHanded, 0.025f, 0.12f + 0.4f * f, 45f + 100f * f, false);
            }
        }

        // The handle is drawn by its bone: held at rest while the motor waits (the first draw's clip would pull it out
        // itself), in the free palm while held, reeled back after; otherwise left to the game's animator.
        private static void PlaceHandle(bool live)
        {
            if (handleBone == null) return;
            Transform f = HandleFrame;
            float sinceSel = Time.time - selectedAt;
            // What the animator wrote this frame (it runs before LateUpdate), before the mod writes it.
            Vector3 animLocal = handleBone.localPosition;
            bool wroteLast = wroteFrame >= Time.frameCount - 1;
            if (waitedThisDraw && sinceSel <= DrawHold && !grabbed && !retracting)
            {
                float moved = f.TransformVector(animLocal - restLocalPos).magnitude;
                if (moved > gamePull) gamePull = moved;
            }
            if (waitedThisDraw && !gamePullLogged && sinceSel > DrawHold)
            {
                gamePullLogged = true;
                Plugin.Log.LogInfo($"[mowlock] the game's draw animation moved the cord handle {gamePull * 100f:0.0} cm at most (held at rest meanwhile; " +
                                   "only the first draw of a Mowlock pulls the cord).");
            }
            // The idle animation's seat for the handle, once: the rest pose comes from the prefab until then.
            if (!idleLearned && live && state == Motor.Running && !grabbed && !retracting && !wroteLast && sinceSel > DrawHold + 0.3f
                && !bound.isReloading && bound.CurrentAnimationType == WeaponState.Idle)
            {
                idleLearned = true;
                float off = f.TransformVector(animLocal - restLocalPos).magnitude;
                if (off > 0.005f)
                {
                    restLocalPos = animLocal;
                    restLocalRot = handleBone.localRotation;
                    Plugin.Log.LogInfo($"[mowlock] the idle animation seats the cord handle {off * 100f:0.0} cm from the prefab's pose: its rest is taken from the idle pose now.");
                }
                else Plugin.Log.LogInfo($"[mowlock] the idle animation seats the cord handle where the prefab does ({off * 100f:0.0} cm off).");
            }

            if (grabbed && live && HandRig.Palm(!VRConfig.LeftHanded, out Vector3 palm))
            {
                float e = Mathf.Clamp01((Time.unscaledTime - grabAt) / SnapTime);
                SetHandleCenter(palm + f.TransformVector(snapLocal) * (1f - e));
                ShowCord();
                return;
            }
            if (retracting)
            {
                float t = (Time.unscaledTime - retractAt) / RetractTime;
                if (t < 1f && live)
                {
                    float e = 1f - (1f - t) * (1f - t);
                    handleBone.localRotation = restLocalRot;
                    handleBone.localPosition = Vector3.LerpUnclamped(retractFrom, restLocalPos, e);
                    handleDirty = true;
                    wroteFrame = Time.frameCount;
                    ShowCord();
                    return;
                }
                retracting = false;
            }
            HideCord();
            if (state == Motor.Waiting || (waitedThisDraw && sinceSel < DrawHold))
            {
                handleBone.localPosition = restLocalPos;
                handleBone.localRotation = restLocalRot;
                handleDirty = true;
                wroteFrame = Time.frameCount;
                return;
            }
            RestoreHandle();
        }

        private static void SetHandleCenter(Vector3 world)
        {
            handleBone.localRotation = restLocalRot;
            handleBone.localPosition = restLocalPos;
            handleBone.position += world - handleBone.TransformPoint(handleCenter);
            handleDirty = true;
            wroteFrame = Time.frameCount;
        }

        // Back to its rest once (the animator takes it from there, if it animates it at all).
        private static void RestoreHandle()
        {
            if (!handleDirty || handleBone == null) return;
            handleBone.localPosition = restLocalPos;
            handleBone.localRotation = restLocalRot;
            handleDirty = false;
            wroteFrame = Time.frameCount;
            HideCord();
        }

        // The cord between the gun and the handle: the game's own line (the one its first draw shows) if it fits, else
        // a thin dark line in the game's own shading.
        private static void ShowCord()
        {
            if (UseGameCord())
            {
                if (!cordArm.gameObject.activeSelf) cordArm.gameObject.SetActive(true);
                cordShown = true;
                cordArm.UpdateArm(); // after the handle moved (HandRig updated it before)
                if (cord != null && cord.enabled) cord.enabled = false;
                return;
            }
            DrawCord(HandleRestWorld(), HandleCenterWorld());
        }

        private static void HideCord()
        {
            if (cordShown && cordArm != null && cordArm.gameObject.activeSelf != cordWasActive) cordArm.gameObject.SetActive(cordWasActive);
            cordShown = false;
            if (cord != null && cord.enabled) cord.enabled = false;
        }

        private static bool UseGameCord()
        {
            if (cordChecked) return cordGameOk;
            cordChecked = true;
            cordGameOk = false;
            string why;
            var lr = cordArm != null ? cordArm.lineRenderer : null;
            if (cordArm == null) why = "the gun has none";
            else if (lr == null || cordArm.point1 == null || cordArm.point2 == null || cordArm.point3 == null) why = "its line or its points are missing";
            else if (cordArm.point3.IsChildOf(handleBone)) why = $"its far end {cordArm.point3.name} rides on the handle";
            else
            {
                float w = lr.widthMultiplier * (lr.useWorldSpace ? 1f : Mathf.Abs(lr.transform.lossyScale.x));
                if (w < 0.001f || w > 0.03f) why = $"it would be {w * 1000f:0.#} mm wide";
                else
                {
                    cordGameOk = true;
                    Plugin.Log.LogInfo($"[mowlock] the cord drawn: the game's own line {cordArm.name}, from {cordArm.point1.name} to {cordArm.point3.name}, {w * 1000f:0.#} mm wide.");
                    return true;
                }
            }
            Plugin.Log.LogInfo($"[mowlock] the cord drawn: the mod's thin line (the game's cord line: {why}).");
            return false;
        }

        private static void DrawCord(Vector3 from, Vector3 to)
        {
            if (cord == null)
            {
                if (handleRenderer == null || handleRenderer.sharedMaterial == null) return;
                var go = new GameObject("SulfurVR Mowlock Cord");
                Object.DontDestroyOnLoad(go);
                cord = go.AddComponent<LineRenderer>();
                cordMat = WristGear.Tinted(handleRenderer.sharedMaterial, new Color(0.16f, 0.13f, 0.1f));
                cord.sharedMaterial = cordMat;
                cord.useWorldSpace = true;
                cord.generateLightingData = true;
                cord.positionCount = 2;
                cord.numCapVertices = 2;
                cord.widthMultiplier = 0.005f;
                cord.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                cord.receiveShadows = false;
            }
            int layer = handleRenderer != null ? handleRenderer.gameObject.layer : 0;
            if (cord.gameObject.layer != layer) cord.gameObject.layer = layer;
            bool show = (to - from).sqrMagnitude > 0.0001f;
            if (cord.enabled != show) cord.enabled = show;
            if (!show) return;
            cord.SetPosition(0, from);
            cord.SetPosition(1, to);
        }

        // The free hand holding the cylinder: its speed around the cylinder's axis, relative to the gun, turns it.
        private static void HoldMotion(bool live)
        {
            if (!cylHeld || !live) { havePrev = false; return; }
            bool lh = VRConfig.LeftHanded;
            if (!HandRig.Palm(!lh, out Vector3 palm) || !CylinderWorld(out Vector3 c, out Vector3 axis, out float radius, out _, out float sign)) { havePrev = false; return; }
            Transform pivot = bound.cylinderTransform.parent != null ? bound.cylinderTransform.parent : bound.transform;
            Vector3 local = pivot.InverseTransformPoint(palm);
            float dt = Time.deltaTime;
            if (havePrev && dt > 1e-5f)
            {
                Vector3 r = palm - c;
                Vector3 perp = r - axis * Vector3.Dot(r, axis);
                Vector3 v = pivot.TransformVector(local - prevLocal) / dt;
                float r2 = Mathf.Max(perp.sqrMagnitude, 0.64f * radius * radius);
                // Unity turns a point by +angle about an axis toward Cross(axis, point): the hand's angular speed is
                // Cross(r, v) along the axis over r squared; drawn mirrored (left-handed), the angle runs the other way.
                float w = Vector3.Dot(Vector3.Cross(perp, v), axis) / r2 * Mathf.Rad2Deg * sign;
                handRate = Mathf.Lerp(handRate, w, 1f - Mathf.Exp(-40f * dt));
                PushFlick(Time.unscaledTime, handRate);
            }
            prevLocal = local;
            havePrev = true;
            float rate = bound.cylinderSpinRate, target = Mathf.Max(1f, Target(bound));
            rateMin = Mathf.Min(rateMin, rate);
            rateMax = Mathf.Max(rateMax, rate);
            // A click per chamber under the fingers, and a light buzz while it turns (stronger while the motor fights it).
            if (clicksPending > 0)
            {
                clicks += clicksPending;
                clicksPending = 0;
                SteamVRInput.Haptic(!lh, 0.012f, 0.55f, 230f, false);
            }
            float spin = Mathf.Clamp01(Mathf.Abs(rate) / target);
            float fight = state == Motor.Running ? Mathf.Clamp01(1f - rate / target) : 0f;
            SteamVRInput.Haptic(!lh, 0.025f, 0.05f + 0.15f * spin + 0.15f * fight, 60f + 140f * spin, false);
        }

        private static bool CylinderWorld(out Vector3 c, out Vector3 axis, out float radius, out float half, out float sign)
        {
            c = axis = default;
            radius = half = 0f;
            sign = 1f;
            Transform t = bound != null ? bound.cylinderTransform : null;
            if (t == null) return false;
            Matrix4x4 m = t.localToWorldMatrix;
            c = m.MultiplyPoint3x4(axisN * centerAlong);
            Vector3 a = m.MultiplyVector(axisN);
            half = halfLocal * a.magnitude;
            axis = a.normalized;
            radius = radiusLocal * m.MultiplyVector(perpN).magnitude;
            sign = m.determinant < 0f ? -1f : 1f;
            return true;
        }

        // ---- Binding a gun instance

        private static void Bind(Mowlock m)
        {
            if (boundEver && bound != null) RestoreHandle();
            HideCord();
            bound = m;
            boundEver = true;
            handleBone = null;
            handleRenderer = cylRenderer = null;
            handleDirty = false;
            idleLearned = false;
            cordArm = null;
            cordChecked = cordShown = false;
            foreach (var r in m.GetComponentsInChildren<Renderer>(true))
            {
                if (r.name == "PullCord_Handle") handleRenderer = r;
                else if (r.name == "Cylinder" && (cylRenderer == null || r is SkinnedMeshRenderer)) cylRenderer = r;
            }
            var sb = new StringBuilder($"[mowlock] {m.name}: {m.chamberLoaded.Length} chambers, ");
            if (handleRenderer != null) BindHandle(m, sb);
            if (handleBone == null)
            {
                sb.Append("NO cord handle to move (PullCord_Handle): the motor starts by itself, ");
                Plugin.Log.LogWarning("[mowlock] the Mowlock's cord handle was not found (a game update?): its motor starts by itself, as on a flat screen.");
            }
            MeasureCylinder(m, cylRenderer, sb);
            FindCordSounds(m, sb);
            bindText = sb.ToString();
            Plugin.Log.LogInfo(bindText);
        }

        // The bone that draws the handle (the one that moves most of its vertices), the handle's middle in its space, and
        // its rest pose under its parent (from the gun's prefab), plus the game's cord line under it.
        private static void BindHandle(Mowlock m, StringBuilder sb)
        {
            Transform bone = null;
            string how;
            if (handleRenderer is SkinnedMeshRenderer s)
            {
                Transform named = null;
                foreach (var x in s.bones) if (x != null && IsCordBone(x)) { named = x; break; }
                if (HandRig.SkinBoneBox(s, out Transform b, out Bounds box))
                {
                    // The bone that moves most of it, unless one named for the cord is there: then that one.
                    bone = named != null ? named : b;
                    handleCenter = bone.InverseTransformPoint(b.TransformPoint(box.center));
                    how = named != null && named != b ? $"its vertices on {b.name}, moved by {named.name}" : "its vertices";
                }
                else
                {
                    bone = named != null ? named : s.rootBone;
                    handleCenter = bone != null ? bone.InverseTransformPoint(s.bounds.center) : Vector3.zero;
                    how = "its drawn bounds (the mesh is not readable)";
                }
            }
            else
            {
                bone = handleRenderer.transform;
                var mf = handleRenderer.GetComponent<MeshFilter>();
                handleCenter = mf != null && mf.sharedMesh != null ? mf.sharedMesh.bounds.center : Vector3.zero;
                how = "a plain mesh";
            }
            // Never the gun's root or body (a bone the cylinder hangs from), nor a part of the spinning cylinder: moving
            // it would move the whole gun. Then the handle is left to the game (the motor starts by itself).
            Transform cylT = m.cylinderTransform;
            bool body = bone == null || bone == m.transform || !bone.IsChildOf(m.transform)
                        || (cylT != null && (cylT.IsChildOf(bone) || bone.IsChildOf(cylT)));
            if (bone == null || bone == m.transform || !bone.IsChildOf(m.transform) || (body && !IsCordBone(bone)))
            {
                sb.Append($"the cord handle's bone not usable ({(bone != null ? bone.name : "none")}, {how}), ");
                Plugin.Log.LogWarning($"[mowlock] the cord handle is drawn by {(bone != null ? bone.name : "no bone")}, part of the gun's body or cylinder: " +
                                      "it is left to the game, and the motor starts by itself as on a flat screen.");
                return;
            }
            handleBone = bone;
            string path = RelPath(m.transform, bone);
            Transform pb = null;
            try
            {
                var pm = m.weaponDefinition != null && m.weaponDefinition.prefab != null ? m.weaponDefinition.prefab.GetComponentInChildren<Mowlock>(true) : null;
                if (pm != null) pb = pm.transform.Find(path);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("[mowlock] the gun's prefab was not read: " + e.Message); }
            if (pb != null) { restLocalPos = pb.localPosition; restLocalRot = pb.localRotation; }
            else { restLocalPos = bone.localPosition; restLocalRot = bone.localRotation; }
            cordArm = bone.GetComponentInChildren<BezierArm>(true);
            if (cordArm == null)
                foreach (var a in m.GetComponentsInChildren<BezierArm>(true))
                    if (a.name.IndexOf("cord", System.StringComparison.OrdinalIgnoreCase) >= 0) { cordArm = a; break; }
            sb.Append($"cord handle drawn by {path} ({how}), its rest as in the {(pb != null ? "gun's prefab" : "gun now (no prefab found)")}, " +
                      $"{(cordArm != null ? $"the game's cord line {RelPath(m.transform, cordArm.transform)} ({cordArm.point1?.name ?? "-"} to {cordArm.point3?.name ?? "-"})" : "no cord line in the gun")}, ");
        }

        private static bool IsCordBone(Transform t) => t.name.IndexOf("PullCord", System.StringComparison.OrdinalIgnoreCase) >= 0;

        private static string RelPath(Transform root, Transform t)
        {
            if (t == null || t == root) return "";
            string p = t.name;
            for (Transform x = t.parent; x != null && x != root; x = x.parent) p = x.name + "/" + p;
            return p;
        }

        // The cylinder's size in its own frame, along the spin axis and around it (the spin keeps both): from its mesh's
        // vertices in its bone's space, checked against the ring of chambers (the rounds in them, magBulletGameObjects).
        private static void MeasureCylinder(Mowlock m, Renderer cyl, StringBuilder sb)
        {
            Transform t = m.cylinderTransform;
            axisN = m.cylinderSpinAxis.sqrMagnitude > 1e-6f ? m.cylinderSpinAxis.normalized : Vector3.forward;
            perpN = Vector3.Cross(axisN, Mathf.Abs(axisN.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
            if (t == null) { sb.Append("no cylinder transform, "); return; }
            float toCm = 100f * t.localToWorldMatrix.MultiplyVector(perpN).magnitude;

            float ring = 0f, ringAlong = 0f;
            int nb = 0;
            if (m.magBulletGameObjects != null)
                foreach (var go in m.magBulletGameObjects)
                {
                    if (go == null) continue;
                    Vector3 p = t.InverseTransformPoint(go.transform.position);
                    float a = Vector3.Dot(p, axisN);
                    ringAlong += a;
                    ring += (p - axisN * a).magnitude;
                    nb++;
                }
            if (nb > 0) { ring /= nb; ringAlong /= nb; }

            bool meshOk = false;
            float mAlong = 0f, mHalf = 0f, mR = 0f;
            string meshFrom = "no mesh";
            Matrix4x4 toCyl = default;
            Bounds box = default;
            if (cyl is SkinnedMeshRenderer s && HandRig.SkinBoneBox(s, out Transform b, out box))
            {
                toCyl = t.worldToLocalMatrix * b.localToWorldMatrix;
                meshFrom = $"its mesh on {b.name}";
                meshOk = true;
            }
            else if (cyl is MeshRenderer mr && mr.GetComponent<MeshFilter>() is MeshFilter mf && mf.sharedMesh != null)
            {
                toCyl = t.worldToLocalMatrix * mr.transform.localToWorldMatrix;
                box = mf.sharedMesh.bounds;
                meshFrom = "its mesh";
                meshOk = true;
            }
            if (meshOk)
            {
                Vector3 c0 = toCyl.MultiplyPoint3x4(box.center);
                mAlong = Vector3.Dot(c0, axisN);
                float r0 = (c0 - axisN * mAlong).magnitude;
                mHalf = 0f;
                for (int i = 0; i < 3; i++)
                {
                    Vector3 e = Vector3.zero;
                    e[i] = box.extents[i];
                    Vector3 ew = toCyl.MultiplyVector(e);
                    float along = Vector3.Dot(ew, axisN);
                    mHalf += Mathf.Abs(along);
                    mR = Mathf.Max(mR, (ew - axisN * along).magnitude); // a drum's box: its sides across the axis are its radius
                }
                mR += r0;
                meshOk = mR > 1e-6f && mHalf > 1e-6f;
            }

            string from;
            if (meshOk && (nb < 3 || (mR >= 0.95f * ring && mR <= 2.5f * ring)))
            {
                centerAlong = mAlong; halfLocal = mHalf; radiusLocal = mR;
                from = meshFrom;
            }
            else if (nb >= 3)
            {
                centerAlong = meshOk ? mAlong : ringAlong;
                halfLocal = meshOk ? mHalf : 3f / toCm;
                radiusLocal = ring * 1.2f;
                from = meshOk ? "its chambers (the mesh's radius disagreed)" : "its chambers";
            }
            else
            {
                centerAlong = 0f;
                halfLocal = radiusLocal = 3f / toCm;
                from = "NOT measured (no mesh, no chambers), guessed";
            }
            if (CylinderWorld(out _, out _, out float radius, out float half, out _))
                sb.Append($"cylinder {radius * 100f:0.0} cm in radius, {2f * half * 100f:0.0} cm long, from {from} (mesh {(meshOk ? $"{mR * toCm:0.0} cm" : "-")}, " +
                          $"ring of {nb} chambers {ring * toCm:0.0} cm), ");
        }

        // The game's draw animations (clips whose name says select, equip or draw) play their sounds by events: those
        // named for the cord or the motor, and the misc clips (the first draw's cord pull) are the cord's. No other clip
        // is read (a reload's misc clips are not the cord's).
        private static void FindCordSounds(Mowlock m, StringBuilder sb)
        {
            cordSounds.Clear();
            var ctrl = m.Animator != null ? m.Animator.runtimeAnimatorController : null;
            if (ctrl == null) { sb.Append("no animator: no cord sound."); return; }
            var all = new List<(CordSound c, string name, string clip)>();
            var others = new List<string>();
            foreach (var clip in ctrl.animationClips)
            {
                if (clip == null || !IsDrawClip(clip.name)) continue;
                foreach (var ev in clip.events)
                {
                    if (ev.functionName == null) continue;
                    if (ev.functionName == "PlayMiscClip")
                        all.Add((new CordSound { Se = null, Misc = ev.intParameter, T = ev.time, V = -1f }, $"misc clip {ev.intParameter}", clip.name));
                    else if (ev.functionName.StartsWith("PlaySoundEvent") && ev.objectReferenceParameter is SoundEvent se)
                    {
                        if (!IsCordName(se.name)) { others.Add(se.name); continue; }
                        all.Add((new CordSound { Se = se, Misc = -1, T = ev.time, V = ev.functionName.EndsWith("Volume") ? ev.floatParameter : -1f }, se.name, clip.name));
                    }
                }
            }
            all.Sort((a, b) => a.c.T.CompareTo(b.c.T));
            var names = new List<string>();
            foreach (var x in all)
            {
                bool dup = false;
                foreach (var c in cordSounds) if (c.Se == x.c.Se && c.Misc == x.c.Misc) { dup = true; break; }
                if (dup) continue;
                cordSounds.Add(x.c);
                names.Add($"{x.name} ({x.clip} at {x.c.T:0.00} s)");
            }
            sb.Append(cordSounds.Count == 0 ? "no cord sound in the draw animation's events (only the spin sound at the pull)"
                : $"cord sounds: {string.Join(", ", names)}");
            sb.Append(others.Count == 0 ? "; no other draw sound." : $"; other draw sounds, left to the game: {string.Join(", ", others)}.");
        }

        private static bool IsDrawClip(string n)
        {
            n = n.ToLowerInvariant();
            return n.Contains("select") || n.Contains("equip") || n.Contains("draw");
        }

        private static bool IsCordName(string n)
        {
            n = n.ToLowerInvariant();
            return n.Contains("cord") || n.Contains("pull") || n.Contains("rip") || n.Contains("start") || n.Contains("motor") || n.Contains("mower") || n.Contains("engine");
        }

        private static void Unbind(string why)
        {
            Plugin.Log.LogInfo($"[mowlock] let go of the Mowlock ({why}).");
            EndRev(why);
            DropHand(quiet: true);
            boundEver = false;
            bound = null;
            handleBone = null;
            handleRenderer = cylRenderer = null;
            cordArm = null;
            handleDirty = false;
            state = Motor.Running;
            replayNext = -1;
            boostNow = 1f;
            fakeMode = Fake.None;
            fakeGrip = fakeTrig = false;
        }

        // ---- Reports

        // The chambers from the barrel's (aligned) one on, in firing order: # loaded, . empty.
        private static string ChamberText(Mowlock m)
        {
            int n = m.chamberLoaded.Length;
            float dpc = m.degreesPerChamber;
            float off = Mathf.Repeat(m.cylinderSpinAngle + 0.5f * dpc, dpc) - 0.5f * dpc;
            int aligned = m.AlignedChamberIndex();
            var sb = new StringBuilder(n);
            int from = aligned >= 0 ? aligned : m.topChamberIndex;
            for (int i = 0; i < n; i++) sb.Append(m.chamberLoaded[(from + i) % n] ? '#' : '.');
            return $"{(aligned >= 0 ? $"chamber {aligned} lined up ({(m.chamberLoaded[aligned] ? "loaded" : "empty")})" : "no chamber lined up")}, " +
                   $"{off:0.0} deg off the nearest; chambers from there [{sb}], ammo {m.iAmmoCurrent}, a shot waiting {m.waitingForLoadedChamber}";
        }

        private static string GunCm(Vector3 worldOffset)
        {
            if (!HandRig.GunFrame(out _, out Quaternion frame)) return $"{worldOffset.magnitude * 100f:0.0} cm";
            Vector3 v = Quaternion.Inverse(frame) * worldOffset * 100f;
            return $"{worldOffset.magnitude * 100f:0.0} cm ({v.x:0.0}, {v.y:0.0}, {v.z:0.0} in the gun's frame: x right, y up, z ahead)";
        }

        private static string GunDir(Vector3 world)
        {
            if (!HandRig.GunFrame(out _, out Quaternion frame)) return "?";
            Vector3 v = Quaternion.Inverse(frame) * world;
            return $"({v.x:0.00}, {v.y:0.00}, {v.z:0.00})";
        }

        private static string GunPoint(Vector3 world)
        {
            if (!HandRig.GunFrame(out Vector3 o, out Quaternion frame)) return "?";
            Vector3 v = Quaternion.Inverse(frame) * (world - o) * 100f;
            return $"({v.x:0.0}, {v.y:0.0}, {v.z:0.0}) cm";
        }

        private static string Info()
        {
            if (bound == null) return "no Mowlock bound (draw one: twohand gun Weapon_Mowlock)";
            var m = bound;
            float target = Target(m);
            string s = $"motor {(state == Motor.Running ? "running" : $"waiting for the cord ({waitClock:0.0} s, auto {AutoStart:0.#} s)")}, " +
                       $"held {Live()}, setting {VRConfig.MowlockRipCord.Value}; cylinder {m.cylinderSpinRate:0} deg/s (motor {target:0}, spinning {m.cylinderSpinning}), " +
                       $"angle {m.cylinderSpinAngle:0.0}; {ChamberText(m)}; dry presses {presses}, sputters {sputters}; " +
                       $"cord {(grabbed ? $"in the hand, pulled {maxPull * 100f:0} cm at most" : nearHandle ? "the free hand near it" : "at rest")}; " +
                       $"cylinder {(cylHeld ? $"in the free hand (its own {handRate:0} deg/s)" : coasting ? $"coasting from {releaseRate:0} deg/s" : "free")}, " +
                       $"{RevText()}, fire x{boostNow:0.00} (cooldown {Cooldown(m):0.000} s)";
            if (Live())
            {
                if (handleBone != null)
                    s += $"; handle on {handleBone.name}, drawn at {GunPoint(HandleCenterWorld())}, rest at {GunPoint(HandleRestWorld())} " +
                         $"({Vector3.Distance(HandleCenterWorld(), HandleRestWorld()) * 100f:0.0} cm apart), game cord {(cordArm != null ? (cordArm.gameObject.activeInHierarchy ? "shown" : "hidden") : "none")}";
                if (CylinderWorld(out Vector3 c, out Vector3 axis, out float radius, out float half, out float sign))
                {
                    s += $"; cylinder at {GunPoint(c)}, axis {GunDir(axis)}{(sign < 0f ? " (drawn mirrored)" : "")}, radius {radius * 100f:0.0} cm, {2f * half * 100f:0.0} cm long";
                    if (cylRenderer != null) s += $", {Vector3.Distance(c, cylRenderer.bounds.center) * 100f:0.0} cm from its renderer's bounds centre";
                    if (HandRig.SupportPoint(out Vector3 front, out _)) s += $", {Vector3.Distance(c, front) * 100f:0.0} cm from the two-hand grip spot";
                }
                if (HandRig.Palm(!VRConfig.LeftHanded, out Vector3 palm))
                {
                    s += $"; free palm at {GunPoint(palm)}";
                    if (CylinderZone(palm, out float rad, out float along, out _, out _)) s += $", {rad * 100f:0.0} cm from the cylinder's axis, {along * 100f:0.0} cm along it";
                }
            }
            Plugin.Log.LogInfo("[mowlock] " + s);
            return s;
        }

        // The held gun's parts, its animator (clips with their events), what the cord rides on.
        private static string Dump()
        {
            if (bound == null) return "no Mowlock bound";
            var m = bound;
            var sb = new StringBuilder("[mowlock dump] " + bindText + "\n");
            int skipped = 0;
            foreach (var t in m.GetComponentsInChildren<Transform>(true))
            {
                string n = t.name;
                if (n.StartsWith("CylinderBullet") || n.StartsWith("ExtractorCasing") || n.StartsWith("ClipBullet") || n == "9mm" || n.StartsWith("Bullet")
                    || RelPath(m.transform, t).Contains("Attachments/") || RelPath(m.transform, t).Contains("Attatchments/")) { skipped++; continue; }
                var comps = t.GetComponents<Component>();
                var names = new List<string>();
                foreach (var c in comps) if (c != null && !(c is Transform)) names.Add(c.GetType().Name);
                sb.Append($"  {RelPath(m.transform, t)} local ({t.localPosition.x:0.###}, {t.localPosition.y:0.###}, {t.localPosition.z:0.###}) {(t.gameObject.activeInHierarchy ? "" : "inactive ")}[{string.Join(", ", names)}]\n");
            }
            sb.Append($"  ({skipped} bullet, casing and attachment transforms left out)\n");
            foreach (var r in m.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (r.name == "PullCord_Handle" || r.name == "Cylinder")
                    sb.Append($"  {r.name}: root bone {(r.rootBone != null ? r.rootBone.name : "-")}, main bone " +
                              $"{(HandRig.SkinBoneBox(r, out Transform b, out Bounds bx) ? $"{b.name} (box centre {Local3(bx.center)}, size {Local3(bx.size)} in its units)" : "unknown (mesh not readable)")}\n");
            foreach (var lr in m.GetComponentsInChildren<LineRenderer>(true)) sb.Append($"  line renderer {RelPath(m.transform, lr.transform)}, {lr.positionCount} points, world space {lr.useWorldSpace}, width {lr.widthMultiplier:0.###}\n");
            foreach (var b in m.GetComponentsInChildren<BezierArm>(true)) sb.Append($"  bezier line {RelPath(m.transform, b.transform)}: {b.point1?.name ?? "-"}, {b.point2?.name ?? "-"}, {b.point3?.name ?? "-"}\n");
            var anim = m.Animator;
            if (anim != null && anim.runtimeAnimatorController != null)
            {
                sb.Append($"  animator {anim.runtimeAnimatorController.name}: parameters ");
                foreach (var p in anim.parameters) sb.Append($"{p.name}:{p.type} ");
                sb.Append('\n');
                foreach (var clip in anim.runtimeAnimatorController.animationClips)
                {
                    if (clip == null) continue;
                    sb.Append($"  clip {clip.name} {clip.length:0.00} s{(IsDrawClip(clip.name) ? " (a draw clip)" : "")}:");
                    foreach (var ev in clip.events)
                        sb.Append($" [{ev.time:0.00} {ev.functionName}{(ev.objectReferenceParameter != null ? " " + ev.objectReferenceParameter.name : "")}{(ev.intParameter != 0 ? " #" + ev.intParameter : "")}{(ev.floatParameter != 0f ? " " + ev.floatParameter.ToString("0.##", CultureInfo.InvariantCulture) : "")}]");
                    sb.Append('\n');
                }
                foreach (var b in anim.GetBehaviours<StateMachineBehaviour>()) sb.Append($"  state behaviour {b.GetType().FullName}\n");
            }
            else sb.Append("  no animator\n");
            sb.Append($"  the game's draw moved the handle {gamePull * 100f:0.0} cm at most this draw.");
            Plugin.Log.LogInfo(sb.ToString());
            return "dumped to the log";
        }

        private static string RevText()
        {
            if (!revving) return "rev off";
            float t = Time.time - revAt;
            string phase = t <= RevHold ? "held" : t < RevHold + RevEase ? "easing back" : "settling";
            return $"revved x{Throttle():0.00} ({phase}, {revYanks} yank(s), peak {revPeakRate:0} deg/s)";
        }

        // A short state line for the expect checks.
        private static string RevState()
        {
            if (bound == null) return "no Mowlock bound";
            float target = Mathf.Max(1f, Target(bound));
            return $"motor {(state == Motor.Running ? "running" : "waiting")}, {RevText()}, cylinder {bound.cylinderSpinRate:0} deg/s " +
                   $"({bound.cylinderSpinRate / target:0.00}x the motor's {target:0}){(cylHeld ? " in the free hand" : "")}, fire x{boostNow:0.00}";
        }

        private static string Local3(Vector3 v) => $"({v.x:0.000}, {v.y:0.000}, {v.z:0.000})";

        // ---- Test runs: the fake free hand pulls the cord, or grabs the cylinder with its trigger

        private static void FakeStep()
        {
            if (fakeMode == Fake.None) return;
            if (!Live()) { StopFake("no Mowlock held"); return; }
            float t = Time.unscaledTime - fakeT0;
            switch (fakeMode)
            {
                case Fake.Pull:
                {
                    if (handleBone == null) { StopFake("no handle"); return; }
                    Vector3 rest = HandleRestWorld(), dir = HandleFrame.TransformVector(fakeDirLocal).normalized;
                    if (t < 0.3f) { PutFake(rest); fakeGrip = false; }
                    else if (t < 0.4f) { PutFake(rest); fakeGrip = true; }
                    else
                    {
                        float u = Mathf.Clamp01((t - 0.4f) / Mathf.Max(0.01f, fakeSecs));
                        PutFake(rest + dir * (fakeCm / 100f * Mathf.SmoothStep(0f, 1f, u)));
                        fakeGrip = t < 0.4f + fakeSecs + fakeHold;
                        if (t > 0.4f + fakeSecs + fakeHold + 0.6f) StopFake("pull done");
                    }
                    break;
                }
                case Fake.Touch:
                case Fake.Push:
                {
                    if (!CylinderWorld(out Vector3 c, out Vector3 axis, out float radius, out _, out float sign)) { StopFake("no cylinder"); return; }
                    // On the free hand's side of the cylinder, on its surface; the trigger pressed once the hand is there.
                    Vector3 side = HandRig.GunFrame(out _, out Quaternion frame) ? frame * (VRConfig.LeftHanded ? Vector3.right : Vector3.left) : Vector3.left;
                    Vector3 perp = Vector3.ProjectOnPlane(side, axis).normalized * (0.9f * radius);
                    float tp = Mathf.Clamp(t - FakePress, 0f, fakeSecs);
                    if (fakeMode == Fake.Push) perp = Quaternion.AngleAxis(sign * fakeRate * tp, axis) * perp;
                    PutFake(c + perp);
                    fakeTrig = t >= FakePress && t < FakePress + fakeSecs;
                    if (t > FakePress + fakeSecs + 0.5f) StopFake(fakeMode == Fake.Push ? "turn done" : "hold done");
                    break;
                }
            }
        }

        private static void PutFake(Vector3 palm)
        {
            HandRig.FakeHands = true;
            HandRig.SetFakeSupport(palm, null);
        }

        private static void StopFake(string why)
        {
            if (fakeMode == Fake.None) return;
            fakeMode = Fake.None;
            fakeGrip = fakeTrig = false;
            HandRig.FakeSupportLocal = null;
            Plugin.Log.LogInfo($"[mowlock] fake free hand back ({why}).");
        }

        private static string StartFake(Fake mode)
        {
            if (!Live()) return "no Mowlock held";
            fakeMode = mode;
            fakeT0 = Time.unscaledTime;
            fakeGrip = fakeTrig = false;
            return "ok";
        }

        private static float Num(string[] a, int i, float def) =>
            a.Length > i ? float.Parse(a[i], CultureInfo.InvariantCulture) : def;

        private static string Command(string[] a)
        {
            string arg = a.Length > 0 ? a[0] : "";
            switch (arg)
            {
                case "dump": return Dump();
                case "stop":
                    if (bound == null || !Live()) return "no Mowlock held";
                    DropHand(true);
                    Wait("stalled by a test");
                    bound.cylinderSpinRate = 0f;
                    return "motor off, waiting for the cord";
                case "auto":
                    AutoStart = Num(a, 1, 4f);
                    return $"the motor starts by itself after {AutoStart:0.#} s (0: never)";
                case "pull":
                {
                    // mowlock pull <cm> <seconds> [hold s]: the fake free hand takes the handle, pulls it that far in that
                    // time, holds it there, lets go. Along the game's cord (away from its seat on the gun), else down
                    // and out to the free hand's side.
                    if (handleBone == null) return "no cord handle";
                    fakeCm = Num(a, 1, 30f); fakeSecs = Num(a, 2, 0.15f); fakeHold = Num(a, 3, 0.1f);
                    string r = StartFake(Fake.Pull);
                    if (r != "ok") return r;
                    Vector3 rest = HandleRestWorld();
                    Vector3 dir = cordArm != null && cordArm.point3 != null && !cordArm.point3.IsChildOf(handleBone) ? rest - cordArm.point3.position : Vector3.zero;
                    if (dir.sqrMagnitude < 0.0001f)
                        dir = HandRig.GunFrame(out _, out Quaternion f) ? f * (Vector3.down + (VRConfig.LeftHanded ? Vector3.right : Vector3.left)) : Vector3.down;
                    fakeDirLocal = HandleFrame.InverseTransformVector(dir.normalized);
                    string s = $"fake pull of {fakeCm:0} cm in {fakeSecs:0.00} s, held {fakeHold:0.0} s, along {GunCm(dir.normalized)}";
                    Plugin.Log.LogInfo("[mowlock] " + s);
                    return s;
                }
                case "touch":
                {
                    // mowlock touch <s>: the fake free hand grabs the cylinder (trigger) and holds it still, then lets go.
                    fakeSecs = Num(a, 1, 1.5f);
                    string r = StartFake(Fake.Touch);
                    return r == "ok" ? $"fake free hand grabs the cylinder and holds it still for {fakeSecs:0.0} s" : r;
                }
                case "push":
                case "flick":
                {
                    // mowlock push <deg/s> <s>: grabbed, turned at that rate, let go (it keeps the spin). flick <deg/s>: 0.2 s of it.
                    fakeRate = Num(a, 1, arg == "flick" ? 600f : 300f);
                    fakeSecs = arg == "flick" ? 0.2f : Num(a, 2, 1.5f);
                    string r = StartFake(Fake.Push);
                    return r == "ok" ? $"fake free hand turns the cylinder at {fakeRate:0} deg/s for {fakeSecs:0.0} s, then lets go" : r;
                }
                case "rev":
                {
                    // mowlock rev: a fake quick yank on the cord with the motor running (no hand moves): it revs or
                    // tops up the rev, with its sounds and haptics. Refused (and said why) otherwise.
                    if (bound == null || !Live()) return "no Mowlock held";
                    if (!Rev("by a test yank", false)) return "no rev: " + RevBlocked();
                    return "revved: " + RevState();
                }
                case "expect":
                {
                    // mowlock expect revved [x] | motor | waiting: fails (for "cmd!") unless the rev is on with the
                    // cylinder at x times the motor's speed or more (default 3) and the fire factor above 2 (the normal
                    // cap); or the motor runs at its own speed (within 5%), no rev, fire x1; or the motor waits.
                    string want = a.Length > 1 ? a[1] : "motor";
                    if (bound == null || !Live()) throw new System.Exception("no Mowlock held");
                    float target = Mathf.Max(1f, Target(bound));
                    float x = Mathf.Abs(bound.cylinderSpinRate) / target;
                    switch (want)
                    {
                        case "revved":
                            float min = Num(a, 2, 3f);
                            if (!revving) throw new System.Exception("no rev: " + RevState());
                            if (x < min) throw new System.Exception($"the cylinder at {x:0.00}x, under {min:0.##}x: " + RevState());
                            if (boostNow <= MaxBoost + 0.01f) throw new System.Exception($"the fire factor x{boostNow:0.00} is not above the normal cap {MaxBoost:0}x: " + RevState());
                            break;
                        case "motor":
                            if (state != Motor.Running) throw new System.Exception("the motor is not running: " + RevState());
                            if (revving) throw new System.Exception("still revved: " + RevState());
                            if (cylHeld || coasting) throw new System.Exception("the cylinder is held or coasting: " + RevState());
                            if (Mathf.Abs(x - 1f) > 0.05f) throw new System.Exception($"the cylinder at {x:0.00}x the motor's speed: " + RevState());
                            if (boostNow > 1.001f) throw new System.Exception($"the fire factor is x{boostNow:0.00}: " + RevState());
                            break;
                        case "waiting":
                            if (state != Motor.Waiting) throw new System.Exception("the motor is not waiting: " + RevState());
                            break;
                        default: throw new System.Exception("mowlock expect revved [x] | motor | waiting");
                    }
                    string ok = $"as expected ({want}): " + RevState();
                    Plugin.Log.LogInfo("[mowlock] " + ok);
                    return ok;
                }
                case "off":
                    StopFake("asked");
                    return "fake free hand back";
                default: return Info();
            }
        }
    }
}
