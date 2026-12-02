using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using NodeCanvas.DialogueTrees;
using NodeCanvas.Framework;
using NodeCanvas.Tasks.Actions;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Gameplay.Items;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SulfurVR.Hands
{
    // When the medallion goes back to the wrist (headset test of December 2nd, 18:50: "when we stop using it, for
    // example when we cancel its call, it stays on screen about 3 seconds, and only then goes into the pocket").
    //
    // The flat game (session 18:47, its Player.log and the decompiled code): L1 brings the amulet up and it speaks at
    // once (AmuletHelper.InitiateDialog: a dialogue that pauses the game) with its choices, "Where am I going next?",
    // "Never mind." (and "Get me out of here" when charged, away from the church). A choice is confirmed, then the game
    // waits 0.5 s (DialogController.Finalize, SelectOption); "Never mind." ends the dialogue and the game lowers the
    // amulet (PutDownAmulet: its "Unequip" animation), which gives the last weapon back only at its end
    // (AmuletHelper.Unselect, called by the animation): 2.4 s on the session. The mod kept its medallion out for as long
    // as the game held the amulet item (HandRig.AmuletRaised), then flew it back in 0.35 s: about 3.3 s from the click.
    // L1 in the dialogue did nothing: the game is paused, and its menus have no amulet button.
    //
    // Now the medallion leaves the view as soon as the player is done with the amulet:
    // - a choice that ends the dialogue with nothing but the amulet's own put-away on the way (walked in the game's
    //   dialogue graph, as the game finds its "Leave" icon) sends it back at the click, not 0.5 + 2.4 s later;
    // - L1 in the dialogue takes that choice, as a click on it would (on the amulet's line: when the choices show);
    // - the game putting the amulet down (PutDownAmulet, for any reason), its dialogue over with nothing holding it up
    //   (0.1 s; its own moves, such as the return from a flashback, hold it), L1 outside a dialogue, a level loading:
    //   back at once.
    // The game's lowering is hidden in VR (the item's meshes are): it still plays, with all its animation events in
    // order, four times faster while it lowers (1.5 s at most), so the weapon is back about 0.6 s after the game's
    // put-down. A return to the church the player chose (from the click on it, then StartChanneling) and a shrine's
    // refill keep the medallion out; nothing here ever cancels them. The mod asks the game for a put-down only when it
    // can give the weapon back (never in a flashback, nor while the game blocks weapon changes), and on its own only
    // after a dialogue that ran and ended, outside the intro. A dialogue the game started (a story trigger, the intro)
    // is heard out: L1 only takes its leave choice once the choices show.
    internal static class AmuletStow
    {
        private const float PutDownSpeed = 4f;   // the hidden lowering (2.4 s flat)
        private const float Grace = 1f;          // after the amulet comes out, for its dialogue to start
        private const float IdleStow = 0.1f;     // its dialogue over and nothing holding it up (a restart takes a frame)
        private const float ForceAfter = 0.3f;   // the game kept it up that long after: put down the game's way
        private const float Watchdog = 1.5f;     // a put-down the mod asked for that the game did not finish; also how long
                                                 // the lowering is played faster (at x4 it is over in about 0.6 s)
        private const float FadeTime = 0.5f;     // AmuletHelper.StopAmuletLoop: the music's low-pass opening again
        private const float AnimHold = 8f;       // its own animation (raise, back from a flashback) holds it out, this long at most
        private const float LeaveWait = 4f;      // L1 on its line: its leave choice is taken if the choices show within that
        private const float AnimWait = 2.5f;     // after its dialogue, its animation holds the fallback put-down this long at most

        private enum Path { Talk, Leave, LeaveAfterLine, Commit }

        // Methods of the amulet a choice may call on its way out and still be "leaving"; and those of a return.
        private static readonly HashSet<string> LeaveCalls = new HashSet<string> { "PutDownAmulet", "Unselect", "StopAmuletLoop", "RestoreFog", "PlayRustle", "SetInDialog" };
        private static readonly HashSet<string> ReturnCalls = new HashSet<string> { "StartChanneling", "DoneChanneling", "DoAmuletTeleport", "RemoveAllCharges" };

        private static AmuletHelper helper;      // the amulet out now, or null
        private static float outAt = -1f, stowAt = -1f, choiceAt = -1f, putDownAt = -1f, idleSince = -1f, leaveWanted = -1f;
        private static float lastStowAt = -1f;   // survives the amulet going away: the medallion's arrival is timed from it
        private static bool stowed, committed, spoke, wasRunning, forced, modPutDown, sped, clipLogged, pickingByL1;
        private static bool byPlayer;            // raised by L1 for its usual dialogue (not a story trigger, not the game)
        private static bool wasFlashback, animWaitLogged;
        private static float endedAt = -1f;      // when its dialogue last ended
        private static string stowReason = "", choiceText = "";
        private static MultipleChoiceRequestInfo choice;   // the amulet's choices on screen
        private static DialogController choiceDc;
        private static int tickFrame = -1;

        /// <summary>The player (or the game) is done with the amulet: the medallion goes back to the wrist, also while the
        /// game still lowers its hidden amulet.</summary>
        public static bool Stowed => stowed;

        public static void Patch(Harmony h)
        {
            void Post(System.Type t, string name, string hook, System.Type[] args = null)
            {
                var m = args != null ? AccessTools.Method(t, name, args) : AccessTools.Method(t, name);
                if (m != null) h.Patch(m, postfix: new HarmonyMethod(typeof(AmuletStow), hook));
                else Plugin.Log.LogWarning($"[amulet] {t.Name}.{name} not found: the medallion may stay out longer.");
            }
            Post(typeof(AmuletHelper), nameof(AmuletHelper.PutDownAmulet), nameof(GamePutDown));
            Post(typeof(AmuletHelper), nameof(AmuletHelper.Unselect), nameof(GameUnselect));
            Post(typeof(AmuletHelper), nameof(AmuletHelper.StartChanneling), nameof(GameChannels));
            Post(typeof(AmuletHelper), nameof(AmuletHelper.DoneChanneling), nameof(GameTeleports));
            Post(typeof(AmuletHelper), nameof(AmuletHelper.UseShrine), nameof(GameShrine));
            Post(typeof(DialogController), "OnMultipleChoiceRequest", nameof(ChoicesShown));
            var fin = AccessTools.Method(typeof(DialogController), "Finalize", new[] { typeof(MultipleChoiceRequestInfo), typeof(int) });
            if (fin != null) h.Patch(fin, prefix: new HarmonyMethod(typeof(AmuletStow), nameof(ChoiceTaken)));
            else Plugin.Log.LogWarning("[amulet] DialogController.Finalize not found: a leave choice sends the medallion back only when the game puts the amulet down.");

            // amuletstow: the state; "clips": the amulet's animations and their events; "choice leave|last|<n>": a click on
            // a choice; "next": the game's Submit on a line of the amulet that waits for it.
            Dev.DevCommands.Register("amuletstow", a =>
                a.Length > 0 && a[0] == "clips" ? Clips()
                : a.Length > 1 && a[0] == "choice" ? Click(a[1])
                : a.Length > 0 && a[0] == "next" ? Next()
                : State());
        }

        // ---- The amulet out and away (HandRig.Bind, when the held item changes)

        public static void TakenOut(Component item)
        {
            Clear();
            helper = item != null ? item.GetComponent<AmuletHelper>() : null;
            outAt = Time.unscaledTime;
            lastStowAt = -1f;
            byPlayer = HandRig.AmuletRaised && !(helper != null && helper.dialogTriggered);
            wasFlashback = WristGear.InFlashback;
            if (helper != null && helper.animator != null) helper.animator.speed = 1f;
            string charge = "-";
            try { if (helper != null) charge = helper.Charges.ToString(); } catch { }
            Plugin.Log.LogInfo($"[amulet] out ({(HandRig.AmuletRaised ? "L1" : "brought out by the game")}), charge {charge}/5.");
        }

        public static void Gone(Component now)
        {
            if (helper == null && outAt < 0f) return;
            float t = Time.unscaledTime;
            if (helper != null && helper.animator != null) helper.animator.speed = 1f;
            // Gone before the music fade of its put-down ended (StopAmuletLoop, 0.5 s; it stops with the amulet), after a
            // quicker lowering: the low-pass is set where that fade ends.
            if (sped && putDownAt >= 0f && t - putDownAt < FadeTime + 0.1f) StaticInstance<GameManager>.Instance?.SetMusicLowPassCutoff();
            if (!stowed) lastStowAt = t; // gone without a stow (the game changed the item): the flight starts now
            Plugin.Log.LogInfo($"[amulet] away: {(now != null ? now.name : "nothing")} in hand, {Ago(outAt)} after it came out" +
                               (choiceAt >= 0f ? $", {Ago(choiceAt)} after the choice" : "") +
                               (stowed ? $", {Ago(stowAt)} after the stow ({stowReason})" : ", no stow before (the game changed the item)") +
                               (putDownAt >= 0f ? $", {Ago(putDownAt)} after the game's put-down{(sped ? $" (its lowering played x{PutDownSpeed:0})" : "")}" : "") + ".");
            Clear();
        }

        private static void Clear()
        {
            helper = null;
            outAt = stowAt = choiceAt = putDownAt = idleSince = leaveWanted = -1f;
            stowed = committed = spoke = wasRunning = forced = modPutDown = sped = clipLogged = pickingByL1 = byPlayer = wasFlashback = animWaitLogged = false;
            endedAt = -1f;
            stowReason = choiceText = "";
            choice = null; choiceDc = null;
        }

        /// <summary>WristGear: the medallion has just clicked onto the back of the hand.</summary>
        public static void MedallionHome()
        {
            if (lastStowAt < 0f) return;
            Plugin.Log.LogInfo($"[amulet] medallion back on the wrist (clac), {Ago(lastStowAt)} after the stow.");
            lastStowAt = -1f;
        }

        private static void Stow(string reason)
        {
            if (stowed || helper == null) return;
            stowed = true;
            stowAt = lastStowAt = Time.unscaledTime;
            stowReason = reason;
            Plugin.Log.LogInfo($"[amulet] stow: {reason}, {Ago(outAt)} after it came out{(choiceAt >= 0f ? $", {Ago(choiceAt)} after the choice" : "")}; the medallion flies back to the wrist.");
        }

        private static void Unstow(string reason)
        {
            if (!stowed) return;
            stowed = false;
            idleSince = -1f;
            lastStowAt = -1f;
            Plugin.Log.LogInfo($"[amulet] out again: {reason}.");
        }

        private static bool DialogRunning
        {
            get
            {
                try { return helper != null && helper.dialog != null && helper.dialog.isRunning; }
                catch { return false; }
            }
        }

        private static DialogController Dc => StaticInstance<GameManager>.Instance?.PlayerScript?.dialogController;

        private static bool IsAmuletDialog(DialogController dc) =>
            helper != null && dc != null && dc.CurrentSpeakable != null && dc.CurrentSpeakable == helper.dialogSpeaker;

        private static bool InIntro
        {
            get
            {
                var gm = StaticInstance<GameManager>.Instance;
                return gm != null && (gm.IsOnboarding || gm.IsOnboardingLoopAround);
            }
        }

        private static EquipmentManager Em => StaticInstance<GameManager>.Instance?.EquipmentManager;

        // The game still holds this amulet, active. On the frame it switched away, HandRig.Bind (after Tick) has not
        // said so yet: nothing may be asked of the amulet then (Unselect would act on the new weapon).
        private static bool StillHeld
        {
            get
            {
                if (helper == null || !helper.isActiveAndEnabled) return false;
                var em = Em;
                return em != null && em.CurrentHoldable != null && em.CurrentHoldable.gameObject == helper.gameObject;
            }
        }

        // The game blocks weapon changes (a shrine's flashback, the straitjacket, a car): its put-down could not give
        // the weapon back (Unselect, then ChangeWeapon refuses), so the mod never asks for one then.
        private static bool SwitchBlocked
        {
            get { var em = Em; return em != null && em.weaponSwitchingPrevented; }
        }

        // Its animator plays one of its moves (the raise, the return from a flashback, a lowering), not a hold: a
        // transition, or a state that does not loop and is not over.
        private static bool Animating
        {
            get
            {
                var anim = helper != null ? helper.animator : null;
                if (anim == null || !anim.isActiveAndEnabled) return false;
                if (anim.IsInTransition(0)) return true;
                var st = anim.GetCurrentAnimatorStateInfo(0);
                return !st.loop && st.normalizedTime < 1f;
            }
        }

        // ---- Once a frame (HandRig.LateUpdate, before the medallion is placed)

        public static void Tick()
        {
            if (tickFrame == Time.frameCount) return;
            tickFrame = Time.frameCount;
            if (helper == null || outAt < 0f || !StillHeld) return;
            var gm = StaticInstance<GameManager>.Instance;
            float now = Time.unscaledTime;
            bool running = DialogRunning, shrine = WristGear.AtShrine, loading = gm != null && gm.gameState == GameState.Loading;
            bool flashback = WristGear.InFlashback, blocked = SwitchBlocked;

            // Back from a shrine's flashback with the amulet still in hand: the game raises it anew ("ReturnFromFlashback",
            // which may then speak). Out in front again, and an earlier put-down is over.
            if (wasFlashback && !flashback)
            {
                outAt = now;
                spoke = byPlayer = forced = modPutDown = animWaitLogged = false;
                putDownAt = endedAt = -1f;
                Unstow("back from a flashback, the game raises it again");
            }
            wasFlashback = flashback;

            // A dialogue that starts anew (a story trigger restarts it, even during its lowering; a choice that restarts
            // the dialogue): in use again, and the lowering, if any, is the game's own business (no longer faster).
            if (running && !wasRunning)
            {
                if (putDownAt >= 0f) { putDownAt = -1f; modPutDown = forced = false; }
                if (helper.dialogTriggered) byPlayer = false;
                endedAt = -1f; animWaitLogged = false;
                if (stowed && leaveWanted < 0f) Unstow("the amulet speaks again");
            }
            if (!running && wasRunning) endedAt = now;
            if (running) spoke = true;
            wasRunning = running;

            if (loading && !committed) Stow("a level is loading");

            // Its dialogue over, no return under way, no shrine, none of its own moves playing: back to the wrist.
            bool moving = putDownAt < 0f && now - outAt < AnimHold && Animating;
            bool holds = committed || shrine || running || now - outAt < Grace || moving;
            if (holds) idleSince = -1f;
            else if (idleSince < 0f) idleSince = now;
            else if (now - idleSince >= IdleStow) Stow(spoke ? "its dialogue is over" : "it said nothing");

            // The game keeps it up with nothing to do after its dialogue (a branch that ends without putting it away):
            // put it down the game's way, as its "Never mind." does. Only after a dialogue that ran and ended, its
            // animator back in a hold (or 2.5 s after the dialogue ended: a hold made of clips that do not loop never
            // reads as one); never in the intro (its script holds it up on purpose), in a flashback, or while the game
            // blocks weapon changes.
            if (stowed && spoke && !committed && !shrine && !running && !loading && !flashback && !blocked && putDownAt < 0f
                && !forced && now - stowAt >= ForceAfter && !InIntro)
            {
                bool animating = Animating;
                bool waited = endedAt >= 0f && now - endedAt >= AnimWait;
                if (animating && !waited)
                {
                    if (!animWaitLogged)
                    {
                        animWaitLogged = true; // only its animation holds the put-down back
                        Plugin.Log.LogInfo($"[amulet] up after its dialogue, its animation still playing ({ClipNames(helper.animator.GetCurrentAnimatorClipInfo(0))}): " +
                                           $"the put-down waits for it, {AnimWait:0.0} s after the dialogue at most.");
                    }
                }
                else
                {
                    forced = modPutDown = true;
                    Plugin.Log.LogInfo("[amulet] the game kept the amulet up after its dialogue: put down the game's way (PutDownAmulet)" +
                                       (animating ? $", its animation still playing {AnimWait:0.0} s after the dialogue ({ClipNames(helper.animator.GetCurrentAnimatorClipInfo(0))})." : "."));
                    helper.PutDownAmulet();
                }
            }

            // L1 on its line (or right as it came out): its leave choice, if the choices show soon.
            if (leaveWanted >= 0f)
            {
                if (spoke && !running) leaveWanted = -1f; // its dialogue ended: the stow is done, the put-down follows
                else if (now - leaveWanted > LeaveWait)
                {
                    leaveWanted = -1f;
                    if (running) Unstow("L1 on its line, but no choices came: it still speaks");
                    else if (!spoke && !committed && !shrine && !flashback && !blocked && putDownAt < 0f)
                    {
                        // L1 as it came out, and it never spoke: put down as asked.
                        modPutDown = true;
                        Plugin.Log.LogInfo("[amulet] L1 as it came out, and it never spoke: put down the game's way (PutDownAmulet).");
                        helper.PutDownAmulet();
                    }
                }
                else if (choice != null && choiceDc != null && choiceDc.InChoices && !PickLeave())
                {
                    leaveWanted = -1f;
                    NoLeave();
                    if (running) Unstow("L1, but none of its choices leaves the dialogue");
                }
            }

            // A put-down the mod asked for that the game did not finish (no way to its lowering from where it was).
            if (modPutDown && putDownAt >= 0f && now - putDownAt > Watchdog)
            {
                modPutDown = false;
                putDownAt = -1f;
                if (!committed && !shrine && !flashback && !blocked)
                {
                    Plugin.Log.LogInfo($"[amulet] still up {Watchdog:0.0} s after PutDownAmulet: Unselect, as at the end of its lowering.");
                    if (helper.animator != null) helper.animator.speed = 1f;
                    helper.Unselect();
                    return; // the amulet has gone: Gone() runs from HandRig
                }
            }

            // The hidden lowering, faster (VR only: flat, it is seen): only while it lowers, never in a flashback or
            // while the game blocks weapon changes (then it ends nowhere and stays the game's).
            var anim = helper.animator;
            bool lowering = putDownAt >= 0f && now - putDownAt < Watchdog && !committed && !shrine && !flashback && !blocked;
            float want = lowering && VR.XRBoot.Active ? PutDownSpeed : 1f;
            if (anim != null && !Mathf.Approximately(anim.speed, want)) { anim.speed = want; if (want > 1f) sped = true; }
            if (anim != null && putDownAt >= 0f && !clipLogged && now - putDownAt > 0.1f)
            {
                clipLogged = true; // what the lowering is, for the record (test runs and headset sessions)
                Plugin.Log.LogInfo($"[amulet] its lowering: now {ClipNames(anim.GetCurrentAnimatorClipInfo(0))}" +
                                   $"{(anim.IsInTransition(0) ? $", going to {ClipNames(anim.GetNextAnimatorClipInfo(0))}" : "")}, speed {anim.speed:0.#}.");
            }
        }

        // ---- L1

        /// <summary>L1 in a menu (the game paused): in the amulet's dialogue, its leave choice.</summary>
        public static void DialogPress()
        {
            var dc = Dc;
            if (helper == null || !StillHeld || !IsAmuletDialog(dc) || !DialogRunning) return;
            if (committed) { Plugin.Log.LogInfo("[amulet] L1: a return to the church is chosen, the amulet stays up."); return; }
            if (dc.InChoices && choice != null && choiceDc == dc)
            {
                if (!PickLeave()) NoLeave();
                return;
            }
            // On its line: only in its usual dialogue, raised by L1. A dialogue the game started (a story trigger, the
            // intro) is heard out; once its choices show, L1 takes its leave choice there too.
            if (!byPlayer || helper.dialogTriggered || InIntro)
            {
                Plugin.Log.LogInfo("[amulet] L1 on a line of a dialogue the game started: heard out (L1 works on its choices).");
                Buzz();
                return;
            }
            leaveWanted = Time.unscaledTime;
            Stow("L1 on its line (its leave choice is taken when the choices show)");
        }

        /// <summary>L1 with the amulet out and no menu: put it away the game's way. False only when the game has chosen
        /// the amulet but does not hold it yet (the caller then undoes that choice).</summary>
        public static bool PutAway()
        {
            if (helper == null || !StillHeld) return false;
            if (committed || WristGear.AtShrine)
            {
                Plugin.Log.LogInfo($"[amulet] L1: {(committed ? "a return to the church is under way" : "a shrine's refill")}, the amulet stays up.");
                return true;
            }
            if (WristGear.InFlashback || SwitchBlocked)
            {
                Plugin.Log.LogInfo("[amulet] L1: the game blocks weapon changes now (a flashback, the straitjacket, a car), the amulet stays up.");
                Buzz();
                return true;
            }
            float now = Time.unscaledTime;
            if (!spoke && now - outAt < Grace && !DialogRunning)
            {
                // Its dialogue starts in a frame or two: lowering it now would leave the dialogue speaking from nowhere.
                // One the game started (a story trigger, the intro) is heard out, as on its line.
                if (!byPlayer || helper.dialogTriggered || InIntro)
                {
                    Plugin.Log.LogInfo("[amulet] L1 as the game brings it out to speak: heard out (L1 works on its choices).");
                    Buzz();
                    return true;
                }
                leaveWanted = now;
                Stow("L1 right as it came out (its leave choice is taken when the choices show)");
                return true;
            }
            Stow("L1");
            if (putDownAt < 0f)
            {
                modPutDown = true;
                helper.PutDownAmulet();
            }
            return true;
        }

        // The choice L1 takes: the last one that leaves at once; else the last choice of the list if it leaves after a
        // line (the game's own default, when its choices are timed, is the last one); never one that talks or returns.
        private static int LeaveChoice(MultipleChoiceRequestInfo info)
        {
            if (info == null || info.options == null || info.options.Count == 0) return -1;
            int leave = -1;
            foreach (var kv in info.options) if (Classify(info, kv.Value, out _) == Path.Leave) leave = kv.Value;
            if (leave >= 0) return leave;
            int last = info.options.Values.Last();
            return Classify(info, last, out _) == Path.LeaveAfterLine ? last : -1;
        }

        private static bool PickLeave()
        {
            if (choice == null || choiceDc == null || !choiceDc.InChoices || choiceDc.cachedButtons == null) return false;
            int leave = LeaveChoice(choice);
            if (leave < 0) return false;
            Button btn = choiceDc.cachedButtons.FirstOrDefault(kv => kv.Value == leave).Key;
            if (btn == null) return false;
            leaveWanted = -1f;
            pickingByL1 = true;
            try { btn.onClick.Invoke(); } // the game's own click: DialogController.Finalize
            finally { pickingByL1 = false; }
            return true;
        }

        private static void NoLeave()
        {
            Plugin.Log.LogInfo($"[amulet] L1: none of its choices leaves the dialogue ({Describe(choice)}), nothing done.");
            Buzz();
        }

        // L1 did nothing: a soft buzz in the hand that wears the amulet.
        private static void Buzz() => Input.SteamVRInput.Haptic(!VRConfig.LeftHanded, 0.04f, 0.35f, 60f);

        // ---- The game's side (Harmony)

        private static void GamePutDown(AmuletHelper __instance)
        {
            if (__instance == null || __instance != helper) return;
            if (putDownAt < 0f) putDownAt = Time.unscaledTime;
            Plugin.Log.LogInfo($"[amulet] game: PutDownAmulet, {Ago(outAt)} after it came out{(choiceAt >= 0f ? $", {Ago(choiceAt)} after the choice" : "")}" +
                               $"{(stowAt >= 0f ? $", {Ago(stowAt)} after the stow" : "")}{(VR.XRBoot.Active ? $"; its lowering (hidden) plays x{PutDownSpeed:0}" : "")}.");
            Stow("the game puts it away");
        }

        private static void GameUnselect(AmuletHelper __instance)
        {
            if (__instance == null || __instance != helper) return;
            float t = Time.unscaledTime;
            // StopAmuletLoop opens the music's low-pass over 0.5 s, and the amulet going away stops that fade: after a
            // quicker lowering it is set where the fade ends.
            if (sped && putDownAt >= 0f && t - putDownAt < FadeTime + 0.1f) StaticInstance<GameManager>.Instance?.SetMusicLowPassCutoff();
            if (__instance.animator != null) __instance.animator.speed = 1f;
            Plugin.Log.LogInfo($"[amulet] game: Unselect (end of its lowering){(putDownAt >= 0f ? $", {Ago(putDownAt)} after PutDownAmulet" : "")}.");
        }

        private static void GameChannels(AmuletHelper __instance)
        {
            if (__instance == null || __instance != helper) return;
            committed = true;
            putDownAt = leaveWanted = -1f;
            Unstow("a return to the church (StartChanneling): it stays out until the teleport");
            Plugin.Log.LogInfo($"[amulet] game: StartChanneling, {Ago(outAt)} after it came out: the return is committed, nothing stows it now.");
        }

        private static void GameTeleports(AmuletHelper __instance)
        {
            if (__instance == null || __instance != helper) return;
            Plugin.Log.LogInfo($"[amulet] game: DoneChanneling (teleport), {Ago(outAt)} after it came out.");
        }

        private static void GameShrine(AmuletHelper __instance)
        {
            if (__instance == null || __instance != helper) return;
            putDownAt = leaveWanted = -1f; forced = modPutDown = false;
            Unstow("a shrine's refill");
        }

        // The amulet's choices are on screen: kept for L1, and what each leads to, for the record.
        private static void ChoicesShown(DialogController __instance, MultipleChoiceRequestInfo info)
        {
            if (!IsAmuletDialog(__instance)) return;
            choice = info;
            choiceDc = __instance;
            Plugin.Log.LogInfo($"[amulet] choices, {Ago(outAt)} after it came out: {Describe(info)}.");
        }

        // A choice is confirmed (a click, L1, or the game's timer): one that leaves sends the medallion back now, before
        // the game's 0.5 s and its lowering.
        private static void ChoiceTaken(DialogController __instance, MultipleChoiceRequestInfo info, int index)
        {
            if (!IsAmuletDialog(__instance) || info == null) return;
            if (choiceAt >= 0f && Time.unscaledTime - choiceAt < 0.05f) return; // the same click twice (pointer, then submit)
            choiceAt = Time.unscaledTime;
            Path path = Classify(info, index, out string how);
            choiceText = Text(info, index);
            Plugin.Log.LogInfo($"[amulet] choice \"{choiceText}\" taken{(pickingByL1 ? " by L1" : "")}, {Ago(outAt)} after it came out: {Name(path)} ({how}).");
            choice = null;
            // A return chosen: the player is committed from the click (the game starts channelling 0.5 s later); L1 in
            // between must not read as "leave".
            if (path == Path.Commit) { committed = true; return; }
            // A choice that leaves after a last line: back once the line is said (the dialogue ends), unless L1 asked.
            if (path == Path.Leave || (path == Path.LeaveAfterLine && pickingByL1))
                Stow(pickingByL1 ? "L1: its leave choice" : "a choice that leaves the dialogue");
        }

        // ---- The dialogue graph

        // Where a choice leads: straight to the end of the dialogue through nothing but the amulet's own put-away calls
        // (Leave: the game's "Leave" icon path), the same after a line or more of the amulet (LeaveAfterLine: "Where am
        // I going next?" may be one), to a return (Commit), or anywhere else (Talk: more choices, a branch, a condition,
        // any other call).
        private static Path Classify(MultipleChoiceRequestInfo info, int index, out string how)
        {
            var steps = new List<string>();
            Path p;
            try { p = Walk(info, index, steps); }
            catch (System.Exception e) { steps.Add("error " + e.GetType().Name); p = Path.Talk; }
            how = string.Join(" > ", steps);
            return p;
        }

        private static Path Walk(MultipleChoiceRequestInfo info, int index, List<string> steps)
        {
            var parent = info?.parentNode;
            Node n = parent != null && index >= 0 && index < parent.outConnections.Count ? parent.outConnections[index].targetNode : null;
            bool line = false;
            Path Leaves() => line ? Path.LeaveAfterLine : Path.Leave;
            for (int depth = 0; n != null && depth < 16; depth++)
            {
                if (n is FinishNode) { steps.Add("end"); return Leaves(); }
                if (n is StatementNode) { steps.Add("a line"); line = true; }
                else if (n is NodeCanvas.DialogueTrees.ActionNode an)
                {
                    foreach (string call in Calls(an.action))
                    {
                        steps.Add(call);
                        if (ReturnCalls.Contains(call)) return Path.Commit;
                        if (!LeaveCalls.Contains(call)) return Path.Talk;
                    }
                }
                else { steps.Add(n.GetType().Name); return Path.Talk; }
                if (n.outConnections.Count == 0) { steps.Add("end"); return Leaves(); }
                if (n.outConnections.Count > 1) { steps.Add("branches"); return Path.Talk; }
                n = n.outConnections[0].targetNode;
            }
            steps.Add(n == null ? "nothing" : "too deep");
            return Path.Talk;
        }

        private static IEnumerable<string> Calls(ActionTask task)
        {
            if (task == null) yield break;
            if (task is ActionList list)
            {
                foreach (var a in list.actions) foreach (string c in Calls(a)) yield return c;
            }
            else if (task is ExecuteFunction_Multiplatform f) yield return f.targetMethod != null ? f.targetMethod.Name : "?";
            else yield return task.GetType().Name;
        }

        private static string Name(Path p) => p == Path.Leave ? "leave" : p == Path.LeaveAfterLine ? "leave after a line" : p == Path.Commit ? "return" : "talk";

        private static string Text(MultipleChoiceRequestInfo info, int index)
        {
            try { return info.options.FirstOrDefault(kv => kv.Value == index).Key?.text ?? "?"; }
            catch { return "?"; }
        }

        private static string Describe(MultipleChoiceRequestInfo info)
        {
            if (info == null || info.options == null) return "none";
            return string.Join("; ", info.options.Select(kv =>
            {
                Path p = Classify(info, kv.Value, out string how);
                return $"\"{kv.Key?.text}\" {Name(p)} ({how})";
            }));
        }

        private static string Ago(float t) => t < 0f ? "-" : $"+{Time.unscaledTime - t:0.00} s";

        private static string ClipNames(AnimatorClipInfo[] clips) =>
            clips == null || clips.Length == 0 ? "nothing" : string.Join(", ", clips.Select(c => c.clip != null ? $"{c.clip.name} {c.clip.length:0.00} s" : "?"));

        // ---- Test commands

        private static string State()
        {
            var em = StaticInstance<GameManager>.Instance?.EquipmentManager;
            var dc = Dc;
            var anim = helper != null ? helper.animator : null;
            return $"held {(em != null && em.CurrentHoldable != null ? em.CurrentHoldable.name : "-")}, amulet {(helper != null ? "out" : "away")}, medallion {(HandRig.AmuletOut ? "out in front" : "on the wrist")}, " +
                   $"by L1 {byPlayer}, stowed {stowed} ({stowReason}), committed {committed}, weapon changes {(SwitchBlocked ? "blocked" : "free")}, dialogue {(DialogRunning ? "running" : "-")}, amulet's choices {(dc != null && IsAmuletDialog(dc) && dc.InChoices ? Describe(choice) : "-")}, " +
                   $"out {Ago(outAt)}, choice {Ago(choiceAt)}, stow {Ago(stowAt)}, put-down {Ago(putDownAt)}, " +
                   $"animator {(anim != null ? $"speed {anim.speed:0.#}, {ClipNames(anim.GetCurrentAnimatorClipInfo(0))}" : "-")}";
        }

        // The amulet's animations and their events (what calls Unselect, PutDownAmulet, InitiateDialog, and when).
        private static string Clips()
        {
            var em = StaticInstance<GameManager>.Instance?.EquipmentManager;
            var h = helper != null ? helper : em?.AmuletHoldable?.GetComponent<AmuletHelper>();
            var ctrl = h != null && h.animator != null ? h.animator.runtimeAnimatorController : null;
            if (ctrl == null) throw new System.Exception("no amulet animator");
            return string.Join(" | ", ctrl.animationClips.Distinct().Select(c =>
                $"{c.name} {c.length:0.00} s{(c.events.Length > 0 ? ": " + string.Join(", ", c.events.Select(e => $"{e.functionName}@{e.time:0.00}")) : "")}"));
        }

        // A click on one of the amulet's choices, as the laser makes it (pointer click): "leave" or its number (from 1).
        private static string Click(string which)
        {
            var dc = Dc;
            if (!IsAmuletDialog(dc) || !dc.InChoices || choice == null || dc.cachedButtons == null) throw new System.Exception("no amulet choices on screen");
            int index = -1;
            if (which == "leave") index = LeaveChoice(choice);
            else if (which == "last") index = choice.options.Values.Last();
            else { int n = int.Parse(which) - 1; var opts = choice.options.Values.ToList(); if (n >= 0 && n < opts.Count) index = opts[n]; }
            if (index < 0) throw new System.Exception("no such choice: " + Describe(choice));
            Button btn = dc.cachedButtons.FirstOrDefault(kv => kv.Value == index).Key;
            if (btn == null) throw new System.Exception("its button is gone");
            if (!btn.IsInteractable()) throw new System.Exception("not clickable yet (the choices are still opening)");
            string text = Text(choice, index);
            var ped = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
            ExecuteEvents.Execute(btn.gameObject, ped, ExecuteEvents.pointerClickHandler);
            return $"clicked \"{text}\"";
        }

        // The game's Submit (DialogController.AcceptDialogOption) on a line of the amulet, never on its choices (Submit
        // there takes the highlighted one) nor outside its dialogue (it would be the world's "interact").
        private static string Next()
        {
            var dc = Dc;
            if (!IsAmuletDialog(dc) || !DialogRunning) throw new System.Exception("the amulet is not speaking");
            if (dc.InChoices) throw new System.Exception("its choices are on screen: " + Describe(choice));
            dc.AcceptDialogOption();
            return "next line (the game's Submit)";
        }
    }
}
