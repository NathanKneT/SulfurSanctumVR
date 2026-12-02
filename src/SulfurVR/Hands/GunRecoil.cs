using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Weapons;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Recoil in VR: the gun kicks up in the hand, never the view.
    //
    // The flat game lifts the camera on every shot (Weapon.PlayWeaponShootAnimation calls CameraRecoil.Recoil with the
    // weapon's kick: its KickMultiplier stat times its definition's kick power for the loaded caliber, down to 60% in a
    // long burst; a beam gun calls RecoilContinuous every physics step), and the camera sinks back once the shooting
    // stops (after a ramp of 0.75 s). The mod skips that camera motion for comfort (ComfortPatches), which left heavy
    // guns without their drawback. Here 70 % of those amounts (BaseScale: the full flat kick was "a bit strong" in the
    // headset, 2026-12-02) lift the gun and its aim instead, about the wrist, with the game's own timing: each shot's lift
    // comes in at once, nothing comes back while the shots keep coming, and the gun settles back onto the hand's aim
    // afterwards. The player holds it down with the hand. Both hands bracing a two-handed gun (TwoHand.Braced) halve
    // each kick, as the game halves the gun's own kick animation while aiming; a free hand resting on a one-handed gun
    // changes nothing.
    //
    // Haptics on fire, only in the hands that hold the gun: each kick thumps the weapon hand by its size, and the free
    // hand only while it braces a two-handed gun. The game's own shot rumble (Weapon.Shoot sends the gun's rumbleAttack
    // to GamepadRumble, a stereo rumble whose left, low motor the virtual gamepad gives the free hand) is moved onto the
    // weapon hand for the player's gun unless both hands brace it, as the stronger of its two motors (not their sum);
    // its other rumbles (explosions, hits, doors...) are left as they are.
    internal static class GunRecoil
    {
        /// <summary>The kick at the default strength against the flat game's camera kick (RecoilStrength scales it).</summary>
        public const float BaseScale = 0.7f;
        /// <summary>How far the right (or single) gun is lifted above the hand's aim right now (degrees).</summary>
        public static float Climb => right.Climb;
        /// <summary>How far the left gun (dual pistols) is lifted above the left hand's aim right now (degrees).</summary>
        public static float ClimbLeft => left.Climb;
        /// <summary>Climb for the given dual-pistol side.</summary>
        public static float ClimbFor(WeaponSide side) => side == WeaponSide.Left ? left.Climb : right.Climb;
        /// <summary>When the player's gun last fired a shot (Time.unscaledTime; a beam's steady push is not a shot): the
        /// game plays the gun's own kick animation then (its "Fire" trigger), which jolts its parts for a moment.</summary>
        public static float LastShot { get; private set; } = -10f;

        private struct Channel
        {
            public float Climb, ToApply, ToDecay, DecayTimer, HapticAt, HapticSum;
            public void Reset() { Climb = ToApply = ToDecay = DecayTimer = HapticAt = HapticSum = 0f; }
        }

        private const float MaxClimb = 35f;   // comfort: the flat camera stops at straight up, the gun stops here
        private static Channel right, left;
        private static float climbSpeed = -1f, decaySpeed = 1f, fullDecay = 0.75f; // the game's CameraRecoil settings
        private static int stepFrame = -1;

        // Test runs: each shot's kick and the bursts' drift.
        private static int shotLogs;
        private static int burstShots, burstTwo;
        private static float burstStart, lastKickAt = -1f, burstKick, burstMaxClimb, burstClimbSum;
        private static string burstGun;

        public static void Patch(Harmony h)
        {
            var r = AccessTools.Method(typeof(CameraRecoil), nameof(CameraRecoil.Recoil));
            if (r != null) h.Patch(r, prefix: new HarmonyMethod(typeof(GunRecoil), nameof(OnRecoil)));
            else Plugin.Log.LogWarning("CameraRecoil.Recoil not found: guns will not kick in VR.");
            var c = AccessTools.Method(typeof(CameraRecoil), nameof(CameraRecoil.RecoilContinuous));
            if (c != null) h.Patch(c, prefix: new HarmonyMethod(typeof(GunRecoil), nameof(OnRecoilContinuous)));
            var sh = AccessTools.Method(typeof(Weapon), nameof(Weapon.Shoot), System.Type.EmptyTypes);
            var vb = AccessTools.Method(typeof(GamepadRumble), nameof(GamepadRumble.Vibrate), new[] { typeof(GamepadRumble.RumbleStereoData), typeof(float) });
            if (sh != null && vb != null)
            {
                h.Patch(sh, prefix: new HarmonyMethod(typeof(GunRecoil), nameof(ShootStart)), finalizer: new HarmonyMethod(typeof(GunRecoil), nameof(ShootEnd)));
                h.Patch(vb, prefix: new HarmonyMethod(typeof(GunRecoil), nameof(ShotRumble)));
            }
            else Plugin.Log.LogWarning("Weapon.Shoot or GamepadRumble.Vibrate not found: a shot's rumble reaches both hands.");
        }

        // ---- The game's shot rumble, to the hands that hold the gun

        private static Weapon shooting;
        private static int shootingFrame = -1, rumbleLogs;

        private static void ShootStart(Weapon __instance) { shooting = __instance; shootingFrame = Time.frameCount; }
        // A finalizer: run even when Shoot throws, so no later rumble of the frame is taken for the shot's.
        private static System.Exception ShootEnd(System.Exception __exception) { shooting = null; return __exception; }

        private static GamepadRumble.RumbleData CombineMotors(GamepadRumble.RumbleStereoData data)
        {
            GamepadRumble.RumbleData lo = data.left, hi = data.right;
            GamepadRumble.RumbleData m = lo.amplitude > hi.amplitude ? lo : hi;
            m.duration = Mathf.Max(lo.amplitude > 0f ? lo.duration : 0f, hi.amplitude > 0f ? hi.duration : 0f);
            return m;
        }

        // Inside the player's gun's Shoot: its rumbleAttack (matched to the gun's definition, once a shot), whose left
        // (low) motor would reach the free hand. Unless both hands brace a two-handed gun, it goes to the right (high)
        // motor, the weapon hand's, as the stronger of the two motors with the longer of their durations: the weapon hand
        // feels about what one hand felt before, not both motors added up.
        private static void ShotRumble(GamepadRumble __instance, ref GamepadRumble.RumbleStereoData data, float multiplier)
        {
            if (!VR.XRBoot.Active || __instance == null || shooting == null || shootingFrame != Time.frameCount) return;
            var gun = shooting;
            if (gun != HandRig.Held || !HandRig.HoldsGun || gun.weaponDefinition == null || !Same(data, gun.weaponDefinition.rumbleAttack)) return;
            shooting = null; // this shot's rumble: done
            if (HandRig.IsDual)
            {
                bool wantLeft = HandRig.DualSide == WeaponSide.Left;
                bool putInLeftMotor = wantLeft != VRConfig.LeftHanded;
                GamepadRumble.RumbleData m = CombineMotors(data);
                if (putInLeftMotor) { data.left = m; data.right.amplitude = 0f; }
                else { data.right = m; data.left.amplitude = 0f; }
                if (Dev.TestMode.Active && rumbleLogs++ < 200)
                    Plugin.Log.LogInfo($"[haptic] {gun.name} fired ({HandRig.DualSide}): dual shot rumble routed to {(wantLeft ? "left" : "right")} hand.");
                return;
            }
            bool braced = TwoHand.Braced;
            bool moved = !braced && data.left.amplitude > 0f;
            if (Dev.TestMode.Active && rumbleLogs++ < 200)
                Plugin.Log.LogInfo($"[haptic] {gun.name} fired: the game's shot rumble, low motor {data.left.amplitude * multiplier:0.00} for {data.left.duration:0.00} s, " +
                                   $"high {data.right.amplitude * multiplier:0.00} for {data.right.duration:0.00} s -> " +
                                   (braced ? "as the game sends it (low to the free hand, which braces the gun)." : moved ? "all on the weapon hand (the free hand does not hold the gun), the stronger motor." : "the weapon hand's already."));
            if (!moved) return;
            data.right = CombineMotors(data);
            data.left.amplitude = 0f;
        }

        private static bool Same(GamepadRumble.RumbleStereoData a, GamepadRumble.RumbleStereoData b) =>
            a.left.amplitude == b.left.amplitude && a.left.duration == b.left.duration && a.right.amplitude == b.right.amplitude && a.right.duration == b.right.duration;

        // The game's camera recoil is replaced in VR (its LateUpdate is skipped anyway).
        private static bool OnRecoil(CameraRecoil __instance, float recoilAmount)
        {
            if (!VR.XRBoot.Active) return true;
            LastShot = Time.unscaledTime;
            Kick(__instance, recoilAmount, false);
            return false;
        }

        private static bool OnRecoilContinuous(CameraRecoil __instance, float recoilAmount)
        {
            if (!VR.XRBoot.Active) return true;
            Kick(__instance, recoilAmount, true);
            return false;
        }

        private static void Kick(CameraRecoil cam, float amount, bool continuous)
        {
            if (amount <= 0f || float.IsNaN(amount)) return;
            if (climbSpeed < 0f && cam != null)
            {
                climbSpeed = cam.recoilSpeed; decaySpeed = cam.decaySpeed; fullDecay = Mathf.Max(cam.timeToReachFullDecay, 0.05f);
                Plugin.Log.LogInfo($"[recoil] the game's camera recoil: climb speed {climbSpeed:0.##}, settling speed {decaySpeed:0.##}, settling ramp {fullDecay:0.##} s; " +
                                   $"in VR the gun takes it (strength {Strength:0.##}).");
            }
            bool dual = HandRig.IsDual;
            bool isLeft = dual && HandRig.DualSide == WeaponSide.Left;
            bool two = !dual && TwoHand.Braced;
            float k = amount * BaseScale * Strength * (two ? TwoHand.RecoilFactor : 1f);
            if (k <= 0f) return;
            ref Channel ch = ref (isLeft ? ref left : ref right);
            float climbAtShot = ch.Climb;
            ch.ToApply += k;
            ch.ToDecay = Mathf.Min(ch.ToDecay + k, MaxClimb);
            ch.DecayTimer = 0f;
            Thump(ref ch, k / BaseScale, continuous, two, dual ? isLeft : VRConfig.LeftHanded); // the thump as strong as before the lower base

            if (!Dev.TestMode.Active) return;
            string gun = HandRig.Held != null ? HandRig.Held.name : "?";
            float now = Time.unscaledTime;
            if (burstShots == 0 || burstGun != gun) { EndBurst(); burstStart = now; burstGun = gun; }
            lastKickAt = now;
            burstShots++;
            if (two) burstTwo++;
            burstKick += k;
            burstClimbSum += climbAtShot;
            if (!continuous && shotLogs++ < 400)
                Plugin.Log.LogInfo($"[recoil] {gun}{(dual ? $" ({HandRig.DualSide})" : "")}: flat kick {amount:0.00} deg -> gun kick {k:0.00} deg (base x{BaseScale:0.##}, " +
                                   $"{(two ? $"two-handed x{TwoHand.RecoilFactor:0.##}" : TwoHand.Holding ? "one-handed, the free hand resting on it (no effect)" : "one-handed")}, strength {Strength:0.##}); " +
                                   $"the aim was {climbAtShot:0.0} deg above the hand at this shot, {HandRig.AimOffHand:0.0} deg off it in all.");
        }

        private static float Strength => Mathf.Clamp(VRConfig.RecoilStrength.Value, 0f, 2f);

        // A thump on the firing hand by the kick's size (a pistol light, a shotgun hard), and on the free hand only while
        // it braces a two-handed gun (two); a beam's steady push as a pulse every 80 ms.
        private static void Thump(ref Channel ch, float k, bool continuous, bool two, bool hapticLeft)
        {
            float now = Time.unscaledTime;
            ch.HapticSum += k;
            if (now < ch.HapticAt) return;
            float sum = ch.HapticSum;
            ch.HapticSum = 0f;
            ch.HapticAt = now + (continuous ? 0.08f : 0.045f);
            if (continuous) sum *= 4f; // a beam's per-step amounts are tiny
            float amp = Mathf.Clamp01(0.15f + 0.12f * sum);
            float dur = Mathf.Clamp(0.02f + 0.01f * sum, 0.02f, 0.08f);
            SteamVRInput.Haptic(hapticLeft, dur, amp, 90f);
            if (two) SteamVRInput.Haptic(!hapticLeft, dur, amp * 0.6f, 90f);
        }

        /// <summary>The right (or single) gun's aim lifted by its recoil: turned up about its own right axis.</summary>
        public static Quaternion Lift(Quaternion aim) => LiftBy(aim, right.Climb);

        /// <summary>The left gun's aim lifted by its recoil in dual-pistol mode.</summary>
        public static Quaternion LiftLeft(Quaternion aim) => LiftBy(aim, left.Climb);

        private static Quaternion LiftBy(Quaternion aim, float climb) =>
            climb > 1e-3f ? Quaternion.AngleAxis(-climb, aim * Vector3.right) * aim : aim;

        /// <summary>A gun change, a menu: the gun goes back to the hand at once.</summary>
        public static void Reset()
        {
            right.Reset();
            left.Reset();
            EndBurst();
        }

        // Once a frame, from the hand rig's LateUpdate only (it places the gun several times a frame, some of them inside
        // the game's Update and FixedUpdate): the flat CameraRecoil.LateUpdate, on the gun. A shot is aimed in the game's
        // Update or FixedUpdate (Weapon.Shoot queues its kick, then aims), so it leaves along the lift of the frames
        // before it, never its own kick, as the flat camera only climbs after the shot; and the pace follows the frame
        // time, not the physics step's (a beam's RecoilContinuous and its aim run in FixedUpdate).
        // The lift comes in fast (at least as fast as the flat camera, and within a few frames: a kick, not a drift);
        // it settles back only once the shots stop, ramping up over the game's 0.75 s, at least at a pace that brings a
        // pistol's kick back in under half a second (the flat camera's own pace counts on the mouse pulling it down).
        public static void Step()
        {
            if (stepFrame == Time.frameCount) return;
            stepFrame = Time.frameCount;
            float dt = Time.deltaTime;
            if (dt <= 0f) return;
            StepChannel(ref right, dt);
            StepChannel(ref left, dt);
            if (burstShots > 0)
            {
                burstMaxClimb = Mathf.Max(burstMaxClimb, Mathf.Max(right.Climb, left.Climb));
                if (Time.unscaledTime - lastKickAt > 0.6f) EndBurst();
            }
        }

        private static void StepChannel(ref Channel ch, float dt)
        {
            if (ch.ToApply > 0f)
            {
                float flat = Mathf.Max(climbSpeed, 0f) * Mathf.Lerp(1f, 40f, ch.ToApply / 90f) * dt;
                float fast = (30f + 30f * ch.ToApply) * dt;
                float step = Mathf.Min(Mathf.Max(flat, fast), ch.ToApply);
                ch.Climb += step;
                ch.ToApply -= step;
            }
            if (ch.ToApply <= 0f && ch.ToDecay > 0f)
            {
                float ramp = Mathf.Clamp01(ch.DecayTimer / fullDecay);
                float rate = Mathf.Max(decaySpeed * Mathf.Lerp(1f, 40f, ch.ToDecay / 90f), 6f + 4f * ch.ToDecay);
                float step = Mathf.Min(rate * ramp * dt, ch.ToDecay);
                ch.Climb -= step;
                ch.ToDecay -= step;
            }
            if (ch.DecayTimer < fullDecay) ch.DecayTimer += dt;
            if (ch.ToApply <= 0f && ch.ToDecay <= 1e-3f) { ch.Climb = 0f; ch.ToDecay = 0f; }
            ch.Climb = Mathf.Clamp(ch.Climb, 0f, MaxClimb);
        }

        // Test runs: one line per burst, to compare one hand with two.
        private static void EndBurst()
        {
            if (burstShots > 0 && Dev.TestMode.Active)
                Plugin.Log.LogInfo($"[recoil] burst of {burstGun}: {burstShots} kick(s) in {lastKickAt - burstStart:0.00} s, {(burstTwo == burstShots ? "two-handed" : burstTwo == 0 ? "one-handed" : $"{burstTwo} two-handed")}; " +
                                   $"kicks {burstKick:0.0} deg in all, the aim rose up to {burstMaxClimb:0.0} deg above the hand, {burstClimbSum / burstShots:0.0} deg on average at the shots.");
            burstShots = burstTwo = 0;
            burstKick = burstMaxClimb = burstClimbSum = 0f;
            burstGun = null;
        }

        public static string Info() =>
            HandRig.IsDual
                ? $"right lift {right.Climb:0.0} deg (coming {right.ToApply:0.0}, settle {right.ToDecay:0.0}), left lift {left.Climb:0.0} deg (coming {left.ToApply:0.0}, settle {left.ToDecay:0.0}), strength {Strength:0.##}"
                : $"lift {right.Climb:0.0} deg (coming {right.ToApply:0.0}, to settle {right.ToDecay:0.0}), strength {Strength:0.##} (base x{BaseScale:0.##} of the flat kick), game climb speed {climbSpeed:0.##}, settling {decaySpeed:0.##} over {fullDecay:0.##} s";
    }
}
