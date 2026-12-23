using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Weapons;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Both hands on a gun, Half-Life: Alyx style, optional (VR setting TwoHandedHold). Every gun still works with one hand.
    //
    // - Only a gun the game itself holds with two hands (its own off-hand glove on the front: rifles, SMGs, shotguns...;
    //   HandRig.SupportPoint tells; never a pistol or a revolver: HandRig.OneHandedGun) gets anything from the second
    //   hand: the aim from both hands, smoothed; the game's aiming (its bonus and its cost); half the recoil; the shot's
    //   haptics in both hands. That is "braced" (Braced).
    // - A gun the game holds in one hand (pistols, revolvers) still takes the free hand as a support, for the look only:
    //   the own glove under its front. The shot follows the weapon hand exactly as one-handed (no steering, no smoothing,
    //   no aiming bonus or cost, the same recoil, no haptics in the free hand): a free hand that wobbles can never throw
    //   it off (headset test 2026-12-02: two hands on a pistol lost more precision than they gained). The glove lets go
    //   when the free hand moves away from the front (20 cm).
    // - Take: the free hand's grip (L1 on PS VR2) with that hand on the gun's front (16 cm). Let go of the grip to
    //   leave; pulling the hands apart (or together), losing the free hand's tracking for half a second, a menu or
    //   another item also leaves. A light tick when the free hand comes onto the front, a buzz on taking (in both hands
    //   when braced), a tick in the free hand on leaving.
    // - Where to take it: a faint gold glint on the front as the free hand comes near (GripGlint).
    // - The free grip is still the amulet everywhere else. Near the gun it never brings the amulet out: anywhere within
    //   12 cm of the gun's meshes (HandRig.GunBox, as drawn; cut 5 cm behind the weapon hand's wrist, so a rifle's
    //   stock does not take in the chest) or 22 cm of its front, with the free hand tracked (a frozen pose never keeps
    //   the grip). Pressed there off the front, a soft thud says so, and the grab still catches as soon as the hand
    //   reaches the front with the grip held, as long as the hand stays near the gun.
    // - Braced, the gun points from the weapon hand toward the free hand (as placed when taken, so nothing jumps), its
    //   roll from the weapon hand, smoothed while it moves slowly (hand tremor) and free when it swings; the longer lever
    //   is steadier by itself.
    // - Stock mode (VR setting TwoHandAim WeaponHand, a player's request: a gun whose stock meets the cheek piece wants
    //   the weapon hand alone to point it, as in H3VR): braced, the gun stays aimed by the weapon hand exactly as with
    //   one hand, only lightly smoothed (StockSmoothing, 0 = none); the front hand rests on it (the game's glove stays
    //   on the front) and lets go 20 cm away from it, as on a pistol. Everything else of braced stays (the game's aiming,
    //   half the recoil, the haptics in both hands): the player still braces the gun. Switched live while braced, the
    //   aim slides onto the new one in 0.15 s.
    // - Braced is the game's own aiming: holding a gun with both hands is what aiming down the sights is in the flat
    //   game, with the same bonus (spread halved, the aiming crit chance, the aim assist's reach) and the same cost (the
    //   slower walk, no sprinting); a gun the game cannot aim gets neither, as in the flat game. No zoom, no change to
    //   the view: the game's world zoom and its scope trick (hiding the gun behind a magnified scope) stay off in VR,
    //   also for the free trigger's aiming, which works the same on every gun.
    // - Braced recoil: each kick is halved (GunRecoil), as the game halves the gun's kick animation while aiming.
    // - The glove on the front of a braced gun is the item's own off-hand glove, animated by the game (its grip and its
    //   reloads); on a one-handed gun, the player's own glove is set on the front, and the game's off-hand glove shows
    //   only while it reloads there.
    [DefaultExecutionOrder(10005)]
    internal sealed class TwoHand : MonoBehaviour
    {
        /// <summary>The free hand holds the gun (braced, or as a support on a one-handed gun).</summary>
        public static bool Holding { get; private set; }
        /// <summary>The free hand holds a gun the game holds with two hands: its own off-hand glove shows on the front.</summary>
        public static bool GameGlove => Holding && twoHandGun;
        /// <summary>Both hands on a two-handed gun: the only hold with an effect on the game (aim, aiming, recoil).</summary>
        public static bool Braced => GameGlove;
        /// <summary>The free hand is near the gun (its meshes or its front): its grip is for the gun, not the amulet.</summary>
        public static bool NearGun { get; private set; }
        /// <summary>Each recoil kick while both hands brace the gun.</summary>
        public const float RecoilFactor = 0.5f;

        /// <summary>Stock mode (TwoHandAim WeaponHand): braced, the weapon hand alone aims the gun.</summary>
        internal static bool StockMode => VRConfig.TwoHandAim.Value == TwoHandAimMode.WeaponHand;

        /// <summary>For the logs: how the gun is held now.</summary>
        internal static string HoldText => Braced ? (StockMode ? "two hands, aimed by the weapon hand (stock mode)" : "two hands")
                                         : Holding ? "one hand, the free hand resting on it (no effect)" : "one hand";
        private static string AimText => StockMode
            ? $"aimed by the weapon hand alone (stock mode, smoothing {VRConfig.StockSmoothing.Value:0.##})"
            : "aim from both hands";

        // Test hooks (null headset): the fake free hand set on the gun's front with its grip held; hand tremor; the fake
        // free hand put somewhere about the gun, with (twohand grip, zone) or without (twohand put) a grip press.
        internal static bool FakeSupport;
        internal static float FakeTremor;
        /// <summary>Test runs: a fake free grip press this frame (twohand grip, zone): the amulet sees it as a real one.</summary>
        internal static bool FakeGripPressed { get; private set; }
        private static float fakeGripUntil;
        /// <summary>Test runs: the fake free grip held by twohand grip/zone now (MowlockHands sees it too, so a press at the
        /// Mowlock's front takes the cord as a real one would).</summary>
        internal static bool FakeGripHeld => HandRig.FakeHands && HandRig.FakeSupportLocal.HasValue && !FakeSupport && Time.unscaledTime < fakeGripUntil;
        private static bool fakePut;

        private const float TakeRadius = 0.16f, NearRadius = 0.22f, ZoneMargin = 0.12f, ZoneLeave = 0.17f;
        private const float RearTrim = 0.05f; // the zone's box stops this far behind the weapon hand's wrist (ZoneBox)
        private const float SupportLeave = 0.2f, StaleLeave = 0.5f, GlintReach = 0.45f, GunGoneLeave = 0.15f;
        private static Holdable heldAtTake;
        private static float takeDist, staleSince = -1f, gunGoneSince = -1f, weight, lastDist = 999f, lastOutside = 999f;
        private static int tickFrame = -1, weightFrame = -1;
        private static bool wasDown, lineSet, inZone, pending, twoHandGun, heldBraced, lastUi = true;
        private static Vector3 lineLocal;
        private static Quaternion lastOut = Quaternion.identity, lastHand = Quaternion.identity, leaveOffset = Quaternion.identity;
        private static float leaveAt = -1f;

        private void Awake()
        {
            Dev.DevCommands.Register("twohand", Command);
        }

        public static void Patch(Harmony h)
        {
            var a = AccessTools.Method(typeof(EquipmentManager), "HandleAimInput");
            if (a != null) h.Patch(a, prefix: new HarmonyMethod(typeof(TwoHand), nameof(AimWhileHeld)));
            else Plugin.Log.LogWarning("EquipmentManager.HandleAimInput not found: two hands on a gun will not aim.");
            var s = AccessTools.Method(typeof(EquipmentManager), nameof(EquipmentManager.SightWeapon));
            if (s != null) h.Patch(s, postfix: new HarmonyMethod(typeof(TwoHand), nameof(NoZoom)));
            var c = AccessTools.Method(typeof(WeaponAttachmentVisual), nameof(WeaponAttachmentVisual.SetScopeState));
            if (c != null) h.Patch(c, prefix: new HarmonyMethod(typeof(TwoHand), nameof(ScopeAsIs)));
        }

        // ---- Taking and leaving (every frame, from the virtual gamepad, before the game reads its input)

        // The game hides the held gun (a shrine's flashback, the straitjacket; VR hides it too): nothing to take, no
        // glint, and a gun held with both hands is let go.
        private static bool GunHidden()
        {
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            return p != null && VR.ComfortPatches.GameHidesHeld(p.equipmentManager);
        }

        public static void Tick(bool ui)
        {
            if (tickFrame == Time.frameCount) return;
            tickFrame = Time.frameCount;
            FakeGripPressed = false;
            lastUi = ui;
            bool lh = VRConfig.LeftHanded;
            float now = Time.unscaledTime;
            var grip = lh ? SteamVRInput.GripRight : SteamVRInput.GripLeft;
            bool placedFake = HandRig.FakeHands && HandRig.FakeSupportLocal.HasValue;
            bool fakeGrip = placedFake && !FakeSupport && now < fakeGripUntil;
            bool down = grip.Down || (placedFake && FakeSupport) || fakeGrip;
            bool pressed = down && !wasDown;
            if (pressed && fakeGrip && !grip.Down) FakeGripPressed = true;
            wasDown = down;

            bool hidden = GunHidden();
            bool gun = !ui && VRConfig.TwoHandedHold.Value && HandRig.HoldsGun && !HandRig.IsDual && !hidden;
            // Test hook: a fake free hand put on the hidden gun's front goes back to its own place (put again on the
            // front once it shows, if "twohand on" still holds it there).
            if (hidden && HandRig.FakeSupportLocal.HasValue) HandRig.FakeSupportLocal = null;
            if (FakeSupport && gun && !HandRig.FakeSupportLocal.HasValue && HandRig.SupportPoint(out Vector3 fs, out _)) HandRig.SetFakeSupport(fs);
            // A fake hand put for a press goes back to its own place a moment after the press.
            // (Not while a Mowlock test moves the fake free hand itself.)
            if (!FakeSupport && !fakePut && !MowlockHands.FakeActive && HandRig.FakeSupportLocal.HasValue && now >= fakeGripUntil + 0.3f) HandRig.FakeSupportLocal = null;
            bool fresh = FreeFresh(lh);
            if (fresh) staleSince = -1f; else if (staleSince < 0f) staleSince = now;
            if (gun) gunGoneSince = -1f; else if (gunGoneSince < 0f) gunGoneSince = now;
            float dist = 999f, outside = 999f;
            if (gun && HandRig.SupportPoint(out Vector3 support, out bool gameGlove))
            {
                twoHandGun = gameGlove;
                if (HandRig.Palm(!lh, out Vector3 palm))
                {
                    dist = Vector3.Distance(palm, support);
                    outside = OutsideGun(palm);
                }
            }
            else if (!Holding || HandRig.Held != heldAtTake) twoHandGun = false; // kept while held through a frame without the gun placed
            lastDist = dist; lastOutside = outside;
            // Only a fresh free hand is near the gun: a pose frozen by lost tracking never keeps the grip from the amulet.
            NearGun = gun && fresh && (dist < NearRadius || outside < ZoneMargin);
            // A light tick when the free hand comes onto the front: it can take the gun.
            bool zone = gun && dist < TakeRadius && !Holding;
            if (zone && !inZone && fresh) SteamVRInput.Haptic(!lh, 0.015f, 0.2f, 200f);
            inZone = zone;

            if (Holding)
            {
                string why = null;
                if (ui) why = "";
                else if (!VRConfig.TwoHandedHold.Value) why = "two-handed hold turned off";
                else if (hidden) why = "the game hides the gun: a shrine's flashback or the straitjacket";
                else if (HandRig.Held != heldAtTake || (!gun && now - gunGoneSince > GunGoneLeave)) why = "the gun went";
                else if (!down) why = "let go";
                else if (staleSince >= 0f && now - staleSince > StaleLeave) why = "the free hand's tracking was lost";
                // A support (one-handed gun) or a stock-mode brace: the gun does not follow the free hand, which lets
                // go once off the front (in stock mode not while its tracking is stale: StaleLeave handles a dropout). Braced from
                // both hands, the gun follows it: the hands' distance decides.
                else if ((!Braced || (StockMode && staleSince < 0f)) && dist > SupportLeave && dist < 900f) why =$"the free hand moved off the gun, {dist * 100f:0} cm from its front";
                else if (HandDistance(lh, out float d) && (d < 0.06f || Mathf.Abs(d - takeDist) > 0.3f)) why = $"hands pulled {(d < takeDist ? "together" : "apart")} ({d * 100f:0} cm)";
                if (why != null) { Leave(why, lh); return; }
                if (Braced && !heldBraced)
                {
                    // Told only now that the game holds this gun with two hands (taken right after drawing it).
                    heldBraced = true;
                    SteamVRInput.Haptic(lh, 0.03f, 0.35f, 120f);
                    Plugin.Log.LogInfo($"[twohand] the {heldAtTake?.name} turns out to be a two-handed gun: braced now ({AimText}, the game's aiming, recoil x{RecoilFactor:0.##}).");
                }
                return;
            }

            // The Mowlock's cord or cylinder in the free hand, or its motor not started yet with the hand near the cord
            // handle: the free grip pulls the cord (MowlockHands, to start or rev the motor), it does not take the gun.
            if (MowlockHands.EatsGrip) { pending = false; return; }

            if (pressed && gun)
            {
                if (dist < TakeRadius && fresh) { Take(lh, dist, false); return; }
                if (NearGun)
                {
                    pending = true;
                    SteamVRInput.Haptic(!lh, 0.025f, 0.3f, 60f); // a soft thud: the grip went to the gun, not the amulet
                }
                if (Dev.TestMode.Active)
                    Plugin.Log.LogInfo($"[twohand] free grip pressed {Cm(dist)} from the gun's front, {Cm(outside)} outside its meshes: " +
                                       (NearGun ? "the gun's, never the amulet (taken if the hand reaches the front with the grip held)." : "the amulet's."));
            }
            // Pressed near the gun, off its front: taken once the hand reaches the front, the grip still held, unless the
            // hand left the gun's surroundings first.
            if (!down || !gun || (dist >= NearRadius && outside >= ZoneLeave)) pending = false;
            else if (pending && dist < TakeRadius && fresh) Take(lh, dist, true);
        }

        /// <summary>The free hand's grip press is the gun's (holding it, near it, or reaching for its front): never the amulet.</summary>
        public static bool EatsGrip => Holding || NearGun || pending || MowlockHands.EatsGrip;
        /// <summary>A free grip press near the gun waits to become a two-hand take (MowlockHands keeps its hand off the cylinder).</summary>
        internal static bool Pending => pending;

        private static string Cm(float m) => m > 900f ? "far" : $"{m * 100f:0} cm";

        // The zone's box: the gun's meshes (HandRig.GunBox), but no farther back than a little behind the weapon hand's
        // wrist. A rifle's stock reaches the shoulder: 12 cm around it would take in the chest, where the free hand
        // brings the amulet out.
        private static bool ZoneBox(out Vector3 o, out Quaternion frame, out Bounds b)
        {
            if (!HandRig.GunBox(out o, out frame, out b)) return false;
            if (b.max.z > -RearTrim && b.min.z < -RearTrim) b.SetMinMax(new Vector3(b.min.x, b.min.y, -RearTrim), b.max);
            return true;
        }

        // How far the palm is outside the zone's box (0 inside).
        private static float OutsideGun(Vector3 palm)
        {
            if (!ZoneBox(out Vector3 o, out Quaternion frame, out Bounds b)) return 999f;
            Vector3 p = Quaternion.Inverse(frame) * (palm - o) - b.center;
            Vector3 e = b.extents;
            return new Vector3(Mathf.Max(0f, Mathf.Abs(p.x) - e.x), Mathf.Max(0f, Mathf.Abs(p.y) - e.y), Mathf.Max(0f, Mathf.Abs(p.z) - e.z)).magnitude;
        }

        private static void Take(bool lh, float dist, bool reached)
        {
            Holding = true;
            heldAtTake = HandRig.Held;
            heldBraced = Braced;
            pending = false;
            lineSet = false;
            weight = 0f;
            leaveAt = -1f;
            lastOut = lastHand = Quaternion.identity;
            steerStock = StockMode;
            takeDist = HandDistance(lh, out float d) ? d : 0.3f;
            SteamVRInput.Haptic(!lh, 0.05f, 0.7f, 120f);
            if (heldBraced) SteamVRInput.Haptic(lh, 0.03f, 0.35f, 120f);
            var w = heldAtTake as Weapon;
            string how = $"free palm {dist * 100f:0} cm from the front{(reached ? " (the grip pressed near the gun, the hand reached the front after)" : "")}";
            if (heldBraced)
                Plugin.Log.LogInfo($"[twohand] took the {heldAtTake?.name} in both hands (the game holds it with two hands: its own off-hand glove on the front), {how}, " +
                                   $"hands {takeDist * 100f:0} cm apart; {AimText}, the game's aiming on " +
                                   $"({(w != null && w.weaponDefinition != null && !w.weaponDefinition.adsEnabled ? "this gun cannot aim: no spread bonus" : "spread halved, slower walk")}), recoil x{RecoilFactor:0.##}.");
            else
                Plugin.Log.LogInfo($"[twohand] put the free hand on the {heldAtTake?.name} as a support (a gun the game holds in one hand: the own glove under its front), {how}; " +
                                   "no effect: the aim, the spread and the recoil stay the weapon hand's.");
        }

        private static void Leave(string why, bool lh)
        {
            bool braced = heldBraced; // Braced may already be off this frame (the gun gone, a menu): the aim still blends out
            Holding = false;
            heldAtTake = null;
            heldBraced = false;
            if (braced)
            {
                leaveOffset = lastOut * Quaternion.Inverse(lastHand);
                leaveAt = Time.unscaledTime;
            }
            if (why.Length == 0) return; // a menu: quietly
            SteamVRInput.Haptic(!lh, 0.03f, 0.35f, 80f);
            Plugin.Log.LogInfo($"[twohand] let go of the gun ({why}).");
        }

        private static bool FreeFresh(bool lh)
        {
            var pose = lh ? SteamVRInput.RightHand : SteamVRInput.LeftHand;
            if (pose.Valid) return !(lh ? SteamVRInput.RightHeld : SteamVRInput.LeftHeld);
            return HandRig.FakeHands;
        }

        private static bool HandDistance(bool lh, out float d)
        {
            d = 0f;
            if (!HandRig.ControllerPose(lh, out Vector3 a, out _) || !HandRig.ControllerPose(!lh, out Vector3 b, out _)) return false;
            d = Vector3.Distance(a, b);
            return true;
        }

        /// <summary>Where the glint shows the free hand where to take the gun, and how strongly (0: hidden): fading in from
        /// 45 cm, full at the take distance, half as strong on a one-handed gun (a support only); ready: the grip would
        /// take it now. Nothing while the free hand holds the gun, in a menu or the SteamVR dashboard (the input is not
        /// read then: Tick did not run this frame), with the hold turned off, while the game hides the gun (a shrine's
        /// flashback, the straitjacket), or with the front inside a wall.</summary>
        internal static bool GlintTarget(out Vector3 point, out float strength, out bool ready)
        {
            point = default;
            strength = 0f;
            ready = false;
            if (Holding || MowlockHands.Grabbed || lastUi || Time.frameCount - tickFrame > 1 || SteamVRInput.DashboardOpen) return false;
            if (!VRConfig.TwoHandedHold.Value || !HandRig.HoldsGun || HandRig.IsDual || GunHidden() || VR.Cinema.Active || UI.VRUI.MenuOpen) return false;
            bool lh = VRConfig.LeftHanded;
            if (!FreeFresh(lh) || !HandRig.SupportPoint(out point, out bool game) || !HandRig.Palm(!lh, out Vector3 palm)) return false;
            float d = Vector3.Distance(palm, point);
            strength = (1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(TakeRadius, GlintReach, d))) * (game ? 1f : 0.5f);
            ready = d < TakeRadius;
            // Drawn over everything (so the front's underside shows it): not when the front is pushed into a wall.
            if (strength > 0.001f && HandRig.Held is Weapon w && GunWall.Hides(w, point)) return false;
            return strength > 0.001f;
        }

        // ---- The aim (from the hand rig, each time it places the gun)

        /// <summary>The gun's aim with both hands bracing it: from the weapon hand's own aim (hand) and its controller
        /// (pivot), turned so the line toward the free hand keeps the angle it had when taken, then smoothed; in stock mode
        /// (TwoHandAim WeaponHand) the weapon hand's own aim, lightly smoothed. Anything else (one hand, or the free hand
        /// resting on a one-handed gun) is the weapon hand's own aim.</summary>
        public static Quaternion Steer(Quaternion hand, Vector3 pivot)
        {
            if (!Braced)
            {
                filterOn = false;
                if (leaveAt < 0f) return hand;
                float t = (Time.unscaledTime - leaveAt) / 0.15f;
                if (t >= 1f) { leaveAt = -1f; return hand; }
                return Quaternion.Slerp(leaveOffset, Quaternion.identity, t) * hand; // back onto the one hand, smoothly
            }
            bool lh = VRConfig.LeftHanded;
            UpdateWeight(lh);
            bool stock = StockMode;
            float now = Time.unscaledTime;
            if (stock != steerStock)
            {
                // TwoHandAim switched while braced: the aim slides from where the gun points now onto the new one in
                // 0.15 s; both hands again take the line toward the free hand as it is now (nothing jumps).
                steerStock = stock;
                lineSet = false;
                leaveOffset = lastOut * Quaternion.Inverse(lastHand);
                leaveAt = now;
                filterOn = false;
                Plugin.Log.LogInfo($"[twohand] two-hand aim switched while braced: {AimText}.");
            }
            Quaternion raw = hand;
            // Stock mode: the weapon hand alone aims, the free hand only rests on the front.
            if (!stock && HandRig.ControllerPose(!lh, out Vector3 free, out _))
            {
                Vector3 line = free - pivot;
                float len = line.magnitude;
                if (len > 0.05f)
                {
                    line /= len;
                    if (!lineSet) { lineSet = true; lineLocal = Quaternion.Inverse(hand) * line; }
                    Quaternion two = Quaternion.FromToRotation(hand * lineLocal, line) * hand;
                    raw = Quaternion.Slerp(hand, two, weight);
                }
            }
            if (leaveAt >= 0f)
            {
                float t = (now - leaveAt) / 0.15f;
                if (t >= 1f) leaveAt = -1f;
                else raw = Quaternion.Slerp(leaveOffset, Quaternion.identity, t) * raw;
            }
            lastHand = hand;
            // Stock mode: a lighter smoothing (StockSmoothing 1 = both hands' own, 0 = none: exactly the hand).
            float s = stock ? Mathf.Clamp01(VRConfig.StockSmoothing.Value) : 1f;
            if (s < 0.01f) { filterOn = false; lastOut = raw; }
            else lastOut = Smooth(raw, MinCutoff / s);
            return lastOut;
        }

        private static bool steerStock;

        // The free hand counts fully a moment after it is fresh, and not at all while its pose is old (lost tracking: it
        // would drag the gun toward where it was last seen).
        private static void UpdateWeight(bool lh)
        {
            if (weightFrame == Time.frameCount) return;
            weightFrame = Time.frameCount;
            weight = Mathf.MoveTowards(weight, FreeFresh(lh) ? 1f : 0f, Time.unscaledDeltaTime / 0.12f);
        }

        // Speed-adaptive low-pass (as a "1 euro" filter): slow motion (tremor) is smoothed a lot, fast swings follow at
        // once. In the play space (a snap turn or the body's motion is not the hands' and is not smoothed). Once a frame:
        // later calls in the same frame start again from the last frame's result.
        private const float MinCutoff = 1.2f, Beta = 0.05f; // Hz, Hz per degree a second
        private static bool filterOn;
        private static int filterFrame = -1;
        private static float filterDt = 0.011f;
        private static Quaternion filterPrev, filterLast;

        private static Quaternion Smooth(Quaternion raw, float minCutoff)
        {
            VR.HeadRig.TrackingToWorld(Vector3.zero, Quaternion.identity, out _, out Quaternion space);
            Quaternion local = Quaternion.Inverse(space) * raw;
            if (!filterOn) { filterOn = true; filterPrev = filterLast = local; filterFrame = Time.frameCount; return raw; }
            if (filterFrame != Time.frameCount)
            {
                filterFrame = Time.frameCount;
                filterPrev = filterLast;
                filterDt = Mathf.Max(Time.unscaledDeltaTime, 1e-4f);
            }
            float speed = Quaternion.Angle(filterPrev, local) / filterDt;
            float cutoff = Mathf.Min(minCutoff + Beta * speed, 30f);
            float a = 1f - Mathf.Exp(-2f * Mathf.PI * cutoff * filterDt);
            filterLast = Quaternion.Slerp(filterPrev, local, a);
            return space * filterLast;
        }

        // ---- The game's aiming

        private static bool forcedAim;

        // Both hands bracing the gun hold the game's aim input (whatever its toggle-aim setting); when they leave, the aim
        // the mod started is let go, unless the player aims on their own (the free trigger, or a toggle they set). A free
        // hand resting on a one-handed gun does not aim it.
        private static bool AimWhileHeld(EquipmentManager __instance, bool holdingMeleeAction)
        {
            if (!VR.XRBoot.Active) return true;
            if (HandRig.IsDual)
            {
                forcedAim = false;
                if (__instance.AimingInputHeld) { __instance.DeactivateADS(); return false; }
                return true;
            }
            if (Braced && !holdingMeleeAction)
            {
                if (!__instance.AimingInputHeld) { __instance.ActivateADS(); forcedAim = true; }
                return false;
            }
            if (forcedAim)
            {
                forcedAim = false;
                if (__instance.isToggleAimEnabled && !__instance.isAimingToggled && __instance.AimingInputHeld)
                {
                    __instance.DeactivateADS();
                    return false;
                }
            }
            return true;
        }

        // The flat game narrows the world's field of view while aiming with some sights: never in VR.
        private static void NoZoom(EquipmentManager __instance)
        {
            if (VR.XRBoot.Active) __instance.targetFOV = __instance.baseFOV;
        }

        // A scope aimed through in the flat game slides toward the eye, hides the gun around it and is drawn magnified by
        // a full-screen pass: in the hand that hid the gun. It stays as it is at the hip; Scopes gives its lens a picture
        // (or a holo sight its reticle) in VR.
        private static void ScopeAsIs(ref float value)
        {
            if (VR.XRBoot.Active) value = 1f;
        }

        // ---- Test runs

        private static float steadyUntil = -1f;
        private static readonly List<Vector3> steadySamples = new List<Vector3>();
        private static readonly List<float> steadyTimes = new List<float>();

        private void LateUpdate()
        {
            ZoneTick();
            if (steadyUntil < 0f) return;
            if (HandRig.Held is Weapon w && w.BarrelTransform != null)
            {
                Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
                steadySamples.Add(Quaternion.Inverse(yaw) * HandRig.VisibleForward(w));
                steadyTimes.Add(Time.unscaledTime);
            }
            if (Time.unscaledTime < steadyUntil) return;
            steadyUntil = -1f;
            Plugin.Log.LogInfo("[twohand] " + Steadiness());
        }

        // How much the gun's aim wanders (in the head's heading, so turning does not count): around its mean, and
        // from frame to frame.
        private static string Steadiness()
        {
            int n = steadySamples.Count;
            if (n < 3) return "steadiness: no gun aimed";
            Vector3 mean = Vector3.zero;
            foreach (var v in steadySamples) mean += v;
            mean.Normalize();
            float sq = 0f, move = 0f;
            for (int i = 0; i < n; i++)
            {
                float a = Vector3.Angle(mean, steadySamples[i]);
                sq += a * a;
                if (i > 0) move += Vector3.Angle(steadySamples[i - 1], steadySamples[i]);
            }
            float span = Mathf.Max(steadyTimes[n - 1] - steadyTimes[0], 1e-3f);
            string how = Braced ? (StockMode ? $"two-handed, stock mode, smoothing {VRConfig.StockSmoothing.Value:0.##}" : "two-handed") : Holding ? "one-handed, the free hand resting on it" : "one-handed";
            return $"steadiness over {span:0.0} s ({how}, fake tremor {FakeTremor:0.##} deg): the aim wanders {Mathf.Sqrt(sq / n):0.00} deg (RMS) around its mean, " +
                   $"moves {move / span:0.0} deg/s; {n} frames.";
        }

        // The zone test ("twohand zone"): the fake free hand put at points around the zone's box (the gun's meshes, cut a
        // little behind the weapon hand), its grip pressed a quarter of a second at each, then on the front, then
        // reaching the front with the grip held since behind the weapon hand, then a last press that is the amulet's:
        // far to the side, or ("chest") 35 cm behind the weapon hand's wrist along the gun, where a rifle's stock meets
        // the chest. "nofar" leaves the last one out.
        private static readonly string[] ZoneSteps = { "behind", "under", "above", "side", "muzzle", "front", "reach", "far" };
        private static int zoneStep = -1, zoneEnd;
        private static float zoneNext, zoneMoveAt = -1f;
        private static string zoneLast = "far";

        private static void ZoneTick()
        {
            float now = Time.unscaledTime;
            if (zoneMoveAt >= 0f && now >= zoneMoveAt)
            {
                zoneMoveAt = -1f;
                if (HandRig.SupportPoint(out Vector3 to, out _)) HandRig.SetFakeSupport(to, "moved onto the gun's front, its grip still held");
            }
            if (zoneStep < 0 || now < zoneNext) return;
            if (zoneStep >= zoneEnd || !ZoneBox(out Vector3 o, out Quaternion frame, out Bounds b) || !HandRig.SupportPoint(out Vector3 front, out _))
            {
                Plugin.Log.LogInfo(zoneStep >= zoneEnd ? "[twohand] zone test done." : "[twohand] zone test stopped: no gun held.");
                zoneStep = -1;
                return;
            }
            string name = ZoneSteps[zoneStep++];
            if (name == "far") name = zoneLast;
            Vector3 c = b.center, e = b.extents;
            float side = VRConfig.LeftHanded ? 1f : -1f; // the free hand's side of the gun
            Vector3 at;
            switch (name)
            {
                case "behind": at = new Vector3(c.x, c.y, b.min.z - 0.04f); break;
                case "under": at = new Vector3(c.x, c.y - e.y - 0.05f, c.z); break;
                case "above": at = new Vector3(c.x, c.y + e.y + 0.05f, c.z); break;
                case "side": at = new Vector3(c.x + side * (e.x + 0.08f), c.y, c.z); break;
                case "muzzle": at = new Vector3(c.x, c.y, c.z + e.z + 0.06f); break;
                case "reach": at = new Vector3(c.x, c.y, b.min.z - 0.04f); break;
                case "far": at = new Vector3(c.x + side * (e.x + 0.45f), c.y, c.z); break;
                case "chest": at = new Vector3(c.x, c.y, -0.35f); break;
                default: at = Quaternion.Inverse(frame) * (front - o); break;
            }
            HandRig.SetFakeSupport(o + frame * at, $"put for the zone test: {name}, ({at.x * 100f:0}, {at.y * 100f:0}, {at.z * 100f:0}) cm from the holding wrist in the gun's frame");
            fakeGripUntil = now + (name == "reach" ? 0.7f : 0.25f);
            if (name == "reach") zoneMoveAt = now + 0.25f;
            zoneNext = now + 1.1f;
        }

        // The fake free hand put at an offset (metres, in the gun's own frame: x right, y up, z ahead) from the gun's front.
        private static string PutFake(string[] a, bool press)
        {
            // "eye <cm>": on the line from the front to the middle of the eyes, that far from the front (the glint's line).
            bool eyeLine = a.Length >= 3 && a[1] == "eye";
            if (a.Length < 4 && !eyeLine) return "usage: twohand " + (press ? "grip" : "put") + " <x> <y> <z> (metres from the gun's front, gun's frame) | eye <cm>";
            if (!HandRig.GunFrame(out _, out Quaternion frame) || !HandRig.SupportPoint(out Vector3 front, out _)) return "no gun held";
            Vector3 at;
            string what;
            if (eyeLine)
            {
                float cm = Num(a[2]);
                at = front + (VR.HeadRig.HeadWorldPosition - front).normalized * (cm / 100f);
                what = $"put {cm:0} cm from the gun's front toward the eyes";
            }
            else
            {
                Vector3 off = new Vector3(Num(a[1]), Num(a[2]), Num(a[3]));
                at = front + frame * off;
                what = $"put {off * 100f:F0} cm from the gun's front (gun's frame)";
            }
            HandRig.FakeHands = true;
            FakeSupport = false;
            HandRig.SetFakeSupport(at, what + (press ? ", its grip pressed" : ""));
            if (press) { fakePut = false; fakeGripUntil = Time.unscaledTime + (!eyeLine && a.Length > 4 ? Num(a[4]) : 0.25f); }
            else fakePut = true;
            return press ? "fake free grip pressed there" : "fake free hand put there";
        }

        private static string BoxText()
        {
            if (!HandRig.GunBox(out _, out _, out Bounds b) || !ZoneBox(out _, out _, out Bounds z) || !HandRig.SupportPoint(out Vector3 front, out bool game)
                || !HandRig.GunFrame(out Vector3 o, out Quaternion frame))
                return "no gun held";
            Vector3 f = Quaternion.Inverse(frame) * (front - o);
            string s = $"[twohand] {HandRig.Held?.name}: its meshes {b.size.x * 100f:0} x {b.size.y * 100f:0} x {b.size.z * 100f:0} cm (x across, y up, z along; from the holding wrist: " +
                       $"x {b.min.x * 100f:0}..{b.max.x * 100f:0}, y {b.min.y * 100f:0}..{b.max.y * 100f:0}, z {b.min.z * 100f:0}..{b.max.z * 100f:0}; {HandRig.BoxSources}), " +
                       $"its front at ({f.x * 100f:0}, {f.y * 100f:0}, {f.z * 100f:0}) cm; " +
                       $"{(game ? "the game holds it with two hands: braced when both hands hold it" : "the game holds it in one hand: the free hand is a support only")}; " +
                       $"the free grip is the gun's within {ZoneMargin * 100f:0} cm of these meshes (from z {z.min.z * 100f:0} cm on: not the stock behind the hand) or {NearRadius * 100f:0} cm of the front, " +
                       $"takes within {TakeRadius * 100f:0} cm of the front.";
            Plugin.Log.LogInfo(s);
            return s;
        }

        private static string Command(string[] a)
        {
            string arg = a.Length > 0 ? a[0] : "";
            switch (arg)
            {
                case "on":
                    FakeSupport = true; fakePut = false; HandRig.FakeHands = true; HandRig.FakeSupportLocal = null;
                    return "fake free hand on the gun's front, grip held";
                case "off":
                    FakeSupport = false; fakePut = false; fakeGripUntil = 0f; zoneStep = -1; zoneMoveAt = -1f; HandRig.FakeSupportLocal = null;
                    return "fake free hand back";
                case "put": return PutFake(a, false);
                case "grip": return PutFake(a, true);
                case "zone":
                    FakeSupport = false; fakePut = false; HandRig.FakeHands = true; HandRig.FakeSupportLocal = null;
                    zoneStep = 0; zoneNext = Time.unscaledTime;
                    string mode = a.Length > 1 ? a[1] : "";
                    zoneEnd = mode == "nofar" ? ZoneSteps.Length - 1 : ZoneSteps.Length;
                    zoneLast = mode == "chest" ? "chest" : "far";
                    return "zone test: the free grip pressed around the gun" + (zoneEnd < ZoneSteps.Length ? ", not far from it" : $", last {(zoneLast == "chest" ? "at the chest, behind the weapon hand" : "far from it")} (the amulet's)");
                case "box": return BoxText();
                case "classify":
                    string c = "[twohand] classify " + HandRig.FrontReport(out _);
                    Plugin.Log.LogInfo(c);
                    return c;
                case "haptics":
                    SteamVRInput.LogPulses = a.Length < 2 || a[1] != "off";
                    return "haptic pulses logged: " + SteamVRInput.LogPulses;
                case "tremor":
                    FakeTremor = a.Length > 1 ? Num(a[1]) : 1f; HandRig.FakeHands = true;
                    return $"fake hand tremor {FakeTremor:0.##} deg";
                case "steady":
                    steadySamples.Clear(); steadyTimes.Clear();
                    steadyUntil = Time.unscaledTime + (a.Length > 1 ? Num(a[1]) : 2f);
                    return "measuring the aim's steadiness";
                case "aim":
                    if (a.Length > 1)
                    {
                        string m = a[1].ToLowerInvariant();
                        if (m == "both" || m == "bothhands") VRConfig.TwoHandAim.Value = TwoHandAimMode.BothHands;
                        else if (m == "weapon" || m == "weaponhand" || m == "stock") VRConfig.TwoHandAim.Value = TwoHandAimMode.WeaponHand;
                        else return "usage: twohand aim [both|weapon] [stock smoothing 0..1]";
                        if (a.Length > 2) VRConfig.StockSmoothing.Value = Mathf.Clamp01(Num(a[2]));
                    }
                    string aimNow = $"[twohand] two-hand aim {VRConfig.TwoHandAim.Value}: {AimText}{(Braced ? ", braced now" : "")}.";
                    Plugin.Log.LogInfo(aimNow);
                    return aimNow;
                case "sights": return HandRig.SightsInfo();
                case "recoil": return GunRecoil.Info();
                case "guns": return Guns();
                case "gun": return SwapGun(a.Length > 1 ? a[1] : "");
                default:
                    return $"{(Braced ? $"braced with both hands (the game's glove on the front, weight {weight:0.00})" : Holding ? "the free hand resting on a one-handed gun (no effect)" : "one hand")}, " +
                           $"two-handed gun {twoHandGun}, free palm {Cm(lastDist)} from the front and {Cm(lastOutside)} outside the gun's meshes (near {NearGun}), " +
                           $"setting {VRConfig.TwoHandedHold.Value}, two-hand aim {VRConfig.TwoHandAim.Value} (stock smoothing {VRConfig.StockSmoothing.Value:0.##}), fake {FakeSupport} tremor {FakeTremor:0.##}; {HandRig.AimInfo()}; recoil {GunRecoil.Info()}";
            }
        }

        private static float Num(string s) => float.Parse(s, CultureInfo.InvariantCulture);

        private static IEnumerable<WeaponSO> PlayerGuns() =>
            Resources.FindObjectsOfTypeAll<WeaponSO>()
                .Where(d => d != null && d.usableByPlayer && !d.IsMelee && d.weaponType != WeaponTypes.Throwable && d.weaponType != WeaponTypes.Melee)
                .GroupBy(d => d.id).Select(g => g.First());

        private static float MaxKick(WeaponSO d) => d.kickPower == null || d.kickPower.Count == 0 ? 0f : d.kickPower.Max(k => k.KickPower);

        // Every gun the player can hold, by type then by kick: what decides its recoil (the game's kick per caliber, and
        // the gun's kick in VR at the default strength), whether it can aim, and how far its sight line (where the flat
        // camera looks through it) is from its own forward (where it points at the hip).
        private static string Guns()
        {
            var sb = new StringBuilder();
            int n = 0;
            foreach (var d in PlayerGuns().OrderBy(d => d.weaponType).ThenByDescending(MaxKick))
            {
                n++;
                var prefab = WeaponPrefab.Load(d);
                var h = prefab != null ? prefab.GetComponentInChildren<Holdable>(true) : null;
                string sight = h == null ? "no holdable" : HandRig.SightText(h);
                string kicks = d.kickPower == null ? "-" : string.Join(" ", d.kickPower.Select(k => $"{k.Caliber}:{k.KickPower:0.##}"));
                string vr = d.kickPower == null ? "-" : string.Join(" ", d.kickPower.Select(k => $"{k.KickPower * GunRecoil.BaseScale:0.##}"));
                sb.AppendLine($"[guns] {d.id} \"{d.displayName}\" {d.weaponType} {d.caliber}, {d.rpm} rpm, mag {d.iAmmoMax}, kick {kicks} (in VR at strength 1: {vr}), " +
                              $"aims {(d.adsEnabled ? "yes" : "no")}, sprint stop {d.interuptSprintOnAds}; {sight}");
            }
            Plugin.Log.LogInfo(sb.ToString().TrimEnd());
            return $"{n} guns listed in the log";
        }

        // Test runs: the first weapon slot gets this gun (an item id, or a weapon type: the one of that type with the
        // most kick), with ammo for it, and is drawn. What was in the slot is removed (test saves are restored).
        private static string SwapGun(string what)
        {
            WeaponSO def = null;
            var f = typeof(ItemIds).GetField(what);
            if (f != null) def = AssetAccess.GetAsset((ItemId)f.GetValue(null)) as WeaponSO;
            else if (System.Enum.TryParse(what, true, out WeaponTypes type))
                def = PlayerGuns().Where(d => d.weaponType == type).OrderByDescending(MaxKick).FirstOrDefault();
            if (def == null) return "no gun " + what;
            return GiveGun(def);
        }

        /// <summary>Test runs: the first weapon slot gets this gun, with ammo, and it is drawn (also "scope gun").</summary>
        internal static string GiveGun(WeaponSO def)
        {
            var gm = StaticInstance<GameManager>.Instance;
            var em = gm?.PlayerScript?.equipmentManager;
            if (em == null) return "no player";
            em.GetItemAtSlot(InventorySlot.Weapon0)?.GetRemovedByExternalFactor("SulfurVR test: gun swap");
            var grid = StaticInstance<UIManager>.Instance.PlayerBackpackGrid;
            bool ok = grid.AddItem(def);
            string ammo = Ammo(def.caliber);
            if (ammo != null && typeof(ItemIds).GetField(ammo)?.GetValue(null) is ItemId aid)
                for (int i = 0; i < 3; i++) grid.AddItem(AssetAccess.GetAsset(aid));
            // It goes to a free weapon slot (the first one, emptied above, unless the second was free too).
            var slot = em.GetItemAtSlot(InventorySlot.Weapon0)?.itemDefinition == def ? InventorySlot.Weapon0
                     : em.GetItemAtSlot(InventorySlot.Weapon1)?.itemDefinition == def ? InventorySlot.Weapon1 : InventorySlot.Weapon0;
            em.ChangeWeapon(slot, true, true);
            return $"{def.id} ({def.weaponType}, kick {MaxKick(def):0.##}) given: {ok}, in {slot}, ammo {ammo ?? "none"}";
        }

        private static string Ammo(CaliberTypes c)
        {
            switch (c)
            {
                case CaliberTypes._9mm: return "Ammo_9mm";
                case CaliberTypes._12ga: return "Ammo_12Ga";
                case CaliberTypes._556mm: return "Ammo_556";
                case CaliberTypes._762mm: return "Ammo_762";
                case CaliberTypes._50BMG: return "Ammo_50BMG";
                case CaliberTypes.Laser: return "Ammo_EnergyCell";
                default: return null;
            }
        }
    }
}
