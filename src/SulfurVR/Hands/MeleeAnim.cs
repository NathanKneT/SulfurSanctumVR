using System;
using System.Globalization;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.Hands
{
    // "Hands > MeleeMode = GameAnimation" (player request on Nexus: the game's own swings, "which look really cool", or
    // free swings): the blade plays the game's attack animation and the game's own detection decides the hits.
    //
    // How (the simplest thing that keeps the game's look and hits together):
    // - the blade is left to its item and the game's animation (on the item's glove for the wakizashi; the katana's
    //   mesh is carried elsewhere in the item, never found as a blade on a wrist, so nothing is moved by hand), with its
    //   MeleeCollider and DamageCollider, as flat. The whole item (the weapons root) is placed instead
    //   (HandRig.PlaceAnimatedMelee): at rest (drawn, charging, after the swing) its glove in the player's hand, as a
    //   held throwable, the game's glove shown and the own weapon glove hidden; while the game's attack plays, where the
    //   flat game has it, on the eyes facing where the head looks, so the swing plays in front of the eyes as on a flat
    //   screen; blended in over RampIn and back to the hand over RampOut;
    // - the game's hits (its trigger contacts, its sweep, its overlap at the animation's event) run as flat (BladeHits
    //   leaves them alone). The sweep and the overlap run during the game's update, when the camera is back on the body
    //   (pitch 0, HeadRig): right before them the camera is put on the head and the item placed again (PoseForGame), so
    //   the blade, the overlap's box and the camera ray the game aims the hit point with are all where the player sees
    //   them. The trigger contacts run in the physics step, from the poses last drawn;
    // - the strike is the game's: hold the grip to draw (and charge) the blade, let go to strike (UseBasicMelee). The
    //   VR swing's strike (VirtualGamepad, BladeHits.TakeStrike) is off, the real swings are not followed. A melee
    //   weapon used with the trigger (Shoot) plays its attack the same way.
    // The attack is playing from the strike (or the weapon's Shoot, or its damage window opening) until its animator
    // has no transition and no one-shot state left to play (at least MinPlay, at most MaxPlay; a window already open when the blade comes starts nothing).
    // Switching the setting live is safe: a blade in the own hand goes back on its glove, the others (BoneBlade) are
    // held by the item's glove again (HandRig), a free swing in
    // progress is closed (BladeHits), an attack in progress ends when its item goes.
    internal static class MeleeAnim
    {
        private const float RampIn = 0.06f, RampOut = 0.15f, MinPlay = 0.25f, MaxPlay = 3f;

        /// <summary>Where the item sits from the eyes (m, in the head's frame: right, up, forward); flat it is on the camera.</summary>
        public static Vector3 Offset = Vector3.zero;

        public static bool Mode => VRConfig.MeleeMode != null && VRConfig.MeleeMode.Value == MeleeStyle.GameAnimation;

        /// <summary>This held melee weapon's blade plays the game's animation and the game's hits.</summary>
        public static bool On(Weapon w) => Mode && VR.XRBoot.Active && w != null && w.IsMelee;

        /// <summary>0: the blade in the hand; 1: where the game's animation puts it.</summary>
        public static float Weight { get; private set; }
        public static bool Playing => playing;

        private static bool playing;
        private static float playStart;
        private static string playWhy = "";
        private static Weapon playOn;
        private static int stepFrame = -1, windowFrame = -1, posedFrame = -1;
        private static float nearEyes, farAhead;
        private static int hitsAtStart;
        // A damage window already open when the blade is first followed (a weapon put away mid-attack keeps it open:
        // the game closes it only from its animation; a free swing's window when the setting was just switched): it
        // starts no attack until it has closed once.
        private static bool staleWindow;

        // Counters ("melee").
        private static int attacks, gameHits, posed;
        private static string lastAttack = "none yet";

        // Each patch on its own: a game update that renames one leaves the others (the attack is also seen by its
        // damage window; without the posing, the game's hit is aimed from the body, as before this setting).
        public static void Patch(Harmony h)
        {
            One(h, typeof(Weapon), "Shoot", null, nameof(AfterShoot));
            One(h, typeof(EquipmentManager), "UseBasicMelee", nameof(BeforeStrike), nameof(AfterStrike));
            One(h, typeof(MeleeCollider), "Update", nameof(PoseForSweep), null);
            One(h, typeof(MeleeCollider), "AttackSweep", nameof(PoseForEvent), null);
            One(h, typeof(MeleeCollider), "HitEnemiesInCollider", nameof(PoseForEvent), null);
            One(h, typeof(MeleeCollider), "HitUnit", null, nameof(CountHit));
        }

        private static void One(Harmony h, Type t, string name, string prefix, string postfix)
        {
            try
            {
                var m = AccessTools.Method(t, name);
                if (m == null) { Plugin.Log.LogWarning($"[melee] {t.Name}.{name} not found (game animation mode)."); return; }
                h.Patch(m, prefix: prefix != null ? new HarmonyMethod(typeof(MeleeAnim), prefix) { priority = Priority.First } : null,
                        postfix: postfix != null ? new HarmonyMethod(typeof(MeleeAnim), postfix) : null);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"[melee] {t.Name}.{name} not patched (game animation mode): {e.GetType().Name}: {e.Message}"); }
        }

        private static Weapon Held => HandRig.Held is Weapon w && On(w) ? w : null;

        private static void AfterShoot(Weapon __instance)
        {
            if (__instance != null && __instance == Held) Begin(__instance, "attack");
        }

        private static bool strikeCharged;
        private static void BeforeStrike()
        {
            var w = Held;
            strikeCharged = w != null && w.IsMeleeCharging();
        }

        private static void AfterStrike()
        {
            var w = Held;
            if (strikeCharged && w != null && !w.IsMeleeCharging()) Begin(w, "strike");
            strikeCharged = false;
        }

        /// <summary>The collider is the held blade's, played by the game's animation.</summary>
        private static Weapon Mine(MeleeCollider c)
        {
            var w = Held;
            if (w == null || c == null) return null;
            Transform b = HandRig.Blade;
            return c.attachedTo == w || (b != null && c.transform.IsChildOf(b)) || c.transform.IsChildOf(w.transform) ? w : null;
        }

        // The game's sweep (MeleeCollider.Update) runs while its window is open and one frame after: the head and the
        // item are put back first.
        private static void PoseForSweep(MeleeCollider __instance)
        {
            if (!Mode) return;
            var w = Mine(__instance);
            if (w == null) return;
            if (w.damageColliderActive) windowFrame = Time.frameCount;
            else if (Time.frameCount - windowFrame > 1) return;
            if (posedFrame == Time.frameCount) return; // once a frame here (the events re-pose after the animator moved)
            posedFrame = Time.frameCount;
            Pose();
        }

        // The animation's events (AttackSweep, the overlap of TriggerMeleeHit): the animator just moved the blade.
        private static void PoseForEvent(MeleeCollider __instance)
        {
            if (!Mode || Mine(__instance) == null) return;
            Pose();
        }

        private static void Pose()
        {
            try
            {
                VR.HeadRig.Instance?.RefreshPlayerPose();
                HandRig.Instance?.Place();
                posed++;
            }
            catch (Exception e) { Plugin.Log.LogError($"[melee] posing for the game's hit failed: {e}"); }
        }

        private static void CountHit(MeleeCollider __instance)
        {
            if (Mode && Mine(__instance) != null) gameHits++;
        }

        private static void Begin(Weapon w, string why)
        {
            if (playing && playOn == w && Time.time - playStart < 0.05f) return; // the same attack seen twice
            if (playing) End("a new attack");
            playing = true;
            playOn = w;
            playStart = Time.time;
            playWhy = why;
            attacks++;
            hitsAtStart = gameHits;
            nearEyes = float.MaxValue; farAhead = 0f;
        }

        private static void End(string why)
        {
            if (!playing) return;
            playing = false;
            lastAttack = $"attack {attacks} ({playWhy}): {Time.time - playStart:0.00} s, {gameHits - hitsAtStart} hit(s)" +
                         (nearEyes < float.MaxValue ? $", the blade {nearEyes * 100f:0} cm from the eyes at the nearest, {farAhead * 100f:0} cm ahead at the farthest" : "") +
                         $" ({why})";
            if (Dev.TestMode.Active || VRConfig.RecordSessions.Value) Plugin.Log.LogInfo("[melee] game animation: " + lastAttack + ".");
        }

        /// <summary>Another item in hand (HandRig.Bind).</summary>
        public static void Gone()
        {
            End("the blade went away");
            playOn = null;
            Weight = 0f;
        }

        /// <summary>Once a frame, from HandRig.PlaceAnimatedMelee: whether the attack still plays, and the blend.</summary>
        public static void Step(Weapon w, Vector3 animated)
        {
            if (stepFrame == Time.frameCount) { Track(animated); return; }
            // Not stepped last frame (the first time, or the setting was FreeSwing meanwhile): from the hand again, no
            // old blend, and a window open now is not an attack.
            bool fresh = stepFrame < 0 || Time.frameCount - stepFrame > 1;
            if (fresh) { End("not followed meanwhile"); Weight = 0f; }
            stepFrame = Time.frameCount;
            if (w != playOn) { End("another blade"); playOn = w; Weight = 0f; fresh = true; }
            if (fresh) staleWindow = w.damageColliderActive;
            else if (!w.damageColliderActive) staleWindow = false;
            if (!playing && w.damageColliderActive && !staleWindow) Begin(w, "damage window");
            if (playing)
            {
                // MaxPlay holds even with the window open (a window the game never closed must not pin the blade).
                float t = Time.time - playStart;
                bool on = t < MinPlay || (t < MaxPlay && (w.damageColliderActive || Busy(w.Animator)));
                if (!on) End(t >= MaxPlay ? "cut at " + MaxPlay.ToString("0", CultureInfo.InvariantCulture) + " s" : "back at rest");
            }
            float dt = Time.deltaTime;
            Weight = Mathf.MoveTowards(Weight, playing ? 1f : 0f, dt / (playing ? RampIn : RampOut));
            Track(animated);
        }

        private static void Track(Vector3 animated)
        {
            if (!playing) return;
            Vector3 local = Quaternion.Inverse(VR.HeadRig.HeadWorldRotation) * (animated - VR.HeadRig.HeadWorldPosition);
            nearEyes = Mathf.Min(nearEyes, local.magnitude);
            farAhead = Mathf.Max(farAhead, local.z);
        }

        // The animator still has something to play: a transition, or a one-shot state not finished (loops are rest).
        private static bool Busy(Animator a)
        {
            if (a == null || !a.isActiveAndEnabled || a.runtimeAnimatorController == null) return false;
            for (int l = 0; l < a.layerCount; l++)
            {
                if (l > 0 && a.GetLayerWeight(l) < 0.01f) continue;
                if (a.IsInTransition(l)) return true;
                var s = a.GetCurrentAnimatorStateInfo(l);
                if (!s.loop && s.normalizedTime < 1f) return true;
            }
            return false;
        }

        public static string State() =>
            $"mode {(Mode ? "GameAnimation" : "FreeSwing")}; game animation: {(playing ? $"playing ({playWhy}, {Time.time - playStart:0.00} s)" : "at rest")}, " +
            $"blend {Weight:0.00}, item offset from the eyes ({Offset.x:0.00}, {Offset.y:0.00}, {Offset.z:0.00}) m; attacks {attacks}, " +
            $"the game's hits {gameHits}, posed for the game's hit {posed} time(s); last {lastAttack}";
    }
}
