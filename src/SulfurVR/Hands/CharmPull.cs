using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Hands
{
    // The charm in VR: the charmer drags the priest's hand and his steps toward it. The view stays his.
    //
    // Flat (Player.ManualUpdate; also gameplay's PlayerCharm): while the player's charm status (NegativeEffect_Charmed_Player,
    // 0 to 1) is above zero, the camera is turned toward the charmer (its CharmingUnit charm point, else its eyes) all the
    // time: RotateCameraTowardsPosition, renewed before it runs out, slerps the camera by SmoothStep(0.1, 3, angle / 30)
    // times the frame time (3 a second from 30 degrees off, slower as it closes in); the mouse or the stick can fight it.
    // The field of view is narrowed and shooting is blocked (EquipmentManager); the player walks along the camera, so he
    // drifts toward the charmer. In VR the view never turns (ComfortPatches skips RotateCameraTowardsPosition) and the
    // narrower field of view cannot apply; the shooting block stays as it is.
    //
    // Here the same pull acts on the body instead of the eyes:
    // - the gun hand's aim (HandRig.PlaceItem): the gun turns off the hand toward the charmer, by half the angle between
    //   them, 35 degrees at most, nothing when the charmer is right behind it. The barrel, the aim dot and the shots
    //   follow. A pull, not a lock: pointing further away still brings the gun off the charmer;
    // - the move stick (VirtualGamepad.Redirect): the walk bends toward the charmer the same way (half the angle, 45
    //   degrees at most), as the flat player walks along the turned camera;
    // - how much of that pull holds (Grip, 0 to 1) builds at the flat camera's own pace (the slerp above, on the angle
    //   the gun has yet to turn, or the head when no gun is out), and lets go in 0.3 s when the charm ends;
    // - a soft tint at the edges of the view in the charm's colour, as strong as the game's own charm effect would be
    //   (ViewOverlays; the flat full-screen effect stays off), and a slow buzz in the weapon hand when it takes hold.
    [DefaultExecutionOrder(10000)]
    internal sealed class CharmPull : MonoBehaviour
    {
        /// <summary>Charmed, with a charmer to be pulled toward (this frame).</summary>
        public static bool Active { get; private set; }
        /// <summary>How much of the pull holds now (0 to 1).</summary>
        public static float Grip { get; private set; }
        /// <summary>The charm status (0 to 1): the strength of the game's own charm effect.</summary>
        public static float Amount { get; private set; }
        /// <summary>Where the pull goes (the charmer's charm point or eyes).</summary>
        public static Vector3 Source { get; private set; }

        private const float GunShare = 0.5f, GunMax = 35f, MoveShare = 0.5f, MoveMax = 45f, BehindFade = 30f, Release = 0.3f;

        private static readonly AccessTools.FieldRef<Player, Transform> CharmPoint = FieldOrNull<Player, Transform>("charmedTransform");
        // Who applied each status to a unit (the game registers them and never forgets them).
        private static readonly AccessTools.FieldRef<Unit, Dictionary<EntityAttributes, Unit>> Appliers =
            FieldOrNull<Unit, Dictionary<EntityAttributes, Unit>>("statusApplySources");
        private static string sourceName, sourceKind;
        private static float gunAngle = -1f, gunPull, stickBend, stickAngle;
        private static int gunFrame = -1, stickFrame = -1;
        private static float logAt;
        private static int logs;

        // Test hooks: a fake charmer (a point), and the charm cleared after a while.
        private static Vector3? fakeSource;
        private static float clearAt = -1f, lastStatus;

        private static AccessTools.FieldRef<T, F> FieldOrNull<T, F>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, F>(name); }
            catch { return null; }
        }

        private void Awake()
        {
            Dev.DevCommands.Register("charm", Command);
        }

        // ---- The pull (from the hand rig and the virtual gamepad)

        /// <summary>The gun's aim pulled toward the charmer, about the gun hand (pivot).</summary>
        public static Quaternion Pull(Quaternion aim, Vector3 pivot)
        {
            if (Grip <= 1e-3f) return aim; // after the charm, toward where the charmer was until the grip is gone
            Vector3 f = aim * Vector3.forward;
            Vector3 to = Source - pivot;
            if (to.sqrMagnitude < 0.04f) return aim;
            float theta = Vector3.Angle(f, to);
            gunAngle = theta;
            gunFrame = Time.frameCount;
            gunPull = Grip * Share(theta, GunShare, GunMax);
            if (gunPull < 0.01f) return aim;
            Vector3 nf = Vector3.RotateTowards(f, to.normalized, gunPull * Mathf.Deg2Rad, 0f);
            return Quaternion.FromToRotation(f, nf) * aim;
        }

        /// <summary>The walk's heading (world yaw, degrees) bent toward the charmer, from the body at bodyPos.</summary>
        public static float BendMove(float yaw, Vector3 bodyPos)
        {
            if (Grip <= 1e-3f) return yaw;
            Vector3 to = Source - bodyPos;
            to.y = 0f;
            if (to.sqrMagnitude < 0.04f) return yaw;
            float delta = Mathf.DeltaAngle(yaw, Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg);
            stickAngle = delta;
            stickBend = Mathf.Sign(delta) * Grip * Share(Mathf.Abs(delta), MoveShare, MoveMax);
            stickFrame = Time.frameCount;
            return yaw + stickBend;
        }

        // Part of the angle, capped; the pull itself fades out from 150 to 180 degrees, when the charmer is right behind
        // (its side would flip from frame to frame there). Continuous, and the angle left between the gun (or the walk)
        // and the charmer still grows with the hand's: the aim never jumps or folds back.
        private static float Share(float angle, float share, float max) =>
            Mathf.Min(angle * share, max) * Mathf.Clamp01((180f - angle) / BehindFade);

        // ---- Once a frame

        private void Update()
        {
            var gm = StaticInstance<GameManager>.Instance;
            Unit pu = gm != null ? gm.PlayerUnit : null;
            Player p = gm != null ? gm.PlayerScript : null;
            bool on = false;
            float status = 0f, amount = 0f;
            Vector3 src = Vector3.zero;
            string kind = null;
            Transform who = null;
            if (pu != null && pu.Stats != null && (VR.XRBoot.Active || clearAt >= 0f))
                status = pu.Stats.GetStatus(EntityAttributes.NegativeEffect_Charmed_Player);
            // The test charm's timer, in VR or not, alive or not: the status cleared when it runs out; the timer forgotten
            // when the game wore the status off first (or the player is gone).
            if (clearAt >= 0f)
            {
                if (pu == null || pu.Stats == null) { clearAt = -1f; fakeSource = null; }
                else if (Time.time >= clearAt)
                {
                    clearAt = -1f; fakeSource = null;
                    if (status > 0f) pu.Stats.SetStatus(EntityAttributes.NegativeEffect_Charmed_Player, 0f);
                    status = 0f;
                }
                else if (status <= 0f && lastStatus > 0f) { clearAt = -1f; fakeSource = null; }
            }
            lastStatus = status;
            if (VR.XRBoot.Active && pu != null && p != null && pu.IsAlive)
            {
                amount = status;
                if (amount > 0f) on = FindSource(p, pu, out src, out kind, out who);
            }

            if (on && !Active) Began(who, kind);
            else if (!on && Active) Plugin.Log.LogInfo("[charm] over: the gun goes back to the hand, the walk goes straight.");
            Active = on;
            Amount = amount;
            if (on) Source = src;

            // Game time: the grip freezes while the game is paused and builds slower in slow motion, unlike the flat
            // camera's turn (unscaled time).
            float dt = Time.deltaTime;
            if (on)
            {
                // The flat camera's pace on what is left to turn: the gun's angle from the charmer, or the head's.
                float full = gunFrame >= Time.frameCount - 2 && gunAngle >= 0f ? Share(gunAngle, GunShare, GunMax) : HeadShare();
                float left = (1f - Grip) * full;
                float k = Mathf.SmoothStep(0.1f, 3f, left / 30f);
                Grip = Mathf.Min(1f, Grip + k * (1f - Grip) * dt);
            }
            else Grip = Mathf.MoveTowards(Grip, 0f, dt / Release);

            if (on && Dev.TestMode.Active && Time.unscaledTime >= logAt && logs < 600)
            {
                logAt = Time.unscaledTime + 0.5f;
                logs++;
                bool gun = gunFrame >= Time.frameCount - 2;
                bool stick = stickFrame >= Time.frameCount - 2;
                Plugin.Log.LogInfo($"[charm] {sourceName}: grip {Grip:0.00}, " +
                                   (gun ? $"pull {gunPull:0.0} deg on the gun ({gunAngle:0} deg from the charmer)" : "no gun pulled") + ", " +
                                   (stick ? $"stick bent {stickBend:0.0} deg (walk {stickAngle:0} deg from the charmer)" : "stick idle") +
                                   $"; status {Amount:0.00}, head {HeadAngle():0} deg from the charmer.");
            }
        }

        private static void Began(Transform who, string kind)
        {
            sourceName = fakeSource.HasValue ? "a fake charmer" : Name(who); // once, not every frame
            sourceKind = kind;
            gunFrame = stickFrame = -1;
            logAt = 0f;
            _ = Colour; // found here, outside rendering (it may copy the effect's texture once)
            SteamVRInput.Haptic(VRConfig.LeftHanded, 0.25f, 0.3f, 45f); // the hand is taken, softly
            Plugin.Log.LogInfo($"[charm] charmed by {sourceName} ({kind}): the gun and the walk are pulled toward it, the view stays free.");
        }

        // The game's own charmer: its charm point (Player.charmedTransform, from its CharmingUnit), else its eyes.
        private static bool FindSource(Player p, Unit pu, out Vector3 src, out string kind, out Transform who)
        {
            src = Vector3.zero; kind = null; who = null;
            if (fakeSource.HasValue) { src = fakeSource.Value; kind = "test charmer"; return true; }
            Transform point = null;
            try { point = CharmPoint != null ? CharmPoint(p) : null; } catch { }
            Unit u = null;
            try { if (!pu.TryGetUnitThatAppliedStatus(EntityAttributes.NegativeEffect_Charmed_Player, out u)) u = null; } catch { u = null; }
            if (point != null) { src = point.position; kind = "its charm point"; who = u != null ? u.transform : point.root; return true; }
            if (u == null) return false;
            who = u.transform;
            try { src = u.EyesPosition; kind = "its eyes"; }
            catch { src = u.mainCollider != null ? u.mainCollider.bounds.center : u.transform.position + Vector3.up; kind = "its body (no eyes)"; }
            return true;
        }

        private static string Name(Transform t) => t == null ? "?" : t.name.Replace("(Clone)", "").Trim();

        private static float HeadAngle() => Vector3.Angle(VR.HeadRig.HeadWorldRotation * Vector3.forward, Source - VR.HeadRig.HeadWorldPosition);
        private static float HeadShare() => Share(HeadAngle(), GunShare, GunMax);

        // ---- The tint (ViewOverlays)

        /// <summary>How strong the charm's tint at the edges of the view is now (0 to 1): the pull's grip, and the charm
        /// status as the game's own effect.</summary>
        public static float Tint => Grip * (0.5f + 0.5f * Mathf.Clamp01(Amount));

        private static Color? colour;
        private static string colourFrom;

        /// <summary>The charm's colour: from the game's charm effect (its material's colour, else the average of its
        /// sprite texture), else a rose violet.</summary>
        public static Color Colour
        {
            get
            {
                if (colour.HasValue) return colour.Value;
                Color c = new Color(0.86f, 0.32f, 0.66f);
                colourFrom = "a rose violet (the game's charm effect gave none)";
                try
                {
                    var fx = FullscreenEffects.instance;
                    Material m = fx != null ? fx.charmedEffectSettings.spriteMaterial : null;
                    if (m != null)
                    {
                        bool found = false;
                        foreach (string prop in new[] { "_Color", "_BaseColor", "_TintColor", "_Tint", "_MainColor" })
                            if (m.HasProperty(prop) && Vivid(m.GetColor(prop))) { c = m.GetColor(prop); colourFrom = $"its material's {prop}"; found = true; break; }
                        if (!found && Average(m, out Color avg) && Vivid(avg)) { c = avg; colourFrom = "the average of its sprites"; }
                    }
                }
                catch (System.Exception e) { colourFrom += $" ({e.GetType().Name})"; }
                c.a = 1f;
                colour = c;
                Plugin.Log.LogInfo($"[charm] tint colour {ColorUtility.ToHtmlStringRGB(c)}, from {colourFrom}.");
                return c;
            }
        }

        private static bool Vivid(Color c)
        {
            float max = Mathf.Max(c.r, Mathf.Max(c.g, c.b)), min = Mathf.Min(c.r, Mathf.Min(c.g, c.b));
            return max > 0.15f && (max - min) / max > 0.25f;
        }

        // The sprite texture's colour, weighted by its alpha, brought to a readable brightness (once: a 16 x 16 copy).
        private static bool Average(Material m, out Color avg)
        {
            avg = Color.clear;
            Texture t = m.mainTexture;
            if (t == null)
                foreach (string n in m.GetTexturePropertyNames())
                    if (m.GetTexture(n) is Texture2D tex) { t = tex; break; }
            if (t == null) return false;
            var rt = RenderTexture.GetTemporary(16, 16, 0, RenderTextureFormat.ARGB32);
            var prev = RenderTexture.active;
            var read = new Texture2D(16, 16, TextureFormat.RGBA32, false);
            try
            {
                Graphics.Blit(t, rt);
                RenderTexture.active = rt;
                read.ReadPixels(new Rect(0, 0, 16, 16), 0, 0);
                read.Apply(false);
                float r = 0f, g = 0f, b = 0f, w = 0f;
                foreach (var px in read.GetPixels()) { r += px.r * px.a; g += px.g * px.a; b += px.b * px.a; w += px.a; }
                if (w < 1e-3f) return false;
                avg = new Color(r / w, g / w, b / w, 1f);
                float max = Mathf.Max(avg.r, Mathf.Max(avg.g, avg.b));
                if (max > 1e-3f) avg = new Color(avg.r / max * 0.9f, avg.g / max * 0.9f, avg.b / max * 0.9f, 1f);
                return true;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
                Destroy(read);
            }
        }

        // ---- Test command

        // charm: the state. charm on [seconds] [fake <yaw>]: the game's own charm status on the player, its charmer the
        // nearest enemy within 30 m (registered as the one who applied it, so the game also blocks shooting and narrows
        // its field of view), or a fake charmer 5 m away at <yaw> degrees right of the head's heading (60 by default).
        // A fake charmer first unregisters any earlier charmer (the game never forgets one, and would block shooting
        // again): no unit applied it, so the game blocks nothing. The game may wear the status off itself; after
        // <seconds> (8 by default) it is cleared if still there. charm off: cleared now.
        private static string Command(string[] a)
        {
            var gm = StaticInstance<GameManager>.Instance;
            Unit pu = gm != null ? gm.PlayerUnit : null;
            string arg = a.Length > 0 ? a[0] : "";
            if (arg == "off")
            {
                fakeSource = null; clearAt = -1f;
                if (pu != null) pu.Stats.SetStatus(EntityAttributes.NegativeEffect_Charmed_Player, 0f);
                return "charm cleared";
            }
            if (arg != "on")
                return $"{(Active ? $"charmed by {sourceName} ({sourceKind})" : "not charmed")}, grip {Grip:0.00}, status {Amount:0.00}, " +
                       $"gun pull {gunPull:0.0} deg, stick bend {stickBend:0.0} deg, tint {Tint:0.00}";
            if (pu == null || !pu.IsAlive) throw new System.Exception("no living player");
            float seconds = a.Length > 1 ? float.Parse(a[1], CultureInfo.InvariantCulture) : 8f;
            bool fake = a.Length > 2 && a[2] == "fake";
            float yaw = a.Length > 3 ? float.Parse(a[3], CultureInfo.InvariantCulture) : 60f;
            Unit by = fake ? null : NearestEnemy(pu.transform.position, 30f);
            string what;
            if (by == null)
            {
                ForgetCharmer(pu);
                float heading = VR.HeadRig.HeadWorldRotation.eulerAngles.y + yaw;
                fakeSource = VR.HeadRig.HeadWorldPosition + Quaternion.Euler(0f, heading, 0f) * Vector3.forward * 5f;
                what = $"a fake charmer {yaw:0} deg right of the head's heading, 5 m away{(fake ? "" : " (no enemy within 30 m)")}";
            }
            else
            {
                fakeSource = null;
                pu.RegisterAppliedStatus(EntityAttributes.NegativeEffect_Charmed_Player, by);
                what = Name(by.transform) + $" ({Vector3.Distance(by.transform.position, pu.transform.position):0.0} m away)";
            }
            pu.Stats.SetStatus(EntityAttributes.NegativeEffect_Charmed_Player, 1f);
            clearAt = Time.time + seconds;
            return $"charmed by {what} for up to {seconds:0.#} s; status {pu.Stats.GetStatus(EntityAttributes.NegativeEffect_Charmed_Player):0.00}";
        }

        // The earlier charmer unregistered: the game (Player.HandleFullscreenEffect, PlayerCharm) then finds no unit
        // behind the charm and neither blocks shooting nor narrows the view.
        private static void ForgetCharmer(Unit pu)
        {
            try
            {
                var d = Appliers != null ? Appliers(pu) : null;
                if (d != null && d.Remove(EntityAttributes.NegativeEffect_Charmed_Player))
                    Plugin.Log.LogInfo("[charm] the earlier charmer is unregistered: the fake charmer blocks nothing.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"[charm] could not unregister the earlier charmer: {e.GetType().Name}"); }
        }

        internal static Unit NearestEnemy(Vector3 from, float range)
        {
            var gm = StaticInstance<GameManager>.Instance;
            if (gm == null || gm.aliveNpcs == null) return null;
            Unit best = null;
            float bestD = range;
            foreach (var n in gm.aliveNpcs)
            {
                if (n == null || !n.IsAlive || n.IsProtectedNpc || n.IsPlayerFaction) continue;
                float d = Vector3.Distance(from, n.transform.position);
                if (d < bestD) { bestD = d; best = n; }
            }
            return best;
        }
    }
}
